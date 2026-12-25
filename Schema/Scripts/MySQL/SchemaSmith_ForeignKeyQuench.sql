-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_ForeignKeyQuench//

CREATE PROCEDURE SchemaSmith_ForeignKeyQuench(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropUnknownIndexes TINYINT,
    IN p_DropForeignKeysRemovedFromProduct TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- This procedure creates, modifies, and drops foreign keys.
    -- It reads from the _SchemaSmith_ForeignKeys temp table populated by ParseTableJson.
    -- Separated from MissingIndexesAndConstraintsQuench so it can run AFTER data delivery,
    -- avoiding the add-drop-readd cycle for circular FK dependencies.

    DECLARE v_Done INT DEFAULT FALSE;
    -- Names compare through their keys: tables through SchemaSmith_IdentifierKey, constraints and columns
    -- case-insensitively, as the engine does. v_DbCi is a case-insensitive utf8mb4 schema prefilter the catalog can
    -- serve without a full scan; the key compare against v_DbKey then decides exactly. Catalog reads land in keyed
    -- snapshots, so no correlated subquery calls a key function on its outer row (see ModifiedTableQuench).
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);

    -- STEP 2b: one key a table rebuild set aside at a time.
    DECLARE v_SaId INT;
    DECLARE v_SaChildSchema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildTable VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaKeyName VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaParentSchema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaParentTable VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_SaParentCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_SaRefColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_SaRefNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_SaDeleteRule VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaUpdateRule VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaStatement TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaProblem VARCHAR(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaThisRun INT DEFAULT 0;
    DECLARE v_SaUnreadable VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaLabel VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaError VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaFailed TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_SaChildExists INT DEFAULT 0;
    DECLARE v_SaParentExists INT DEFAULT 0;
    DECLARE v_SaKeyExists INT DEFAULT 0;
    DECLARE v_SaParentReady INT DEFAULT 0;
    DECLARE v_SaRemoved TINYINT DEFAULT 0;
    DECLARE v_SaRecorded INT DEFAULT 0;
    DECLARE v_SaThisFailed TINYINT DEFAULT 0;
    DECLARE v_SavedChecks INT DEFAULT 1;
    DECLARE v_SaLock VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    -- The check before the drops, one changed key at a time, and what it refused.
    DECLARE v_FkRefused INT DEFAULT 0;
    DECLARE v_FkStrict TINYINT DEFAULT 0;
    DECLARE v_FkReady INT DEFAULT 0;
    DECLARE v_FkHeld INT DEFAULT 0;
    DECLARE v_FkTableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_FkConstraintName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_FkRefSchemaCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_FkRefTableCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_FkRefSchemaKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_FkRefTableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_FkRefColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    -- A failure in the creates, held until the keys a table rebuild set aside are back (STEP 2b).
    DECLARE v_FkFailErrno INT DEFAULT 0;
    DECLARE v_FkFailError VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;

    DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_Done = TRUE;

    SET SESSION group_concat_max_len = 1000000;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'BEGIN ForeignKeyQuench');

    -- =========================================================================
    -- STEP 1: Drop FKs that need modification (different definition)
    -- =========================================================================
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedFKs;
    CREATE TEMPORARY TABLE _SchemaSmith_ModifiedFKs (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- The package's table.key spelling, the name the create row below records.
        AuditName VARCHAR(300) COLLATE utf8mb4_bin NOT NULL,
        -- Counts the rows the key as declared would refuse (see the check before the drops).
        BreakingRowsSql TEXT,
        -- The referenced table and columns as declared, for the check that the table has an index the key can use.
        RefSchema VARCHAR(128) COLLATE utf8mb4_bin,
        RefTable VARCHAR(128) COLLATE utf8mb4_bin,
        RefSchemaKey VARCHAR(260) COLLATE utf8mb4_bin,
        RefTableKey VARCHAR(260) COLLATE utf8mb4_bin,
        RefColumns TEXT COLLATE utf8mb4_bin,
        -- The live key as it stands, put back if the index swap it waits for is refused.
        OldKeySql TEXT,
        Refused TINYINT NOT NULL DEFAULT 0,
        -- The swap of the referenced table's index that the index step held back for a foreign key on its old columns.
        HeldTableKey VARCHAR(260) COLLATE utf8mb4_bin,
        HeldIndexKey VARCHAR(260) COLLATE utf8mb4_bin,
        PRIMARY KEY (TableName, ConstraintName)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Snapshot the live FK picture ONCE before comparing.
    --
    -- This comparison used to read INFORMATION_SCHEMA inside the per-row path: two joins plus two
    -- correlated KEY_COLUMN_USAGE subqueries, with every predicate wrapped in BINARY and a stored
    -- function so nothing could be pushed down or indexed. INFORMATION_SCHEMA is not a real table --
    -- each access re-materialises server-wide metadata -- so the cost was (declared FKs x 4 scans).
    -- Measured on MariaDB 10.2 with 333 tables: TABLE_CONSTRAINTS 1.73s, KEY_COLUMN_USAGE 1.96s,
    -- REFERENTIAL_CONSTRAINTS 1.19s per scan, so 90 declared FKs cost ~600s to compare 90 rows.
    -- Hoisting the metadata into temp tables turns ~360 scans into 3.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingFKCols;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingFKCols (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        FkColumns TEXT,
        RefColumns TEXT,
        PRIMARY KEY (TableName, ConstraintName),
        KEY ix_key (ConstraintKey)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- One pass over KEY_COLUMN_USAGE, aggregated per constraint, each column in the canonical form
    -- SchemaSmith_NormalizeIndexColumns gives the declared list (`name`, backticks doubled, ',' between). Grouped per TABLE as well as name: from MariaDB 12.1 foreign-key names are
    -- unique per table (unnamed ones are all "1"), and grouping by name alone merged their column lists.
    -- Grouped by the name's bytes too: the catalog's collation folds accents, by which MariaDB keeps two names apart.
    INSERT INTO _SchemaSmith_ExistingFKCols (TableName, ConstraintName, ConstraintKey, FkColumns, RefColumns)
    SELECT kcu.TABLE_NAME,
           kcu.CONSTRAINT_NAME,
           SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME),
           GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(kcu.COLUMN_NAME), '`') ORDER BY kcu.ORDINAL_POSITION SEPARATOR ','),
           GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(kcu.REFERENCED_COLUMN_NAME), '`') ORDER BY kcu.ORDINAL_POSITION SEPARATOR ',')
      FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
     WHERE kcu.CONSTRAINT_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.CONSTRAINT_SCHEMA) = v_DbKey
       AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
     GROUP BY kcu.TABLE_NAME, kcu.CONSTRAINT_NAME, CAST(kcu.CONSTRAINT_NAME AS BINARY);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingFKs;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingFKs (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ReferencedTable VARCHAR(128),
        ReferencedSchema VARCHAR(128),
        DeleteRule VARCHAR(64),
        UpdateRule VARCHAR(64),
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ReferencedTableKey VARCHAR(260) COLLATE utf8mb4_bin,
        ReferencedSchemaKey VARCHAR(260) COLLATE utf8mb4_bin,
        PRIMARY KEY (TableName, ConstraintName),
        KEY ix_key (TableKey, ConstraintKey)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT INTO _SchemaSmith_ExistingFKs (TableName, ConstraintName, ReferencedTable, ReferencedSchema, DeleteRule, UpdateRule,
                                          TableKey, ConstraintKey, ReferencedTableKey, ReferencedSchemaKey)
    SELECT tc.TABLE_NAME, tc.CONSTRAINT_NAME, rc.REFERENCED_TABLE_NAME, rc.UNIQUE_CONSTRAINT_SCHEMA, rc.DELETE_RULE, rc.UPDATE_RULE,
           SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME),
           SchemaSmith_IdentifierKey(rc.REFERENCED_TABLE_NAME),
           -- The referenced table's database: the unique key it references lives in it.
           SchemaSmith_IdentifierKey(rc.UNIQUE_CONSTRAINT_SCHEMA)
      FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
      JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
        ON rc.CONSTRAINT_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR rc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(rc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(rc.CONSTRAINT_SCHEMA) = v_DbKey
       AND CAST(rc.CONSTRAINT_NAME AS BINARY) = CAST(tc.CONSTRAINT_NAME AS BINARY)
       AND CAST(rc.TABLE_NAME AS BINARY) = CAST(tc.TABLE_NAME AS BINARY)
     WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

    -- Find FKs that exist but have different definition. Same predicates as before, now against the
    -- snapshots. The column join stays a LEFT JOIN so a constraint with no KEY_COLUMN_USAGE rows
    -- yields NULL and the comparison stays NULL (not flagged) -- the correlated-subquery behaviour.
    -- ConstraintName is the server's spelling: it is what the drop names, and it can differ from the package's.
    -- A row with a NULL in any key column passes a key (MATCH SIMPLE), and so does a parent row with one; CONCAT is NULL
    -- when any part is. The lists are the ones the create below writes, so the comparison is the engine's own.
    INSERT INTO _SchemaSmith_ModifiedFKs (TableName, ConstraintName, AuditName, BreakingRowsSql,
                                          RefSchema, RefTable, RefSchemaKey, RefTableKey, RefColumns, OldKeySql)
    SELECT
        SchemaSmith_StripBacktickWrapping(f.TableName) AS TableName,
        e.ConstraintName AS ConstraintName,
        CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName)) AS AuditName,
        CONCAT('SELECT COUNT(*) INTO @ss_fk_breaking FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', f.TableName,
               ' WHERE CONCAT(', f.Columns, ') IS NOT NULL AND (', f.Columns, ') NOT IN (SELECT ', f.RelatedColumns, ' FROM ',
               CASE WHEN f.RelatedTableSchema IS NOT NULL AND f.RelatedTableSchema != ''
                    THEN CONCAT('`', SchemaSmith_EscapeBackticks(f.RelatedTableSchema), '`.')
                    ELSE CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.')
               END,
               f.RelatedTable, ' WHERE CONCAT(', f.RelatedColumns, ') IS NOT NULL)') AS BreakingRowsSql,
        IF(IFNULL(CHAR_LENGTH(TRIM(f.RelatedTableSchema)), 0) = 0, CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_bin,
           CONVERT(SchemaSmith_StripBacktickWrapping(f.RelatedTableSchema) USING utf8mb4) COLLATE utf8mb4_bin) AS RefSchema,
        CONVERT(SchemaSmith_StripBacktickWrapping(f.RelatedTable) USING utf8mb4) COLLATE utf8mb4_bin AS RefTable,
        IF(IFNULL(CHAR_LENGTH(TRIM(f.RelatedTableSchema)), 0) = 0, SchemaSmith_IdentifierKey(p_DatabaseName),
           SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(f.RelatedTableSchema))) AS RefSchemaKey,
        f.RelatedTableKey AS RefTableKey,
        CONVERT(SchemaSmith_NormalizeIndexColumns(f.RelatedColumns) USING utf8mb4) COLLATE utf8mb4_bin AS RefColumns,
        CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(e.TableName),
               '` ADD CONSTRAINT `', SchemaSmith_EscapeBackticks(e.ConstraintName), '` FOREIGN KEY (', c.FkColumns, ') REFERENCES `',
               SchemaSmith_EscapeBackticks(e.ReferencedSchema), '`.`', SchemaSmith_EscapeBackticks(e.ReferencedTable), '` (', c.RefColumns,
               ') ON DELETE ', e.DeleteRule, ' ON UPDATE ', e.UpdateRule) AS OldKeySql
    FROM _SchemaSmith_ForeignKeys f
    JOIN _SchemaSmith_ExistingFKs e
        ON e.TableKey = f.TableKey
        AND e.ConstraintKey = f.KeyNameKey
    LEFT JOIN _SchemaSmith_ExistingFKCols c
        ON CAST(c.TableName AS BINARY) = CAST(e.TableName AS BINARY)
        AND CAST(c.ConstraintName AS BINARY) = CAST(e.ConstraintName AS BINARY)
    WHERE (
        -- Spelled differently only in case: the same constraint to the engine, so it is dropped and re-created under
        -- the package's spelling. MySQL and MariaDB both refuse that as one ALTER (the new name is a duplicate until
        -- the drop commits), so the drop and the create are separate statements here, as for any modified FK.
        CAST(e.ConstraintName AS BINARY) != CAST(SchemaSmith_StripBacktickWrapping(f.KeyName) AS BINARY)
        -- Or different referenced table
        OR e.ReferencedTableKey != f.RelatedTableKey
        -- Or the same table name in another database (MY-027). An omitted RelatedTableSchema is the table's own database.
        OR e.ReferencedSchemaKey != IF(IFNULL(CHAR_LENGTH(TRIM(f.RelatedTableSchema)), 0) = 0, SchemaSmith_IdentifierKey(p_DatabaseName),
                                       SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(f.RelatedTableSchema)))
        -- Or different delete or update action. InnoDB has one rule under two names: an unstated rule reads RESTRICT on
        -- MariaDB and MySQL 5.7 and NO ACTION on MySQL 8.0, so the two compare equal or the key churned every deploy.
        OR CAST(REPLACE(UPPER(TRIM(e.DeleteRule)), 'RESTRICT', 'NO ACTION') AS BINARY) != CAST(REPLACE(UPPER(TRIM(COALESCE(f.DeleteAction, 'NO ACTION'))), 'RESTRICT', 'NO ACTION') AS BINARY)
        OR CAST(REPLACE(UPPER(TRIM(e.UpdateRule)), 'RESTRICT', 'NO ACTION') AS BINARY) != CAST(REPLACE(UPPER(TRIM(COALESCE(f.UpdateAction, 'NO ACTION'))), 'RESTRICT', 'NO ACTION') AS BINARY)
        -- Or different columns, compared case-insensitively as the engine does. Both sides are in the normalized form,
        -- so a hand-written `a`, `b` matches the catalog's list and a name holding a comma, space or backtick survives.
        OR CAST(LOWER(c.FkColumns) AS BINARY) != CAST(LOWER(SchemaSmith_NormalizeIndexColumns(f.Columns)) AS BINARY)
        -- Or different referenced columns
        OR CAST(LOWER(c.RefColumns) AS BINARY) != CAST(LOWER(SchemaSmith_NormalizeIndexColumns(f.RelatedColumns)) AS BINARY)
    );

    -- A key cannot be dropped and added under one name in one statement, and DDL is not transactional, so what would refuse
    -- the key as declared is found before anything is dropped: dropped first, the refused add left the table with no key.
    -- Two things refuse it: rows with no matching row in the referenced table, and (on a real run, after the index step)
    -- a referenced table with no index the key can use. A refused key keeps its old form and the rest of the run goes on,
    -- so the keys a table rebuild set aside still come back (STEP 2b); the run fails after that, naming it. Rows written
    -- between this read and the add can still refuse it.
    -- Filled by MissingIndexesAndConstraintsQuench in this session; empty otherwise.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_HeldIndexSwaps (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        DbKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        AuditName TEXT,
        Stmt TEXT,
        IsSwap TINYINT NOT NULL DEFAULT 1,
        OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF',
        Announced TINYINT NOT NULL DEFAULT 0,
        KEY ix_held (TableKey, IndexKey)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- MySQL 8.4 takes a key only on a whole primary or unique key while restrict_fk_on_non_standard_key is on. The setting is
    -- named only inside a prepared statement: a server without it would refuse to create this procedure.
    SET @ss_fk_strict := 0;
    IF p_WhatIf = 0 AND VERSION() NOT LIKE '%MariaDB%' THEN
        BEGIN
            DECLARE EXIT HANDLER FOR SQLEXCEPTION SET @ss_fk_strict := 0;
            PREPARE ss_fk_strict_stmt FROM 'SET @ss_fk_strict := @@SESSION.restrict_fk_on_non_standard_key';
            EXECUTE ss_fk_strict_stmt;
            DEALLOCATE PREPARE ss_fk_strict_stmt;
        END;
    END IF;
    SET v_FkStrict = IF(COALESCE(@ss_fk_strict, 0) = 1, 1, 0);

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKBreakingChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_FKBreakingChecks (RowId INT AUTO_INCREMENT PRIMARY KEY, AuditName VARCHAR(300), Stmt TEXT,
                                                          TableName VARCHAR(128) COLLATE utf8mb4_bin, ConstraintName VARCHAR(128) COLLATE utf8mb4_bin,
                                                          RefSchema VARCHAR(128) COLLATE utf8mb4_bin, RefTable VARCHAR(128) COLLATE utf8mb4_bin,
                                                          RefSchemaKey VARCHAR(260) COLLATE utf8mb4_bin, RefTableKey VARCHAR(260) COLLATE utf8mb4_bin,
                                                          RefColumns TEXT COLLATE utf8mb4_bin)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FKBreakingChecks (AuditName, Stmt, TableName, ConstraintName, RefSchema, RefTable, RefSchemaKey, RefTableKey, RefColumns)
    SELECT AuditName, BreakingRowsSql, TableName, ConstraintName, RefSchema, RefTable, RefSchemaKey, RefTableKey, RefColumns
      FROM _SchemaSmith_ModifiedFKs ORDER BY AuditName;
    SET @ss_fk_refused := 0;
    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKBreakingChecks) INTO @v_fkchk_id;
    WHILE @v_fkchk_id IS NOT NULL DO
        SELECT AuditName, Stmt INTO @ss_fk_audit, @exec_sql FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id;
        SET v_FkTableName = (SELECT TableName FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
        SET v_FkConstraintName = (SELECT ConstraintName FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
        SET @ss_fk_breaking := 0;
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
        IF @ss_fk_breaking > 0 THEN
            SET @ss_fk_refused := @ss_fk_refused + 1;
            UPDATE _SchemaSmith_ModifiedFKs SET Refused = 1 WHERE TableName = v_FkTableName AND ConstraintName = v_FkConstraintName;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse foreign key ', '  Foreign key '), @ss_fk_audit, ' as declared: ',
                                            @ss_fk_breaking, ' row(s) have no matching row in the referenced table; the key as it is stays'));
        ELSEIF p_WhatIf = 0 THEN
            -- Under WhatIf the index step changed nothing, so the referenced table's indexes are not yet what this run makes them.
            SET v_FkRefSchemaCi = (SELECT RefSchema FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
            SET v_FkRefTableCi = (SELECT RefTable FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
            SET v_FkRefSchemaKey = (SELECT RefSchemaKey FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
            SET v_FkRefTableKey = (SELECT RefTableKey FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
            SET v_FkRefColumns = (SELECT RefColumns FROM _SchemaSmith_FKBreakingChecks WHERE RowId = @v_fkchk_id);
            -- What the engine needs: an index whose leading columns are the referenced ones in order (a prefix or an
            -- expression part serves no key), or under the 8.4 setting a primary or unique key on exactly those columns.
            SET v_FkReady = (SELECT COUNT(*)
                               FROM (SELECT GROUP_CONCAT(IFNULL(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`', IF(s.SUB_PART IS NULL, '', '(prefix)')), '(expression)')
                                                         ORDER BY s.SEQ_IN_INDEX SEPARATOR ',') AS Cols,
                                            MAX(s.NON_UNIQUE) AS NonUnique
                                       FROM INFORMATION_SCHEMA.STATISTICS s
                                      WHERE s.TABLE_NAME = v_FkRefTableCi
                                        AND s.TABLE_SCHEMA = v_FkRefSchemaCi AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_FkRefSchemaKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_FkRefSchemaKey USING utf8mb3)) */
                                        AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = v_FkRefTableKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(v_FkRefTableKey USING utf8mb3)) */
                                        AND s.INDEX_TYPE NOT IN ('FULLTEXT', 'SPATIAL')
                                      GROUP BY s.INDEX_NAME) x
                              WHERE IF(v_FkStrict = 1,
                                       x.NonUnique = 0 AND CAST(LOWER(x.Cols) AS BINARY) = CAST(LOWER(v_FkRefColumns) AS BINARY),
                                       CAST(LEFT(CONCAT(LOWER(x.Cols), ','), CHAR_LENGTH(v_FkRefColumns) + 1) AS BINARY) = CAST(CONCAT(LOWER(v_FkRefColumns), ',') AS BINARY)));
            IF v_FkReady = 0 THEN
                -- The index step can have held back the swap that builds it: a foreign key on the old columns stopped it (1553),
                -- and when that key is this one, the swap can run once its old form is dropped below.
                SET v_FkHeld = (SELECT COUNT(*) FROM _SchemaSmith_HeldIndexSwaps h
                                  JOIN _SchemaSmith_Indexes i ON i.TableKey = h.TableKey AND i.IndexKey = h.IndexKey
                                 WHERE h.DbKey = v_DbKey AND v_FkRefSchemaKey = v_DbKey AND h.TableKey = v_FkRefTableKey
                                   AND IF(v_FkStrict = 1,
                                          i.IsUnique = 1 AND CAST(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)) AS BINARY) = CAST(LOWER(v_FkRefColumns) AS BINARY),
                                          CAST(LEFT(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)), ','), CHAR_LENGTH(v_FkRefColumns) + 1) AS BINARY)
                                              = CAST(CONCAT(LOWER(v_FkRefColumns), ',') AS BINARY)));
                IF v_FkHeld > 0 THEN
                    UPDATE _SchemaSmith_ModifiedFKs
                       SET HeldTableKey = v_FkRefTableKey,
                           HeldIndexKey = (SELECT MIN(h.IndexKey) FROM _SchemaSmith_HeldIndexSwaps h
                                             JOIN _SchemaSmith_Indexes i ON i.TableKey = h.TableKey AND i.IndexKey = h.IndexKey
                                            WHERE h.DbKey = v_DbKey AND h.TableKey = v_FkRefTableKey
                                              AND IF(v_FkStrict = 1,
                                                     i.IsUnique = 1 AND CAST(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)) AS BINARY) = CAST(LOWER(v_FkRefColumns) AS BINARY),
                                                     CAST(LEFT(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)), ','), CHAR_LENGTH(v_FkRefColumns) + 1) AS BINARY)
                                                         = CAST(CONCAT(LOWER(v_FkRefColumns), ',') AS BINARY)))
                     WHERE TableName = v_FkTableName AND ConstraintName = v_FkConstraintName;
                ELSE
                    SET @ss_fk_refused := @ss_fk_refused + 1;
                    UPDATE _SchemaSmith_ModifiedFKs SET Refused = 1 WHERE TableName = v_FkTableName AND ConstraintName = v_FkConstraintName;
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', CONVERT(@ss_fk_audit USING utf8mb4) COLLATE utf8mb4_unicode_ci, ' as declared: ',
                                                    CONVERT(v_FkRefSchemaCi USING utf8mb4) COLLATE utf8mb4_unicode_ci, '.',
                                                    CONVERT(v_FkRefTableCi USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                                    IF(v_FkStrict = 1, ' has no primary or unique key on exactly (', ' has no index that begins with ('),
                                                    CONVERT(v_FkRefColumns USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                                    IF(v_FkStrict = 1, '), which this server requires while restrict_fk_on_non_standard_key is on', ')'),
                                                    '; the key as it is stays'));
                END IF;
            END IF;
        END IF;
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKBreakingChecks WHERE RowId > @v_fkchk_id) INTO @v_fkchk_id;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKBreakingChecks;
    SET v_FkRefused = @ss_fk_refused;
    IF v_FkRefused > 0 AND p_WhatIf = 0 THEN
        -- A refused key is neither dropped nor counted as changed.
        DELETE FROM _SchemaSmith_ModifiedFKs WHERE Refused = 1;
    END IF;

    -- Drop modified FKs. A key ModifiedTableQuench already previewed as dropped is not counted twice.
    -- A table step names the key by the catalog's spellings, its table in lowercase on a server that folds names, and the
    -- package may spell the key in another case. A foreign key's name is held once per database whatever its case, so the
    -- names compare in lowercase on every server; inline, as an audit name can be longer than SchemaSmith_IdentifierKey takes.
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
    SELECT CONNECTION_ID(), 'foreignKey', m.AuditName, IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
    FROM _SchemaSmith_ModifiedFKs m
    WHERE NOT EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                       WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                         AND CONVERT(LOWER(a.ObjectName) USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(LOWER(m.AuditName) USING utf8mb4) COLLATE utf8mb4_bin);
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified foreign keys');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
        FROM _SchemaSmith_ModifiedFKs;
    ELSE
        -- Per-FK progress messages, set-based (preserves the per-FK log lines).
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified foreign keys');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop modified FK: ', TableName, '.', ConstraintName)
        FROM _SchemaSmith_ModifiedFKs;

        -- Snapshot the folded drop statements once: each table's FK drops (Ord 0) then its
        -- leftover auto-created index drops (Ord 1 — the index shares the FK name and survives
        -- the FK drop). Reading INFORMATION_SCHEMA once into the temp table keeps it out of the
        -- execution loop; Ord guarantees every FK drop runs before the matching index drop.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKModStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_FKModStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, IndexName VARCHAR(512) NULL)
            ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- Two separate INSERTs (not one UNION) because a MySQL TEMPORARY table cannot be
        -- referenced twice in one statement. AUTO_INCREMENT RowId is monotonic across the two,
        -- so the FK drops (inserted first) always get lower RowIds than the index drops.
        INSERT INTO _SchemaSmith_FKModStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
        FROM _SchemaSmith_ModifiedFKs
        GROUP BY TableName;
        -- The columns of each index a key on those tables can use, to tell whether the changed key still has one.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKModIndexes;
        CREATE TEMPORARY TABLE _SchemaSmith_FKModIndexes (RowId INT AUTO_INCREMENT PRIMARY KEY, TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL, IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL, IndexColumns TEXT, KEY ix_table (TableKey))
            ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FKModIndexes (TableKey, IndexKey, IndexColumns)
        SELECT SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME),
               GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`') ORDER BY s.SEQ_IN_INDEX SEPARATOR ',')
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(s.TABLE_NAME) IN (SELECT SchemaSmith_IdentifierKey(m.TableName) FROM _SchemaSmith_ModifiedFKs m)
         GROUP BY s.TABLE_NAME, s.INDEX_NAME
        -- A prefix, an expression, a descending part or another kind of index serves no key.
        HAVING COUNT(*) = SUM(s.INDEX_TYPE = 'BTREE' AND s.SUB_PART IS NULL AND s.COLUMN_NAME IS NOT NULL AND IFNULL(s.COLLATION, '') = 'A');
        -- An index named after a changed key can be dropped below, and then it serves no other key either. It counts only
        -- when it is sure to stay: the package declares it and it serves its own key as declared now.
        DELETE x FROM _SchemaSmith_FKModIndexes x
          JOIN _SchemaSmith_ModifiedFKs m
            ON SchemaSmith_IdentifierKey(m.TableName) = x.TableKey AND SchemaSmith_NameKeyCI(m.ConstraintName) = x.IndexKey
         WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.TableKey = x.TableKey AND i.IndexKey = x.IndexKey)
            OR NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                            WHERE f.TableKey = x.TableKey AND f.KeyNameKey = x.IndexKey
                              AND CAST(LEFT(CONCAT(LOWER(x.IndexColumns), ','), CHAR_LENGTH(SchemaSmith_NormalizeIndexColumns(f.Columns)) + 1) AS BINARY)
                                  = CAST(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(f.Columns)), ',') AS BINARY));

        -- One index to a statement: another key can need the index, and the rest of the table's drops still run.
        INSERT INTO _SchemaSmith_FKModStmts (Stmt, IndexName)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(m.TableName), '` ',
                      'DROP INDEX `', SchemaSmith_EscapeBackticks(m.ConstraintName), '`'),
               CONCAT(m.TableName, '.', m.ConstraintName)
        FROM _SchemaSmith_ModifiedFKs m
        JOIN INFORMATION_SCHEMA.STATISTICS s
            ON s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
            AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(m.TableName)
            AND SchemaSmith_NameKeyCI(s.INDEX_NAME) = SchemaSmith_NameKeyCI(m.ConstraintName)
            AND s.SEQ_IN_INDEX = 1
        -- An index of the key's name that the package declares is the package's: dropped here, after the index pass,
        -- it was gone until the next deploy put it back. It stays only while the key as declared now has an index to use:
        -- without one the server makes its own, under this same name, and the key could not be added (1061).
        WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                           WHERE i.TableKey = SchemaSmith_IdentifierKey(m.TableName)
                             AND i.IndexKey = SchemaSmith_NameKeyCI(m.ConstraintName))
           OR NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                            JOIN _SchemaSmith_FKModIndexes x ON x.TableKey = f.TableKey
                           WHERE f.TableKey = SchemaSmith_IdentifierKey(m.TableName)
                             AND f.KeyNameKey = SchemaSmith_NameKeyCI(m.ConstraintName)
                             AND CAST(LEFT(CONCAT(LOWER(x.IndexColumns), ','), CHAR_LENGTH(SchemaSmith_NormalizeIndexColumns(f.Columns)) + 1) AS BINARY)
                                 = CAST(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(f.Columns)), ',') AS BINARY));
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKModIndexes;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKModStmts) INTO @v_fkmod_id;
        WHILE @v_fkmod_id IS NOT NULL DO
            SELECT Stmt, IndexName INTO @exec_sql, @ss_fk_index FROM _SchemaSmith_FKModStmts WHERE RowId = @v_fkmod_id;
            PREPARE stmt FROM @exec_sql;
            SET @ss_fk_needs_index := 0;
            BEGIN
                -- A key the package does not own can use the dropped key's index; the index stays while it does.
                DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                EXECUTE stmt;
            END;
            DEALLOCATE PREPARE stmt;
            IF @ss_fk_needs_index = 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Kept index ', @ss_fk_index, ': a foreign key needs it'));
            END IF;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKModStmts WHERE RowId > @v_fkmod_id) INTO @v_fkmod_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKModStmts;

        -- A swap the index step held back because a foreign key needed the old columns, where that key is one changed here:
        -- its old form is gone now, so the swap runs. The swap is one statement, so a refused one (rows the new index
        -- forbids, or another key still on the old columns) leaves the old index, and each key that waited for it goes back
        -- as it was, with checks off as it stood over its rows, and is counted with the refusals.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKHeldRuns;
        CREATE TEMPORARY TABLE _SchemaSmith_FKHeldRuns (RowId INT AUTO_INCREMENT PRIMARY KEY, TableKey VARCHAR(260) COLLATE utf8mb4_bin,
                                                        IndexKey VARCHAR(260) COLLATE utf8mb4_bin, AuditName TEXT, Stmt TEXT, IsSwap TINYINT, OnlineMode VARCHAR(8))
            ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FKHeldRuns (TableKey, IndexKey, AuditName, Stmt, IsSwap, OnlineMode)
        SELECT h.TableKey, h.IndexKey, h.AuditName, h.Stmt, h.IsSwap, h.OnlineMode
          FROM _SchemaSmith_HeldIndexSwaps h
         WHERE h.DbKey = v_DbKey
           AND EXISTS (SELECT 1 FROM _SchemaSmith_ModifiedFKs m WHERE m.HeldTableKey = h.TableKey AND m.HeldIndexKey = h.IndexKey);
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKHeldRuns) INTO @v_fkheld_id;
        WHILE @v_fkheld_id IS NOT NULL DO
            SELECT TableKey, IndexKey, AuditName, Stmt, IsSwap, OnlineMode
              INTO @ss_held_table, @ss_held_index, @ss_auditname, @exec_sql, @ss_swap, @ss_online_mode
              FROM _SchemaSmith_FKHeldRuns WHERE RowId = @v_fkheld_id;
            SET @ss_online_form := NULL;
            SET v_FkFailErrno = 0;
            SET v_FkFailError = NULL;
            BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                    GET DIAGNOSTICS CONDITION 1 v_FkFailErrno = MYSQL_ERRNO, v_FkFailError = MESSAGE_TEXT;
                CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 0, IF(@ss_swap = 2, 2, 0), p_DatabaseName, SUBSTRING_INDEX(@ss_auditname, '.', 1), @ss_online_form);
            END;
            IF v_FkFailErrno = 0 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Replaced index ', @ss_auditname, ' once the changed foreign key that needed its old columns was dropped'));
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped');
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'created', @ss_online_form);
                DELETE FROM _SchemaSmith_HeldIndexSwaps WHERE DbKey = v_DbKey AND TableKey = @ss_held_table AND IndexKey = @ss_held_index;
            ELSE
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  WARNING: Kept index ', @ss_auditname, ' unchanged: ',
                                                IF(v_FkFailErrno = 1553, 'a foreign key needs its current columns',
                                                   CONCAT('its replacement was refused (', COALESCE(v_FkFailError, ''), ')'))));
                UPDATE _SchemaSmith_HeldIndexSwaps SET Announced = 1 WHERE DbKey = v_DbKey AND TableKey = @ss_held_table AND IndexKey = @ss_held_index;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKPutBack;
                CREATE TEMPORARY TABLE _SchemaSmith_FKPutBack (RowId INT AUTO_INCREMENT PRIMARY KEY, AuditName VARCHAR(300), Stmt TEXT,
                                                               TableName VARCHAR(128) COLLATE utf8mb4_bin, ConstraintName VARCHAR(128) COLLATE utf8mb4_bin)
                    ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                INSERT INTO _SchemaSmith_FKPutBack (AuditName, Stmt, TableName, ConstraintName)
                SELECT AuditName, OldKeySql, TableName, ConstraintName FROM _SchemaSmith_ModifiedFKs
                 WHERE HeldTableKey = @ss_held_table AND HeldIndexKey = @ss_held_index;
                SET v_SavedChecks = @@SESSION.foreign_key_checks;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKPutBack) INTO @v_fkback_id;
                WHILE @v_fkback_id IS NOT NULL DO
                    SELECT AuditName, Stmt, TableName, ConstraintName INTO @ss_fk_audit, @exec_sql, @ss_back_table, @ss_back_key
                      FROM _SchemaSmith_FKPutBack WHERE RowId = @v_fkback_id;
                    SET @ss_back_error := NULL;
                    IF @exec_sql IS NULL THEN
                        SET @ss_back_error := 'its definition could not be read';
                    ELSE
                        BEGIN
                            DECLARE EXIT HANDLER FOR SQLEXCEPTION
                            BEGIN
                                GET DIAGNOSTICS CONDITION 1 @ss_back_error = MESSAGE_TEXT;
                                SET SESSION foreign_key_checks = v_SavedChecks;
                            END;
                            SET SESSION foreign_key_checks = 0;
                            PREPARE stmt FROM @exec_sql;
                            EXECUTE stmt;
                            DEALLOCATE PREPARE stmt;
                            SET SESSION foreign_key_checks = v_SavedChecks;
                        END;
                    END IF;
                    SET @ss_fk_refused := @ss_fk_refused + 1;
                    SET v_FkRefused = v_FkRefused + 1;
                    IF @ss_back_error IS NULL THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', @ss_fk_audit, ' as declared needs index ', @ss_auditname,
                                                        ' as declared, which was not built; the key is back as it was'));
                        -- Not dropped after all, so not reported as dropped.
                        DELETE FROM SchemaSmith_ChangeAudit
                         WHERE SessionId = CONNECTION_ID() AND ObjectType = 'foreignKey' AND ActionType = 'dropped'
                           AND CONVERT(LOWER(ObjectName) USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(LOWER(@ss_fk_audit) USING utf8mb4) COLLATE utf8mb4_bin;
                    ELSE
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  WARNING: Foreign key ', @ss_fk_audit, ' was dropped and could not be put back (', @ss_back_error,
                                                        '). To restore it as it was, run: ', COALESCE(@exec_sql, '(unknown)')));
                    END IF;
                    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKPutBack WHERE RowId > @v_fkback_id) INTO @v_fkback_id;
                END WHILE;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKPutBack;
            END IF;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKHeldRuns WHERE RowId > @v_fkheld_id) INTO @v_fkheld_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKHeldRuns;
        SET v_FkFailErrno = 0;
        SET v_FkFailError = NULL;
    END IF;
    -- A held swap no changed key here was waiting for stays held, with the warning the index step left to this step.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    SELECT CONNECTION_ID(), CONCAT('  WARNING: Kept index ', AuditName, ' unchanged: a foreign key needs its current columns')
      FROM _SchemaSmith_HeldIndexSwaps
     WHERE DbKey = v_DbKey AND Announced = 0;
    DELETE FROM _SchemaSmith_HeldIndexSwaps WHERE DbKey = v_DbKey;

    -- =========================================================================
    -- STEP 2: Create missing foreign keys
    -- =========================================================================
    -- FK existence after the modified-FK drops above, so a dropped FK is seen as missing and recreated.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkExist;
    CREATE TEMPORARY TABLE _SchemaSmith_FkExist (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, ConstraintKey)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_FkExist (TableKey, ConstraintKey, TableName, ConstraintName)
    SELECT SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME),
           CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4)
      FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
     WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

    -- Under WhatIf a key previewed as dropped was not really dropped, but the real run re-creates it, so it counts as missing.
    -- The preview names the key by the catalog's spellings; compared in lowercase, as above.
    IF p_WhatIf = 1 THEN
        DELETE fe FROM _SchemaSmith_FkExist fe
          JOIN _SchemaSmith_ForeignKeys f ON f.TableKey = fe.TableKey AND f.KeyNameKey = fe.ConstraintKey
          JOIN SchemaSmith_ChangeAudit a
            ON a.SessionId = CONNECTION_ID() AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'foreignKey'
           AND CONVERT(LOWER(a.ObjectName) USING utf8mb4) COLLATE utf8mb4_bin
               = CONVERT(LOWER(CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName))) USING utf8mb4) COLLATE utf8mb4_bin;
    END IF;

    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing foreign keys');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(
                      'ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', f.TableName,
                      ' ADD CONSTRAINT ', f.KeyName,
                      ' FOREIGN KEY (', f.Columns, ')',
                      ' REFERENCES ',
                      CASE WHEN f.RelatedTableSchema IS NOT NULL AND f.RelatedTableSchema != ''
                           THEN CONCAT('`', SchemaSmith_EscapeBackticks(f.RelatedTableSchema), '`.')
                           ELSE CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.')
                      END,
                      f.RelatedTable, ' (', f.RelatedColumns, ')',
                      ' ON DELETE ', f.DeleteAction,
                      ' ON UPDATE ', f.UpdateAction)
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        );

        -- #363: WhatIf twin of the ELSE-branch 'foreignKey'/'created' audit; same source/predicate, wouldCreate.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName)), 'wouldCreate'
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        );
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing foreign keys');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Create FK: ', SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName),
            CASE WHEN COALESCE(f.VariantName, '') <> '' THEN CONCAT(' (variant: ', f.VariantName, ')') ELSE '' END)
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        );

        -- Fold each table's missing-FK creates into one multi-clause ALTER, materialize, execute.
        -- Object-change audit (#243 E5): one row per FK about to be created. The create statement
        -- below folds a table's FKs into one ALTER, so per-FK audit uses the same pre-create NOT
        -- EXISTS predicate (evaluated before the ALTER runs). Same INFORMATION_SCHEMA read pattern
        -- the statement build below uses — not the #337 set-based-UPDATE shape.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName)), 'created'
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        );

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKCreateStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_FKCreateStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FKCreateStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', f.TableName, ' ',
                      GROUP_CONCAT(
                          CONCAT(
                              'ADD CONSTRAINT ', f.KeyName,
                              ' FOREIGN KEY (', f.Columns, ')',
                              ' REFERENCES ',
                              CASE WHEN f.RelatedTableSchema IS NOT NULL AND f.RelatedTableSchema != ''
                                   THEN CONCAT('`', SchemaSmith_EscapeBackticks(f.RelatedTableSchema), '`.')
                                   ELSE CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.')
                              END,
                              f.RelatedTable, ' (', f.RelatedColumns, ')',
                              ' ON DELETE ', f.DeleteAction,
                              ' ON UPDATE ', f.UpdateAction)
                          ORDER BY f.KeyName COLLATE utf8mb4_unicode_ci, f.KeyName SEPARATOR ', '))
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        )
          AND NOT EXISTS (
            SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys sa
            WHERE SchemaSmith_IdentifierKey(sa.ChildSchema) = v_DbKey
              AND SchemaSmith_IdentifierKey(sa.ChildTable) = f.TableKey
              AND SchemaSmith_NameKeyCI(sa.KeyName) = f.KeyNameKey
        )
        GROUP BY f.TableName;

        -- A failed create stops the creates, but the keys a table rebuild set aside still come back (STEP 2b) before the run
        -- fails with it. With none set aside, the error goes up as it is. (Read before: a statement that reads a table inside
        -- the handler would clear the error RESIGNAL passes on.)
        SELECT (SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys) INTO @ss_fk_any_set_aside;
        create_missing: BEGIN
            DECLARE EXIT HANDLER FOR SQLEXCEPTION
            BEGIN
                GET DIAGNOSTICS CONDITION 1 v_FkFailErrno = MYSQL_ERRNO, v_FkFailError = MESSAGE_TEXT;
                IF @ss_fk_any_set_aside = 0 THEN
                    RESIGNAL;
                END IF;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Creating foreign keys failed: ', COALESCE(v_FkFailError, ''),
                                                '. The keys a table rebuild set aside are restored before the run stops.'));
            END;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKCreateStmts) INTO @v_fkcreate_id;
            WHILE @v_fkcreate_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_FKCreateStmts WHERE RowId = @v_fkcreate_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKCreateStmts WHERE RowId > @v_fkcreate_id) INTO @v_fkcreate_id;
            END WHILE;
        END create_missing;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKCreateStmts;

        -- A declared key a table rebuild set aside is added on its own: another deploy's STEP 2b can restore it between
        -- the look above and this ADD, and a key already back is done with (as STEP 2b treats it), not a failure.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKCreateOne;
        CREATE TEMPORARY TABLE _SchemaSmith_FKCreateOne (
            RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin, KeyNameKey VARCHAR(260) COLLATE utf8mb4_bin, AuditName VARCHAR(300)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FKCreateOne (Stmt, TableKey, KeyNameKey, AuditName)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', f.TableName,
                      ' ADD CONSTRAINT ', f.KeyName,
                      ' FOREIGN KEY (', f.Columns, ')',
                      ' REFERENCES ',
                      CASE WHEN f.RelatedTableSchema IS NOT NULL AND f.RelatedTableSchema != ''
                           THEN CONCAT('`', SchemaSmith_EscapeBackticks(f.RelatedTableSchema), '`.')
                           ELSE CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.')
                      END,
                      f.RelatedTable, ' (', f.RelatedColumns, ')',
                      ' ON DELETE ', f.DeleteAction,
                      ' ON UPDATE ', f.UpdateAction),
               f.TableKey, f.KeyNameKey,
               CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName))
        FROM _SchemaSmith_ForeignKeys f
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        )
          AND EXISTS (
            SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys sa
            WHERE SchemaSmith_IdentifierKey(sa.ChildSchema) = v_DbKey
              AND SchemaSmith_IdentifierKey(sa.ChildTable) = f.TableKey
              AND SchemaSmith_NameKeyCI(sa.KeyName) = f.KeyNameKey
        );

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKCreateOne) INTO @v_fkone_id;
        WHILE @v_fkone_id IS NOT NULL DO
            SELECT Stmt, TableKey, KeyNameKey, AuditName INTO @exec_sql, @v_fkone_table, @v_fkone_key, @v_fkone_audit
              FROM _SchemaSmith_FKCreateOne WHERE RowId = @v_fkone_id;
            BEGIN
                DECLARE v_OneErrno INT DEFAULT 0;
                DECLARE v_OneError VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
                BEGIN
                    DECLARE EXIT HANDLER FOR SQLEXCEPTION
                        GET DIAGNOSTICS CONDITION 1 v_OneErrno = MYSQL_ERRNO, v_OneError = MESSAGE_TEXT;
                    PREPARE stmt FROM @exec_sql;
                    EXECUTE stmt;
                    DEALLOCATE PREPARE stmt;
                END;
                IF v_OneErrno <> 0 THEN
                    IF EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                                WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                                  AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = @v_fkone_table /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(@v_fkone_table USING utf8mb3)) */
                                  AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY' AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = @v_fkone_key) THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  ', @v_fkone_audit, ': already in place, another deploy restored it first'));
                        DELETE FROM SchemaSmith_ChangeAudit
                         WHERE SessionId = CONNECTION_ID() AND ObjectType = 'foreignKey' AND ActionType = 'created'
                           AND CONVERT(ObjectName USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@v_fkone_audit USING utf8mb4) COLLATE utf8mb4_unicode_ci;
                    ELSE
                        -- Raised after STEP 2b, which puts this key back as it was from its record (the old form, over the
                        -- rows it had), so the declaration the rows refuse does not cost the table its key.
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  ', @v_fkone_audit, ' failed: ', v_OneError));
                        DELETE FROM SchemaSmith_ChangeAudit
                         WHERE SessionId = CONNECTION_ID() AND ObjectType = 'foreignKey' AND ActionType = 'created'
                           AND CONVERT(ObjectName USING utf8mb4) COLLATE utf8mb4_unicode_ci = CONVERT(@v_fkone_audit USING utf8mb4) COLLATE utf8mb4_unicode_ci;
                        IF v_FkFailErrno = 0 THEN
                            SET v_FkFailErrno = v_OneErrno;
                            SET v_FkFailError = v_OneError;
                        END IF;
                    END IF;
                END IF;
            END;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKCreateOne WHERE RowId > @v_fkone_id) INTO @v_fkone_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKCreateOne;
    END IF;

    -- =========================================================================
    -- STEP 2b: Restore the foreign keys a table rebuild set aside
    -- =========================================================================
    -- SchemaSmith_RebuildTable drops every key that references the table it rebuilds and records it here. A key back
    -- on its table -- declared and added above, or re-created by hand -- is done with; one whose table is gone cannot
    -- come back; one this product owns and no longer declares stays dropped, as the pass below drops it on a table that
    -- was not rebuilt. Every other one is added again from its captured definition, with checks off so it comes back
    -- over the rows it had. A key whose table has no index for it yet waits for the run that puts that index back,
    -- which may not be this one. Any run restores any of them, and one that fails stays recorded, named in the error.
    IF EXISTS (SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Restore foreign keys set aside by a table rebuild');
        -- Same definition as in SchemaSmith_RebuildTable, which fills it; empty when no rebuild ran in this session.
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_SetAsideThisRun (
            ChildSchema VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
            ChildTable VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
            KeyName VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
            ParentSchema VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
            ParentTable VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
            ChildColumnNames TEXT COLLATE utf8mb4_bin NOT NULL,
            ReferencedColumnNames TEXT COLLATE utf8mb4_bin NOT NULL,
            DeleteRule VARCHAR(64) NOT NULL,
            UpdateRule VARCHAR(64) NOT NULL,
            PRIMARY KEY (ChildSchema, ChildTable, KeyName)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        SET v_SavedChecks = @@SESSION.foreign_key_checks;
        SET v_SaId = (SELECT MIN(Id) FROM SchemaSmith_RebuildSetAsideForeignKeys);
        WHILE v_SaId IS NOT NULL DO
            SELECT ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule
              INTO v_SaChildSchema, v_SaChildTable, v_SaKeyName, v_SaParentSchema, v_SaParentTable, v_SaChildNames, v_SaRefNames,
                   v_SaDeleteRule, v_SaUpdateRule
              FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
            -- A key this run set aside is restored from this session's own copy, read from the catalog. Any other row -- left
            -- by a run that stopped, or written by someone else -- is only ever rebuilt from checked parts, below.
            SELECT COUNT(*) INTO v_SaThisRun FROM _SchemaSmith_SetAsideThisRun m
             WHERE CAST(m.ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(m.ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
               AND CAST(m.KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY) AND CAST(m.ParentSchema AS BINARY) = CAST(v_SaParentSchema AS BINARY)
               AND CAST(m.ParentTable AS BINARY) = CAST(v_SaParentTable AS BINARY);
            IF v_SaThisRun > 0 THEN
                SELECT m.ChildColumnNames, m.ReferencedColumnNames, m.DeleteRule, m.UpdateRule
                  INTO v_SaChildNames, v_SaRefNames, v_SaDeleteRule, v_SaUpdateRule
                  FROM _SchemaSmith_SetAsideThisRun m
                 WHERE CAST(m.ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(m.ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
                   AND CAST(m.KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY);
            END IF;
            SET v_SaChildCi = v_SaChildSchema;
            SET v_SaParentCi = v_SaParentSchema;
            SET v_SaLabel = CONCAT(v_SaChildSchema, '.', v_SaChildTable, '.', v_SaKeyName);

            -- Taken before the key is looked for, and held until it is restored or cleared: a rebuild records its keys and
            -- drops them under this lock, so a key read as still there by a pass that only checked the lock afterwards had
            -- been dropped in between, and clearing its record lost it. Another pass holds it only for one key, so it waits.
            SET v_SaLock = CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT(v_SaParentSchema, '.', v_SaParentTable), 256), 32));
            IF COALESCE(GET_LOCK(v_SaLock, 10), 0) <> 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', v_SaLabel, ' waits: another deploy is still rebuilding ', v_SaParentSchema, '.', v_SaParentTable));
            ELSE
            BEGIN
            DECLARE EXIT HANDLER FOR SQLEXCEPTION
            BEGIN
                DO RELEASE_LOCK(v_SaLock);
                RESIGNAL;
            END;
            -- Read before the lock, so the deploy that held it may have cleared it since, a key its product removed among them.
            SELECT COUNT(*) INTO v_SaRecorded FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
            -- A row can name a table in a database that is gone, or one this account may not read: the first is a table that
            -- no longer exists; the second is named and left, and neither stops the restore of the others.
            SET v_SaUnreadable = NULL;
            BEGIN
                DECLARE EXIT HANDLER FOR 1049 SET v_SaChildExists = 0;
                DECLARE EXIT HANDLER FOR 1044, 1142, 1143
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_SaUnreadable = MESSAGE_TEXT;
                    SET v_SaChildExists = 1;
                END;
                CALL SchemaSmith_BaseTableExists(v_SaChildSchema, v_SaChildTable, v_SaChildExists);
            END;
            SELECT COUNT(*) INTO v_SaKeyExists FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
             WHERE tc.TABLE_SCHEMA = v_SaChildCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaChildSchema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildSchema, LOWER(v_SaChildSchema)) USING utf8mb3)) */
               AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaChildTable) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildTable, LOWER(v_SaChildTable)) USING utf8mb3)) */
               AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY' AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(v_SaKeyName);
            -- The referenced table too, when it is in this database: one another session's DDL holds reads as having no
            -- columns, so its existence check raises the skip (the deploy waits and runs the step again) before its columns
            -- are read, rather than the key being reported as naming columns its table does not have.
            IF SchemaSmith_IdentifierKey(v_SaParentSchema) = v_DbKey THEN
                BEGIN
                    DECLARE EXIT HANDLER FOR 1049, 1044, 1142, 1143 SET v_SaParentExists = 0;
                    CALL SchemaSmith_BaseTableExists(v_SaParentSchema, v_SaParentTable, v_SaParentExists);
                END;
            END IF;
            -- Checked once the child is known to be there and readable: a catalog read of a table another session's DDL holds
            -- is raised by the existence check above, not read here as a list of columns that do not exist.
            SET v_SaChildColumns = SchemaSmith_SetAsideColumns(v_SaChildNames, v_SaChildSchema, v_SaChildTable);
            SET v_SaRefColumns = SchemaSmith_SetAsideColumns(v_SaRefNames, v_SaParentSchema, v_SaParentTable);
            SET v_SaProblem = CASE
                WHEN SchemaSmith_IdentifierKey(v_SaParentSchema) <> v_DbKey THEN 'it names a referenced table outside this database'
                WHEN v_SaParentExists = 0 THEN CONCAT('its referenced table ', v_SaParentSchema, '.', v_SaParentTable, ' no longer exists')
                WHEN UPPER(v_SaDeleteRule) NOT IN ('RESTRICT', 'CASCADE', 'SET NULL', 'NO ACTION', 'SET DEFAULT')
                  OR UPPER(v_SaUpdateRule) NOT IN ('RESTRICT', 'CASCADE', 'SET NULL', 'NO ACTION', 'SET DEFAULT')
                    THEN 'its ON DELETE or ON UPDATE action is not one a foreign key can have'
                WHEN v_SaRefColumns IS NULL THEN CONCAT('its referenced columns are not columns of ', v_SaParentSchema, '.', v_SaParentTable)
                WHEN v_SaChildColumns IS NULL THEN CONCAT('its columns are not columns of ', v_SaChildSchema, '.', v_SaChildTable)
                WHEN JSON_LENGTH(v_SaChildNames) <> JSON_LENGTH(v_SaRefNames) THEN 'it has a different number of columns and referenced columns'
                ELSE NULL END;
            SET v_SaStatement = IF(v_SaChildColumns IS NULL OR v_SaRefColumns IS NULL OR v_SaProblem LIKE 'its ON DELETE%', NULL,
                CONCAT('ALTER TABLE ', SchemaSmith_SafeBacktickWrap(v_SaChildSchema), '.', SchemaSmith_SafeBacktickWrap(v_SaChildTable),
                       ' ADD CONSTRAINT ', SchemaSmith_SafeBacktickWrap(v_SaKeyName), ' FOREIGN KEY (', v_SaChildColumns, ') REFERENCES ',
                       SchemaSmith_SafeBacktickWrap(v_SaParentSchema), '.', SchemaSmith_SafeBacktickWrap(v_SaParentTable), ' (', v_SaRefColumns,
                       ') ON DELETE ', UPPER(v_SaDeleteRule), ' ON UPDATE ', UPPER(v_SaUpdateRule)));
            SET v_SaRemoved = 0;
            IF p_DropForeignKeysRemovedFromProduct = 1 AND SchemaSmith_IdentifierKey(v_SaChildSchema) = v_DbKey
               AND EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                            WHERE SchemaSmith_OwnedNameMatches(po.ObjectName, v_SaChildTable, v_SaKeyName) = 1
                              AND po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
                              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'FOREIGN KEY' COLLATE utf8mb4_unicode_ci)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                WHERE f.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) AND f.KeyNameKey = SchemaSmith_NameKeyCI(v_SaKeyName))
               AND COALESCE((SELECT t.DropForeignKeysRemovedFromProduct FROM _SchemaSmith_Tables t
                              WHERE t.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) LIMIT 1), 1) = 1 THEN
                SET v_SaRemoved = 1;
            END IF;

            -- The referenced table, with an index whose leading columns are the key's, in order: what the engine needs.
            SELECT COUNT(*) INTO v_SaParentReady
              FROM (SELECT GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`') ORDER BY s.SEQ_IN_INDEX SEPARATOR ',') AS Cols
                      FROM INFORMATION_SCHEMA.STATISTICS s
                     WHERE s.TABLE_SCHEMA = v_SaParentCi AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaParentSchema) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaParentSchema, LOWER(v_SaParentSchema)) USING utf8mb3)) */
                       AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaParentTable) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaParentTable, LOWER(v_SaParentTable)) USING utf8mb3)) */
                       AND s.INDEX_TYPE NOT IN ('FULLTEXT', 'SPATIAL')
                     GROUP BY s.INDEX_NAME) x
             WHERE CAST(LOWER(LEFT(x.Cols, CHAR_LENGTH(v_SaRefColumns))) AS BINARY) = CAST(LOWER(v_SaRefColumns) AS BINARY)
               AND (CHAR_LENGTH(x.Cols) = CHAR_LENGTH(v_SaRefColumns)
                    OR CAST(SUBSTRING(x.Cols, CHAR_LENGTH(v_SaRefColumns) + 1, 1) AS BINARY) = CAST(',' AS BINARY));

            IF v_SaRecorded = 0 OR v_SaChildExists = 0 OR v_SaKeyExists > 0 OR v_SaRemoved = 1 THEN
                IF v_SaChildExists = 0 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Not restoring foreign key ', v_SaLabel, ': the table no longer exists'));
                END IF;
                IF p_WhatIf = 0 THEN
                    DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                END IF;
            ELSEIF v_SaUnreadable IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys: ',
                        'this account cannot read its table (', v_SaUnreadable, '). Its row is left in place.'));
            ELSEIF v_SaProblem IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys: ',
                        v_SaProblem, '. Its row is left in place; delete it once reviewed.'));
            ELSEIF v_SaThisRun = 0 AND SchemaSmith_IdentifierKey(v_SaChildSchema) <> v_DbKey THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys by an earlier run: ',
                        'its table is in another database, so a person should review it. To restore it, run: ', v_SaStatement,
                        ' -- then delete its row. Its row is left in place.'));
            ELSEIF v_SaParentReady = 0 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', v_SaLabel, ' waits: ', v_SaParentSchema, '.', v_SaParentTable,
                        ' has no index for it to reference yet'));
            ELSE
                SET @exec_sql = v_SaStatement;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Restoring foreign key ', v_SaLabel, IF(v_SaThisRun > 0, '', ' (recorded by an earlier run)')));
                IF p_WhatIf = 1 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @exec_sql);
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'wouldCreate');
                ELSE
                    SET v_SaThisFailed = 0;
                    BEGIN
                        DECLARE EXIT HANDLER FOR SQLEXCEPTION
                        BEGIN
                            GET DIAGNOSTICS CONDITION 1 v_SaError = MESSAGE_TEXT;
                            SET SESSION foreign_key_checks = v_SavedChecks;
                            SET v_SaThisFailed = 1;
                        END;
                        SET SESSION foreign_key_checks = 0;
                        PREPARE stmt FROM @exec_sql;
                        EXECUTE stmt;
                        DEALLOCATE PREPARE stmt;
                        SET SESSION foreign_key_checks = v_SavedChecks;
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'created');
                        DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        DELETE FROM _SchemaSmith_SetAsideThisRun
                         WHERE CAST(ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
                           AND CAST(KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY);
                    END;
                    -- Another deploy in this database can restore the same key, or drop its table, between the look above
                    -- and the ADD. Either way there is nothing left to restore, and this deploy does not fail for it.
                    IF v_SaThisFailed = 1 THEN
                        CALL SchemaSmith_BaseTableExists(v_SaChildSchema, v_SaChildTable, v_SaChildExists);
                        SELECT COUNT(*) INTO v_SaKeyExists FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                         WHERE tc.TABLE_SCHEMA = v_SaChildCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaChildSchema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildSchema, LOWER(v_SaChildSchema)) USING utf8mb3)) */
                           AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaChildTable) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildTable, LOWER(v_SaChildTable)) USING utf8mb3)) */
                           AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY' AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(v_SaKeyName);
                        IF v_SaChildExists = 0 OR v_SaKeyExists > 0 THEN
                            DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        ELSE
                            SET v_SaFailed = CONCAT_WS('; ', v_SaFailed, CONCAT(v_SaLabel, ' (', v_SaError, ')'));
                        END IF;
                    END IF;
                END IF;
            END IF;
            DO RELEASE_LOCK(v_SaLock);
            END;
            END IF;
            SET v_SaId = (SELECT MIN(Id) FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id > v_SaId);
        END WHILE;
        IF v_SaFailed IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Foreign keys set aside by a table rebuild could not be restored, and stay recorded for the next run: ', v_SaFailed,
                    '. To give one up, delete its row from SchemaSmith_RebuildSetAsideForeignKeys.'));
            SET @ss_msg = LEFT(CONCAT('Foreign keys set aside by a table rebuild could not be restored: ', v_SaFailed), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;

    -- What STEP 2 held back, now that the keys a table rebuild set aside are back. SIGNAL carries 128 characters; the deploy
    -- log keeps the whole error.
    IF v_FkFailErrno <> 0 THEN
        SET @ss_msg = LEFT(v_FkFailError, 128);
        SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = @ss_msg, MYSQL_ERRNO = v_FkFailErrno;
    END IF;
    IF v_FkRefused > 0 AND p_WhatIf = 0 THEN
        -- Keep < 128 chars: MySQL refuses an over-long MESSAGE_TEXT.
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'A changed foreign key was refused and kept as it is. See the deploy log for the keys and why.';
    END IF;

    -- =========================================================================
    -- STEP 3: Update ProductOwnership for managed foreign keys
    -- =========================================================================
    -- Rebuilt to the post-create state for the ownership and by-absence passes below.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkExist;
    CREATE TEMPORARY TABLE _SchemaSmith_FkExist (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, ConstraintKey)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_FkExist (TableKey, ConstraintKey, TableName, ConstraintName)
    SELECT SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME),
           CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4)
      FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
     WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

    IF p_WhatIf = 0 THEN
        -- Track foreign keys
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName)
        SELECT p_ProductName, '', p_DatabaseName, 'FOREIGN KEY',
               CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName))
        FROM _SchemaSmith_ForeignKeys f
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_FkExist fe
            WHERE fe.TableKey = f.TableKey
              AND fe.ConstraintKey = f.KeyNameKey
        );
    END IF;

    -- =========================================================================
    -- No-drop protection tier (#270): capture foreign keys that WOULD have been dropped by absence
    -- but are suppressed. Same by-absence predicate as STEP 4's _SchemaSmith_FKsToDrop build below,
    -- minus the env p_DropForeignKeysRemovedFromProduct gate (protection forces it false, so STEP 4
    -- is skipped) but keeping the per-table opt-out. Materialize the INFORMATION_SCHEMA read into a
    -- temp first (crash-safety), then a discrete audit insert. Audit rows only, so it runs regardless
    -- of p_WhatIf. The capture signal is the session user-variable @ss_capture_would_drop set by the
    -- caller on the connection (this proc takes no new parameter). ObjectName mirrors STEP 4's
    -- 'foreignKey'/'dropped' audit: CONCAT(TableName, '.', ConstraintName).
    IF COALESCE(@ss_capture_would_drop, 0) = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropFKs;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropFKs (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT IGNORE INTO _SchemaSmith_WouldDropFKs (TableName, ConstraintName)
        SELECT fe.TableName, fe.ConstraintName
        FROM _SchemaSmith_FkExist fe
        -- Any key on a table the package declares, whoever made it, as on SQL Server and PostgreSQL; a table it does not
        -- declare is not its to change.
        WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                       WHERE t.TableKey = fe.TableKey AND COALESCE(t.DropForeignKeysRemovedFromProduct, 1) = 1)
          -- Not in current definition
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_ForeignKeys f
              WHERE f.TableKey = fe.TableKey AND f.KeyNameKey = fe.ConstraintKey
          );

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropFKs;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropFKs;
    END IF;

    -- =========================================================================
    -- STEP 4: Drop FKs on the package's tables that it does not declare
    -- Gated by DropForeignKeysRemovedFromProduct (decoupled from DropUnknownIndexes):
    -- MySQL FK cleanup no longer requires enabling index drops.
    -- =========================================================================
    IF p_DropForeignKeysRemovedFromProduct = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_FKsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT IGNORE INTO _SchemaSmith_FKsToDrop (TableName, ConstraintName)
        SELECT fe.TableName, fe.ConstraintName
        FROM _SchemaSmith_FkExist fe
        -- Any key on a table the package declares, whoever made it, as on SQL Server and PostgreSQL; a table it does not
        -- declare is not its to change.
        WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                       WHERE t.TableKey = fe.TableKey AND COALESCE(t.DropForeignKeysRemovedFromProduct, 1) = 1)
          -- Not in current definition
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_ForeignKeys f
              WHERE f.TableKey = fe.TableKey AND f.KeyNameKey = fe.ConstraintKey
          );

        IF p_WhatIf = 1 THEN
            -- WhatIf drops nothing, so a key the table step would drop is still in the catalog here; preview it once.
            DELETE f FROM _SchemaSmith_FKsToDrop f
             WHERE EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                      WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                        AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(f.TableName, '.', f.ConstraintName) USING utf8mb4) COLLATE utf8mb4_bin);
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop unknown foreign keys');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                          '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
            FROM _SchemaSmith_FKsToDrop;

            -- #363: WhatIf twin of the ELSE-branch 'foreignKey'/'dropped' audit; same source, wouldDrop.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), 'wouldDrop'
            FROM _SchemaSmith_FKsToDrop;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop unknown foreign keys');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Drop unknown FK: ', TableName, '.', ConstraintName)
            FROM _SchemaSmith_FKsToDrop;

            -- Same folded pattern as STEP 1: FK drops (Ord 0) then leftover auto-index drops (Ord 1).
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropStmts;
            CREATE TEMPORARY TABLE _SchemaSmith_FKDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, IndexName VARCHAR(512) NULL)
                ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            -- Two separate INSERTs (MySQL TEMPORARY table can't be referenced twice per statement);
            -- FK drops inserted first get lower RowIds than the index drops.
            INSERT INTO _SchemaSmith_FKDropStmts (Stmt)
            SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                          GROUP_CONCAT(CONCAT('DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
            FROM _SchemaSmith_FKsToDrop
            GROUP BY TableName;
            -- One index to a statement: another key can need the index, and the rest of the table's drops still run.
            INSERT INTO _SchemaSmith_FKDropStmts (Stmt, IndexName)
            SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(d.TableName), '` ',
                          'DROP INDEX `', SchemaSmith_EscapeBackticks(d.ConstraintName), '`'),
                   CONCAT(d.TableName, '.', d.ConstraintName)
            FROM _SchemaSmith_FKsToDrop d
            JOIN INFORMATION_SCHEMA.STATISTICS s
                ON s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(d.TableName)
                AND SchemaSmith_NameKeyCI(s.INDEX_NAME) = SchemaSmith_NameKeyCI(d.ConstraintName)
                AND s.SEQ_IN_INDEX = 1
            WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                               WHERE i.TableKey = SchemaSmith_IdentifierKey(d.TableName)
                                 AND i.IndexKey = SchemaSmith_NameKeyCI(d.ConstraintName));

            -- Object-change audit (#243 E5): one row per FK about to be dropped. Set-based over the
            -- computed _SchemaSmith_FKsToDrop temp (no INFORMATION_SCHEMA — not the #337 shape); the
            -- drop below folds a table's FKs into one ALTER, so per-FK audit is captured here.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), 'dropped'
            FROM _SchemaSmith_FKsToDrop;

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropStmts) INTO @v_fkdrop_id;
            WHILE @v_fkdrop_id IS NOT NULL DO
                SELECT Stmt, IndexName INTO @exec_sql, @ss_fk_index FROM _SchemaSmith_FKDropStmts WHERE RowId = @v_fkdrop_id;
                PREPARE stmt FROM @exec_sql;
                SET @ss_fk_needs_index := 0;
                BEGIN
                    -- A key the package does not own can use the dropped key's index; the index stays while it does.
                    DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                    EXECUTE stmt;
                END;
                DEALLOCATE PREPARE stmt;
                IF @ss_fk_needs_index = 1 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Kept index ', @ss_fk_index, ': a foreign key needs it'));
                END IF;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropStmts WHERE RowId > @v_fkdrop_id) INTO @v_fkdrop_id;
            END WHILE;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropStmts;

            -- Remove dropped FKs from ProductOwnership
            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_FKsToDrop ftd
                ON SchemaSmith_OwnedNameMatches(po.ObjectName, ftd.TableName, ftd.ConstraintName) = 1
            WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'FOREIGN KEY' COLLATE utf8mb4_unicode_ci;
        END IF;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;
    END IF;

    -- Cleanup temporary tables
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedFKs;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkExist;

END//

DELIMITER ;
