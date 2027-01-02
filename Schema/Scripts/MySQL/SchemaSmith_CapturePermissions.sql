-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_CapturePermissions//

-- Renders the grants a DROP takes off a routine, as the GRANT statements that put them back, one per grantee, as a
-- single-row result. The quench calls this before a script that drops its routine and
-- SchemaSmith_ReapplyPermissions with the result once the routine exists again. A table's grants need none of this:
-- MySQL keys them by name, so they survive a rename swap on their own.
--
-- Routine grants live only in mysql.procs_priv (INFORMATION_SCHEMA has no view of them). This routine runs with its
-- definer's rights (the installing account); when that account may not read the table the result is NULL and the run
-- says why, rather than failing a deploy over something it cannot see. A MariaDB role is a grantee with no host, named on its own: 'role'@'' is a user that does not exist.
--
-- MariaDB 13.1 added DENY, which a DROP also takes. Denies live only as JSON in mysql.global_priv, so they are read
-- there and put back first, before any grant. A deny that cannot be read is not shrugged off as a grant is: going on
-- would let the denied account call the routine, so the procedure refuses, and the quench then does not run the script.
-- The read uses only JSON functions every supported server parses (JSON_TABLE does not parse on the oldest), and no
-- dynamic SQL, which a DEFINER routine may not run; mysql.global_priv is read only in the 13.1 branch.
CREATE PROCEDURE SchemaSmith_CapturePermissions(
    IN p_Db VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Name VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Kind VARCHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
READS SQL DATA
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Script LONGTEXT DEFAULT NULL;
    DECLARE v_Denies LONGTEXT DEFAULT NULL;
    DECLARE v_Error TEXT DEFAULT NULL;
    DECLARE v_Errno INT DEFAULT 0;
    DECLARE v_UnknownDeny TINYINT DEFAULT 0;
    DECLARE v_Refusal VARCHAR(128) DEFAULT NULL;
    -- Before the handler below, which would otherwise swallow the refusal and read anyway.
    CALL SchemaSmith_RequireOwnDatabase(p_Db);
    -- Row by row, not one GROUP_CONCAT: that is cut at the session's group_concat_max_len (1,024 characters by default on
    -- MySQL), or fails there in strict mode, and either way grants were lost.
    BEGIN
        DECLARE v_GrantsDone TINYINT DEFAULT 0;
        DECLARE v_Grant TEXT;
        DECLARE c_Grants CURSOR FOR
            SELECT CONCAT('GRANT ',
                    CONCAT_WS(', ',
                      IF(FIND_IN_SET('Execute', pp.Proc_priv) > 0, 'EXECUTE', NULL),
                      IF(FIND_IN_SET('Alter Routine', pp.Proc_priv) > 0, 'ALTER ROUTINE', NULL)),
                    ' ON ', p_Kind, ' `', SchemaSmith_EscapeBackticks(p_Db), '`.`', SchemaSmith_EscapeBackticks(p_Name), '` TO ',
                    QUOTE(CONVERT(pp.User USING utf8mb4)), '',
                    IF(pp.Host = '' AND VERSION() LIKE '%MariaDB%', '', CONCAT('@', QUOTE(CONVERT(pp.Host USING utf8mb4)), '')),
                    IF(FIND_IN_SET('Grant', pp.Proc_priv) > 0, ' WITH GRANT OPTION', ''), ';')
              FROM mysql.procs_priv pp
             WHERE SchemaSmith_IdentifierKey(pp.Db) = SchemaSmith_IdentifierKey(p_Db)
               AND CONVERT(pp.Routine_name USING utf8mb4) COLLATE utf8mb4_general_ci = p_Name COLLATE utf8mb4_general_ci
               AND CONVERT(pp.Routine_type USING utf8mb4) COLLATE utf8mb4_general_ci = p_Kind COLLATE utf8mb4_general_ci
               AND (FIND_IN_SET('Execute', pp.Proc_priv) > 0 OR FIND_IN_SET('Alter Routine', pp.Proc_priv) > 0)
             ORDER BY pp.User, pp.Host;
        DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_GrantsDone = 1;
        DECLARE EXIT HANDLER FOR SQLEXCEPTION
        BEGIN
            GET DIAGNOSTICS CONDITION 1 v_Errno = MYSQL_ERRNO, v_Error = MESSAGE_TEXT;
            SET v_Script = NULL;
        END;
        OPEN c_Grants;
        grant_rows: LOOP
            FETCH c_Grants INTO v_Grant;
            IF v_GrantsDone = 1 THEN LEAVE grant_rows; END IF;
            SET v_Script = CONCAT_WS('\n', v_Script, v_Grant);
        END LOOP;
        CLOSE c_Grants;
    END;
    -- A missing right is named only for the errors a missing right raises; any other is the server's own words.
    -- A routine that does not exist yet has no grant to lose.
    IF v_Errno <> 0 AND EXISTS (SELECT 1 FROM information_schema.ROUTINES
                                 WHERE ROUTINE_SCHEMA = p_Db AND SchemaSmith_IdentifierKey(ROUTINE_SCHEMA) = SchemaSmith_IdentifierKey(p_Db)
                                   AND CONVERT(ROUTINE_NAME USING utf8mb4) COLLATE utf8mb4_general_ci = p_Name
                                   AND CONVERT(ROUTINE_TYPE USING utf8mb4) COLLATE utf8mb4_general_ci = p_Kind) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        VALUES (CONNECTION_ID(), CONCAT('WARNING: The grants on ', p_Kind, ' ', p_Name, ' could not be read (',
                IF(v_Errno IN (1044, 1045, 1142, 1143, 1227, 1370), 'SELECT on mysql.procs_priv is needed', v_Error),
                '), so they are lost when its script drops it. The account that installed the SchemaSmith helpers reads them.'));
    END IF;
    SET v_Errno = 0;

    IF p_Kind IN ('PROCEDURE', 'FUNCTION', 'PACKAGE', 'PACKAGE BODY') AND VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1301 THEN
        -- A routine that does not exist yet has no deny to lose: its first deploy reads none and is never refused.
        IF EXISTS (SELECT 1 FROM information_schema.ROUTINES
                    WHERE ROUTINE_SCHEMA = p_Db AND SchemaSmith_IdentifierKey(ROUTINE_SCHEMA) = SchemaSmith_IdentifierKey(p_Db)
                      AND CONVERT(ROUTINE_NAME USING utf8mb4) COLLATE utf8mb4_general_ci = p_Name
                      AND CONVERT(ROUTINE_TYPE USING utf8mb4) COLLATE utf8mb4_general_ci = p_Kind) THEN
            BEGIN
                DECLARE v_Done TINYINT DEFAULT 0;
                DECLARE v_User VARCHAR(128);
                DECLARE v_Host VARCHAR(255);
                DECLARE v_Priv LONGTEXT;
                DECLARE v_Index INT;
                DECLARE v_Count INT;
                DECLARE v_Path VARCHAR(32);
                DECLARE v_Bits BIGINT UNSIGNED;
                DECLARE c_Denies CURSOR FOR
                    SELECT CONVERT(User USING utf8mb4), CONVERT(Host USING utf8mb4), Priv FROM mysql.global_priv
                     WHERE JSON_CONTAINS_PATH(Priv, 'one', '$.denies') ORDER BY User, Host;
                DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_Done = 1;
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                    GET DIAGNOSTICS CONDITION 1 v_Errno = MYSQL_ERRNO, v_Error = MESSAGE_TEXT;
                OPEN c_Denies;
                deny_rows: LOOP
                    FETCH c_Denies INTO v_User, v_Host, v_Priv;
                    IF v_Done = 1 THEN LEAVE deny_rows; END IF;
                    SET v_Count = JSON_LENGTH(v_Priv, '$.denies'), v_Index = 0;
                    WHILE v_Index < v_Count DO
                        SET v_Path = CONCAT('$.denies[', v_Index, ']');
                        IF JSON_UNQUOTE(JSON_EXTRACT(v_Priv, CONCAT(v_Path, '.type'))) = LOWER(p_Kind)
                           AND SchemaSmith_IdentifierKey(JSON_UNQUOTE(JSON_EXTRACT(v_Priv, CONCAT(v_Path, '.db')))) = SchemaSmith_IdentifierKey(p_Db)
                           AND CONVERT(JSON_UNQUOTE(JSON_EXTRACT(v_Priv, CONCAT(v_Path, '."', LOWER(p_Kind), '"'))) USING utf8mb4) COLLATE utf8mb4_general_ci = p_Name THEN
                            SET v_Bits = JSON_EXTRACT(v_Priv, CONCAT(v_Path, '.bits'));
                            -- EXECUTE 1<<18, ALTER ROUTINE 1<<24, GRANT OPTION 1<<10: every privilege a routine takes.
                            IF (v_Bits & ~(262144 | 16777216 | 1024)) <> 0 THEN SET v_UnknownDeny = 1; END IF;
                            SET v_Denies = CONCAT_WS('\n', v_Denies, CONCAT('DENY ',
                                CONCAT_WS(', ', IF(v_Bits & 262144, 'EXECUTE', NULL), IF(v_Bits & 16777216, 'ALTER ROUTINE', NULL), IF(v_Bits & 1024, 'GRANT OPTION', NULL)),
                                ' ON ', p_Kind, ' `', SchemaSmith_EscapeBackticks(p_Db), '`.`', SchemaSmith_EscapeBackticks(p_Name), '` TO ',
                                QUOTE(v_User), IF(v_Host = '', '', CONCAT('@', QUOTE(v_Host))), ';'));
                        END IF;
                        SET v_Index = v_Index + 1;
                    END WHILE;
                END LOOP;
                CLOSE c_Denies;
            END;
            IF v_Errno <> 0 THEN
                SET v_Refusal = LEFT(CONCAT('Cannot read the denies on ', LEFT(p_Name, 48), ': ',
                    IF(v_Errno IN (1044, 1045, 1142, 1143, 1227, 1370), 'SELECT on mysql.global_priv is needed', v_Error)), 128);
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = v_Refusal;
            END IF;
            IF v_UnknownDeny = 1 THEN
                SET v_Refusal = CONCAT('A deny on ', LEFT(p_Name, 48), ' holds a privilege SchemaSmith cannot put back');
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = v_Refusal;
            END IF;
        END IF;
        SET v_Script = CONCAT_WS('\n', v_Denies, v_Script);
    END IF;

    SELECT v_Script AS Script;
END//

DELIMITER ;
