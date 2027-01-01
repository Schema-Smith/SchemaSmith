-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_IndexOnlyQuench//

CREATE PROCEDURE SchemaSmith_IndexOnlyQuench(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropUnknownIndexes TINYINT,
    IN p_DropIndexesRemovedFromProduct TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- Names compare through their keys (SchemaSmith_IdentifierKey for tables, SchemaSmith_NameKeyCI for indexes). Catalog
    -- reads use a case-insensitive schema prefilter and then the exact key compare; correlated subqueries compare stored
    -- key columns, never a key function of their outer row (see ModifiedTableQuench).
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    -- This procedure handles index-only quenching.
    -- It creates, modifies, and drops indexes but does NOT touch:
    -- - Table structure (columns, data types)
    -- - Foreign keys
    -- - Check constraints
    --
    -- It reads from the _SchemaSmith_Indexes and _SchemaSmith_FullTextIndexes
    -- temp tables populated by ParseTableJson.


    SET SESSION group_concat_max_len = 1000000;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'BEGIN IndexOnlyQuench');

    -- Declarations no degrade can rescue are refused before anything is created.
    CALL SchemaSmith_RefuseUnsupportedIndexes();
    CALL SchemaSmith_DegradeVectorIndexes();

    -- Ensure _SchemaSmith_FullTextIndexes exists (ParseTableJson may not create it if there are no fulltext indexes).
    -- Keep this fallback schema in lockstep with ParseTableJson's primary definition (see
    -- SchemaSmith_ParseTableJson.sql) — both use a synthetic RowId so two same-named entries
    -- with mutually exclusive ShouldApplyExpression can coexist until the ShouldApply DELETE pass.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_FullTextIndexes (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        Columns TEXT NOT NULL,
        Parser VARCHAR(128) DEFAULT NULL,
        -- Widened from VARCHAR(255) to match MySQL's actual 1024-char index-comment ceiling and stay
        -- in lockstep with ParseTableJson's primary definition -- see the rationale there.
        Comment VARCHAR(1024) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_ft_table_name (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    UPDATE _SchemaSmith_FullTextIndexes
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           IndexKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(IndexName))
     WHERE TableKey IS NULL;

    -- =========================================================================
    -- STEP 0.5: Degrade descending index key parts below MySQL 8.0 / MariaDB 10.8
    -- =========================================================================
    -- Mirrors MissingIndexesAndConstraintsQuench STEP 0.5: these engines silently store a DESC key part
    -- ascending, so SchemaSmith_NormalizeIndexColumns drops the DESC suffix below the floor (keeping the
    -- compare/create steps idempotent) and one 'downgraded' manifest row + run-log line is recorded here.
    IF SchemaSmith_SupportsDescendingIndex() = 0 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Descending index key part stored ascending (requires MySQL 8.0 / MariaDB 10.8 - downgraded): ',
               SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
        FROM _SchemaSmith_Indexes i
        WHERE UPPER(CONVERT(i.IndexColumns USING utf8mb4)) LIKE '% DESC%';
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'INDEX (descending key part, MySQL 8.0 / MariaDB 10.8)',
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'downgraded'
        FROM _SchemaSmith_Indexes i
        WHERE UPPER(CONVERT(i.IndexColumns USING utf8mb4)) LIKE '% DESC%';
    END IF;

    -- =========================================================================
    -- STEP 0.6: Degrade functional/expression indexes below MySQL 8.0.13 (MariaDB: always)
    -- =========================================================================
    -- Mirrors MissingIndexesAndConstraintsQuench STEP 0.7. Unlike a DESC key part (parsed-and-ignored)
    -- or INVISIBLE (a suppressible clause), a functional/expression key part is a hard syntax error
    -- below the floor -- there is no reduced form to fall back to, so the whole index is skipped rather
    -- than degraded in place. MariaDB has no equivalent in this form at ANY version
    -- (SchemaSmith_SupportsFunctionalIndex() is unconditionally 0 there), so this block fires on MariaDB
    -- every time a functional index is declared, not just below some threshold. A multi-valued index
    -- (CAST(... AS ... ARRAY)) is a functional key part too, and needs 8.0.17; SchemaSmith_IndexKeyPartsUnsupported
    -- answers both. 'fail' aborts naming the
    -- offending index(es); 'warn' (default) records one 'downgraded' manifest row + a run-log line per
    -- declared functional index -- STEP 2 (modified-detect) and STEP 4 (create) below exclude it via the
    -- identical predicate, leaving any live index of the same name untouched.
    -- =========================================================================
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                   WHERE i.IsPrimaryKey = 0 AND SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Functional/expression index requires MySQL 8.0.13, 8.0.17 if multi-valued (MariaDB unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
            FROM _SchemaSmith_Indexes i
            WHERE i.IsPrimaryKey = 0 AND SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;
            SET @ss_msg = 'Functional/expression index requires MySQL 8.0.13; MariaDB unsupported (policy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Skipping index (functional/expression key part requires MySQL 8.0.13, 8.0.17 if multi-valued, MariaDB unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
            FROM _SchemaSmith_Indexes i
            WHERE i.IsPrimaryKey = 0 AND SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'INDEX (functional/expression, MySQL 8.0.13)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'downgraded'
            FROM _SchemaSmith_Indexes i
            WHERE i.IsPrimaryKey = 0 AND SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;
        END IF;
    END IF;

    -- A key declared WITHOUT OVERLAPS where the engine has no such clause (MariaDB below 10.5.3; MySQL, which has no
    -- periods) is created over the period's end and start columns instead -- the same columns the engine would list
    -- for it -- and the downgrade is recorded. Under the fail policy SchemaSmith_RefuseUnsupportedIndexes stopped
    -- the run before this.
    IF SchemaSmith_SupportsWithoutOverlaps() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.WithoutOverlaps = 1) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Key created over the period''s columns, without WITHOUT OVERLAPS (requires MariaDB 10.5.3, MySQL unsupported - downgraded): ',
               SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
        FROM _SchemaSmith_Indexes i
        WHERE i.WithoutOverlaps = 1;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'UNIQUE key (WITHOUT OVERLAPS, MariaDB 10.5.3)',
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'downgraded'
        FROM _SchemaSmith_Indexes i
        WHERE i.WithoutOverlaps = 1;
    END IF;

    -- =========================================================================
    -- Detection snapshot: the live index picture read ONCE here so STEP 1 (rename) and STEP 2
    -- (modified) join it instead of re-reading INFORMATION_SCHEMA.STATISTICS per declared index.
    -- INFORMATION_SCHEMA is not a stored table on MySQL/MariaDB, so the original per-row reads cost
    -- (declared indexes x whole-server scans). Pre-mutation state, which is what both passes read
    -- (STEP 1 renames only where columns match; STEP 2 excludes just-renamed indexes). STEP 4
    -- (create-missing) takes its own POST-drop snapshot. One row per index; NormColumns is the same
    -- GROUP_CONCAT the correlated subqueries used, so composite index column lists compare byte-for-byte.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxDetectSnap;
    CREATE TEMPORARY TABLE _SchemaSmith_IdxDetectSnap (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        NonUnique TINYINT DEFAULT 0,
        IndexType VARCHAR(32),
        NormColumns TEXT,
        -- The columns as SchemaTongs up to 2026.12.0 wrote them; see SchemaSmith_KeepCutIndexes.
        CutColumns TEXT,
        -- MySQL's index comment ceiling is 1024 characters; MAX() alongside the other per-index
        -- aggregates below since INDEX_COMMENT is constant across a composite index's key parts.
        IndexComment VARCHAR(1024),
        WithoutOverlaps TINYINT NOT NULL DEFAULT 0,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        PRIMARY KEY (TableName, IndexName),
        KEY ix_idxsnap_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- A functional/expression key part (MySQL 8.0.13+) has NULL COLUMN_NAME and reports its text via
    -- EXPRESSION instead; that column does not exist below the floor or on MariaDB, so the branch that
    -- reads it is gated behind SchemaSmith_SupportsFunctionalIndex() as two whole statements -- column
    -- resolution is deferred to the execution of whichever statement actually runs (see
    -- SchemaSmith_IndexIsVisible / SchemaSmith_SnapshotIndexVisibility for the same IS_VISIBLE-below-8.0
    -- shape), so the unreached branch's EXPRESSION reference is never bound on an engine that lacks it.
    -- Must produce the exact same per-key-part form as SchemaSmith_NormalizeIndexColumns and
    -- GenerateTableJson (one extra paren pair around SchemaSmith_ExpressionDefaultText's reading of the
    -- expression) or the compare below never converges.
    IF SchemaSmith_SupportsFunctionalIndex() = 1 THEN
        INSERT INTO _SchemaSmith_IdxDetectSnap (TableName, IndexName, NonUnique, IndexType, NormColumns, CutColumns, IndexComment)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4),
               CONVERT(s.INDEX_NAME USING utf8mb4),
               MAX(s.NON_UNIQUE),
               CONVERT(MAX(s.INDEX_TYPE) USING utf8mb4),
               GROUP_CONCAT(
                   CASE WHEN s.COLUMN_NAME IS NOT NULL THEN
                       CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`',
                              -- SPATIAL's SUB_PART is a phantom internal value (always 32), not a declared prefix; exclude it or spatial indexes never converge
                              -- MySQL 5.7 gives a BTREE key on a POINT column an implicit 25-byte prefix, the whole value: no prefix either
                              IF(s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')), CONCAT('(', s.SUB_PART, ')'), ''),
                              CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                   ELSE
                       CONCAT('(', SchemaSmith_ExpressionDefaultText(s.EXPRESSION), ')',
                              CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                   END
                   ORDER BY s.SEQ_IN_INDEX
                   SEPARATOR ','
               ),
               GROUP_CONCAT(
                   CASE WHEN s.COLUMN_NAME IS NOT NULL THEN
                       CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`',
                              IF(s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')), CONCAT('(', s.SUB_PART, ')'), ''),
                              CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                   ELSE
                       CONCAT('(', SchemaSmith_IndexExpressionCutText(s.EXPRESSION), ')',
                              CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                   END
                   ORDER BY s.SEQ_IN_INDEX
                   SEPARATOR ','
               ),
               CONVERT(MAX(s.INDEX_COMMENT) USING utf8mb4)
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
         GROUP BY CAST(s.TABLE_NAME AS BINARY), CAST(s.INDEX_NAME AS BINARY), s.TABLE_NAME, s.INDEX_NAME;
    ELSE
        INSERT INTO _SchemaSmith_IdxDetectSnap (TableName, IndexName, NonUnique, IndexType, NormColumns, IndexComment)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4),
               CONVERT(s.INDEX_NAME USING utf8mb4),
               MAX(s.NON_UNIQUE),
               CONVERT(MAX(s.INDEX_TYPE) USING utf8mb4),
               GROUP_CONCAT(
                   CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`',
                          IF(s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')), CONCAT('(', s.SUB_PART, ')'), ''),
                          CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                   ORDER BY s.SEQ_IN_INDEX
                   SEPARATOR ','
               ),
               CONVERT(MAX(s.INDEX_COMMENT) USING utf8mb4)
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
         GROUP BY CAST(s.TABLE_NAME AS BINARY), CAST(s.INDEX_NAME AS BINARY), s.TABLE_NAME, s.INDEX_NAME;
    END IF;

    -- Names-only copy: STEP 1 references the snapshot twice in one statement (main join + the
    -- "new index name doesn't exist" NOT EXISTS), which MySQL/MariaDB forbid for a TEMPORARY table
    -- (ER_CANT_REOPEN_TABLE 1137). The second reference reads this copy.
    UPDATE _SchemaSmith_IdxDetectSnap
       SET TableKey = SchemaSmith_IdentifierKey(TableName),
           IndexKey = SchemaSmith_NameKeyCI(IndexName);
    IF SchemaSmith_SupportsFunctionalIndex() = 1 THEN
        CALL SchemaSmith_KeepCutIndexes();
    END IF;
    -- Whether a unique key is WITHOUT OVERLAPS is in the catalog from MariaDB 11.4 (KEY_PERIOD_USAGE); below it the
    -- flag stays 0 and the compare does not read it, so a declared temporal key is compared by its columns alone.
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1104 THEN
        UPDATE _SchemaSmith_IdxDetectSnap
           SET WithoutOverlaps = 1
         WHERE NonUnique = 0
           AND SchemaSmith_IndexPeriodJson(p_DatabaseName, TableName, IndexName) IS NOT NULL;
    END IF;


    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxDetectNames;
    CREATE TEMPORARY TABLE _SchemaSmith_IdxDetectNames (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, IndexName),
        KEY ix_idxnames_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_IdxDetectNames (TableName, IndexName, TableKey, IndexKey)
    SELECT TableName, IndexName, TableKey, IndexKey FROM _SchemaSmith_IdxDetectSnap;

    -- Per-engine index-visibility snapshot (MySQL IS_VISIBLE / MariaDb IGNORED), one scan, for STEP 2's
    -- modified-index visibility comparison -- replaces the per-candidate SchemaSmith_IndexIsVisible() call.
    CALL SchemaSmith_SnapshotIndexVisibility(p_DatabaseName);

    -- =========================================================================
    -- STEP 1: Detect index renames (same columns, different name)
    -- =========================================================================
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexRenames;
    CREATE TEMPORARY TABLE _SchemaSmith_IndexRenames (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        OldIndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        NewIndexName VARCHAR(128) NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldIndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NewIndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, OldIndexName),
        UNIQUE KEY (TableKey, NewIndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Find indexes where the definition matches but the name is different
    -- An index is considered a rename candidate if:
    -- 1. The new index name doesn't exist
    -- 2. The old index exists and is owned by the product
    -- 3. The column list matches exactly
    -- The names the package declares, of either kind. One of them is never the old name of a missing index: with two indexes
    -- over the same columns the rename took the other one's name away, and its ownership row stopped the deploy. A temporary
    -- table of its own, because the insert below reads _SchemaSmith_Indexes already.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeclaredIndexNames;
    CREATE TEMPORARY TABLE _SchemaSmith_DeclaredIndexNames (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_DeclaredIndexNames (TableKey, IndexKey) SELECT TableKey, IndexKey FROM _SchemaSmith_Indexes;
    INSERT IGNORE INTO _SchemaSmith_DeclaredIndexNames (TableKey, IndexKey) SELECT TableKey, IndexKey FROM _SchemaSmith_FullTextIndexes;
    INSERT INTO _SchemaSmith_IndexRenames (TableName, OldIndexName, NewIndexName, TableKey, OldIndexKey, NewIndexKey)
    SELECT
        SchemaSmith_StripBacktickWrapping(i.TableName) AS TableName,
        snap.IndexName COLLATE utf8mb4_unicode_ci AS OldIndexName,
        SchemaSmith_StripBacktickWrapping(i.IndexName) AS NewIndexName,
        i.TableKey, snap.IndexKey, i.IndexKey
    FROM _SchemaSmith_Indexes i
    JOIN _SchemaSmith_IdxDetectSnap snap
        ON snap.TableKey = i.TableKey
    JOIN SchemaSmith_ProductOwnership po
        ON CAST(po.ProductName AS BINARY) = CAST(p_ProductName AS BINARY)
        AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
        AND po.ObjectType = 'INDEX'
        AND SchemaSmith_OwnedKeyMatches(po.ObjectName, snap.TableKey, snap.IndexKey) = 1
    WHERE i.IsPrimaryKey = 0
      -- New index name doesn't exist
      AND NOT EXISTS (
          SELECT 1 FROM _SchemaSmith_IdxDetectNames s2
          WHERE s2.TableKey = i.TableKey
            AND s2.IndexKey = i.IndexKey
      )
      -- Old index exists with same columns (compare normalized column list), or as an earlier extraction cut them
      AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) IN (CAST(snap.NormColumns AS BINARY), CAST(snap.CutColumns AS BINARY))
      -- Same uniqueness
      AND NOT (VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1104 AND SchemaSmith_SupportsWithoutOverlaps() = 1 AND (snap.WithoutOverlaps = 1) <> (i.WithoutOverlaps = 1))
      AND i.IsUnique = (snap.NonUnique = 0)
      -- Same kind (a full-text index over the same column is another index), and the old name is not declared
      AND SchemaSmith_IndexTypesMatch(i.IndexType, snap.IndexType, p_DatabaseName, i.TableName) = 1
      AND NOT EXISTS (
          SELECT 1 FROM _SchemaSmith_DeclaredIndexNames dn
          WHERE dn.TableKey = snap.TableKey
            AND dn.IndexKey = snap.IndexKey
      )
    -- Indexes alike in all but name pair every old name with every new one. The two keys let each name into one pair, the
    -- first that comes; what is left over is dropped or created.
    ORDER BY snap.IndexKey, i.IndexKey
    ON DUPLICATE KEY UPDATE _SchemaSmith_IndexRenames.OldIndexKey = _SchemaSmith_IndexRenames.OldIndexKey;

    -- Handle renames. Recorded under the new name with the old one in Detail, as the table quench records them; a
    -- rename is recorded once its table's ALTER has run, so one that failed is not reported as made.
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', NewIndexName), 'wouldRename', CONCAT(TableName, '.', OldIndexName)
        FROM _SchemaSmith_IndexRenames;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Handle index renames');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      SchemaSmith_BuildIndexRenameClause(p_DatabaseName, TableName, OldIndexName, NewIndexName))
        FROM _SchemaSmith_IndexRenames;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Handle index renames');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Rename index: ', TableName, '.', OldIndexName, ' -> ', NewIndexName)
        FROM _SchemaSmith_IndexRenames;

        -- Fold each table's index renames into one multi-clause ALTER, materialize, execute.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexRenameStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_IndexRenameStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(128) COLLATE utf8mb4_bin, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IndexRenameStmts (TableName, Stmt)
        SELECT TableName, CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(SchemaSmith_BuildIndexRenameClause(p_DatabaseName, TableName, OldIndexName, NewIndexName) ORDER BY OldIndexName SEPARATOR ', '))
        FROM _SchemaSmith_IndexRenames
        GROUP BY TableName;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexRenameStmts) INTO @v_rename_id;
        WHILE @v_rename_id IS NOT NULL DO
            SELECT TableName, Stmt INTO @v_rename_table, @exec_sql FROM _SchemaSmith_IndexRenameStmts WHERE RowId = @v_rename_id;
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', NewIndexName), 'renamed', CONCAT(TableName, '.', OldIndexName)
            FROM _SchemaSmith_IndexRenames
            WHERE CAST(TableName AS BINARY) = CAST(@v_rename_table AS BINARY);
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexRenameStmts WHERE RowId > @v_rename_id) INTO @v_rename_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexRenameStmts;

        -- Update ProductOwnership with new names (set-based; mirrors the per-row UPDATE this loop replaced).
        UPDATE SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_IndexRenames r
            ON SchemaSmith_OwnedKeyMatches(po.ObjectName, r.TableKey, r.OldIndexKey) = 1
        SET po.ObjectName = CONCAT(r.TableName, '.', r.NewIndexName)
        WHERE CAST(po.ProductName AS BINARY) = CAST(p_ProductName AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
          AND po.ObjectType = 'INDEX';
    END IF;

    -- STEP 1 executed its renames in the live branch, so each renamed index's OLD name is now gone from
    -- the catalog. Drop those old names from the detection snapshots before STEP 2 -- otherwise a declared
    -- index whose name equals a renamed-away old name (e.g. two indexes on one column, where one is renamed
    -- and the other declared under the freed-up old name) would match a stale snapshot row and be wrongly
    -- flagged as modified, generating a DROP for an index that no longer exists under that name. The
    -- original read live INFORMATION_SCHEMA here, which already reflected the rename. WhatIf executes no
    -- rename, so it must keep the old names to match that live-read behaviour -- hence the p_WhatIf guard.
    IF p_WhatIf = 0 THEN
        DELETE snap FROM _SchemaSmith_IdxDetectSnap snap
            JOIN _SchemaSmith_IndexRenames r
              ON r.TableKey = snap.TableKey AND r.OldIndexKey = snap.IndexKey;
        DELETE nm FROM _SchemaSmith_IdxDetectNames nm
            JOIN _SchemaSmith_IndexRenames r
              ON r.TableKey = nm.TableKey AND r.OldIndexKey = nm.IndexKey;
    END IF;

    -- =========================================================================
    -- Case-only spelling: a declared index the server holds under a spelling that differs only in case is the
    -- same index (the engine compares index names case-insensitively). Converge it to the package's spelling so
    -- extraction round-trips. MySQL renames it, which is metadata only. MariaDB has it dropped and re-created by
    -- STEP 2 instead: a case-only RENAME INDEX corrupts InnoDB's index dictionary on the versions MDEV-34951
    -- affects (10.6.0-.25, 10.11.0-.16, 11.4.0-.10), and drop/re-create also keeps its full declared definition.
    -- =========================================================================
    IF VERSION() NOT LIKE '%MariaDB%' THEN
        -- Each is recorded once its rename has run (a preview records them all up front).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexCaseRenames;
        CREATE TEMPORARY TABLE _SchemaSmith_IndexCaseRenames (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT, AuditDetail TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IndexCaseRenames (AuditName, AuditDetail, LogMsg, Stmt)
        SELECT CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)),
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', snap.IndexName),
               CONCAT('  Rename index (spelling): ', SchemaSmith_StripBacktickWrapping(i.TableName), '.', snap.IndexName,
                      ' -> ', SchemaSmith_StripBacktickWrapping(i.IndexName)),
               CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                      SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(i.TableName)), '` RENAME INDEX `', SchemaSmith_EscapeBackticks(snap.IndexName), '` TO `',
                      SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(i.IndexName)), '`')
          FROM _SchemaSmith_Indexes i
          JOIN _SchemaSmith_IdxDetectSnap snap
            ON snap.TableKey = i.TableKey
           AND snap.IndexKey = i.IndexKey
         WHERE i.IsPrimaryKey = 0
           AND CAST(snap.IndexName AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY);

        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), 'index', AuditName, 'wouldRename', AuditDetail FROM _SchemaSmith_IndexCaseRenames ORDER BY RowId;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), Stmt FROM _SchemaSmith_IndexCaseRenames ORDER BY RowId;
        ELSE
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexCaseRenames) INTO @ss_id;
            WHILE @ss_id IS NOT NULL DO
                SELECT LogMsg, Stmt INTO @ss_log, @exec_sql FROM _SchemaSmith_IndexCaseRenames WHERE RowId = @ss_id;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                SELECT CONNECTION_ID(), 'index', AuditName, 'renamed', AuditDetail FROM _SchemaSmith_IndexCaseRenames WHERE RowId = @ss_id;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexCaseRenames WHERE RowId > @ss_id) INTO @ss_id;
            END WHILE;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexCaseRenames;
    END IF;

    -- On the MariaDB patches SchemaSmith_CaseRespellKeepsOldSpelling names, an index a foreign key needs cannot be
    -- respelled by case: the one-statement swap below keeps the old name, so retrying it would rebuild the table on every
    -- deploy. Such an index keeps its spelling, with a warning. Keyed on its leading column, which is what a key uses;
    -- the catalog is read here, out of the set-based statements.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkKeyedColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_FkKeyedColumns (TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
                                                       ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
                                                       PRIMARY KEY (TableKey, ColumnKey)) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
    IF SchemaSmith_CaseRespellKeepsOldSpelling() = 1 THEN
        IF EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i JOIN _SchemaSmith_IdxDetectSnap snap ON snap.TableKey = i.TableKey AND snap.IndexKey = i.IndexKey
                    WHERE i.IsPrimaryKey = 0 AND CAST(snap.IndexName AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY)) THEN
            CALL SchemaSmith_ResolveDeferredSkips(p_DatabaseName, 'an index respelling');
        END IF;
        INSERT IGNORE INTO _SchemaSmith_FkKeyedColumns (TableKey, ColumnKey)
        SELECT SchemaSmith_IdentifierKey(TABLE_NAME), SchemaSmith_NameKeyCI(COLUMN_NAME)
          FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
         WHERE TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */ AND REFERENCED_TABLE_NAME IS NOT NULL;
        INSERT IGNORE INTO _SchemaSmith_FkKeyedColumns (TableKey, ColumnKey)
        SELECT SchemaSmith_IdentifierKey(REFERENCED_TABLE_NAME), SchemaSmith_NameKeyCI(REFERENCED_COLUMN_NAME)
          FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
         WHERE REFERENCED_TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(REFERENCED_TABLE_SCHEMA) = v_DbKey;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  WARNING: index ', SchemaSmith_StripBacktickWrapping(i.TableName), '.', snap.IndexName,
                      ' keeps its spelling, not ', SchemaSmith_StripBacktickWrapping(i.IndexName),
                      ': a foreign key needs it, and this MariaDB version cannot respell such an index by case (fixed in 10.6.26, 10.11.17 and 11.4.11).')
          FROM _SchemaSmith_Indexes i
          JOIN _SchemaSmith_IdxDetectSnap snap ON snap.TableKey = i.TableKey AND snap.IndexKey = i.IndexKey
          JOIN _SchemaSmith_FkKeyedColumns f ON f.TableKey = i.TableKey AND f.ColumnKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(SUBSTRING_INDEX(SUBSTRING_INDEX(TRIM(SUBSTRING_INDEX(i.IndexColumns, ',', 1)), ' ', 1), '(', 1)))
         WHERE i.IsPrimaryKey = 0
           AND CAST(snap.IndexName AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY);
    END IF;

    -- =========================================================================
    -- STEP 2: Detect modified indexes (same name, different definition)
    -- =========================================================================
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedIndexes;
    CREATE TEMPORARY TABLE _SchemaSmith_ModifiedIndexes (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        CopyRebuild TINYINT NOT NULL DEFAULT 0,
        RespellOnly TINYINT NOT NULL DEFAULT 0,
        PRIMARY KEY (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Find indexes where the name matches but the definition is different. A WITHOUT OVERLAPS-only change is marked for
    -- ALGORITHM=COPY, which MariaDB needs to apply it in one ALTER (see ModifiedTableQuench), under the same test as the
    -- detection below.
    INSERT INTO _SchemaSmith_ModifiedIndexes (TableName, IndexName, CopyRebuild, RespellOnly)
    SELECT
        SchemaSmith_StripBacktickWrapping(i.TableName) AS TableName,
        SchemaSmith_StripBacktickWrapping(i.IndexName) AS IndexName,
        -- 2: only the visibility differs. Both engines apply nothing when one ALTER drops an index and adds it again changed
        -- in nothing else, so the create step uses ALTER INDEX for it.
        CASE WHEN VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1104 AND SchemaSmith_SupportsWithoutOverlaps() = 1
                  AND (snap.WithoutOverlaps = 1) <> (i.WithoutOverlaps = 1) THEN 1
             WHEN SchemaSmith_SupportsInvisibleIndex() = 1 AND i.IsVisible != viz.IsVisible
                  AND CAST(snap.IndexName AS BINARY) = CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY)
                  AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) = CAST(snap.NormColumns AS BINARY)
                  AND i.IsUnique = (snap.NonUnique = 0)
                  AND SchemaSmith_IndexTypesMatch(i.IndexType, snap.IndexType, p_DatabaseName, i.TableName) = 1
                  AND CAST(COALESCE(snap.IndexComment, '') AS BINARY) = CAST(COALESCE(i.Comment, '') AS BINARY) THEN 2
             ELSE 0 END,
        -- Respelled by case over the same columns, uniqueness and WITHOUT OVERLAPS: no stored row can refuse the new one.
        CAST(snap.IndexName AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY)
            AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) = CAST(snap.NormColumns AS BINARY)
            AND i.IsUnique = (snap.NonUnique = 0)
            AND (snap.WithoutOverlaps = 1) = (i.WithoutOverlaps = 1)
    FROM _SchemaSmith_Indexes i
    JOIN _SchemaSmith_IdxDetectSnap snap
        ON snap.TableKey = i.TableKey
        AND snap.IndexKey = i.IndexKey
    LEFT JOIN _SchemaSmith_ExistingIndexVisibility viz
        ON CAST(viz.TableName AS BINARY) = CAST(snap.TableName AS BINARY)
        AND CAST(viz.IndexName AS BINARY) = CAST(snap.IndexName AS BINARY)
    WHERE i.IsPrimaryKey = 0
      -- Skip indexes that were just renamed
      AND NOT EXISTS (
          SELECT 1 FROM _SchemaSmith_IndexRenames r
          WHERE r.TableKey = i.TableKey
            AND r.NewIndexKey = i.IndexKey
      )
      -- A declared functional/expression index this target cannot legally CREATE (below the floor / see
      -- the STEP 0.6 degrade guard above) is left untouched rather than flagged modified-and-dropped:
      -- STEP 4 below excludes it from recreation via the identical predicate, so dropping it here would
      -- lose it for good.
      AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1
      -- Check if definition differs (columns, uniqueness, or index type)
      AND (
          -- Spelled differently only in case, on MariaDB, which converges it by drop and re-create. One a foreign key needs is
          -- respelled by the one-statement swap below (1553 sends it there).
          (VERSION() LIKE '%MariaDB%' AND CAST(snap.IndexName AS BINARY) <> CAST(SchemaSmith_StripBacktickWrapping(i.IndexName) AS BINARY)
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FkKeyedColumns f WHERE f.TableKey = i.TableKey AND f.ColumnKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(SUBSTRING_INDEX(SUBSTRING_INDEX(TRIM(SUBSTRING_INDEX(i.IndexColumns, ',', 1)), ' ', 1), '(', 1)))))
          -- Or columns differ
          OR CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) != CAST(snap.NormColumns AS BINARY)
          -- Or uniqueness differs
          OR i.IsUnique != (snap.NonUnique = 0)
          OR (VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1104 AND SchemaSmith_SupportsWithoutOverlaps() = 1 AND (snap.WithoutOverlaps = 1) <> (i.WithoutOverlaps = 1))
          -- Or the kind differs, by the rule ModifiedTableQuench uses too
          OR SchemaSmith_IndexTypesMatch(i.IndexType, snap.IndexType, p_DatabaseName, i.TableName) = 0
          -- Or visibility differs (FULLTEXT indexes don't support INVISIBLE, skip them). Below the
          -- invisible-index floor (MySQL 8.0 / MariaDB 10.6) the keyword can't be emitted, so a declared
          -- invisible index is stored visible; ignore the visibility difference there or it churns every run.
          -- viz.IsVisible is the once-snapshotted per-engine visibility, replacing SchemaSmith_IndexIsVisible().
          OR (CAST(UPPER(snap.IndexType) AS BINARY) != CAST('FULLTEXT' AS BINARY)
              AND SchemaSmith_SupportsInvisibleIndex() = 1
              AND i.IsVisible != viz.IsVisible)
          -- Or comment differs (symmetric: covers added, changed, and cleared, matching the column
          -- comment predicate in ModifiedTableQuench). FULLTEXT indexes never reach this comparison
          -- (they are parsed separately into _SchemaSmith_FullTextIndexes and have no modified-index
          -- detection pass at all -- see this file's Comment column note), so no FULLTEXT exclusion
          -- is needed here.
          OR (CAST(COALESCE(snap.IndexComment, '') AS BINARY) != CAST(COALESCE(i.Comment, '') AS BINARY))
      );

    -- Modified indexes are listed here and STEP 4 replaces each in one ALTER, as ModifiedTableQuench does, so that one the
    -- server refuses leaves the old index instead of none. One a foreign key needs cannot be dropped on its own at all (1553).
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredIndexSwaps;
    CREATE TEMPORARY TABLE _SchemaSmith_DeferredIndexSwaps (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        CopyRebuild TINYINT NOT NULL DEFAULT 0,
        PRIMARY KEY (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_DeferredIndexSwaps (TableName, IndexName, CopyRebuild)
    SELECT m.TableName, m.IndexName, m.CopyRebuild
      FROM _SchemaSmith_ModifiedIndexes m
      JOIN _SchemaSmith_Indexes i ON i.TableKey = SchemaSmith_IdentifierKey(m.TableName) AND i.IndexKey = SchemaSmith_NameKeyCI(m.IndexName)
       -- The one-statement swap keeps the old spelling on the patches SchemaSmith_CaseRespellKeepsOldSpelling names, so a
       -- case-only respelling is dropped and re-created instead; one whose definition changes too swaps under the old
       -- spelling first, and the next deploy respells it.
     WHERE NOT (m.RespellOnly = 1 AND SchemaSmith_CaseRespellKeepsOldSpelling() = 1);
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(m.IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(m.TableName), '`')
        FROM _SchemaSmith_ModifiedIndexes m
        LEFT JOIN _SchemaSmith_DeferredIndexSwaps d ON d.TableName = m.TableName AND d.IndexName = m.IndexName
        WHERE d.IndexName IS NULL;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'wouldDrop'
        FROM _SchemaSmith_ModifiedIndexes;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified indexes');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexModStmts;
        -- OnlineApply: each table's mode; a drop runs through the online forms, which MariaDB takes only on an ALTER TABLE.
        CALL SchemaSmith_StageOnlineApply();
        CREATE TEMPORARY TABLE _SchemaSmith_IndexModStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT,
                                                           TableName VARCHAR(128) COLLATE utf8mb4_bin, IndexName VARCHAR(128) COLLATE utf8mb4_bin,
                                                           AlterStmt TEXT, OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IndexModStmts (LogMsg, Stmt, AuditName, TableName, IndexName, AlterStmt)
        SELECT CONCAT('  Drop and recreate index: ', TableName, '.', IndexName),
               CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`'),
               CONCAT(TableName, '.', IndexName), TableName, IndexName,
               CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '`')
        FROM _SchemaSmith_ModifiedIndexes m
        WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_DeferredIndexSwaps d WHERE d.TableName = m.TableName AND d.IndexName = m.IndexName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop and recreate index: ', TableName, '.', IndexName, ' (in one statement, with the missing indexes)')
        FROM _SchemaSmith_DeferredIndexSwaps;
        UPDATE _SchemaSmith_IndexModStmts s
          JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(s.TableName)
           SET s.OnlineMode = t.OnlineMode;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexModStmts) INTO @v_indexmod_id;
        WHILE @v_indexmod_id IS NOT NULL DO
            SELECT LogMsg, Stmt, AuditName, TableName, IndexName, AlterStmt, OnlineMode INTO @ss_log, @exec_sql, @ss_auditname, @ss_tbl, @ss_idx, @ss_online_sql_alter, @ss_online_mode
              FROM _SchemaSmith_IndexModStmts WHERE RowId = @v_indexmod_id;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
            PREPARE stmt FROM @exec_sql;
            SET @ss_fk_needs_index := 0;
            SET @ss_online_form := NULL;
            BEGIN
                DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                IF @ss_online_mode = 'OFF' THEN
                    EXECUTE stmt;
                ELSE
                    CALL SchemaSmith_ExecuteOnline(@ss_online_sql_alter, @ss_online_mode, 0, 0, p_DatabaseName, @ss_tbl, @ss_online_form);
                END IF;
            END;
            IF @ss_fk_needs_index = 1 THEN
                INSERT INTO _SchemaSmith_DeferredIndexSwaps (TableName, IndexName, CopyRebuild)
                SELECT TableName, IndexName, CopyRebuild FROM _SchemaSmith_ModifiedIndexes WHERE TableName = @ss_tbl AND IndexName = @ss_idx;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('    A foreign key needs ', @ss_auditname, ': it is replaced in one statement when it is recreated'));
            ELSE
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped', @ss_online_form);
            END IF;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexModStmts WHERE RowId > @v_indexmod_id) INTO @v_indexmod_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexModStmts;
    END IF;

    -- =========================================================================
    -- No-drop protection tier (#270): capture indexes that WOULD have been dropped by absence but
    -- are suppressed. STEP 3 below is skipped entirely under protection (the caller forces both
    -- p_DropUnknownIndexes and p_DropIndexesRemovedFromProduct false), so this block is
    -- self-contained: it snapshots the catalog (INFORMATION_SCHEMA out of the set-based DML, #337
    -- crash-safety), then computes BOTH STEP 3 axes' by-absence candidates MINUS their env gates
    -- into one temp — AXIS 1 removed-from-product (keeps the per-table
    -- COALESCE(t.DropIndexesRemovedFromProduct,1) opt-out) UNION AXIS 2 unknown/out-of-band — then a
    -- discrete audit insert. Audit rows only, so it runs regardless of p_WhatIf. The capture signal
    -- is the session user-variable @ss_capture_would_drop set by the caller on the connection (these
    -- procs take no new parameter). ObjectName mirrors the sibling 'index'/'dropped' audit in
    -- MissingIndexesAndConstraintsQuench STEP 8: CONCAT(TableName, '.', IndexName).
    IF COALESCE(@ss_capture_would_drop, 0) = 1 THEN
        -- Catalog snapshot (one row per index; SEQ_IN_INDEX = 1). Mirrors STEP 3's _SchemaSmith_IdxOnlyIdx.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropIdxCat;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropIdxCat (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_WouldDropIdxCat (TableName, IndexName)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4)
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND s.SEQ_IN_INDEX = 1;

        -- Defined-index snapshot (table.index pairs from the current definition). Mirrors STEP 3's _SchemaSmith_DefinedIndexes.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropDefIdx;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropDefIdx (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_WouldDropDefIdx (TableName, IndexName)
        SELECT CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4),
               CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4)
        FROM _SchemaSmith_Indexes i;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropIndexes;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropIndexes (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- AXIS 1 — removed-from-product (env gate p_DropIndexesRemovedFromProduct dropped; per-table opt-out kept).
        INSERT IGNORE INTO _SchemaSmith_WouldDropIndexes (TableName, IndexName)
        SELECT DISTINCT
            ei.TableName,
            ei.IndexName
        FROM SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_WouldDropIdxCat ei
            ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
            AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
        INNER JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
        LEFT JOIN _SchemaSmith_WouldDropDefIdx di
            ON SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
            AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
          -- Per-table tightening (the env/product gate is removed for capture)
          AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
          -- Never drop PRIMARY KEY
          AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != 'PRIMARY' COLLATE utf8mb4_unicode_ci
          -- Not in current definition (LEFT JOIN produces NULL when not found)
          AND di.IndexName IS NULL
          -- Not a renamed index
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
          )
          -- Verify index actually exists (snapshot bridge)
          AND ei.IndexName IS NOT NULL;

        -- AXIS 2 — out-of-band (env gate p_DropUnknownIndexes dropped).
        INSERT IGNORE INTO _SchemaSmith_WouldDropIndexes (TableName, IndexName)
        SELECT CONVERT(ei.TableName USING utf8mb4), CONVERT(ei.IndexName USING utf8mb4)
        FROM _SchemaSmith_WouldDropIdxCat ei
        INNER JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
        WHERE UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != 'PRIMARY' COLLATE utf8mb4_unicode_ci
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_WouldDropDefIdx di
              WHERE SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
          )
          AND NOT EXISTS (
              SELECT 1 FROM SchemaSmith_ProductOwnership po
              WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
          );

        -- A declared FULLTEXT index is in the definition: it is parsed into _SchemaSmith_FullTextIndexes, which the passes
        -- above do not read, so it was dropped as removed from the product and re-created on every deploy (#530).
        DELETE d FROM _SchemaSmith_WouldDropIndexes d
          JOIN _SchemaSmith_FullTextIndexes ft
            ON ft.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(d.IndexName);

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropIndexes;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropIndexes;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropDefIdx;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropIdxCat;
    END IF;

    -- =========================================================================
    -- STEP 3: Drop unknown indexes (owned by product but not in definition)
    -- =========================================================================
    IF p_DropUnknownIndexes = 1 OR p_DropIndexesRemovedFromProduct = 1 THEN
        -- Crash-safe snapshots (mirrors MissingIndexesAndConstraintsQuench STEP 8): decoupling
        -- removed-from-product from DropUnknownIndexes means this block runs on every IndexOnly
        -- quench (DropIndexesRemovedFromProduct defaults on), so detection + FK-drop read snapshots
        -- rather than live INFORMATION_SCHEMA in set-based DML (the frequent-run segfault trigger, #337).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxOnlyIdx;
        CREATE TEMPORARY TABLE _SchemaSmith_IdxOnlyIdx (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            NonUnique TINYINT DEFAULT 0,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IdxOnlyIdx (TableName, IndexName, NonUnique)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4), s.NON_UNIQUE
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND s.SEQ_IN_INDEX = 1;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexesToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_IndexesToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IsUnique TINYINT DEFAULT 0,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- Create helper temp table to copy index definitions
        -- MySQL cannot reference the same temporary table multiple times in a query
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DefinedIndexes;
        CREATE TEMPORARY TABLE _SchemaSmith_DefinedIndexes (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- Populate with table.index pairs from the definition
        INSERT INTO _SchemaSmith_DefinedIndexes (TableName, IndexName)
        SELECT CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4),
               CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4)
        FROM _SchemaSmith_Indexes i;

        -- AXIS 1 — removed-from-product: indexes OWNED by this product but no longer in the
        -- definition. Gated by p_DropIndexesRemovedFromProduct (+ per-table tightening), NOT by
        -- p_DropUnknownIndexes (Index-B decouple, matching SQL Server / PostgreSQL).
        -- IMPORTANT: Only consider indexes on tables that ARE in the current definition (_SchemaSmith_Tables).
        -- Reads the _SchemaSmith_IdxOnlyIdx snapshot (existence == ei.IndexName IS NOT NULL,
        -- IsUnique == ei.NonUnique = 0) instead of live INFORMATION_SCHEMA.
        IF p_DropIndexesRemovedFromProduct = 1 THEN
            INSERT INTO _SchemaSmith_IndexesToDrop (TableName, IndexName, IsUnique)
            SELECT DISTINCT
                ei.TableName AS TableName,
                ei.IndexName AS IndexName,
                COALESCE(ei.NonUnique = 0, 0) AS IsUnique
            FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_IdxOnlyIdx ei
                ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            LEFT JOIN _SchemaSmith_DefinedIndexes di
                ON SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
              -- Per-table tightening (the env/product gate is the enclosing IF)
              AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
              -- Never drop PRIMARY KEY
              AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != 'PRIMARY' COLLATE utf8mb4_unicode_ci
              -- Not in current definition (LEFT JOIN produces NULL when not found)
              AND di.IndexName IS NULL
              -- Not a renamed index
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_IndexRenames r
                  WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
              )
              -- Verify index actually exists (snapshot bridge)
              AND ei.IndexName IS NOT NULL;

            -- The same product but for the spelling of its name: it may be another product's index, so it is kept and named.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Kept index ', ei.TableName, '.', ei.IndexName, ': it is recorded for product [', po.ProductName, '], not [', p_ProductName,
                                           '], so leaving this package does not drop it. If it is this product''s, drop it by hand.')
            FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_IdxOnlyIdx ei
                ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
              AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
              AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
              AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != 'PRIMARY' COLLATE utf8mb4_unicode_ci
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.TableKey = SchemaSmith_IdentifierKey(ei.TableName) AND i.IndexKey = SchemaSmith_NameKeyCI(ei.IndexName))
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FullTextIndexes ft WHERE ft.TableKey = SchemaSmith_IdentifierKey(ei.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(ei.IndexName))
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_IndexRenames r WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                                 AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName));
        END IF;

        -- AXIS 2 — out-of-band: an index in the catalog on a current-quench table that is NOT in the
        -- definition AND NOT owned by this product. Gated by p_DropUnknownIndexes. Crash-safe: reads
        -- the snapshot + temp/real tables only. INSERT IGNORE dedupes against any removed-from-product
        -- row already queued (shared PK on _SchemaSmith_IndexesToDrop).
        IF p_DropUnknownIndexes = 1 THEN
            INSERT IGNORE INTO _SchemaSmith_IndexesToDrop (TableName, IndexName, IsUnique)
            SELECT CONVERT(ei.TableName USING utf8mb4), CONVERT(ei.IndexName USING utf8mb4), COALESCE(ei.NonUnique = 0, 0)
            FROM _SchemaSmith_IdxOnlyIdx ei
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            WHERE UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != 'PRIMARY' COLLATE utf8mb4_unicode_ci
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_DefinedIndexes di
                  WHERE SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
              )
              AND NOT EXISTS (
                  SELECT 1 FROM SchemaSmith_ProductOwnership po
                  WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                    AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                    AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
                    AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
              )
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_IndexRenames r
                  WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
              );
        END IF;

        -- Cleanup helper temp table
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DefinedIndexes;

        -- A declared FULLTEXT index is in the definition: it is parsed into _SchemaSmith_FullTextIndexes, which the passes
        -- above do not read, so it was dropped as removed from the product and re-created on every deploy (#530).
        DELETE d FROM _SchemaSmith_IndexesToDrop d
          JOIN _SchemaSmith_FullTextIndexes ft
            ON ft.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(d.IndexName);

        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop indexes not declared for this deploy');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`')
            FROM _SchemaSmith_IndexesToDrop;

            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'wouldDrop'
            FROM _SchemaSmith_IndexesToDrop;
        ELSE
            -- An index-only deploy never touches a foreign key. An index one still needs -- on its own table, or a unique
            -- index another table's key references -- cannot be dropped (1553), so it is kept, with its ownership; a later
            -- deploy drops it once no key needs it.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop indexes not declared for this deploy');

            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexDropStmts;
            CALL SchemaSmith_StageOnlineApply();
            CREATE TEMPORARY TABLE _SchemaSmith_IndexDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT,
                                                            TableName VARCHAR(128) COLLATE utf8mb4_bin, AlterStmt TEXT, OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
                ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            INSERT INTO _SchemaSmith_IndexDropStmts (LogMsg, Stmt, AuditName, TableName, AlterStmt)
            SELECT CONCAT('  Drop index not declared for this deploy: ', TableName, '.', IndexName),
                   CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`'),
                   CONCAT(TableName, '.', IndexName), TableName,
                   CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '`')
            FROM _SchemaSmith_IndexesToDrop;
            UPDATE _SchemaSmith_IndexDropStmts s
              JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(s.TableName)
               SET s.OnlineMode = t.OnlineMode;

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexDropStmts) INTO @v_indexdrop_id;
            WHILE @v_indexdrop_id IS NOT NULL DO
                SELECT LogMsg, Stmt, AuditName, TableName, AlterStmt, OnlineMode INTO @ss_log, @exec_sql, @ss_auditname, @ss_tbl, @ss_online_sql_alter, @ss_online_mode
                  FROM _SchemaSmith_IndexDropStmts WHERE RowId = @v_indexdrop_id;
                -- Said once the drop happened: an index the engine keeps for a foreign key gets only its Kept line.
                PREPARE stmt FROM @exec_sql;
                SET @ss_fk_needs_index := 0;
                SET @ss_online_form := NULL;
                BEGIN
                    DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                    IF @ss_online_mode = 'OFF' THEN
                        EXECUTE stmt;
                    ELSE
                        CALL SchemaSmith_ExecuteOnline(@ss_online_sql_alter, @ss_online_mode, 0, 0, p_DatabaseName, @ss_tbl, @ss_online_form);
                    END IF;
                END;
                IF @ss_fk_needs_index = 1 THEN
                    -- A kept index the product owns is a declared removal the deploy did not apply: a warning, as on the other
                    -- engines. One it does not own (the index the engine made for a foreign key) is information.
                    SELECT (SELECT COUNT(*) FROM SchemaSmith_ProductOwnership po
                                            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                                              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                              AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
                                              AND SchemaSmith_OwnedNameMatches(po.ObjectName, @ss_tbl, SUBSTRING(@ss_auditname, CHAR_LENGTH(@ss_tbl) + 2)) = 1) INTO @ss_kept_owned;
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT(IF(@ss_kept_owned > 0, '  WARNING: Kept index ', '  Kept index '), @ss_auditname, ': a foreign key needs it'));
                    DELETE FROM _SchemaSmith_IndexesToDrop
                     WHERE CONCAT(TableName, '.', IndexName) = CONVERT(@ss_auditname USING utf8mb4) COLLATE utf8mb4_bin;
                ELSE
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped', @ss_online_form);
                END IF;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexDropStmts WHERE RowId > @v_indexdrop_id) INTO @v_indexdrop_id;
            END WHILE;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexDropStmts;

            -- Remove dropped indexes from ProductOwnership
            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_IndexesToDrop itd
                ON SchemaSmith_OwnedNameMatches(po.ObjectName, itd.TableName, itd.IndexName) = 1
            WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci;
        END IF;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexesToDrop;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxOnlyIdx;
    END IF;

    -- =========================================================================
    -- STEP 4: Create missing indexes (non-primary)
    -- =========================================================================
    -- Post-drop index-existence snapshot: after STEP 2's modified-index drops and STEP 3's unknown-index
    -- drops, so a just-dropped index is seen as MISSING here and recreated (WhatIf: catalog unchanged).
    CALL SchemaSmith_SnapshotIndexExistence(p_DatabaseName);
    -- A modified index a foreign key needs is still there and is replaced below in one ALTER, so it counts as missing;
    -- under WhatIf no modified index was really dropped, but the real run re-creates each one (3: dropped by a statement of
    -- its own, which the preview has listed already).
    IF p_WhatIf = 1 THEN
        INSERT IGNORE INTO _SchemaSmith_DeferredIndexSwaps (TableName, IndexName, CopyRebuild) SELECT TableName, IndexName, 3 FROM _SchemaSmith_ModifiedIndexes;
    END IF;
    DELETE s FROM _SchemaSmith_IdxExist s
      JOIN _SchemaSmith_DeferredIndexSwaps d ON s.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND s.IndexKey = SchemaSmith_NameKeyCI(d.IndexName);
    IF p_WhatIf = 1 THEN
        DELETE FROM _SchemaSmith_DeferredIndexSwaps WHERE CopyRebuild = 3;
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
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE r.TableKey = i.TableKey
                AND r.NewIndexKey = i.IndexKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IdxExist s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          -- A declared functional index below the floor (see the STEP 0.6 degrade guard above) is
          -- never created -- it is a hard syntax error, not a clause that can be suppressed.
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'wouldCreate'
        FROM _SchemaSmith_Indexes i
        WHERE i.IsPrimaryKey = 0
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_IndexRenames r WHERE r.TableKey = i.TableKey AND r.NewIndexKey = i.IndexKey)
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_IdxExist s WHERE s.TableKey = i.TableKey AND s.IndexKey = i.IndexKey)
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Create index: ', i.TableName, '.', i.IndexName,
            CASE WHEN COALESCE(i.VariantName, '') <> '' THEN CONCAT(' (variant: ', i.VariantName, ')') ELSE '' END)
        FROM _SchemaSmith_Indexes i
        WHERE i.IsPrimaryKey = 0
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE r.TableKey = i.TableKey
                AND r.NewIndexKey = i.IndexKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IdxExist s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1;

        -- One statement per index: a swap's own 1553 is caught and every create is audited.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexCreateStmts;
        CALL SchemaSmith_StageOnlineApply();
        CREATE TEMPORARY TABLE _SchemaSmith_IndexCreateStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, AuditName TEXT, IsSwap TINYINT,
                                                              TableKey VARCHAR(260) COLLATE utf8mb4_bin, OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IndexCreateStmts (Stmt, AuditName, IsSwap, TableKey)
        SELECT IF(d.CopyRebuild = 2, CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName, ' ALTER INDEX ', i.IndexName,
                      CASE WHEN i.IsVisible = 0 THEN SchemaSmith_IndexInvisibleClause() WHEN CAST(SchemaSmith_IndexInvisibleClause() AS BINARY) = CAST(' IGNORED' AS BINARY) THEN ' NOT IGNORED' ELSE ' VISIBLE' END), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', i.TableName, ' ',
                      CASE WHEN d.IndexName IS NOT NULL THEN CONCAT('DROP INDEX ', i.IndexName, ', ') ELSE '' END,
                      'ADD ',
                      CASE WHEN UPPER(i.IndexType) = 'SPATIAL' THEN 'SPATIAL INDEX '
                           WHEN UPPER(i.IndexType) = 'VECTOR' THEN 'VECTOR INDEX '
                           WHEN i.IsUnique = 1 AND i.IsPrimaryKey = 0 THEN 'UNIQUE INDEX '
                           ELSE 'INDEX ' END,
                      i.IndexName,
                      ' (', i.EmitColumns, ')',
                      CASE WHEN UPPER(i.IndexType) = 'HASH' THEN ' USING HASH'
                           WHEN UPPER(i.IndexType) = 'BTREE' AND (SELECT UPPER(et.Engine) FROM _SchemaSmith_Tables et WHERE et.TableName = i.TableName LIMIT 1) = 'MEMORY' THEN ' USING BTREE' /* elsewhere BTREE is the default, and saying it blocks the SPATIAL or long-unique HASH the engine picks */
                           ELSE '' END,
                      CASE WHEN UPPER(i.IndexType) = 'VECTOR' THEN CONCAT(IF(i.VectorM IS NULL, '', CONCAT(' M=', i.VectorM)), IF(i.VectorDistance IS NULL, '', CONCAT(' DISTANCE=', QUOTE(i.VectorDistance), ''))) ELSE '' END,
                      CASE WHEN i.Comment IS NOT NULL AND i.Comment != ''
                           THEN CONCAT(' COMMENT ', QUOTE(i.Comment), '')
                           ELSE '' END,
                      CASE WHEN i.IsVisible = 0 AND SchemaSmith_SupportsInvisibleIndex() = 1 THEN SchemaSmith_IndexInvisibleClause() ELSE '' END,
                      IF(d.CopyRebuild = 1, ', ALGORITHM=COPY', ''))),
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)),
               IF(d.CopyRebuild = 1, 2, d.IndexName IS NOT NULL),
               i.TableKey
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
              SELECT 1 FROM _SchemaSmith_IdxExist s
              WHERE s.TableKey = i.TableKey
                AND s.IndexKey = i.IndexKey
          )
          AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1
        ORDER BY i.TableName, i.IndexName;
        UPDATE _SchemaSmith_IndexCreateStmts s
          JOIN _SchemaSmith_Tables t ON t.TableKey = s.TableKey
           SET s.OnlineMode = t.OnlineMode;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexCreateStmts) INTO @v_indexcreate_id;
        WHILE @v_indexcreate_id IS NOT NULL DO
            SELECT Stmt, AuditName, IsSwap, OnlineMode INTO @exec_sql, @ss_auditname, @ss_swap, @ss_online_mode FROM _SchemaSmith_IndexCreateStmts WHERE RowId = @v_indexcreate_id;
            PREPARE stmt FROM @exec_sql;
            SET @ss_fk_needs_index := 0;
            SET @ss_online_form := NULL;
            BEGIN
                -- Only a swap can raise this: its new definition no longer serves the key. The index is kept as it is,
                -- and a later deploy changes it once the key no longer needs it.
                DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                -- One that names ALGORITHM=COPY (IsSwap 2) is online only as a copy that takes no lock, and under Require is
                -- refused when the engine cannot do that.
                CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 0, IF(@ss_swap = 2, 2, 0), p_DatabaseName, SUBSTRING_INDEX(@ss_auditname, '.', 1), @ss_online_form);
            END;
            IF @ss_fk_needs_index = 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  WARNING: Kept index ', @ss_auditname, ' unchanged: a foreign key needs its current columns'));
            ELSE
                IF @ss_swap >= 1 THEN
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped', @ss_online_form);
                END IF;
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'created', @ss_online_form);
            END IF;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IndexCreateStmts WHERE RowId > @v_indexcreate_id) INTO @v_indexcreate_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexCreateStmts;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredIndexSwaps;
    -- An existing table's declared primary key, added or replaced now that the secondary indexes exist.
    CALL SchemaSmith_ConvergePrimaryKeys(p_DatabaseName, p_WhatIf);

    -- =========================================================================
    -- STEP 5: Update ProductOwnership for managed indexes
    -- =========================================================================
    IF p_WhatIf = 0 THEN
        -- Post-create index-existence snapshot: ownership is written only for indexes that now exist
        -- (STEP 4 created the missing ones), so rebuild the snapshot to the post-create state here.
        CALL SchemaSmith_SnapshotIndexExistence(p_DatabaseName);
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName)
        SELECT p_ProductName, '', p_DatabaseName, 'INDEX',
               CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
        FROM _SchemaSmith_Indexes i
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = i.TableKey
              AND s.IndexKey = i.IndexKey
        )
        -- One recorded for this product under another spelling of its name goes on under this one.
        ON DUPLICATE KEY UPDATE ProductName = IF(SchemaSmith_ProductOwnership.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                                 p_ProductName, SchemaSmith_ProductOwnership.ProductName);
    END IF;

    -- =========================================================================
    -- STEP 6: Handle fulltext indexes
    -- =========================================================================
    -- STEP 3 dropped the ones no longer declared, under the settings every index follows.
    -- Shared with MissingIndexesAndConstraintsQuench, so the full table quench creates them the same way.
    CALL SchemaSmith_CreateMissingFullTextIndexes(p_ProductName, p_DatabaseName, p_WhatIf);

    -- Cleanup temporary tables
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexRenames;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifiedIndexes;

END//

DELIMITER ;
