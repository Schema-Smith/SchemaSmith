-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

-- This procedure is ADD-ONLY where indexes are concerned: index rename, modification and REMOVAL all
-- live in ModifiedTableQuench on MySQL/MariaDB, matching SQL Server. That is why p_DropUnknownIndexes
-- and p_DropIndexesRemovedFromProduct are NOT parameters here. Check constraints are the exception --
-- their by-absence removal is still owned by this procedure.
-- Do not infer an engine's capability from which procedure carries a flag: parameter placement is a
-- division of labour between procedures, not a statement about what the engine supports. Reading a
-- signature and concluding MySQL cannot remove indexes is the specific mistake this comment exists to
-- prevent -- it was made six times in one audit, in both directions.
DROP PROCEDURE IF EXISTS SchemaSmith_MissingIndexesAndConstraintsQuench//

CREATE PROCEDURE SchemaSmith_MissingIndexesAndConstraintsQuench(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropCheckConstraintsRemovedFromProduct TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- Names compare through their keys (SchemaSmith_IdentifierKey for tables, SchemaSmith_NameKeyCI for indexes and
    -- constraints). Every catalog read lands in a snapshot that stores the keys, so no correlated subquery has to
    -- call a key function on its outer row (see ModifiedTableQuench for why that is unsafe).
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    -- This procedure CREATES missing indexes and check constraints, and drops CHECK CONSTRAINTS removed
    -- from the product. All index rename, modification and removal live in ModifiedTableQuench.
    -- It reads from the _SchemaSmith_Indexes and _SchemaSmith_CheckConstraints
    -- temp tables populated by ParseTableJson.
    -- Foreign keys are handled separately by SchemaSmith_ForeignKeyQuench.
    --
    -- Execution model: each per-row DDL loop materializes its statements (plus the exact
    -- per-object progress message) into an AUTO_INCREMENT temp table, then a WHILE loop
    -- drains it by ascending RowId (SELECT ... INTO + PREPARE/EXECUTE). This replaces the
    -- old cursors and matches the materialize-then-WHILE idiom used by ForeignKeyQuench.
    -- Detection reads INFORMATION_SCHEMA through STEP-LOCAL snapshots, not per declared object.
    -- INFORMATION_SCHEMA is not a stored table on MySQL/MariaDB, so a correlated / per-row read
    -- re-materialises server-wide metadata once per object (cost = declared objects x tables-on-instance);
    -- the same shape ForeignKeyQuench eliminated. Each detection pass instead snapshots the catalog it
    -- needs into a temp table with ONE scan, then joins it. The snapshots are placed to preserve the
    -- exact point-in-time state each pass must see relative to THIS proc's own earlier mutations:
    --   * _SchemaSmith_IdxExistPostDrop -- taken after ModifiedTableQuench's index-rename and modified-index
    --     drops so STEP 3 sees a dropped modified index as MISSING and recreates it.
    --   * _SchemaSmith_ChkExist -- built after the by-absence check drops for the STEP 4 create pass
    --     (which also replaces the checks STEP 3.5 found modified), then REBUILT post-create for STEP 7 ownership.
    --   * _SchemaSmith_IdxExistFinal + the STEP 7 _SchemaSmith_ChkExist rebuild -- post-create, so STEP 7
    --     writes ownership only for objects that actually landed.
    -- In WhatIf mode nothing is mutated, so every snapshot reflects the unchanged catalog -- identical to
    -- the live reads.

    SET SESSION group_concat_max_len = 1000000;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'BEGIN MissingIndexesAndConstraintsQuench');

    -- _SchemaSmith_IndexRenames is now populated by ModifiedTableQuench (rename detection moved there to
    -- match SQL Server) but is still read three times below, in STEP 3, as the
    -- "not a renamed index" exclusion. Those are two SEPARATELY CHECKPOINTED steps in DatabaseQuench
    -- ("ModifiedTables" and "IndexesAndConstraints"), so a resume that finds ModifiedTables already
    -- complete skips ModifiedTableQuench entirely and this session never creates the table -- every
    -- reference below would then fail with ER_NO_SUCH_TABLE (1146). Temp tables are session-scoped, so a
    -- resumed run starts with none of them; ParseTableJson rebuilds the parse-level tables but has no
    -- reason to know about this one.
    --
    -- An empty table is the CORRECT state in that case, not merely a safe one: if ModifiedTableQuench was
    -- skipped, its renames were executed and committed by the earlier run, so there are no pending renames
    -- to exclude. On the normal path ModifiedTableQuench has already created and populated it and
    -- IF NOT EXISTS makes this a no-op. Mirrors the MySqlTempTablesExist / ParseMySqlTableJson re-parse
    -- defense DatabaseQuench.cs already applies to the parse-level tables.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_IndexRenames (
        TableName VARCHAR(128) NOT NULL,
        OldIndexName VARCHAR(128) NOT NULL,
        NewIndexName VARCHAR(128) NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldIndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NewIndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, OldIndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- =========================================================================
    -- STEP 0: Add missing generated columns (deferred from MissingTableAndColumnQuench
    -- to ensure dependencies like functions are deployed first)
    -- =========================================================================
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add missing generated columns');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Add generated column: ', c.TableName, '.', c.ColumnName,
            CASE WHEN COALESCE(c.VariantName, '') <> '' THEN CONCAT(' (variant: ', c.VariantName, ')') ELSE '' END)
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        WHERE c.GeneratedExpression IS NOT NULL
          AND TRIM(c.GeneratedExpression) != ''
          AND c.NewColumn = 1
        ORDER BY c.TableName, c.DependencyLevel, c.OrdinalPosition;

        -- #363: WhatIf twin of the ELSE-branch generated-column 'created' audit; same source, same
        -- AuditName form as _SchemaSmith_GenColStmts.AuditName.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'wouldCreate'
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        WHERE c.GeneratedExpression IS NOT NULL
          AND TRIM(c.GeneratedExpression) != ''
          AND c.NewColumn = 1;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add missing generated columns');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_GenColStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_GenColStmts (LogMsg, Stmt, AuditName)
        SELECT
            CONCAT('  Add generated column: ',
                   CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                          ' ADD COLUMN ', c.ColumnScript, IF(VERSION() LIKE '%MariaDB%' AND t.NewTable = 0 AND TRIM(COALESCE(c.CheckExpression, '')) <> '' AND c.CompareCheckExpression IS NOT NULL, ', ALGORITHM=COPY', '')),
                   CASE WHEN COALESCE(c.VariantName, '') <> '' THEN CONCAT(' (variant: ', c.VariantName, ')') ELSE '' END),
            CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                   -- MariaDB reads the rows against the column's own check only in a copy.
                   ' ADD COLUMN ', c.ColumnScript, IF(VERSION() LIKE '%MariaDB%' AND t.NewTable = 0 AND TRIM(COALESCE(c.CheckExpression, '')) <> '' AND c.CompareCheckExpression IS NOT NULL, ', ALGORITHM=COPY', '')),
            CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        WHERE c.GeneratedExpression IS NOT NULL
          AND TRIM(c.GeneratedExpression) != ''
          AND c.NewColumn = 1
        ORDER BY c.TableName, c.DependencyLevel, c.OrdinalPosition;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenColStmts) INTO @ss_id;
        WHILE @ss_id IS NOT NULL DO
            SELECT LogMsg, Stmt, AuditName INTO @ss_log, @exec_sql, @ss_auditname FROM _SchemaSmith_GenColStmts WHERE RowId = @ss_id;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'column', @ss_auditname, 'created');
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenColStmts WHERE RowId > @ss_id) INTO @ss_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColStmts;
    END IF;

    -- =========================================================================
    -- STEP 3: Create missing indexes (non-primary)
    -- =========================================================================
    -- Post-mutation existence snapshot: taken HERE, after ModifiedTableQuench's renames and modified-index drops, so it
    -- reflects the current catalog -- exactly what the original per-index live NOT EXISTS reads saw at
    -- this point. This is the crux the "snapshot once at top" approach would get wrong: a just-dropped
    -- modified index (dropped by ModifiedTableQuench) must be seen as MISSING here and recreated, so this snapshot must be
    -- taken after the drops, not reused from the pre-STEP-1 detection snapshot. One row per index.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxExistPostDrop;
    CREATE TEMPORARY TABLE _SchemaSmith_IdxExistPostDrop (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, IndexName),
        KEY ix_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_IdxExistPostDrop (TableName, IndexName, TableKey, IndexKey)
    SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4),
           SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME)
    FROM INFORMATION_SCHEMA.STATISTICS s
    WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
      AND s.SEQ_IN_INDEX = 1;

    -- A modified index a foreign key needs, or a modified unique one, was left in place by ModifiedTableQuench and is
    -- replaced below in one ALTER, so it counts as missing. A real run reads the list from SchemaSmith_PendingIndexSwaps,
    -- which a run resumed after ModifiedTableQuench still has (#871); a preview has only this session's.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_DeferredIndexSwaps (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        CopyRebuild TINYINT NOT NULL DEFAULT 0,
        PRIMARY KEY (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF p_WhatIf = 0 THEN
        INSERT IGNORE INTO _SchemaSmith_DeferredIndexSwaps (TableName, IndexName, CopyRebuild)
        SELECT p.TableName, p.IndexName, p.CopyRebuild
          FROM SchemaSmith_PendingIndexSwaps p
          JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(p.TableName);
    END IF;
    -- One that is gone already (a script before this step dropped it) is created like any missing index.
    DELETE d FROM _SchemaSmith_DeferredIndexSwaps d
     WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_IdxExistPostDrop s
                        WHERE s.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND s.IndexKey = SchemaSmith_NameKeyCI(d.IndexName));
    -- Both lists hold the package's spelling and this one the catalog's, which differ in case on a server that folds
    -- names, so they meet through the declared index's keys.
    DELETE s FROM _SchemaSmith_IdxExistPostDrop s
      JOIN _SchemaSmith_Indexes i ON i.TableKey = s.TableKey AND i.IndexKey = s.IndexKey
      JOIN _SchemaSmith_DeferredIndexSwaps d
        ON d.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4) COLLATE utf8mb4_bin
       AND d.IndexName = CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4) COLLATE utf8mb4_bin;

    -- Under WhatIf a modified index was not really dropped, but the real run re-creates it, so an index this session
    -- previewed as dropped counts as missing.
    IF p_WhatIf = 1 THEN
        DELETE s FROM _SchemaSmith_IdxExistPostDrop s
          JOIN _SchemaSmith_Indexes i ON i.TableKey = s.TableKey AND i.IndexKey = s.IndexKey
          JOIN SchemaSmith_ChangeAudit a
            ON a.SessionId = CONNECTION_ID() AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'index'
           AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin
               = CONVERT(CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)) USING utf8mb4) COLLATE utf8mb4_bin;
    END IF;

    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), IF(d.CopyRebuild = 2, CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName, ' ALTER INDEX ', i.IndexName,
                      CASE WHEN i.IsVisible = 0 THEN SchemaSmith_IndexInvisibleClause() WHEN CAST(SchemaSmith_IndexInvisibleClause() AS BINARY) = CAST(' IGNORED' AS BINARY) THEN ' NOT IGNORED' ELSE ' VISIBLE' END), CONCAT(
                      CASE WHEN d.IndexName IS NOT NULL
                           THEN CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName,
                                       ' DROP INDEX ', i.IndexName, ', ADD ')
                           ELSE 'CREATE ' END,
                      CASE WHEN UPPER(i.IndexType) = 'SPATIAL' THEN 'SPATIAL '
                           WHEN UPPER(i.IndexType) = 'VECTOR' THEN 'VECTOR '
                           WHEN i.IsUnique = 1 AND i.IsPrimaryKey = 0 THEN 'UNIQUE '
                           ELSE '' END,
                      'INDEX ', i.IndexName,
                      CASE WHEN d.IndexName IS NOT NULL THEN ''
                           ELSE CONCAT(' ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName) END,
                      ' (', i.EmitColumns, ')',
                      CASE WHEN UPPER(i.IndexType) = 'HASH' THEN ' USING HASH'
                           WHEN UPPER(i.IndexType) = 'BTREE' AND (SELECT UPPER(et.Engine) FROM _SchemaSmith_Tables et WHERE et.TableName = i.TableName LIMIT 1) = 'MEMORY' THEN ' USING BTREE' /* elsewhere BTREE is the default, and saying it blocks the SPATIAL or long-unique HASH the engine picks */
                           ELSE '' END,
                      CASE WHEN UPPER(i.IndexType) = 'VECTOR' THEN CONCAT(IF(i.VectorM IS NULL, '', CONCAT(' M=', i.VectorM)), IF(i.VectorDistance IS NULL, '', CONCAT(' DISTANCE=', QUOTE(i.VectorDistance), ''))) ELSE '' END,
                      CASE WHEN i.Comment IS NOT NULL AND i.Comment != ''
                           THEN CONCAT(' COMMENT ', QUOTE(i.Comment), '')
                           ELSE '' END,
                      CASE WHEN i.IsVisible = 0 AND SchemaSmith_SupportsInvisibleIndex() = 1 THEN SchemaSmith_IndexInvisibleClause() ELSE '' END,
                      IF(d.CopyRebuild = 1, ', ALGORITHM=COPY', '')))
        FROM _SchemaSmith_Indexes i
        LEFT JOIN _SchemaSmith_DeferredIndexSwaps d
               ON d.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4) COLLATE utf8mb4_bin
              AND d.IndexName = CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4) COLLATE utf8mb4_bin
        WHERE i.IsPrimaryKey = 0
          -- Not already renamed
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE r.TableKey = i.TableKey
                AND r.NewIndexKey = i.IndexKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IdxExistPostDrop s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          -- A declared functional index below the floor (see the STEP 0.7 degrade guard above) is
          -- never created -- it is a hard syntax error, not a clause that can be suppressed.
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;

        -- #363: WhatIf twin of the ELSE-branch 'index'/'created' audit; same predicate, set-based wouldCreate.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'wouldCreate'
        FROM _SchemaSmith_Indexes i
        WHERE i.IsPrimaryKey = 0
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE r.TableKey = i.TableKey
                AND r.NewIndexKey = i.IndexKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IdxExistPostDrop s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing indexes');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CreateIdxStmts;
        -- Versioned: 1 for a system-versioned table created in this run (its index work runs under KEEP, which has no
        -- history to protect there), 2 for an existing one (KEEP only if the environment asks; a refusal names it).
        CREATE TEMPORARY TABLE _SchemaSmith_CreateIdxStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT, IsSwap TINYINT,
                                                            TableKey VARCHAR(260) COLLATE utf8mb4_bin, IndexKey VARCHAR(260) COLLATE utf8mb4_bin,
                                                            Versioned TINYINT NOT NULL DEFAULT 0,
                                                            OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- A swap a foreign key on the old columns stops (1553) is kept here for the foreign-key step: when that key is one
        -- the package changes, the swap can run there once the key's old form is dropped. ForeignKeyQuench reads and clears it.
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
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        DELETE FROM _SchemaSmith_HeldIndexSwaps WHERE DbKey = v_DbKey;
        -- Detection reads the post-drop snapshot _SchemaSmith_IdxExistPostDrop (taken after ModifiedTableQuench's
        -- modified-index drops) so a just-dropped modified index is correctly seen as missing here and recreated.
        INSERT INTO _SchemaSmith_CreateIdxStmts (LogMsg, Stmt, AuditName, IsSwap, TableKey, IndexKey)
        SELECT
            CONCAT('  Create index: ', SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName),
                CASE WHEN COALESCE(i.VariantName, '') <> '' THEN CONCAT(' (variant: ', i.VariantName, ')') ELSE '' END),
            IF(d.CopyRebuild = 2, CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName, ' ALTER INDEX ', i.IndexName,
                      CASE WHEN i.IsVisible = 0 THEN SchemaSmith_IndexInvisibleClause() WHEN CAST(SchemaSmith_IndexInvisibleClause() AS BINARY) = CAST(' IGNORED' AS BINARY) THEN ' NOT IGNORED' ELSE ' VISIBLE' END), CONCAT(
                CASE WHEN d.IndexName IS NOT NULL
                     THEN CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName,
                                 ' DROP INDEX ', i.IndexName, ', ADD ')
                     ELSE 'CREATE ' END,
                CASE WHEN UPPER(i.IndexType) = 'SPATIAL' THEN 'SPATIAL '
                     WHEN UPPER(i.IndexType) = 'VECTOR' THEN 'VECTOR '
                     WHEN i.IsUnique = 1 AND i.IsPrimaryKey = 0 THEN 'UNIQUE '
                     ELSE '' END,
                'INDEX ', i.IndexName,
                CASE WHEN d.IndexName IS NOT NULL THEN ''
                     ELSE CONCAT(' ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName) END,
                ' (', i.EmitColumns, ')',
                CASE WHEN UPPER(i.IndexType) = 'HASH' THEN ' USING HASH'
                     WHEN UPPER(i.IndexType) = 'BTREE' AND (SELECT UPPER(et.Engine) FROM _SchemaSmith_Tables et WHERE et.TableName = i.TableName LIMIT 1) = 'MEMORY' THEN ' USING BTREE' /* elsewhere BTREE is the default, and saying it blocks the SPATIAL or long-unique HASH the engine picks */
                     ELSE '' END,
                CASE WHEN UPPER(i.IndexType) = 'VECTOR' THEN CONCAT(IF(i.VectorM IS NULL, '', CONCAT(' M=', i.VectorM)), IF(i.VectorDistance IS NULL, '', CONCAT(' DISTANCE=', QUOTE(i.VectorDistance), ''))) ELSE '' END,
                CASE WHEN i.Comment IS NOT NULL AND i.Comment != ''
                     THEN CONCAT(' COMMENT ', QUOTE(i.Comment), '')
                     ELSE '' END,
                CASE WHEN i.IsVisible = 0 AND SchemaSmith_SupportsInvisibleIndex() = 1 THEN SchemaSmith_IndexInvisibleClause() ELSE '' END,
                IF(d.CopyRebuild = 1, ', ALGORITHM=COPY', '')
            )),
            CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)),
            IF(d.CopyRebuild = 1, 2, d.IndexName IS NOT NULL),
            i.TableKey, i.IndexKey
        FROM _SchemaSmith_Indexes i
        LEFT JOIN _SchemaSmith_DeferredIndexSwaps d
               ON d.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4) COLLATE utf8mb4_bin
              AND d.IndexName = CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4) COLLATE utf8mb4_bin
        WHERE i.IsPrimaryKey = 0
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE r.TableKey = i.TableKey
                AND r.NewIndexKey = i.IndexKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IdxExistPostDrop s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;

        -- A statement of its own: MySQL cannot open a temporary table twice in one statement, and the insert above
        -- already reads _SchemaSmith_Tables for the engine.
        -- OnlineApply: each table's mode, so a new index is built ALGORITHM=INPLACE, LOCK=NONE where the engine can.
        CALL SchemaSmith_StageOnlineApply();
        UPDATE _SchemaSmith_CreateIdxStmts s
          JOIN _SchemaSmith_Tables t ON t.TableKey = s.TableKey
           SET s.Versioned = CASE WHEN t.IsSystemVersioned = 1 AND t.NewTable = 1 THEN 1
                                  WHEN t.IsSystemVersioned = 1 THEN 2 ELSE 0 END,
               s.OnlineMode = t.OnlineMode;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CreateIdxStmts) INTO @ss_id;
        WHILE @ss_id IS NOT NULL DO
            SELECT LogMsg, Stmt, AuditName, IsSwap, Versioned, OnlineMode, TableKey, IndexKey
              INTO @ss_log, @exec_sql, @ss_auditname, @ss_swap, @ss_versioned, @ss_online_mode, @ss_idx_table, @ss_idx_key
              FROM _SchemaSmith_CreateIdxStmts WHERE RowId = @ss_id;
            SET @ss_online_form = NULL;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
            PREPARE stmt FROM @exec_sql;
            SET @ss_fk_needs_index := 0;
            IF @ss_versioned = 1 THEN CALL SchemaSmith_KeepHistoryForNewVersionedTable(1); END IF;
            BEGIN
                -- Only a swap can raise this: its new definition no longer serves the key. The index is kept as it is,
                -- and a later deploy changes it once the key no longer needs it.
                DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                -- MariaDB's 4119 on an existing versioned table names the engine variable; the deploy's own setting is
                -- what the operator changes, so the refusal says that instead. Everything else is passed on unchanged.
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 @ss_errno = MYSQL_ERRNO;
                    IF @ss_versioned = 1 THEN CALL SchemaSmith_KeepHistoryForNewVersionedTable(0); END IF;
                    IF @ss_errno = 4119 THEN
                        SET @ss_errmsg = LEFT(CONCAT('Versioned table ', SUBSTRING_INDEX(@ss_auditname, '.', 1),
                                                     ': set SystemVersioningAlterHistory=KEEP to add this key'), 128);
                        SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = @ss_errmsg;
                    ELSE
                        RESIGNAL;
                    END IF;
                END;
                -- A swap (DROP INDEX, ADD in one ALTER) takes the online forms as an ALTER TABLE; anything else as a CREATE
                -- INDEX. One that names ALGORITHM=COPY (IsSwap 2) is online only as a copy that takes no lock, and under
                -- Require is refused when the engine cannot do that.
                CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 0, CASE WHEN @ss_swap = 2 THEN 2 WHEN @ss_swap = 1 THEN 0 ELSE 1 END,
                                               p_DatabaseName, SUBSTRING_INDEX(@ss_auditname, '.', 1), @ss_online_form);
            END;
            IF @ss_versioned = 1 THEN CALL SchemaSmith_KeepHistoryForNewVersionedTable(0); END IF;
            IF @ss_fk_needs_index = 1 THEN
                -- When a key the package declares wants the index as declared, that key is changing, and the foreign-key
                -- step runs the swap once it has dropped the key's old form; it gives the warning if the swap stays held.
                SELECT (SELECT COUNT(*) FROM _SchemaSmith_ForeignKeys f
                                          JOIN _SchemaSmith_Indexes i ON i.TableKey = @ss_idx_table AND i.IndexKey = @ss_idx_key
                                         WHERE f.RelatedTableKey = @ss_idx_table
                                           AND IF(IFNULL(CHAR_LENGTH(TRIM(f.RelatedTableSchema)), 0) = 0, v_DbKey,
                                                  SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(f.RelatedTableSchema))) = v_DbKey
                                           AND CAST(LEFT(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)), ','),
                                                         CHAR_LENGTH(SchemaSmith_NormalizeIndexColumns(f.RelatedColumns)) + 1) AS BINARY)
                                               = CAST(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(f.RelatedColumns)), ',') AS BINARY)) INTO @ss_held_wanted;
                -- Or the key it is named after wants it for its own new columns: that step gives the old one another name.
                SELECT @ss_held_wanted + (SELECT COUNT(*) FROM _SchemaSmith_ForeignKeys f
                                            JOIN _SchemaSmith_Indexes i ON i.TableKey = @ss_idx_table AND i.IndexKey = @ss_idx_key
                                           WHERE f.TableKey = @ss_idx_table AND f.KeyNameKey = @ss_idx_key
                                             AND CAST(LEFT(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)), ','),
                                                           CHAR_LENGTH(SchemaSmith_NormalizeIndexColumns(f.Columns)) + 1) AS BINARY)
                                                 = CAST(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(f.Columns)), ',') AS BINARY)) INTO @ss_held_wanted;
                INSERT INTO _SchemaSmith_HeldIndexSwaps (DbKey, TableKey, IndexKey, AuditName, Stmt, IsSwap, OnlineMode, Announced)
                VALUES (v_DbKey, @ss_idx_table, @ss_idx_key, @ss_auditname, @exec_sql, @ss_swap, @ss_online_mode, IF(@ss_held_wanted > 0, 0, 1));
                IF @ss_held_wanted = 0 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  WARNING: Kept index ', @ss_auditname, ' unchanged: a foreign key needs its current columns'));
                ELSE
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Index ', @ss_auditname, ' waits for the foreign-key step: a foreign key needs its current columns'));
                END IF;
            ELSE
                -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
                IF @ss_swap >= 1 THEN
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped');
                END IF;
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'created', @ss_online_form);
            END IF;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CreateIdxStmts WHERE RowId > @ss_id) INTO @ss_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CreateIdxStmts;
        -- Every listed index was replaced, or kept with a warning where a key still needs its columns.
        DELETE p FROM SchemaSmith_PendingIndexSwaps p
          JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(p.TableName);
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredIndexSwaps;
    -- An existing table's declared primary key, added or replaced now that the secondary indexes exist.
    CALL SchemaSmith_ConvergePrimaryKeys(p_DatabaseName, p_WhatIf);

    -- =========================================================================
    -- STEP 3.5: Find modified check constraints
    -- =========================================================================
    -- MySQL has no DDL to change a CHECK expression in place. A check whose live expression no longer
    -- matches is replaced by STEP 4 in one ALTER that drops the old and adds the new: rows that break the
    -- new one refuse the whole statement, and the old check stays (a separate drop left the table with none).
    --
    -- Comparison uses SchemaSmith_NormalizeCheckExpression on BOTH sides so an unchanged
    -- check is NOT phantom-dropped: MySQL reformats CHECK_CLAUSE on storage (adds an outer
    -- paren pair and normalizes spacing), which the normalizer collapses to a canonical form.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_ModifiedChecks (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ConstraintName),
        KEY ix_key (TableKey, ConstraintKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Table-level checks: live CHECK_CLAUSE differs from the desired _SchemaSmith_CheckConstraints.Expression.
    -- INFORMATION_SCHEMA.CHECK_CONSTRAINTS does not exist on MySQL 5.7 and MySQL binds INFORMATION_SCHEMA
    -- references at CREATE time, so both CHECK_CONSTRAINTS reads below live only inside dynamically-built
    -- strings, gated by SchemaSmith_SupportsCheckConstraints() (see GenerateTableJson for the full rationale).
    -- Below the floor there are no check constraints to detect as modified, so _SchemaSmith_ModifiedChecks
    -- simply stays unpopulated by this step.
    -- Names match through their case-insensitive key, so a spelling that differs only in case is the same check under
    -- the wrong name, and re-creating it is the only way either engine renames one.
    SET @v_mcDbName = p_DatabaseName;
    SET @v_mcDbCi = CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_general_ci;
    SET @v_mcDbKey = SchemaSmith_IdentifierKey(p_DatabaseName);
    IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
        SET @v_mcSql1 = CONCAT('INSERT IGNORE INTO _SchemaSmith_ModifiedChecks (TableName, ConstraintName, TableKey, ConstraintKey)
SELECT
    SchemaSmith_StripBacktickWrapping(c.TableName) AS TableName,
    SchemaSmith_StripBacktickWrapping(c.ConstraintName) AS ConstraintName,
    c.TableKey, c.ConstraintKey
FROM _SchemaSmith_CheckConstraints c
JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
    ON tc.TABLE_SCHEMA = @v_mcDbCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = @v_mcDbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(@v_mcDbKey USING utf8mb3)) */
    AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
    AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey
    AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = c.ConstraintKey
    AND tc.CONSTRAINT_TYPE = ''CHECK''
JOIN INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
    ON cc.CONSTRAINT_SCHEMA = @v_mcDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = @v_mcDbKey
    /*M! AND (@ss_exempt_held IS NULL OR cc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(cc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) */
    AND SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) = c.ConstraintKey', SchemaSmith_CheckTableJoin(), '
WHERE (CAST(SchemaSmith_NormalizeCheckExpression(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)) AS BINARY)
    != CAST(SchemaSmith_NormalizeCheckExpression(c.Expression) AS BINARY)
  AND SchemaSmith_ExpressionMapUnchanged(@v_mcDbName, SchemaSmith_StripBacktickWrapping(c.TableName),
        ''CHECK'', SchemaSmith_StripBacktickWrapping(c.ConstraintName), ''expression'',
        c.Expression, SchemaSmith_NormalizeCheckExpression(CONVERT(cc.CHECK_CLAUSE USING utf8mb4))) = 0)
   OR CAST(tc.CONSTRAINT_NAME AS BINARY) != CAST(SchemaSmith_StripBacktickWrapping(c.ConstraintName) AS BINARY)',
        -- NOT ENFORCED is part of the definition, so a changed Enforced is a modified check (MySQL only: MariaDB
        -- has no ENFORCED column, and the mention would be fatal there).
        IF(VERSION() LIKE '%MariaDB%', '', '
   OR ((tc.ENFORCED = ''NO'') <> (c.Enforced = 0))'));
        PREPARE stmt FROM @v_mcSql1;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
    END IF;


    -- WhatIf twin of the 'constraint'/'dropped' audit STEP 4 writes when it replaces one.
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), 'wouldDrop'
        FROM _SchemaSmith_ModifiedChecks;
    END IF;

    -- A column the package does not have but the table keeps has its own check too, on MariaDB, and the server drops that
    -- one no more by name (1091) than a declared column's. LEVEL tells it from a table's check of the same name from 10.5.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptColumnsOwnChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_KeptColumnsOwnChecks (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, ConstraintKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 1 THEN
        SET @v_mtDbCi = v_DbCi;
        SET @exec_sql = CONCAT(
            'INSERT IGNORE INTO _SchemaSmith_KeptColumnsOwnChecks (TableKey, ConstraintKey) ',
            'SELECT t.TableKey, SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
            'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
            'JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) AND t.NewTable = 0 ',
            'JOIN INFORMATION_SCHEMA.COLUMNS isc ON isc.TABLE_SCHEMA = cc.CONSTRAINT_SCHEMA AND isc.TABLE_NAME = cc.TABLE_NAME ',
            '                                   AND (@ss_exempt_held IS NULL OR isc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(isc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) ',
            '                                   AND SchemaSmith_NameKeyCI(isc.COLUMN_NAME) = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
            'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ')',
            IF(SchemaSmith_ServerVersionNum() >= 1005, ' AND cc.LEVEL = ''Column''', ''));
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
    END IF;

    -- =========================================================================
    -- No-drop protection tier (#270): capture check constraints that WOULD have been dropped by
    -- absence but are suppressed. Same by-absence predicate as the _SchemaSmith_ChecksToDropByAbsence
    -- build below, minus the env p_DropCheckConstraintsRemovedFromProduct gate (protection forces it
    -- false, so the drop pass is skipped) but keeping the per-table opt-out. Materialize the
    -- INFORMATION_SCHEMA read into a temp first (crash-safety), then a discrete audit insert. Audit
    -- rows only, so it runs regardless of p_WhatIf. The capture signal is the session user-variable
    -- @ss_capture_would_drop set by the caller on the connection (this proc takes no new parameter).
    -- ObjectName mirrors the drop pass's 'constraint'/'dropped' audit: CONCAT(TableName, '.', ConstraintName).
    IF COALESCE(@ss_capture_would_drop, 0) = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropChecks (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkCat;
        CREATE TEMPORARY TABLE _SchemaSmith_ChkCat (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName),
            KEY ix_key (TableKey, ConstraintKey)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_ChkCat (TableName, ConstraintName, TableKey, ConstraintKey)
        SELECT CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4),
               SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME)
        FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
        WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND tc.CONSTRAINT_TYPE = 'CHECK';

        INSERT INTO _SchemaSmith_WouldDropChecks (TableName, ConstraintName)
        SELECT tc.TableName COLLATE utf8mb4_unicode_ci,
               tc.ConstraintName COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ChkCat tc
        JOIN _SchemaSmith_Tables t
            ON t.TableKey = tc.TableKey
            AND t.NewTable = 0
            AND COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 1
        WHERE NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_CheckConstraints c
              WHERE c.TableKey = tc.TableKey
                AND c.ConstraintKey = tc.ConstraintKey)
          -- A MariaDB check named after a column of the table is that column's own (column-level) check: the column
          -- carries it, MODIFY COLUMN converges it, and a drop by name fails outright for the JSON auto-check (1091).
          AND NOT (VERSION() LIKE '%MariaDB%'
                   AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns col
                                WHERE col.TableKey = tc.TableKey AND col.ColumnKey = tc.ConstraintKey))
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_KeptColumnsOwnChecks oc
                           WHERE oc.TableKey = tc.TableKey AND oc.ConstraintKey = tc.ConstraintKey)
          -- MariaDB before 10.2.22 enforces checks and cannot say what they are, so an extracted package never declares one.
          AND NOT (VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0)
          -- A check named after one of the table's DECLARED periods is that period's backing constraint (MariaDB
          -- names it after the period), on every version: the package itself says so, so the catalog's blind spot
          -- below 11.4 (next clause) does not apply to a period the package manages.
          AND NOT (VERSION() LIKE '%MariaDB%'
                   AND EXISTS (SELECT 1 FROM _SchemaSmith_Periods pd
                                WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(pd.TableName)) = tc.TableKey
                                  AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(pd.PeriodName)) = tc.ConstraintKey))
;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropChecks;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropChecks;
    END IF;

    -- =========================================================================
    -- Drop check constraints removed from the product (by-absence), gated by the cascade flag
    -- and per-table tightening. Scoped to the current quench's product tables. Table-level checks
    -- absent from _SchemaSmith_CheckConstraints are dropped. A CK_<table>_<column> left over from the
    -- retired column-level CheckExpression alias is an ordinary undeclared check now: declare it as a
    -- table-level CheckConstraint to keep it, or let drop-by-absence clean it up.
    -- =========================================================================
    IF p_DropCheckConstraintsRemovedFromProduct = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChecksToDropByAbsence;
        CREATE TEMPORARY TABLE _SchemaSmith_ChecksToDropByAbsence (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkCat;
        CREATE TEMPORARY TABLE _SchemaSmith_ChkCat (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName),
            KEY ix_key (TableKey, ConstraintKey)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_ChkCat (TableName, ConstraintName, TableKey, ConstraintKey)
        SELECT CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4),
               SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME)
        FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
        WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND tc.CONSTRAINT_TYPE = 'CHECK';

        INSERT INTO _SchemaSmith_ChecksToDropByAbsence (TableName, ConstraintName)
        SELECT tc.TableName COLLATE utf8mb4_unicode_ci,
               tc.ConstraintName COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ChkCat tc
        JOIN _SchemaSmith_Tables t
            ON t.TableKey = tc.TableKey
            AND t.NewTable = 0
            AND COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 1
        WHERE NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_CheckConstraints c
              WHERE c.TableKey = tc.TableKey
                AND c.ConstraintKey = tc.ConstraintKey)
          -- A MariaDB check named after a column of the table is that column's own (column-level) check: the column
          -- carries it, MODIFY COLUMN converges it, and a drop by name fails outright for the JSON auto-check (1091).
          AND NOT (VERSION() LIKE '%MariaDB%'
                   AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns col
                                WHERE col.TableKey = tc.TableKey AND col.ColumnKey = tc.ConstraintKey))
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_KeptColumnsOwnChecks oc
                           WHERE oc.TableKey = tc.TableKey AND oc.ConstraintKey = tc.ConstraintKey)
          -- MariaDB before 10.2.22 enforces checks and cannot say what they are, so an extracted package never declares one.
          AND NOT (VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0)
          -- A check named after one of the table's DECLARED periods is that period's backing constraint (MariaDB
          -- names it after the period), on every version: the package itself says so, so the catalog's blind spot
          -- below 11.4 (next clause) does not apply to a period the package manages.
          AND NOT (VERSION() LIKE '%MariaDB%'
                   AND EXISTS (SELECT 1 FROM _SchemaSmith_Periods pd
                                WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(pd.TableName)) = tc.TableKey
                                  AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(pd.PeriodName)) = tc.ConstraintKey))

          -- MariaDB backs an application-time period with a CHECK constraint named after the period
          -- (`start < end`), indistinguishable from a user check constraint in the catalog -- same
          -- CONSTRAINT_TYPE, same LEVEL. Without this it looks like an undeclared check and
          -- drop-by-absence tries to remove it, which the engine refuses outright:
          --   ERROR 4158: Can't DROP CONSTRAINT `x`. Use DROP PERIOD `x` for this
          -- That failed EVERY re-deploy of a table carrying a period -- a pre-existing defect reachable
          -- by any MariaDB user with one, whether or not SchemaSmith manages the period.
          --
          -- Identified by name against the period reader, which is truthful only from 11.4. Below that
          -- it returns '[]' and this exclusion cannot fire; a period the package declares is covered by
          -- the clause above on every version, so what remains on 10.4.3-11.3 is a period the package
          -- does not manage: nothing in that catalog distinguishes its check from a user's, and guessing
          -- from the check clause would risk silently preserving a genuine user constraint that happens
          -- to compare two columns.
          AND JSON_SEARCH(SchemaSmith_TablePeriodsJson(p_DatabaseName, tc.TableName),
                          'one', tc.ConstraintName, NULL, '$[*].Name') IS NULL;

        -- MariaDB lists a column's own check under the column's name, and after RENAME COLUMN goes on listing it under the
        -- old one, by which it cannot be dropped (1091). Restating the column removes it. The catalog does not say which
        -- column that is, so each declared column the check reads is tried until the check is gone.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_StaleColumnChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_StaleColumnChecks (
            RowId INT AUTO_INCREMENT PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            Clause TEXT,
            ColumnName VARCHAR(260),
            ColumnScript LONGTEXT,
            Candidates INT,
            IsFirst TINYINT NOT NULL DEFAULT 0,
            Label TEXT
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1005 THEN
            SET @v_mtDbCi = v_DbCi;
            SET @exec_sql = CONCAT(
                'INSERT INTO _SchemaSmith_StaleColumnChecks (TableName, ConstraintName, Clause, ColumnName, ColumnScript) ',
                'SELECT d.TableName, d.ConstraintName, SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), col.ColumnName, col.ColumnScript ',
                'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
                'JOIN _SchemaSmith_ChecksToDropByAbsence d ON CAST(d.TableName AS BINARY) = CAST(CONVERT(cc.TABLE_NAME USING utf8mb4) AS BINARY) ',
                '                                         AND CAST(d.ConstraintName AS BINARY) = CAST(CONVERT(cc.CONSTRAINT_NAME USING utf8mb4) AS BINARY) ',
                'JOIN _SchemaSmith_Columns col ON col.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) ',
                '                             AND LOCATE(CAST(col.ColumnName AS BINARY), CAST(CONVERT(cc.CHECK_CLAUSE USING utf8mb4) AS BINARY)) > 0 ',
                'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
                '  AND cc.LEVEL = ''Column'' ORDER BY d.TableName, d.ConstraintName, col.RowId DESC');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            UPDATE _SchemaSmith_StaleColumnChecks s
              JOIN (SELECT TableName, ConstraintName, COUNT(*) AS Candidates, MIN(RowId) AS FirstRowId FROM _SchemaSmith_StaleColumnChecks GROUP BY TableName, ConstraintName) n
                ON n.TableName = s.TableName AND n.ConstraintName = s.ConstraintName
               SET s.Candidates = n.Candidates,
                   s.IsFirst = s.RowId = n.FirstRowId,
                   -- The log names the column only where there is just the one it can be.
                   s.Label = CONCAT('  `', SchemaSmith_EscapeBackticks(s.TableName), '`', IF(n.Candidates = 1, CONCAT('.', s.ColumnName), ''));
            -- A column that declares a check of its own, or gets one from the server as JSON does, is restated with it: a
            -- deploy has done that by now, a preview has not.
            IF p_WhatIf = 1 THEN
                DELETE d FROM _SchemaSmith_ChecksToDropByAbsence d
                  JOIN _SchemaSmith_StaleColumnChecks s ON s.TableName = d.TableName AND s.ConstraintName = d.ConstraintName
                  JOIN _SchemaSmith_Columns col ON col.TableKey = SchemaSmith_IdentifierKey(s.TableName) AND col.ColumnName = s.ColumnName
                 WHERE TRIM(COALESCE(col.CompareCheckExpression, '')) <> ''
                   AND (s.Candidates = 1 OR CAST(SchemaSmith_NormalizeCheckExpression(col.CompareCheckExpression) AS BINARY) = CAST(SchemaSmith_NormalizeCheckExpression(s.Clause) AS BINARY));
                DELETE s FROM _SchemaSmith_StaleColumnChecks s
                  LEFT JOIN _SchemaSmith_ChecksToDropByAbsence d ON d.TableName = s.TableName AND d.ConstraintName = s.ConstraintName
                 WHERE d.TableName IS NULL;
            END IF;
        END IF;

        IF p_WhatIf = 1 THEN
            -- WhatIf drops nothing, so a check the column pass would drop is still in the catalog here; preview it once.
            DELETE d FROM _SchemaSmith_ChecksToDropByAbsence d
             WHERE EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                            WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'constraint' AND a.ActionType = 'wouldDrop'
                              AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(d.TableName, '.', d.ConstraintName) USING utf8mb4) COLLATE utf8mb4_bin);
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop check constraints removed from product');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT(s.Label, ' would drop its CHECK (', s.Clause, '), which the package does not declare')
            FROM _SchemaSmith_StaleColumnChecks s
            WHERE s.IsFirst = 1;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
            FROM _SchemaSmith_ChecksToDropByAbsence d
            WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_StaleColumnChecks s WHERE s.TableName = d.TableName AND s.ConstraintName = d.ConstraintName);

            -- #363: WhatIf twin of the ELSE-branch 'constraint'/'dropped' audit; same source, wouldDrop.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), 'wouldDrop'
            FROM _SchemaSmith_ChecksToDropByAbsence;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop check constraints removed from product');

            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropAbsChkStmts;
            CREATE TEMPORARY TABLE _SchemaSmith_DropAbsChkStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, AuditName TEXT)
                ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            INSERT INTO _SchemaSmith_DropAbsChkStmts (Stmt, AuditName)
            SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ConstraintName), '`'),
                   CONCAT(TableName, '.', ConstraintName)
            FROM _SchemaSmith_ChecksToDropByAbsence d
            WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_StaleColumnChecks s WHERE s.TableName = d.TableName AND s.ConstraintName = d.ConstraintName);

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_StaleColumnChecks) INTO @ss_id;
            WHILE @ss_id IS NOT NULL DO
                SELECT TableName, ConstraintName, CONCAT(TableName, '.', ConstraintName),
                       CONCAT(Label, ' drops its CHECK (', Clause, '), which the package does not declare'),
                       CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` MODIFY COLUMN ', ColumnScript)
                  INTO @ss_stale_table, @ss_stale_check, @ss_auditname, @ss_stale_message, @exec_sql
                  FROM _SchemaSmith_StaleColumnChecks WHERE RowId = @ss_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                                WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */ AND tc.CONSTRAINT_TYPE = 'CHECK'
                                  AND CAST(CONVERT(tc.TABLE_NAME USING utf8mb4) AS BINARY) = CAST(@ss_stale_table AS BINARY)
                                  AND CAST(CONVERT(tc.CONSTRAINT_NAME USING utf8mb4) AS BINARY) = CAST(@ss_stale_check AS BINARY)) THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_stale_message);
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'constraint', @ss_auditname, 'dropped');
                    DELETE FROM _SchemaSmith_StaleColumnChecks
                     WHERE CAST(TableName AS BINARY) = CAST(@ss_stale_table AS BINARY) AND CAST(ConstraintName AS BINARY) = CAST(@ss_stale_check AS BINARY);
                END IF;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_StaleColumnChecks WHERE RowId > @ss_id) INTO @ss_id;
            END WHILE;
            -- What no column gave up is tried by its name, and the server's refusal stops the deploy.
            INSERT INTO _SchemaSmith_DropAbsChkStmts (Stmt, AuditName)
            SELECT DISTINCT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ConstraintName), '`'),
                   CONCAT(TableName, '.', ConstraintName)
            FROM _SchemaSmith_StaleColumnChecks;

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropAbsChkStmts) INTO @ss_id;
            WHILE @ss_id IS NOT NULL DO
                SELECT Stmt, AuditName INTO @exec_sql, @ss_auditname FROM _SchemaSmith_DropAbsChkStmts WHERE RowId = @ss_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'constraint', @ss_auditname, 'dropped');
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropAbsChkStmts WHERE RowId > @ss_id) INTO @ss_id;
            END WHILE;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropAbsChkStmts;
        END IF;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_StaleColumnChecks;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChecksToDropByAbsence;
    END IF;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptColumnsOwnChecks;

    -- With the drop switched off, a check listed under a renamed column's old name goes when the column is modified and the
    -- MODIFY could not restate it (KeptCheck). The deploy logs it then, so the preview does here.
    IF p_WhatIf = 1 AND VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1005
       AND EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'column' AND ActionType = 'wouldModify')
       AND (p_DropCheckConstraintsRemovedFromProduct = 0 OR EXISTS (SELECT 1 FROM _SchemaSmith_Tables WHERE COALESCE(DropCheckConstraintsRemovedFromProduct, 1) = 0)) THEN
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptColumnChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_KeptColumnChecks (
            RowId INT AUTO_INCREMENT PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            Clause TEXT,
            ColumnName VARCHAR(260),
            IsDeclared TINYINT,
            IsModified TINYINT,
            IsKept TINYINT
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        SET @v_mtDbCi = v_DbCi;
        SET @exec_sql = CONCAT(
            'INSERT INTO _SchemaSmith_KeptColumnChecks (TableName, ConstraintName, Clause, ColumnName, IsDeclared, IsModified, IsKept) ',
            'SELECT CONVERT(cc.TABLE_NAME USING utf8mb4), CONVERT(cc.CONSTRAINT_NAME USING utf8mb4), SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), col.ColumnName, ',
            '       TRIM(COALESCE(col.CompareCheckExpression, '''')) <> '''', ',
            '       EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = ''column'' AND a.ActionType = ''wouldModify'' ',
            '                  AND CAST(a.ObjectName AS BINARY) = CAST(CONCAT(SchemaSmith_StripBacktickWrapping(col.TableName), ''.'', SchemaSmith_StripBacktickWrapping(col.ColumnName)) AS BINARY)), col.KeptCheck IS NOT NULL ',
            'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
            'JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) AND t.NewTable = 0 ',
            '                          AND (', p_DropCheckConstraintsRemovedFromProduct, ' = 0 OR COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 0) ',
            'JOIN _SchemaSmith_Columns col ON col.TableKey = t.TableKey ',
            '                             AND LOCATE(CAST(col.ColumnName AS BINARY), CAST(CONVERT(cc.CHECK_CLAUSE USING utf8mb4) AS BINARY)) > 0 ',
            'LEFT JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = t.TableKey AND isc.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
            'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
            '  AND cc.LEVEL = ''Column'' AND isc.ColumnKey IS NULL');
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
        -- Where the check reads several columns the catalog does not say whose it is, so the line gives the condition.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  `', SchemaSmith_EscapeBackticks(TableName), '`', IF(COUNT(*) = 1, CONCAT('.', MIN(ColumnName)), ''), ' would drop its CHECK (', MIN(Clause),
                                       '), which the package does not declare', IF(COUNT(*) = 1 OR MIN(IsModified) = 1, '', ', if it belongs to a column this deploy modifies'))
          FROM _SchemaSmith_KeptColumnChecks
         GROUP BY TableName, ConstraintName
        HAVING MAX(IsModified) = 1 AND MAX(IsKept) = 0 AND (COUNT(*) > 1 OR MAX(IsDeclared) = 0)
         ORDER BY TableName, ConstraintName;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), 'wouldDrop'
          FROM _SchemaSmith_KeptColumnChecks
         GROUP BY TableName, ConstraintName
        HAVING MAX(IsModified) = 1 AND MAX(IsKept) = 0 AND (COUNT(*) > 1 OR MAX(IsDeclared) = 0);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptColumnChecks;
    END IF;

    -- =========================================================================
    -- CHECK-constraint existence snapshot: taken HERE, after the by-absence drops, so the STEP 4 create
    -- pass sees what is missing; a modified check is still here, and STEP 4 replaces it. In WhatIf
    -- mode nothing was dropped, so this reflects the unchanged catalog, matching the live reads it
    -- replaces. One row per CHECK constraint. STEP 7 (ownership) REBUILDS this same table post-create,
    -- so the create passes here see the pre-create state and the ownership pass sees the post-create state.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkExist;
    CREATE TEMPORARY TABLE _SchemaSmith_ChkExist (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ConstraintName),
        KEY ix_key (TableKey, ConstraintKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
        INSERT INTO _SchemaSmith_ChkExist (TableName, ConstraintName, TableKey, ConstraintKey)
        SELECT CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4),
               SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME)
        FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
        WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND tc.CONSTRAINT_TYPE = 'CHECK';
    END IF;

    -- MySQL names CHECK constraints per schema, not per table (MariaDB per table), so a check name another table
    -- already holds, or that two declared tables share, failed mid-deploy as a bare 3822 naming neither table.
    -- Refused here, before any check is created.
    IF SchemaSmith_SupportsCheckConstraints() = 1 AND VERSION() NOT LIKE '%MariaDB%' THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkDeclared;
        CREATE TEMPORARY TABLE _SchemaSmith_ChkDeclared (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
            SELECT c.TableName, c.ConstraintName, c.TableKey, c.ConstraintKey FROM _SchemaSmith_CheckConstraints c;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkCollisions;
        CREATE TEMPORARY TABLE _SchemaSmith_ChkCollisions (RowId INT AUTO_INCREMENT PRIMARY KEY, Message TEXT) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_ChkCollisions (Message)
        SELECT DISTINCT CONCAT('  CHECK constraint ', SchemaSmith_StripBacktickWrapping(c.ConstraintName), ' declared on ',
                               SchemaSmith_StripBacktickWrapping(c.TableName), ' is already the name of a check on ', e.TableName)
          FROM _SchemaSmith_CheckConstraints c
          JOIN _SchemaSmith_ChkExist e ON e.ConstraintKey = c.ConstraintKey AND e.TableKey <> c.TableKey
         -- A preview dropped nothing, so a check it would have dropped by now still has the name.
         WHERE p_WhatIf = 0
            OR NOT EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                            WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'constraint' AND a.ActionType = 'wouldDrop'
                              AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(e.TableName, '.', e.ConstraintName) USING utf8mb4) COLLATE utf8mb4_bin);
        INSERT INTO _SchemaSmith_ChkCollisions (Message)
        SELECT DISTINCT CONCAT('  CHECK constraint ', SchemaSmith_StripBacktickWrapping(c.ConstraintName), ' is declared on both ',
                               SchemaSmith_StripBacktickWrapping(c.TableName), ' and ', SchemaSmith_StripBacktickWrapping(d.TableName))
          FROM _SchemaSmith_CheckConstraints c
          JOIN _SchemaSmith_ChkDeclared d ON d.ConstraintKey = c.ConstraintKey AND d.TableKey > c.TableKey;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkDeclared;
        IF EXISTS (SELECT 1 FROM _SchemaSmith_ChkCollisions) THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), Message FROM _SchemaSmith_ChkCollisions;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkCollisions;
            -- Keep < 128 chars: MySQL refuses an over-long MESSAGE_TEXT.
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'CHECK constraint names must be unique per schema on MySQL; see the deploy log for the names in conflict.';
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkCollisions;
    END IF;

    -- =========================================================================
    -- STEP 4: Create missing check constraints (MySQL 8.0.16+)
    -- =========================================================================
    -- CHECK constraints require MySQL 8.0.16 (INFORMATION_SCHEMA.CHECK_CONSTRAINTS + enforcement); on MySQL
    -- 5.7 a declared CHECK is parsed-and-ignored, so it can neither be created nor detected as present -- which
    -- would make this create pass re-emit on every deploy. Degrade via the UnsupportedFeaturePolicy spine
    -- (mirrors the PostgreSQL NULLS-NOT-DISTINCT routing): 'fail' aborts naming the offending constraint(s);
    -- 'warn' (default) skips the emit and records one 'downgraded' manifest row per declared check so the run
    -- stays idempotent. MariaDB enters it below 10.2.22, where the CHECK_CONSTRAINTS view does not exist yet.
    IF SchemaSmith_SupportsCheckConstraints() = 0 THEN
        SET @ss_check_floor = IF(VERSION() LIKE '%MariaDB%', 'MariaDB 10.2.22', 'MySQL 8.0.16');
        -- Every skipped check, a table's and (MariaDB) a column's own, named table.check or table.column.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SkippedChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_SkippedChecks (Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            CheckName VARCHAR(600) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci) ENGINE=InnoDB ROW_FORMAT=DYNAMIC;
        INSERT INTO _SchemaSmith_SkippedChecks (CheckName)
        SELECT CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ConstraintName))
          FROM _SchemaSmith_CheckConstraints c;
        IF VERSION() LIKE '%MariaDB%' THEN
            INSERT INTO _SchemaSmith_SkippedChecks (CheckName)
            SELECT CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
              FROM _SchemaSmith_Columns c
             WHERE IFNULL(TRIM(c.CheckExpression), '') != '';
        END IF;
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail'
           AND EXISTS (SELECT 1 FROM _SchemaSmith_SkippedChecks) THEN
            -- Log the full offending list to the run log first (SIGNAL MESSAGE_TEXT is capped at 128 chars,
            -- so the abort message stays concise + non-truncating and names the detail in the log instead).
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  CHECK constraint unsupported (requires ', @ss_check_floor, '): ', s.CheckName)
            FROM _SchemaSmith_SkippedChecks s;
            -- Keep < 128 chars: MySQL errors ("Data too long for condition item") on an over-long MESSAGE_TEXT.
            -- Only the number: a packaged MariaDB's VERSION() ('10.2.21-MariaDB-1:10.2.21+maria~bionic') overruns it.
            SET @ss_msg = CONCAT('CHECK constraints require ', @ss_check_floor, ' (detected ',
                                 SUBSTRING_INDEX(VERSION(), '-', 1), '); see the deploy log for the unsupported check(s).');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            -- Surface the downgrade in the run log too (not only the ChangeAudit manifest), matching this
            -- proc's per-object status-message convention, so a 5.7 deploy visibly reports skipped checks.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Skipping check constraint (requires ', @ss_check_floor, ' - downgraded): ', s.CheckName)
            FROM _SchemaSmith_SkippedChecks s;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), IF(VERSION() LIKE '%MariaDB%', 'CHECK constraint (MariaDB 10.2.22)', 'CHECK constraint (MySQL 8.0.16)'),
                   s.CheckName, 'downgraded'
            FROM _SchemaSmith_SkippedChecks s;
        END IF;
    ELSEIF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing check constraints');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      IF(m.TableKey IS NULL, '', CONCAT(' ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(m.ConstraintName), '`,')),
                      ' ADD CONSTRAINT ', c.ConstraintName,
                      ' CHECK (', c.Expression, ')', IF(c.Enforced = 0 AND VERSION() NOT LIKE '%MariaDB%', ' NOT ENFORCED', ''))
        FROM _SchemaSmith_CheckConstraints c
        LEFT JOIN _SchemaSmith_ModifiedChecks m ON m.TableKey = c.TableKey AND m.ConstraintKey = c.ConstraintKey
        WHERE m.TableKey IS NOT NULL
           OR NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_ChkExist tc
            WHERE tc.TableKey = c.TableKey
              AND tc.ConstraintKey = c.ConstraintKey
        );

        -- #363: WhatIf twin of the ELSE-branch 'constraint'/'created' (check) audit; same predicate, wouldCreate.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ConstraintName)), 'wouldCreate'
        FROM _SchemaSmith_CheckConstraints c
        LEFT JOIN _SchemaSmith_ModifiedChecks m ON m.TableKey = c.TableKey AND m.ConstraintKey = c.ConstraintKey
        WHERE m.TableKey IS NOT NULL
           OR NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_ChkExist tc
            WHERE tc.TableKey = c.TableKey
              AND tc.ConstraintKey = c.ConstraintKey
        );
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing check constraints');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CreateChkStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_CreateChkStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT, Replaces TINYINT NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- A missing check (not in the pre-create snapshot) is created; a modified one (STEP 3.5) is replaced.
        INSERT INTO _SchemaSmith_CreateChkStmts (LogMsg, Stmt, AuditName, Replaces)
        SELECT
            CONCAT(IF(m.TableKey IS NULL, '  Create check constraint: ', '  Drop modified check constraint: '), c.TableName, '.', c.ConstraintName,
                IF(m.TableKey IS NULL, '', ', and create it as declared, in one statement'),
                CASE WHEN COALESCE(c.VariantName, '') <> '' THEN CONCAT(' (variant: ', c.VariantName, ')') ELSE '' END),
            CONCAT(
                'ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                -- A modified check is dropped in the same statement, so rows that break the new one leave the old one.
                IF(m.TableKey IS NULL, '', CONCAT(' ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(m.ConstraintName), '`,')),
                ' ADD CONSTRAINT ', c.ConstraintName,
                ' CHECK (', c.Expression, ')',
                -- NOT ENFORCED is part of the definition (MySQL 8.0.16+, the CHECK gate itself); a change re-creates.
                IF(c.Enforced = 0 AND VERSION() NOT LIKE '%MariaDB%', ' NOT ENFORCED', '')
            ),
            CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ConstraintName)),
            m.TableKey IS NOT NULL
        FROM _SchemaSmith_CheckConstraints c
        LEFT JOIN _SchemaSmith_ModifiedChecks m ON m.TableKey = c.TableKey AND m.ConstraintKey = c.ConstraintKey
        WHERE m.TableKey IS NOT NULL
           OR NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_ChkExist tc
            WHERE tc.TableKey = c.TableKey
              AND tc.ConstraintKey = c.ConstraintKey
        );

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CreateChkStmts) INTO @ss_id;
        WHILE @ss_id IS NOT NULL DO
            SELECT LogMsg, Stmt, AuditName, Replaces INTO @ss_log, @exec_sql, @ss_auditname, @ss_replaces FROM _SchemaSmith_CreateChkStmts WHERE RowId = @ss_id;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
            IF @ss_replaces = 1 THEN
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'constraint', @ss_auditname, 'dropped');
            END IF;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'constraint', @ss_auditname, 'created');
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CreateChkStmts WHERE RowId > @ss_id) INTO @ss_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CreateChkStmts;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedChecks;

    -- =========================================================================
    -- STEP 7: Update ProductOwnership for managed objects
    -- Confirms objects created THIS run (STEP 3/4) via post-create existence snapshots taken here,
    -- so ownership is written only for what actually landed -- the same confirmation the original live
    -- INFORMATION_SCHEMA reads gave, now one scan each instead of one per declared object.
    -- =========================================================================
    IF p_WhatIf = 0 THEN
        -- Post-create existence snapshots (indexes + CHECK constraints), reflecting STEP 3/4 creates.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxExistFinal;
        CREATE TEMPORARY TABLE _SchemaSmith_IdxExistFinal (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName),
            KEY ix_key (TableKey, IndexKey)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IdxExistFinal (TableName, IndexName, TableKey, IndexKey)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4),
               SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME)
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND s.SEQ_IN_INDEX = 1;

        -- Rebuild the CHECK existence snapshot to the post-create state (the create passes above saw the
        -- pre-create build; ownership must see what now exists).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ChkExist;
        CREATE TEMPORARY TABLE _SchemaSmith_ChkExist (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName),
            KEY ix_key (TableKey, ConstraintKey)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
            INSERT INTO _SchemaSmith_ChkExist (TableName, ConstraintName, TableKey, ConstraintKey)
            SELECT CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4),
                   SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME)
            FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
            WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND tc.CONSTRAINT_TYPE = 'CHECK';
        END IF;

        -- Track indexes
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName)
        SELECT p_ProductName, '', p_DatabaseName, 'INDEX',
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
        FROM _SchemaSmith_Indexes i
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExistFinal s
            WHERE s.TableKey = i.TableKey
              AND s.IndexKey = i.IndexKey
        )
        -- One recorded for this product under another spelling of its name goes on under this one.
        ON DUPLICATE KEY UPDATE ProductName = IF(SchemaSmith_ProductOwnership.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                                 p_ProductName, SchemaSmith_ProductOwnership.ProductName);

        -- Track check constraints
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName)
        SELECT p_ProductName, '', p_DatabaseName, 'CHECK CONSTRAINT',
               CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ConstraintName))
        FROM _SchemaSmith_CheckConstraints c
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_ChkExist tc
            WHERE tc.TableKey = c.TableKey
              AND tc.ConstraintKey = c.ConstraintKey
        );

    END IF;

    -- A table's FullTextIndexes (#530): this pass created every other index but never these.
    CALL SchemaSmith_CreateMissingFullTextIndexes(p_ProductName, p_DatabaseName, p_WhatIf);

    -- Cleanup temporary tables
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexRenames;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedIndexes;

END//

DELIMITER ;
