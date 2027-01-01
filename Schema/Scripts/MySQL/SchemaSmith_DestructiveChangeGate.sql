-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_DestructiveChangeGate//

CREATE PROCEDURE SchemaSmith_DestructiveChangeGate(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropTables TINYINT,
    IN p_DropColumns TINYINT
)
SQL SECURITY INVOKER
gate: BEGIN
    -- H3. What this step removes -- tables and columns dropped because the package no longer declares them -- with each
    -- table's rows from the catalog (TABLE_ROWS, never COUNT(*), which would scan exactly the big tables this is for),
    -- recorded in the change audit. Under 'fail' the step is refused before anything in it is dropped, unless the change is
    -- named in @schemasmith_accept_destructive: ';db.table;' accepts every change to the table, ';db.table.column;' one
    -- column, without backticks: the table found as the server finds tables, the column in any case. The policy and the list arrive in session variables, as the rebuild policy
    -- does: a new parameter would break every direct caller, and an unset variable reads as allow. The same predicates as
    -- STEP 4 (columns) and STEP 8 (tables) of ModifiedTableQuench, which run after this.
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_Held INT DEFAULT 0;
    DECLARE v_Policy VARCHAR(5) DEFAULT COALESCE(@schemasmith_destructive_policy, 'allow');
    DECLARE v_Accept TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT TRIM(BOTH ';' FROM COALESCE(@schemasmith_accept_destructive, ''));
    DECLARE v_Entry TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
    CREATE TEMPORARY TABLE _SchemaSmith_Destructive (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        Kind VARCHAR(16) NOT NULL,
        TableName VARCHAR(300) COLLATE utf8mb4_unicode_ci NOT NULL,
        ObjectName VARCHAR(512) COLLATE utf8mb4_unicode_ci NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        Detail VARCHAR(400) COLLATE utf8mb4_unicode_ci NULL,
        EstimatedRows BIGINT NULL,
        Accepted TINYINT NOT NULL DEFAULT 0,
        Disposition VARCHAR(16) NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- As ModifiedTableQuench creates it (#753), for a caller that calls this directly.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_TablesDeclaredElsewhere (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(256) NOT NULL)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    IF p_DropTables = 1 THEN
        -- A table the drop hook takes is not dropped by SchemaSmith: Detail names the hook, and the lines say where the table went.
        -- Read apart from the INSERT: MySQL 5.7 and MariaDB 10.2 fail a writing statement that reads ROUTINES (error 1264).
        SELECT (SELECT COUNT(*) FROM INFORMATION_SCHEMA.ROUTINES
                 WHERE ROUTINE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(ROUTINE_SCHEMA) = v_DbKey
                   AND ROUTINE_NAME = 'SchemaSmith_CustomTableDrop' AND ROUTINE_TYPE = 'PROCEDURE') INTO @ss_gate_drop_hook;
        INSERT INTO _SchemaSmith_Destructive (Kind, TableName, ObjectName, TableKey, Detail)
        SELECT 'table drop', CONCAT(p_DatabaseName, '.', po.ObjectName), CONCAT(p_DatabaseName, '.', po.ObjectName),
               CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin,
               IF(@ss_gate_drop_hook > 0, 'SchemaSmith_CustomTableDrop', NULL)
        FROM SchemaSmith_ProductOwnership po
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 0
          AND EXISTS (SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                       WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin)
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                           WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName))
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

        -- A partitioned table removed from the product is refused by name by STEP 8's guard, so it is left off this list and
        -- that is the message it stops on. Every other change in the step is still judged here: STEP 8 comes after the
        -- column passes.
        -- Each candidate is waited for before it is read (SchemaSmith_PartitionedAfterWait): a skipped read listed a partitioned table as a plain drop.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LockTables;
        CREATE TEMPORARY TABLE _SchemaSmith_LockTables (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- The key names the table: it is the name itself under lower_case_table_names 0, and any case finds it otherwise.
        INSERT INTO _SchemaSmith_LockTables (TABLE_NAME)
        SELECT d.TableKey FROM _SchemaSmith_Destructive d WHERE d.Kind = 'table drop';
        CALL SchemaSmith_PartitionedAfterWait(p_DatabaseName);
        DELETE d FROM _SchemaSmith_Destructive d
         WHERE d.Kind = 'table drop' AND d.TableKey IN (SELECT TableKey FROM _SchemaSmith_CatPartitioned WHERE Partitioned = 1);
    END IF;

    IF p_DropColumns = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateDefined;
        CREATE TEMPORARY TABLE _SchemaSmith_GateDefined (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
            SELECT c.TableKey, c.ColumnKey, c.OldNameKey FROM _SchemaSmith_Columns c;
        CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
        INSERT INTO _SchemaSmith_Destructive (Kind, TableName, ObjectName, TableKey)
        SELECT 'column drop', CONCAT(p_DatabaseName, '.', SchemaSmith_StripBacktickWrapping(t.TableName)),
               CONCAT(p_DatabaseName, '.', SchemaSmith_StripBacktickWrapping(t.TableName), '.', isc.COLUMN_NAME), t.TableKey
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = t.TableKey
        LEFT JOIN _SchemaSmith_GateDefined dc
            ON dc.TableKey = t.TableKey
           AND (dc.ColumnKey = isc.ColumnKey OR (dc.OldNameKey IS NOT NULL AND dc.OldNameKey = isc.ColumnKey))
        WHERE t.NewTable = 0
          AND dc.TableKey IS NULL
          AND SchemaSmith_IsSystemTimePeriodColumn(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
          AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
          AND COALESCE(t.DropColumnsRemovedFromProduct, 1) = 1;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateDefined;
    END IF;

    -- A generated column declared as it is, over a column that goes, holds that column (error 3108, on MariaDB 1901):
    -- whatever the policy, the step stops before it changes anything. One declared with another expression is replaced. The
    -- server lists no such dependency, but writes each column of the expression in backticks.
    IF p_DropColumns = 1 AND EXISTS (SELECT 1 FROM _SchemaSmith_Destructive WHERE Kind = 'column drop') THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_HeldColumns;
        CREATE TEMPORARY TABLE _SchemaSmith_HeldColumns (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
        SELECT d.ObjectName, CONCAT('it is no longer in the package, but generated column ', isc.COLUMN_NAME, ', which the package declares, reads it') AS Why
          FROM _SchemaSmith_Destructive d
          JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = d.TableKey
          JOIN _SchemaSmith_Columns c ON c.TableKey = isc.TableKey AND c.ColumnKey = isc.ColumnKey
         WHERE d.Kind = 'column drop' AND IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
           AND LOCATE(LOWER(SchemaSmith_SafeBacktickWrap(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2))), LOWER(isc.GENERATION_EXPRESSION)) > 0
           AND (CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) = CAST(TRIM(c.GeneratedExpression) AS BINARY)
                OR CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) = CAST(TRIM(c.GeneratedExpression) AS BINARY)
                OR SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), 'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName),
                                                      'generated', c.GeneratedExpression, isc.GENERATION_EXPRESSION) = 1);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse the column change: ', '  Refused: '), 'column ', h.ObjectName, SUBSTRING(h.Why, 3), '. Keep the column in the package, or change or remove the generated one')
          FROM _SchemaSmith_HeldColumns h;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'column', h.ObjectName, 'wouldRefuse', h.Why FROM _SchemaSmith_HeldColumns h WHERE p_WhatIf = 1;
        SET v_Held = (SELECT COUNT(*) FROM _SchemaSmith_HeldColumns);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_HeldColumns;
        IF v_Held > 0 AND p_WhatIf = 0 THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
            -- Keep < 128 chars, as below.
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'A generated column reads a column this step would drop; nothing in it was dropped. See the log.';
        END IF;
    END IF;

    -- A foreign key in another database holds what it references, and is not this deploy's to drop: refuse by name before
    -- this step drops anything, in a preview too (#1106). A drift check only counts the change. This read covers every
    -- database on the server, so it runs only when there is something to drop.
    IF COALESCE(@ss_drift_check, 0) = 0 AND EXISTS (SELECT 1 FROM _SchemaSmith_Destructive) THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeysElsewhere;
        CREATE TEMPORARY TABLE _SchemaSmith_KeysElsewhere (
            RowId INT AUTO_INCREMENT PRIMARY KEY,
            ChildSchema VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ChildTable VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            KeyName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ParentKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            ParentColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_KeysElsewhere (ChildSchema, ChildTable, KeyName, ParentKey, ParentColumnKey)
        SELECT kcu.TABLE_SCHEMA, kcu.TABLE_NAME, kcu.CONSTRAINT_NAME, SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME), SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME)
          FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
         WHERE kcu.REFERENCED_TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_SCHEMA) = v_DbKey
           AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) <> v_DbKey;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT DISTINCT CONNECTION_ID(), CONCAT('  Refused: ', IF(d.Kind = 'table drop', 'table ', 'column '), d.ObjectName, ' is no longer in the package, but foreign key `',
                                                SchemaSmith_EscapeBackticks(k.KeyName), '` on `', SchemaSmith_EscapeBackticks(k.ChildSchema), '`.`', SchemaSmith_EscapeBackticks(k.ChildTable),
                                                '`, in another database, references it. Drop that key first, or keep the ', IF(d.Kind = 'table drop', 'table', 'column'), ' in the package.')
          FROM _SchemaSmith_Destructive d
          JOIN _SchemaSmith_KeysElsewhere k ON k.ParentKey = d.TableKey
           AND (d.Kind = 'table drop' OR k.ParentColumnKey = SchemaSmith_NameKeyCI(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2)));
        IF ROW_COUNT() > 0 THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeysElsewhere;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
            -- Keep < 128 chars, as below.
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'A foreign key in another database references what this step would drop; nothing in it was dropped. See the log.';
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeysElsewhere;
    END IF;

    -- A column whose type change rounds or cuts values without an error (SchemaSmith_ColumnChangeLoss), and one whose
    -- generated status changes, which STEP 3.5 drops and adds again: a plain column's stored values are replaced by the
    -- expression's, a generated one comes back plain and empty. Without a strict sql_mode -- the one the kindled routines
    -- run under, which @@SESSION.sql_mode reads here -- a narrowing that would refuse clamps instead, and a NULL becomes
    -- the type's zero when the column turns NOT NULL, and a character a utf8 column moved to a narrower character set
    -- cannot hold becomes '?'. STRICT_TRANS_TABLES is strict only for a transactional table: on any
    -- other the rows after the first are converted with a warning.
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateEngines;
    CREATE TEMPORARY TABLE _SchemaSmith_GateEngines (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
        SELECT CONVERT(IF(@@lower_case_table_names = 0, it.TABLE_NAME, LOWER(it.TABLE_NAME)) USING utf8mb4) COLLATE utf8mb4_bin AS TableKey,
               IF(@@SESSION.sql_mode LIKE '%STRICT_ALL_TABLES%'
                  OR (@@SESSION.sql_mode LIKE '%STRICT_TRANS_TABLES%' AND it.ENGINE = 'InnoDB'), 1, 0) AS Strict
          FROM INFORMATION_SCHEMA.TABLES it
         WHERE it.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR it.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(it.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(it.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR it.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */;
    INSERT INTO _SchemaSmith_Destructive (Kind, TableName, ObjectName, TableKey, Detail)
    SELECT IF(ch.Replaced = 1, 'column replaced', 'type change'), ch.TableName, ch.ObjectName, ch.TableKey,
           LEFT(IF(ch.Replaced = 1,
                   CONCAT(IF(ch.LiveGenerated = 1, 'generated', ch.LiveType), ' -> ', IF(ch.LiveGenerated = 1, ch.DeclaredType, 'generated')),
                   CONCAT(ch.LiveType, IF(ch.CharsetNarrowed = 1, CONCAT(' ', ch.LiveCharset), ''), IF(ch.NullsZeroed = 1, ' NULL', ''), ' -> ',
                          ch.DeclaredType, IF(ch.CharsetNarrowed = 1, CONCAT(' ', ch.DeclaredCharset), ''), IF(ch.NullsZeroed = 1, ' NOT NULL', ''))), 400)
      FROM (SELECT CONCAT(p_DatabaseName, '.', SchemaSmith_StripBacktickWrapping(t.TableName)) AS TableName,
                   CONCAT(p_DatabaseName, '.', SchemaSmith_StripBacktickWrapping(t.TableName), '.', isc.COLUMN_NAME) AS ObjectName,
                   t.TableKey, isc.COLUMN_TYPE AS LiveType, c.DataType AS DeclaredType,
                   isc.CHARACTER_SET_NAME AS LiveCharset,
                   LOWER(COALESCE(NULLIF(TRIM(c.CharacterSet), ''), NULLIF(SUBSTRING_INDEX(TRIM(c.Collation), '_', 1), ''))) AS DeclaredCharset,
                   IF(IFNULL(isc.GENERATION_EXPRESSION, '') != '', 1, 0) AS LiveGenerated,
                   IF((IFNULL(isc.GENERATION_EXPRESSION, '') != '') != (IFNULL(TRIM(c.GeneratedExpression), '') != ''), 1, 0) AS Replaced,
                   IF(IFNULL(isc.GENERATION_EXPRESSION, '') = '' AND IFNULL(TRIM(c.GeneratedExpression), '') = ''
                      AND SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                      AND SchemaSmith_ColumnChangeLoss(isc.COLUMN_TYPE, c.CompareDataType, COALESCE(e.Strict, 0)) = 2, 1, 0) AS TypeLoses,
                   IF(IFNULL(isc.GENERATION_EXPRESSION, '') = '' AND IFNULL(TRIM(c.GeneratedExpression), '') = ''
                      AND COALESCE(e.Strict, 0) = 0 AND isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0, 1, 0) AS NullsZeroed,
                   IF(COALESCE(e.Strict, 0) = 0 AND isc.CHARACTER_SET_NAME LIKE 'utf8%'
                      AND LOWER(COALESCE(NULLIF(TRIM(c.CharacterSet), ''), NULLIF(SUBSTRING_INDEX(TRIM(c.Collation), '_', 1), ''))) NOT LIKE 'utf8%', 1, 0) AS CharsetNarrowed
              FROM _SchemaSmith_Columns c
              JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
              JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
              LEFT JOIN _SchemaSmith_GateEngines e ON e.TableKey = t.TableKey
             WHERE t.NewTable = 0 AND c.NewColumn = 0
               AND c.SystemTimeRole IS NULL
               AND SchemaSmith_IsSystemTimePeriodColumn(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0) ch
     WHERE ch.Replaced = 1 OR ch.TypeLoses = 1 OR ch.NullsZeroed = 1 OR ch.CharsetNarrowed = 1;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateEngines;

    IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_Destructive) THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
        LEAVE gate;
    END IF;

    -- MySQL 8 caches table statistics for a day by default; this read wants the current ones. MariaDB has no such cache.
    IF VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 800 THEN
        SET @ss_gate_sql = 'SET SESSION information_schema_stats_expiry = 0';
        PREPARE ss_gate_stmt FROM @ss_gate_sql;
        EXECUTE ss_gate_stmt;
        DEALLOCATE PREPARE ss_gate_stmt;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateRows;
    CREATE TEMPORARY TABLE _SchemaSmith_GateRows (RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL, EstimatedRows BIGINT NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    -- One table at a time, by its exact name. With fresh statistics the catalog opens every table it reports on, and a
    -- read of the whole database would wait on any table another session's DDL holds, whether this deploy changes it or not.
    gate_rows: BEGIN
        DECLARE v_GrDone TINYINT DEFAULT 0;
        DECLARE v_GrKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
        DECLARE v_GrName VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
        DECLARE cur_GateTables CURSOR FOR SELECT DISTINCT TableKey FROM _SchemaSmith_Destructive;
        DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_GrDone = 1;
        OPEN cur_GateTables;
        gate_rows_loop: LOOP
            FETCH cur_GateTables INTO v_GrKey;
            IF v_GrDone = 1 THEN
                LEAVE gate_rows_loop;
            END IF;
            SET v_GrName = v_GrKey;
            INSERT INTO _SchemaSmith_GateRows (TableKey, EstimatedRows)
            SELECT v_GrKey, CASE WHEN it.ENGINE IN ('InnoDB', 'MyISAM', 'Aria') THEN it.TABLE_ROWS END
              FROM INFORMATION_SCHEMA.TABLES it
             WHERE it.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR it.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(it.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(it.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR it.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
               AND it.TABLE_NAME = v_GrName
               AND CONVERT(IF(@@lower_case_table_names = 0, it.TABLE_NAME, LOWER(it.TABLE_NAME)) USING utf8mb4) COLLATE utf8mb4_bin = v_GrKey;
        END LOOP;
        CLOSE cur_GateTables;
    END gate_rows;
    UPDATE _SchemaSmith_Destructive d JOIN _SchemaSmith_GateRows r ON r.TableKey = d.TableKey SET d.EstimatedRows = r.EstimatedRows;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateRows;

    -- The keys, checks and indexes over the column go with it, another table's key too, and nothing puts back one the package
    -- does not declare: whoever accepts the column under 'fail' accepts that too, so Detail names it.
    IF v_Policy = 'fail' AND EXISTS (SELECT 1 FROM _SchemaSmith_Destructive WHERE Kind = 'column drop') THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateTaken;
        CREATE TEMPORARY TABLE _SchemaSmith_GateTaken (RowId INT AUTO_INCREMENT PRIMARY KEY, DropId INT NOT NULL, Label VARCHAR(400) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- Two statements, because an OR between the two ends of a key loses rows (see STEP 4 of ModifiedTableQuench).
        INSERT INTO _SchemaSmith_GateTaken (DropId, Label)
        SELECT d.RowId, CONCAT('foreign key ', CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_bin)
          FROM _SchemaSmith_Destructive d
          JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
            ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND kcu.REFERENCED_TABLE_NAME IS NOT NULL AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = d.TableKey AND SchemaSmith_NameKeyCI(kcu.COLUMN_NAME) = SchemaSmith_NameKeyCI(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2))
          LEFT JOIN _SchemaSmith_ForeignKeys f ON f.TableKey = SchemaSmith_IdentifierKey(kcu.TABLE_NAME) AND f.KeyNameKey = SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME)
         WHERE d.Kind = 'column drop' AND f.RowId IS NULL;
        INSERT INTO _SchemaSmith_GateTaken (DropId, Label)
        SELECT d.RowId, CONCAT('foreign key ', CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_bin)
          FROM _SchemaSmith_Destructive d
          JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
            ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND kcu.REFERENCED_TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_SCHEMA) = v_DbKey AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) = d.TableKey AND SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME) = SchemaSmith_NameKeyCI(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2))
          LEFT JOIN _SchemaSmith_ForeignKeys f ON f.TableKey = SchemaSmith_IdentifierKey(kcu.TABLE_NAME) AND f.KeyNameKey = SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME)
         WHERE d.Kind = 'column drop' AND f.RowId IS NULL;
        INSERT INTO _SchemaSmith_GateTaken (DropId, Label)
        SELECT d.RowId, CONCAT(IF(s.INDEX_NAME = 'PRIMARY', 'primary key ', 'index '), CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(s.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin, '.', CONVERT(s.INDEX_NAME USING utf8mb4) COLLATE utf8mb4_bin)
          FROM _SchemaSmith_Destructive d
          JOIN INFORMATION_SCHEMA.STATISTICS s
            ON s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = d.TableKey AND SchemaSmith_NameKeyCI(s.COLUMN_NAME) = SchemaSmith_NameKeyCI(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2))
          LEFT JOIN _SchemaSmith_Indexes i ON i.TableKey = d.TableKey AND i.IndexKey = SchemaSmith_NameKeyCI(s.INDEX_NAME)
          LEFT JOIN _SchemaSmith_FullTextIndexes ft ON ft.TableKey = d.TableKey AND ft.IndexKey = SchemaSmith_NameKeyCI(s.INDEX_NAME)
         WHERE d.Kind = 'column drop' AND i.RowId IS NULL AND ft.RowId IS NULL;
        -- CHECK_CONSTRAINTS is not on MySQL 5.7, so only dynamic SQL names it. MariaDB lists a column's own check under the column's name.
        IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
            SET @v_ckDbName = p_DatabaseName;
            SET @v_ckSql = CONCAT('INSERT INTO _SchemaSmith_GateTaken (DropId, Label)
SELECT d.RowId, CONCAT(''check constraint '', CONVERT(@v_ckDbName USING utf8mb4) COLLATE utf8mb4_bin, ''.'', CONVERT(tc.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin, ''.'', CONVERT(tc.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_bin)
  FROM _SchemaSmith_Destructive d
  JOIN INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
    ON cc.CONSTRAINT_SCHEMA = @v_ckDbName AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(@v_ckDbName)
   AND LOCATE(CONCAT(''`'', SchemaSmith_EscapeBackticks(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2)), ''`'') COLLATE utf8mb4_general_ci, CONVERT(cc.CHECK_CLAUSE USING utf8mb4) COLLATE utf8mb4_general_ci) > 0
  JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
    ON tc.CONSTRAINT_SCHEMA = cc.CONSTRAINT_SCHEMA AND SchemaSmith_IdentifierKey(tc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA)
   AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME)
   AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = d.TableKey
   AND tc.CONSTRAINT_TYPE = ''CHECK''', SchemaSmith_CheckTableJoin(), '
  LEFT JOIN _SchemaSmith_CheckConstraints c ON c.TableKey = d.TableKey AND c.ConstraintKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME)
 WHERE d.Kind = ''column drop'' AND c.RowId IS NULL', IF(VERSION() LIKE '%MariaDB%', ' AND SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) <> SchemaSmith_NameKeyCI(SUBSTRING(d.ObjectName, CHAR_LENGTH(d.TableName) + 2))', ''));
            PREPARE stmt FROM @v_ckSql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
        END IF;
        SET SESSION group_concat_max_len = CAST(GREATEST(@@SESSION.group_concat_max_len, 1000000) AS UNSIGNED);
        UPDATE _SchemaSmith_Destructive d
          JOIN (SELECT t.DropId, GROUP_CONCAT(DISTINCT t.Label ORDER BY t.Label SEPARATOR ', ') AS List FROM _SchemaSmith_GateTaken t GROUP BY t.DropId) g ON g.DropId = d.RowId
           SET d.Detail = IF(CHAR_LENGTH(g.List) > 400, CONCAT(LEFT(g.List, 397), '...'), g.List);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GateTaken;
    END IF;

    -- An entry longer than any name is cut, for strict mode's sake, and matches nothing.
    WHILE CHAR_LENGTH(v_Accept) > 0 DO
        SET v_Entry = SUBSTRING_INDEX(v_Accept, ';', 1);
        SET v_Accept = SUBSTRING(v_Accept, CHAR_LENGTH(v_Entry) + 2);
        UPDATE _SchemaSmith_Destructive
           SET Accepted = 1
         WHERE SchemaSmith_IdentifierKey(TableName) = SchemaSmith_IdentifierKey(LEFT(v_Entry, 260))
            OR SchemaSmith_OwnedNameMatches(LEFT(v_Entry, 520), TableName, SUBSTRING(ObjectName, CHAR_LENGTH(TableName) + 2)) = 1;
    END WHILE;

    UPDATE _SchemaSmith_Destructive
       SET Disposition = CASE WHEN Accepted = 1 THEN 'accepted'
                              WHEN v_Policy = 'fail' THEN IF(p_WhatIf = 1, 'wouldRefuse', 'refused')
                              WHEN v_Policy = 'warn' THEN 'warned'
                              ELSE 'allowed' END;

    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode, Detail, EstimatedRows)
    SELECT CONNECTION_ID(), Kind, ObjectName, 'destructive', Disposition, Detail, EstimatedRows FROM _SchemaSmith_Destructive;

    IF EXISTS (SELECT 1 FROM _SchemaSmith_Destructive WHERE Disposition = 'refused') THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Destructive change refused: ',
                                       CASE Kind WHEN 'table drop' THEN CONCAT('table ', ObjectName, COALESCE(CONCAT(' handed to the drop hook ', Detail), ' dropped'))
                                                 WHEN 'column drop' THEN CONCAT('column ', ObjectName, ' dropped', COALESCE(CONCAT(' together with ', Detail), ''))
                                                 ELSE CONCAT(Kind, ' ', ObjectName, ' ', COALESCE(Detail, '')) END,
                                       -- Grouped by thousands (1,200), as the summary writes it, whatever the session's locale.
                                       IF(EstimatedRows IS NULL, '', CONCAT(' (about ', FORMAT(EstimatedRows, 0, 'en_US'), IF(EstimatedRows = 1, ' row)', ' rows)'))))
          FROM _SchemaSmith_Destructive WHERE Disposition = 'refused';
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
        -- Keep < 128 chars: MySQL refuses an over-long MESSAGE_TEXT. SchemaQuench reports the full list from the audit.
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Destructive change refused (DestructiveChangePolicy is fail) -- see the run log.';
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Destructive;
END //

DELIMITER ;
