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

-- What the server does with a held table depends on the columns a TABLES read asks for, measured on MariaDB and MySQL 5.7:
-- names alone it lists without opening anything; a column it reads from the table's definition (TABLE_TYPE, ENGINE,
-- TABLE_COLLATION, TABLE_COMMENT) drops the held table's row without a word; a column that needs the table open
-- (ROW_FORMAT, CREATE_TIME) keeps the row, with the rest NULL and the 1684 text in TABLE_COMMENT. So a skipped table is
-- found by reading the names and the types separately: a name with no type was skipped.

-- Lists the target schema's tables by name and by type, into _SchemaSmith_SkipNames, and raises for one the type read
-- skipped. Leaves the list for the caller: TABLE_TYPE is NULL only for a table that was raised for.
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
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_SkipNames (TableKey, TABLE_NAME)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), TABLE_NAME
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipTypes;
    CREATE TEMPORARY TABLE _SchemaSmith_SkipTypes (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, TABLE_TYPE VARCHAR(64) DEFAULT NULL)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_SkipTypes (TABLE_NAME, TABLE_TYPE)
    SELECT TABLE_NAME, TABLE_TYPE
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    UPDATE _SchemaSmith_SkipNames n JOIN _SchemaSmith_SkipTypes t ON t.TABLE_NAME = n.TABLE_NAME SET n.TABLE_TYPE = t.TABLE_TYPE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkipTypes;
    -- A table SchemaQuench found it cannot open at all (a lost tablespace, an engine no longer loaded) is not a skip.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
    SELECT MIN(n.TABLE_NAME) INTO v_Skipped FROM _SchemaSmith_SkipNames n
     WHERE n.TABLE_TYPE IS NULL AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = n.TABLE_NAME);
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
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
    CALL SchemaSmith_ListTablesOrRaise(p_DatabaseName);
    IF p_EveryTableHasRows = 1 THEN
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
            ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        SELECT MIN(k.TABLE_NAME) INTO v_Skipped
          FROM _SchemaSmith_SkipNames k
         WHERE k.TABLE_TYPE NOT IN ('VIEW', 'SYSTEM VIEW', 'TEMPORARY')
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_SeenTables s WHERE s.TableKey = k.TableKey)
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = k.TABLE_NAME);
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
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT INTO _SchemaSmith_CatTables (TableKey, TABLE_NAME, TABLE_TYPE, ENGINE, ROW_FORMAT, TABLE_COLLATION, CREATE_OPTIONS, TABLE_COMMENT)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), TABLE_NAME, TABLE_TYPE, ENGINE, ROW_FORMAT, TABLE_COLLATION, CREATE_OPTIONS, TABLE_COMMENT
      FROM INFORMATION_SCHEMA.TABLES
     -- MariaDB 11.2+ also lists the session's own temporary tables here.
     WHERE TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND TABLE_TYPE <> 'TEMPORARY';

    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_UnopenableTables (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
    SELECT MIN(c.TABLE_NAME) INTO v_Skipped FROM _SchemaSmith_CatTables c
     WHERE c.ENGINE IS NULL AND COALESCE(c.TABLE_TYPE, '') NOT IN ('VIEW', 'SYSTEM VIEW')
       AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_UnopenableTables u WHERE u.TABLE_NAME = c.TABLE_NAME);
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
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT INTO _SchemaSmith_CatColumns (TableKey, ColumnKey, TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION, COLUMN_DEFAULT, IS_NULLABLE,
                                         DATA_TYPE, COLUMN_TYPE, CHARACTER_SET_NAME, COLLATION_NAME, COLUMN_KEY, EXTRA, COLUMN_COMMENT,
                                         GENERATION_EXPRESSION)
    SELECT SchemaSmith_IdentifierKey(TABLE_NAME), SchemaSmith_NameKeyCI(COLUMN_NAME), TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION,
           COLUMN_DEFAULT, IS_NULLABLE, DATA_TYPE, COLUMN_TYPE, CHARACTER_SET_NAME, COLLATION_NAME, COLUMN_KEY, EXTRA, COLUMN_COMMENT,
           GENERATION_EXPRESSION
      FROM INFORMATION_SCHEMA.COLUMNS
     WHERE TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SeenTables;
    CREATE TEMPORARY TABLE _SchemaSmith_SeenTables (TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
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
         WHERE TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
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
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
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
         WHERE ip.TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(ip.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR ip.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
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

DROP PROCEDURE IF EXISTS SchemaSmith_MarkTableRenames//

CREATE PROCEDURE SchemaSmith_MarkTableRenames(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenameReady;
    CREATE TEMPORARY TABLE _SchemaSmith_TableRenameReady (RowId INT NOT NULL PRIMARY KEY) ENGINE=InnoDB;

    INSERT INTO _SchemaSmith_TableRenameReady (RowId)
    SELECT t.RowId FROM _SchemaSmith_Tables t
     WHERE t.OldName IS NOT NULL AND t.NewTable = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables ist WHERE ist.TableKey = t.OldNameKey);

    DELETE r FROM _SchemaSmith_TableRenameReady r
      JOIN _SchemaSmith_Tables t ON t.RowId = r.RowId
      JOIN _SchemaSmith_CatTables ist ON ist.TableKey = t.TableKey;
END //

DROP PROCEDURE IF EXISTS SchemaSmith_MarkColumnRenames//

-- Column renames also cover a column the server holds under a spelling that differs from the package's only in
-- case: the engine treats it as the same column, so it is renamed to the package's spelling rather than left
-- alone, and extraction then round-trips the package. LiveName is the catalog's spelling of the column to rename.
CREATE PROCEDURE SchemaSmith_MarkColumnRenames(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY DEFINER
BEGIN
    CALL SchemaSmith_RequireOwnDatabase(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColRenameReady;
    CREATE TEMPORARY TABLE _SchemaSmith_ColRenameReady (
        RowId INT NOT NULL PRIMARY KEY,
        LiveName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

    INSERT IGNORE INTO _SchemaSmith_ColRenameReady (RowId, LiveName)
    SELECT c.RowId, isc.COLUMN_NAME FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.OldNameKey
     WHERE c.OldName IS NOT NULL;

    DELETE r FROM _SchemaSmith_ColRenameReady r
      JOIN _SchemaSmith_Columns c ON c.RowId = r.RowId
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey;

    INSERT IGNORE INTO _SchemaSmith_ColRenameReady (RowId, LiveName)
    SELECT c.RowId, isc.COLUMN_NAME FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
     WHERE CAST(isc.COLUMN_NAME AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(c.ColumnName) AS BINARY);
END //

-- #781: a column list with one column renamed, for a preview that reads the working set under the names the server still
-- has. An entry is renamed where the column is its first word, bare or in backticks, and keeps the rest (a prefix length,
-- DESC); any other entry is left as written.
DROP FUNCTION IF EXISTS SchemaSmith_RenameInList//

CREATE FUNCTION SchemaSmith_RenameInList(p_List TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                         p_From VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                         p_To VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
RETURNS TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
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
        IF v_Trim = p_From OR LEFT(v_Trim, CHAR_LENGTH(p_From) + 1) IN (CONCAT(p_From, ' '), CONCAT(p_From, '(')) THEN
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
-- respelled to the new name in SchemaQuench.
DROP PROCEDURE IF EXISTS SchemaSmith_PreviewTableRenames//

CREATE PROCEDURE SchemaSmith_PreviewTableRenames()
SQL SECURITY DEFINER
proc_body: BEGIN
    IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_TableRenameReady) THEN
        LEAVE proc_body;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRenamedTables;
    CREATE TEMPORARY TABLE _SchemaSmith_PreviewRenamedTables (
        NewKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        OldKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldName VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
    INSERT IGNORE INTO _SchemaSmith_PreviewRenamedTables (NewKey, OldKey, OldName)
    SELECT t.TableKey, t.OldNameKey, SchemaSmith_SafeBacktickWrap(SchemaSmith_StripBacktickWrapping(t.OldName))
      FROM _SchemaSmith_Tables t
     WHERE t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady);

    UPDATE _SchemaSmith_Tables x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_Columns x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_Indexes x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_CheckConstraints x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_FullTextIndexes x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_ForeignKeys x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.TableKey SET x.TableName = p.OldName, x.TableKey = p.OldKey;
    UPDATE _SchemaSmith_ForeignKeys x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = x.RelatedTableKey SET x.RelatedTable = p.OldName, x.RelatedTableKey = p.OldKey;
    UPDATE _SchemaSmith_SystemPeriods x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
    UPDATE _SchemaSmith_Periods x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
    UPDATE _SchemaSmith_Partitions x JOIN _SchemaSmith_PreviewRenamedTables p ON p.NewKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(x.TableName)) SET x.TableName = p.OldName;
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
        ToName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
    INSERT INTO _SchemaSmith_PreviewRenamedColumns (RowId, TableKey, FromName, ToName)
    SELECT c.RowId, c.TableKey, SchemaSmith_StripBacktickWrapping(c.ColumnName), r.LiveName
      FROM _SchemaSmith_Columns c
      JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId;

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
END //
