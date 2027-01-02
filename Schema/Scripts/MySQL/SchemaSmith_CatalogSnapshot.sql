-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Keyed snapshots of the target database's TABLES and COLUMNS rows. A caller refreshes one immediately before the
-- statement that reads it, so the read is as current as a direct catalog read. Only static columns are copied: a
-- cached statistic such as TABLES.AUTO_INCREMENT would make every deploy populate MySQL 8's statistics cache for the
-- whole schema.
--
-- Why a snapshot rather than a direct join: the catalog may spell a table differently from the package (and, on
-- MariaDB with lower_case_table_names=2, differently between TABLES and COLUMNS), so names must be compared through
-- their keys. A key function on every catalog row of a join is several times slower than a plain BINARY compare on
-- MySQL; one schema-filtered read into an indexed temp table, then a key-to-key join, is faster than either on every
-- engine. The schema filter keeps a case-insensitive utf8mb4 prefilter that the catalog can serve without a full
-- scan, and the key compare then decides exactly.

-- A catalog read never answers for a table another session's DDL holds. MySQL 8 waits for or reads through the lock; on
-- MariaDB and MySQL 5.7 the read skips the table (1684), sometimes with no error at all: its TABLES row stays, with its
-- detail (ENGINE and the rest) NULL, and it has no row in COLUMNS, PARTITIONS or any other view. Every table has at least
-- one COLUMNS row and one PARTITIONS row, so a table listed by name but absent from such a read was skipped, and a base
-- table whose ENGINE reads NULL was too (a view is the only kind whose ENGINE is NULL). Either raises 1684, which
-- SchemaQuench answers by waiting on that table's lock, as long as a lock wait would, and running the step again.

DELIMITER //

-- 1684 as the engine raises it. MESSAGE_TEXT is capped at 128 characters, so the names travel in session variables too.
DROP PROCEDURE IF EXISTS SchemaSmith_RaiseSkippedTable//

CREATE PROCEDURE SchemaSmith_RaiseSkippedTable(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                               IN p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    SET @ss_skipped_database = p_DatabaseName, @ss_skipped_table = p_TableName;
    SET @ss_msg = LEFT(CONCAT('Table ''', p_DatabaseName, '''.''', p_TableName,
                              ''' was skipped since its definition is being modified by concurrent DDL statement'), 128);
    SIGNAL SQLSTATE 'HY000' SET MYSQL_ERRNO = 1684, MESSAGE_TEXT = @ss_msg;
END //

-- Which table a whole-database read's skip is raised for, from the names it skipped in _SchemaSmith_SkipCandidates; NULL
-- when none needs to be waited for. A skipped table the deploy cannot act on is left out instead: one it neither declares
-- (by name or OldName) nor owns for its product, that has no foreign key into or out of a declared table (existing, in
-- InnoDB's dictionary, which is read without opening the held table; declared, in the package; or set aside), and that
-- no declared key references. Only the deploy says what it declares (@ss_skip_scope_product and @ss_skip_scope_db, set
-- with its parse); for any other caller, a database other than the one it parsed for, or a dictionary in mid-change,
-- every skip is waited for as before. Names are compared without regard to case, and a name the dictionary would spell
-- differently (anything but letters, digits, _ and $) is never left out, so a doubtful match waits.
-- Reading the dictionary needs PROCESS. Without it, whether a held table has a key into a declared one is not known, so
-- such a table is deferred: left out of the read and recorded in _SchemaSmith_DeferredSkips, for each step that acts on
-- what a key into a table depends on to settle before it acts (SchemaSmith_ResolveDeferredSkips).
-- The tables a key to or from decides whether a held table matters: every table the deploy can act on in this database.
-- The declared ones, a rename's source (its key points at a declared table once renamed) and every table the product owns
-- here, still declared or not (a drop by absence acts on it). Into _SchemaSmith_ProductTables, by lowercase name.
DROP PROCEDURE IF EXISTS SchemaSmith_FillProductTables//

CREATE PROCEDURE SchemaSmith_FillProductTables(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Db VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT LOWER(p_DatabaseName);
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ProductTables;
    CREATE TEMPORARY TABLE _SchemaSmith_ProductTables (Name VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    BEGIN
        -- No parse yet: only what the product owns.
        DECLARE CONTINUE HANDLER FOR 1146 BEGIN END;
        INSERT IGNORE INTO _SchemaSmith_ProductTables (Name)
        SELECT LOWER(SchemaSmith_StripBacktickWrapping(TableName)) FROM _SchemaSmith_Tables;
        INSERT IGNORE INTO _SchemaSmith_ProductTables (Name)
        SELECT LOWER(SchemaSmith_StripBacktickWrapping(OldName)) FROM _SchemaSmith_Tables WHERE COALESCE(OldName, '') <> '';
    END;
    INSERT IGNORE INTO _SchemaSmith_ProductTables (Name)
    SELECT LOWER(CONVERT(po.ObjectName USING utf8mb4)) FROM SchemaSmith_ProductOwnership po
     WHERE CONVERT(po.ProductName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(@ss_skip_scope_product USING utf8mb4) COLLATE utf8mb4_bin
       AND po.ObjectType = 'TABLE' AND (LOWER(CONVERT(po.ObjectSchema USING utf8mb4)) COLLATE utf8mb4_bin) = v_Db;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_FirstRelevantSkip//

CREATE PROCEDURE SchemaSmith_FirstRelevantSkip(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                               OUT p_Skipped VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin)
SQL SECURITY DEFINER
proc_body: BEGIN
    DECLARE v_DictRead TINYINT DEFAULT 1;
    DECLARE v_Parsed TINYINT DEFAULT 1;
    DECLARE v_KeysParsed TINYINT DEFAULT 1;
    DECLARE v_Db VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT LOWER(p_DatabaseName);
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    SELECT MIN(TABLE_NAME) INTO p_Skipped FROM _SchemaSmith_SkipCandidates;
    IF p_Skipped IS NULL OR @ss_skip_scope_product IS NULL OR @ss_skip_scope_db IS NULL
       OR (LOWER(CONVERT(@ss_skip_scope_db USING utf8mb4)) COLLATE utf8mb4_bin) <> v_Db OR v_Db NOT REGEXP '^[a-z0-9_]+$' THEN
        LEAVE proc_body;
    END IF;
    BEGIN
        DECLARE CONTINUE HANDLER FOR 1146 SET v_Parsed = 0;
        SELECT COUNT(*) INTO @ss_skip_parsed FROM _SchemaSmith_Tables;
    END;
    -- The parse's own first read (which declared tables are new) comes before the keys are parsed; every later read
    -- is taken after, and asks again.
    BEGIN
        DECLARE CONTINUE HANDLER FOR 1146 SET v_KeysParsed = 0;
        SELECT COUNT(*) INTO @ss_skip_parsed FROM _SchemaSmith_ForeignKeys;
    END;
    IF v_Parsed = 0 THEN
        LEAVE proc_body;
    END IF;

    -- The dictionary lists every database's keys and is read with the installer's rights: only rows of this database
    -- are copied, and the working table goes on every way out, an error included, so the caller is left nothing of it.
    dict_block: BEGIN
        DECLARE EXIT HANDLER FOR SQLEXCEPTION
        BEGIN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipFkDict;
            RESIGNAL;
        END;
        CALL SchemaSmith_FillProductTables(p_DatabaseName);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipFkDict;
        CREATE TEMPORARY TABLE _SchemaSmith_SkipFkDict (RowId INT AUTO_INCREMENT PRIMARY KEY, ForName VARCHAR(400) NOT NULL, RefName VARCHAR(400) NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
        BEGIN
            -- After the guard above: a handler in scope there would swallow its refusal.
            DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET v_DictRead = 0;
            SET @ss_fkdict_sql = CONCAT('INSERT INTO _SchemaSmith_SkipFkDict (ForName, RefName) SELECT LOWER(CONVERT(FOR_NAME USING utf8mb4)), LOWER(CONVERT(REF_NAME USING utf8mb4)) FROM INFORMATION_SCHEMA.',
                                        IF(VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 800, 'INNODB_FOREIGN', 'INNODB_SYS_FOREIGN'),
                                        ' WHERE LOWER(SUBSTRING_INDEX(FOR_NAME, ''/'', 1)) = ', QUOTE(v_Db), ' OR LOWER(SUBSTRING_INDEX(REF_NAME, ''/'', 1)) = ', QUOTE(v_Db));
            PREPARE ss_fkdict FROM @ss_fkdict_sql;
            EXECUTE ss_fkdict;
            DEALLOCATE PREPARE ss_fkdict;
        END;
        IF v_DictRead = 1
           AND EXISTS (SELECT 1 FROM _SchemaSmith_SkipFkDict
                        WHERE (SUBSTRING_INDEX(ForName, '/', 1) = v_Db OR SUBSTRING_INDEX(RefName, '/', 1) = v_Db)
                          AND (ForName LIKE '%#%' OR RefName LIKE '%#%' OR ForName LIKE '%@%' OR RefName LIKE '%@%')) THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipFkDict;
            LEAVE proc_body;
        END IF;
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_DeferredSkips (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_KnownRelevantSkips (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;

        -- One reference to each temporary table per statement, so each arm is its own statement.
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1 WHERE c.TABLE_NAME NOT REGEXP '^[A-Za-z0-9_$]+$';
        -- Found earlier in this session to have a key into a declared table.
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_KnownRelevantSkips k WHERE k.TABLE_NAME = c.TABLE_NAME);
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Tables t WHERE (LOWER(SchemaSmith_StripBacktickWrapping(t.TableName)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME));
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Tables t WHERE (LOWER(SchemaSmith_StripBacktickWrapping(t.OldName)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME));
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                        WHERE CONVERT(po.ProductName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(@ss_skip_scope_product USING utf8mb4) COLLATE utf8mb4_bin AND po.ObjectType = 'TABLE'
                          AND (LOWER(CONVERT(po.ObjectSchema USING utf8mb4)) COLLATE utf8mb4_bin) = v_Db AND (LOWER(CONVERT(po.ObjectName USING utf8mb4)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME));
        -- An existing key from the held table into a declared one, and from a declared table into the held one.
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_SkipFkDict d JOIN _SchemaSmith_ProductTables t
                         ON d.RefName = CONCAT(v_Db, '/', t.Name)
                        WHERE d.ForName = CONCAT(v_Db, '/', LOWER(c.TABLE_NAME)));
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_SkipFkDict d JOIN _SchemaSmith_ProductTables t
                         ON d.ForName = CONCAT(v_Db, '/', t.Name)
                        WHERE d.RefName = CONCAT(v_Db, '/', LOWER(c.TABLE_NAME)));
        IF v_KeysParsed = 1 THEN
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                        WHERE (LOWER(SchemaSmith_StripBacktickWrapping(f.RelatedTable)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME)
                          AND (COALESCE(f.RelatedTableSchema, '') = '' OR (LOWER(SchemaSmith_StripBacktickWrapping(f.RelatedTableSchema)) COLLATE utf8mb4_bin) = v_Db));
        END IF;
        UPDATE _SchemaSmith_SkipCandidates c SET c.Relevant = 1
         WHERE EXISTS (SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys s
                        WHERE SchemaSmith_SetAsideRunIsLive(s.SessionId) = 0
                          AND (((LOWER(CONVERT(s.ChildSchema USING utf8mb4)) COLLATE utf8mb4_bin) = v_Db AND (LOWER(CONVERT(s.ChildTable USING utf8mb4)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME))
                           OR ((LOWER(CONVERT(s.ParentSchema USING utf8mb4)) COLLATE utf8mb4_bin) = v_Db AND (LOWER(CONVERT(s.ParentTable USING utf8mb4)) COLLATE utf8mb4_bin) = LOWER(c.TABLE_NAME))));
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipFkDict;
    END dict_block;
    -- A table deferred by an earlier read (before the declared keys were parsed) that matters now is waited for, not deferred.
    DELETE d FROM _SchemaSmith_DeferredSkips d JOIN _SchemaSmith_SkipCandidates c ON c.TABLE_NAME = d.TABLE_NAME WHERE c.Relevant = 1;
    IF v_DictRead = 0 THEN
        INSERT IGNORE INTO _SchemaSmith_DeferredSkips (TABLE_NAME) SELECT TABLE_NAME FROM _SchemaSmith_SkipCandidates WHERE Relevant = 0;
    END IF;

    -- Every later catalog read of the database names these to leave them out, a condition on the name alone, which the
    -- server applies before it opens a table: without it, a read of the whole database waited for each of them (measured
    -- on MySQL 5.7 and MariaDB 10.2, 10.6 and 11.4). A name here is letters, digits, _ and $ only, so the list needs no quoting.
    -- Only once the declared keys are parsed: before that, a table the package's own key references reads as unrelated.
    IF v_KeysParsed = 1 THEN
        SET SESSION group_concat_max_len = CAST(GREATEST(@@SESSION.group_concat_max_len, 1000000) AS UNSIGNED);
        SELECT GROUP_CONCAT(TABLE_NAME ORDER BY TABLE_NAME), COUNT(*) INTO @ss_exempt_new, @ss_exempt_count FROM _SchemaSmith_SkipCandidates
         WHERE Relevant = 0 AND (@ss_exempt_held IS NULL OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0);
        -- A list cut short (past group_concat_max_len) could end in part of a name, which would leave out another table:
        -- then none of these is added, and each is waited for. A list past max_allowed_packet reads as NULL, the same.
        IF @ss_exempt_new IS NOT NULL
           AND CHAR_LENGTH(@ss_exempt_new) - CHAR_LENGTH(REPLACE(@ss_exempt_new, ',', '')) + 1 = @ss_exempt_count THEN
            SET @ss_exempt_held = CONCAT_WS(',', @ss_exempt_held, @ss_exempt_new);
        END IF;
    END IF;

    SELECT MIN(TABLE_NAME) INTO p_Skipped FROM _SchemaSmith_SkipCandidates WHERE Relevant = 1;
END //

-- Called by a step just before it acts on something a foreign key into a declared table depends on (a column dropped or
-- changed, a table dropped or rebuilt, a key or index replaced), and only then. Each table SchemaSmith_FirstRelevantSkip
-- deferred is read in one statement that opens it, so the read waits for another session's DDL on it as any statement
-- does (lock_wait_timeout) and then sees it whole. A table with a key into a declared table is waited for from then on
-- (_SchemaSmith_KnownRelevantSkips) and the skip is raised for it, so the step runs again on a full read; one without is
-- settled. A table still held past the lock wait refuses the step by name: what it would act on is not checked, in a
-- preview as in a deploy.
DROP PROCEDURE IF EXISTS SchemaSmith_ResolveDeferredSkips//

CREATE PROCEDURE SchemaSmith_ResolveDeferredSkips(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                  IN p_Action VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
proc_body: BEGIN
    DECLARE v_Name VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Outcome TINYINT;
    DECLARE v_Db VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT LOWER(p_DatabaseName);
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_DeferredSkips (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_KnownRelevantSkips (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    CALL SchemaSmith_FillProductTables(p_DatabaseName);
    SELECT MIN(TABLE_NAME) INTO v_Name FROM _SchemaSmith_DeferredSkips;
    WHILE v_Name IS NOT NULL DO
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        VALUES (CONNECTION_ID(), CONCAT('  Reading the foreign keys of ', v_Name, ' before ', p_Action,
                                        ': another session''s DDL had it, and without PROCESS its keys are read only by waiting for it. ',
                                        'Granting the account that installed the helpers PROCESS lets the deploy decide without waiting.'));
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredKeys;
        CREATE TEMPORARY TABLE _SchemaSmith_DeferredKeys (RowId INT AUTO_INCREMENT PRIMARY KEY, RefTable VARCHAR(128) NOT NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
        SET v_Outcome = 1;
        BEGIN
            -- 1205: still held past the lock wait. 1146: gone, so it has no keys.
            DECLARE EXIT HANDLER FOR 1205 SET v_Outcome = 2;
            DECLARE EXIT HANDLER FOR 1146 SET v_Outcome = 0;
            -- The derived table opens the held table, so the statement holds its metadata lock while the catalog is read.
            SET @ss_defer_sql = CONCAT('INSERT INTO _SchemaSmith_DeferredKeys (RefTable) SELECT CONVERT(k.REFERENCED_TABLE_NAME USING utf8mb4) FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE k',
                                       ' LEFT JOIN (SELECT 1 AS opened FROM ', SchemaSmith_SafeBacktickWrap(p_DatabaseName), '.', SchemaSmith_SafeBacktickWrap(v_Name),
                                       ' LIMIT 0) h ON 1 = 1 WHERE k.TABLE_SCHEMA = ? AND SchemaSmith_IdentifierKey(k.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@ss_defer_db) /*M! AND (@@lower_case_table_names = 2 OR k.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @ss_defer_db, LOWER(@ss_defer_db)) USING utf8mb3)) */',
                                       ' AND k.TABLE_NAME = ? AND k.REFERENCED_TABLE_SCHEMA = ? AND SchemaSmith_IdentifierKey(k.REFERENCED_TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@ss_defer_db)');
            SET @ss_defer_db = p_DatabaseName, @ss_defer_table = v_Name;
            PREPARE ss_defer FROM @ss_defer_sql;
            EXECUTE ss_defer USING @ss_defer_db, @ss_defer_table, @ss_defer_db;
            DEALLOCATE PREPARE ss_defer;
        END;
        IF v_Outcome = 2 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Could not check ', p_Action, ': ', v_Name, ' was still held by another session''s DDL past the lock wait, so its foreign keys ',
                                            'could not be read. Granting this account PROCESS lets the deploy read them without waiting.'));
            SET @ss_msg = LEFT(CONCAT('Could not check ', p_Action, ': ', v_Name, ' is held by another session; PROCESS reads its keys without waiting'), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        DELETE FROM _SchemaSmith_DeferredSkips WHERE TABLE_NAME = v_Name;
        IF v_Outcome = 1 AND EXISTS (SELECT 1 FROM _SchemaSmith_DeferredKeys k JOIN _SchemaSmith_ProductTables t
                                       ON t.Name = LOWER(k.RefTable)) THEN
            INSERT IGNORE INTO _SchemaSmith_KnownRelevantSkips (TABLE_NAME) VALUES (v_Name);
            -- Read from here on: its keys matter.
            SET @ss_exempt_held = NULLIF(TRIM(BOTH ',' FROM REPLACE(CONCAT(',', @ss_exempt_held, ','), CONCAT(',', v_Name, ','), ',')), '');
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredKeys;
            CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Name);
        END IF;
        SELECT MIN(TABLE_NAME) INTO v_Name FROM _SchemaSmith_DeferredSkips;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredKeys;
END //

-- Ends what a caller declared for SchemaSmith_FirstRelevantSkip, and what it found: from here every held table is waited for.
DROP PROCEDURE IF EXISTS SchemaSmith_ClearSkipScope//

CREATE PROCEDURE SchemaSmith_ClearSkipScope()
SQL SECURITY INVOKER
BEGIN
    SET @ss_skip_scope_product = NULL, @ss_skip_scope_db = NULL, @ss_exempt_held = NULL;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredSkips;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KnownRelevantSkips;
END //

-- A preview of a step that a deploy runs without first reading a held table's keys (the engine refuses the statement
-- over one, and the deploy reads them then) says what it did not check, rather than waiting where the deploy would not.
DROP PROCEDURE IF EXISTS SchemaSmith_NoteDeferredSkips//

CREATE PROCEDURE SchemaSmith_NoteDeferredSkips(IN p_Action VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY INVOKER
BEGIN
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_DeferredSkips (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    SELECT CONNECTION_ID(), CONCAT('  Not checked in this preview: whether ', TABLE_NAME, ', held by another session''s DDL, has a foreign key that ',
                                   p_Action, ' depends on. The deploy reads it if the engine refuses the change; granting PROCESS lets a preview read it too.')
      FROM _SchemaSmith_DeferredSkips ORDER BY TABLE_NAME;
    -- Counted, so the preview is never read as clean (exit code 1, and a notChecked row in the summary).
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'foreign keys', TABLE_NAME, 'notChecked', p_Action FROM _SchemaSmith_DeferredSkips ORDER BY TABLE_NAME;
END //

-- Fills _SchemaSmith_SkipCandidates for SchemaSmith_FirstRelevantSkip.
DROP PROCEDURE IF EXISTS SchemaSmith_NewSkipCandidates//

CREATE PROCEDURE SchemaSmith_NewSkipCandidates()
SQL SECURITY DEFINER
BEGIN
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipCandidates;
    CREATE TEMPORARY TABLE _SchemaSmith_SkipCandidates (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, Relevant TINYINT NOT NULL DEFAULT 0)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
END //

-- What the server does with a held table depends on the columns a TABLES read asks for, measured on MariaDB and MySQL 5.7:
-- names alone it lists without opening anything; a column it reads from the table's definition (TABLE_TYPE, ENGINE,
-- TABLE_COLLATION, TABLE_COMMENT) drops the held table's row without a word; a column that needs the table open
-- (ROW_FORMAT, CREATE_TIME) keeps the row, with the rest NULL and the 1684 text in TABLE_COMMENT. So a skipped table is
-- found by reading the names and the types separately: a name with no type was skipped.

-- Lists the target schema's tables by name and by type, into _SchemaSmith_SkipNames, and raises for one the type read
-- skipped. Leaves the list for the caller: TABLE_TYPE is NULL only for a table that was raised for, or one the deploy
-- cannot act on (SchemaSmith_FirstRelevantSkip), which is left out of it.
DROP PROCEDURE IF EXISTS SchemaSmith_ListTablesOrRaise//

CREATE PROCEDURE SchemaSmith_ListTablesOrRaise(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_Skipped VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipNames;
    CREATE TEMPORARY TABLE _SchemaSmith_SkipNames (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TABLE_TYPE VARCHAR(64) DEFAULT NULL,
        PRIMARY KEY (TABLE_NAME)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_SkipNames (TableKey, TABLE_NAME)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), TABLE_NAME
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipTypes;
    CREATE TEMPORARY TABLE _SchemaSmith_SkipTypes (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, TABLE_TYPE VARCHAR(64) DEFAULT NULL)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_SkipTypes (TABLE_NAME, TABLE_TYPE)
    SELECT TABLE_NAME, TABLE_TYPE
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    UPDATE _SchemaSmith_SkipNames n JOIN _SchemaSmith_SkipTypes t ON t.TABLE_NAME = n.TABLE_NAME SET n.TABLE_TYPE = t.TABLE_TYPE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipTypes;
    -- A table SchemaQuench found it cannot open at all (a lost tablespace, an engine no longer loaded) is not a skip.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    CALL SchemaSmith_NewSkipCandidates();
    INSERT INTO _SchemaSmith_SkipCandidates (TABLE_NAME) SELECT n.TABLE_NAME FROM _SchemaSmith_SkipNames n
     WHERE n.TABLE_TYPE IS NULL AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = n.TABLE_NAME);
    CALL SchemaSmith_FirstRelevantSkip(p_DatabaseName, v_Skipped);
    DELETE n FROM _SchemaSmith_SkipNames n JOIN _SchemaSmith_SkipCandidates k ON k.TABLE_NAME = n.TABLE_NAME WHERE k.Relevant = 0 AND v_Skipped IS NULL;
    IF v_Skipped IS NOT NULL THEN
        CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Skipped);
    END IF;
END //

-- Raises for the first table the caller's read skipped. _SchemaSmith_SeenTables holds the keys of the tables that read
-- returned; with p_EveryTableHasRows = 1 (COLUMNS, PARTITIONS: every table has a row in each) a table other than a view
-- missing from it was skipped.
DROP PROCEDURE IF EXISTS SchemaSmith_RaiseIfTablesSkipped//

CREATE PROCEDURE SchemaSmith_RaiseIfTablesSkipped(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                  IN p_EveryTableHasRows TINYINT)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Skipped VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_SeenTables (TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    CALL SchemaSmith_ListTablesOrRaise(p_DatabaseName);
    IF p_EveryTableHasRows = 1 THEN
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
        CALL SchemaSmith_NewSkipCandidates();
        INSERT INTO _SchemaSmith_SkipCandidates (TABLE_NAME)
        SELECT k.TABLE_NAME
          FROM _SchemaSmith_SkipNames k
         WHERE k.TABLE_TYPE NOT IN ('VIEW', 'SYSTEM VIEW', 'TEMPORARY')
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_SeenTables s WHERE s.TableKey = k.TableKey)
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = k.TABLE_NAME);
        CALL SchemaSmith_FirstRelevantSkip(p_DatabaseName, v_Skipped);
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipNames;
    IF v_Skipped IS NOT NULL THEN
        CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Skipped);
    END IF;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_SnapshotCatalogTables//

CREATE PROCEDURE SchemaSmith_SnapshotCatalogTables(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_Skipped VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CatTables;
    CREATE TEMPORARY TABLE _SchemaSmith_CatTables (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TABLE_TYPE VARCHAR(64) DEFAULT NULL,
        ENGINE VARCHAR(64) DEFAULT NULL,
        ROW_FORMAT VARCHAR(20) DEFAULT NULL,
        TABLE_COLLATION VARCHAR(64) DEFAULT NULL,
        CREATE_OPTIONS VARCHAR(2048) DEFAULT NULL,
        TABLE_COMMENT TEXT DEFAULT NULL,
        KEY ix_cattables_key (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- IGNORE: under strict mode a held table's skip (1684, a warning) would abort the whole read; kept a warning, the table
    -- is found missing below and waited for or left out.
    INSERT IGNORE INTO _SchemaSmith_CatTables (TableKey, TABLE_NAME, TABLE_TYPE, ENGINE, ROW_FORMAT, TABLE_COLLATION, CREATE_OPTIONS, TABLE_COMMENT)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), TABLE_NAME, TABLE_TYPE, ENGINE, ROW_FORMAT, TABLE_COLLATION, CREATE_OPTIONS, TABLE_COMMENT
      FROM INFORMATION_SCHEMA.TABLES
     -- MariaDB 11.2+ also lists the session's own temporary tables here.
     WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND TABLE_TYPE <> 'TEMPORARY';

    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    CALL SchemaSmith_NewSkipCandidates();
    INSERT INTO _SchemaSmith_SkipCandidates (TABLE_NAME) SELECT c.TABLE_NAME FROM _SchemaSmith_CatTables c
     WHERE c.ENGINE IS NULL AND COALESCE(c.TABLE_TYPE, '') NOT IN ('VIEW', 'SYSTEM VIEW')
       AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = c.TABLE_NAME);
    CALL SchemaSmith_FirstRelevantSkip(p_DatabaseName, v_Skipped);
    -- A table left out is dropped from the snapshot: its row would read as a table with no engine.
    DELETE c FROM _SchemaSmith_CatTables c JOIN _SchemaSmith_SkipCandidates k ON k.TABLE_NAME = c.TABLE_NAME WHERE k.Relevant = 0 AND v_Skipped IS NULL;
    IF v_Skipped IS NOT NULL THEN
        CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Skipped);
    END IF;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_SnapshotCatalogColumns//

CREATE PROCEDURE SchemaSmith_SnapshotCatalogColumns(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CatColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_CatColumns (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        COLUMN_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ORDINAL_POSITION BIGINT UNSIGNED DEFAULT NULL,
        COLUMN_DEFAULT LONGTEXT DEFAULT NULL,
        IS_NULLABLE VARCHAR(3) DEFAULT NULL,
        DATA_TYPE LONGTEXT DEFAULT NULL,
        COLUMN_TYPE LONGTEXT DEFAULT NULL,
        CHARACTER_SET_NAME VARCHAR(64) DEFAULT NULL,
        COLLATION_NAME VARCHAR(64) DEFAULT NULL,
        COLUMN_KEY VARCHAR(3) DEFAULT NULL,
        EXTRA VARCHAR(256) DEFAULT NULL,
        COLUMN_COMMENT TEXT DEFAULT NULL,
        GENERATION_EXPRESSION LONGTEXT DEFAULT NULL,
        KEY ix_catcolumns_key (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- IGNORE, as for the TABLES snapshot above: a held table is then found missing by SchemaSmith_RaiseIfTablesSkipped.
    INSERT IGNORE INTO _SchemaSmith_CatColumns (TableKey, ColumnKey, TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION, COLUMN_DEFAULT, IS_NULLABLE,
                                         DATA_TYPE, COLUMN_TYPE, CHARACTER_SET_NAME, COLLATION_NAME, COLUMN_KEY, EXTRA, COLUMN_COMMENT,
                                         GENERATION_EXPRESSION)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), SchemaSmith_NameKeyCI(COLUMN_NAME), TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION,
           COLUMN_DEFAULT, IS_NULLABLE, DATA_TYPE, COLUMN_TYPE, CHARACTER_SET_NAME, COLLATION_NAME, COLUMN_KEY, EXTRA, COLUMN_COMMENT,
           GENERATION_EXPRESSION
      FROM INFORMATION_SCHEMA.COLUMNS
     WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SeenTables;
    CREATE TEMPORARY TABLE _SchemaSmith_SeenTables (TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    INSERT IGNORE INTO _SchemaSmith_SeenTables (TableKey) SELECT TableKey FROM _SchemaSmith_CatColumns;
    CALL SchemaSmith_RaiseIfTablesSkipped(p_DatabaseName, 1);
END //

-- Waits for a table another session's DDL holds, with a plain read that touches no rows: it waits on the table's metadata
-- lock as long as any lock wait lasts (lock_wait_timeout, 1205 past it). p_Found: 1 the table is there, 0 it does not exist
-- (1146), 2 a view whose tables are gone (1356), which exists but is not a table. The only read that may say "absent":
-- while a copying ALTER swaps a table in, it is in no catalog view for an instant, by any name or shape of read (measured
-- on MariaDB and MySQL 5.7), where this read waits for the swap to finish. No transaction is opened, so a caller's own
-- transaction is never ended by one; nothing read afterwards is trusted to say a table is absent, either. A DO, not a
-- SELECT: it sends the caller no result set (a caller reading this procedure's results reads its own), and the query
-- cache (on by default in MariaDB 10.2) never answers one, so it always opens the table.
DROP PROCEDURE IF EXISTS SchemaSmith_WaitForTable//

CREATE PROCEDURE SchemaSmith_WaitForTable(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                          IN p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                          OUT p_Found TINYINT)
SQL SECURITY DEFINER
BEGIN
    DECLARE CONTINUE HANDLER FOR 1146 SET p_Found = 0;
    DECLARE CONTINUE HANDLER FOR 1356 SET p_Found = 2;
    SET p_Found = 1;
    SET @ss_wait_sql = CONCAT('DO (SELECT 1 FROM ', SchemaSmith_SafeBacktickWrap(p_DatabaseName), '.', SchemaSmith_SafeBacktickWrap(p_TableName), ' LIMIT 0)');
    -- PREPARE opens the table, so it is what waits, and what fails for a table that is not there.
    PREPARE ss_wait_stmt FROM @ss_wait_sql;
    IF p_Found = 1 THEN
        EXECUTE ss_wait_stmt;
        DEALLOCATE PREPARE ss_wait_stmt;
    END IF;
END //

-- Whether a base table (MariaDB's system-versioned tables included) exists, for a step that decides from one table.
-- Absent only when SchemaSmith_WaitForTable says so. Found, its type is read from the catalog straight after; a read that
-- then misses it (another session's DDL between the two) is tried again after another wait, and raises the skip rather
-- than answering if it keeps missing.
DROP PROCEDURE IF EXISTS SchemaSmith_BaseTableExists//

CREATE PROCEDURE SchemaSmith_BaseTableExists(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             IN p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                             OUT p_Exists TINYINT)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_TableName);
    DECLARE v_Found TINYINT;
    DECLARE v_Type VARCHAR(64) DEFAULT NULL;
    DECLARE v_Try INT DEFAULT 0;

    SET p_Exists = 0;
    read_type: WHILE v_Try < 5 DO
        SET v_Try = v_Try + 1;
        CALL SchemaSmith_WaitForTable(p_DatabaseName, p_TableName, v_Found);
        IF v_Found <> 1 THEN
            LEAVE read_type;
        END IF;
        SELECT MAX(TABLE_TYPE) INTO v_Type
          FROM INFORMATION_SCHEMA.TABLES
         WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */;
        IF v_Type IS NOT NULL THEN
            SET p_Exists = IF(v_Type IN ('BASE TABLE', 'SYSTEM VERSIONED'), 1, 0);
            LEAVE read_type;
        END IF;
    END WHILE;
    IF v_Found = 1 AND v_Type IS NULL THEN
        CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, p_TableName);
    END IF;
END //

-- Nothing acts on "this table is absent" (a create, a delete of its records) on the strength of a catalog read: each name
-- in _SchemaSmith_AbsentNames is confirmed absent by SchemaSmith_BaseTableExists, which waits for the table if another
-- session's DDL holds it, and a table found after all raises the skip, so the step runs again on a fresh read.
DROP PROCEDURE IF EXISTS SchemaSmith_ConfirmAbsent//

CREATE PROCEDURE SchemaSmith_ConfirmAbsent(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Id INT;
    DECLARE v_Name VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Exists TINYINT;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    SELECT MIN(RowId) INTO v_Id FROM _SchemaSmith_AbsentNames;
    WHILE v_Id IS NOT NULL DO
        SELECT TABLE_NAME INTO v_Name FROM _SchemaSmith_AbsentNames WHERE RowId = v_Id;
        CALL SchemaSmith_BaseTableExists(p_DatabaseName, v_Name, v_Exists);
        IF v_Exists = 1 THEN
            CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Name);
        END IF;
        SELECT MIN(RowId) INTO v_Id FROM _SchemaSmith_AbsentNames WHERE RowId > v_Id;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AbsentNames;
END //

-- Which of the tables listed in _SchemaSmith_LockTables are partitioned, for a guard that refuses to drop one, into
-- _SchemaSmith_CatPartitioned. A refusal must not rest on a read that can skip, so each table is first waited for
-- (SchemaSmith_WaitForTable) and a table that turns out not to exist is left out; then every table has a PARTITIONS row,
-- an unpartitioned one a single row, so one the read still misses (another session's DDL came back between) raises the
-- skip and is never read as unpartitioned.
DROP PROCEDURE IF EXISTS SchemaSmith_PartitionedAfterWait//

CREATE PROCEDURE SchemaSmith_PartitionedAfterWait(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_Id INT;
    DECLARE v_Name VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Found TINYINT;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CatPartitioned;
    CREATE TEMPORARY TABLE _SchemaSmith_CatPartitioned (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        Partitioned TINYINT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    SELECT MIN(RowId) INTO v_Id FROM _SchemaSmith_LockTables;
    WHILE v_Id IS NOT NULL DO
        SELECT TABLE_NAME INTO v_Name FROM _SchemaSmith_LockTables WHERE RowId = v_Id;
        CALL SchemaSmith_WaitForTable(p_DatabaseName, v_Name, v_Found);
        IF v_Found <> 1 THEN
            DELETE FROM _SchemaSmith_LockTables WHERE RowId = v_Id;
        END IF;
        SELECT MIN(RowId) INTO v_Id FROM _SchemaSmith_LockTables WHERE RowId > v_Id;
    END WHILE;
    IF EXISTS (SELECT 1 FROM _SchemaSmith_LockTables) THEN
        INSERT INTO _SchemaSmith_CatPartitioned (TableKey, Partitioned)
        SELECT SchemaSmith_IdentifierKey(ip.TABLE_NAME), MAX(ip.PARTITION_NAME IS NOT NULL)
          FROM INFORMATION_SCHEMA.PARTITIONS ip
         WHERE ip.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR ip.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(ip.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(ip.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR ip.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
         GROUP BY SchemaSmith_IdentifierKey(ip.TABLE_NAME);
        DELETE p FROM _SchemaSmith_CatPartitioned p
         WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_LockTables l WHERE SchemaSmith_IdentifierKey(l.TABLE_NAME) = p.TableKey);
        SET v_Name = NULL;
        SELECT MIN(l.TABLE_NAME) INTO v_Name FROM _SchemaSmith_LockTables l
         WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_CatPartitioned p WHERE p.TableKey = SchemaSmith_IdentifierKey(l.TABLE_NAME));
        IF v_Name IS NOT NULL THEN
            CALL SchemaSmith_RaiseSkippedTable(p_DatabaseName, v_Name);
        END IF;
    END IF;
END //

-- ModifiedTableQuench's column passes, from its rebuild point on: the COLUMNS snapshot without the tables a preview
-- elected for a rebuild (_SchemaSmith_PreviewRebuilt, empty outside WhatIf). A real run rebuilds them first, so their
-- live columns already match and no pass finds anything; a preview has not, and would otherwise list the in-place
-- changes the rebuild replaces.
DROP PROCEDURE IF EXISTS SchemaSmith_SnapshotQuenchColumns//

CREATE PROCEDURE SchemaSmith_SnapshotQuenchColumns(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    DELETE c FROM _SchemaSmith_CatColumns c JOIN _SchemaSmith_PreviewRebuilt r ON r.TableKey = c.TableKey;
END //

-- MySQL 8 serves TABLES.AUTO_INCREMENT and the other table statistics from a server-wide cache that lives for
-- information_schema_stats_expiry (24 hours by default), so a read can return a value from before the table was dropped,
-- re-created or truncated. A caller that decides something from a statistic brackets the read with these two. The
-- variable does not exist on MySQL 5.7 or MariaDB, which have no such cache, so it is reached only through PREPARE
-- under a handler: naming it in the body would fail the CREATE there.

DROP PROCEDURE IF EXISTS SchemaSmith_BypassStatisticsCache//

CREATE PROCEDURE SchemaSmith_BypassStatisticsCache()
SQL SECURITY DEFINER
BEGIN
    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET @ss_saved_stats_expiry = NULL;
    SET @ss_saved_stats_expiry = NULL;
    SET @ss_stats_sql = 'SELECT @@SESSION.information_schema_stats_expiry INTO @ss_saved_stats_expiry';
    PREPARE ss_stats_cache FROM @ss_stats_sql;
    EXECUTE ss_stats_cache;
    DEALLOCATE PREPARE ss_stats_cache;
    IF @ss_saved_stats_expiry IS NOT NULL THEN
        SET @ss_stats_sql = 'SET SESSION information_schema_stats_expiry = 0';
        PREPARE ss_stats_cache FROM @ss_stats_sql;
        EXECUTE ss_stats_cache;
        DEALLOCATE PREPARE ss_stats_cache;
    END IF;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_RestoreStatisticsCache//

CREATE PROCEDURE SchemaSmith_RestoreStatisticsCache()
SQL SECURITY DEFINER
BEGIN
    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET @ss_saved_stats_expiry = NULL;
    IF @ss_saved_stats_expiry IS NOT NULL THEN
        -- A number, whatever the session variable holds: a caller sets user variables, and this statement runs with the
        -- definer's rights, so text there would be SQL (a SET can assign global variables too).
        SET @ss_stats_sql = CONCAT('SET SESSION information_schema_stats_expiry = ', CAST(@ss_saved_stats_expiry AS UNSIGNED));
        PREPARE ss_stats_cache FROM @ss_stats_sql;
        EXECUTE ss_stats_cache;
        DEALLOCATE PREPARE ss_stats_cache;
        SET @ss_saved_stats_expiry = NULL;
    END IF;
END //

-- Marks the declared renames that are ready to run: the old name is in the catalog and the new one is not. Split into
-- an insert and a delete because a statement may not read the same temporary table twice.

-- Which declared renames run, and in which order. SchemaSmith_StartRenamePlan makes the list; the caller adds a row for each
-- rename whose old name is in use, with Pass 1 where the new name is free and NULL where it is not. SchemaSmith_OrderRenames
-- gives each rename onto a name the pass before freed the next pass, and removes what is left: both names in use, or names
-- that exchange. _SchemaSmith_RenameFreed then holds the names the renames free.
DROP PROCEDURE IF EXISTS SchemaSmith_StartRenamePlan//

CREATE PROCEDURE SchemaSmith_StartRenamePlan()
SQL SECURITY DEFINER
BEGIN
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenamePlan;
    CREATE TEMPORARY TABLE _SchemaSmith_RenamePlan (
        RowId INT NOT NULL PRIMARY KEY,
        ScopeKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NewKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        Pass INT DEFAULT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameFreed;
    CREATE TEMPORARY TABLE _SchemaSmith_RenameFreed (
        ScopeKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        Pass INT NOT NULL,
        PRIMARY KEY (ScopeKey, OldKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_OrderRenames//

CREATE PROCEDURE SchemaSmith_OrderRenames()
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Pass INT DEFAULT 1;
    WHILE EXISTS (SELECT 1 FROM _SchemaSmith_RenamePlan WHERE Pass = v_Pass) DO
        INSERT IGNORE INTO _SchemaSmith_RenameFreed (ScopeKey, OldKey, Pass)
        SELECT ScopeKey, OldKey, Pass FROM _SchemaSmith_RenamePlan WHERE Pass = v_Pass;
        DELETE p FROM _SchemaSmith_RenamePlan p
          JOIN _SchemaSmith_RenameFreed f ON f.ScopeKey = p.ScopeKey AND f.OldKey = p.OldKey
         WHERE p.Pass IS NULL;
        UPDATE _SchemaSmith_RenamePlan p
          JOIN _SchemaSmith_RenameFreed f ON f.ScopeKey = p.ScopeKey AND f.OldKey = p.NewKey AND f.Pass = v_Pass
           SET p.Pass = v_Pass + 1
         WHERE p.Pass IS NULL;
        SET v_Pass = v_Pass + 1;
    END WHILE;
    DELETE FROM _SchemaSmith_RenamePlan WHERE Pass IS NULL;
END //

-- The table renames still to come, from the tables in _SchemaSmith_CatTables: in _SchemaSmith_TableRenameReady with their
-- order, and in _SchemaSmith_TableNamesReused each table declared under a name they free.
DROP PROCEDURE IF EXISTS SchemaSmith_PlanTableRenames//

CREATE PROCEDURE SchemaSmith_PlanTableRenames()
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_StartRenamePlan();
    INSERT INTO _SchemaSmith_RenamePlan (RowId, ScopeKey, OldKey, NewKey, Pass)
    SELECT t.RowId, '', t.OldNameKey, t.TableKey, 1 FROM _SchemaSmith_Tables t
     WHERE t.OldName IS NOT NULL AND t.NewTable = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables ist WHERE ist.TableKey = t.OldNameKey);
    UPDATE _SchemaSmith_RenamePlan p
      JOIN _SchemaSmith_CatTables ist ON ist.TableKey = p.NewKey
       SET p.Pass = NULL;
    CALL SchemaSmith_OrderRenames();

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenameReady;
    CREATE TEMPORARY TABLE _SchemaSmith_TableRenameReady (RowId INT NOT NULL PRIMARY KEY, Pass INT NOT NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC;
    INSERT INTO _SchemaSmith_TableRenameReady (RowId, Pass) SELECT RowId, Pass FROM _SchemaSmith_RenamePlan;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableNamesReused;
    CREATE TEMPORARY TABLE _SchemaSmith_TableNamesReused (RowId INT NOT NULL PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC;
    INSERT INTO _SchemaSmith_TableNamesReused (RowId)
    SELECT t.RowId FROM _SchemaSmith_Tables t
      JOIN _SchemaSmith_RenameFreed f ON f.ScopeKey = '' AND f.OldKey = t.TableKey
      LEFT JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
     WHERE r.RowId IS NULL;
END //

-- Names that the package renames in a circle (a from b while b comes from a): left alone, each object would take the
-- other's shape and keep its own rows. Read from the package only, so a first deploy is refused as the second would be.
DROP PROCEDURE IF EXISTS SchemaSmith_RefuseRenameCircles//

CREATE PROCEDURE SchemaSmith_RefuseRenameCircles()
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Found INT DEFAULT 1;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameCircles;
    CREATE TEMPORARY TABLE _SchemaSmith_RenameCircles (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        ScopeKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NewKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        Label TEXT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameCircleNames;
    CREATE TEMPORARY TABLE _SchemaSmith_RenameCircleNames (
        ScopeKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NameKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (ScopeKey, NameKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;

    INSERT INTO _SchemaSmith_RenameCircles (ScopeKey, OldKey, NewKey, Label)
    SELECT '', OldNameKey, TableKey, CONCAT('table ', SchemaSmith_StripBacktickWrapping(TableName), ' from ', SchemaSmith_StripBacktickWrapping(OldName))
      FROM _SchemaSmith_Tables WHERE OldName IS NOT NULL AND OldNameKey <> TableKey;
    INSERT INTO _SchemaSmith_RenameCircles (ScopeKey, OldKey, NewKey, Label)
    SELECT TableKey, OldNameKey, ColumnKey, CONCAT('column ', SchemaSmith_StripBacktickWrapping(TableName), '.', SchemaSmith_StripBacktickWrapping(ColumnName),
                                                   ' from ', SchemaSmith_StripBacktickWrapping(OldName))
      FROM _SchemaSmith_Columns WHERE OldName IS NOT NULL AND OldNameKey <> ColumnKey;
    -- A rename that no other leads to, or that leads to no other, is in no circle; what is left when none goes is.
    WHILE v_Found > 0 DO
        DELETE FROM _SchemaSmith_RenameCircleNames;
        INSERT IGNORE INTO _SchemaSmith_RenameCircleNames (ScopeKey, NameKey) SELECT ScopeKey, NewKey FROM _SchemaSmith_RenameCircles;
        DELETE r FROM _SchemaSmith_RenameCircles r
          LEFT JOIN _SchemaSmith_RenameCircleNames n ON n.ScopeKey = r.ScopeKey AND n.NameKey = r.OldKey
         WHERE n.NameKey IS NULL;
        SET v_Found = ROW_COUNT();
        DELETE FROM _SchemaSmith_RenameCircleNames;
        INSERT IGNORE INTO _SchemaSmith_RenameCircleNames (ScopeKey, NameKey) SELECT ScopeKey, OldKey FROM _SchemaSmith_RenameCircles;
        DELETE r FROM _SchemaSmith_RenameCircles r
          LEFT JOIN _SchemaSmith_RenameCircleNames n ON n.ScopeKey = r.ScopeKey AND n.NameKey = r.NewKey
         WHERE n.NameKey IS NULL;
        SET v_Found = v_Found + ROW_COUNT();
    END WHILE;
    DROP TEMPORARY TABLE _SchemaSmith_RenameCircleNames;

    IF EXISTS (SELECT 1 FROM _SchemaSmith_RenameCircles) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  The package renames in a circle: ', GROUP_CONCAT(Label ORDER BY ScopeKey, NewKey SEPARATOR ', '),
                                       '. No order of renames gets there, so nothing is changed. If the names are still to change, take two deploys: give one of them a third name in the first. If they are right already, take the OldName entries out.')
          FROM _SchemaSmith_RenameCircles;
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'The package renames in a circle. Use a third name, or take the OldName entries out; see the deploy log.';
    END IF;
    DROP TEMPORARY TABLE _SchemaSmith_RenameCircles;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_MarkTableRenames//

CREATE PROCEDURE SchemaSmith_MarkTableRenames(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    CALL SchemaSmith_PlanTableRenames();
END //

DROP PROCEDURE IF EXISTS SchemaSmith_MarkColumnRenames//

-- Column renames also cover a column the server holds under a spelling that differs from the package's only in
-- case: the engine treats it as the same column, so it is renamed to the package's spelling rather than left
-- alone, and extraction then round-trips the package. LiveName is the catalog's spelling of the column to rename, Pass its
-- place in the order; _SchemaSmith_ColNamesReused holds each column declared under a name the renames free.
CREATE PROCEDURE SchemaSmith_MarkColumnRenames(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColRenameReady;
    CREATE TEMPORARY TABLE _SchemaSmith_ColRenameReady (
        RowId INT NOT NULL PRIMARY KEY,
        LiveName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        Pass INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;

    CALL SchemaSmith_StartRenamePlan();
    INSERT INTO _SchemaSmith_RenamePlan (RowId, ScopeKey, OldKey, NewKey, Pass)
    SELECT c.RowId, c.TableKey, c.OldNameKey, c.ColumnKey, 1 FROM _SchemaSmith_Columns c
     WHERE c.OldName IS NOT NULL
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns isc WHERE isc.TableKey = c.TableKey AND isc.ColumnKey = c.OldNameKey);
    UPDATE _SchemaSmith_RenamePlan p
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = p.ScopeKey AND isc.ColumnKey = p.NewKey
       SET p.Pass = NULL;
    CALL SchemaSmith_OrderRenames();

    INSERT IGNORE INTO _SchemaSmith_ColRenameReady (RowId, LiveName, Pass)
    SELECT p.RowId, isc.COLUMN_NAME, p.Pass FROM _SchemaSmith_RenamePlan p
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = p.ScopeKey AND isc.ColumnKey = p.OldKey;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColNamesReused;
    CREATE TEMPORARY TABLE _SchemaSmith_ColNamesReused (RowId INT NOT NULL PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC;
    INSERT INTO _SchemaSmith_ColNamesReused (RowId)
    SELECT c.RowId FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_RenameFreed f ON f.ScopeKey = c.TableKey AND f.OldKey = c.ColumnKey
      LEFT JOIN _SchemaSmith_RenamePlan p ON p.RowId = c.RowId
     WHERE p.RowId IS NULL;

    INSERT IGNORE INTO _SchemaSmith_ColRenameReady (RowId, LiveName, Pass)
    SELECT c.RowId, isc.COLUMN_NAME, 1 FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
      LEFT JOIN _SchemaSmith_ColNamesReused u ON u.RowId = c.RowId
     WHERE u.RowId IS NULL AND CAST(isc.COLUMN_NAME AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(c.ColumnName) AS BINARY);
END //

-- Parse looked for a renamed table's columns under the name another table still had, and for a column whose name a rename has
-- since freed. Asked again, from a new _SchemaSmith_CatColumns, for the tables the renames touched only.
DROP PROCEDURE IF EXISTS SchemaSmith_FlagColumnsRenamesLeftNew//

CREATE PROCEDURE SchemaSmith_FlagColumnsRenamesLeftNew()
SQL SECURITY DEFINER
BEGIN
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameTouched;
    CREATE TEMPORARY TABLE _SchemaSmith_RenameTouched (TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    INSERT IGNORE INTO _SchemaSmith_RenameTouched (TableKey)
    SELECT t.TableKey FROM _SchemaSmith_Tables t JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId;
    INSERT IGNORE INTO _SchemaSmith_RenameTouched (TableKey)
    SELECT t.TableKey FROM _SchemaSmith_Tables t JOIN _SchemaSmith_TableNamesReused u ON u.RowId = t.RowId;
    INSERT IGNORE INTO _SchemaSmith_RenameTouched (TableKey)
    SELECT c.TableKey FROM _SchemaSmith_Columns c JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId;
    UPDATE _SchemaSmith_Columns c
       SET c.NewColumn = 1
     WHERE c.NewColumn = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_RenameTouched k WHERE k.TableKey = c.TableKey)
       AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns ic WHERE ic.TableKey = c.TableKey AND ic.ColumnKey = c.ColumnKey);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameTouched;
END //

-- #781: a column list with one column renamed, for a preview that reads the working set under the names the server still
-- has. An entry is renamed where the column is its first word, bare or in backticks, and keeps the rest (a prefix length,
-- DESC); any other entry is left as written: Order Date is not Order with something after it.
DROP FUNCTION IF EXISTS SchemaSmith_RenameInList//

CREATE FUNCTION SchemaSmith_RenameInList(p_List TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                         p_From VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                         p_To VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
RETURNS TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Rest TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT p_List;
    DECLARE v_Out TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_Entry TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Trim TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Quoted VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT CONCAT('`', REPLACE(p_From, '`', '``'), '`');
    IF p_List IS NULL OR p_List = '' THEN
        RETURN p_List;
    END IF;
    WHILE v_Rest IS NOT NULL DO
        IF LOCATE(',', v_Rest) > 0 THEN
            SET v_Entry = SUBSTRING_INDEX(v_Rest, ',', 1);
            SET v_Rest = SUBSTRING(v_Rest, CHAR_LENGTH(v_Entry) + 2);
        ELSE
            SET v_Entry = v_Rest;
            SET v_Rest = NULL;
        END IF;
        SET v_Trim = TRIM(v_Entry);
        IF v_Trim = p_From OR LEFT(v_Trim, CHAR_LENGTH(p_From) + 1) = CONCAT(p_From, '(')
           OR (LEFT(v_Trim, CHAR_LENGTH(p_From) + 1) = CONCAT(p_From, ' ')
               AND (TRIM(SUBSTRING(v_Trim, CHAR_LENGTH(p_From) + 1)) IN ('ASC', 'DESC') OR LEFT(TRIM(SUBSTRING(v_Trim, CHAR_LENGTH(p_From) + 1)), 1) = '(')) THEN
            SET v_Entry = CONCAT(p_To, SUBSTRING(v_Trim, CHAR_LENGTH(p_From) + 1));
        ELSEIF LEFT(v_Trim, CHAR_LENGTH(v_Quoted)) = v_Quoted THEN
            SET v_Entry = CONCAT('`', REPLACE(p_To, '`', '``'), '`', SUBSTRING(v_Trim, CHAR_LENGTH(v_Quoted) + 1));
        END IF;
        SET v_Out = IF(v_Out IS NULL, v_Entry, CONCAT(v_Out, ',', v_Entry));
    END WHILE;
    RETURN v_Out;
END //

-- #781: a preview only prints a rename, so every later step would find the table under its old name and nothing under the
-- new one, and plan a create and a drop. Under WhatIf the working set names each table SchemaSmith_MarkTableRenames
-- found as the server still does, so the preview plans what the deploy does after the rename; its audit rows are
-- respelled to the new name in SchemaQuench. A name declared again is previewed under a name no table has, which SchemaQuench
-- takes back off. Those go first, then the last rename of a chain, so no two tables have one name at any point.
DROP PROCEDURE IF EXISTS SchemaSmith_PreviewTableRenames//

CREATE PROCEDURE SchemaSmith_PreviewTableRenames()
SQL SECURITY DEFINER
proc_body: BEGIN
    DECLARE v_Pass INT;
    IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_TableRenameReady) THEN
        LEAVE proc_body;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRenamedTables;
    CREATE TEMPORARY TABLE _SchemaSmith_PreviewRenamedTables (
        NewKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        OldKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldName VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,
        Pass INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    INSERT IGNORE INTO _SchemaSmith_PreviewRenamedTables (NewKey, OldKey, OldName, Pass)
    SELECT t.TableKey, t.OldNameKey, SchemaSmith_SafeBacktickWrap(SchemaSmith_StripBacktickWrapping(t.OldName)), r.Pass
      FROM _SchemaSmith_Tables t
      JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId;
    SELECT MAX(Pass) + 1 INTO v_Pass FROM _SchemaSmith_TableRenameReady;
    INSERT IGNORE INTO _SchemaSmith_PreviewRenamedTables (NewKey, OldKey, OldName, Pass)
    SELECT t.TableKey, CONCAT('new:', t.TableKey), SchemaSmith_SafeBacktickWrap(CONCAT('new:', SchemaSmith_StripBacktickWrapping(t.TableName))), v_Pass
      FROM _SchemaSmith_Tables t
      JOIN _SchemaSmith_TableNamesReused u ON u.RowId = t.RowId;
    UPDATE _SchemaSmith_Tables t SET t.NewTable = 1 WHERE EXISTS (SELECT 1 FROM _SchemaSmith_TableNamesReused u WHERE u.RowId = t.RowId);

    WHILE v_Pass > 0 DO
        UPDATE _SchemaSmith_Tables x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_Columns x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_Indexes x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_CheckConstraints x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_FullTextIndexes x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_ForeignKeys x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
        UPDATE _SchemaSmith_ForeignKeys x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = x.RelatedTableKey SET x.RelatedTable = p.OldName, x.RelatedTableKey = p.OldKey;
        UPDATE _SchemaSmith_SystemPeriods x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
        UPDATE _SchemaSmith_Periods x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
        UPDATE _SchemaSmith_Partitions x JOIN _SchemaSmith_PreviewRenamedTables p ON p.Pass = v_Pass AND p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
        SET v_Pass = v_Pass - 1;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRenamedTables;
END //

-- #781: as for tables above, under WhatIf the working set names each column SchemaSmith_MarkColumnRenames found as the
-- server still does, in its own row and in each column list where it is an entry's first word. Expressions are left as
-- written. Then a column parse flagged new because it looked under the new table name is not new.
DROP PROCEDURE IF EXISTS SchemaSmith_PreviewColumnRenames//

CREATE PROCEDURE SchemaSmith_PreviewColumnRenames(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_Id INT;
    DECLARE v_RowId INT;
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_From VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_To VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRenamedColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_PreviewRenamedColumns (
        Id INT AUTO_INCREMENT PRIMARY KEY,
        RowId INT NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        FromName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,
        ToName VARCHAR(140) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    INSERT INTO _SchemaSmith_PreviewRenamedColumns (RowId, TableKey, FromName, ToName)
    SELECT c.RowId, c.TableKey, SchemaSmith_StripBacktickWrapping(c.ColumnName), CONCAT('new:', SchemaSmith_StripBacktickWrapping(c.ColumnName))
      FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_ColNamesReused u ON u.RowId = c.RowId;
    INSERT INTO _SchemaSmith_PreviewRenamedColumns (RowId, TableKey, FromName, ToName)
    SELECT c.RowId, c.TableKey, SchemaSmith_StripBacktickWrapping(c.ColumnName), r.LiveName
      FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
     ORDER BY r.Pass DESC, c.RowId;

    SELECT MIN(Id) INTO v_Id FROM _SchemaSmith_PreviewRenamedColumns;
    WHILE v_Id IS NOT NULL DO
        SELECT RowId, TableKey, FromName, ToName INTO v_RowId, v_TableKey, v_From, v_To FROM _SchemaSmith_PreviewRenamedColumns WHERE Id = v_Id;
        UPDATE _SchemaSmith_Columns SET ColumnName = SchemaSmith_SafeBacktickWrap(v_To), ColumnKey = SchemaSmith_NameKeyCI(v_To) WHERE RowId = v_RowId;
        UPDATE _SchemaSmith_Indexes
           SET IndexColumns = SchemaSmith_RenameInList(IndexColumns, v_From, v_To),
               CompareColumns = SchemaSmith_RenameInList(CompareColumns, v_From, v_To),
               EmitColumns = SchemaSmith_RenameInList(EmitColumns, v_From, v_To)
         WHERE TableKey = v_TableKey;
        UPDATE _SchemaSmith_ForeignKeys SET Columns = SchemaSmith_RenameInList(Columns, v_From, v_To) WHERE TableKey = v_TableKey;
        UPDATE _SchemaSmith_ForeignKeys SET RelatedColumns = SchemaSmith_RenameInList(RelatedColumns, v_From, v_To) WHERE RelatedTableKey = v_TableKey;
        UPDATE _SchemaSmith_FullTextIndexes SET Columns = SchemaSmith_RenameInList(Columns, v_From, v_To) WHERE TableKey = v_TableKey;
        UPDATE _SchemaSmith_Tables SET AutoIncrementColumn = SchemaSmith_RenameInList(AutoIncrementColumn, v_From, v_To) WHERE TableKey = v_TableKey;
        SELECT MIN(Id) INTO v_Id FROM _SchemaSmith_PreviewRenamedColumns WHERE Id > v_Id;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRenamedColumns;

    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    UPDATE _SchemaSmith_Columns c
       SET c.NewColumn = 0
     WHERE c.NewColumn = 1
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns ic WHERE ic.TableKey = c.TableKey AND ic.ColumnKey = c.ColumnKey);
    CALL SchemaSmith_FlagColumnsRenamesLeftNew();
END //
