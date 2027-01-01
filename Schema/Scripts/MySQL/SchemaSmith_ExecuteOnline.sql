-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_ExecuteOnline`;

DELIMITER //

-- OnlineApply on the MySQL family: runs one ALTER TABLE (or CREATE INDEX) in the lowest-lock form the engine accepts.
-- OFF runs it as written. PREFER and REQUIRE ask for ALGORITHM=INSTANT (p_TryInstant; MySQL 8.0.12+, MariaDB 10.3+),
-- then ALGORITHM=INPLACE, LOCK=NONE, and the engine decides: it refuses a form it cannot honour (1845, 1846, and on
-- MySQL 4092 once the table's instant row versions are spent), and the refusal moves to the next form. PREFER ends
-- with the statement as written; REQUIRE refuses, naming the statement. p_Form says what ran: 'instant', 'online',
-- 'unavailable', or NULL under OFF. p_CreateIndexForm marks a CREATE INDEX, whose options take no commas; 2 marks an
-- ALTER TABLE that already names ALGORITHM=COPY because the engine applies it, or reads the rows, no other way, so the
-- only online form is that copy with LOCK=NONE (MariaDB 11.2+), and Require refuses it where that is not available.
-- The parameters name their character set: undeclared, they take the database's, and a latin1 database cannot hold a
-- statement that names a table or column in another script.
CREATE PROCEDURE `SchemaSmith_ExecuteOnline`(IN p_Sql LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             IN p_Mode VARCHAR(8) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             IN p_TryInstant TINYINT, IN p_CreateIndexForm TINYINT,
                                             IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             IN p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             OUT p_Form VARCHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
-- It runs the statement it is given, so with the caller's rights: the quench procedures that call it run with the
-- deploying account's rights too, so it can do no more than that account can.
SQL SECURITY INVOKER
BEGIN
    DECLARE v_maria TINYINT DEFAULT IF(VERSION() LIKE '%MariaDB%', 1, 0);
    DECLARE v_sep VARCHAR(2) DEFAULT IF(p_CreateIndexForm = 1, ' ', ', ');
    DECLARE v_errno INT DEFAULT 0;
    DECLARE v_reason TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_cap INT DEFAULT NULL;
    DECLARE v_copied TINYINT DEFAULT 0;
    SET p_Form = NULL;

    -- A column that becomes AUTO_INCREMENT gives a stored 0 the next number unless this mode is set. A routine runs under
    -- the mode it was created with, so it is set here and not by the caller; it ends with the routine.
    IF @ss_keep_zero = 1 THEN
        SET @ss_keep_zero = 0;
        SET SESSION sql_mode = CONCAT(@@SESSION.sql_mode, ',NO_AUTO_VALUE_ON_ZERO');
    END IF;

    IF COALESCE(p_Mode, 'OFF') = 'OFF' THEN
        SET @ss_online_sql = p_Sql;
        PREPARE ss_online_stmt FROM @ss_online_sql;
        EXECUTE ss_online_stmt;
        DEALLOCATE PREPARE ss_online_stmt;
    ELSE
        IF p_CreateIndexForm = 2 THEN
            SET v_reason = 'the engine applies this change only by copying the table';
        END IF;
        IF p_TryInstant = 1 AND p_CreateIndexForm = 0
           AND ((v_maria = 1 AND SchemaSmith_ServerVersionNum() >= 1003) OR (v_maria = 0 AND SchemaSmith_ServerVersionPatchNum() >= 80012)) THEN
            instant_form: BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_errno = MYSQL_ERRNO, v_reason = MESSAGE_TEXT;
                    IF NOT (v_errno IN (1845, 1846) OR (v_errno = 4092 AND v_maria = 0)) THEN
                        RESIGNAL;
                    END IF;
                END;
                SET @ss_online_sql = CONCAT(p_Sql, ', ALGORITHM=INSTANT');
                PREPARE ss_online_stmt FROM @ss_online_sql;
                EXECUTE ss_online_stmt;
                DEALLOCATE PREPARE ss_online_stmt;
                SET p_Form = 'instant';
            END instant_form;

            -- MY-#7: each instant add or drop spends one of the table's row versions (64 to MySQL 9.0, 255 from 9.1),
            -- and at the cap the next change has to rebuild. Read through PREPARE: the column is 8.0.29+, and a
            -- procedure that names it does not compile below that.
            IF v_maria = 0 AND SchemaSmith_ServerVersionPatchNum() >= 80029 THEN
                SET v_cap = IF(SchemaSmith_ServerVersionNum() >= 901, 255, 64);
                IF v_errno = 4092 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  WARNING: ', p_TableName, ' has used all ', v_cap,
                                                    ' of its instant row versions; this change rebuilds it, which resets the count'));
                ELSEIF p_Form = 'instant' THEN
                    SET @ss_row_versions = NULL;
                    -- INNODB_TABLES needs PROCESS, which a deploy does not: without it the count is not read and no warning
                    -- is given. The change has already committed, so failing here would stop a deploy that has made it.
                    row_versions: BEGIN
                        DECLARE EXIT HANDLER FOR 1227 SET @ss_row_versions = NULL;
                        SET @ss_online_sql = CONCAT('SELECT MAX(TOTAL_ROW_VERSIONS) INTO @ss_row_versions FROM INFORMATION_SCHEMA.INNODB_TABLES WHERE LOWER(NAME) = LOWER(',
                                                    QUOTE(CONCAT(p_DatabaseName, '/', p_TableName)), ')');
                        PREPARE ss_online_stmt FROM @ss_online_sql;
                        EXECUTE ss_online_stmt;
                        DEALLOCATE PREPARE ss_online_stmt;
                    END row_versions;
                    IF @ss_row_versions >= v_cap - 8 THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  WARNING: ', p_TableName, ' has used ', @ss_row_versions, ' of its ', v_cap,
                                                        ' instant row versions; at ', v_cap, ' a column change rebuilds it, and a rebuild resets the count'));
                    END IF;
                END IF;
            END IF;
        END IF;

        IF p_Form IS NULL AND p_CreateIndexForm <> 2 THEN
            online_form: BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_errno = MYSQL_ERRNO, v_reason = MESSAGE_TEXT;
                    IF v_errno NOT IN (1845, 1846) THEN
                        RESIGNAL;
                    END IF;
                END;
                SET @ss_online_sql = CONCAT(p_Sql, v_sep, 'ALGORITHM=INPLACE', v_sep, 'LOCK=NONE');
                PREPARE ss_online_stmt FROM @ss_online_sql;
                EXECUTE ss_online_stmt;
                DEALLOCATE PREPARE ss_online_stmt;
                SET p_Form = 'online';
            END online_form;
        END IF;

        -- MariaDB 11.2+ copies a table without blocking writes (ALGORITHM=COPY, LOCK=NONE), which takes the changes
        -- INPLACE cannot, a column type change among them. Earlier MariaDB and MySQL refuse it (1846), so it is not asked.
        IF p_Form IS NULL AND v_maria = 1 AND SchemaSmith_ServerVersionNum() >= 1102 THEN
            copy_form: BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_errno = MYSQL_ERRNO, v_reason = MESSAGE_TEXT;
                    IF v_errno NOT IN (1845, 1846) THEN
                        RESIGNAL;
                    END IF;
                END;
                SET @ss_online_sql = CONCAT(p_Sql, IF(p_CreateIndexForm = 2, '', CONCAT(v_sep, 'ALGORITHM=COPY')), v_sep, 'LOCK=NONE');
                PREPARE ss_online_stmt FROM @ss_online_sql;
                EXECUTE ss_online_stmt;
                DEALLOCATE PREPARE ss_online_stmt;
                SET p_Form = 'online';
                SET v_copied = 1;
            END copy_form;
        END IF;

        IF p_Form IS NULL THEN
            IF p_Mode = 'REQUIRE' THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  OnlineApply is Require, and this cannot run online: ', p_Sql, ' (', v_reason, ')'));
                SET @ss_online_msg = LEFT(CONCAT('OnlineApply is Require: ', p_TableName, ' cannot change online (the line above says why)'), 128);
                SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = @ss_online_msg;
            END IF;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('    (online unavailable: ', v_reason, ')'));
            SET @ss_online_sql = p_Sql;
            PREPARE ss_online_stmt FROM @ss_online_sql;
            EXECUTE ss_online_stmt;
            DEALLOCATE PREPARE ss_online_stmt;
            SET p_Form = 'unavailable';
        ELSEIF p_Form = 'instant' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), '    (instant: ALGORITHM=INSTANT)');
        ELSEIF v_copied = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), '    (online: ALGORITHM=COPY, LOCK=NONE)');
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), '    (online: ALGORITHM=INPLACE, LOCK=NONE)');
        END IF;
    END IF;
END //

DELIMITER ;
