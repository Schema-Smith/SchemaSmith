-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

-- Index rename detection, modified-index handling and index REMOVAL (DropUnknownIndexes /
-- DropIndexesRemovedFromProduct) ALL live HERE on MySQL/MariaDB, matching SQL Server.
-- MissingIndexesAndConstraintsQuench is add-only where indexes are concerned.
-- Do not infer an engine's capability from which procedure carries a flag: parameter placement is a
-- division of labour between procedures, not a statement about what the engine supports. That inference
-- has been drawn wrong in both directions.
DROP PROCEDURE IF EXISTS SchemaSmith_ModifiedTableQuench//

CREATE PROCEDURE SchemaSmith_ModifiedTableQuench(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropTablesRemovedFromProduct TINYINT,
    IN p_DropColumnsRemovedFromProduct TINYINT,
    IN p_DropCheckConstraintsRemovedFromProduct TINYINT,
    IN p_DropExcludeConstraintsRemovedFromProduct TINYINT,
    IN p_DropStatisticsRemovedFromProduct TINYINT,
    IN p_CaptureWouldDrop TINYINT,
    IN p_DropUnknownIndexes TINYINT,
    IN p_DropIndexesRemovedFromProduct TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- This procedure modifies existing tables to match the JSON definitions.
    -- It reads from the _SchemaSmith_Tables and _SchemaSmith_Columns temp tables.
    --
    -- Execution order:
    -- 0. Ownership validation (error if table owned by another product)
    -- 1. Table renames (when OldName is set and old table exists)
    -- 2. Column renames (when OldName is set and old column exists)
    -- 3. Column modifications (type, nullable, etc.)
    -- 4. Engine changes
    -- 5. Collation changes
    -- 5.5. Comment changes (table-level)
    -- 6. Row format changes
    -- 7. Auto-increment seed changes
    -- 8. ProductOwnership updates
    -- 9. Drop tables removed from product (if enabled)

    -- TABLES and COLUMNS are read through the keyed snapshots in SchemaSmith_CatalogSnapshot. Other catalog views are
    -- read directly: v_DbCi is a case-insensitive utf8mb4 prefilter the catalog can serve without a full scan (and
    -- that never clashes with the catalog's own collation), and the key compare against v_DbKey then decides exactly.
    -- Inside a correlated subquery, compare stored key columns or a built-in expression, never a stored function of
    -- the outer row: once the schema holds a few dozen tables the optimizer's plan for such an EXISTS returned no rows,
    -- and drop-by-absence silently dropped nothing.
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    -- Set by a step that acted without first reading the keys of a table another session's DDL held (no PROCESS).
    DECLARE v_DeferredAction VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    -- With foreign_key_checks on, the engine refuses a column change, column drop or table drop over a key from another
    -- table, and changes nothing (measured on MySQL 5.7 and MariaDB 10.2, 10.6 and 11.4). So those steps act without
    -- waiting for a held table's keys, and only a refusal reads them: a key into a declared table raises the skip, and the
    -- step runs again on a full read.
    DECLARE EXIT HANDLER FOR 1217, 1451, 1553, 1829, 1833
    BEGIN
        IF v_DeferredAction IS NOT NULL THEN
            CALL SchemaSmith_ResolveDeferredSkips(p_DatabaseName, v_DeferredAction);
        END IF;
        RESIGNAL;
    END;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'BEGIN ModifiedTableQuench');

    -- Folded multi-clause ALTER/RENAME statements below can GROUP_CONCAT many clauses for a
    -- wide table; raise the session limit so long clause lists aren't silently truncated.
    SET SESSION group_concat_max_len = 1000000;

    -- The triggers a later script of this deploy creates, filled by the caller. Left empty by any other, so none is known to
    -- come back after a rebuild.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_TriggersCreatedLater (RowId INT AUTO_INCREMENT PRIMARY KEY, Name VARCHAR(256) NOT NULL)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- The tables the product's other templates declare in this database (#753), filled by the caller for each template.
    -- Left empty by any other caller, so it changes nothing for them.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_TablesDeclaredElsewhere (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(256) NOT NULL)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- =========================================================================
    -- Degrade column DEFAULT expressions below MySQL 8.0.13 for EXISTING columns (new columns are
    -- gated in MissingTableAndColumnQuench, which runs earlier in the same deploy). MariaDB has
    -- supported expression defaults since 10.2.1 (MDEV-10134), at/below our 10.2 floor, so this branch
    -- is MySQL-only. Below the threshold an existing plain-default column cannot legally acquire an
    -- expression default -- a hard syntax error, not parsed-and-ignored -- so there is no safe partial
    -- MODIFY: 'fail' aborts naming the column(s); 'warn' (default) skips the column's modification
    -- entirely -- STEP 3 below excludes it via the identical predicate, leaving its current default in
    -- place -- and records a 'downgraded' manifest row per column.
    -- =========================================================================
    IF SchemaSmith_SupportsDefaultExpression() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE t.NewTable = 0 AND c.NewColumn = 0
                     AND c.IsAutoIncrement = 0
                     AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
                     AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%') THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column DEFAULT expression unsupported (requires MySQL 8.0.13): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
            SET @ss_msg = CONCAT('Column DEFAULT expressions require MySQL 8.0.13 (detected ',
                                 SchemaSmith_ServerVersionNum(), '); see the deploy log for the unsupported column(s).');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Skipping column modification (DEFAULT expression requires MySQL 8.0.13 - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (DEFAULT expression, MySQL 8.0.13)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
        END IF;
    END IF;

    -- =========================================================================
    -- Degrade invisible columns below MySQL 8.0.23 / MariaDB 10.3 for EXISTING columns (new columns are
    -- gated in MissingTableAndColumnQuench, which runs earlier in the same deploy). Below the threshold
    -- the INVISIBLE keyword is a hard syntax error, so ColumnScript never emits it there -- the MODIFY
    -- COLUMN emitted below (STEP 3) is still syntactically valid, it just leaves the column visible -- and
    -- STEP 3's predicate ignores the visibility difference so the deploy stays idempotent. This block only
    -- adds the user-facing report: 'fail' aborts naming the column(s); 'warn' (default) records a
    -- 'downgraded' manifest row per column.
    -- =========================================================================
    IF SchemaSmith_SupportsInvisibleColumn() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE t.NewTable = 0 AND c.NewColumn = 0
                     AND c.IsInvisible = 1) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible column requires MySQL 8.0.23 / MariaDB 10.3 (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsInvisible = 1;
            SET @ss_msg = 'Invisible column requires MySQL 8.0.23 / MariaDB 10.3 (UnsupportedFeaturePolicy=fail). See the run log for the full list.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible column stored visible (requires MySQL 8.0.23 / MariaDB 10.3 - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsInvisible = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (invisible, MySQL 8.0.23 / MariaDB 10.3)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.IsInvisible = 1;
        END IF;
    END IF;

    -- =========================================================================
    -- Degrade column SRID restriction below MySQL 8.0.3 for EXISTING columns (new columns are gated in
    -- MissingTableAndColumnQuench, which runs earlier in the same deploy). MariaDB has no equivalent
    -- attribute at any version, so SchemaSmith_SupportsColumnSrid() is 0 there unconditionally -- this
    -- block fires for MariaDB the same way it fires for a genuinely old MySQL. Below the threshold the
    -- SRID keyword is a hard syntax error, so ColumnScript never emits it there -- the MODIFY COLUMN
    -- emitted below (STEP 3) is still syntactically valid, it just leaves the column unrestricted -- and
    -- STEP 3's predicate ignores the SRID difference so the deploy stays idempotent. This block only
    -- adds the user-facing report: 'fail' aborts naming the column(s); 'warn' (default) records a
    -- 'downgraded' manifest row per column.
    -- =========================================================================
    IF SchemaSmith_SupportsColumnSrid() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE t.NewTable = 0 AND c.NewColumn = 0
                     AND c.Srid IS NOT NULL) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column SRID requires MySQL 8.0.3 (MariaDB unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.Srid IS NOT NULL;
            SET @ss_msg = 'Column SRID requires MySQL 8.0.3 (MariaDB unsupported) (UnsupportedFeaturePolicy=fail). See the run log for the full list.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column SRID stored unrestricted (requires MySQL 8.0.3, MariaDB unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.Srid IS NOT NULL;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (SRID, MySQL 8.0.3)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE t.NewTable = 0 AND c.NewColumn = 0
              AND c.Srid IS NOT NULL;
        END IF;
    END IF;

    -- =======================
    -- STEP -0.5: PARTITIONING -- ADOPT AND VERIFY
    -- =======================
    -- Runs BEFORE any DDL, in live and WhatIf alike, because every disagreement it can find describes a
    -- statement that rewrites EVERY ROW of the table. ALTER TABLE ... PARTITION BY is a full table rebuild,
    -- and a state-based diff cannot derive the SPLIT/MERGE intent behind a changed boundary -- it can only
    -- see that two layouts differ -- so a mismatch is reported and refused, never applied.
    --
    -- An UNSET Partitioning means "SchemaSmith does not manage partitioning here" -- it is NOT a
    -- declaration that the table is unpartitioned. A package that never mentions it must keep deploying
    -- against a table a DBA partitioned by hand, which is every package in the wild today. Only a DECLARED
    -- method is compared.
    --
    -- THE EXPRESSION COMPARISON IS NORMALIZED, and the floor is why: MySQL 5.7 returns the text the user
    -- wrote while MySQL 8, MariaDB 10.2 and MariaDB 11.4 all return a rewritten form (year(`dt`)). A
    -- literal compare would refuse a package extracted on 5.7 and deployed on 8 -- a false alarm on an
    -- identical layout. See SchemaSmith_NormalizePartitionExpression.
    --
    -- Offending tables are logged individually first: MySQL caps SIGNAL MESSAGE_TEXT at 128 characters, so
    -- the detail goes to the run log and the signal stays short -- the same shape as the drop-by-absence
    -- guard in STEP 8.
    --
    -- GUARDED so the INFORMATION_SCHEMA.PARTITIONS scan runs ONLY when a declared table actually asks for
    -- partitioning. That scan opens metadata for every table in the schema on MariaDB, and the outer
    -- predicate (t.PartitionMethod IS NOT NULL) would prune the RESULT but not stop the eager catalog read.
    -- Every package in the wild declares no partitioning, so without this guard the feature adds a
    -- whole-schema metadata scan to every deploy for nothing -- real per-deploy load under concurrent runs.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Tables WHERE NewTable = 0 AND PartitionMethod IS NOT NULL) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(),
               CONCAT('  Declared partitioning does not match the deployed table (refused -- repartitioning rewrites every row): ',
                      SchemaSmith_StripBacktickWrapping(t.TableName),
                      ' declares ', t.PartitionMethod, '(', COALESCE(t.PartitionExpression, ''), ')',
                      COALESCE(CONCAT(' SUBPARTITION BY ', t.SubpartitionMethod, '(', COALESCE(t.SubpartitionExpression, ''), ')'), ''),
                      ', deployed ', COALESCE(CONCAT(lp.PARTITION_METHOD, '(', COALESCE(lp.PARTITION_EXPRESSION, ''), ')',
                                                     COALESCE(CONCAT(' SUBPARTITION BY ', lp.SUBPARTITION_METHOD, '(', COALESCE(lp.SUBPARTITION_EXPRESSION, ''), ')'), '')),
                                              'unpartitioned'))
          FROM _SchemaSmith_Tables t
          LEFT JOIN (SELECT p.TABLE_NAME, p.PARTITION_METHOD, p.PARTITION_EXPRESSION, p.SUBPARTITION_METHOD, p.SUBPARTITION_EXPRESSION
                       FROM INFORMATION_SCHEMA.PARTITIONS p
                      WHERE p.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR p.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(p.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(p.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR p.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                        AND p.PARTITION_NAME IS NOT NULL
                        AND p.PARTITION_ORDINAL_POSITION = 1
                        AND COALESCE(p.SUBPARTITION_ORDINAL_POSITION, 1) = 1) lp
            ON SchemaSmith_IdentifierKey(lp.TABLE_NAME) = t.TableKey
         WHERE t.NewTable = 0
           AND t.PartitionMethod IS NOT NULL
           -- SYSTEM_TIME the server could not create was left off the table and reported then; not refused now.
           AND NOT (t.PartitionMethod = 'SYSTEM_TIME'
                    AND SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0)
           AND (lp.PARTITION_METHOD IS NULL
                OR UPPER(lp.PARTITION_METHOD) <> t.PartitionMethod
                -- SYSTEM_TIME has no declared expression (the engine reports its own, over the row-end column).
                OR (t.PartitionMethod <> 'SYSTEM_TIME'
                    AND SchemaSmith_NormalizePartitionExpression(lp.PARTITION_EXPRESSION) <> SchemaSmith_NormalizePartitionExpression(t.PartitionExpression))
                -- Subpartitioning is part of the scheme: changing it rewrites every row, like the method.
                OR COALESCE(UPPER(lp.SUBPARTITION_METHOD), '') <> COALESCE(t.SubpartitionMethod, '')
                OR (t.SubpartitionMethod IS NOT NULL
                    AND SchemaSmith_NormalizePartitionExpression(lp.SUBPARTITION_EXPRESSION) <> SchemaSmith_NormalizePartitionExpression(t.SubpartitionExpression))
                OR (t.SubpartitionCount IS NOT NULL
                    AND (SELECT COUNT(*) FROM INFORMATION_SCHEMA.PARTITIONS sc
                          WHERE sc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR sc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(sc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(sc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR sc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                            AND SchemaSmith_IdentifierKey(sc.TABLE_NAME) = t.TableKey
                            AND sc.PARTITION_ORDINAL_POSITION = 1 AND sc.SUBPARTITION_NAME IS NOT NULL) <> t.SubpartitionCount)
                -- Partition COUNT change (HASH/KEY declare a count, not named partitions): re-partitioning
                -- from N to M buckets rewrites every row, so it is refused like a method/expression change.
                -- Gated on a declared count so RANGE/LIST (named partitions, no declared count) is untouched.
                -- Not SYSTEM_TIME: history partitions are added as the history grows, by the engine or by hand.
                OR (t.PartitionCount IS NOT NULL AND t.PartitionCount > 0 AND t.PartitionMethod <> 'SYSTEM_TIME'
                    AND (SELECT COUNT(DISTINCT pc.PARTITION_NAME) FROM INFORMATION_SCHEMA.PARTITIONS pc
                          WHERE pc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR pc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(pc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(pc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR pc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                            AND SchemaSmith_IdentifierKey(pc.TABLE_NAME) = t.TableKey
                            AND pc.PARTITION_NAME IS NOT NULL) <> t.PartitionCount));

        SET @ss_part_refusals = ROW_COUNT();

        -- ---- the named Partitions array (RANGE/LIST) ------------------------------------------------
        -- The comparison above settles the partitioning SCHEME -- method, expression, and the bucket count
        -- HASH/KEY declare. It says nothing about the ordered boundary list, and that silence was a defect:
        -- adding next year's partition to the package did nothing AND reported nothing, so a team added it
        -- in December, saw exit 0, and started failing INSERTs on 1 January with "Table has no partition
        -- for value 2027". Silence is the one answer that could not be right.
        --
        -- APPENDING ABOVE THE CURRENT MAXIMUM IS THE ONE PARTITIONING CHANGE THAT IS APPLIED. It is the
        -- exception to the refuse-everything posture above because it is the one that does not rewrite
        -- anything: ALTER TABLE ... ADD PARTITION on a new top range creates an empty partition and moves
        -- no existing row. Every other difference -- a removal, a moved boundary, a partition inserted
        -- between two deployed ones -- redistributes or destroys rows, cannot be derived from a state diff
        -- (SPLIT? MERGE? rename?), and takes the refusal path.
        --
        -- THE TEST IS A PREFIX TEST, which is what makes "is this an append?" answerable without guessing
        -- intent: the declared list must agree with the deployed list position-for-position for as far as
        -- the deployed list goes; anything declared beyond that is an append. A removal shortens the
        -- deployed side, a reorder or a mid-list insert breaks the prefix, and a moved boundary breaks it
        -- on the value -- so all three fall out of one comparison rather than three special cases.
        --
        -- Gated on t.PartitionCount IS NULL so HASH/KEY are untouched: they declare a count, carry no
        -- named partitions, and are already handled by the count comparison above.
        --
        -- The declared Ordinal is 0-BASED (ParseTableJson counts from 0) while PARTITION_ORDINAL_POSITION
        -- is 1-based, hence the +1 throughout. Declared table names are backtick-wrapped and catalog names
        -- are not, hence SchemaSmith_StripBacktickWrapping.
        --
        -- PARTITION_DESCRIPTION and the declared Values are compared directly: both MySQL 8.0 and MariaDB
        -- 11.4 report a bare numeric boundary as "100" and the catch-all as "MAXVALUE", which is exactly
        -- what a package writes. Probed on both before relying on it. TRIM guards whitespace and the
        -- MAXVALUE keyword's case is ignored, rather than normalising anything structural -- a comparison that is
        -- clever here would churn the table on every deploy, which is worse than the defect it closes.
        --
        -- A separate work table, rather than subqueries against _SchemaSmith_Partitions in one statement:
        -- MySQL cannot reference the same TEMPORARY table twice in a single statement (error 1137,
        -- "Can't reopen table"), which the declared-vs-deployed comparison would otherwise need.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PartitionVerdict;
        CREATE TEMPORARY TABLE _SchemaSmith_PartitionVerdict (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            DeclaredCount INT NOT NULL,
            DeployedCount INT NOT NULL,
            PrefixMismatch VARCHAR(128) DEFAULT NULL,
            RemovedName VARCHAR(128) DEFAULT NULL,
            DeployedEndsMaxValue TINYINT NOT NULL DEFAULT 0,
            -- A HASH or KEY table that names its partitions: every row's partition depends on how many there are.
            Hashes TINYINT NOT NULL DEFAULT 0,
            IsList TINYINT NOT NULL DEFAULT 0
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT INTO _SchemaSmith_PartitionVerdict (TableName, TableKey, DeclaredCount, DeployedCount, DeployedEndsMaxValue, Hashes, IsList)
        SELECT t.TableName, t.TableKey,
               (SELECT COUNT(*) FROM _SchemaSmith_Partitions dp
                 WHERE SchemaSmith_IdentifierKey(dp.TableName) = SchemaSmith_IdentifierKey(t.TableName)),
               (SELECT COUNT(DISTINCT pc.PARTITION_NAME) FROM INFORMATION_SCHEMA.PARTITIONS pc
                 WHERE pc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR pc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(pc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(pc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR pc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                   AND SchemaSmith_IdentifierKey(pc.TABLE_NAME) = t.TableKey
                   AND pc.PARTITION_NAME IS NOT NULL),
               COALESCE((SELECT MAX(UPPER(TRIM(COALESCE(pm.PARTITION_DESCRIPTION, ''))) = 'MAXVALUE')
                           FROM INFORMATION_SCHEMA.PARTITIONS pm
                          WHERE pm.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR pm.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(pm.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(pm.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR pm.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                            AND SchemaSmith_IdentifierKey(pm.TABLE_NAME) = t.TableKey
                            AND pm.PARTITION_NAME IS NOT NULL), 0),
               t.PartitionMethod IN ('HASH', 'KEY', 'LINEAR HASH', 'LINEAR KEY'),
               t.PartitionMethod LIKE 'LIST%'
          FROM _SchemaSmith_Tables t
         WHERE t.NewTable = 0
           AND t.PartitionMethod IS NOT NULL
           AND t.PartitionCount IS NULL
           AND t.PartitionMethod <> 'SYSTEM_TIME';

        -- The first declared partition that disagrees with the deployed partition in the same position.
        -- MIN over the ordinal picks the EARLIEST disagreement, so the message names the partition a
        -- reader should look at first rather than an arbitrary one.
        UPDATE _SchemaSmith_PartitionVerdict v
           SET v.PrefixMismatch = (
               SELECT dp.PartitionName
                 FROM _SchemaSmith_Partitions dp
                 JOIN INFORMATION_SCHEMA.PARTITIONS lp
                   ON lp.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR lp.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(lp.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(lp.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR lp.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                  AND SchemaSmith_IdentifierKey(lp.TABLE_NAME) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(dp.TableName))
                  AND lp.PARTITION_NAME IS NOT NULL
                  AND lp.PARTITION_ORDINAL_POSITION = dp.Ordinal + 1
                WHERE SchemaSmith_IdentifierKey(dp.TableName) = SchemaSmith_IdentifierKey(v.TableName)
                  -- Values compare exactly (bar the MAXVALUE keyword): a LIST COLUMNS string differing in case or accent routes other rows.
                  AND (SchemaSmith_NameKeyCI(dp.PartitionName) <> SchemaSmith_NameKeyCI(lp.PARTITION_NAME)
                       OR CAST(REPLACE(REPLACE(TRIM(COALESCE(dp.PartitionValues, '')), 'maxvalue', 'MAXVALUE'), 'Maxvalue', 'MAXVALUE') AS BINARY)
                          <> CAST(REPLACE(REPLACE(TRIM(COALESCE(lp.PARTITION_DESCRIPTION, '')), 'maxvalue', 'MAXVALUE'), 'Maxvalue', 'MAXVALUE') AS BINARY))
                ORDER BY dp.Ordinal
                LIMIT 1);

        -- A deployed partition the package no longer names at all. Diagnosed SEPARATELY from the prefix
        -- test and reported AHEAD of it, because removing one from the middle necessarily breaks the
        -- prefix too -- and "pmax is not what is deployed in that position" is a true but unhelpful way to
        -- say "you deleted p1". The reader needs the partition that went missing, not the one that shifted
        -- up to fill the hole.
        UPDATE _SchemaSmith_PartitionVerdict v
           SET v.RemovedName = (
               SELECT lp.PARTITION_NAME
                 FROM INFORMATION_SCHEMA.PARTITIONS lp
                WHERE lp.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR lp.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(lp.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(lp.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR lp.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                  AND SchemaSmith_IdentifierKey(lp.TABLE_NAME) = v.TableKey
                  AND lp.PARTITION_NAME IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Partitions dp
                                   WHERE SchemaSmith_IdentifierKey(dp.TableName) = SchemaSmith_IdentifierKey(v.TableName)
                                     AND CONVERT(dp.PartitionName USING utf8mb4) = CONVERT(lp.PARTITION_NAME USING utf8mb4))
                ORDER BY lp.PARTITION_ORDINAL_POSITION
                LIMIT 1)
         WHERE v.DeclaredCount > 0;

        -- Refuse: a partition dropped from the declaration, a broken prefix (reorder, mid-list insert,
        -- moved boundary), or an append onto a MAXVALUE tail -- nothing sits above MAXVALUE, so that one
        -- is a REORGANIZE and the engine would reject the ADD outright.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(),
               CONCAT('  Declared partitions do not match the deployed table (refused -- ',
                      CASE WHEN v.RemovedName IS NOT NULL
                             THEN CONCAT('partition ', v.RemovedName,
                                         ' is deployed but no longer declared; dropping it would destroy '
                                         'every row in it')
                           WHEN v.PrefixMismatch IS NOT NULL
                             THEN CONCAT('partition ', v.PrefixMismatch,
                                         ' differs from the partition deployed in that position; moving or '
                                         'renaming a boundary redistributes rows')
                           WHEN v.Hashes = 1
                             THEN 'a HASH or KEY table places every row by the number of partitions; adding or '
                                  'removing one rehashes them all'
                           ELSE 'nothing can be added above a MAXVALUE partition; this is a REORGANIZE, '
                                'not an append' END,
                      '): ', SchemaSmith_StripBacktickWrapping(v.TableName),
                      ' declares ', v.DeclaredCount, ' partition(s), deployed has ', v.DeployedCount)
          FROM _SchemaSmith_PartitionVerdict v
         WHERE v.DeclaredCount > 0
           AND (v.RemovedName IS NOT NULL
                OR v.PrefixMismatch IS NOT NULL
                OR (v.DeclaredCount > v.DeployedCount AND v.DeployedEndsMaxValue = 1)
                OR (v.Hashes = 1 AND v.DeclaredCount <> v.DeployedCount));

        SET @ss_part_refusals = @ss_part_refusals + ROW_COUNT();

        IF @ss_part_refusals > 0 THEN
            SET @ss_msg = 'Declared partitioning does not match the deployed table -- see the run log. Repartitioning rewrites every row and is refused.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(),
               CONCAT('  WARNING: partition ', SchemaSmith_StripBacktickWrapping(dp.TableName), '.', dp.PartitionName,
                      ' declares comment ', QUOTE(COALESCE(dp.PartitionComment, '')), ' but has ',
                      QUOTE(COALESCE(lp.PARTITION_COMMENT, '')),
                      ' (reported, not applied -- the engine changes a partition comment only by reorganizing the partition)')
          FROM _SchemaSmith_Partitions dp
          JOIN _SchemaSmith_Tables t ON t.TableName = dp.TableName AND t.NewTable = 0
          JOIN INFORMATION_SCHEMA.PARTITIONS lp
            ON lp.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR lp.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(lp.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(lp.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR lp.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(lp.TABLE_NAME) = t.TableKey
           AND SchemaSmith_NameKeyCI(lp.PARTITION_NAME) = SchemaSmith_NameKeyCI(dp.PartitionName)
           AND COALESCE(lp.SUBPARTITION_ORDINAL_POSITION, 1) = 1
         WHERE CAST(COALESCE(dp.PartitionComment, '') AS BINARY) <> CAST(COALESCE(lp.PARTITION_COMMENT, '') AS BINARY);

        -- ---- apply the appends ----------------------------------------------------------------------
        -- Only reached when every declared table's prefix agrees, so the sole remaining difference is one
        -- or more partitions declared beyond the end of the deployed list. Emitted one ALTER per partition
        -- in ascending order: RANGE boundaries must ascend, and adding them out of order is rejected.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PartitionAdds;
        CREATE TEMPORARY TABLE _SchemaSmith_PartitionAdds (
            RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PartitionName VARCHAR(128) NOT NULL,
            PartitionValues TEXT DEFAULT NULL,
            PartitionComment TEXT DEFAULT NULL,
            IsList TINYINT NOT NULL DEFAULT 0
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT INTO _SchemaSmith_PartitionAdds (TableName, PartitionName, PartitionValues, PartitionComment, IsList)
        SELECT dp.TableName, dp.PartitionName, dp.PartitionValues, dp.PartitionComment, v.IsList
          FROM _SchemaSmith_Partitions dp
          JOIN _SchemaSmith_PartitionVerdict v
            ON SchemaSmith_IdentifierKey(v.TableName) = SchemaSmith_IdentifierKey(dp.TableName)
         WHERE dp.Ordinal + 1 > v.DeployedCount
           AND v.DeployedCount > 0
         ORDER BY dp.TableName, dp.Ordinal;

        IF (SELECT COUNT(*) FROM _SchemaSmith_PartitionAdds) > 0 THEN
            SET @ss_add_done = 0;
            WHILE @ss_add_done = 0 DO
                SELECT RowId, TableName, PartitionName, PartitionValues, PartitionComment, IsList
                  INTO @ss_add_id, @ss_add_table, @ss_add_name, @ss_add_values, @ss_add_comment, @ss_add_list
                  FROM _SchemaSmith_PartitionAdds ORDER BY RowId LIMIT 1;

                IF @ss_add_id IS NULL THEN
                    SET @ss_add_done = 1;
                ELSE
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Adding partition ', @ss_add_name, ' to ',
                                                    SchemaSmith_StripBacktickWrapping(@ss_add_table)));

                    IF p_WhatIf = 0 THEN
                        SET @ss_sql = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`',
                                             SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(@ss_add_table)),
                                             '` ADD PARTITION (PARTITION `', SchemaSmith_EscapeBackticks(@ss_add_name), '`',
                                             CASE WHEN @ss_add_list = 1 THEN CONCAT(' VALUES IN (', @ss_add_values, ')')
                                                  WHEN UPPER(TRIM(COALESCE(@ss_add_values, ''))) = 'MAXVALUE'
                                                  THEN ' VALUES LESS THAN MAXVALUE'
                                                  ELSE CONCAT(' VALUES LESS THAN (', @ss_add_values, ')') END,
                                             CASE WHEN @ss_add_comment IS NOT NULL
                                                  THEN CONCAT(' COMMENT = ', QUOTE(@ss_add_comment)) ELSE '' END, ')');
                        PREPARE ss_add_stmt FROM @ss_sql;
                        EXECUTE ss_add_stmt;
                        DEALLOCATE PREPARE ss_add_stmt;
                    END IF;

                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'partition',
                            CONCAT(SchemaSmith_StripBacktickWrapping(@ss_add_table), '.', @ss_add_name),
                            CASE WHEN p_WhatIf = 1 THEN 'wouldCreate' ELSE 'created' END);

                    DELETE FROM _SchemaSmith_PartitionAdds WHERE RowId = @ss_add_id;
                    SET @ss_add_id = NULL;
                END IF;
            END WHILE;
        END IF;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PartitionAdds;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PartitionVerdict;
    END IF;

    -- =======================
    -- STEP -0.4: TABLESPACE -- REFUSE A MOVE (MySQL only, F2b)
    -- =======================
    -- Placement, exactly like partitioning (STEP -0.5 above), SQL Server FileGroup and PostgreSQL
    -- Tablespace: applied at CREATE only, never migrated by a state diff. ALTER TABLE ... TABLESPACE
    -- relocates the table's whole data file, and a state-based diff cannot tell "meant to move it" apart
    -- from "stale/typo'd package" -- so a mismatch is reported and refused, never applied.
    --
    -- Read through the per-engine SchemaSmith_TableTablespace PROCEDURE (not a function -- see that
    -- script for why: its MySQL body reaches INFORMATION_SCHEMA.INNODB_TABLES/INNODB_TABLESPACES only
    -- through dynamic SQL, which MySQL disallows inside a stored FUNCTION, so it takes its schema/table
    -- and an OUT param instead of returning a value). Being a procedure, it cannot be called inline inside
    -- a SELECT/subquery the way STEP -0.5's partitioning check reads INFORMATION_SCHEMA.PARTITIONS
    -- directly -- so this step CALLs it once per candidate table in a cursor loop rather than a single
    -- set-based comparison.
    --
    -- VERSION() NOT LIKE '%MariaDB%' guards the whole block, matching the CREATE-time emit gate in
    -- MissingTableAndColumnQuench: MariaDB has no general tablespaces, so SchemaSmith_TableTablespace's
    -- MariaDb override always sets its OUT param NULL. Without this guard, a package that carries a
    -- MySQL-authored Tablespace value into a shared/MariaDB deploy (harmless everywhere else -- the emit
    -- gate above already suppresses it) would compare that declared value against an always-NULL deployed
    -- read and FALSE-REFUSE every redeploy on MariaDB, forever, for a property MariaDB can never satisfy.
    --
    -- An UNSET declared Tablespace (NULL/'') means "SchemaSmith does not manage this table's tablespace
    -- placement" -- not a declaration that the table has none -- so only a DECLARED, non-empty value is
    -- compared; matching (or both unset) is a no-op. Guarded by the outer EXISTS so the cursor loop (and
    -- its per-table CALL) only runs at all when some table actually declares a tablespace.
    --
    -- Fires REGARDLESS of p_WhatIf, ahead of the p_WhatIf branch below -- mirroring STEP -0.5 above and
    -- STEP 7.5's DROP SYSTEM VERSIONING refuse further down: there is no safe "preview" of a refusal.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Tables
               WHERE NewTable = 0 AND Tablespace IS NOT NULL AND Tablespace != '' AND VERSION() NOT LIKE '%MariaDB%') THEN
        -- Reset explicitly: this session variable is only ASSIGNED below when a mismatch is found, so on
        -- a pooled connection a stale value from an earlier, unrelated call would otherwise survive a
        -- clean pass and fire a false SIGNAL after the loop.
        SET @ss_tablespace_refuse_table = NULL;

        BEGIN
            DECLARE v_TtsDone INT DEFAULT FALSE;
            DECLARE v_TtsTableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE v_TtsDeclared VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE v_TtsDeployed VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_TablespaceCandidates CURSOR FOR
                SELECT t.TableName, t.Tablespace
                FROM _SchemaSmith_Tables t
                WHERE t.NewTable = 0
                  AND t.Tablespace IS NOT NULL AND t.Tablespace != ''
                  AND VERSION() NOT LIKE '%MariaDB%';

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_TtsDone = TRUE;

            OPEN cur_TablespaceCandidates;

            tablespace_refuse_loop: LOOP
                FETCH cur_TablespaceCandidates INTO v_TtsTableName, v_TtsDeclared;
                IF v_TtsDone THEN
                    LEAVE tablespace_refuse_loop;
                END IF;

                SET v_TtsDeployed = NULL;
                -- A drift helper database's routines read with the caller's rights, and the InnoDB catalog this read uses needs
                -- PROCESS: an attribute that could not be read is never compared, and the target is not reported as matching.
                BEGIN
                    DECLARE EXIT HANDLER FOR 1227
                    BEGIN
                        SET @ss_msg = LEFT(CONCAT('Could not check the tablespace of ', SchemaSmith_StripBacktickWrapping(v_TtsTableName),
                                                  ': neither the InnoDB catalog nor SHOW CREATE TABLE showed it'), 128);
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(),
                            CONCAT('  The tablespace of ', SchemaSmith_StripBacktickWrapping(v_TtsTableName), ' could not be read, so it was not compared: ',
                                   'neither InnoDB''s catalog (PROCESS on the account that installed the helpers; for a drift check in a helper database, on the account running it) nor SHOW CREATE TABLE showed it.'));
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
                    END;
                    CALL SchemaSmith_TableTablespace(p_DatabaseName, SchemaSmith_StripBacktickWrapping(v_TtsTableName), v_TtsDeployed);
                END;

                -- Tablespace names are case-sensitive, so one spelled differently in case is a different tablespace.
                IF CAST(COALESCE(v_TtsDeployed, '') AS BINARY) <> CAST(v_TtsDeclared AS BINARY) THEN
                    -- Log every offending table (not just the one named in the SIGNAL below), same shape
                    -- as the partitioning guard above.
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(),
                        CONCAT('  Declared tablespace does not match the deployed table (refused -- SchemaSmith will not move a table between tablespaces): ',
                               SchemaSmith_StripBacktickWrapping(v_TtsTableName),
                               ' declares ', v_TtsDeclared,
                               ', deployed ', COALESCE(v_TtsDeployed, '(none)')));

                    -- SIGNAL MESSAGE_TEXT is capped at 128 characters (see STEP 7.5 and STEP 8's comments
                    -- on the same limit) -- name only the FIRST offender here, truncated defensively; the
                    -- run log above carries every offender and the full declared/deployed detail.
                    IF @ss_tablespace_refuse_table IS NULL THEN
                        SET @ss_tablespace_refuse_table = LEFT(SchemaSmith_StripBacktickWrapping(v_TtsTableName), 40);
                    END IF;
                END IF;
            END LOOP;

            CLOSE cur_TablespaceCandidates;
        END;

        IF @ss_tablespace_refuse_table IS NOT NULL THEN
            SET @ss_msg = CONCAT('Table ', @ss_tablespace_refuse_table, ': declared tablespace differs from deployed (refused) -- use a migration.');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;

    -- =======================
    -- STEP -0.35: DATA DIRECTORY -- REFUSE A MOVE (both engines, F2c)
    -- =======================
    -- Placement, same posture as STEP -0.4's Tablespace immediately above (and partitioning at STEP -0.5,
    -- SQL Server FileGroup, PostgreSQL Tablespace): applied at CREATE only, never migrated by a state diff.
    -- DATA DIRECTORY names the physical location of the table's data file, and a state-based diff cannot
    -- tell "meant to move it" apart from "stale/typo'd package" -- so a mismatch is reported and refused,
    -- never applied.
    --
    -- Read through the per-engine SchemaSmith_TableDataDirectory PROCEDURE -- same OUT-param shape as
    -- SchemaSmith_TableTablespace and for the same reason on the MySQL side (dynamic SQL cannot live in a
    -- FUNCTION); it cannot be called inline inside a SELECT/subquery, so this step CALLs it once per
    -- candidate table in a cursor loop rather than a single set-based comparison.
    --
    -- UNLIKE STEP -0.4, no VERSION() NOT LIKE '%MariaDB%' guard: DATA DIRECTORY is a real InnoDB clause on
    -- BOTH engines (MariaDB has no general tablespaces at all, but it does support DATA DIRECTORY), and
    -- SchemaSmith_TableDataDirectory has a real MariaDb body -- not an always-NULL override -- so the same
    -- false-refuse trap STEP -0.4's guard exists to avoid does not apply here.
    --
    -- An UNSET declared DataDirectory (NULL/'') means "SchemaSmith does not manage this table's data-file
    -- placement" -- not a declaration that the table has none -- so only a DECLARED, non-empty value is
    -- compared; matching (or both unset) is a no-op. Guarded by the outer EXISTS so the cursor loop (and
    -- its per-table CALL) only runs at all when some table actually declares a directory.
    --
    -- Fires REGARDLESS of p_WhatIf, ahead of the p_WhatIf branch below -- same reasoning as STEP -0.4: there
    -- is no safe "preview" of a refusal, and this pre-check runs before any CREATE/ALTER is attempted, so a
    -- refused redeploy never touches the table.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Tables
               WHERE NewTable = 0 AND DataDirectory IS NOT NULL AND DataDirectory != '') THEN
        -- Reset explicitly: this session variable is only ASSIGNED below when a mismatch is found, so on
        -- a pooled connection a stale value from an earlier, unrelated call would otherwise survive a
        -- clean pass and fire a false SIGNAL after the loop.
        SET @ss_datadirectory_refuse_table = NULL;

        BEGIN
            DECLARE v_TddDone INT DEFAULT FALSE;
            DECLARE v_TddTableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE v_TddDeclared VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE v_TddDeployed VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_DataDirectoryCandidates CURSOR FOR
                SELECT t.TableName, t.DataDirectory
                FROM _SchemaSmith_Tables t
                WHERE t.NewTable = 0
                  AND t.DataDirectory IS NOT NULL AND t.DataDirectory != '';

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_TddDone = TRUE;

            OPEN cur_DataDirectoryCandidates;

            datadirectory_refuse_loop: LOOP
                FETCH cur_DataDirectoryCandidates INTO v_TddTableName, v_TddDeclared;
                IF v_TddDone THEN
                    LEAVE datadirectory_refuse_loop;
                END IF;

                SET v_TddDeployed = NULL;
                -- A drift helper database's routines read with the caller's rights, and the InnoDB catalog this read uses needs
                -- PROCESS: an attribute that could not be read is never compared, and the target is not reported as matching.
                BEGIN
                    DECLARE EXIT HANDLER FOR 1227
                    BEGIN
                        SET @ss_msg = LEFT(CONCAT('Could not check the data directory of ', SchemaSmith_StripBacktickWrapping(v_TddTableName),
                                                  ': neither the InnoDB catalog nor SHOW CREATE TABLE showed it'), 128);
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(),
                            CONCAT('  The data directory of ', SchemaSmith_StripBacktickWrapping(v_TddTableName), ' could not be read, so it was not compared: ',
                                   'neither InnoDB''s catalog (PROCESS on the account that installed the helpers; for a drift check in a helper database, on the account running it) nor SHOW CREATE TABLE showed it.'));
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
                    END;
                    CALL SchemaSmith_TableDataDirectory(p_DatabaseName, SchemaSmith_StripBacktickWrapping(v_TddTableName), v_TddDeployed);
                END;

                IF COALESCE(v_TddDeployed, '') <> v_TddDeclared THEN
                    -- Log every offending table (not just the one named in the SIGNAL below), same shape
                    -- as the tablespace guard above.
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(),
                        CONCAT('  Declared data directory does not match the deployed table (refused -- SchemaSmith will not move a table between data directories): ',
                               SchemaSmith_StripBacktickWrapping(v_TddTableName),
                               ' declares ', v_TddDeclared,
                               ', deployed ', COALESCE(v_TddDeployed, '(none)')));

                    -- SIGNAL MESSAGE_TEXT is capped at 128 characters (see STEP -0.4, STEP 7.5 and STEP 8's
                    -- comments on the same limit) -- name only the FIRST offender here, truncated
                    -- defensively; the run log above carries every offender and the full declared/deployed
                    -- detail.
                    IF @ss_datadirectory_refuse_table IS NULL THEN
                        SET @ss_datadirectory_refuse_table = LEFT(SchemaSmith_StripBacktickWrapping(v_TddTableName), 40);
                    END IF;
                END IF;
            END LOOP;

            CLOSE cur_DataDirectoryCandidates;
        END;

        IF @ss_datadirectory_refuse_table IS NOT NULL THEN
            SET @ss_msg = CONCAT('Table ', @ss_datadirectory_refuse_table, ': declared data directory differs from deployed (refused) -- use a migration.');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;

    -- Existing-table snapshot: the "does table X exist" checks below (ownership reconcile, ownership
    -- write, the STEP 8 drop-candidate builds, the PreventDrop report) each read INFORMATION_SCHEMA.TABLES
    -- per owned/declared table. INFORMATION_SCHEMA is not a stored table on MySQL/MariaDB, so those per-row
    -- reads re-materialise the server-wide table list every time (cost = tables-processed x tables-on-instance).
    -- Snapshot the schema's table names ONCE here and check against it. Table existence is stable from proc
    -- start through STEP 7 (renames already ran upstream in MissingTableAndColumnQuench; STEPs 3-7 only ALTER,
    -- never create/drop), so this pre-STEP-8 snapshot is what every check before STEP 8 reads. STEP 9's prune
    -- needs the POST-drop state, so the snapshot is REBUILT there. In WhatIf nothing is dropped, so it stays
    -- accurate. _SchemaSmith_ExistingTablesN is a copy: STEP 1's rename reconcile references the snapshot twice
    -- in one statement (new-name EXISTS + old-name NOT EXISTS), which MySQL/MariaDB forbid for a TEMPORARY
    -- table (ER_CANT_REOPEN_TABLE 1137); the second reference reads the copy.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingTables;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingTables (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- No TABLE_TYPE filter: the original per-row checks read INFORMATION_SCHEMA.TABLES unfiltered (which
    -- includes views), so the snapshot must too, to stay behaviour-identical.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT IGNORE INTO _SchemaSmith_ExistingTables (TableKey)
    SELECT TableKey FROM _SchemaSmith_CatTables;

    -- Drop by absence counts only what is still a table: an owned table replaced by a same-named view keeps its
    -- ownership row, and treating the view as the table failed every deploy dropping it.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingBaseTables;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingBaseTables (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_ExistingBaseTables (TableKey)
    SELECT TableKey FROM _SchemaSmith_CatTables WHERE TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED');

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingTablesN;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingTablesN (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_ExistingTablesN (TableKey) SELECT TableKey FROM _SchemaSmith_ExistingTables;

    -- =======================
    -- STEP 1: RECONCILE OWNERSHIP FOR RENAMED TABLES
    -- =======================
    -- The physical table + column renames now run in MissingTableAndColumnQuench, BEFORE the
    -- add-columns step, so a carried or newly-added column targets the post-rename table name
    -- (parity with SQL Server / PostgreSQL, which rename before adding columns). Only the
    -- ProductOwnership reconciliation of a rename made outside the deploy stays here: rewrite the
    -- owner row old->new where the new name is now present in the catalog and the old name gone (a
    -- rename the deploy makes moves its rows with it). Read-only in WhatIf (nothing was renamed).
    -- Note: BINARY comparisons avoid collation clashes between INFORMATION_SCHEMA (utf8mb3),
    -- SchemaSmith functions (utf8mb4_unicode_ci), and connection params (utf8mb4_0900_ai_ci).
    IF p_WhatIf = 0 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenames;
        CREATE TEMPORARY TABLE _SchemaSmith_TableRenames (
            OldTableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            NewTableName VARCHAR(128) NOT NULL,
            PRIMARY KEY (OldTableName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- Post-rename predicate: the new name now exists and the old name is gone (the rename in
        -- MissingTableAndColumnQuench succeeded), so the owner row still keyed on the old name needs
        -- to move to the new name.
        INSERT INTO _SchemaSmith_TableRenames (OldTableName, NewTableName)
        SELECT
            SchemaSmith_StripBacktickWrapping(t.OldName),
            SchemaSmith_StripBacktickWrapping(t.TableName)
        FROM _SchemaSmith_Tables t
        WHERE t.OldName IS NOT NULL
          AND t.NewTable = 0
          AND EXISTS (
              SELECT 1 FROM _SchemaSmith_ExistingTables ist
              WHERE ist.TableKey = t.TableKey
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_ExistingTablesN ist
              WHERE ist.TableKey = t.OldNameKey
          );

        -- Update ProductOwnership for the renamed tables (set-based join, one UPDATE for all pairs).
        UPDATE SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_TableRenames r
            ON SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(r.OldTableName)
        SET po.ObjectName = r.NewTableName
        WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'TABLE' COLLATE utf8mb4_unicode_ci;

        -- Index, foreign-key and check ownership rows are keyed 'tablename.objectname'. The TABLE update above only
        -- moved TABLE rows, so theirs still carry the OLD table prefix after the rename, and the rename and drop passes,
        -- which key on the NEW name, would miss them: an index left behind as a silent duplicate, a foreign key removed
        -- from the package left in place. Rewrite the prefix old->new so those passes find them.
        UPDATE SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_TableRenames r
            ON SUBSTRING(po.ObjectName, CHAR_LENGTH(r.OldTableName) + 1, 1) = '.'
           AND SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(r.OldTableName))) = SchemaSmith_IdentifierKey(r.OldTableName)
        SET po.ObjectName = CONCAT(r.NewTableName, SUBSTRING(po.ObjectName FROM CHAR_LENGTH(r.OldTableName) + 1))
        WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType COLLATE utf8mb4_unicode_ci IN ('INDEX', 'FOREIGN KEY', 'CHECK CONSTRAINT');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenames;
    END IF;

    -- =======================
    -- STEP 2: COLUMN RENAMES — moved to MissingTableAndColumnQuench
    -- =======================
    -- Declarative column renames now run there (before add-columns), alongside the table rename, so
    -- a renamed column is in place before the add-columns pass and a table+column rename in one
    -- deploy works. Nothing to do here.

    -- H3: the destructive-change gate, before the rebuilds below and before STEP 2.9's first DDL, so a refusal leaves every
    -- table as it was.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Check destructive changes');
    CALL SchemaSmith_DestructiveChangeGate(p_ProductName, p_DatabaseName, p_WhatIf, p_DropTablesRemovedFromProduct, p_DropColumnsRemovedFromProduct);

    -- A key on a column whose type or collation changes comes off at STEP 2.9 and goes back in the foreign-key step, and DDL
    -- is not transactional: a change the rows then refuse (a unique key the new type or collation makes duplicate), or a
    -- key they no longer satisfy (a row with no match under the new collation, or two sides left with different
    -- collations), left the table without the key. Each is found here, before any table is changed, and refuses the run;
    -- a preview warns. Rows written after this read can still refuse the change.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Check keys on changing columns');
    -- Before the rebuilds, so every table's live columns are read (the quench snapshot needs the rebuild election).
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkColNew;
    CREATE TEMPORARY TABLE _SchemaSmith_FkColNew (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        Changing TINYINT NOT NULL DEFAULT 0,
        NewColl VARCHAR(64) COLLATE utf8mb4_bin DEFAULT NULL,
        NewCs VARCHAR(64) COLLATE utf8mb4_bin DEFAULT NULL,
        -- The column's value under its declared definition; CHAR(1) stands for the table alias.
        NewExpr TEXT COLLATE utf8mb4_bin,
        TableName VARCHAR(128) COLLATE utf8mb4_bin,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin,
        -- Turns NOT NULL here; and, when the declared type or character set can refuse a stored value, the definition to
        -- try each value in.
        NotNullNew TINYINT NOT NULL DEFAULT 0,
        FitType TEXT COLLATE utf8mb4_bin,
        PRIMARY KEY (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- The routines run under the sql_mode they were created with, and the column change under it too: only a strict one
    -- refuses a value that does not fit, or a NULL in a column turning NOT NULL. Without one they are converted, which
    -- the destructive-change gate above reports.
    SET @ss_fkc_strict := IF(@@SESSION.sql_mode LIKE '%STRICT_TRANS_TABLES%' OR @@SESSION.sql_mode LIKE '%STRICT_ALL_TABLES%', 1, 0);
    INSERT INTO _SchemaSmith_FkColNew (TableKey, ColumnKey, Changing, NewColl, NewCs, NewExpr, TableName, ColumnName, NotNullNew, FitType)
    SELECT x.TableKey, x.ColumnKey, x.Changing, x.NewColl, coll.CHARACTER_SET_NAME,
           IF(x.NewColl IS NOT NULL AND coll.CHARACTER_SET_NAME IS NOT NULL,
              CONCAT('CONVERT(', x.Typed, ' USING ', coll.CHARACTER_SET_NAME, ') COLLATE ', x.NewColl), x.Typed),
           x.TableName, x.ColumnName, @ss_fkc_strict = 1 AND x.NotNullNew = 1,
           IF(@ss_fkc_strict = 1 AND (x.TypeRisk = 1 OR x.CharsetChange = 1),
              CONCAT(x.DeclaredType, IF(x.NewColl IS NOT NULL AND coll.CHARACTER_SET_NAME IS NOT NULL,
                                        CONCAT(' CHARACTER SET ', coll.CHARACTER_SET_NAME, ' COLLATE ', x.NewColl), '')),
              NULL)
      FROM (SELECT c.TableKey, c.ColumnKey, isc.TABLE_NAME AS TableName, isc.COLUMN_NAME AS ColumnName, TRIM(c.DataType) AS DeclaredType,
                   c.IsNullable = 0 AND isc.IS_NULLABLE = 'YES' AS NotNullNew,
                   SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                       AND SchemaSmith_ColumnChangeLoss(isc.COLUMN_TYPE, c.CompareDataType, 1) <> 0 AS TypeRisk,
                   c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                       AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                           != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY)
                   OR (c.Collation IS NOT NULL AND isc.CHARACTER_SET_NAME IS NOT NULL
                       AND CAST(LOWER(SUBSTRING_INDEX(TRIM(c.Collation), '_', 1)) AS BINARY)
                           != CAST(LOWER(SUBSTRING_INDEX(isc.COLLATION_NAME, '_', 1)) AS BINARY)) AS CharsetChange,
                   ((c.Collation IS NOT NULL AND isc.COLLATION_NAME != c.Collation)
                    OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                        AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                            != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
                    OR SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1) AS Changing,
                   -- A character column keeps its collation unless one, or another character set, is declared.
                   IF(LOWER(TRIM(c.DataType)) REGEXP '^(var)?char|^(tiny|medium|long)?text|^enum|^set',
                      COALESCE(c.Collation,
                               IF(c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != ''
                                  AND CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY)
                                      != CAST(IF(LOWER(TRIM(COALESCE(isc.CHARACTER_SET_NAME, ''))) = 'utf8', 'utf8mb3', LOWER(TRIM(COALESCE(isc.CHARACTER_SET_NAME, '')))) AS BINARY),
                                  (SELECT cs.DEFAULT_COLLATE_NAME FROM INFORMATION_SCHEMA.CHARACTER_SETS cs
                                    WHERE cs.CHARACTER_SET_NAME = IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet)))),
                                  isc.COLLATION_NAME)),
                      NULL) AS NewColl,
                   -- Only a type that can make two stored values equal is cast: a narrower DECIMAL rounds, a coarser time
                   -- truncates. A value another type refuses is found by the conversion test below.
                   CASE WHEN SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 0
                        THEN CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '`')
                        WHEN LOWER(TRIM(c.DataType)) REGEXP '^(decimal|numeric|dec|fixed)' AND LOCATE('(', c.DataType) > 0
                        THEN CONCAT('CAST(', CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '` AS DECIMAL',
                                    REPLACE(SUBSTRING_INDEX(SUBSTRING(TRIM(c.DataType), LOCATE('(', TRIM(c.DataType))), ')', 1), ' ', ''), '))')
                        WHEN LOWER(TRIM(c.DataType)) REGEXP '^(datetime|timestamp)'
                        THEN CONCAT('CAST(', CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '` AS DATETIME',
                                    IF(LOCATE('(', c.DataType) > 0, REPLACE(SUBSTRING_INDEX(SUBSTRING(TRIM(c.DataType), LOCATE('(', TRIM(c.DataType))), ')', 1), ' ', ''), ''),
                                    IF(LOCATE('(', c.DataType) > 0, ')', ''), ')')
                        WHEN LOWER(TRIM(c.DataType)) REGEXP '^time'
                        THEN CONCAT('CAST(', CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '` AS TIME',
                                    IF(LOCATE('(', c.DataType) > 0, REPLACE(SUBSTRING_INDEX(SUBSTRING(TRIM(c.DataType), LOCATE('(', TRIM(c.DataType))), ')', 1), ' ', ''), ''),
                                    IF(LOCATE('(', c.DataType) > 0, ')', ''), ')')
                        WHEN LOWER(TRIM(c.DataType)) REGEXP '^date'
                        THEN CONCAT('CAST(', CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '` AS DATE)')
                        ELSE CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(isc.COLUMN_NAME), '`') END AS Typed
              FROM _SchemaSmith_Columns c
              JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
             WHERE c.NewColumn = 0 AND COALESCE(c.GeneratedExpression, '') = '') x
      LEFT JOIN INFORMATION_SCHEMA.COLLATIONS coll ON coll.COLLATION_NAME = x.NewColl;
    SET @ss_fkc_refused := 0;
    IF EXISTS (SELECT 1 FROM _SchemaSmith_FkColNew WHERE Changing = 1) THEN
    -- A temporary table is opened once per statement, so the referenced side reads a copy.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkColNewRef;
    CREATE TEMPORARY TABLE _SchemaSmith_FkColNewRef (PRIMARY KEY (TableKey, ColumnKey)) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
        SELECT * FROM _SchemaSmith_FkColNew;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangePairs;
    CREATE TEMPORARY TABLE _SchemaSmith_FkChangePairs (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        Ord INT NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        RefSchema VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        RefTable VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        RefColumn VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ChildExpr TEXT COLLATE utf8mb4_bin,
        ParentExpr TEXT COLLATE utf8mb4_bin,
        ChildColl VARCHAR(64) COLLATE utf8mb4_bin,
        ChildCs VARCHAR(64) COLLATE utf8mb4_bin,
        ParentColl VARCHAR(64) COLLATE utf8mb4_bin,
        Changing TINYINT NOT NULL DEFAULT 0
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FkChangePairs (TableName, ConstraintName, Ord, ColumnName, RefSchema, RefTable, RefColumn,
                                            ChildExpr, ParentExpr, ChildColl, ChildCs, ParentColl, Changing)
    SELECT kcu.TABLE_NAME, kcu.CONSTRAINT_NAME, kcu.ORDINAL_POSITION, kcu.COLUMN_NAME,
           kcu.REFERENCED_TABLE_SCHEMA, kcu.REFERENCED_TABLE_NAME, kcu.REFERENCED_COLUMN_NAME,
           COALESCE(cn.NewExpr, CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(kcu.COLUMN_NAME), '`')),
           COALESCE(pn.NewExpr, CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(kcu.REFERENCED_COLUMN_NAME), '`')),
           cn.NewColl, cn.NewCs, pn.NewColl,
           COALESCE(cn.Changing, 0) = 1 OR COALESCE(pn.Changing, 0) = 1
      FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
      LEFT JOIN _SchemaSmith_FkColNew cn
             ON cn.TableKey = SchemaSmith_IdentifierKey(kcu.TABLE_NAME) AND cn.ColumnKey = SchemaSmith_NameKeyCI(kcu.COLUMN_NAME)
      LEFT JOIN _SchemaSmith_FkColNewRef pn
             ON kcu.REFERENCED_TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_SCHEMA) = v_DbKey
            AND pn.TableKey = SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) AND pn.ColumnKey = SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME)
     WHERE kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND kcu.REFERENCED_TABLE_NAME IS NOT NULL;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeKeys;
    CREATE TEMPORARY TABLE _SchemaSmith_FkChangeKeys (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ConstraintName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_FkChangeKeys (TableName, ConstraintName)
    SELECT TableName, ConstraintName FROM _SchemaSmith_FkChangePairs WHERE Changing = 1;
    -- The tables those keys join: a change one of them refuses fails after the key came off.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeTables;
    CREATE TEMPORARY TABLE _SchemaSmith_FkChangeTables (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_FkChangeTables (TableName)
    SELECT p.TableName FROM _SchemaSmith_FkChangePairs p JOIN _SchemaSmith_FkChangeKeys k ON k.TableName = p.TableName AND k.ConstraintName = p.ConstraintName;
    INSERT IGNORE INTO _SchemaSmith_FkChangeTables (TableName)
    SELECT p.RefTable FROM _SchemaSmith_FkChangePairs p JOIN _SchemaSmith_FkChangeKeys k ON k.TableName = p.TableName AND k.ConstraintName = p.ConstraintName
     WHERE SchemaSmith_IdentifierKey(p.RefSchema) = v_DbKey;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_FkChangeChecks (RowId INT AUTO_INCREMENT PRIMARY KEY, Kind VARCHAR(12), Label TEXT, Detail TEXT, Stmt TEXT, CountStmt TEXT)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    -- Rows with no matching row once both sides are as declared, compared under the referencing column's collation.
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Stmt)
    SELECT 'orphans', CONCAT('foreign key `', p.TableName, '`.`', p.ConstraintName, '`'),
           CONCAT('SELECT COUNT(*) INTO @ss_fkc_count FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`', SchemaSmith_EscapeBackticks(p.TableName), '` c WHERE ',
                  GROUP_CONCAT(CONCAT('c.`', SchemaSmith_EscapeBackticks(p.ColumnName), '` IS NOT NULL') ORDER BY p.Ord SEPARATOR ' AND '),
                  ' AND NOT EXISTS (SELECT 1 FROM `', SchemaSmith_EscapeBackticks(MAX(p.RefSchema)), '`.`', SchemaSmith_EscapeBackticks(MAX(p.RefTable)), '` p WHERE ',
                  GROUP_CONCAT(CONCAT(REPLACE(p.ChildExpr, CHAR(1), 'c'), ' = ',
                                      IF(p.ChildColl IS NOT NULL AND p.ChildCs IS NOT NULL,
                                         CONCAT('CONVERT(', REPLACE(p.ParentExpr, CHAR(1), 'p'), ' USING ', p.ChildCs, ') COLLATE ', p.ChildColl),
                                         REPLACE(p.ParentExpr, CHAR(1), 'p')))
                               ORDER BY p.Ord SEPARATOR ' AND '), ')')
      FROM _SchemaSmith_FkChangePairs p
      JOIN _SchemaSmith_FkChangeKeys k ON k.TableName = p.TableName AND k.ConstraintName = p.ConstraintName
     GROUP BY p.TableName, p.ConstraintName;
    -- Two sides left with different collations: the engine refuses the key whatever the rows (3780).
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Detail, Stmt)
    SELECT 'collation', CONCAT('foreign key `', p.TableName, '`.`', p.ConstraintName, '`'),
           CONCAT('`', p.TableName, '`.`', p.ColumnName, '` would be ', p.ChildColl, ' and `', p.RefTable, '`.`', p.RefColumn, '` ', p.ParentColl),
           'SET @ss_fkc_count := 1'
      FROM _SchemaSmith_FkChangePairs p
      JOIN _SchemaSmith_FkChangeKeys k ON k.TableName = p.TableName AND k.ConstraintName = p.ConstraintName
     WHERE p.ChildColl IS NOT NULL AND p.ParentColl IS NOT NULL AND CAST(p.ChildColl AS BINARY) <> CAST(p.ParentColl AS BINARY);
    -- Rows a unique key on those tables would hold twice once its columns are as declared: the column change fails.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_FkChangeTables) THEN
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeUniques;
    CREATE TEMPORARY TABLE _SchemaSmith_FkChangeUniques (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci AS
    SELECT CONVERT(s.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_bin AS TableName, CONVERT(s.INDEX_NAME USING utf8mb4) COLLATE utf8mb4_bin AS IndexName,
           s.SEQ_IN_INDEX AS Seq, CONVERT(s.COLUMN_NAME USING utf8mb4) COLLATE utf8mb4_bin AS ColumnName, s.SUB_PART AS SubPart
      FROM INFORMATION_SCHEMA.STATISTICS s
      JOIN _SchemaSmith_FkChangeTables t ON CAST(t.TableName AS BINARY) = CAST(CONVERT(s.TABLE_NAME USING utf8mb4) AS BINARY)
     WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND s.NON_UNIQUE = 0;
    -- A key on a generated column takes the change too: its value is worked out from the columns as declared. One that
    -- reads another generated column is left to the engine.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenNew;
    CREATE TEMPORARY TABLE _SchemaSmith_FkGenNew (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        NewExpr TEXT COLLATE utf8mb4_bin,
        PRIMARY KEY (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FkGenNew (TableKey, ColumnKey, NewExpr)
    SELECT c.TableKey, c.ColumnKey,
           IF(LOWER(TRIM(c.DataType)) REGEXP '^(decimal|numeric|dec|fixed)' AND LOCATE('(', c.DataType) > 0,
              CONCAT('CAST((', c.GeneratedExpression, ') AS DECIMAL', REPLACE(SUBSTRING_INDEX(SUBSTRING(TRIM(c.DataType), LOCATE('(', TRIM(c.DataType))), ')', 1), ' ', ''), '))'),
              CONCAT('(', c.GeneratedExpression, ')'))
      FROM _SchemaSmith_Columns c
     WHERE c.NewColumn = 0 AND COALESCE(c.GeneratedExpression, '') <> '';
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenRef;
    CREATE TEMPORARY TABLE _SchemaSmith_FkGenRef (PRIMARY KEY (TableKey, ColumnKey)) ENGINE=InnoDB ROW_FORMAT=DYNAMIC
        SELECT TableKey, ColumnKey FROM _SchemaSmith_FkGenNew;
    -- No join in the UPDATE: see SchemaSmith_KeepCutIndexes.
    UPDATE _SchemaSmith_FkGenNew g
       SET g.NewExpr = NULL
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_FkGenRef r
                    WHERE r.TableKey = g.TableKey AND r.ColumnKey <> g.ColumnKey
                      AND LOCATE(LOWER(r.ColumnKey), LOWER(g.NewExpr)) > 0);
    -- Each table's stored columns as declared, for the generated expressions to read.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenSource;
    CREATE TEMPORARY TABLE _SchemaSmith_FkGenSource (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        Cols LONGTEXT COLLATE utf8mb4_bin
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FkGenSource (TableKey, Cols)
    SELECT n.TableKey, GROUP_CONCAT(CONCAT(REPLACE(n.NewExpr, CHAR(1), 's'), ' AS `', SchemaSmith_EscapeBackticks(n.ColumnName), '`') SEPARATOR ', ')
      FROM _SchemaSmith_FkColNew n
     GROUP BY n.TableKey
    HAVING MAX(n.Changing) = 1;
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Stmt)
    SELECT 'unique', CONCAT('unique index `', u.TableName, '`.`', u.IndexName, '`'),
           CONCAT('SELECT COALESCE(SUM(n), 0) INTO @ss_fkc_count FROM (SELECT COUNT(*) AS n FROM (SELECT ',
                  GROUP_CONCAT(CONCAT(IF(u.SubPart IS NULL, '', 'LEFT('), COALESCE(g.NewExpr, CONCAT('a.`', SchemaSmith_EscapeBackticks(u.ColumnName), '`')),
                                      IF(u.SubPart IS NULL, '', CONCAT(', ', u.SubPart, ')')), ' AS k', u.Seq) ORDER BY u.Seq SEPARATOR ', '),
                  ' FROM (SELECT ', MAX(src.Cols), ' FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`',
                  SchemaSmith_EscapeBackticks(u.TableName), '` s) a) b WHERE ',
                  GROUP_CONCAT(CONCAT('k', u.Seq, ' IS NOT NULL') ORDER BY u.Seq SEPARATOR ' AND '),
                  ' GROUP BY ', GROUP_CONCAT(CONCAT('k', u.Seq) ORDER BY u.Seq SEPARATOR ', '), ' HAVING COUNT(*) > 1) x')
      FROM _SchemaSmith_FkChangeUniques u
      JOIN _SchemaSmith_FkGenSource src ON src.TableKey = SchemaSmith_IdentifierKey(u.TableName)
      LEFT JOIN _SchemaSmith_FkGenNew g ON g.TableKey = SchemaSmith_IdentifierKey(u.TableName) AND g.ColumnKey = SchemaSmith_NameKeyCI(u.ColumnName)
      LEFT JOIN _SchemaSmith_FkColNew n ON n.TableKey = SchemaSmith_IdentifierKey(u.TableName) AND n.ColumnKey = SchemaSmith_NameKeyCI(u.ColumnName)
     GROUP BY u.TableName, u.IndexName
    -- Every part is a stored column or a generated one that can be worked out, and at least one is generated.
    HAVING COUNT(g.NewExpr) > 0 AND COUNT(COALESCE(g.NewExpr, n.NewExpr)) = COUNT(*);
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Stmt)
    SELECT 'unique', CONCAT('unique index `', u.TableName, '`.`', u.IndexName, '`'),
           CONCAT('SELECT COALESCE(SUM(n), 0) INTO @ss_fkc_count FROM (SELECT COUNT(*) AS n FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`',
                  SchemaSmith_EscapeBackticks(u.TableName), '` a WHERE ',
                  GROUP_CONCAT(CONCAT('a.`', SchemaSmith_EscapeBackticks(u.ColumnName), '` IS NOT NULL') ORDER BY u.Seq SEPARATOR ' AND '),
                  ' GROUP BY ',
                  GROUP_CONCAT(IF(u.SubPart IS NULL, REPLACE(COALESCE(n.NewExpr, CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(u.ColumnName), '`')), CHAR(1), 'a'),
                                  CONCAT('LEFT(', REPLACE(COALESCE(n.NewExpr, CONCAT(CHAR(1), '.`', SchemaSmith_EscapeBackticks(u.ColumnName), '`')), CHAR(1), 'a'), ', ', u.SubPart, ')'))
                               ORDER BY u.Seq SEPARATOR ', '),
                  ' HAVING COUNT(*) > 1) x')
      FROM _SchemaSmith_FkChangeUniques u
      LEFT JOIN _SchemaSmith_FkColNew n ON n.TableKey = SchemaSmith_IdentifierKey(u.TableName) AND n.ColumnKey = SchemaSmith_NameKeyCI(u.ColumnName)
      LEFT JOIN _SchemaSmith_FkGenRef g ON g.TableKey = SchemaSmith_IdentifierKey(u.TableName) AND g.ColumnKey = SchemaSmith_NameKeyCI(u.ColumnName)
     GROUP BY u.TableName, u.IndexName
    -- An expression part (no column) is left to the engine; a key with no changing column cannot newly refuse a row.
    HAVING COUNT(u.ColumnName) = COUNT(*) AND MAX(COALESCE(n.Changing, 0)) = 1 AND COUNT(g.ColumnKey) = 0;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeUniques;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenNew;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenRef;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkGenSource;
    -- A column on those tables that turns NOT NULL over a NULL, or whose declared type or character set refuses a stored
    -- value, fails the change the same way. Each value is tried in a scratch column of the declared definition, so the
    -- engine's own conversion decides.
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Stmt)
    SELECT 'nulls', CONCAT('column `', n.TableName, '`.`', n.ColumnName, '`'),
           CONCAT('SELECT COUNT(*) INTO @ss_fkc_count FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`',
                  SchemaSmith_EscapeBackticks(n.TableName), '` WHERE `', SchemaSmith_EscapeBackticks(n.ColumnName), '` IS NULL')
      FROM _SchemaSmith_FkColNew n
      JOIN _SchemaSmith_FkChangeTables t ON SchemaSmith_IdentifierKey(t.TableName) = n.TableKey
     WHERE n.NotNullNew = 1;
    INSERT INTO _SchemaSmith_FkChangeChecks (Kind, Label, Detail, Stmt, CountStmt)
    SELECT 'fit', CONCAT('column `', n.TableName, '`.`', n.ColumnName, '`'), n.FitType,
           CONCAT('INSERT INTO _SchemaSmith_FkFit (v) SELECT `', SchemaSmith_EscapeBackticks(n.ColumnName), '` FROM `',
                  SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`', SchemaSmith_EscapeBackticks(n.TableName),
                  '` WHERE `', SchemaSmith_EscapeBackticks(n.ColumnName), '` IS NOT NULL'),
           CONCAT('SELECT COUNT(*) INTO @ss_fkc_want FROM `',
                  SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_bin, '`.`', SchemaSmith_EscapeBackticks(n.TableName),
                  '` WHERE `', SchemaSmith_EscapeBackticks(n.ColumnName), '` IS NOT NULL')
      FROM _SchemaSmith_FkColNew n
      JOIN _SchemaSmith_FkChangeTables t ON SchemaSmith_IdentifierKey(t.TableName) = n.TableKey
     WHERE n.FitType IS NOT NULL;
    END IF;

    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FkChangeChecks) INTO @ss_fkc_id;
    WHILE @ss_fkc_id IS NOT NULL DO
        SELECT Kind, Label, Detail, Stmt, CountStmt INTO @ss_fkc_kind, @ss_fkc_label, @ss_fkc_detail, @exec_sql, @ss_fkc_count_sql
          FROM _SchemaSmith_FkChangeChecks WHERE RowId = @ss_fkc_id;
        SET @ss_fkc_count := 0;
        IF @ss_fkc_kind = 'fit' THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkFit;
            SET @ss_fkc_ddl := CONCAT('CREATE TEMPORARY TABLE _SchemaSmith_FkFit (RowId INT AUTO_INCREMENT PRIMARY KEY, v ', @ss_fkc_detail, ' NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC');
            PREPARE stmt FROM @ss_fkc_ddl;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            -- A strict mode refuses a cut string as 1265 under SQLSTATE 01000, which no SQLEXCEPTION handler sees, and a
            -- rounding warns with the same number and goes on: the insert failed if it left rows out. (MySQL adds 1751
            -- after the error and clears the conditions at the handler's first SET, so the engine's text is not quoted.)
            BEGIN
                DECLARE CONTINUE HANDLER FOR SQLEXCEPTION, SQLWARNING BEGIN END;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END;
            PREPARE stmt FROM @ss_fkc_count_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            IF (SELECT COUNT(*) FROM _SchemaSmith_FkFit) < @ss_fkc_want THEN
                SET @ss_fkc_count := 1;
            END IF;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkFit;
        ELSE
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
        END IF;
        IF @ss_fkc_count > 0 THEN
            SET @ss_fkc_refused := @ss_fkc_refused + 1;
            SET @ss_fkc_why := CASE @ss_fkc_kind
                                    WHEN 'orphans' THEN CONCAT(@ss_fkc_count, ' row(s) would have no matching row in the referenced table')
                                    WHEN 'unique' THEN CONCAT(@ss_fkc_count, ' row(s) would share a value once its columns change')
                                    WHEN 'nulls' THEN CONCAT(@ss_fkc_count, ' row(s) hold NULL, which NOT NULL refuses')
                                    WHEN 'fit' THEN CONCAT('a stored value does not fit ', @ss_fkc_detail)
                                    ELSE CONCAT(@ss_fkc_detail, ', and the two sides of a key must match') END;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse ', '  Refused: '), @ss_fkc_label, ' as declared: ', @ss_fkc_why,
                                            IF(p_WhatIf = 1, '', '; nothing was changed')));
            -- What stored rows decide only warns: a script of the package may correct them first.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), CASE WHEN @ss_fkc_kind = 'unique' THEN 'index' WHEN @ss_fkc_kind IN ('nulls', 'fit') THEN 'column' ELSE 'foreignKey' END,
                   REPLACE(SUBSTRING(@ss_fkc_label, LOCATE('`', @ss_fkc_label)), '`', ''), IF(@ss_fkc_kind = 'collation', 'wouldRefuse', 'wouldFail'), LEFT(@ss_fkc_why, 400)
              FROM (SELECT 1) one WHERE p_WhatIf = 1;
        END IF;
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FkChangeChecks WHERE RowId > @ss_fkc_id) INTO @ss_fkc_id;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeChecks;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeTables;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangeKeys;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkChangePairs;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkColNewRef;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FkColNew;
    IF @ss_fkc_refused > 0 AND p_WhatIf = 0 THEN
        -- Keep < 128 chars: MySQL refuses an over-long MESSAGE_TEXT.
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'A key on a changing column would be lost; nothing was changed. See the deploy log for the keys and why.';
    END IF;

    -- =======================
    -- STEP 2.95: THE REBUILD DECISION POINT
    -- =======================
    -- WHY HERE. This is the last point before anything is dismantled: STEP 2.9 immediately below carries
    -- the FIRST DDL this procedure executes, and what it executes is a dependent-object drop (the foreign
    -- keys that block a column-level collation change). Everything above it is bookkeeping that leaves
    -- every table's shape alone -- version-degrade manifest rows and the ownership reconcile for tables
    -- MissingTableAndColumnQuench already renamed. That the renames landed earlier matters:
    -- SchemaSmith_RebuildTable refuses outright while a table or column rename is pending, because the
    -- copy matches columns by their CURRENT name. Everything from STEP 2.9 on is taking apart objects a
    -- rebuild drops wholesale, and a rebuild inheriting a half-dismantled table would have RebuildTable's
    -- pre-rebuild refusals reasoning about a live state that no longer matches the declared file. Column
    -- detection is complete here because this engine has no live-column snapshot at all -- every column
    -- pass reads INFORMATION_SCHEMA.COLUMNS at the moment it runs -- so the two facts the decision needs
    -- are computed here, immediately below, from that same live source.
    --
    -- OPT-IN BY CONSTRUCTION. _SchemaSmith_RebuildElection is filled by a WHERE that only an explicit
    -- ALWAYS/THRESHOLD can satisfy. A package with no RebuildPolicy anywhere resolves to the domain
    -- object's NEVER default at every level, elects nothing, and the drain loop never runs: no rebuild,
    -- no statement, nothing added to the run. A rebuild moves user data, so a table that did not ask for
    -- one must never get one, and that has to be structurally true rather than true because the
    -- conditions happen not to match.
    --
    -- WHOLE-OBJECT RESOLUTION. RebuildPolicySpecified picks WHICH policy applies -- the table's own, or
    -- the resolved upper-tier one -- and then every field comes from that ONE policy. Never a per-field
    -- COALESCE: a table declaring only { "Mode": "ALWAYS" } must not inherit a product's Threshold.
    -- Mirrors ProductQuench.ResolveCascadedPolicy.
    --
    -- THE UPPER TIER ARRIVES IN SESSION VARIABLES, not parameters, following the same decision (and the
    -- same reasoning) as @ss_capture_would_drop in STEP 8: MySQL has no default parameter values, so a
    -- new parameter is a breaking change for every one of this procedure's ~30 direct call sites. An
    -- unset variable reads NULL and COALESCEs to NEVER, which is the safe direction -- a caller that
    -- forgets to set them elects no rebuild rather than an unintended one. DatabaseQuench sets all three
    -- immediately before each call so a pooled connection can never carry a stale policy from a previous
    -- template (see SetMySqlRebuildPolicy).
    --
    -- A real run needs no bypass on this engine: every column pass below (STEP 3 modify, STEP 3.5
    -- generated-status recreate, STEP 4 drop) re-reads the catalog when it runs, and a rebuilt table's live
    -- columns already ARE the declared definition. A preview rebuilds nothing, so those passes read
    -- SchemaSmith_SnapshotQuenchColumns, which leaves the elected tables out -- the preview then lists what
    -- the real run does, as SQL Server and PostgreSQL do by pruning their snapshot.
    -- MariaDB names a column-level check after its column, so a TABLE-level check with a column's name is a shape the
    -- engine never makes on its own: it is what a redeploy of a package extracted before the column-level check was
    -- modelled created. It is not the column's check -- a JSON column with only that reads as text (JSON_OBJECT returns
    -- the value as an escaped string) -- and from 11.4.13 / 13.0.2 it blocks a MODIFY that carries the column's own
    -- check with a duplicate-name error (1826). The name-based compare cannot see it; CHECK_CONSTRAINTS.LEVEL can,
    -- from 10.5 -- read through dynamic SQL, because the column does not exist below that and a static mention
    -- fails at CREATE PROCEDURE. Empty on MySQL and below 10.5, so every consumer is a no-op there.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableLevelColumnChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_TableLevelColumnChecks (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1005 THEN
        SET @v_mtDbCi = v_DbCi;
        SET @exec_sql = CONCAT(
            'INSERT IGNORE INTO _SchemaSmith_TableLevelColumnChecks (TableKey, ColumnKey, TableName, ConstraintName) ',
            'SELECT col.TableKey, col.ColumnKey, CONVERT(cc.TABLE_NAME USING utf8mb4), CONVERT(cc.CONSTRAINT_NAME USING utf8mb4) ',
            'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
            'JOIN _SchemaSmith_Columns col ON col.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) ',
            '                            AND col.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
            'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
            '  AND cc.LEVEL = ''Table''');
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
    END IF;

    -- A column is changed by restating it whole, and before MariaDB 10.2.22 its own check cannot be read to be restated.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_UnreadableChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_UnreadableChecks (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnNames VARCHAR(128),
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0 THEN
        INSERT IGNORE INTO _SchemaSmith_UnreadableChecks (TableName, ColumnNames, ColumnKey)
        SELECT c.TableName, SchemaSmith_StripBacktickWrapping(c.ColumnName), c.ColumnKey
        FROM _SchemaSmith_Columns c
        INNER JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
            ON SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = c.ColumnKey
        WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND tc.CONSTRAINT_TYPE = 'CHECK';
    END IF;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildFacts;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildFacts (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        ModificationPasses INT NOT NULL DEFAULT 0,
        UnreadableChecks TEXT DEFAULT NULL,
        HasColumnDrop TINYINT NOT NULL DEFAULT 0,
        HasOrderMismatch TINYINT NOT NULL DEFAULT 0
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- THE THRESHOLD COUNT: column-MODIFICATION passes only, which is what a rebuild actually eliminates.
    -- The predicate is the union of the two passes that modify an existing column in place -- STEP 3's
    -- MODIFY COLUMN comparison and STEP 3.5's generated-status DROP+ADD -- expressed as one OR because
    -- STEP 3 carves the generated-status columns OUT and STEP 3.5 takes exactly those. MUST stay in
    -- lockstep with both. Columns that exist only in the package (adds, already applied by
    -- MissingTableAndColumnQuench before this procedure starts) and columns that exist only live
    -- (by-absence drops, metadata-only here) are NOT counted, and neither is index / constraint churn:
    -- counting work a rebuild does not save would fire rebuilds that cost data movement and buy nothing.
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);

    -- MariaDB keeps a column's own check in the column's definition, so a statement that restates the column without it
    -- removes it. Where the setting keeps checks the package does not declare, the live one goes into the definition here,
    -- before anything is compared, and every later pass restates it. A JSON column's automatic check is its type's.
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 1
       AND (p_DropCheckConstraintsRemovedFromProduct = 0 OR EXISTS (SELECT 1 FROM _SchemaSmith_Tables WHERE COALESCE(DropCheckConstraintsRemovedFromProduct, 1) = 0)) THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptOwnChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_KeptOwnChecks (
            RowId INT NOT NULL PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            Clause TEXT,
            ScriptClause TEXT,
            HasColumnsName TINYINT NOT NULL,
            IsTables TINYINT NOT NULL DEFAULT 0
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        SET @v_mtDbCi = v_DbCi;
        SET @exec_sql = CONCAT(
            'INSERT IGNORE INTO _SchemaSmith_KeptOwnChecks (RowId, TableName, ColumnName, Clause, HasColumnsName, IsTables) ',
            'SELECT col.RowId, CONVERT(cc.TABLE_NAME USING utf8mb4), SchemaSmith_StripBacktickWrapping(col.ColumnName), ',
            '       SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), 1, tl.TableKey IS NOT NULL ',
            'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
            'JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) AND t.NewTable = 0 ',
            '                          AND (', p_DropCheckConstraintsRemovedFromProduct, ' = 0 OR COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 0) ',
            'JOIN _SchemaSmith_Columns col ON col.TableKey = t.TableKey AND col.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) AND col.NewColumn = 0 ',
            'LEFT JOIN _SchemaSmith_TableLevelColumnChecks tl ON tl.TableKey = col.TableKey AND tl.ColumnKey = col.ColumnKey ',
            'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
            '  AND (@ss_exempt_held IS NULL OR cc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(cc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)');
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;

        -- After RENAME COLUMN the check is listed under the old name and the catalog does not say whose it is. Every column it
        -- reads carries it when it is changed: the same check twice refuses no more rows than once. Where one of them
        -- declares a check, which may replace this one, or where two such checks read one column, it is not carried.
        IF SchemaSmith_ServerVersionNum() >= 1005 THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptStaleChecks;
            CREATE TEMPORARY TABLE _SchemaSmith_KeptStaleChecks (
                Id INT AUTO_INCREMENT PRIMARY KEY,
                RowId INT NOT NULL,
                TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                Clause TEXT,
                IsDeclared TINYINT
            ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            SET @exec_sql = CONCAT(
            'INSERT INTO _SchemaSmith_KeptStaleChecks (RowId, TableName, ConstraintName, ColumnName, Clause, IsDeclared) ',
            'SELECT col.RowId, CONVERT(cc.TABLE_NAME USING utf8mb4), CONVERT(cc.CONSTRAINT_NAME USING utf8mb4), SchemaSmith_StripBacktickWrapping(col.ColumnName), ',
            '       SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), TRIM(COALESCE(col.CompareCheckExpression, '''')) <> '''' ',
            'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
            'JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) AND t.NewTable = 0 ',
            '                          AND (', p_DropCheckConstraintsRemovedFromProduct, ' = 0 OR COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 0) ',
            'JOIN _SchemaSmith_Columns col ON col.TableKey = t.TableKey AND col.NewColumn = 0 ',
            '                             AND LOCATE(CAST(col.ColumnName AS BINARY), CAST(CONVERT(cc.CHECK_CLAUSE USING utf8mb4) AS BINARY)) > 0 ',
            'LEFT JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = t.TableKey AND isc.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
            'LEFT JOIN _SchemaSmith_KeptOwnChecks k ON k.RowId = col.RowId ',
            'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
            '  AND (@ss_exempt_held IS NULL OR cc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(cc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) ',
            '  AND cc.LEVEL = ''Column'' AND isc.ColumnKey IS NULL AND k.RowId IS NULL');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReplacedStaleChecks;
            CREATE TEMPORARY TABLE _SchemaSmith_ReplacedStaleChecks (Id INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci AS
            SELECT TableName, ConstraintName FROM _SchemaSmith_KeptStaleChecks WHERE IsDeclared = 1 GROUP BY TableName, ConstraintName;
            DELETE s FROM _SchemaSmith_KeptStaleChecks s
              JOIN _SchemaSmith_ReplacedStaleChecks r ON r.TableName = s.TableName AND r.ConstraintName = s.ConstraintName;
            INSERT INTO _SchemaSmith_KeptOwnChecks (RowId, TableName, ColumnName, Clause, HasColumnsName)
            SELECT RowId, MIN(TableName), MIN(ColumnName), MIN(Clause), 0 FROM _SchemaSmith_KeptStaleChecks GROUP BY RowId HAVING COUNT(*) = 1;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReplacedStaleChecks;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptStaleChecks;
        END IF;

        DELETE k FROM _SchemaSmith_KeptOwnChecks k
          JOIN _SchemaSmith_Columns c ON c.RowId = k.RowId
         WHERE TRIM(COALESCE(c.CheckExpression, '')) <> ''
            OR c.KeptCheck IS NOT NULL
            OR (CAST(SchemaSmith_NormalizeCheckExpression(k.Clause) AS BINARY) = CAST(SchemaSmith_NormalizeCheckExpression(SchemaSmith_JsonAliasCheck(k.ColumnName)) AS BINARY)
                AND (UPPER(TRIM(c.DataType)) = 'JSON' OR SchemaSmith_IsJsonAliasColumn(p_DatabaseName, k.TableName, k.ColumnName) = 1));

        -- A table's check with the column's name stays when the column is restated, and a second one would be made by restating
        -- it. Before 10.5 the catalog does not tell the two apart; the server does, as it drops only a table's check by name.
        IF SchemaSmith_ServerVersionNum() < 1005 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_KeptOwnChecks) INTO @v_kept_id;
            WHILE @v_kept_id IS NOT NULL DO
                BEGIN
                    DECLARE v_IsTables TINYINT DEFAULT 1;
                    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET v_IsTables = 0;
                    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CheckProbe;
                    SELECT CONCAT('CREATE TEMPORARY TABLE _SchemaSmith_CheckProbe LIKE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`'),
                           CONCAT('ALTER TABLE _SchemaSmith_CheckProbe ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ColumnName), '`')
                      INTO @exec_sql, @v_kept_drop
                      FROM _SchemaSmith_KeptOwnChecks WHERE RowId = @v_kept_id;
                    PREPARE stmt FROM @exec_sql;
                    EXECUTE stmt;
                    DEALLOCATE PREPARE stmt;
                    IF v_IsTables = 1 THEN
                        PREPARE stmt FROM @v_kept_drop;
                        EXECUTE stmt;
                        DEALLOCATE PREPARE stmt;
                    END IF;
                    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CheckProbe;
                    UPDATE _SchemaSmith_KeptOwnChecks SET IsTables = v_IsTables WHERE RowId = @v_kept_id;
                END;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_KeptOwnChecks WHERE RowId > @v_kept_id) INTO @v_kept_id;
            END WHILE;
        END IF;
        DELETE tl FROM _SchemaSmith_TableLevelColumnChecks tl
          JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
          JOIN _SchemaSmith_KeptOwnChecks k ON k.RowId = c.RowId;

        -- A preview has renamed nothing, so the statement it shows gets the new names.
        UPDATE _SchemaSmith_KeptOwnChecks SET ScriptClause = Clause;
        SELECT IF(p_WhatIf = 1 AND EXISTS (SELECT 1 FROM _SchemaSmith_KeptOwnChecks),
                  (SELECT MIN(Id) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'column' AND ActionType = 'wouldRename'), NULL) INTO @v_kept_id;
        WHILE @v_kept_id IS NOT NULL DO
            SELECT ObjectName, Detail INTO @v_kept_new, @v_kept_old FROM SchemaSmith_ChangeAudit WHERE Id = @v_kept_id;
            UPDATE _SchemaSmith_KeptOwnChecks k
               SET k.ScriptClause = REPLACE(k.ScriptClause COLLATE utf8mb4_bin,
                                            CONCAT('`', SchemaSmith_EscapeBackticks(SUBSTRING(@v_kept_old, CHAR_LENGTH(k.TableName) + 2)), '`') COLLATE utf8mb4_bin,
                                            CONCAT('`', SchemaSmith_EscapeBackticks(SUBSTRING(@v_kept_new, CHAR_LENGTH(k.TableName) + 2)), '`') COLLATE utf8mb4_bin)
             WHERE CAST(LEFT(@v_kept_new, CHAR_LENGTH(k.TableName) + 1) AS BINARY) = CAST(CONCAT(k.TableName, '.') AS BINARY);
            SELECT (SELECT MIN(Id) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'column' AND ActionType = 'wouldRename' AND Id > @v_kept_id) INTO @v_kept_id;
        END WHILE;

        -- A check listed under an old name is compared as absent, as the catalog shows it, so it changes no column by itself.
        UPDATE _SchemaSmith_Columns c
          JOIN _SchemaSmith_KeptOwnChecks k ON k.RowId = c.RowId
           SET c.KeptCheck = k.Clause,
               c.KeptTableCheck = k.IsTables,
               c.CompareCheckExpression = IF(k.HasColumnsName = 1, k.Clause, c.CompareCheckExpression),
               c.ColumnScript = IF(k.IsTables = 1, c.ColumnScript, CONCAT(c.ColumnScript, ' CHECK (', k.ScriptClause, ')'));

        -- As the constraints step records a table's check that protection keeps.
        IF p_CaptureWouldDrop = 1 THEN
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', CONCAT(k.TableName, '.', k.ColumnName), 'dropSuppressed'
              FROM _SchemaSmith_KeptOwnChecks k
              JOIN _SchemaSmith_Columns c ON c.RowId = k.RowId
              JOIN _SchemaSmith_Tables t ON t.TableKey = c.TableKey
             WHERE k.HasColumnsName = 1 AND COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 1;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KeptOwnChecks;
    END IF;

    INSERT INTO _SchemaSmith_RebuildFacts (TableName, ModificationPasses, UnreadableChecks)
    SELECT c.TableName, COUNT(*),
           GROUP_CONCAT((SELECT uc.ColumnNames FROM _SchemaSmith_UnreadableChecks uc
                          WHERE uc.TableName = c.TableName AND uc.ColumnKey = c.ColumnKey) ORDER BY c.ColumnName SEPARATOR ', ')
    FROM _SchemaSmith_Columns c
    INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
    INNER JOIN _SchemaSmith_CatColumns isc
        ON isc.TableKey = c.TableKey
        AND isc.ColumnKey = c.ColumnKey
    WHERE t.NewTable = 0
      AND c.NewColumn = 0
      AND (
          -- STEP 3.5's set: the column's generated status is changing (either direction).
          ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
           AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
          OR
          ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
           AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
          OR
          -- Generated both ways, but switching between VIRTUAL and STORED
          (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
           AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
          -- STEP 3's set: any declared attribute differs from the live one.
          OR CASE WHEN UPPER(c.CompareDataType) LIKE 'ENUM%' OR UPPER(c.CompareDataType) LIKE 'SET%'
                    OR UPPER(isc.COLUMN_TYPE) LIKE 'ENUM%' OR UPPER(isc.COLUMN_TYPE) LIKE 'SET%'
                  THEN CAST(SchemaSmith_UpperDataType(isc.COLUMN_TYPE) AS BINARY) != CAST(SchemaSmith_UpperDataType(c.CompareDataType) AS BINARY)
                  ELSE SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(isc.COLUMN_TYPE), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                    != SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.CompareDataType), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')) END
          OR (isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0)
          OR (isc.IS_NULLABLE = 'NO' AND c.IsNullable = 1)
          OR (c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) != '' AND c.IsAutoIncrement = 0
              AND (SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NULL OR CAST(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) AS BINARY) != CAST(SchemaSmith_NormalizeDeclaredDefault(c.DefaultValue) AS BINARY)
                   OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1)
              AND SchemaSmith_NumericDefaultsEqual(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT),
                                                  c.DefaultValue, isc.DATA_TYPE) = 0
              AND SchemaSmith_ExpressionDefaultsEqual(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 0
              AND (SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                                    'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'default',
                                                    c.DefaultValue, IFNULL(isc.COLUMN_DEFAULT, '')) = 0 OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1))
          OR ((c.DefaultValue IS NULL OR TRIM(c.DefaultValue) = '') AND SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NOT NULL)
          OR (c.Collation IS NOT NULL AND TRIM(c.Collation) != '' AND CAST(isc.COLLATION_NAME AS BINARY) != CAST(c.Collation AS BINARY))
          OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
              AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
              != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
          OR (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
              AND (isc.GENERATION_EXPRESSION IS NULL OR CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY))
              AND CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
              -- #242: the texts differ, but they always differ once the engine has reformatted the expression.
              -- Ask what was actually applied before calling it a change.
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                    c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0)
          OR ((isc.EXTRA LIKE '%auto_increment%') <> (c.IsAutoIncrement = 1))
          OR (SchemaSmith_SupportsInvisibleColumn() = 1 AND (isc.EXTRA LIKE '%INVISIBLE%') <> (c.IsInvisible = 1))
          OR (SchemaSmith_SupportsSystemVersioning() = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables vt
                           WHERE vt.TableKey = c.TableKey
                             AND vt.TABLE_TYPE = 'SYSTEM VERSIONED')
              AND (isc.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%') <> (c.IsWithoutSystemVersioning = 1))
          OR (SchemaSmith_SupportsColumnSrid() = 1
              AND NOT (SchemaSmith_ColumnSrid(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) <=> c.Srid))
          OR (CAST(COALESCE(isc.COLUMN_COMMENT, '') AS BINARY) != CAST(COALESCE(c.Comment, '') AS BINARY))
          OR (CAST(COALESCE(SchemaSmith_ColumnOnUpdateClause(isc.EXTRA), '') AS BINARY) != CAST(COALESCE(c.OnUpdateCurrentTimestamp, '') AS BINARY))
          OR (VERSION() LIKE '%MariaDB%'
              AND CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                  != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                    COALESCE(c.CompareCheckExpression, ''),
                    COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
          -- A TABLE-level check carrying the column's name, which the name-based compare above cannot tell from the
          -- column's own: the column is modified so its own check replaces it (see _SchemaSmith_TableLevelColumnChecks).
          OR (c.CompareCheckExpression IS NOT NULL
              AND EXISTS (SELECT 1 FROM _SchemaSmith_TableLevelColumnChecks tl
                           WHERE tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey))
      )
    GROUP BY c.TableName;

    IF EXISTS (SELECT 1 FROM (SELECT TableName, UnreadableChecks AS ColumnNames FROM _SchemaSmith_RebuildFacts WHERE UnreadableChecks IS NOT NULL) u) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse to change ', '  Refused to change '), SchemaSmith_StripBacktickWrapping(u.TableName), ' (', u.ColumnNames,
               '): the column has a CHECK of its own, which MariaDB before 10.2.22 cannot read back, so the change would remove it. Change the column in a script that restates the CHECK, or upgrade the server.')
        FROM (SELECT TableName, UnreadableChecks AS ColumnNames FROM _SchemaSmith_RebuildFacts WHERE UnreadableChecks IS NOT NULL) u;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(u.TableName), 'wouldRefuse', LEFT(CONCAT('MariaDB before 10.2.22 cannot read back the CHECK of ', u.ColumnNames, ', so the change would remove it'), 400)
        FROM (SELECT TableName, UnreadableChecks AS ColumnNames FROM _SchemaSmith_RebuildFacts WHERE UnreadableChecks IS NOT NULL) u WHERE p_WhatIf = 1;
        IF p_WhatIf = 0 THEN
            SET @ss_msg = 'A changed column has a CHECK this server cannot read back, which the change would remove. See the deploy log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;

    -- ALWAYS fires on ANY detected column change, which includes a column present live but absent from
    -- the package: a rebuild delivers that removal as part of building the replacement from the declared
    -- definition. Recorded separately from the count because it must NOT move the threshold -- a rebuild
    -- saves nothing on a metadata-only DROP COLUMN.
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    INSERT INTO _SchemaSmith_RebuildFacts (TableName, HasColumnDrop)
    SELECT DISTINCT t.TableName, 1
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatColumns isc
        ON isc.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                        WHERE c.TableName = t.TableName
                          AND c.ColumnKey = isc.ColumnKey)
    ON DUPLICATE KEY UPDATE HasColumnDrop = 1;

    -- ================================================================================================
    -- COLUMN-ORDER DRIFT, the input to the OnOrderMismatch trigger.
    --
    -- A table whose columns are in the wrong order converges by a rebuild, except under OnlineApply, where
    -- STEP 4.5 moves the columns in place (MA-057).
    --
    -- DECLARED ORDER IS (OrdinalPosition, RowId) -- exactly what SchemaSmith_RebuildTable orders the
    -- shadow's CREATE by. Detection and repair MUST read the declared order off the same key: if this
    -- pass elected on one definition of "declared order" and the rebuild produced another, the table
    -- would be re-elected on every subsequent deploy and rebuilt forever -- which on this feature means
    -- copying every row of the table, every deploy.
    --
    -- THE COMPARISON IS RELATIVE, NEVER ABSOLUTE. The two tables below pair each column's declared
    -- position with its live ORDINAL_POSITION, and the test is for an INVERSION -- two columns whose
    -- declared order disagrees with their live order. Comparing the positions for EQUALITY would be
    -- wrong the moment a column is dropped and one side's numbering shifts relative to the other's,
    -- which would rebuild a correctly-ordered table on every deploy -- the infinite-rebuild trap. An
    -- inversion test never reads a position's value, only two positions' order, so any uniform shift is
    -- invisible to it and only genuine drift is detected.
    --
    -- THE COMPARED SET IS THE INTERSECTION, which the join to INFORMATION_SCHEMA produces by
    -- construction. A column that is live but NOT declared has no declared position to compare and is
    -- excluded: it is dropped by absence in this same run (a table RETAINING one cannot reach the
    -- election at all -- the HasColumnDrop guard in the election's WHERE excludes it), so it must not
    -- drag a correctly-ordered table into a rebuild. A column declared but NOT live cannot occur here:
    -- SchemaSmith_MissingTableAndColumnQuench added it earlier in this run. That ADD appends to the end
    -- of the table (no AFTER/FIRST clause is ever emitted), so a new column declared mid-file IS a
    -- genuine mismatch -- correctly, since only a rebuild can move it into place.
    --
    -- TWO IDENTICAL TABLES, deliberately. MySQL cannot open the same TEMPORARY table twice in one
    -- statement ("Can't reopen table"), so the inversion self-join needs a second physical copy. The
    -- alternative -- ROW_NUMBER() to rank each side -- is not available: the supported floor is MySQL
    -- 5.7, which has no window functions.
    -- ================================================================================================
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    VALUES (CONNECTION_ID(), 'ModifiedTableQuench: Detect declared-vs-deployed column order drift');

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildColumnOrder;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildColumnOrder (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        DeclaredPos INT NOT NULL,
        DeclaredSeq INT NOT NULL,
        LivePos INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
    INSERT INTO _SchemaSmith_RebuildColumnOrder (TableName, DeclaredPos, DeclaredSeq, LivePos)
    SELECT c.TableName, c.OrdinalPosition, c.RowId, isc.ORDINAL_POSITION
    FROM _SchemaSmith_Columns c
    INNER JOIN _SchemaSmith_CatColumns isc
        ON isc.TableKey = c.TableKey
        AND isc.ColumnKey = c.ColumnKey;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildColumnOrderPeer;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildColumnOrderPeer (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        DeclaredPos INT NOT NULL,
        DeclaredSeq INT NOT NULL,
        LivePos INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT INTO _SchemaSmith_RebuildColumnOrderPeer (TableName, DeclaredPos, DeclaredSeq, LivePos)
    SELECT TableName, DeclaredPos, DeclaredSeq, LivePos FROM _SchemaSmith_RebuildColumnOrder;

    INSERT INTO _SchemaSmith_RebuildFacts (TableName, HasOrderMismatch)
    SELECT DISTINCT a.TableName, 1
    FROM _SchemaSmith_RebuildColumnOrder a
    INNER JOIN _SchemaSmith_RebuildColumnOrderPeer b ON b.TableName = a.TableName
    -- The declared key is the PAIR, compared lexicographically, so this stays exactly in step with
    -- RebuildTable's "ORDER BY c.OrdinalPosition, c.RowId" even if two rows ever share an
    -- OrdinalPosition (the same table declared twice under mutually exclusive ShouldApply).
    WHERE (a.DeclaredPos < b.DeclaredPos
           OR (a.DeclaredPos = b.DeclaredPos AND a.DeclaredSeq < b.DeclaredSeq))
      AND a.LivePos > b.LivePos
    ON DUPLICATE KEY UPDATE HasOrderMismatch = 1;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildColumnOrder;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildColumnOrderPeer;

    -- OnlineApply: each table's mode, which the election below and every later step read.
    CALL SchemaSmith_StageOnlineApply();

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildElection;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildElection (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- The policy is resolved once in a derived table so the collation-normalising CONVERT/COLLATE around
    -- the session variable (its charset is the CONNECTION's, the column's is utf8mb4_unicode_ci, and
    -- mixing them inside IF() is an "Illegal mix of collations" error) is written once rather than five
    -- times. OnOrderMismatch COMPOSES with Mode rather than replacing it -- it is one more OR arm on the
    -- WHERE below, not a fourth Mode value. { "Mode": "THRESHOLD", "Threshold": 3, "OnOrderMismatch":
    -- true } therefore reads "rebuild once three modifications pile up OR once the column order has
    -- drifted", and pairing it with the NEVER default asks for a rebuild on order drift and nothing else
    -- -- the case the trigger mainly exists for.
    INSERT INTO _SchemaSmith_RebuildElection (TableName)
    SELECT p.TableName
    FROM (
        SELECT SchemaSmith_StripBacktickWrapping(t.TableName) AS TableName,
               UPPER(TRIM(COALESCE(IF(COALESCE(t.RebuildPolicySpecified, 0) = 1,
                                      t.RebuildPolicyMode,
                                      CONVERT(@ss_rebuild_policy_mode USING utf8mb4) COLLATE utf8mb4_unicode_ci),
                                   _utf8mb4'NEVER' COLLATE utf8mb4_unicode_ci))) AS PolicyMode,
               IF(COALESCE(t.RebuildPolicySpecified, 0) = 1,
                  t.RebuildPolicyThreshold,
                  CAST(@ss_rebuild_policy_threshold AS SIGNED)) AS PolicyThreshold,
               COALESCE(IF(COALESCE(t.RebuildPolicySpecified, 0) = 1,
                           t.RebuildPolicyOnOrderMismatch,
                           CAST(@ss_rebuild_policy_on_order_mismatch AS SIGNED)), 0) AS PolicyOnOrderMismatch,
               COALESCE(f.ModificationPasses, 0) AS ModificationPasses,
               COALESCE(f.HasColumnDrop, 0) AS HasColumnDrop,
               COALESCE(f.HasOrderMismatch, 0) AS HasOrderMismatch,
               COALESCE(t.DropColumnsRemovedFromProduct, 1) AS TableDropColumns,
               -- MA-057: under OnlineApply the columns are moved in place (STEP 4.5) instead. A generated column or a
               -- system-versioned table needs more than its declared column script to MODIFY, so those still rebuild,
               -- as does a table with an expression default this server cannot hold (below MySQL 8.0.13), which the
               -- declared column script would restate.
               IF(t.OnlineMode <> 'OFF' AND t.IsSystemVersioned = 0
                  AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Columns gc
                                   WHERE gc.TableName = t.TableName
                                     AND (COALESCE(TRIM(gc.GeneratedExpression), '') <> ''
                                          OR (gc.IsAutoIncrement = 0 AND gc.DefaultValue IS NOT NULL AND TRIM(gc.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0))), 1, 0) AS ReorderOnline
        FROM _SchemaSmith_Tables t
        LEFT JOIN _SchemaSmith_RebuildFacts f ON f.TableName = t.TableName
        WHERE t.NewTable = 0
    ) p
    -- A rebuild is a by-absence destroyer: the old table goes whole and only the DECLARED definition
    -- comes back, so anything this run deliberately declined to drop by absence would go anyway.
    -- p_CaptureWouldDrop is set exactly when the environment is in protected mode (ProductQuench sets
    -- CaptureWouldDrop = _protectedMode), which promises to destroy nothing by absence at all. The second
    -- arm is the same promise scoped to one table's columns: a live column the package no longer declares,
    -- whose drop THIS run is suppressing. Either one outranks the policy -- declining to rebuild costs an
    -- in-place ALTER, rebuilding anyway costs the user the data that protection existed to keep.
    WHERE p_CaptureWouldDrop = 0
      AND NOT (p.HasColumnDrop = 1
               AND NOT (p_DropColumnsRemovedFromProduct = 1 AND p.TableDropColumns = 1))
      AND (
          (p.PolicyMode = _utf8mb4'ALWAYS' COLLATE utf8mb4_unicode_ci
           AND (p.ModificationPasses > 0 OR p.HasColumnDrop = 1))
          OR
          (p.PolicyMode = _utf8mb4'THRESHOLD' COLLATE utf8mb4_unicode_ci
           AND p.PolicyThreshold IS NOT NULL
           AND p.ModificationPasses >= p.PolicyThreshold)
          OR
          -- Deliberately NOT conjoined with any Mode or with a detected column change: drifted column
          -- order is a standing reason to rebuild on its own, and on a table whose columns are merely in
          -- the wrong order there is no column CHANGE to detect -- requiring one would make the trigger
          -- unreachable in exactly the case it was added for.
          (p.PolicyOnOrderMismatch = 1 AND p.HasOrderMismatch = 1 AND p.ReorderOnline = 0)
      );

    -- The tables STEP 4.5 puts in order: drifted, asked to converge, online, and not rebuilt for another reason.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OnlineReorder;
    CREATE TEMPORARY TABLE _SchemaSmith_OnlineReorder (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_OnlineReorder (TableName)
    SELECT t.TableName
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_RebuildFacts f ON f.TableName = t.TableName AND f.HasOrderMismatch = 1
    WHERE t.NewTable = 0
      AND t.OnlineMode <> 'OFF'
      AND t.IsSystemVersioned = 0
      AND COALESCE(IF(COALESCE(t.RebuildPolicySpecified, 0) = 1, t.RebuildPolicyOnOrderMismatch,
                      CAST(@ss_rebuild_policy_on_order_mismatch AS SIGNED)), 0) = 1
      AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Columns gc
                       WHERE gc.TableName = t.TableName
                         AND (COALESCE(TRIM(gc.GeneratedExpression), '') <> ''
                              OR (gc.IsAutoIncrement = 0 AND gc.DefaultValue IS NOT NULL AND TRIM(gc.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)))
      AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_RebuildElection e
                       WHERE e.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(t.TableName) USING utf8mb4) COLLATE utf8mb4_bin);

    -- Moving a column restates it as well.
    IF EXISTS (SELECT 1 FROM (SELECT uc.TableName, GROUP_CONCAT(uc.ColumnNames ORDER BY uc.ColumnKey SEPARATOR ', ') AS ColumnNames FROM _SchemaSmith_UnreadableChecks uc INNER JOIN _SchemaSmith_OnlineReorder o ON o.TableName = uc.TableName GROUP BY uc.TableName) u) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse to reorder ', '  Refused to reorder '), SchemaSmith_StripBacktickWrapping(u.TableName), ' (', u.ColumnNames,
               '): the column has a CHECK of its own, which MariaDB before 10.2.22 cannot read back, so the change would remove it. Change the column in a script that restates the CHECK, or upgrade the server.')
        FROM (SELECT uc.TableName, GROUP_CONCAT(uc.ColumnNames ORDER BY uc.ColumnKey SEPARATOR ', ') AS ColumnNames FROM _SchemaSmith_UnreadableChecks uc INNER JOIN _SchemaSmith_OnlineReorder o ON o.TableName = uc.TableName GROUP BY uc.TableName) u;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(u.TableName), 'wouldRefuse', LEFT(CONCAT('MariaDB before 10.2.22 cannot read back the CHECK of ', u.ColumnNames, ', so the change would remove it'), 400)
        FROM (SELECT uc.TableName, GROUP_CONCAT(uc.ColumnNames ORDER BY uc.ColumnKey SEPARATOR ', ') AS ColumnNames FROM _SchemaSmith_UnreadableChecks uc INNER JOIN _SchemaSmith_OnlineReorder o ON o.TableName = uc.TableName GROUP BY uc.TableName) u WHERE p_WhatIf = 1;
        IF p_WhatIf = 0 THEN
            SET @ss_msg = 'A changed column has a CHECK this server cannot read back, which the change would remove. See the deploy log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_UnreadableChecks;

    -- p_WhatIf goes straight through: SchemaSmith_RebuildTable prints its whole sequence and records
    -- 'wouldRebuild' without executing anything, and it applies its refusals in BOTH modes. So a policy
    -- that elects a rebuild on a BLOCKED table surfaces RebuildTable's refusal as a SIGNAL and the quench
    -- fails -- deliberately. It does NOT quietly fall back to altering in place: that would let a package
    -- ask for a rebuild and silently get something else, and the states that block a rebuild are exactly
    -- the ones where that difference matters.
    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RebuildElection) INTO @v_rebuild_id;
    WHILE @v_rebuild_id IS NOT NULL DO
        SELECT TableName INTO @v_rebuild_table FROM _SchemaSmith_RebuildElection WHERE RowId = @v_rebuild_id;
        -- An index the package does not declare (Paul, 2026-11-10). The shadow gets the declared indexes only, so one the
        -- deploy keeps -- an unknown index with DropUnknownIndexes off, or one the product no longer declares with
        -- DropIndexesRemovedFromProduct off -- would be lost. Re-creating it could put it over a column the rebuild changes
        -- or drops, so the rebuild is refused by name. An index MySQL made for a foreign key goes and comes with the key.
        SET @v_kept_undeclared := NULL;
        SELECT GROUP_CONCAT(DISTINCT s.INDEX_NAME ORDER BY s.INDEX_NAME SEPARATOR ', ') INTO @v_kept_undeclared
          FROM information_schema.statistics s
          LEFT JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(s.TABLE_NAME)
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(@v_rebuild_table) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @v_rebuild_table, LOWER(@v_rebuild_table)) USING utf8mb3)) */
           AND s.INDEX_NAME <> 'PRIMARY'
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                            WHERE i.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table) AND i.IndexKey = SchemaSmith_NameKeyCI(s.INDEX_NAME))
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FullTextIndexes f
                            WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(f.TableName)) = SchemaSmith_IdentifierKey(@v_rebuild_table)
                              AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(f.IndexName)) = SchemaSmith_NameKeyCI(s.INDEX_NAME))
           AND NOT EXISTS (SELECT 1 FROM information_schema.table_constraints c
                            WHERE c.CONSTRAINT_SCHEMA = s.TABLE_SCHEMA AND c.TABLE_NAME = s.TABLE_NAME
                              AND c.CONSTRAINT_TYPE = 'FOREIGN KEY' AND c.CONSTRAINT_NAME = s.INDEX_NAME)
           AND CASE WHEN EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                                  WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                                    AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                    AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
                                    AND SchemaSmith_OwnedNameMatches(po.ObjectName, s.TABLE_NAME, s.INDEX_NAME) = 1)
                    -- One recorded for another spelling of the product name is kept, whatever the settings say.
                    THEN p_DropIndexesRemovedFromProduct = 1 AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
                     AND EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                                  WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                                    AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                    AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
                                    AND SchemaSmith_OwnedNameMatches(po.ObjectName, s.TABLE_NAME, s.INDEX_NAME) = 1)
                    ELSE p_DropUnknownIndexes = 1 END = 0;
        IF @v_kept_undeclared IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Table rebuild refused for `', @v_rebuild_table, '`: the package does not declare ', @v_kept_undeclared,
                    ', which the deploy keeps, and a rebuild would lose. Declare them, turn on DropUnknownIndexes (DropIndexesRemovedFromProduct for one the product no longer declares), or change this table with Before/After migration scripts.'));
            SET @ss_msg = LEFT(CONCAT('Table rebuild refused for ', @v_rebuild_table, ': undeclared index ', @v_kept_undeclared, ' would be lost. See the deploy log.'), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        -- The primary key: no setting drops one the package does not declare, so it is always one the deploy keeps.
        IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                        WHERE i.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table) AND i.IsPrimaryKey = 1)
           AND EXISTS (SELECT 1 FROM information_schema.statistics s
                        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                          AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(@v_rebuild_table) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @v_rebuild_table, LOWER(@v_rebuild_table)) USING utf8mb3)) */
                          AND s.INDEX_NAME = 'PRIMARY') THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Table rebuild refused for `', @v_rebuild_table, '`: the package does not declare its primary key, which the deploy keeps, and a rebuild would lose. Declare it, or change this table with Before/After migration scripts.'));
            SET @ss_msg = LEFT(CONCAT('Table rebuild refused for ', @v_rebuild_table, ': its undeclared primary key would be lost. See the deploy log.'), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        -- A trigger nothing in this deploy creates again: the old table takes it with it.
        SET @v_kept_undeclared := NULL;
        SELECT GROUP_CONCAT(tg.TRIGGER_NAME ORDER BY tg.TRIGGER_NAME SEPARATOR ', ') INTO @v_kept_undeclared
          FROM information_schema.triggers tg
         WHERE tg.EVENT_OBJECT_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(tg.EVENT_OBJECT_SCHEMA) = v_DbKey
           AND SchemaSmith_IdentifierKey(tg.EVENT_OBJECT_TABLE) = SchemaSmith_IdentifierKey(@v_rebuild_table)
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TriggersCreatedLater b WHERE SchemaSmith_NameKeyCI(b.Name) = SchemaSmith_NameKeyCI(tg.TRIGGER_NAME));
        IF @v_kept_undeclared IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Table rebuild refused for `', @v_rebuild_table, '`: a rebuild would lose trigger ', @v_kept_undeclared,
                    ', because no script of this deploy creates it again afterwards. Put its script in the Triggers folder of the template that declares the table, or of one later in TemplateOrder, or set RebuildPolicy to NEVER on this table.'));
            SET @ss_msg = LEFT(CONCAT('Table rebuild refused for ', @v_rebuild_table, ': trigger ', @v_kept_undeclared, ' would be lost. See the deploy log.'), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        -- A check or foreign key the package does not declare and its drop setting keeps, for the same reason. MariaDB
        -- before 10.2.22 cannot say what a check is, so there one is kept whatever the setting says. The exclusions are
        -- those of the drop by absence (SchemaSmith_MissingIndexesAndConstraintsQuench).
        SELECT GROUP_CONCAT(k.Named ORDER BY k.Named SEPARATOR ', ') INTO @v_kept_undeclared
          FROM (SELECT DISTINCT CONCAT(IF(tc.CONSTRAINT_TYPE = 'CHECK', 'check constraint ', 'foreign key '), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4)) COLLATE utf8mb4_bin AS Named
          FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
          LEFT JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table)
         WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(@v_rebuild_table) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @v_rebuild_table, LOWER(@v_rebuild_table)) USING utf8mb3)) */
           AND ((tc.CONSTRAINT_TYPE = 'FOREIGN KEY'
                 AND NOT (COALESCE(@ss_drop_foreign_keys_removed, 1) = 1 AND COALESCE(t.DropForeignKeysRemovedFromProduct, 1) = 1)
                 AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                  WHERE f.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table) AND f.KeyNameKey = SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME)))
             OR (tc.CONSTRAINT_TYPE = 'CHECK'
                 AND NOT (p_DropCheckConstraintsRemovedFromProduct = 1 AND COALESCE(t.DropCheckConstraintsRemovedFromProduct, 1) = 1
                          AND NOT (VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0))
                 AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_CheckConstraints c
                                  WHERE c.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table) AND c.ConstraintKey = SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME))
                 AND NOT (VERSION() LIKE '%MariaDB%'
                          AND (EXISTS (SELECT 1 FROM _SchemaSmith_Columns col
                                        WHERE col.TableKey = SchemaSmith_IdentifierKey(@v_rebuild_table) AND col.ColumnKey = SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) AND col.KeptTableCheck = 0)
                               OR EXISTS (SELECT 1 FROM _SchemaSmith_Periods pd
                                           WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(pd.TableName)) = SchemaSmith_IdentifierKey(@v_rebuild_table)
                                             AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(pd.PeriodName)) = SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME))
                               OR JSON_SEARCH(SchemaSmith_TablePeriodsJson(p_DatabaseName, @v_rebuild_table), 'one', tc.CONSTRAINT_NAME, NULL, '$[*].Name') IS NOT NULL))))) k;
        IF @v_kept_undeclared IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Table rebuild refused for `', @v_rebuild_table, '`: the package does not declare ', @v_kept_undeclared,
                    ', which the deploy keeps, and a rebuild would lose. Declare them, turn on the setting that drops them (DropCheckConstraintsRemovedFromProduct, DropForeignKeysRemovedFromProduct), or change this table with Before/After migration scripts.'));
            SET @ss_msg = LEFT(CONCAT('Table rebuild refused for ', @v_rebuild_table, ': undeclared ', @v_kept_undeclared, ' would be lost. See the deploy log.'), 128);
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        CALL SchemaSmith_RebuildTable(p_DatabaseName, @v_rebuild_table, p_WhatIf);
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RebuildElection WHERE RowId > @v_rebuild_id) INTO @v_rebuild_id;
    END WHILE;

    -- A preview rebuilt nothing, so the column passes below would list the in-place changes the rebuild replaces; they
    -- read SchemaSmith_SnapshotQuenchColumns, which leaves these tables out.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PreviewRebuilt;
    CREATE TEMPORARY TABLE _SchemaSmith_PreviewRebuilt (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF p_WhatIf = 1 THEN
        INSERT IGNORE INTO _SchemaSmith_PreviewRebuilt (TableKey)
        SELECT t.TableKey
          FROM _SchemaSmith_Tables t
          JOIN _SchemaSmith_RebuildElection e
            ON e.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(t.TableName) USING utf8mb4) COLLATE utf8mb4_bin;
    END IF;
    -- A rebuilt table has only its declared checks, so there is no same-named table-level one left to drop.
    DELETE tl FROM _SchemaSmith_TableLevelColumnChecks tl
      JOIN _SchemaSmith_Tables t ON t.TableKey = tl.TableKey
      JOIN _SchemaSmith_RebuildElection e
        ON e.TableName = CONVERT(SchemaSmith_StripBacktickWrapping(t.TableName) USING utf8mb4) COLLATE utf8mb4_bin;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildElection;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildFacts;

    -- =======================
    -- STEP 2.96: SYSTEM-VERSIONED TABLES -- HISTORY-REWRITE OPT-IN
    -- =======================
    -- MariaDB refuses every column DDL on a system-versioned table unless
    -- @@system_versioning_alter_history is KEEP, and KEEP rewrites the stored history to match the new
    -- shape. That is a data-retention decision, so it is opted into and off by default. Delegated to a
    -- procedure because MySQL will not CREATE a routine that merely mentions that variable -- verified
    -- live on 8.0.45, ERROR 1193, even inside an unreachable IF VERSION() LIKE '%MariaDB%' branch.
    -- System-variable resolution is not deferred the way column resolution is.
    --
    -- Placed here because STEP 2.9 below carries the first DDL this procedure executes.
    CALL SchemaSmith_SetSystemVersioningAlterHistory(@ss_system_versioning_alter_history);

    -- =======================
    -- STEP 2.97: EXPLICIT SYSTEM-TIME COLUMNS ON A TABLE THAT HAS THE IMPLICIT PAIR (MariaDB)
    -- =======================
    -- A package that declares ROW START / ROW END columns on a versioned table that still has the hidden
    -- row_start/row_end gets them added with the period, the way MariaDB 11.7 allows: ALTER TABLE ... ADD COLUMN
    -- ... ROW START, ADD COLUMN ... ROW END, ADD PERIOD FOR SYSTEM_TIME. That rewrites the history, so it waits for
    -- the SystemVersioningAlterHistory=KEEP opt-in and says so without it; below 11.7 the table keeps its implicit
    -- pair and a downgrade is recorded. Its unique keys then end in the new ROW END column, as the parse expects of a
    -- table that already had one.
    IF SchemaSmith_SupportsSystemVersioning() = 1 AND EXISTS (
           SELECT 1 FROM _SchemaSmith_SystemPeriods sp
             JOIN _SchemaSmith_Tables t ON t.TableName = sp.TableName
            WHERE t.NewTable = 0 AND sp.LiveEndColumn IS NULL) THEN
        BEGIN
            DECLARE v_SpDone INT DEFAULT FALSE;
            DECLARE v_SpTable VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
            DECLARE v_SpStart, v_SpEnd VARCHAR(130) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE v_SpStartScript, v_SpEndScript TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_Sp CURSOR FOR
                SELECT sp.TableName, sp.StartColumn, sp.EndColumn, sp.StartScript, sp.EndScript
                  FROM _SchemaSmith_SystemPeriods sp
                  JOIN _SchemaSmith_Tables t ON t.TableName = sp.TableName
                 WHERE t.NewTable = 0 AND sp.LiveEndColumn IS NULL
                   AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables ct WHERE ct.TableKey = t.TableKey AND ct.TABLE_TYPE = 'SYSTEM VERSIONED');
            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_SpDone = TRUE;
            OPEN cur_Sp;
            sp_loop: LOOP
                FETCH cur_Sp INTO v_SpTable, v_SpStart, v_SpEnd, v_SpStartScript, v_SpEndScript;
                IF v_SpDone THEN LEAVE sp_loop; END IF;
                IF SchemaSmith_SupportsExplicitSystemTimeConversion() = 0 THEN
                    IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
                        SET @ss_msg = CONCAT('Explicit ROW START / ROW END columns on an existing system-versioned table require MariaDB 11.7 (UnsupportedFeaturePolicy=fail): ',
                                             SchemaSmith_StripBacktickWrapping(v_SpTable));
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
                    END IF;
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Explicit system-time columns not added (requires MariaDB 11.7 - downgraded): ', SchemaSmith_StripBacktickWrapping(v_SpTable)));
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'explicit system-time columns (MariaDB 11.7)', SchemaSmith_StripBacktickWrapping(v_SpTable), 'downgraded');
                ELSEIF UPPER(COALESCE(@ss_system_versioning_alter_history, '')) <> 'KEEP' THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  WARNING: ', SchemaSmith_StripBacktickWrapping(v_SpTable),
                            ' declares ROW START / ROW END columns; adding them rewrites its history, so set SystemVersioningAlterHistory=KEEP to apply it'));
                ELSEIF p_WhatIf = 0 THEN
                    SET @ss_sp_sql = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', v_SpTable,
                                            ' ADD COLUMN ', v_SpStartScript, ', ADD COLUMN ', v_SpEndScript,
                                            ', ADD PERIOD FOR SYSTEM_TIME(', v_SpStart, ', ', v_SpEnd, ')');
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Adding explicit system-time columns to ', SchemaSmith_StripBacktickWrapping(v_SpTable)));
                    PREPARE ss_sp_stmt FROM @ss_sp_sql;
                    EXECUTE ss_sp_stmt;
                    DEALLOCATE PREPARE ss_sp_stmt;
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(v_SpTable), 'modified');
                    -- MariaDB drops INVISIBLE from a column it adds this way, and refuses to change it after (4134), so a
                    -- declared invisible period column stays visible: said, not hidden.
                    IF v_SpStartScript LIKE '% INVISIBLE%' OR v_SpEndScript LIKE '% INVISIBLE%' THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  WARNING: ', SchemaSmith_StripBacktickWrapping(v_SpTable),
                                ': MariaDB adds ROW START / ROW END columns to an existing table visible, whatever is declared, and cannot change that afterwards'));
                    END IF;
                    UPDATE _SchemaSmith_Indexes i
                       SET i.CompareColumns = CONCAT(i.CompareColumns, ',', v_SpEnd)
                     WHERE i.TableName = v_SpTable AND (i.IsPrimaryKey = 1 OR i.IsUnique = 1) AND i.WithoutOverlaps = 0
                       AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(TRIM(SUBSTRING_INDEX(i.CompareColumns, ',', -1))))
                           <> SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(v_SpEnd));
                ELSE
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Would add explicit system-time columns to ', SchemaSmith_StripBacktickWrapping(v_SpTable)));
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(v_SpTable), 'wouldModify');
                END IF;
            END LOOP;
            CLOSE cur_Sp;
        END;
    END IF;

    -- =======================
    -- STEP 2.9: DROP FOREIGN KEYS THAT BLOCK A COLUMN-LEVEL COLLATION OR TYPE CHANGE
    -- =======================
    -- THE ONLY collation-driven FK teardown left, and it is the one that is genuinely needed. It has to
    -- happen BEFORE Step 3 emits its per-column MODIFY COLUMN: the engine refuses to change a column a
    -- foreign key depends on ("Cannot change column ...: used in a foreign key constraint"), and a declared
    -- COLUMN collation that differs from the live one is exactly such a change -- the ordinary case when a
    -- package moves between servers with different defaults.
    -- It once had a table-level twin, which was removed with CONVERT TO CHARACTER SET (2026-09-26): that
    -- statement rewrote every character column, so it needed the same protection for a change that was only
    -- ever about the table's DEFAULT. DEFAULT CHARACTER SET touches no column and blocks on nothing, so the
    -- table-level pass needs no teardown at all. This one survives because it guards a real column change.
    -- Both directions are collected -- the FK declared ON the column and the FK POINTING AT it -- since
    -- MySQL requires the two sides' collations to match. Restoration is the foreign-key phase's job, which
    -- runs after: the same division of labour the drop-column path relies on. Each is recorded as a table rebuild records
    -- its keys, so a deploy that fails before that phase puts it back. A preview
    -- drops nothing and says what the deploy would refuse.
    BEGIN
        DECLARE v_ColCollFkDone INT DEFAULT FALSE;
        DECLARE v_ColCollFkSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
        DECLARE v_ColCollFkTable VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
        DECLARE v_ColCollFkName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
        DECLARE cur_ColCollFks CURSOR FOR
            SELECT TableName, ConstraintName, CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci,
                          '`.`', SchemaSmith_EscapeBackticks(TableName), '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
              FROM _SchemaSmith_ColumnCollationFKsToDrop;
        DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_ColCollFkDone = TRUE;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColumnCollationFKsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_ColumnCollationFKsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- FKs declared ON a column whose collation is changing.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT IGNORE INTO _SchemaSmith_ColumnCollationFKsToDrop (TableName, ConstraintName)
        SELECT DISTINCT CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                        CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
          FROM _SchemaSmith_Columns c
          INNER JOIN _SchemaSmith_CatColumns isc
              ON isc.TableKey = c.TableKey
              AND isc.ColumnKey = c.ColumnKey
          INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
              ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = c.TableKey
              AND SchemaSmith_NameKeyCI(kcu.COLUMN_NAME) = c.ColumnKey
              AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
         WHERE c.NewColumn = 0
           AND ((c.Collation IS NOT NULL AND isc.COLLATION_NAME != c.Collation)
                -- A character set declared without a collation is the same change, as STEP 3 compares it.
                OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                    AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                        != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
                -- A type change is refused the same way (MA-054), and a widened key pair changes both sides --
                -- unless the engine makes it under the key and keeps it.
                OR (SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                    AND SchemaSmith_TypeChangeKeepsForeignKey(isc.COLUMN_TYPE, c.CompareDataType, isc.CHARACTER_SET_NAME, c.CharacterSet) = 0));

        -- A table another session's DDL held, and whose keys were not read (no PROCESS), may have one into a column
        -- changed here: settle it first.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        IF EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                     INNER JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
             WHERE c.NewColumn = 0
               AND ((c.Collation IS NOT NULL AND isc.COLLATION_NAME != c.Collation)
                    -- A character set declared without a collation is the same change, as STEP 3 compares it.
                    OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                        AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                            != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
                    -- A type change is refused the same way (MA-054), and a widened key pair changes both sides --
                    -- unless the engine makes it under the key and keeps it.
                    OR (SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                        AND SchemaSmith_TypeChangeKeepsForeignKey(isc.COLUMN_TYPE, c.CompareDataType, isc.CHARACTER_SET_NAME, c.CharacterSet) = 0))) THEN
            -- With checks off the engine makes the change over a key it was not shown, so the keys are read first.
            IF @@SESSION.foreign_key_checks = 0 THEN
                CALL SchemaSmith_ResolveDeferredSkips(p_DatabaseName, 'a column type or collation change');
            ELSEIF p_WhatIf = 1 THEN
                -- A preview runs no statement for the engine to refuse, so it says what it did not check.
                CALL SchemaSmith_NoteDeferredSkips('a column type or collation change');
            ELSE
                SET v_DeferredAction = 'a column type or collation change';
            END IF;
        END IF;
        -- And FKs POINTING AT one. Separate INSERT for the same optimizer reason as the table-level twin.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT IGNORE INTO _SchemaSmith_ColumnCollationFKsToDrop (TableName, ConstraintName)
        SELECT DISTINCT CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                        CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
          FROM _SchemaSmith_Columns c
          INNER JOIN _SchemaSmith_CatColumns isc
              ON isc.TableKey = c.TableKey
              AND isc.ColumnKey = c.ColumnKey
          INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
              ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) = c.TableKey
              AND SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME) = c.ColumnKey
         WHERE c.NewColumn = 0
           AND ((c.Collation IS NOT NULL AND isc.COLLATION_NAME != c.Collation)
                -- A character set declared without a collation is the same change, as STEP 3 compares it.
                OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                    AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                        != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
                -- A type change is refused the same way (MA-054), and a widened key pair changes both sides --
                -- unless the engine makes it under the key and keeps it.
                OR (SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                    AND SchemaSmith_TypeChangeKeepsForeignKey(isc.COLUMN_TYPE, c.CompareDataType, isc.CHARACTER_SET_NAME, c.CharacterSet) = 0));

        -- MDEV-35630 (MA-055): MariaDB refuses to widen a column that follows a STORED generated column while any
        -- foreign key is declared on the table, naming that key (1832), even one on an unrelated column. Not seen
        -- on 10.2/10.3; fixed in 10.11.19, 11.4.13, 11.8.9 and 12.3.3, and never in the series between them.
        IF VERSION() LIKE '%MariaDB%'
           AND SchemaSmith_ServerVersionPatchNum() >= 100400
           AND NOT (SchemaSmith_ServerVersionPatchNum() >= 120303
                    OR SchemaSmith_ServerVersionPatchNum() BETWEEN 110809 AND 119999
                    OR SchemaSmith_ServerVersionPatchNum() BETWEEN 110413 AND 110499
                    OR SchemaSmith_ServerVersionPatchNum() BETWEEN 101119 AND 101199) THEN
            CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
            INSERT IGNORE INTO _SchemaSmith_ColumnCollationFKsToDrop (TableName, ConstraintName)
            SELECT DISTINCT CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                            CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
              FROM _SchemaSmith_Columns c
              INNER JOIN _SchemaSmith_CatColumns isc
                  ON isc.TableKey = c.TableKey
                  AND isc.ColumnKey = c.ColumnKey
              INNER JOIN INFORMATION_SCHEMA.COLUMNS gen
                  ON gen.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR gen.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(gen.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(gen.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR gen.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                  AND SchemaSmith_IdentifierKey(gen.TABLE_NAME) = c.TableKey
                  AND gen.ORDINAL_POSITION < isc.ORDINAL_POSITION
                  AND gen.EXTRA LIKE '%STORED GENERATED%'
              INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
                  ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                  AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = c.TableKey
                  AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
             WHERE c.NewColumn = 0
               AND SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1;
        END IF;

        -- A rebuild before this step has taken the keys of its table with it; a preview made none.
        IF p_WhatIf = 1 THEN
            DELETE d FROM _SchemaSmith_ColumnCollationFKsToDrop d
              JOIN _SchemaSmith_PreviewRebuilt r ON r.TableKey = SchemaSmith_IdentifierKey(d.TableName);
        END IF;

        -- OnlineApply REQUIRE: a key column's type or collation change rewrites the table on this engine (only MariaDB
        -- 11.2+ copies without a lock, and widening a VARCHAR or VARBINARY is in place), so it is refused here, before
        -- a key is dropped. Refused at the MODIFY instead, the drops had committed, and every rerun refused with the
        -- keys gone.
        IF EXISTS (SELECT 1 FROM _SchemaSmith_ColumnCollationFKsToDrop)
           AND NOT (VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1102) THEN
            CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
            -- A scalar subquery, for the reason the undeclared-key check below gives.
            SELECT (SELECT CONCAT(CONVERT(SchemaSmith_StripBacktickWrapping(c.TableName) USING utf8mb4), _utf8mb4'.',
                                                   CONVERT(SchemaSmith_StripBacktickWrapping(c.ColumnName) USING utf8mb4))
              FROM _SchemaSmith_Columns c
              INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName AND t.OnlineMode = 'REQUIRE'
              INNER JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey
             WHERE c.NewColumn = 0
               AND ((c.Collation IS NOT NULL AND isc.COLLATION_NAME != c.Collation)
                    OR (SchemaSmith_ColumnTypeDiffers(isc.COLUMN_TYPE, c.CompareDataType) = 1
                        AND NOT (SUBSTRING_INDEX(LOWER(isc.COLUMN_TYPE), '(', 1) IN ('varchar', 'varbinary')
                                 AND SUBSTRING_INDEX(LOWER(isc.COLUMN_TYPE), '(', 1) = SUBSTRING_INDEX(LOWER(TRIM(c.CompareDataType)), '(', 1))))
               AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
                            WHERE kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                              AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
                              AND ((SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(kcu.COLUMN_NAME) = c.ColumnKey)
                                   OR (SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME) = c.ColumnKey)))
             ORDER BY c.TableName, c.ColumnName
             LIMIT 1) INTO @ss_online_refuse;
            IF @ss_online_refuse IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse: ', '  '), 'OnlineApply is Require, and changing ', @ss_online_refuse,
                                                ' rewrites its table and needs its foreign keys dropped first', IF(p_WhatIf = 1, '', '; nothing was changed')));
                IF p_WhatIf = 1 THEN
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                    VALUES (CONNECTION_ID(), 'column', @ss_online_refuse, 'wouldRefuse', 'OnlineApply is Require, and the change rewrites the table and needs its foreign keys dropped first');
                ELSE
                    SET @ss_online_msg = LEFT(CONCAT('OnlineApply is Require: ', @ss_online_refuse, ' cannot change online (the line above says why)'), 128);
                    SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = @ss_online_msg;
                END IF;
            END IF;
        END IF;

        -- The foreign-key phase puts back only the keys the package declares, so a key it does not declare (another
        -- product's, or one made by hand) was dropped here and never restored. The deploy stops, naming it, before
        -- anything is dropped, as it does on the other engines.
        -- Scalar subqueries, not SELECT ... INTO: no row would raise NOT FOUND, which the cursor's handler in this block
        -- takes as the end of the drop loop. Not one aggregate either: 5.7 refuses MIN over a CONCAT of these columns.
        SELECT (SELECT d.TableName FROM _SchemaSmith_ColumnCollationFKsToDrop d
                                        WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                                           WHERE f.TableKey = SchemaSmith_IdentifierKey(d.TableName)
                                                             AND f.KeyNameKey = SchemaSmith_NameKeyCI(d.ConstraintName))
                                        ORDER BY d.TableName, d.ConstraintName LIMIT 1) INTO @ss_undeclared_fk_table;
        SELECT (SELECT d.ConstraintName FROM _SchemaSmith_ColumnCollationFKsToDrop d
                                       WHERE d.TableName = @ss_undeclared_fk_table
                                         AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                                          WHERE f.TableKey = SchemaSmith_IdentifierKey(d.TableName)
                                                            AND f.KeyNameKey = SchemaSmith_NameKeyCI(d.ConstraintName))
                                       ORDER BY d.ConstraintName LIMIT 1) INTO @ss_undeclared_fk_name;
        SET @ss_undeclared_fk = IF(@ss_undeclared_fk_table IS NULL, NULL, CONCAT(@ss_undeclared_fk_table, '.', @ss_undeclared_fk_name));
        IF @ss_undeclared_fk IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse: foreign key ', '  Foreign key '), @ss_undeclared_fk, ' blocks a column type or collation change and is not in the package,',
                                            ' so it would be dropped and not put back. Declare it in the package, or drop it before the deploy.'));
            IF p_WhatIf = 1 THEN
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                VALUES (CONNECTION_ID(), 'foreignKey', @ss_undeclared_fk, 'wouldRefuse', 'It blocks a column type or collation change and is not in the package, so it would be dropped and not put back');
            ELSE
                SET @ss_msg = LEFT(CONCAT('Foreign key ', @ss_undeclared_fk, ' blocks a column change and is not in the package'), 128);
                SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = @ss_msg;
            END IF;
        END IF;

        IF p_WhatIf = 0 THEN
            OPEN cur_ColCollFks;
            column_collation_fk_loop: LOOP
                FETCH cur_ColCollFks INTO v_ColCollFkTable, v_ColCollFkName, v_ColCollFkSql;
                IF v_ColCollFkDone THEN LEAVE column_collation_fk_loop; END IF;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Drop FK for column type or collation change: ', v_ColCollFkSql));
                CALL SchemaSmith_SetAsideForeignKey(p_DatabaseName, v_ColCollFkTable, v_ColCollFkName, v_ColCollFkSql);
            END LOOP;
            CLOSE cur_ColCollFks;
        END IF;
    END;

    -- =======================
    -- STEP 3: COLUMN MODIFICATIONS (excludes generated status changes)
    -- =======================
    -- Output column modifications
    -- NOTE: Excludes columns that are changing their generated status since MySQL
    -- doesn't support that via ALTER MODIFY - those are handled in Step 3.5
    --
    -- MariaDB puts a changed column check, or a virtual column's new expression, in place without reading the rows. Only a
    -- copy reads them, so such a table's MODIFY names ALGORITHM=COPY and a row that breaks the check refuses it. A
    -- same-named table-level check is dropped in that statement, so a refusal leaves it in force.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyOptions;
    CREATE TEMPORARY TABLE _SchemaSmith_ModifyOptions (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        DropChecks TEXT DEFAULT NULL,
        CopyRows TINYINT NOT NULL DEFAULT 0
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' THEN
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT INTO _SchemaSmith_ModifyOptions (TableName, DropChecks, CopyRows)
        SELECT m.TableName,
               GROUP_CONCAT(CONCAT('DROP CONSTRAINT `', REPLACE(m.CheckToDrop, '`', '``'), '`, ') ORDER BY m.ColumnName SEPARATOR ''),
               MAX(m.IsReplaced = 0 AND m.NeedsRows = 1)
        FROM (SELECT c.TableName, c.ColumnName, tl.ConstraintName AS CheckToDrop,
                     -- STEP 3.5's columns: the generated status or kind changes.
                     IF((IFNULL(isc.GENERATION_EXPRESSION, '') != '') <> (IFNULL(TRIM(c.GeneratedExpression), '') != '')
                        OR (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1), 1, 0) AS IsReplaced,
                     -- The check and generated-expression compares of the MODIFY passes below; keep them in step.
                     IF((CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                             != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
                         AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                               'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                               COALESCE(c.CompareCheckExpression, ''),
                               COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
                        OR (IFNULL(TRIM(c.GeneratedExpression), '') != ''
                            AND CAST(TRIM(IFNULL(isc.GENERATION_EXPRESSION, '')) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
                            AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                  'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                                  c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0), 1, 0) AS NeedsRows
                FROM _SchemaSmith_Columns c
                INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                INNER JOIN _SchemaSmith_CatColumns isc
                    ON isc.TableKey = c.TableKey
                    AND isc.ColumnKey = c.ColumnKey
                LEFT JOIN _SchemaSmith_TableLevelColumnChecks tl ON tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey
               WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL) m
        GROUP BY m.TableName
        HAVING MAX(m.IsReplaced = 0 AND (m.NeedsRows = 1 OR m.CheckToDrop IS NOT NULL)) = 1;
    END IF;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Modify columns');
    -- A MODIFY that leaves out a column's own check removes it, which the statement alone does not say. The conditions are
    -- those of the MODIFY passes below; a table-level check of the column's name stays, so it is not listed.
    -- Kept until the statements have run, for their audit rows; empty but on MariaDB.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OwnChecksGoing;
    CREATE TEMPORARY TABLE _SchemaSmith_OwnChecksGoing (RowId INT AUTO_INCREMENT PRIMARY KEY, ObjectName VARCHAR(512) COLLATE utf8mb4_bin)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LostColumnChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_LostColumnChecks (
            RowId INT AUTO_INCREMENT PRIMARY KEY,
            TableName VARCHAR(128),
            ColumnName VARCHAR(128),
            OldName VARCHAR(128),
            Clause TEXT
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_LostColumnChecks (TableName, ColumnName, Clause)
        SELECT SchemaSmith_StripBacktickWrapping(k.TableName), SchemaSmith_StripBacktickWrapping(k.ColumnName), k.Clause
          FROM (SELECT c.TableName, c.ColumnName,
                       SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) AS Clause
                  FROM _SchemaSmith_Columns c
                  JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                  LEFT JOIN _SchemaSmith_TableLevelColumnChecks tl ON tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey
                 WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NULL AND tl.TableKey IS NULL) k
         WHERE k.Clause IS NOT NULL
           AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(k.TableName),
                 'CHECK', SchemaSmith_StripBacktickWrapping(k.ColumnName), 'expression', '', SchemaSmith_NormalizeCheckExpression(k.Clause)) = 0
         ORDER BY k.TableName, k.ColumnName;
        -- A deploy has renamed its columns by now and a preview has not, so the preview's line is put in the new names. A
        -- rename is recorded as table.column, new and old.
        SELECT IF(EXISTS (SELECT 1 FROM _SchemaSmith_LostColumnChecks),
                  (SELECT MIN(Id) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'column' AND ActionType IN ('renamed', 'wouldRename')), NULL) INTO @v_lost_id;
        WHILE @v_lost_id IS NOT NULL DO
            SELECT ObjectName, Detail INTO @v_lost_new, @v_lost_old FROM SchemaSmith_ChangeAudit WHERE Id = @v_lost_id;
            UPDATE _SchemaSmith_LostColumnChecks k
               SET k.Clause = IF(p_WhatIf = 1,
                                 REPLACE(k.Clause COLLATE utf8mb4_bin,
                                         CONCAT('`', SchemaSmith_EscapeBackticks(SUBSTRING(@v_lost_old, CHAR_LENGTH(k.TableName) + 2)), '`') COLLATE utf8mb4_bin,
                                         CONCAT('`', SchemaSmith_EscapeBackticks(SUBSTRING(@v_lost_new, CHAR_LENGTH(k.TableName) + 2)), '`') COLLATE utf8mb4_bin),
                                 k.Clause),
                   k.OldName = IF(CAST(IF(p_WhatIf = 1, @v_lost_old, @v_lost_new) AS BINARY) = CAST(CONCAT(k.TableName, '.', k.ColumnName) AS BINARY),
                                  SUBSTRING(@v_lost_old, CHAR_LENGTH(k.TableName) + 2), k.OldName),
                   k.ColumnName = IF(p_WhatIf = 1 AND CAST(@v_lost_old AS BINARY) = CAST(CONCAT(k.TableName, '.', k.ColumnName) AS BINARY),
                                     SUBSTRING(@v_lost_new, CHAR_LENGTH(k.TableName) + 2), k.ColumnName)
             WHERE CAST(LEFT(@v_lost_new, CHAR_LENGTH(k.TableName) + 1) AS BINARY) = CAST(CONCAT(k.TableName, '.') AS BINARY);
            SELECT (SELECT MIN(Id) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'column' AND ActionType IN ('renamed', 'wouldRename') AND Id > @v_lost_id) INTO @v_lost_id;
        END WHILE;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  `', SchemaSmith_EscapeBackticks(TableName), '`.`', SchemaSmith_EscapeBackticks(ColumnName), '`',
                                       IF(OldName IS NULL, '', CONCAT(' (renamed from `', SchemaSmith_EscapeBackticks(OldName), '`)')),
                                       IF(p_WhatIf = 1, ' would drop', ' drops'), ' its CHECK (', Clause, '), which the package does not declare')
          FROM _SchemaSmith_LostColumnChecks ORDER BY RowId;
        INSERT INTO _SchemaSmith_OwnChecksGoing (ObjectName)
        SELECT CONCAT(TableName, '.', ColumnName) FROM _SchemaSmith_LostColumnChecks ORDER BY RowId;
        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', ObjectName, 'wouldDrop' FROM _SchemaSmith_OwnChecksGoing ORDER BY RowId;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LostColumnChecks;
    END IF;

    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      ' DROP CONSTRAINT `', REPLACE(tl.ConstraintName, '`', '``'), '`')
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL AND mo.DropChecks IS NULL
        ORDER BY c.TableName, c.ColumnName;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(tl.TableName, '.', tl.ConstraintName), 'wouldDrop'
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL;
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      ' ', COALESCE(MAX(mo.DropChecks), ''), GROUP_CONCAT(CONCAT('MODIFY COLUMN ', c.ColumnScript) ORDER BY c.ColumnName SEPARATOR ', '),
                      IF(MAX(mo.CopyRows) = 1, ', ALGORITHM=COPY', ''))
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
            AND isc.ColumnKey = c.ColumnKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 0
          -- Exclude columns where generated status is changing (regular->generated or generated->regular)
          AND NOT (
              -- Currently generated, wants to be regular
              ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
               AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
              OR
              -- Currently regular, wants to be generated
              ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
               AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
              OR
              -- Generated both ways, but switching between VIRTUAL and STORED
              (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
               AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
          )
          -- A desired expression-form default this target cannot legally MODIFY into (below MySQL
          -- 8.0.13 / see the degrade guard above) drops the whole column out of this pass; its
          -- current default is left in place rather than emitting a MODIFY that would hit a syntax error.
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
          AND (
              -- Normalize whitespace adjacent to structural delimiters and the DECIMAL/NUMERIC
              -- synonym so a hand-authored type that differs only by spacing/synonym is not a
              -- false "modified". ENUM/SET take a separate branch: their parenthesized values are
              -- case-sensitive DATA, so they compare keyword-case-insensitively but
              -- value-case-sensitively (BINARY) via SchemaSmith_UpperDataType — the whitespace/
              -- synonym normalization would wrongly fold a real value-case change.
              CASE WHEN UPPER(c.CompareDataType) LIKE 'ENUM%' OR UPPER(c.CompareDataType) LIKE 'SET%'
                     OR UPPER(isc.COLUMN_TYPE) LIKE 'ENUM%' OR UPPER(isc.COLUMN_TYPE) LIKE 'SET%'
                   THEN CAST(SchemaSmith_UpperDataType(isc.COLUMN_TYPE) AS BINARY) != CAST(SchemaSmith_UpperDataType(c.CompareDataType) AS BINARY)
                   ELSE SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(isc.COLUMN_TYPE), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                     != SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.CompareDataType), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')) END
              OR (isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0)
              OR (isc.IS_NULLABLE = 'NO' AND c.IsNullable = 1)
              -- Default value changes (strip outer single quotes from JSON default for comparison,
              -- since GenerateTableJson wraps string/enum defaults in quotes for DDL but INFORMATION_SCHEMA stores raw values)
              OR (c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) != '' AND c.IsAutoIncrement = 0
                  AND (SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NULL OR CAST(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) AS BINARY) != CAST(SchemaSmith_NormalizeDeclaredDefault(c.DefaultValue) AS BINARY)
                   OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1)
                  -- A DECIMAL default comes back at the column's scale ('0' declared, '0.00' stored), which
                  -- never matched as text and re-ALTERed the column on every deploy.
                  AND SchemaSmith_NumericDefaultsEqual(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT),
                                                      c.DefaultValue, isc.DATA_TYPE) = 0
                  AND SchemaSmith_ExpressionDefaultsEqual(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 0
                  AND (SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'default',
                                                        c.DefaultValue, IFNULL(isc.COLUMN_DEFAULT, '')) = 0 OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1))
              OR ((c.DefaultValue IS NULL OR TRIM(c.DefaultValue) = '') AND SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NOT NULL)
              -- Collation changes (only when JSON specifies a collation)
              OR (c.Collation IS NOT NULL AND TRIM(c.Collation) != '' AND CAST(isc.COLLATION_NAME AS BINARY) != CAST(c.Collation AS BINARY))
              OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                  AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                  != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
              -- Generated expression changes (both sides are generated, but expression differs)
              OR (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
                  AND (isc.GENERATION_EXPRESSION IS NULL OR CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY))
                  AND CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
                  -- #242: the texts always differ once the engine has reformatted the expression; ask what was
                  -- actually applied before calling it a change.
                  AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                        c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0)
              -- AUTO_INCREMENT removal/addition (live EXTRA vs declared IsAutoIncrement) — parity with identity removal
              OR ((isc.EXTRA LIKE '%auto_increment%') <> (c.IsAutoIncrement = 1))
              -- Invisible-column visibility differs. Gated behind SchemaSmith_SupportsInvisibleColumn(): below
              -- the floor (MySQL 8.0.23 / MariaDB 10.3) the column can never actually become invisible (the
              -- degrade guard above already reports it), so ignore the difference there or it churns every run.
              -- Symmetric in both directions -- a declared column newly marked invisible (visible -> invisible)
              -- and one whose Invisible flag was removed (invisible -> visible) both trip this <> compare.
              OR (SchemaSmith_SupportsInvisibleColumn() = 1 AND (isc.EXTRA LIKE '%INVISIBLE%') <> (c.IsInvisible = 1))
          OR (SchemaSmith_SupportsSystemVersioning() = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables vt
                           WHERE vt.TableKey = c.TableKey
                             AND vt.TABLE_TYPE = 'SYSTEM VERSIONED')
              AND (isc.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%') <> (c.IsWithoutSystemVersioning = 1))
              -- Column SRID differs. Gated behind SchemaSmith_SupportsColumnSrid() (MySQL 8.0.3+; MariaDB
              -- never -- the degrade guard above already reports it there), so ignore the difference below
              -- the floor or it churns every run. isc.SRS_ID cannot be read directly here (absent on
              -- MariaDB -- see SchemaSmith_ColumnSrid); <=> is null-safe so an unrestricted<->restricted
              -- change (NULL on one side) is detected the same as a value change on both sides.
              OR (SchemaSmith_SupportsColumnSrid() = 1
                  AND NOT (SchemaSmith_ColumnSrid(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) <=> c.Srid))
              -- Comment differs (symmetric: covers added, changed, and cleared -- a declared NULL
              -- comment against a live comment counts as a difference the same as a value change).
              OR (CAST(COALESCE(isc.COLUMN_COMMENT, '') AS BINARY) != CAST(COALESCE(c.Comment, '') AS BINARY))
              -- ON UPDATE CURRENT_TIMESTAMP[(n)] differs (symmetric: added, changed -- e.g. a precision
              -- change --, or removed). No SchemaSmith_Supports... gate: unlike Invisible/Srid above,
              -- this clause predates both engines' hard floors, so it is always legal to compare/emit.
              OR (CAST(COALESCE(SchemaSmith_ColumnOnUpdateClause(isc.EXTRA), '') AS BINARY) != CAST(COALESCE(c.OnUpdateCurrentTimestamp, '') AS BINARY))
          OR (VERSION() LIKE '%MariaDB%'
              AND CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                  != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                    COALESCE(c.CompareCheckExpression, ''),
                    COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
          -- A TABLE-level check carrying the column's name, which the name-based compare above cannot tell from the
          -- column's own: the column is modified so its own check replaces it (see _SchemaSmith_TableLevelColumnChecks).
          OR (c.CompareCheckExpression IS NOT NULL
              AND EXISTS (SELECT 1 FROM _SchemaSmith_TableLevelColumnChecks tl
                           WHERE tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey))
          )
        GROUP BY c.TableName;

        -- #363: WhatIf twin of the ELSE-branch 'column'/'modified' audit; same source/predicate, wouldModify.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'wouldModify'
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
            AND isc.ColumnKey = c.ColumnKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 0
          AND NOT (
              ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
               AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
              OR
              ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
               AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
              OR
              -- Generated both ways, but switching between VIRTUAL and STORED
              (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
               AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
          )
          -- A desired expression-form default this target cannot legally MODIFY into (below MySQL
          -- 8.0.13 / see the degrade guard above) drops the whole column out of this pass; its
          -- current default is left in place rather than emitting a MODIFY that would hit a syntax error.
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
          AND (
              CASE WHEN UPPER(c.CompareDataType) LIKE 'ENUM%' OR UPPER(c.CompareDataType) LIKE 'SET%'
                     OR UPPER(isc.COLUMN_TYPE) LIKE 'ENUM%' OR UPPER(isc.COLUMN_TYPE) LIKE 'SET%'
                   THEN CAST(SchemaSmith_UpperDataType(isc.COLUMN_TYPE) AS BINARY) != CAST(SchemaSmith_UpperDataType(c.CompareDataType) AS BINARY)
                   ELSE SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(isc.COLUMN_TYPE), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                     != SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.CompareDataType), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')) END
              OR (isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0)
              OR (isc.IS_NULLABLE = 'NO' AND c.IsNullable = 1)
              OR (c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) != '' AND c.IsAutoIncrement = 0
                  AND (SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NULL OR CAST(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) AS BINARY) != CAST(SchemaSmith_NormalizeDeclaredDefault(c.DefaultValue) AS BINARY)
                   OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1)
                  -- A DECIMAL default comes back at the column's scale ('0' declared, '0.00' stored), which
                  -- never matched as text and re-ALTERed the column on every deploy.
                  AND SchemaSmith_NumericDefaultsEqual(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT),
                                                      c.DefaultValue, isc.DATA_TYPE) = 0
                  AND SchemaSmith_ExpressionDefaultsEqual(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 0
                  AND (SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'default',
                                                        c.DefaultValue, IFNULL(isc.COLUMN_DEFAULT, '')) = 0 OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1))
              OR ((c.DefaultValue IS NULL OR TRIM(c.DefaultValue) = '') AND SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NOT NULL)
              OR (c.Collation IS NOT NULL AND TRIM(c.Collation) != '' AND CAST(isc.COLLATION_NAME AS BINARY) != CAST(c.Collation AS BINARY))
              OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                  AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                  != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
              OR (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
                  AND (isc.GENERATION_EXPRESSION IS NULL OR CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY))
                  AND CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
                  -- #242: the texts always differ once the engine has reformatted the expression; ask what was
                  -- actually applied before calling it a change.
                  AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                        c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0)
              OR ((isc.EXTRA LIKE '%auto_increment%') <> (c.IsAutoIncrement = 1))
              -- Invisible-column visibility differs. Gated behind SchemaSmith_SupportsInvisibleColumn(): below
              -- the floor (MySQL 8.0.23 / MariaDB 10.3) the column can never actually become invisible (the
              -- degrade guard above already reports it), so ignore the difference there or it churns every run.
              -- Symmetric in both directions -- a declared column newly marked invisible (visible -> invisible)
              -- and one whose Invisible flag was removed (invisible -> visible) both trip this <> compare.
              OR (SchemaSmith_SupportsInvisibleColumn() = 1 AND (isc.EXTRA LIKE '%INVISIBLE%') <> (c.IsInvisible = 1))
          OR (SchemaSmith_SupportsSystemVersioning() = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables vt
                           WHERE vt.TableKey = c.TableKey
                             AND vt.TABLE_TYPE = 'SYSTEM VERSIONED')
              AND (isc.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%') <> (c.IsWithoutSystemVersioning = 1))
              -- Column SRID differs. Gated behind SchemaSmith_SupportsColumnSrid() (MySQL 8.0.3+; MariaDB
              -- never -- the degrade guard above already reports it there), so ignore the difference below
              -- the floor or it churns every run. isc.SRS_ID cannot be read directly here (absent on
              -- MariaDB -- see SchemaSmith_ColumnSrid); <=> is null-safe so an unrestricted<->restricted
              -- change (NULL on one side) is detected the same as a value change on both sides.
              OR (SchemaSmith_SupportsColumnSrid() = 1
                  AND NOT (SchemaSmith_ColumnSrid(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) <=> c.Srid))
              -- Comment differs (symmetric: covers added, changed, and cleared -- a declared NULL
              -- comment against a live comment counts as a difference the same as a value change).
              OR (CAST(COALESCE(isc.COLUMN_COMMENT, '') AS BINARY) != CAST(COALESCE(c.Comment, '') AS BINARY))
              -- ON UPDATE CURRENT_TIMESTAMP[(n)] differs (symmetric: added, changed -- e.g. a precision
              -- change --, or removed). No SchemaSmith_Supports... gate: unlike Invisible/Srid above,
              -- this clause predates both engines' hard floors, so it is always legal to compare/emit.
              OR (CAST(COALESCE(SchemaSmith_ColumnOnUpdateClause(isc.EXTRA), '') AS BINARY) != CAST(COALESCE(c.OnUpdateCurrentTimestamp, '') AS BINARY))
          OR (VERSION() LIKE '%MariaDB%'
              AND CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                  != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                    COALESCE(c.CompareCheckExpression, ''),
                    COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
          -- A TABLE-level check carrying the column's name, which the name-based compare above cannot tell from the
          -- column's own: the column is modified so its own check replaces it (see _SchemaSmith_TableLevelColumnChecks).
          OR (c.CompareCheckExpression IS NOT NULL
              AND EXISTS (SELECT 1 FROM _SchemaSmith_TableLevelColumnChecks tl
                           WHERE tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey))
          );
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop check constraint: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      ' DROP CONSTRAINT `', REPLACE(tl.ConstraintName, '`', '``'), '`', IF(mo.DropChecks IS NULL, '', ', in one statement with the column'))
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL
        ORDER BY c.TableName, c.ColumnName;

        -- Object-change audit (#243 E5): one row per column about to be modified. Same join +
        -- predicate as the fold below, evaluated before the ALTER (INFORMATION_SCHEMA still reflects
        -- the OLD definition); per-column (no GROUP BY). Same INFORMATION_SCHEMA read pattern the
        -- statement-build below uses — not the #337 set-based-UPDATE shape.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        -- Staged, and written for each table once its ALTER has run: a refused or failed ALTER changed nothing.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyColAudit;
        CREATE TEMPORARY TABLE _SchemaSmith_ModifyColAudit (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(128) COLLATE utf8mb4_bin, ObjectName VARCHAR(512),
                                                             IsDroppedCheck TINYINT NOT NULL DEFAULT 0)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_ModifyColAudit (TableName, ObjectName, IsDroppedCheck)
        SELECT SchemaSmith_StripBacktickWrapping(c.TableName), CONCAT(tl.TableName, '.', tl.ConstraintName), 1
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL AND mo.DropChecks IS NOT NULL;
        INSERT INTO _SchemaSmith_ModifyColAudit (TableName, ObjectName)
        SELECT SchemaSmith_StripBacktickWrapping(c.TableName), CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
            AND isc.ColumnKey = c.ColumnKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 0
          AND NOT (
              ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
               AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
              OR
              ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
               AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
              OR
              -- Generated both ways, but switching between VIRTUAL and STORED
              (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
               AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
          )
          -- A desired expression-form default this target cannot legally MODIFY into (below MySQL
          -- 8.0.13 / see the degrade guard above) drops the whole column out of this pass; its
          -- current default is left in place rather than emitting a MODIFY that would hit a syntax error.
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
          AND (
              CASE WHEN UPPER(c.CompareDataType) LIKE 'ENUM%' OR UPPER(c.CompareDataType) LIKE 'SET%'
                     OR UPPER(isc.COLUMN_TYPE) LIKE 'ENUM%' OR UPPER(isc.COLUMN_TYPE) LIKE 'SET%'
                   THEN CAST(SchemaSmith_UpperDataType(isc.COLUMN_TYPE) AS BINARY) != CAST(SchemaSmith_UpperDataType(c.CompareDataType) AS BINARY)
                   ELSE SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(isc.COLUMN_TYPE), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                     != SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.CompareDataType), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')) END
              OR (isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0)
              OR (isc.IS_NULLABLE = 'NO' AND c.IsNullable = 1)
              OR (c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) != '' AND c.IsAutoIncrement = 0
                  AND (SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NULL OR CAST(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) AS BINARY) != CAST(SchemaSmith_NormalizeDeclaredDefault(c.DefaultValue) AS BINARY)
                   OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1)
                  -- A DECIMAL default comes back at the column's scale ('0' declared, '0.00' stored), which
                  -- never matched as text and re-ALTERed the column on every deploy.
                  AND SchemaSmith_NumericDefaultsEqual(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT),
                                                      c.DefaultValue, isc.DATA_TYPE) = 0
                  AND SchemaSmith_ExpressionDefaultsEqual(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 0
                  AND (SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'default',
                                                        c.DefaultValue, IFNULL(isc.COLUMN_DEFAULT, '')) = 0 OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1))
              OR ((c.DefaultValue IS NULL OR TRIM(c.DefaultValue) = '') AND SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NOT NULL)
              OR (c.Collation IS NOT NULL AND TRIM(c.Collation) != '' AND CAST(isc.COLLATION_NAME AS BINARY) != CAST(c.Collation AS BINARY))
              OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                  AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                  != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
              OR (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
                  AND (isc.GENERATION_EXPRESSION IS NULL OR CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY))
                  AND CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
                  -- #242: the texts always differ once the engine has reformatted the expression; ask what was
                  -- actually applied before calling it a change.
                  AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                        c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0)
              OR ((isc.EXTRA LIKE '%auto_increment%') <> (c.IsAutoIncrement = 1))
              -- Invisible-column visibility differs. Gated behind SchemaSmith_SupportsInvisibleColumn(): below
              -- the floor (MySQL 8.0.23 / MariaDB 10.3) the column can never actually become invisible (the
              -- degrade guard above already reports it), so ignore the difference there or it churns every run.
              -- Symmetric in both directions -- a declared column newly marked invisible (visible -> invisible)
              -- and one whose Invisible flag was removed (invisible -> visible) both trip this <> compare.
              OR (SchemaSmith_SupportsInvisibleColumn() = 1 AND (isc.EXTRA LIKE '%INVISIBLE%') <> (c.IsInvisible = 1))
          OR (SchemaSmith_SupportsSystemVersioning() = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables vt
                           WHERE vt.TableKey = c.TableKey
                             AND vt.TABLE_TYPE = 'SYSTEM VERSIONED')
              AND (isc.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%') <> (c.IsWithoutSystemVersioning = 1))
              -- Column SRID differs. Gated behind SchemaSmith_SupportsColumnSrid() (MySQL 8.0.3+; MariaDB
              -- never -- the degrade guard above already reports it there), so ignore the difference below
              -- the floor or it churns every run. isc.SRS_ID cannot be read directly here (absent on
              -- MariaDB -- see SchemaSmith_ColumnSrid); <=> is null-safe so an unrestricted<->restricted
              -- change (NULL on one side) is detected the same as a value change on both sides.
              OR (SchemaSmith_SupportsColumnSrid() = 1
                  AND NOT (SchemaSmith_ColumnSrid(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) <=> c.Srid))
              -- Comment differs (symmetric: covers added, changed, and cleared -- a declared NULL
              -- comment against a live comment counts as a difference the same as a value change).
              OR (CAST(COALESCE(isc.COLUMN_COMMENT, '') AS BINARY) != CAST(COALESCE(c.Comment, '') AS BINARY))
              -- ON UPDATE CURRENT_TIMESTAMP[(n)] differs (symmetric: added, changed -- e.g. a precision
              -- change --, or removed). No SchemaSmith_Supports... gate: unlike Invisible/Srid above,
              -- this clause predates both engines' hard floors, so it is always legal to compare/emit.
              OR (CAST(COALESCE(SchemaSmith_ColumnOnUpdateClause(isc.EXTRA), '') AS BINARY) != CAST(COALESCE(c.OnUpdateCurrentTimestamp, '') AS BINARY))
          OR (VERSION() LIKE '%MariaDB%'
              AND CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                  != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                    COALESCE(c.CompareCheckExpression, ''),
                    COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
          -- A TABLE-level check carrying the column's name, which the name-based compare above cannot tell from the
          -- column's own: the column is modified so its own check replaces it (see _SchemaSmith_TableLevelColumnChecks).
          OR (c.CompareCheckExpression IS NOT NULL
              AND EXISTS (SELECT 1 FROM _SchemaSmith_TableLevelColumnChecks tl
                           WHERE tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey))
          );

        -- Materialize: fold each table's column modifications into one multi-clause ALTER, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyColStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_ModifyColStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT,
                                                            TableName VARCHAR(128) COLLATE utf8mb4_bin DEFAULT NULL,
                                                            OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF',
                                                            CopyRows TINYINT NOT NULL DEFAULT 0,
                                                            NumberedColumn TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- The same-named table-level check goes with the MODIFY, or first (a lower RowId) where STEP 3.5 replaces the
        -- column: from MariaDB 11.4.13 / 13.0.2 the column's own check is refused with it in place (1826), and below
        -- that the two coexist and the column stays text.
        INSERT INTO _SchemaSmith_ModifyColStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      ' DROP CONSTRAINT `', REPLACE(tl.ConstraintName, '`', '``'), '`')
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL AND mo.DropChecks IS NULL
        ORDER BY c.TableName, c.ColumnName;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(tl.TableName, '.', tl.ConstraintName), 'dropped'
        FROM _SchemaSmith_TableLevelColumnChecks tl
        JOIN _SchemaSmith_Columns c ON c.TableKey = tl.TableKey AND c.ColumnKey = tl.ColumnKey
        JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        WHERE t.NewTable = 0 AND c.NewColumn = 0 AND c.CompareCheckExpression IS NOT NULL AND mo.DropChecks IS NULL;
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT INTO _SchemaSmith_ModifyColStmts (Stmt, TableName, OnlineMode, CopyRows, NumberedColumn)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName, ' ',
                      COALESCE(MAX(mo.DropChecks), ''),
                      GROUP_CONCAT(CONCAT('MODIFY COLUMN ', c.ColumnScript) ORDER BY c.ColumnName SEPARATOR ', '),
                      IF(MAX(mo.CopyRows) = 1, ', ALGORITHM=COPY', '')),
               SchemaSmith_StripBacktickWrapping(c.TableName), MAX(t.OnlineMode), COALESCE(MAX(mo.CopyRows), 0),
               MAX(IF(c.IsAutoIncrement = 1 AND isc.EXTRA NOT LIKE '%auto_increment%', CONCAT(c.TableName, ' WHERE ', c.ColumnName), NULL))
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_ModifyOptions mo ON mo.TableName = c.TableName
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
            AND isc.ColumnKey = c.ColumnKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 0
          AND NOT (
              ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
               AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
              OR
              ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
               AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
              OR
              -- Generated both ways, but switching between VIRTUAL and STORED
              (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
               AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
          )
          -- A desired expression-form default this target cannot legally MODIFY into (below MySQL
          -- 8.0.13 / see the degrade guard above) drops the whole column out of this pass; its
          -- current default is left in place rather than emitting a MODIFY that would hit a syntax error.
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
          AND (
              CASE WHEN UPPER(c.CompareDataType) LIKE 'ENUM%' OR UPPER(c.CompareDataType) LIKE 'SET%'
                     OR UPPER(isc.COLUMN_TYPE) LIKE 'ENUM%' OR UPPER(isc.COLUMN_TYPE) LIKE 'SET%'
                   THEN CAST(SchemaSmith_UpperDataType(isc.COLUMN_TYPE) AS BINARY) != CAST(SchemaSmith_UpperDataType(c.CompareDataType) AS BINARY)
                   ELSE SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(isc.COLUMN_TYPE), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                     != SchemaSmith_StripIntDisplayWidth(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.CompareDataType), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')) END
              OR (isc.IS_NULLABLE = 'YES' AND c.IsNullable = 0)
              OR (isc.IS_NULLABLE = 'NO' AND c.IsNullable = 1)
              OR (c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) != '' AND c.IsAutoIncrement = 0
                  AND (SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NULL OR CAST(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) AS BINARY) != CAST(SchemaSmith_NormalizeDeclaredDefault(c.DefaultValue) AS BINARY)
                   OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1)
                  -- A DECIMAL default comes back at the column's scale ('0' declared, '0.00' stored), which
                  -- never matched as text and re-ALTERed the column on every deploy.
                  AND SchemaSmith_NumericDefaultsEqual(SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT),
                                                      c.DefaultValue, isc.DATA_TYPE) = 0
                  AND SchemaSmith_ExpressionDefaultsEqual(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 0
                  AND (SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                                                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'default',
                                                        c.DefaultValue, IFNULL(isc.COLUMN_DEFAULT, '')) = 0 OR SchemaSmith_DefaultKindsDiffer(isc.COLUMN_DEFAULT, isc.EXTRA, c.DefaultValue) = 1))
              OR ((c.DefaultValue IS NULL OR TRIM(c.DefaultValue) = '') AND SchemaSmith_NormalizeColumnDefault(isc.COLUMN_DEFAULT) IS NOT NULL)
              OR (c.Collation IS NOT NULL AND TRIM(c.Collation) != '' AND CAST(isc.COLLATION_NAME AS BINARY) != CAST(c.Collation AS BINARY))
              OR (c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != '' AND isc.CHARACTER_SET_NAME IS NOT NULL
                  AND CAST(IF(LOWER(TRIM(isc.CHARACTER_SET_NAME)) = 'utf8', 'utf8mb3', LOWER(TRIM(isc.CHARACTER_SET_NAME))) AS BINARY)
                  != CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
              OR (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
                  AND (isc.GENERATION_EXPRESSION IS NULL OR CAST(TRIM(isc.GENERATION_EXPRESSION) AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY))
                  AND CAST(IFNULL(TRIM(SchemaSmith_ExpressionDefaultText(isc.GENERATION_EXPRESSION)), '') AS BINARY) != CAST(TRIM(c.GeneratedExpression) AS BINARY)
                  -- #242: the texts always differ once the engine has reformatted the expression; ask what was
                  -- actually applied before calling it a change.
                  AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                        'COLUMN', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'generated',
                        c.GeneratedExpression, IFNULL(isc.GENERATION_EXPRESSION, '')) = 0)
              OR ((isc.EXTRA LIKE '%auto_increment%') <> (c.IsAutoIncrement = 1))
              -- Invisible-column visibility differs. Gated behind SchemaSmith_SupportsInvisibleColumn(): below
              -- the floor (MySQL 8.0.23 / MariaDB 10.3) the column can never actually become invisible (the
              -- degrade guard above already reports it), so ignore the difference there or it churns every run.
              -- Symmetric in both directions -- a declared column newly marked invisible (visible -> invisible)
              -- and one whose Invisible flag was removed (invisible -> visible) both trip this <> compare.
              OR (SchemaSmith_SupportsInvisibleColumn() = 1 AND (isc.EXTRA LIKE '%INVISIBLE%') <> (c.IsInvisible = 1))
          OR (SchemaSmith_SupportsSystemVersioning() = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables vt
                           WHERE vt.TableKey = c.TableKey
                             AND vt.TABLE_TYPE = 'SYSTEM VERSIONED')
              AND (isc.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%') <> (c.IsWithoutSystemVersioning = 1))
              -- Column SRID differs. Gated behind SchemaSmith_SupportsColumnSrid() (MySQL 8.0.3+; MariaDB
              -- never -- the degrade guard above already reports it there), so ignore the difference below
              -- the floor or it churns every run. isc.SRS_ID cannot be read directly here (absent on
              -- MariaDB -- see SchemaSmith_ColumnSrid); <=> is null-safe so an unrestricted<->restricted
              -- change (NULL on one side) is detected the same as a value change on both sides.
              OR (SchemaSmith_SupportsColumnSrid() = 1
                  AND NOT (SchemaSmith_ColumnSrid(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName)) <=> c.Srid))
              -- Comment differs (symmetric: covers added, changed, and cleared -- a declared NULL
              -- comment against a live comment counts as a difference the same as a value change).
              OR (CAST(COALESCE(isc.COLUMN_COMMENT, '') AS BINARY) != CAST(COALESCE(c.Comment, '') AS BINARY))
              -- ON UPDATE CURRENT_TIMESTAMP[(n)] differs (symmetric: added, changed -- e.g. a precision
              -- change --, or removed). No SchemaSmith_Supports... gate: unlike Invisible/Srid above,
              -- this clause predates both engines' hard floors, so it is always legal to compare/emit.
              OR (CAST(COALESCE(SchemaSmith_ColumnOnUpdateClause(isc.EXTRA), '') AS BINARY) != CAST(COALESCE(c.OnUpdateCurrentTimestamp, '') AS BINARY))
          OR (VERSION() LIKE '%MariaDB%'
              AND CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '') AS BINARY)
                  != CAST(COALESCE(SchemaSmith_NormalizeCheckExpression(c.CompareCheckExpression), '') AS BINARY)
              AND SchemaSmith_ExpressionMapUnchanged(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName),
                    'CHECK', SchemaSmith_StripBacktickWrapping(c.ColumnName), 'expression',
                    COALESCE(c.CompareCheckExpression, ''),
                    COALESCE(SchemaSmith_NormalizeCheckExpression(SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), SchemaSmith_StripBacktickWrapping(c.ColumnName))), '')) = 0)
          -- A TABLE-level check carrying the column's name, which the name-based compare above cannot tell from the
          -- column's own: the column is modified so its own check replaces it (see _SchemaSmith_TableLevelColumnChecks).
          OR (c.CompareCheckExpression IS NOT NULL
              AND EXISTS (SELECT 1 FROM _SchemaSmith_TableLevelColumnChecks tl
                           WHERE tl.TableKey = c.TableKey AND tl.ColumnKey = c.ColumnKey))
          )
        GROUP BY c.TableName;

        -- After RENAME COLUMN MariaDB lists the column's own check under the old name, so the lines above do not find it and
        -- a MODIFY that leaves it out removes it unsaid. What was listed before the statements and is gone after them is logged.
        SET @ss_reads_checks = VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1005 AND EXISTS (SELECT 1 FROM _SchemaSmith_ModifyColStmts WHERE TableName IS NOT NULL);
        IF @ss_reads_checks = 1 THEN
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColumnChecksSeen;
            CREATE TEMPORARY TABLE _SchemaSmith_ColumnChecksSeen (
                RowId INT AUTO_INCREMENT PRIMARY KEY,
                Seen TINYINT NOT NULL,
                TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                Clause TEXT COLLATE utf8mb4_bin,
                ColumnName VARCHAR(260),
                IsDeclared TINYINT,
                IsStale TINYINT
            ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            SET @v_mtDbCi = v_DbCi, @ss_checks_seen = 1;
            SET @exec_sql = CONCAT(
                'INSERT INTO _SchemaSmith_ColumnChecksSeen (Seen, TableName, ConstraintName, Clause, ColumnName, IsDeclared, IsStale) ',
                'SELECT ', @ss_checks_seen, ', CONVERT(cc.TABLE_NAME USING utf8mb4), CONVERT(cc.CONSTRAINT_NAME USING utf8mb4), SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), ',
                '       col.ColumnName, TRIM(COALESCE(col.CompareCheckExpression, '''')) <> '''', isc.ColumnKey IS NULL ',
                'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
                'JOIN _SchemaSmith_Columns col ON col.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) ',
                '                             AND LOCATE(CAST(col.ColumnName AS BINARY), CAST(CONVERT(cc.CHECK_CLAUSE USING utf8mb4) AS BINARY)) > 0 ',
                'JOIN _SchemaSmith_ModifyColStmts m ON m.TableName = SchemaSmith_StripBacktickWrapping(col.TableName) ',
                'LEFT JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = col.TableKey AND isc.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
                'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
                '  AND cc.LEVEL = ''Column''');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
        END IF;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ModifyColStmts) INTO @v_modifycol_id;
        WHILE @v_modifycol_id IS NOT NULL DO
            SELECT Stmt, OnlineMode, TableName, CopyRows, NumberedColumn INTO @exec_sql, @ss_online_mode, @ss_online_table, @ss_copy_rows, @ss_numbered FROM _SchemaSmith_ModifyColStmts WHERE RowId = @v_modifycol_id;
            -- Each table's statement is logged just before it runs, so its form line follows it.
            IF @ss_online_table IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Modify column: ', @exec_sql));
            END IF;
            -- Only where a 0 is stored: under the mode that keeps it, MariaDB turns a NULL into 0 and does not number it.
            SET @ss_keep_zero = 0;
            IF @ss_numbered IS NOT NULL THEN
                SET @ss_numbered_name = REPLACE(@ss_numbered, ' WHERE ', '.');
                SET @ss_numbered = CONCAT('(SELECT 1 FROM `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)), '`.', @ss_numbered);
                SET @ss_numbered = CONCAT('SELECT EXISTS ', @ss_numbered, ' = 0), EXISTS ', @ss_numbered, ' IS NULL) INTO @ss_keep_zero, @ss_to_number');
                PREPARE stmt FROM @ss_numbered;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                IF @ss_keep_zero = 1 AND @ss_to_number = 1 AND VERSION() LIKE '%MariaDB%' THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  ', @ss_numbered_name, ' becomes AUTO_INCREMENT and holds both 0 and NULL. MariaDB can keep the 0 or number the NULL rows, not both. The column stays as it was. Give those rows a value in a Before script.'));
                    SIGNAL SQLSTATE 'HY000' SET MESSAGE_TEXT = 'A column that becomes AUTO_INCREMENT holds both 0 and NULL (the line above names it)';
                END IF;
            END IF;
            CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 1, IF(@ss_copy_rows = 1, 2, 0), p_DatabaseName, @ss_online_table, @ss_online_form);
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', a.ObjectName, 'dropped'
              FROM _SchemaSmith_ModifyColAudit a
             WHERE a.TableName = @ss_online_table AND a.IsDroppedCheck = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', g.ObjectName, 'dropped'
              FROM _SchemaSmith_ModifyColAudit a
              JOIN _SchemaSmith_OwnChecksGoing g ON g.ObjectName = a.ObjectName COLLATE utf8mb4_bin
             WHERE a.TableName = @ss_online_table AND a.IsDroppedCheck = 0;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
            SELECT CONNECTION_ID(), 'column', a.ObjectName, 'modified', @ss_online_form
              FROM _SchemaSmith_ModifyColAudit a
             WHERE a.TableName = @ss_online_table AND a.IsDroppedCheck = 0;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ModifyColStmts WHERE RowId > @v_modifycol_id) INTO @v_modifycol_id;
        END WHILE;
        IF @ss_reads_checks = 1 THEN
            SET @ss_checks_seen = 2;
            SET @exec_sql = CONCAT(
                'INSERT INTO _SchemaSmith_ColumnChecksSeen (Seen, TableName, ConstraintName, Clause, ColumnName, IsDeclared, IsStale) ',
                'SELECT ', @ss_checks_seen, ', CONVERT(cc.TABLE_NAME USING utf8mb4), CONVERT(cc.CONSTRAINT_NAME USING utf8mb4), SchemaSmith_CleanCheckClause(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), ',
                '       col.ColumnName, TRIM(COALESCE(col.CompareCheckExpression, '''')) <> '''', isc.ColumnKey IS NULL ',
                'FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ',
                'JOIN _SchemaSmith_Columns col ON col.TableKey = SchemaSmith_IdentifierKey(cc.TABLE_NAME) ',
                '                             AND LOCATE(CAST(col.ColumnName AS BINARY), CAST(CONVERT(cc.CHECK_CLAUSE USING utf8mb4) AS BINARY)) > 0 ',
                'JOIN _SchemaSmith_ModifyColStmts m ON m.TableName = SchemaSmith_StripBacktickWrapping(col.TableName) ',
                'LEFT JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = col.TableKey AND isc.ColumnKey = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME) ',
                'WHERE cc.CONSTRAINT_SCHEMA = @v_mtDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(', QUOTE(p_DatabaseName), ') ',
                '  AND cc.LEVEL = ''Column''');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LostColumnChecks;
            CREATE TEMPORARY TABLE _SchemaSmith_LostColumnChecks (RowId INT AUTO_INCREMENT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci AS
            SELECT b.TableName, b.ConstraintName, MIN(b.Clause) AS Clause, COUNT(*) AS Candidates, MIN(b.ColumnName) AS ColumnName
              FROM _SchemaSmith_ColumnChecksSeen b
             WHERE b.Seen = 1 AND b.IsStale = 1
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ColumnChecksSeen a
                                WHERE a.Seen = 2 AND a.TableName = b.TableName AND (a.ConstraintName = b.ConstraintName OR a.Clause = b.Clause))
             GROUP BY b.TableName, b.ConstraintName
            HAVING COUNT(*) > 1 OR MAX(b.IsDeclared) = 0;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  `', SchemaSmith_EscapeBackticks(TableName), '`', IF(Candidates = 1, CONCAT('.', ColumnName), ''),
                                           ' drops its CHECK (', Clause, '), which the package does not declare')
              FROM _SchemaSmith_LostColumnChecks ORDER BY TableName, ConstraintName;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), 'dropped'
              FROM _SchemaSmith_LostColumnChecks ORDER BY TableName, ConstraintName;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LostColumnChecks;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColumnChecksSeen;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyColAudit;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyColStmts;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ModifyOptions;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableLevelColumnChecks;

    -- =======================
    -- STEP 3.5: GENERATED STATUS CHANGES (via DROP+ADD)
    -- =======================
    -- No ALTER changes whether a column is generated, or its kind. The drop and the add are one statement: an ordinary
    -- column's values go with its drop, so an expression the server refuses must change nothing (#929). MariaDB reads the
    -- rows against the new column's own check only in a copy (see STEP 3).
    CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenStatusColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_GenStatusColumns (RowId INT AUTO_INCREMENT PRIMARY KEY)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci AS
    SELECT c.TableName, c.ColumnName, c.ColumnScript,
           CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)) AS AuditName,
           CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                  SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.TableName)), '` ') AS AlterTable,
           CONCAT('DROP COLUMN `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '`') AS DropClause,
           IF(VERSION() LIKE '%MariaDB%' AND c.CompareCheckExpression IS NOT NULL, ', ALGORITHM=COPY', '') AS CopyClause
    FROM _SchemaSmith_Columns c
    INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
    INNER JOIN _SchemaSmith_CatColumns isc
        ON isc.TableKey = c.TableKey
        AND isc.ColumnKey = c.ColumnKey
    WHERE t.NewTable = 0
      AND c.NewColumn = 0
      AND (
          ((isc.GENERATION_EXPRESSION IS NOT NULL AND isc.GENERATION_EXPRESSION != '')
           AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = ''))
          OR
          ((isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
           AND (c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''))
          OR
          -- Generated both ways, but switching between VIRTUAL and STORED
          (IFNULL(isc.GENERATION_EXPRESSION, '') != '' AND IFNULL(TRIM(c.GeneratedExpression), '') != ''
           AND SchemaSmith_GeneratedKindChanged(isc.EXTRA, c.GeneratedType) = 1)
      );

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Recreate columns (generated status changes)');
    IF p_WhatIf = 1 THEN
        -- A drop and a create, as each is.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', g.AuditName, a.ActionType
        FROM _SchemaSmith_GenStatusColumns g
        CROSS JOIN (SELECT 1 AS Seq, 'wouldDrop' AS ActionType UNION ALL SELECT 2, 'wouldCreate') a
        ORDER BY g.TableName, g.ColumnName, a.Seq;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(AlterTable, DropClause, ', ADD COLUMN ', ColumnScript, CopyClause)
        FROM _SchemaSmith_GenStatusColumns
        ORDER BY TableName, ColumnName;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Recreate column: ', AuditName)
        FROM _SchemaSmith_GenStatusColumns
        ORDER BY TableName, ColumnName;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenStatusStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_GenStatusStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(200), Stmt MEDIUMTEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_GenStatusStmts (TableName, Stmt)
        SELECT TableName, CONCAT(MIN(AlterTable), GROUP_CONCAT(DropClause ORDER BY ColumnName SEPARATOR ', '), ', ',
                                 GROUP_CONCAT(CONCAT('ADD COLUMN ', ColumnScript) ORDER BY ColumnName SEPARATOR ', '), MAX(CopyClause))
        FROM _SchemaSmith_GenStatusColumns
        GROUP BY TableName
        ORDER BY TableName;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenStatusStmts) INTO @v_genstatus_id;
        WHILE @v_genstatus_id IS NOT NULL DO
            SELECT TableName, Stmt INTO @v_genstatus_table, @exec_sql FROM _SchemaSmith_GenStatusStmts WHERE RowId = @v_genstatus_id;
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            -- After the statement, so a refused one is not reported as made.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'constraint', k.ObjectName, 'dropped'
            FROM _SchemaSmith_GenStatusColumns g
            JOIN _SchemaSmith_OwnChecksGoing k ON k.ObjectName = g.AuditName COLLATE utf8mb4_bin
            WHERE g.TableName = @v_genstatus_table;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column', g.AuditName, a.ActionType
            FROM _SchemaSmith_GenStatusColumns g
            CROSS JOIN (SELECT 1 AS Seq, 'dropped' AS ActionType UNION ALL SELECT 2, 'created') a
            WHERE g.TableName = @v_genstatus_table
            ORDER BY g.ColumnName, a.Seq;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenStatusStmts WHERE RowId > @v_genstatus_id) INTO @v_genstatus_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenStatusStmts;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenStatusColumns;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OwnChecksGoing;

    -- =======================
    -- STEP 4: DROP UNUSED COLUMNS
    -- =======================
    -- Drop columns that exist in the database but are not in the JSON definition
    -- Must drop dependencies first (FKs, check constraints, indexes, generated columns)
    --
    -- Note: We use helper temp tables to avoid MySQL's "Can't reopen table" error
    -- (Error 1137) which occurs when a temp table is referenced multiple times
    -- in the same query (including in subqueries).

    -- Create helper table to copy defined columns (avoids referencing _SchemaSmith_Columns multiple times)
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DefinedColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_DefinedColumns (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        OldName VARCHAR(128) NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        OldNameKey VARCHAR(260) COLLATE utf8mb4_bin NULL,
        INDEX idx_table_col (TableKey, ColumnKey),
        INDEX idx_table_old (TableKey, OldNameKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT INTO _SchemaSmith_DefinedColumns (TableName, ColumnName, OldName, TableKey, ColumnKey, OldNameKey)
    SELECT
        SchemaSmith_StripBacktickWrapping(c.TableName),
        SchemaSmith_StripBacktickWrapping(c.ColumnName),
        CASE WHEN c.OldName IS NOT NULL THEN SchemaSmith_StripBacktickWrapping(c.OldName) ELSE NULL END,
        c.TableKey, c.ColumnKey, c.OldNameKey
    FROM _SchemaSmith_Columns c;

    -- Create helper table for columns to drop (used by all subsequent cursors)
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColumnsToDrop;
    -- TableName is the package's spelling and ColumnName the catalog's: both are what the DDL below names. The keys
    -- are what every later catalog comparison uses.
    CREATE TEMPORARY TABLE _SchemaSmith_ColumnsToDrop (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ColumnName),
        KEY ix_ctd_key (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Identify columns to drop: exist in DB but not in JSON definition. Column names compare through their keys:
    -- the engine treats a column spelled differently only in case as the same column, so it is never dropped.
    CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
    INSERT INTO _SchemaSmith_ColumnsToDrop (TableName, ColumnName, TableKey, ColumnKey)
    SELECT
        SchemaSmith_StripBacktickWrapping(t.TableName) AS TableName,
        isc.COLUMN_NAME AS ColumnName,
        isc.TableKey,
        isc.ColumnKey
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatColumns isc
        ON isc.TableKey = t.TableKey
    LEFT JOIN _SchemaSmith_DefinedColumns dc
        ON dc.TableKey = t.TableKey
        AND (
            dc.ColumnKey = isc.ColumnKey
            OR (dc.OldName IS NOT NULL AND dc.OldNameKey = isc.ColumnKey)
        )
    WHERE t.NewTable = 0
      AND dc.ColumnName IS NULL
      -- A system-versioned table's ROW START / ROW END columns are the engine's: never dropped by absence.
      AND SchemaSmith_IsSystemTimePeriodColumn(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
      AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
      AND p_DropColumnsRemovedFromProduct = 1
      AND COALESCE(t.DropColumnsRemovedFromProduct, 1) = 1;

    -- No-drop protection tier (#270): capture columns that WOULD have been dropped by absence but
    -- are suppressed. Same by-absence predicate as the _SchemaSmith_ColumnsToDrop build above, minus
    -- the env p_DropColumnsRemovedFromProduct gate (protection forces it false) but keeping the
    -- per-table opt-out. Materialize the INFORMATION_SCHEMA read first (Index-B crash-safety), then
    -- a discrete audit insert. Audit rows only, so it runs regardless of p_WhatIf.
    IF p_CaptureWouldDrop = 1 THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropColumns;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropColumns (
            RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT INTO _SchemaSmith_WouldDropColumns (TableName, ColumnName)
        SELECT SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = t.TableKey
        LEFT JOIN _SchemaSmith_DefinedColumns dc
            ON dc.TableKey = t.TableKey
            AND (
                dc.ColumnKey = isc.ColumnKey
                OR (dc.OldName IS NOT NULL AND dc.OldNameKey = isc.ColumnKey)
            )
        WHERE t.NewTable = 0
          AND SchemaSmith_IsSystemTimePeriodColumn(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
          AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_DatabaseName, SchemaSmith_StripBacktickWrapping(t.TableName), isc.COLUMN_NAME) = 0
          AND dc.ColumnName IS NULL
          AND COALESCE(t.DropColumnsRemovedFromProduct, 1) = 1;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', CONCAT(p_DatabaseName, '.', TableName, '.', ColumnName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropColumns;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropColumns;
    END IF;

    -- OnlineApply: each table's mode, for the column drops below.
    CALL SchemaSmith_StageOnlineApply();

    -- WhatIf takes the same path and skips only the statements, so it previews the keys, indexes and generated columns
    -- that go with each column, and records them for the later steps that would otherwise find them again.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop unused columns');
    IF EXISTS (SELECT 1 FROM _SchemaSmith_ColumnsToDrop) THEN
        -- With checks off the engine makes the change over a key it was not shown, so the keys are read first. A preview
        -- runs no statement for the engine to refuse, and says what it did not check.
        IF @@SESSION.foreign_key_checks = 0 THEN
            CALL SchemaSmith_ResolveDeferredSkips(p_DatabaseName, 'a column drop');
        ELSEIF p_WhatIf = 1 THEN
            CALL SchemaSmith_NoteDeferredSkips('a column drop');
        ELSE
            SET v_DeferredAction = 'a column drop';
        END IF;
        -- First, drop foreign keys that reference columns we're about to drop
        -- Note: Uses a helper table keyed on (TableName, ConstraintName), same shape as
        -- SchemaSmith_ForeignKeyQuench's _SchemaSmith_ModifiedFKs, with two separate INSERTs to
        -- avoid the MySQL optimizer bug where an OR in a JOIN against
        -- INFORMATION_SCHEMA.KEY_COLUMN_USAGE with multiple temp table rows produces incorrect
        -- (empty) results. The PRIMARY KEY also dedupes a self-referencing FK that shows up in
        -- both branches (an improvement over the original's per-branch-only DISTINCT, which
        -- could otherwise attempt to drop the same FK twice and error on the second attempt).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_FKsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            LostWith VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- Branch 1: FK source columns being dropped
        INSERT IGNORE INTO _SchemaSmith_FKsToDrop (TableName, ConstraintName)
        SELECT DISTINCT
            CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
            ON kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
            AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = ctd.TableKey
            AND SchemaSmith_NameKeyCI(kcu.COLUMN_NAME) = ctd.ColumnKey
        INNER JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
            ON tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA)
            AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(kcu.TABLE_NAME)
            AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME)
            AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

        -- Branch 2: FK referenced (target) columns being dropped
        -- One in another database has stopped the deploy in SchemaSmith_DestructiveChangeGate (#1106).
        INSERT IGNORE INTO _SchemaSmith_FKsToDrop (TableName, ConstraintName, LostWith)
        SELECT DISTINCT
            CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            IF(SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = ctd.TableKey, NULL, CONCAT(ctd.TableName, '.', ctd.ColumnName))
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
            ON kcu.TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */ AND kcu.REFERENCED_TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_SCHEMA) = v_DbKey
            AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) = ctd.TableKey
            AND SchemaSmith_NameKeyCI(kcu.REFERENCED_COLUMN_NAME) = ctd.ColumnKey
        INNER JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
            ON tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA)
            AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(kcu.TABLE_NAME)
            AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME)
            AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop FK for column: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
        FROM _SchemaSmith_FKsToDrop;
        -- Another table's key that goes for good: the package does not declare it, and does not drop it either, by itself or
        -- with its table.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  WARNING: Foreign key ', k.TableName, '.', k.ConstraintName, ' goes with column ', k.LostWith,
                                       ', which the package removes. The package does not declare the key, so nothing puts it back')
        FROM _SchemaSmith_FKsToDrop k
        LEFT JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(k.TableName)
        WHERE k.LostWith IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                           WHERE f.TableKey = SchemaSmith_IdentifierKey(k.TableName) AND f.KeyNameKey = SchemaSmith_NameKeyCI(k.ConstraintName))
          AND NOT (t.TableKey IS NOT NULL AND COALESCE(@ss_drop_foreign_keys_removed, 1) = 1 AND COALESCE(t.DropForeignKeysRemovedFromProduct, 1) = 1)
          AND NOT (t.TableKey IS NULL AND p_DropTablesRemovedFromProduct = 1
                   AND EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                                WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                                  AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                  AND po.ObjectType = 'TABLE' AND COALESCE(po.PreventDrop, 0) = 0
                                  AND SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(k.TableName))
                   AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e
                                    WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(k.TableName)));

        -- Materialize: fold each table's FK drops into one multi-clause ALTER, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropForColStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_FKDropForColStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FKDropForColStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
        FROM _SchemaSmith_FKsToDrop
        GROUP BY TableName;

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropForColStmts) INTO @v_fkcol_id;
            WHILE @v_fkcol_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_FKDropForColStmts WHERE RowId = @v_fkcol_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropForColStmts WHERE RowId > @v_fkcol_id) INTO @v_fkcol_id;
            END WHILE;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropForColStmts;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
        FROM _SchemaSmith_FKsToDrop;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;

        -- Drop check constraints that reference columns being dropped
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CKsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_CKsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- A check references the column when its clause holds the quoted name, compared as the server compares column names.
        -- Not LIKE: "_" and "%" in a name are wildcards there.
        -- INFORMATION_SCHEMA.CHECK_CONSTRAINTS does not exist on MySQL 5.7 and MySQL binds
        -- INFORMATION_SCHEMA references at CREATE time, so the read lives only inside this
        -- dynamically-built string, gated by SchemaSmith_SupportsCheckConstraints() (see
        -- GenerateTableJson for the full rationale). Below the floor there are no check
        -- constraints to drop, so _SchemaSmith_CKsToDrop simply stays unpopulated by this step.
        IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
            SET @v_ckDbName = p_DatabaseName;
            SET @v_ckSql = CONCAT('INSERT IGNORE INTO _SchemaSmith_CKsToDrop (TableName, ConstraintName)
SELECT DISTINCT
    CONVERT(tc.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
    CONVERT(cc.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
FROM _SchemaSmith_ColumnsToDrop ctd
INNER JOIN INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
    ON cc.CONSTRAINT_SCHEMA = @v_ckDbName AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(@v_ckDbName)
    AND LOCATE(CONCAT(''`'', SchemaSmith_EscapeBackticks(ctd.ColumnName), ''`'') COLLATE utf8mb4_general_ci, CONVERT(cc.CHECK_CLAUSE USING utf8mb4) COLLATE utf8mb4_general_ci) > 0
INNER JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
    ON tc.CONSTRAINT_SCHEMA = cc.CONSTRAINT_SCHEMA AND SchemaSmith_IdentifierKey(tc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA)
    AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME)
    AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = ctd.TableKey
    AND tc.CONSTRAINT_TYPE = ''CHECK''', SchemaSmith_CheckTableJoin());
            PREPARE stmt FROM @v_ckSql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
        END IF;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop check constraint for column: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` ', SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
        FROM _SchemaSmith_CKsToDrop;

        -- Materialize: fold each table's check-constraint drops into one multi-clause ALTER, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CKDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_CKDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_CKDropStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT(SchemaSmith_DropCheckClause(), ' `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
        FROM _SchemaSmith_CKsToDrop
        GROUP BY TableName;

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CKDropStmts) INTO @v_ckcol_id;
            WHILE @v_ckcol_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_CKDropStmts WHERE RowId = @v_ckcol_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CKDropStmts WHERE RowId > @v_ckcol_id) INTO @v_ckcol_id;
            END WHILE;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CKDropStmts;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(TableName, '.', ConstraintName), IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
        FROM _SchemaSmith_CKsToDrop;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CKsToDrop;

        -- Drop indexes that use columns being dropped
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_IdxsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT IGNORE INTO _SchemaSmith_IdxsToDrop (TableName, IndexName)
        SELECT DISTINCT
            CONVERT(s.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            CONVERT(s.INDEX_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN INFORMATION_SCHEMA.STATISTICS s
            ON s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
            AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = ctd.TableKey
            AND SchemaSmith_NameKeyCI(s.COLUMN_NAME) = ctd.ColumnKey
        WHERE UPPER(s.INDEX_NAME) != 'PRIMARY';

        -- Message text preserves the original standalone "DROP INDEX ... ON ..." wording even
        -- though the statement actually executed below uses the equivalent
        -- "ALTER TABLE ... DROP INDEX ..." form so multiple indexes on the same table can fold
        -- into one statement.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop index for column: DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`')
        FROM _SchemaSmith_IdxsToDrop;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_IdxDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_IdxDropStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '`') ORDER BY IndexName SEPARATOR ', '))
        FROM _SchemaSmith_IdxsToDrop
        GROUP BY TableName;

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IdxDropStmts) INTO @v_idxcol_id;
            WHILE @v_idxcol_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_IdxDropStmts WHERE RowId = @v_idxcol_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_IdxDropStmts WHERE RowId > @v_idxcol_id) INTO @v_idxcol_id;
            END WHILE;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxDropStmts;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
        FROM _SchemaSmith_IdxsToDrop;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxsToDrop;

        -- Drop the generated columns before the ones they read
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_GenColsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            Pass INT NOT NULL DEFAULT 0,
            PRIMARY KEY (TableName, ColumnName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- INSERT IGNORE: a generated column referencing two-or-more dropped columns produces
        -- multiple join rows for the same (TableName, ColumnName); the original loop had no
        -- DISTINCT here either, but the folded form needs the PK to hold a single row per column.
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT IGNORE INTO _SchemaSmith_GenColsToDrop (TableName, ColumnName)
        SELECT
            CONVERT(isc_gen.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            CONVERT(isc_gen.COLUMN_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN _SchemaSmith_CatColumns isc_gen
            ON isc_gen.TableKey = ctd.TableKey
            AND isc_gen.GENERATION_EXPRESSION IS NOT NULL
            AND isc_gen.GENERATION_EXPRESSION != ''
            AND LOCATE(CONCAT('`', SchemaSmith_EscapeBackticks(ctd.ColumnName), '`') COLLATE utf8mb4_general_ci, CONVERT(isc_gen.GENERATION_EXPRESSION USING utf8mb4) COLLATE utf8mb4_general_ci) > 0
        -- Only drop generated columns that are also not in the definition
        -- (use _SchemaSmith_DefinedColumns to avoid MySQL's "Can't reopen table" error)
        LEFT JOIN _SchemaSmith_DefinedColumns dc_gen
            ON dc_gen.TableKey = ctd.TableKey
            AND dc_gen.ColumnKey = isc_gen.ColumnKey
        WHERE dc_gen.ColumnName IS NULL;
        -- One removed on its own reads nothing that goes.
        INSERT IGNORE INTO _SchemaSmith_GenColsToDrop (TableName, ColumnName)
        SELECT CONVERT(isc.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci, CONVERT(isc.COLUMN_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = ctd.TableKey
            AND isc.ColumnKey = ctd.ColumnKey
        WHERE isc.GENERATION_EXPRESSION IS NOT NULL
          AND isc.GENERATION_EXPRESSION != '';
        -- MySQL 5.7 and early 8.0 refuse a statement that drops a column together with the generated column that reads it
        -- (3108). A column that another one reads goes in a later statement of its own, the last in the table first: a
        -- generated column reads only those before it.
        UPDATE _SchemaSmith_GenColsToDrop g
           SET g.Pass = 1
         WHERE EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns reader
                        WHERE reader.TableKey = SchemaSmith_IdentifierKey(g.TableName)
                          AND reader.ColumnKey <> SchemaSmith_NameKeyCI(g.ColumnName)
                          AND LOCATE(CONCAT('`', SchemaSmith_EscapeBackticks(g.ColumnName), '`') COLLATE utf8mb4_general_ci, CONVERT(reader.GENERATION_EXPRESSION USING utf8mb4) COLLATE utf8mb4_general_ci) > 0);
        UPDATE _SchemaSmith_GenColsToDrop g
           SET g.Pass = 10000 - (SELECT self.ORDINAL_POSITION FROM _SchemaSmith_CatColumns self
                                  WHERE self.TableKey = SchemaSmith_IdentifierKey(g.TableName)
                                    AND self.ColumnKey = SchemaSmith_NameKeyCI(g.ColumnName))
         WHERE g.Pass = 1;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop generated column: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` DROP COLUMN `', SchemaSmith_EscapeBackticks(ColumnName), '`')
        FROM _SchemaSmith_GenColsToDrop
        ORDER BY TableName, Pass, ColumnName;

        -- Materialize: fold each table's generated-column drops into one multi-clause ALTER per pass, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_GenColDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_GenColDropStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP COLUMN `', SchemaSmith_EscapeBackticks(ColumnName), '`') ORDER BY ColumnName SEPARATOR ', '))
        FROM _SchemaSmith_GenColsToDrop
        GROUP BY TableName, Pass
        ORDER BY TableName, Pass;

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenColDropStmts) INTO @v_gencol_id;
            WHILE @v_gencol_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_GenColDropStmts WHERE RowId = @v_gencol_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_GenColDropStmts WHERE RowId > @v_gencol_id) INTO @v_gencol_id;
            END WHILE;
        END IF;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(TableName), '.', SchemaSmith_StripBacktickWrapping(ColumnName)), IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
        FROM _SchemaSmith_GenColsToDrop;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDropStmts;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColsToDrop;

        -- Now drop the columns themselves
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop column: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                      SchemaSmith_EscapeBackticks(CONVERT(ctd.TableName USING utf8mb4)) COLLATE utf8mb4_unicode_ci,
                      '` DROP COLUMN `', SchemaSmith_EscapeBackticks(CONVERT(ctd.ColumnName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`')
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = ctd.TableKey
            AND isc.ColumnKey = ctd.ColumnKey
        -- Not a generated column (those were handled above)
        WHERE (isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '');

        -- Materialize: fold each table's remaining column drops into one multi-clause ALTER, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_ColDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT,
                                                          TableKey VARCHAR(260) COLLATE utf8mb4_bin, TableName VARCHAR(128), Form VARCHAR(16))
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- The columns each statement drops, for their change rows once it has run.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColDropped;
        CREATE TEMPORARY TABLE _SchemaSmith_ColDropped (RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY, TableKey VARCHAR(260) COLLATE utf8mb4_bin, ObjectName VARCHAR(400))
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT INTO _SchemaSmith_ColDropStmts (Stmt, TableKey, TableName)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                      SchemaSmith_EscapeBackticks(CONVERT(ctd.TableName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '` ',
                      GROUP_CONCAT(CONCAT('DROP COLUMN `', SchemaSmith_EscapeBackticks(CONVERT(ctd.ColumnName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`') ORDER BY ctd.ColumnName SEPARATOR ', ')),
               ctd.TableKey, ctd.TableName
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = ctd.TableKey
            AND isc.ColumnKey = ctd.ColumnKey
        WHERE (isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '')
        GROUP BY ctd.TableKey, ctd.TableName;
        INSERT INTO _SchemaSmith_ColDropped (TableKey, ObjectName)
        SELECT ctd.TableKey, CONCAT(ctd.TableName, '.', ctd.ColumnName)
        FROM _SchemaSmith_ColumnsToDrop ctd
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = ctd.TableKey
            AND isc.ColumnKey = ctd.ColumnKey
        WHERE (isc.GENERATION_EXPRESSION IS NULL OR isc.GENERATION_EXPRESSION = '');

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ColDropStmts) INTO @v_dropcol_id;
            WHILE @v_dropcol_id IS NOT NULL DO
                SELECT s.Stmt, COALESCE(MAX(t.OnlineMode), 'OFF'), s.TableName INTO @exec_sql, @ss_online_mode, @ss_online_table
                  FROM _SchemaSmith_ColDropStmts s
                  LEFT JOIN _SchemaSmith_Tables t ON t.TableKey = s.TableKey
                 WHERE s.RowId = @v_dropcol_id
                 GROUP BY s.Stmt, s.TableName;
                CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 1, 0, p_DatabaseName, @ss_online_table, @ss_online_form);
                UPDATE _SchemaSmith_ColDropStmts SET Form = @ss_online_form WHERE RowId = @v_dropcol_id;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ColDropStmts WHERE RowId > @v_dropcol_id) INTO @v_dropcol_id;
            END WHILE;
        END IF;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
        SELECT CONNECTION_ID(), 'column', d.ObjectName, IF(p_WhatIf = 1, 'wouldDrop', 'dropped'), s.Form
        FROM _SchemaSmith_ColDropped d
        INNER JOIN _SchemaSmith_ColDropStmts s ON s.TableKey = d.TableKey;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColDropped;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColDropStmts;
    END IF;

    -- Clean up helper tables
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColumnsToDrop;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DefinedColumns;

    -- =======================
    -- STEP 4.5: COLUMN ORDER IN PLACE (OnlineApply, MA-057)
    -- =======================
    -- A table STEP 2.95 would have rebuilt only for its column order: every declared column, in declared order, is
    -- MODIFIED FIRST or AFTER the one before it, in one statement through the online forms (instant on MariaDB 10.4+,
    -- INPLACE, LOCK=NONE elsewhere). Its definitions match the declaration by now (STEP 3), so the statement moves the
    -- columns and changes nothing else; the columns the package no longer declares went in STEP 4.
    CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderCols;
    CREATE TEMPORARY TABLE _SchemaSmith_ReorderCols (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnScript TEXT,
        Pos INT NOT NULL,
        Seq INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_ReorderCols (TableName, ColumnName, ColumnScript, Pos, Seq)
    SELECT c.TableName, c.ColumnName, c.ColumnScript, c.OrdinalPosition, c.RowId
    FROM _SchemaSmith_Columns c
    INNER JOIN _SchemaSmith_OnlineReorder r ON r.TableName = c.TableName
    INNER JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.TableKey AND isc.ColumnKey = c.ColumnKey;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderColsPeer;
    CREATE TEMPORARY TABLE _SchemaSmith_ReorderColsPeer (
        RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        Pos INT NOT NULL,
        Seq INT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_ReorderColsPeer (TableName, ColumnName, Pos, Seq)
    SELECT TableName, ColumnName, Pos, Seq FROM _SchemaSmith_ReorderCols;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderStmts;
    CREATE TEMPORARY TABLE _SchemaSmith_ReorderStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt LONGTEXT,
                                                      TableName VARCHAR(128) COLLATE utf8mb4_bin, OnlineMode VARCHAR(8))
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_ReorderStmts (Stmt, TableName)
    SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', a.TableName, ' ',
                  GROUP_CONCAT(CONCAT('MODIFY COLUMN ', a.ColumnScript,
                                      COALESCE((SELECT CONCAT(' AFTER `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(b.ColumnName)), '`')
                                                  FROM _SchemaSmith_ReorderColsPeer b
                                                 WHERE b.TableName = a.TableName
                                                   AND (b.Pos < a.Pos OR (b.Pos = a.Pos AND b.Seq < a.Seq))
                                                 ORDER BY b.Pos DESC, b.Seq DESC
                                                 LIMIT 1), ' FIRST'))
                               ORDER BY a.Pos, a.Seq SEPARATOR ', ')),
           a.TableName
    FROM _SchemaSmith_ReorderCols a
    GROUP BY a.TableName;
    UPDATE _SchemaSmith_ReorderStmts s JOIN _SchemaSmith_Tables t ON t.TableName = s.TableName SET s.OnlineMode = t.OnlineMode;

    IF EXISTS (SELECT 1 FROM _SchemaSmith_ReorderStmts) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Put columns in their declared order');
    END IF;
    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ReorderStmts) INTO @v_reorder_id;
    WHILE @v_reorder_id IS NOT NULL DO
        SELECT Stmt, OnlineMode, SchemaSmith_StripBacktickWrapping(TableName) INTO @exec_sql, @ss_online_mode, @ss_online_table
          FROM _SchemaSmith_ReorderStmts WHERE RowId = @v_reorder_id;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Reorder columns: ', @exec_sql));
        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'table', @ss_online_table, 'wouldModify');
        ELSE
            CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 1, 0, p_DatabaseName, @ss_online_table, @ss_online_form);
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'table', @ss_online_table, 'modified', @ss_online_form);
        END IF;
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ReorderStmts WHERE RowId > @v_reorder_id) INTO @v_reorder_id;
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderStmts;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderCols;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ReorderColsPeer;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OnlineReorder;

    -- =======================
    -- STEP 5: ALTER TABLE ENGINE
    -- =======================
    -- Alter table engine if different
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           LEFT(CONCAT(CONVERT('ENGINE: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(ist.ENGINE, ''), ' -> ', t.Engine), 400)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND t.Engine IS NOT NULL
      AND UPPER(ist.ENGINE) != UPPER(t.Engine);
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table engine');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ENGINE = ', t.Engine)
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND t.Engine IS NOT NULL
          AND UPPER(ist.ENGINE) != UPPER(t.Engine);
    ELSE
        BEGIN
            DECLARE v_EngineDone INT DEFAULT FALSE;
            DECLARE v_EngineSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_EngineChanges CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ENGINE = ', t.Engine) AS AlterEngineStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  AND t.Engine IS NOT NULL
                  AND UPPER(ist.ENGINE) != UPPER(t.Engine);

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_EngineDone = TRUE;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table engine');
            SET v_EngineDone = FALSE;
            OPEN cur_EngineChanges;

            engine_changes_loop: LOOP
                FETCH cur_EngineChanges INTO v_EngineSql;
                IF v_EngineDone THEN
                    LEAVE engine_changes_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change engine: ', v_EngineSql));
                SET @exec_sql = v_EngineSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_EngineChanges;
        END;
    END IF;

    -- Alter table collation if different
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           LEFT(IF(t.Collation IS NULL,
                   CONCAT(CONVERT('CHARACTER SET: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1), ' -> ', t.CharacterSet),
                   CONCAT(CONVERT('COLLATE: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(ist.TABLE_COLLATION, ''), ' -> ', t.Collation)), 400)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND ((t.Collation IS NOT NULL AND ist.TABLE_COLLATION != t.Collation)
           OR (t.Collation IS NULL AND t.CharacterSet IS NOT NULL
               AND CAST(IF(LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1))) = 'utf8', 'utf8mb3', LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1)))) AS BINARY)
                != CAST(IF(LOWER(TRIM(t.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(t.CharacterSet))) AS BINARY)));
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table collation');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                      ' DEFAULT CHARACTER SET ',
                      COALESCE(SUBSTRING_INDEX(t.Collation, '_', 1), t.CharacterSet),
                      IF(t.Collation IS NULL, '', CONCAT(' COLLATE ', t.Collation)))
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND ((t.Collation IS NOT NULL AND ist.TABLE_COLLATION != t.Collation)
               -- A table that names only its character set is compared on the character set alone.
               OR (t.Collation IS NULL AND t.CharacterSet IS NOT NULL
                   AND CAST(IF(LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1))) = 'utf8', 'utf8mb3', LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1)))) AS BINARY)
                    != CAST(IF(LOWER(TRIM(t.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(t.CharacterSet))) AS BINARY)));
    ELSE
        BEGIN
            DECLARE v_CollationDone INT DEFAULT FALSE;
            DECLARE v_CollationSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_CollationChanges CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                              ' DEFAULT CHARACTER SET ',
                              COALESCE(SUBSTRING_INDEX(t.Collation, '_', 1), t.CharacterSet),
                              IF(t.Collation IS NULL, '', CONCAT(' COLLATE ', t.Collation))) AS AlterCollationStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  AND ((t.Collation IS NOT NULL AND ist.TABLE_COLLATION != t.Collation)
                       -- A table that names only its character set is compared on the character set alone.
                       OR (t.Collation IS NULL AND t.CharacterSet IS NOT NULL
                           AND CAST(IF(LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1))) = 'utf8', 'utf8mb3', LOWER(TRIM(SUBSTRING_INDEX(ist.TABLE_COLLATION, '_', 1)))) AS BINARY)
                            != CAST(IF(LOWER(TRIM(t.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(t.CharacterSet))) AS BINARY)));

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_CollationDone = TRUE;

            -- No foreign-key teardown here, deliberately. DEFAULT CHARACTER SET sets the table's default for
            -- FUTURE columns and touches no existing column, so nothing a foreign key depends on changes and
            -- the engine has nothing to refuse. The previous statement was CONVERT TO CHARACTER SET, which
            -- rewrites EVERY character column and re-encodes its data -- so it destroyed declared per-column
            -- collations, and the engine rejected it outright while any FK referenced one of those columns,
            -- which is why ~60 lines of drop-and-let-the-FK-phase-restore used to sit here. On an adopted table
            -- with a character-column FK it could not converge at all: the deploy FAILED with errno 150,
            -- "Referencing column and referenced column ... are incompatible", because the convert moved one
            -- side's charset and not the other's.
            -- The accepted trade-off (Paul, 2026-09-26): an adopted table's EXISTING columns keep their old
            -- collation, so a table SchemaSmith created and one it adopted can differ. A column is converged
            -- only where the package declares a collation for it -- which is what the comparison already does.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table collation');
            SET v_CollationDone = FALSE;
            OPEN cur_CollationChanges;

            collation_changes_loop: LOOP
                FETCH cur_CollationChanges INTO v_CollationSql;
                IF v_CollationDone THEN
                    LEAVE collation_changes_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change collation: ', v_CollationSql));
                SET @exec_sql = v_CollationSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_CollationChanges;
        END;
    END IF;

    -- =======================
    -- STEP 5.5: ALTER TABLE COMMENT
    -- =======================
    -- Symmetric compare (unlike Engine/RowFormat above, which only ever apply a declared value and
    -- never clear one): a declared NULL comment against a live comment counts as a difference the
    -- same as a value change, so removing a Comment from the JSON clears it in the database too --
    -- matching the symmetric column-comment predicate in STEP 3 above. Escaping matches the
    -- established _SchemaSmith_FullTextIndexes.Comment form (double the embedded single quotes).
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           LEFT(CONCAT(CONVERT('COMMENT: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                       QUOTE(LEFT(COALESCE(ist.TABLE_COMMENT, ''), 180)), ' -> ', QUOTE(LEFT(COALESCE(t.Comment, ''), 180))), 400)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND CAST(COALESCE(ist.TABLE_COMMENT, '') AS BINARY) != CAST(COALESCE(t.Comment, '') AS BINARY);
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table comment');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                      ' COMMENT=', QUOTE(COALESCE(t.Comment, '')), '')
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND CAST(COALESCE(ist.TABLE_COMMENT, '') AS BINARY) != CAST(COALESCE(t.Comment, '') AS BINARY);
    ELSE
        BEGIN
            DECLARE v_CommentDone INT DEFAULT FALSE;
            DECLARE v_CommentSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_CommentChanges CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                              ' COMMENT=', QUOTE(COALESCE(t.Comment, '')), '') AS AlterCommentStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  AND CAST(COALESCE(ist.TABLE_COMMENT, '') AS BINARY) != CAST(COALESCE(t.Comment, '') AS BINARY);

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_CommentDone = TRUE;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table comment');
            SET v_CommentDone = FALSE;
            OPEN cur_CommentChanges;

            comment_changes_loop: LOOP
                FETCH cur_CommentChanges INTO v_CommentSql;
                IF v_CommentDone THEN
                    LEAVE comment_changes_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change comment: ', v_CommentSql));
                SET @exec_sql = v_CommentSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_CommentChanges;
        END;
    END IF;

    -- =======================
    -- STEP 6: ALTER TABLE ROW_FORMAT
    -- =======================
    -- Alter table row format if different
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           LEFT(CONCAT(CONVERT('ROW_FORMAT: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(ist.ROW_FORMAT, ''), ' -> ', t.RowFormat), 400)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND t.RowFormat IS NOT NULL
      AND t.RowFormat != ''
      AND UPPER(ist.ROW_FORMAT) != UPPER(t.RowFormat);
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table row format');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ROW_FORMAT=', t.RowFormat)
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND t.RowFormat IS NOT NULL
          AND t.RowFormat != ''
          AND UPPER(ist.ROW_FORMAT) != UPPER(t.RowFormat);
    ELSE
        BEGIN
            DECLARE v_RowFormatDone INT DEFAULT FALSE;
            DECLARE v_RowFormatSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_RowFormatChanges CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ROW_FORMAT=', t.RowFormat) AS AlterRowFormatStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  AND t.RowFormat IS NOT NULL
                  AND t.RowFormat != ''
                  AND UPPER(ist.ROW_FORMAT) != UPPER(t.RowFormat);

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_RowFormatDone = TRUE;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table row format');
            SET v_RowFormatDone = FALSE;
            OPEN cur_RowFormatChanges;

            rowformat_changes_loop: LOOP
                FETCH cur_RowFormatChanges INTO v_RowFormatSql;
                IF v_RowFormatDone THEN
                    LEAVE rowformat_changes_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change row format: ', v_RowFormatSql));
                SET @exec_sql = v_RowFormatSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_RowFormatChanges;
        END;
    END IF;

    -- =======================
    -- STEP 6.5: ALTER TABLE ENCRYPTION (F2a)
    -- =======================
    -- At-rest tablespace encryption is ALTERable the same way ROW_FORMAT is (STEP 6 directly above) --
    -- unlike system versioning (STEP 7.5 below), there is no data-loss direction to refuse: toggling
    -- either engine's encryption clause rebuilds the tablespace in place, it does not purge anything, so
    -- both directions (declared-on/deployed-off AND declared-off/deployed-on) converge symmetrically here.
    --
    -- Deployed state is read via SchemaSmith_CreateOption over INFORMATION_SCHEMA.TABLES.CREATE_OPTIONS --
    -- a plain column, safe on both engines (see that function's own header) -- so this whole step needs
    -- no @@system-variable or MariaDB-only catalog reference despite living in the file shared by both
    -- engines. VERSION() picks the engine-specific branch at execution time, exactly like the CREATE-path
    -- emit in MissingTableAndColumnQuench.
    --
    -- A server without an encryption keyring rejects the ALTER with its own error -- that is server
    -- configuration, not a version floor SchemaSmith can degrade around (like a missing filegroup), so no
    -- SchemaSmith_Supports... gate exists for this step.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           LEFT(CASE WHEN VERSION() NOT LIKE '%MariaDB%'
                     THEN CONCAT(CONVERT('ENCRYPTION: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                 UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION'), 'N')), ' -> ', UPPER(t.Encryption))
                     ELSE CONCAT(CONVERT('ENCRYPTED: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                 UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')), ' -> ',
                                 CASE WHEN t.Encrypted = 1 THEN 'YES' ELSE 'NO' END,
                                 CASE WHEN t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                                      THEN CONCAT(', ENCRYPTION_KEY_ID: ', COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'), ''), ' -> ', t.EncryptionKeyId)
                                      ELSE '' END)
                END, 400)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      -- BINARY on both sides, for the reason given in the p_WhatIf branch below.
      AND (
          (VERSION() NOT LIKE '%MariaDB%'
           AND t.Encryption IS NOT NULL AND t.Encryption != ''
           AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION'), 'N')) AS BINARY) != CAST(UPPER(t.Encryption) AS BINARY))
          OR
          (VERSION() LIKE '%MariaDB%'
           AND (
               (CASE WHEN CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')) AS BINARY) = CAST('YES' AS BINARY) THEN 1 ELSE 0 END) != t.Encrypted
               OR (t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                   AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'), '') AS BINARY) != CAST(CAST(t.EncryptionKeyId AS CHAR) AS BINARY))
           ))
      );
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table encryption');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                      CASE WHEN VERSION() NOT LIKE '%MariaDB%'
                           THEN CONCAT(' ENCRYPTION=''', t.Encryption, '''')
                           ELSE CONCAT(' ENCRYPTED=', CASE WHEN t.Encrypted = 1 THEN 'YES' ELSE 'NO' END,
                                       CASE WHEN t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                                            THEN CONCAT(' ENCRYPTION_KEY_ID=', t.EncryptionKeyId) ELSE '' END)
                      END)
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          -- BINARY on BOTH sides of every option comparison, deliberately. COALESCE(fn(), '<literal>')
          -- combines the function's return collation (the database default, fixed when the function was
          -- created) with the literal's (the routine's stored collation_connection). When those two
          -- differ, MariaDB/MySQL resolve the COALESCE to the charset's BINARY collation with
          -- coercibility NONE -- which can then be compared against nothing at all, and the whole
          -- ModifiedTableQuench dies with "Illegal mix of collations (utf8mb4_bin,NONE) and
          -- (<db collation>,IMPLICIT) for operation '<>'".
          --
          -- Not hypothetical, and not rare: it fails EVERY deploy into a database whose collation differs
          -- from the connection default. The shipped demos (utf8mb4_unicode_ci) hit it on both the 10.2
          -- floor and 11.4; the integration suite missed it only because its TestMain happens to match.
          -- Both operands are already UPPER-ed (or plain digits), so an exact binary compare is the
          -- intended semantic regardless -- this is the same idiom the column comparisons above use.
          AND (
              (VERSION() NOT LIKE '%MariaDB%'
               AND t.Encryption IS NOT NULL AND t.Encryption != ''
               AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION'), 'N')) AS BINARY) != CAST(UPPER(t.Encryption) AS BINARY))
              OR
              (VERSION() LIKE '%MariaDB%'
               AND (
                   (CASE WHEN CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')) AS BINARY) = CAST('YES' AS BINARY) THEN 1 ELSE 0 END) != t.Encrypted
                   OR (t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                       AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'), '') AS BINARY) != CAST(CAST(t.EncryptionKeyId AS CHAR) AS BINARY))
               ))
          );
    ELSE
        BEGIN
            DECLARE v_EncryptionDone INT DEFAULT FALSE;
            DECLARE v_EncryptionSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_EncryptionChanges CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName,
                              CASE WHEN VERSION() NOT LIKE '%MariaDB%'
                                   THEN CONCAT(' ENCRYPTION=''', t.Encryption, '''')
                                   ELSE CONCAT(' ENCRYPTED=', CASE WHEN t.Encrypted = 1 THEN 'YES' ELSE 'NO' END,
                                               CASE WHEN t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                                                    THEN CONCAT(' ENCRYPTION_KEY_ID=', t.EncryptionKeyId) ELSE '' END)
                              END) AS AlterEncryptionStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  -- BINARY on both sides -- see the identical predicate in the p_WhatIf branch above for
                  -- why (COALESCE across two collations resolves to utf8mb4_bin/NONE and then compares
                  -- against nothing, killing every deploy into a differently-collated database).
                  AND (
                      (VERSION() NOT LIKE '%MariaDB%'
                       AND t.Encryption IS NOT NULL AND t.Encryption != ''
                       AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION'), 'N')) AS BINARY) != CAST(UPPER(t.Encryption) AS BINARY))
                      OR
                      (VERSION() LIKE '%MariaDB%'
                       AND (
                           (CASE WHEN CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')) AS BINARY) = CAST('YES' AS BINARY) THEN 1 ELSE 0 END) != t.Encrypted
                           OR (t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL
                               AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'), '') AS BINARY) != CAST(CAST(t.EncryptionKeyId AS CHAR) AS BINARY))
                       ))
                  );

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_EncryptionDone = TRUE;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table encryption');
            SET v_EncryptionDone = FALSE;
            OPEN cur_EncryptionChanges;

            encryption_changes_loop: LOOP
                FETCH cur_EncryptionChanges INTO v_EncryptionSql;
                IF v_EncryptionDone THEN
                    LEAVE encryption_changes_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change encryption: ', v_EncryptionSql));
                SET @exec_sql = v_EncryptionSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_EncryptionChanges;
        END;
    END IF;

    -- =======================
    -- STEP 6.6: ALTER TABLE COMPRESSION (MY-026)
    -- =======================
    -- COMPRESSION, KEY_BLOCK_SIZE and MariaDB's PAGE_COMPRESSED / PAGE_COMPRESSION_LEVEL were applied on CREATE only,
    -- so an edited package left an existing table as it was. Each is ALTERable; an omitted one stays unmanaged. An
    -- omitted PageCompressed reads as 0, the same as a declared false, so page compression is only ever turned on here:
    -- turning it off for a package that never mentions it would rewrite a table nobody asked to change. MySQL applies a
    -- new COMPRESSION to pages written from now on; the table's existing pages keep theirs until it is rebuilt.
    -- BINARY on both sides of every option comparison, for the reason STEP 6.5 gives.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CompressionStmts;
    -- One detail column per option, so each option changed gets its own audit row.
    CREATE TEMPORARY TABLE _SchemaSmith_CompressionStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(128), Stmt TEXT,
        CompressionDetail VARCHAR(400), KeyBlockSizeDetail VARCHAR(400), PageCompressedDetail VARCHAR(400), PageCompressionLevelDetail VARCHAR(400))
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_CompressionStmts (TableName, Stmt, CompressionDetail, KeyBlockSizeDetail, PageCompressedDetail, PageCompressionLevelDetail)
    SELECT SchemaSmith_StripBacktickWrapping(c.TableName),
           CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                  IF(c.ChgCompression = 1, CONCAT(' COMPRESSION=''', c.Compression, ''''), ''),
                  IF(c.ChgKeyBlockSize = 1, CONCAT(' KEY_BLOCK_SIZE=', c.KeyBlockSize), ''),
                  IF(c.ChgPageCompressed = 1, ' PAGE_COMPRESSED=1', ''),
                  IF(c.ChgPageCompressionLevel = 1, CONCAT(' PAGE_COMPRESSION_LEVEL=', c.PageCompressionLevel), '')),
           IF(c.ChgCompression = 1,
              LEFT(CONCAT(CONVERT('COMPRESSION: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(c.OldCompression, 'NONE'), ' -> ', c.Compression), 400), NULL),
           IF(c.ChgKeyBlockSize = 1,
              LEFT(CONCAT(CONVERT('KEY_BLOCK_SIZE: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(c.OldKeyBlockSize, '0'), ' -> ', c.KeyBlockSize), 400), NULL),
           IF(c.ChgPageCompressed = 1,
              LEFT(CONCAT(CONVERT('PAGE_COMPRESSED: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(c.OldPageCompressed, '0'), ' -> 1'), 400), NULL),
           IF(c.ChgPageCompressionLevel = 1,
              LEFT(CONCAT(CONVERT('PAGE_COMPRESSION_LEVEL: ' USING utf8mb4) COLLATE utf8mb4_unicode_ci, COALESCE(c.OldPageCompressionLevel, ''), ' -> ', c.PageCompressionLevel), 400), NULL)
    FROM (
        SELECT t.TableName, t.Compression, t.KeyBlockSize, t.PageCompressionLevel,
               SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'COMPRESSION') AS OldCompression,
               SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'KEY_BLOCK_SIZE') AS OldKeyBlockSize,
               SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'PAGE_COMPRESSED') AS OldPageCompressed,
               SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'PAGE_COMPRESSION_LEVEL') AS OldPageCompressionLevel,
               IF(VERSION() NOT LIKE '%MariaDB%' AND t.Compression IS NOT NULL AND t.Compression != ''
                  AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'COMPRESSION'), 'NONE')) AS BINARY) != CAST(UPPER(t.Compression) AS BINARY),
                  1, 0) AS ChgCompression,
               IF(t.KeyBlockSize IS NOT NULL
                  AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'KEY_BLOCK_SIZE'), '0') AS BINARY) != CAST(CAST(t.KeyBlockSize AS CHAR) AS BINARY),
                  1, 0) AS ChgKeyBlockSize,
               IF(VERSION() LIKE '%MariaDB%' AND t.PageCompressed = 1
                  AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'PAGE_COMPRESSED'), '0') AS BINARY) != CAST('1' AS BINARY),
                  1, 0) AS ChgPageCompressed,
               IF(VERSION() LIKE '%MariaDB%' AND t.PageCompressed = 1 AND t.PageCompressionLevel IS NOT NULL
                  AND CAST(COALESCE(SchemaSmith_CreateOption(ist.CREATE_OPTIONS, 'PAGE_COMPRESSION_LEVEL'), '') AS BINARY) != CAST(CAST(t.PageCompressionLevel AS CHAR) AS BINARY),
                  1, 0) AS ChgPageCompressionLevel
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
    ) c
    WHERE c.ChgCompression = 1 OR c.ChgKeyBlockSize = 1 OR c.ChgPageCompressed = 1 OR c.ChgPageCompressionLevel = 1;

    -- A temporary table cannot be read twice in one statement, so one INSERT per option.
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', TableName, CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END, CompressionDetail
    FROM _SchemaSmith_CompressionStmts WHERE CompressionDetail IS NOT NULL;
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', TableName, CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END, KeyBlockSizeDetail
    FROM _SchemaSmith_CompressionStmts WHERE KeyBlockSizeDetail IS NOT NULL;
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', TableName, CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END, PageCompressedDetail
    FROM _SchemaSmith_CompressionStmts WHERE PageCompressedDetail IS NOT NULL;
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', TableName, CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END, PageCompressionLevelDetail
    FROM _SchemaSmith_CompressionStmts WHERE PageCompressionLevelDetail IS NOT NULL;

    IF EXISTS (SELECT 1 FROM _SchemaSmith_CompressionStmts) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Change table compression');
        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), Stmt FROM _SchemaSmith_CompressionStmts ORDER BY RowId;
        ELSE
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CompressionStmts) INTO @v_cmp_id;
            WHILE @v_cmp_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_CompressionStmts WHERE RowId = @v_cmp_id;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Change compression: ', @exec_sql));
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_CompressionStmts WHERE RowId > @v_cmp_id) INTO @v_cmp_id;
            END WHILE;
        END IF;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CompressionStmts;

    -- =======================
    -- STEP 7: ALTER TABLE AUTO_INCREMENT
    -- =======================
    -- Set auto-increment seed when declared value is higher than the live value (set-if-higher, idempotent).
    -- COALESCE(ist.AUTO_INCREMENT, 0): MySQL returns NULL for AUTO_INCREMENT on an empty InnoDB table,
    -- treating NULL as 0 ensures a declared seed is applied even on tables that have never had rows.
    -- AUTO_INCREMENT is a cached statistic on MySQL 8, and a stale-high value would skip the seed silently, so
    -- the read bypasses the cache. It covers only the tables that declare a seed, so a deploy does not
    -- populate the statistics cache for every table in the schema.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Set auto-increment seed');
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AutoIncStmts;
    CREATE TEMPORARY TABLE _SchemaSmith_AutoIncStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(128), Stmt TEXT, Detail VARCHAR(400))
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    CALL SchemaSmith_BypassStatisticsCache();
    INSERT INTO _SchemaSmith_AutoIncStmts (TableName, Stmt, Detail)
    SELECT SchemaSmith_StripBacktickWrapping(t.TableName),
           CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' AUTO_INCREMENT=', t.AutoIncrementValue),
           CONCAT('AUTO_INCREMENT: ', COALESCE(ist.AUTO_INCREMENT, 0), ' -> ', t.AutoIncrementValue)
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables k
        ON k.TableKey = t.TableKey
    INNER JOIN INFORMATION_SCHEMA.TABLES ist
        ON ist.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR ist.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(ist.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(ist.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR ist.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
        AND ist.TABLE_NAME = k.TABLE_NAME
    WHERE t.NewTable = 0
      AND t.AutoIncrementValue IS NOT NULL
      AND t.AutoIncrementValue > COALESCE(ist.AUTO_INCREMENT, 0)
    ORDER BY t.TableName;
    CALL SchemaSmith_RestoreStatisticsCache();

    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', TableName, CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END, Detail
    FROM _SchemaSmith_AutoIncStmts;

    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), Stmt FROM _SchemaSmith_AutoIncStmts ORDER BY RowId;
    ELSE
        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_AutoIncStmts) INTO @v_autoinc_id;
        WHILE @v_autoinc_id IS NOT NULL DO
            SELECT Stmt INTO @exec_sql FROM _SchemaSmith_AutoIncStmts WHERE RowId = @v_autoinc_id;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Set auto-increment: ', @exec_sql));
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_AutoIncStmts WHERE RowId > @v_autoinc_id) INTO @v_autoinc_id;
        END WHILE;
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AutoIncStmts;

    -- =======================
    -- STEP 7.5: SYSTEM VERSIONING CONVERGENCE (EXISTING TABLES)
    -- =======================
    -- F1S1 (MissingTableAndColumnQuench) handles a NEW table's WITH SYSTEM VERSIONING clause. This step
    -- converges an EXISTING table (t.NewTable = 0) whose declared _SchemaSmith_Tables.IsSystemVersioned
    -- disagrees with what is deployed (INFORMATION_SCHEMA.TABLES.TABLE_TYPE = 'SYSTEM VERSIONED'). The
    -- two directions are NOT symmetric, by design:
    --
    --   declared 1 / deployed 0 -> CONVERGE. ADD SYSTEM VERSIONING is additive (MariaDB implicitly adds
    --   the hidden ROW_START/ROW_END columns) and destroys nothing, so it is applied the same way the
    --   other table-attribute converge steps above are (Engine/Collation/Comment/RowFormat/AutoIncrement)
    --   -- gated on SchemaSmith_SupportsSystemVersioning(), mirroring the CREATE path's gate. Below that
    --   gate (MariaDB <10.3, or MySQL at any version) this is NOT a silent no-op: a dedicated degrade
    --   block below (mirroring F1S1's NewTable=1 degrade in MissingTableAndColumnQuench) fails or warns
    --   per UnsupportedFeaturePolicy exactly like the CREATE path does.
    --
    --   declared 0 / deployed 1 -> REFUSE, never DROP. MariaDB's DROP SYSTEM VERSIONING purges the row
    --   history outright, and a state diff cannot tell "never wanted this" apart from "still want the
    --   history, just stopped declaring it". This is a data-loss guard, not a version degrade, so it
    --   fires REGARDLESS of UnsupportedFeaturePolicy and BEFORE the p_WhatIf branch below -- there is no
    --   safe "preview" of a refusal, it must abort the run in both modes, mirroring STEP -0.5's
    --   partitioning refuse further up this procedure. It does not break round-trip: extraction only
    --   ever emits IsSystemVersioned when true (SchemaSmith_GenerateTableJson), so a re-extracted package
    --   of a versioned table always re-declares it -- this only fires on a deliberate hand-edit that
    --   removes the property from an otherwise-versioned table's package.
    --
    -- NO SystemVersioningAlterHistory OPT-IN for the ADD direction (investigated against
    -- SchemaSmith_SetSystemVersioningAlterHistory.sql / STEP 2.96 above): that session variable exists
    -- because "MariaDB refuses every column DDL on a system-versioned table by default" (ERROR 4119, "Not
    -- allowed for system-versioned ... Change @@system_versioning_alter_history to proceed with ALTER") --
    -- it governs ALTERs against a table that IS ALREADY versioned. A table converging here is NOT YET
    -- versioned at the moment this ALTER runs, so that restriction does not apply and KEEP is never
    -- required just to add versioning to a plain table. (The REFUSE direction never emits DROP SYSTEM
    -- VERSIONING at all, so it needs no opt-in either -- the whole point is that statement never runs.)
    --
    -- SIGNAL MESSAGE_TEXT is capped at 128 characters (see STEP 8's comment on the same limit). Unlike
    -- the partitioning/PreventDrop guards, which can name arbitrarily many offending tables and so keep
    -- the SIGNAL generic and push detail to the run log, this refuse only ever names the single first
    -- offender and truncates it defensively -- comfortably inside the cap even at MySQL's 64-character
    -- identifier ceiling -- so the exception message itself names the table.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    SELECT (
        SELECT LEFT(SchemaSmith_StripBacktickWrapping(t.TableName), 40)
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND t.IsSystemVersioned = 0
          AND ist.TABLE_TYPE = 'SYSTEM VERSIONED'
        LIMIT 1
    ) INTO @ss_sysver_refuse_table;

    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    IF @ss_sysver_refuse_table IS NOT NULL THEN
        -- Log every offending table (not just the first named in the SIGNAL below) to the run log, same
        -- shape as the partitioning/PreventDrop guards.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Table is system-versioned and no longer declared -- DROP SYSTEM VERSIONING refused (would purge row history): ',
               SchemaSmith_StripBacktickWrapping(t.TableName))
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND t.IsSystemVersioned = 0
          AND ist.TABLE_TYPE = 'SYSTEM VERSIONED';

        SET @ss_msg = CONCAT('Table ', @ss_sysver_refuse_table, ': DROP SYSTEM VERSIONING refused (data loss) -- use a migration.');
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;

    -- =========================================================================
    -- Below-floor degrade: declared 1 / deployed 0, but SchemaSmith_SupportsSystemVersioning() = 0
    -- (below MariaDB 10.3, or MySQL at any version). Mirrors SchemaSmith_MissingTableAndColumnQuench's
    -- F1S1 degrade block EXACTLY (same message text, same ObjectType wording, same fail/warn split) --
    -- that block is scoped to t.NewTable = 1 only, so an EXISTING ordinary table whose package NEWLY
    -- declares IsSystemVersioned was falling through both there and here with no report and no
    -- UnsupportedFeaturePolicy=fail honored, silently losing the declared attribute exactly like the gap
    -- F1S1's block exists to close for CREATE. Runs unconditionally (both WhatIf and live, ahead of the
    -- converge cursor below), matching F1S1's placement ahead of its own p_WhatIf branch.
    -- =========================================================================
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    IF SchemaSmith_SupportsSystemVersioning() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                   INNER JOIN _SchemaSmith_CatTables ist
                       ON ist.TableKey = t.TableKey
                   WHERE t.NewTable = 0
                     AND t.IsSystemVersioned = 1
                     AND ist.TABLE_TYPE != 'SYSTEM VERSIONED') THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  System versioning requires MariaDB 10.3 (MySQL unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            INNER JOIN _SchemaSmith_CatTables ist
                ON ist.TableKey = t.TableKey
            WHERE t.NewTable = 0
              AND t.IsSystemVersioned = 1
              AND ist.TABLE_TYPE != 'SYSTEM VERSIONED';
            SET @ss_msg = 'System versioning needs MariaDB 10.3 (UnsupportedFeaturePolicy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Table deployed without system versioning (requires MariaDB 10.3, MySQL unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            INNER JOIN _SchemaSmith_CatTables ist
                ON ist.TableKey = t.TableKey
            WHERE t.NewTable = 0
              AND t.IsSystemVersioned = 1
              AND ist.TABLE_TYPE != 'SYSTEM VERSIONED';
            CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'table without its WITH SYSTEM VERSIONING clause',
                   SchemaSmith_StripBacktickWrapping(t.TableName), 'downgraded'
            FROM _SchemaSmith_Tables t
            INNER JOIN _SchemaSmith_CatTables ist
                ON ist.TableKey = t.TableKey
            WHERE t.NewTable = 0
              AND t.IsSystemVersioned = 1
              AND ist.TABLE_TYPE != 'SYSTEM VERSIONED';
        END IF;
    END IF;

    -- Converge direction: declared 1 / deployed 0.
    -- Table option changes are changes quench makes, so this step and the option steps above audit them in both modes.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), CASE WHEN p_WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END,
           'SYSTEM VERSIONING: off -> on'
    FROM _SchemaSmith_Tables t
    INNER JOIN _SchemaSmith_CatTables ist
        ON ist.TableKey = t.TableKey
    WHERE t.NewTable = 0
      AND t.IsSystemVersioned = 1
      AND ist.TABLE_TYPE != 'SYSTEM VERSIONED'
      AND SchemaSmith_SupportsSystemVersioning() = 1;
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add system versioning to existing tables');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ADD SYSTEM VERSIONING')
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = t.TableKey
        WHERE t.NewTable = 0
          AND t.IsSystemVersioned = 1
          AND ist.TABLE_TYPE != 'SYSTEM VERSIONED'
          AND SchemaSmith_SupportsSystemVersioning() = 1;
    ELSE
        BEGIN
            DECLARE v_AddVersioningDone INT DEFAULT FALSE;
            DECLARE v_AddVersioningSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_AddVersioning CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' ADD SYSTEM VERSIONING') AS AlterAddVersioningStatement
                FROM _SchemaSmith_Tables t
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = t.TableKey
                WHERE t.NewTable = 0
                  AND t.IsSystemVersioned = 1
                  AND ist.TABLE_TYPE != 'SYSTEM VERSIONED'
                  AND SchemaSmith_SupportsSystemVersioning() = 1;

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_AddVersioningDone = TRUE;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add system versioning to existing tables');
            SET v_AddVersioningDone = FALSE;
            OPEN cur_AddVersioning;

            add_versioning_loop: LOOP
                FETCH cur_AddVersioning INTO v_AddVersioningSql;
                IF v_AddVersioningDone THEN
                    LEAVE add_versioning_loop;
                END IF;

                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Add system versioning: ', v_AddVersioningSql));
                SET @exec_sql = v_AddVersioningSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;

            CLOSE cur_AddVersioning;
        END;
    END IF;

    -- =======================
    -- STEP 7.6: APPLY PER-COLUMN "WITHOUT SYSTEM VERSIONING" AFTER VERSIONING (#408 / F1S2)
    -- =======================
    -- STEP 3's per-column exclusion drift is gated on the table ALREADY reading SYSTEM VERSIONED, and STEP 3
    -- runs BEFORE STEP 7.5 -- so a table CONVERGING to versioned in THIS deploy had its declared column
    -- exclusions skipped, and a newly-added excluded column had its clause stripped at ADD COLUMN time
    -- (MissingTableAndColumnQuench, to avoid ERROR 4124 on a not-yet-versioned table). Now that STEP 7.5 has
    -- versioned the table, apply the exclusion to any declared-excluded column that does not yet carry it.
    -- Idempotent (fires only where the deployed column lacks the clause), so it is a harmless no-op for the
    -- columns STEP 3 already handled on already-versioned tables. Requires the SystemVersioningAlterHistory
    -- opt-in (STEP 2.96): MariaDB refuses column DDL on a versioned table without it (ERROR 4119). The gate
    -- reads the OPT-IN MODE from the @ss_system_versioning_alter_history user variable (what STEP 2.96 passes
    -- to the per-engine setter), NOT the @@system_versioning_alter_history SYSTEM variable -- MySQL rejects a
    -- routine that merely mentions that MariaDB-only system variable at CREATE time (ERROR 1193, even in an
    -- unreachable branch; see STEP 2.96's note), which would break kindle on MySQL. When the opt-in is off
    -- this is skipped and the exclusion converges on a later deploy, like any exclusion change on a versioned
    -- table. SchemaSmith_SupportsSystemVersioning() is already 0 on MySQL, so this whole block is MariaDB-only.
    -- The preview of the change below: a column of a table STEP 7.5 versions in this run. A column already on a versioned
    -- table is previewed by STEP 3's column pass, and one this run adds by its create row.
    IF SchemaSmith_SupportsSystemVersioning() = 1 AND UPPER(COALESCE(@ss_system_versioning_alter_history, '')) = 'KEEP' AND p_WhatIf = 1 THEN
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)),
               'wouldModify', 'WITHOUT SYSTEM VERSIONING'
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        INNER JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = c.TableKey
        INNER JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
            AND isc.ColumnKey = c.ColumnKey
        WHERE t.NewTable = 0
          AND t.IsSystemVersioned = 1
          AND c.IsWithoutSystemVersioning = 1
          AND ist.TABLE_TYPE != 'SYSTEM VERSIONED'
          AND isc.EXTRA NOT LIKE '%WITHOUT SYSTEM VERSIONING%';
    END IF;

    IF SchemaSmith_SupportsSystemVersioning() = 1 AND UPPER(COALESCE(@ss_system_versioning_alter_history, '')) = 'KEEP' AND p_WhatIf = 0 THEN
        BEGIN
            DECLARE v_ExclDone INT DEFAULT FALSE;
            DECLARE v_ExclSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
            DECLARE cur_Excl CURSOR FOR
                SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                              ' MODIFY COLUMN ', c.ColumnScript)
                FROM _SchemaSmith_Columns c
                INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                INNER JOIN _SchemaSmith_CatTables ist
                    ON ist.TableKey = c.TableKey
                INNER JOIN _SchemaSmith_CatColumns isc
                    ON isc.TableKey = c.TableKey
                    AND isc.ColumnKey = c.ColumnKey
                WHERE t.NewTable = 0
                  AND c.IsWithoutSystemVersioning = 1
                  AND ist.TABLE_TYPE = 'SYSTEM VERSIONED'
                  AND isc.EXTRA NOT LIKE '%WITHOUT SYSTEM VERSIONING%';

            DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_ExclDone = TRUE;

            SET v_ExclDone = FALSE;
            CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
            CALL SchemaSmith_SnapshotQuenchColumns(p_DatabaseName);
            -- A column this run added is recorded as created; giving it its declared clause is part of that.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)),
                   'modified', 'WITHOUT SYSTEM VERSIONING'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            INNER JOIN _SchemaSmith_CatTables ist
                ON ist.TableKey = c.TableKey
            INNER JOIN _SchemaSmith_CatColumns isc
                ON isc.TableKey = c.TableKey
                AND isc.ColumnKey = c.ColumnKey
            WHERE t.NewTable = 0
              AND c.IsWithoutSystemVersioning = 1
              AND ist.TABLE_TYPE = 'SYSTEM VERSIONED'
              AND isc.EXTRA NOT LIKE '%WITHOUT SYSTEM VERSIONING%'
              AND NOT EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                               WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'column' AND a.ActionType = 'created'
                                 AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin
                                     = CONVERT(CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)) USING utf8mb4) COLLATE utf8mb4_bin);
            OPEN cur_Excl;
            excl_loop: LOOP
                FETCH cur_Excl INTO v_ExclSql;
                IF v_ExclDone THEN LEAVE excl_loop; END IF;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Apply WITHOUT SYSTEM VERSIONING: ', v_ExclSql));
                SET @exec_sql = v_ExclSql;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END LOOP;
            CLOSE cur_Excl;
        END;
    END IF;

    -- Update ProductOwnership for managed tables (non-WhatIf mode only)
    IF p_WhatIf = 0 THEN
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName, PreventDrop)
        SELECT p_ProductName, '', p_DatabaseName, 'TABLE', SchemaSmith_StripBacktickWrapping(t.TableName), COALESCE(t.PreventDrop, 0)
        FROM _SchemaSmith_Tables t
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_ExistingTables ist
            WHERE ist.TableKey = t.TableKey
        );

        -- INSERT IGNORE skips existing ownership rows, so a toggled PreventDrop would not take
        -- effect without this refresh UPDATE carrying the current per-table flag onto the row.
        -- Same identifier-key treatment as STEP 0, and for a sharper reason: the INSERT above matches
        -- its rows with BINARY, so a case-insensitive join here refreshed PreventDrop from whichever
        -- of two case-differing tables the collation happened to pick. ProductName stays on a plain
        -- comparison -- a product name is not a server identifier and lower_case_table_names has
        -- nothing to say about it.
        UPDATE SchemaSmith_ProductOwnership po
          JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName))
         SET po.PreventDrop = COALESCE(t.PreventDrop, 0)
         WHERE CONVERT(po.ProductName USING utf8mb4) = CONVERT(p_ProductName USING utf8mb4)
           AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
           AND po.ObjectType = 'TABLE';

        -- Leaving the package drops only what is recorded for exactly this product, so a record in another spelling of the
        -- name (letter case, accents) is rewritten while the package still declares the table. An index's own record is
        -- rewritten where the declared indexes are recorded: the other spelling may have indexes of its own on the table.
        IF EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po WHERE CONVERT(po.ProductName USING utf8mb4) = CONVERT(p_ProductName USING utf8mb4) AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)) THEN
            UPDATE SchemaSmith_ProductOwnership po
              JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName))
                OR (po.ObjectType <> 'TABLE' AND SUBSTRING(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName)) + 1, 1) = '.'
                    AND SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName)))) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)))
             SET po.ProductName = p_ProductName
             WHERE CONVERT(po.ProductName USING utf8mb4) = CONVERT(p_ProductName USING utf8mb4)
               AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
               AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
               AND po.ObjectType IN ('TABLE', 'FOREIGN KEY', 'CHECK CONSTRAINT');
        END IF;
    END IF;

    -- =======================
    -- No-drop protection tier (#270): when protected mode is active the caller forces
    -- p_DropTablesRemovedFromProduct to 0 so STEP 8 is skipped. Record the tables that WOULD have
    -- been dropped by absence (owned, present in the catalog, absent from the package, not sticky
    -- PreventDrop) to the ChangeAudit seam as 'dropSuppressed' so the run can surface a manifest. Same
    -- by-absence predicate as STEP 8; materialized first (INFORMATION_SCHEMA read out of the DML,
    -- Index-B crash-safety), then a discrete audit insert. Audit rows only, so it runs regardless
    -- of p_WhatIf.
    IF p_CaptureWouldDrop = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Capture tables suppressed by PreventDrop (would drop by absence)');
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropTables;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropTables (
            RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT INTO _SchemaSmith_WouldDropTables (TableName)
        SELECT po.ObjectName
        FROM SchemaSmith_ProductOwnership po
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 0
          AND EXISTS (
              SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
              WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_Tables t
              WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
          )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'table', CONCAT(p_DatabaseName, '.', TableName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropTables;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropTables;
    END IF;

    -- =======================
    -- STEP 8: DROP TABLES REMOVED FROM PRODUCT
    -- =======================
    -- Drop tables that are owned by this product but no longer in the definition
    IF p_DropTablesRemovedFromProduct = 1 THEN
        -- Data-loss guard: a partitioned table spreads data across partitions that DROP TABLE
        -- destroys outright. It fires whether the partitioning was DECLARED (#partitioning, K3) or added
        -- by hand after deployment -- and the hand-added case is still the common one, since partitioning
        -- usually happens once a table has grown -- so either way an ordinary product-owned table can end
        -- up looking like an ordinary drop-by-absence candidate.
        -- Fail closed before any DDL below, in both live and WhatIf mode, mirroring the
        -- UnsupportedFeaturePolicy=fail SIGNAL pattern used elsewhere in this proc. Table names are
        -- logged individually first (the SIGNAL MESSAGE_TEXT below stays well under MySQL's 128-char
        -- limit -- see STEP 4's comment on that limit).
        -- Each candidate is waited for before it is read (SchemaSmith_PartitionedAfterWait): a skipped read once let a
        -- partitioned table through as an ordinary one, and the DROP below then waited out the other session's DDL.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LockTables;
        CREATE TEMPORARY TABLE _SchemaSmith_LockTables (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- The same candidates the drop below takes; a table's key names it (the name itself under lower_case_table_names 0).
        INSERT INTO _SchemaSmith_LockTables (TABLE_NAME)
        SELECT DISTINCT ist.TableKey
          FROM SchemaSmith_ProductOwnership po
          JOIN _SchemaSmith_ExistingBaseTables ist
            ON ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
         WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
           AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
           AND po.ObjectType = 'TABLE'
           AND COALESCE(po.PreventDrop, 0) = 0
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                            WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName))
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));
        CALL SchemaSmith_PartitionedAfterWait(p_DatabaseName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT DISTINCT CONNECTION_ID(), CONCAT('  Partitioned table removed from product, not dropped (data-loss guard): ', po.ObjectName)
        FROM SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_CatPartitioned ip
            ON ip.TableKey = SchemaSmith_IdentifierKey(po.ObjectName) AND ip.Partitioned = 1
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 0
          AND EXISTS (
              SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
              WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_Tables t
              WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
          )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

        IF ROW_COUNT() > 0 THEN
            SET @ss_msg = 'Partitioned table(s) skipped by drop-by-absence guard; drop manually or mark PreventDrop.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;

        IF EXISTS (SELECT 1 FROM _SchemaSmith_LockTables) THEN
            IF @@SESSION.foreign_key_checks = 0 THEN
                CALL SchemaSmith_ResolveDeferredSkips(p_DatabaseName, 'a table drop');
            ELSEIF p_WhatIf = 1 THEN
                CALL SchemaSmith_NoteDeferredSkips('a table drop');
            ELSE
                SET v_DeferredAction = 'a table drop';
            END IF;
        END IF;
        -- #289: drop any foreign key that REFERENCES a table about to be removed BEFORE the table
        -- drop below, otherwise the DROP TABLE fails on a still-present inbound dependency.
        -- Helper temp table mirrors the column-drop FK pattern above (avoids the MySQL
        -- optimizer bug with INFORMATION_SCHEMA.KEY_COLUMN_USAGE joins), keyed on
        -- (TableName, ConstraintName) like SchemaSmith_ForeignKeyQuench's approach.
        -- One in another database has stopped the deploy in SchemaSmith_DestructiveChangeGate (#1106).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_InboundFKsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_InboundFKsToDrop (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, ConstraintName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        INSERT IGNORE INTO _SchemaSmith_InboundFKsToDrop (TableName, ConstraintName)
        SELECT DISTINCT
            CONVERT(kcu.TABLE_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
            CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci
        FROM SchemaSmith_ProductOwnership po
        INNER JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
            ON kcu.TABLE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */ AND kcu.REFERENCED_TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_SCHEMA) = v_DbKey
           AND SchemaSmith_IdentifierKey(kcu.REFERENCED_TABLE_NAME) = SchemaSmith_IdentifierKey(po.ObjectName)
        INNER JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
            ON tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA)
           AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(kcu.TABLE_NAME)
           AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME)
           AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY'
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 0
          AND EXISTS (
              SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
              WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
          )
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_Tables t
              WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
          )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

        -- WhatIf drops nothing, so a key the column drops would take is still in the catalog here; preview it once.
        IF p_WhatIf = 1 THEN
            DELETE i FROM _SchemaSmith_InboundFKsToDrop i
             WHERE EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                      WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                        AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(i.TableName, '.', i.ConstraintName) USING utf8mb4) COLLATE utf8mb4_bin);
        END IF;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop inbound foreign keys referencing tables removed from product');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop inbound FK: ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
        FROM _SchemaSmith_InboundFKsToDrop;

        -- Materialize: fold each table's inbound FK drops into one multi-clause ALTER, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_InboundFKDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_InboundFKDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_InboundFKDropStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
        FROM _SchemaSmith_InboundFKsToDrop
        GROUP BY TableName;

        IF p_WhatIf = 0 THEN
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_InboundFKDropStmts) INTO @v_inboundfk_id;
            WHILE @v_inboundfk_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_InboundFKDropStmts WHERE RowId = @v_inboundfk_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_InboundFKDropStmts WHERE RowId > @v_inboundfk_id) INTO @v_inboundfk_id;
            END WHILE;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_InboundFKDropStmts;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), IF(p_WhatIf = 1, 'wouldDrop', 'dropped')
        FROM _SchemaSmith_InboundFKsToDrop;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_InboundFKsToDrop;

        -- A CustomTableDrop hook (e.g. a recyclebin pattern) replaces the plain DROP TABLE when the
        -- user has installed a SchemaSmith_CustomTableDrop procedure in this database, mirroring the
        -- SQL Server / PostgreSQL hook.
        SELECT (SELECT COUNT(*) FROM INFORMATION_SCHEMA.ROUTINES
                                WHERE ROUTINE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(ROUTINE_SCHEMA) = v_DbKey
                                  AND ROUTINE_NAME = 'SchemaSmith_CustomTableDrop'
                                  AND ROUTINE_TYPE = 'PROCEDURE') INTO @has_custom_drop;

        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop tables removed from product');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(),
                   CASE WHEN @has_custom_drop = 1
                        THEN CONCAT('CALL SchemaSmith_CustomTableDrop(', QUOTE(CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_unicode_ci), ', ', QUOTE(po.ObjectName), ')')
                        ELSE CONCAT('DROP TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(po.ObjectName), '`')
                        END
            FROM SchemaSmith_ProductOwnership po
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType = 'TABLE'
              AND COALESCE(po.PreventDrop, 0) = 0
              -- Table exists
              AND EXISTS (
                  SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                  WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
              )
              -- Not in current definition
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_Tables t
                  WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
              )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

            -- #363: WhatIf twin of the ELSE-branch 'table'/'dropped' audit; same predicate, ObjectName
            -- is po.ObjectName (= _SchemaSmith_TablesToDrop.TableName in the real branch).
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'table', po.ObjectName, 'wouldDrop'
            FROM SchemaSmith_ProductOwnership po
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType = 'TABLE'
              AND COALESCE(po.PreventDrop, 0) = 0
              AND EXISTS (
                  SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                  WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
              )
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_Tables t
                  WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
              )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));
        ELSE
            -- Materialize tables to drop: table name + the exact per-table drop statement
            -- (CALL SchemaSmith_CustomTableDrop(...) when the hook is installed, else DROP TABLE).
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TablesToDrop;
            CREATE TEMPORARY TABLE _SchemaSmith_TablesToDrop (
                RowId INT AUTO_INCREMENT PRIMARY KEY,
                TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                DropSql TEXT NOT NULL
            ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

            INSERT INTO _SchemaSmith_TablesToDrop (TableName, DropSql)
            SELECT
                po.ObjectName,
                CASE WHEN @has_custom_drop = 1
                     THEN CONCAT('CALL SchemaSmith_CustomTableDrop(', QUOTE(CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_unicode_ci), ', ', QUOTE(po.ObjectName), ')')
                     ELSE CONCAT('DROP TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(po.ObjectName), '`')
                     END
            FROM SchemaSmith_ProductOwnership po
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType = 'TABLE'
              AND COALESCE(po.PreventDrop, 0) = 0
              -- Table exists
              AND EXISTS (
                  SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                  WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin
              )
              -- Not in current definition
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_Tables t
                  WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName)
              )
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop tables removed from product');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), IF(@has_custom_drop = 1, CONCAT('  Handing table ', TableName, ' to SchemaSmith_CustomTableDrop (no longer in product)'), CONCAT('  Drop table: ', TableName))
            FROM _SchemaSmith_TablesToDrop;

            -- Object-change audit (#243 E5): one row per table about to be dropped (set-based over the
            -- computed _SchemaSmith_TablesToDrop temp; the drop below folds them into one statement).
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'table', TableName, 'dropped'
            FROM _SchemaSmith_TablesToDrop;

            IF @has_custom_drop = 1 THEN
                -- The CustomTableDrop hook takes exactly one table per CALL, so multiple tables
                -- can't fold into a single statement here. Drain via WHILE (still removes the
                -- cursor, even though each row stays its own statement).
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_TablesToDrop) INTO @v_droptbl_id;
                WHILE @v_droptbl_id IS NOT NULL DO
                    SELECT DropSql INTO @exec_sql FROM _SchemaSmith_TablesToDrop WHERE RowId = @v_droptbl_id;
                    PREPARE stmt FROM @exec_sql;
                    EXECUTE stmt;
                    DEALLOCATE PREPARE stmt;
                    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_TablesToDrop WHERE RowId > @v_droptbl_id) INTO @v_droptbl_id;
                END WHILE;
            ELSE
                -- Fold ALL tables to drop into ONE multi-target DROP TABLE statement.
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropTableFoldStmt;
                CREATE TEMPORARY TABLE _SchemaSmith_DropTableFoldStmt (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
                    ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                INSERT INTO _SchemaSmith_DropTableFoldStmt (Stmt)
                SELECT CONCAT('DROP TABLE ',
                              GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`') ORDER BY TableName SEPARATOR ', '))
                FROM _SchemaSmith_TablesToDrop
                HAVING COUNT(*) > 0;

                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropTableFoldStmt) INTO @v_droptblfold_id;
                WHILE @v_droptblfold_id IS NOT NULL DO
                    SELECT Stmt INTO @exec_sql FROM _SchemaSmith_DropTableFoldStmt WHERE RowId = @v_droptblfold_id;
                    PREPARE stmt FROM @exec_sql;
                    EXECUTE stmt;
                    DEALLOCATE PREPARE stmt;
                    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropTableFoldStmt WHERE RowId > @v_droptblfold_id) INTO @v_droptblfold_id;
                END WHILE;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropTableFoldStmt;
            END IF;

            -- Remove dropped tables (and their indexes) from ProductOwnership, set-based.
            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_TablesToDrop d
                ON SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(d.TableName)
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType = 'TABLE';

            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_TablesToDrop d
                ON SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(d.TableName))) = SchemaSmith_IdentifierKey(d.TableName)
               AND SUBSTRING(po.ObjectName, CHAR_LENGTH(d.TableName) + 1, 1) = '.'
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType IN ('INDEX', 'FOREIGN KEY', 'CHECK CONSTRAINT');

            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TablesToDrop;
        END IF;

        -- The same product but for the spelling of its name: it may be another product's table, so it is kept and named.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Kept table ', po.ObjectName, ': it is recorded for product [', po.ProductName, '], not [', p_ProductName,
                                       '], so leaving this package does not drop it. If it is this product''s, drop it by hand.')
        FROM SchemaSmith_ProductOwnership po
        WHERE CONVERT(po.ProductName USING utf8mb4) = CONVERT(p_ProductName USING utf8mb4)
          AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 0
          AND EXISTS (SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                       WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin)
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                            WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName))
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));

        -- #270: report tables removed from the product but retained because PreventDrop is set.
        -- The protected table still exists and is still absent from _SchemaSmith_Tables in both the
        -- WhatIf and live paths (it was excluded from the drop candidate sets above), so this mirror
        -- set is correct either way. Discrete INFORMATION_SCHEMA read (Index-B crash-safety).
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('Table ', po.ObjectName, ' removed from product but PreventDrop is set — skipping drop (protected)')
        FROM SchemaSmith_ProductOwnership po
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType = 'TABLE'
          AND COALESCE(po.PreventDrop, 0) = 1
          AND EXISTS (SELECT 1 FROM _SchemaSmith_ExistingBaseTables ist
                       WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin)
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                            WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName))
          AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_TablesDeclaredElsewhere e WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(e.TableName)) = SchemaSmith_IdentifierKey(po.ObjectName));
    END IF;

    -- =======================
    -- STEP 9 (D5): CATALOG-RECONCILE PRUNE
    -- =======================
    -- Parity prune for tables dropped OUT of band (a migration or DBA dropped the physical table
    -- without going through SchemaSmith), so their ownership rows don't go stale. The STEP 8 cleanup
    -- only removes ownership for tables THIS run dropped, so protected tables keep ownership (intended).
    -- Live path only (WhatIf must not mutate ownership). Materialize the catalog read into a temp
    -- table first (a SELECT, not DML), then DELETE against the temp — matching the STEP 8 ELSE
    -- crash-safety convention so no INFORMATION_SCHEMA read runs inside DML (Index-B).
    IF p_WhatIf = 0 THEN
        -- Rebuild the existing-table snapshot to the POST-drop state: the prune must see tables STEP 8 just
        -- dropped (and any dropped out-of-band) as gone, so their ownership rows are reconciled here.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingTables;
        CREATE TEMPORARY TABLE _SchemaSmith_ExistingTables (
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableKey)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT IGNORE INTO _SchemaSmith_ExistingTables (TableKey)
        SELECT TableKey FROM _SchemaSmith_CatTables WHERE TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OrphanedOwnership;
        CREATE TEMPORARY TABLE _SchemaSmith_OrphanedOwnership (Id INT PRIMARY KEY)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_OrphanedOwnership (Id)
        SELECT po.Id
          FROM SchemaSmith_ProductOwnership po
          WHERE CONVERT(po.ProductName USING utf8mb4) = CONVERT(p_ProductName USING utf8mb4)
            AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
            AND po.ObjectType = 'TABLE'
            AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ExistingTables ist
                             WHERE ist.TableKey = CONVERT(IF(@@lower_case_table_names = 0, po.ObjectName, LOWER(po.ObjectName)) USING utf8mb4) COLLATE utf8mb4_bin);
        -- Gone by a catalog read, which can miss a table another session is altering: each is confirmed before its row goes.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AbsentNames;
        CREATE TEMPORARY TABLE _SchemaSmith_AbsentNames (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_AbsentNames (TABLE_NAME)
        SELECT po.ObjectName FROM SchemaSmith_ProductOwnership po JOIN _SchemaSmith_OrphanedOwnership o ON o.Id = po.Id;
        CALL SchemaSmith_ConfirmAbsent(p_DatabaseName);
        DELETE po FROM SchemaSmith_ProductOwnership po
          JOIN _SchemaSmith_OrphanedOwnership o ON o.Id = po.Id;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OrphanedOwnership;
    END IF;

    -- =========================================================================
    -- STEP 0.5: Degrade descending index key parts below MySQL 8.0 / MariaDB 10.8
    -- =========================================================================
    -- These engines parse-and-ignore a DESC key part (silently storing it ascending). There is no
    -- equivalent, so a declared DESC index is stored + compared as ascending (SchemaSmith_NormalizeIndexColumns
    -- drops the DESC suffix below the floor, so the create/compare steps below see an ascending index and stay
    -- idempotent). Record one 'downgraded' manifest row + a run-log line per affected index so the downgrade is
    -- visible, mirroring the CHECK-constraint degrade. At/above the floor this is a no-op.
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
    -- STEP 0.6: Degrade invisible indexes below MySQL 8.0 / MariaDB 10.6
    -- =========================================================================
    -- The INVISIBLE (MySQL) / IGNORED (MariaDB) keyword is a hard syntax error below these versions (unlike a
    -- DESC key part, which parses-and-ignores). A declared invisible index degrades: the visibility clause is
    -- suppressed (see the create pass) and the modified-index compare ignores the visibility difference so the
    -- deploy stays idempotent. 'fail' aborts naming the offending index(es); 'warn' (default) records one
    -- 'downgraded' manifest row + a run-log line per declared invisible index. At/above the floor this is a no-op.
    IF SchemaSmith_SupportsInvisibleIndex() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Indexes WHERE IsVisible = 0) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible index requires MySQL 8.0 / MariaDB 10.6 (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
            FROM _SchemaSmith_Indexes i WHERE i.IsVisible = 0;
            SET @ss_msg = 'Invisible index requires MySQL 8.0 / MariaDB 10.6 (UnsupportedFeaturePolicy=fail). See the run log for the full list.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible index stored visible (requires MySQL 8.0 / MariaDB 10.6 - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName))
            FROM _SchemaSmith_Indexes i WHERE i.IsVisible = 0;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'INDEX (invisible, MySQL 8.0 / MariaDB 10.6)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(i.TableName), '.', SchemaSmith_StripBacktickWrapping(i.IndexName)), 'downgraded'
            FROM _SchemaSmith_Indexes i WHERE i.IsVisible = 0;
        END IF;
    END IF;

    -- =========================================================================
    -- STEP 0.7: Degrade functional/expression indexes below MySQL 8.0.13 (MariaDB: always)
    -- =========================================================================
    -- Unlike a DESC key part (parsed-and-ignored) or INVISIBLE (a suppressible clause), a functional/
    -- expression key part is a hard syntax error below the floor -- there is no reduced form to fall
    -- back to, so the whole index is skipped rather than degraded in place (same shape as
    -- SchemaSmith_SupportsDefaultExpression's column skip). MariaDB has no equivalent in this form at
    -- ANY version (SchemaSmith_SupportsFunctionalIndex() is unconditionally 0 there), so this block
    -- fires on MariaDB every time a functional index is declared, not just below some threshold -- the
    -- mirror image of SchemaSmith_SupportsDefaultExpression, which is unconditionally 1 on MariaDB. A
    -- multi-valued index (CAST(... AS ... ARRAY)) is a functional key part too, and needs 8.0.17;
    -- SchemaSmith_IndexKeyPartsUnsupported answers both. 'fail' aborts naming
    -- the offending index(es); 'warn' (default) records one 'downgraded' manifest row + a run-log line
    -- per declared functional index -- STEP 2 (modified-detect) and STEP 3 (create) below exclude it via
    -- the identical predicate, leaving any live index of the same name untouched.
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

    -- =========================================================================
    -- Detection snapshot: the live index picture read ONCE here into a temp table so STEP 1 (rename)
    -- and STEP 2 (modified) join it instead of re-reading INFORMATION_SCHEMA.STATISTICS per declared
    -- index. INFORMATION_SCHEMA is not a stored table on MySQL/MariaDB -- each access re-materialises
    -- server-wide metadata -- so the original per-row reads (a STATISTICS join plus a correlated
    -- GROUP_CONCAT column-list subquery, per declared index) cost (declared indexes x whole-server
    -- scans). This snapshot reflects the catalog BEFORE STEP 1's renames and STEP 2's drops, which is
    -- exactly the state both passes read: STEP 1 renames only where the column list already matches
    -- (so it never changes what STEP 2 compares), and STEP 2 excludes just-renamed indexes via
    -- _SchemaSmith_IndexRenames -- so the pre-mutation snapshot is equivalent to the live reads it
    -- replaces. STEP 3 (create-missing) needs the POST-drop state and takes its own later snapshot.
    -- One row per index; NormColumns is built by the same GROUP_CONCAT expression the correlated
    -- subqueries used, so composite index column lists compare byte-for-byte as before.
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

    -- A names-only copy of the same snapshot. STEP 1 references the snapshot twice in one statement
    -- (the main join AND the "new index name doesn't exist" NOT EXISTS); MySQL/MariaDB forbid opening a
    -- TEMPORARY table twice in a single query (ER_CANT_REOPEN_TABLE 1137) -- the original could because
    -- it read INFORMATION_SCHEMA (not a temp) on both sides. The second reference reads this copy.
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

    -- Handle renames. Recorded under the new name with the old one in Detail, as table and column renames are; each is
    -- recorded once its ALTER has run, so one that failed is not reported as made (a preview records them all up front).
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

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_RenameStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT, AuditDetail TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_RenameStmts (AuditName, AuditDetail, LogMsg, Stmt)
        SELECT
            CONCAT(TableName, '.', NewIndexName), CONCAT(TableName, '.', OldIndexName),
            CONCAT('  Rename index: ', TableName, '.', OldIndexName, ' -> ', NewIndexName),
            CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                   SchemaSmith_BuildIndexRenameClause(p_DatabaseName, TableName, OldIndexName, NewIndexName))
        FROM _SchemaSmith_IndexRenames;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RenameStmts) INTO @ss_id;
        WHILE @ss_id IS NOT NULL DO
            SELECT LogMsg, Stmt INTO @ss_log, @exec_sql FROM _SchemaSmith_RenameStmts WHERE RowId = @ss_id;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), 'index', AuditName, 'renamed', AuditDetail FROM _SchemaSmith_RenameStmts WHERE RowId = @ss_id;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RenameStmts WHERE RowId > @ss_id) INTO @ss_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameStmts;

        -- Update ProductOwnership with the new names. Done set-based after the renames: the
        -- STEP 1 "new name doesn't exist" filter rules out rename chains (a->b where b is itself
        -- a live index), so no old name equals another rename's new name and one pass suffices.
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

    -- Find indexes where the name matches but the definition is different
    -- MariaDB (11.4.13 measured) applies nothing when one ALTER drops a unique key and adds it again with only WITHOUT
    -- OVERLAPS changed, either way; ALGORITHM=COPY applies it, so such a key is marked for its swap. The test is the one the
    -- detection below uses: below 11.4 the catalog does not say whether a key is WITHOUT OVERLAPS, so the flag read there is
    -- always 0 and a declared temporal key changed for another reason would be copied for nothing.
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
      -- the degrade guard above) is left untouched rather than flagged modified-and-dropped: STEP 3 below
      -- excludes it from recreation via the identical predicate, so dropping it here would lose it for good.
      AND NOT SchemaSmith_IndexKeyPartsUnsupported(i.IndexColumns) = 1
      -- Check if definition differs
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
          -- Or the kind differs (BTREE, HASH, SPATIAL). This detector never compared it, so a real change of kind
          -- was not applied; SchemaSmith_IndexTypesMatch is also what IndexOnlyQuench uses.
          OR SchemaSmith_IndexTypesMatch(i.IndexType, snap.IndexType, p_DatabaseName, i.TableName) = 0
          -- Or visibility differs (FULLTEXT indexes don't support INVISIBLE, skip them). Below the
          -- invisible-index floor (MySQL 8.0 / MariaDB 10.6) the keyword can't be emitted, so a declared
          -- invisible index is stored visible; ignore the visibility difference there or it churns every run.
          -- viz.IsVisible is the once-snapshotted per-engine visibility (IS_VISIBLE / IGNORED), replacing
          -- the per-candidate SchemaSmith_IndexIsVisible() read; it is populated only at/above the floor,
          -- which is exactly when SchemaSmith_SupportsInvisibleIndex() = 1 gates this term.
          OR (CAST(UPPER(snap.IndexType) AS BINARY) != CAST('FULLTEXT' AS BINARY)
              AND SchemaSmith_SupportsInvisibleIndex() = 1
              AND i.IsVisible != viz.IsVisible)
          -- Or comment differs (symmetric: covers added, changed, and cleared, matching the column
          -- comment predicate in ModifiedTableQuench). FULLTEXT indexes never reach this file (parsed
          -- separately into _SchemaSmith_FullTextIndexes), so no FULLTEXT exclusion is needed here.
          OR (CAST(COALESCE(snap.IndexComment, '') AS BINARY) != CAST(COALESCE(i.Comment, '') AS BINARY))
      );

    -- Modified indexes are listed here, and MissingIndexesAndConstraintsQuench replaces each in a single ALTER, so that one
    -- the server refuses leaves the old index instead of none. One a foreign key needs cannot be dropped on its own at all
    -- (1553), and MySQL checks it against the key only once both the drop and the add are done. The list is kept in
    -- SchemaSmith_PendingIndexSwaps, not only in this session, so a run resumed after this step still replaces them (#871).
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
    IF p_WhatIf = 0 THEN
        -- What an earlier run of these tables left is decided again here.
        DELETE p FROM SchemaSmith_PendingIndexSwaps p
          JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(p.TableName);
    END IF;
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(m.IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(m.TableName), '`')
        FROM _SchemaSmith_ModifiedIndexes m
        LEFT JOIN _SchemaSmith_DeferredIndexSwaps d ON d.TableName = m.TableName AND d.IndexName = m.IndexName
        WHERE d.IndexName IS NULL;

        -- WhatIf twin of the 'index'/'dropped' audit below.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'wouldDrop'
        FROM _SchemaSmith_ModifiedIndexes;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop and recreate modified indexes');

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropModIdxStmts;
        -- AlterStmt and OnlineMode: OnlineApply drops through the online forms, which MariaDB takes only on an ALTER TABLE.
        CREATE TEMPORARY TABLE _SchemaSmith_DropModIdxStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT,
                                                             TableName VARCHAR(128) COLLATE utf8mb4_bin, IndexName VARCHAR(128) COLLATE utf8mb4_bin,
                                                             AlterStmt TEXT, OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_DropModIdxStmts (LogMsg, Stmt, AuditName, TableName, IndexName, AlterStmt)
        SELECT
            CONCAT('  Drop and recreate index: ', TableName, '.', IndexName),
            CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`'),
            CONCAT(TableName, '.', IndexName), TableName, IndexName,
            CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '`')
        FROM _SchemaSmith_ModifiedIndexes m
        WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_DeferredIndexSwaps d WHERE d.TableName = m.TableName AND d.IndexName = m.IndexName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop and recreate index: ', TableName, '.', IndexName, ' (in one statement, with the missing indexes)')
        FROM _SchemaSmith_DeferredIndexSwaps;
        UPDATE _SchemaSmith_DropModIdxStmts s
          JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(s.TableName)
           SET s.OnlineMode = t.OnlineMode;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropModIdxStmts) INTO @ss_id;
        WHILE @ss_id IS NOT NULL DO
            SELECT LogMsg, Stmt, AuditName, TableName, IndexName, AlterStmt, OnlineMode INTO @ss_log, @exec_sql, @ss_auditname, @ss_tbl, @ss_idx, @ss_online_sql_alter, @ss_online_mode
              FROM _SchemaSmith_DropModIdxStmts WHERE RowId = @ss_id;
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
                INSERT INTO _SchemaSmith_DeferredIndexSwaps (TableName, IndexName) VALUES (@ss_tbl, @ss_idx);
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('    A foreign key needs ', @ss_auditname, ': it is replaced in one statement when it is recreated'));
            ELSE
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped', @ss_online_form);
            END IF;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropModIdxStmts WHERE RowId > @ss_id) INTO @ss_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropModIdxStmts;
        INSERT INTO SchemaSmith_PendingIndexSwaps (TableName, IndexName, CopyRebuild)
        SELECT TableName, IndexName, CopyRebuild FROM _SchemaSmith_DeferredIndexSwaps;
    END IF;

    -- =========================================================================
    -- No-drop protection tier (#270): capture indexes that WOULD have been dropped by absence but
    -- are suppressed. STEP 8 below is skipped entirely under protection (QuenchModifiedTables, the
    -- caller, forces both p_DropUnknownIndexes and p_DropIndexesRemovedFromProduct false), so its _SchemaSmith_Step8Idx
    -- snapshot is never built; this block is self-contained — it snapshots the catalog
    -- (INFORMATION_SCHEMA out of the set-based DML, #337 crash-safety), then computes BOTH STEP 8
    -- axes' by-absence candidates MINUS their env gates into one temp — AXIS 1 removed-from-product
    -- (keeps the per-table COALESCE(t.DropIndexesRemovedFromProduct,1) opt-out, PRIMARY/rename/
    -- owned-by-product exclusions) UNION AXIS 2 unknown/out-of-band — then a discrete audit insert.
    -- Modified/for-change indexes are NOT captured: they remain in _SchemaSmith_Indexes so both axes'
    -- "not in current definition" predicate excludes them (ModifiedTableQuench drops-then-recreates them, a
    -- transient change, never a protection-withheld drop). Audit rows only, so it runs regardless of
    -- p_WhatIf. The capture signal is the session user-variable @ss_capture_would_drop set by the
    -- caller on the connection (this proc takes no new parameter). ObjectName/ObjectType mirror STEP
    -- 8's 'index'/'dropped' audit: ObjectType 'index', ObjectName CONCAT(TableName, '.', IndexName).
    IF COALESCE(@ss_capture_would_drop, 0) = 1 THEN
        -- Catalog snapshot (one row per index; SEQ_IN_INDEX = 1). Mirrors STEP 8's _SchemaSmith_Step8Idx.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8IdxCat;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropStep8IdxCat (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_WouldDropStep8IdxCat (TableName, IndexName)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4)
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
          AND s.SEQ_IN_INDEX = 1;

        -- Defined-index snapshot (table.index pairs from the current definition). This is the
        -- "not in current definition" bridge and is exactly what keeps modified indexes (still in
        -- _SchemaSmith_Indexes) out of the capture set.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8DefIdx;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropStep8DefIdx (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_WouldDropStep8DefIdx (TableName, IndexName)
        SELECT CONVERT(SchemaSmith_StripBacktickWrapping(i.TableName) USING utf8mb4),
               CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4)
        FROM _SchemaSmith_Indexes i;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8Indexes;
        CREATE TEMPORARY TABLE _SchemaSmith_WouldDropStep8Indexes (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

        -- AXIS 1 — removed-from-product (env gate p_DropIndexesRemovedFromProduct dropped; per-table opt-out kept).
        INSERT IGNORE INTO _SchemaSmith_WouldDropStep8Indexes (TableName, IndexName)
        SELECT DISTINCT
            ei.TableName,
            ei.IndexName
        FROM SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_WouldDropStep8IdxCat ei
            ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
            AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
        INNER JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
        LEFT JOIN _SchemaSmith_WouldDropStep8DefIdx di
            ON SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
            AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
        WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
          -- Per-table tightening (the env/product gate is removed for capture)
          AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
          -- Never drop PRIMARY KEY
          AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != _utf8mb4'PRIMARY' COLLATE utf8mb4_unicode_ci
          -- Not in current definition (LEFT JOIN produces NULL when not found) — also excludes modified indexes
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
        INSERT IGNORE INTO _SchemaSmith_WouldDropStep8Indexes (TableName, IndexName)
        SELECT CONVERT(ei.TableName USING utf8mb4), CONVERT(ei.IndexName USING utf8mb4)
        FROM _SchemaSmith_WouldDropStep8IdxCat ei
        INNER JOIN _SchemaSmith_Tables t
            ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
        WHERE UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != _utf8mb4'PRIMARY' COLLATE utf8mb4_unicode_ci
          -- Not in current definition — also excludes modified indexes (still present in _SchemaSmith_Indexes)
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_WouldDropStep8DefIdx di
              WHERE SchemaSmith_IdentifierKey(di.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(di.IndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
          )
          -- Not owned by this product
          AND NOT EXISTS (
              SELECT 1 FROM SchemaSmith_ProductOwnership po
              WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
          )
          -- Not a renamed index
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_IndexRenames r
              WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
          );

        -- A declared FULLTEXT index is part of the definition too: it is parsed into _SchemaSmith_FullTextIndexes, not
        -- _SchemaSmith_Indexes, and both axes above read only the latter, so it was dropped as removed or unknown (#530).
        DELETE d FROM _SchemaSmith_WouldDropStep8Indexes d
          JOIN _SchemaSmith_FullTextIndexes ft
            ON ft.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(d.IndexName);

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'dropSuppressed'
        FROM _SchemaSmith_WouldDropStep8Indexes;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8Indexes;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8DefIdx;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_WouldDropStep8IdxCat;
    END IF;

    -- =========================================================================
    -- STEP 8: Drop indexes not in the definition — two disjoint axes, matching SQL Server / PostgreSQL:
    --   * removed-from-product (owned by this product, no longer in the JSON) — gated by
    --     p_DropIndexesRemovedFromProduct (default on) + per-table tightening.
    --   * out-of-band (in the catalog, NOT owned by this product) — gated by p_DropUnknownIndexes
    --     (default off).
    -- =========================================================================
    IF p_DropUnknownIndexes = 1 OR p_DropIndexesRemovedFromProduct = 1 THEN
        -- Crash-safe snapshot for STEP 8 ONLY. Taken HERE, after this procedure's own column work and
        -- its index rename / modified-index drops, so it reflects the current catalog state at this
        -- point. Index CREATION now runs later, in MissingIndexesAndConstraintsQuench -- the one
        -- ordering difference from before this block moved here. It is benign: an index that creation
        -- would add is present in the declared definition, so both axes below exclude it either way.
        -- STEP 8's ProductOwnership x STATISTICS detection is the frequent-run segfault trigger
        -- the roadmap identifies, so it (and its FK-drop join) read these snapshots instead of live
        -- INFORMATION_SCHEMA. SEQ_IN_INDEX = 1 yields one row per index (NON_UNIQUE is index-level),
        -- collapsing the original LEFT JOIN s + EXISTS s2 into a single snapshot reference (no 1137).
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Step8Idx;
        CREATE TEMPORARY TABLE _SchemaSmith_Step8Idx (
            TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            NonUnique TINYINT DEFAULT 0,
            PRIMARY KEY (TableName, IndexName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_Step8Idx (TableName, IndexName, NonUnique)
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

        -- AXIS 1 — removed-from-product: indexes OWNED by this product but no longer in the
        -- definition. Gated by p_DropIndexesRemovedFromProduct (env/product) + per-table tightening.
        -- IMPORTANT: Only consider indexes on tables that ARE in the current definition (_SchemaSmith_Tables)
        -- so an index on a table not in the current JSON is never dropped.
        -- Reads _SchemaSmith_Step8Idx (single LEFT JOIN): existence == ei.IndexName IS NOT NULL,
        -- IsUnique == (ei.NonUnique = 0) -- collapses the original STATISTICS s + s2 references.
        IF p_DropIndexesRemovedFromProduct = 1 THEN
            INSERT INTO _SchemaSmith_IndexesToDrop (TableName, IndexName, IsUnique)
            SELECT
                ei.TableName AS TableName,
                ei.IndexName AS IndexName,
                COALESCE(ei.NonUnique = 0, 0) AS IsUnique
            FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_Step8Idx ei
                ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
            -- Join with _SchemaSmith_Tables to only consider indexes on tables in the current definition
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            LEFT JOIN _SchemaSmith_Indexes i
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(i.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
                AND CONVERT(SchemaSmith_StripBacktickWrapping(i.IndexName) USING utf8mb4) = CONVERT(ei.IndexName USING utf8mb4)
            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
              -- Per-table tightening (the env/product gate is the enclosing IF)
              AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
              -- Never drop PRIMARY KEY
              AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != _utf8mb4'PRIMARY' COLLATE utf8mb4_unicode_ci
              -- Not in current definition (LEFT JOIN produces NULL when not found)
              AND i.IndexName IS NULL
              -- Not a renamed index
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_IndexRenames r
                  WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
              )
              -- Verify index actually exists
              AND ei.IndexName IS NOT NULL;

            -- The same product but for the spelling of its name: it may be another product's index, so it is kept and named.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Kept index ', ei.TableName, '.', ei.IndexName, ': it is recorded for product [', po.ProductName, '], not [', p_ProductName,
                                           '], so leaving this package does not drop it. If it is this product''s, drop it by hand.')
            FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_Step8Idx ei
                ON CHAR_LENGTH(po.ObjectName) = CHAR_LENGTH(ei.TableName) + 1 + CHAR_LENGTH(ei.IndexName)
                AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
              AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
              AND COALESCE(t.DropIndexesRemovedFromProduct, 1) = 1
              AND UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != _utf8mb4'PRIMARY' COLLATE utf8mb4_unicode_ci
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.TableKey = SchemaSmith_IdentifierKey(ei.TableName) AND i.IndexKey = SchemaSmith_NameKeyCI(ei.IndexName))
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FullTextIndexes ft WHERE ft.TableKey = SchemaSmith_IdentifierKey(ei.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(ei.IndexName))
              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_IndexRenames r WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                                 AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName));
        END IF;

        -- AXIS 2 — out-of-band: an index present in the catalog on a current-quench table that is
        -- NOT in the definition AND NOT owned by this product (e.g. hand-created via DDL). Gated by
        -- p_DropUnknownIndexes. Crash-safe: reads the Step8Idx snapshot + temp/real tables only —
        -- never INFORMATION_SCHEMA in this set-based DML (#337). INSERT IGNORE dedupes against any
        -- removed-from-product row already queued (shared PK on _SchemaSmith_IndexesToDrop).
        IF p_DropUnknownIndexes = 1 THEN
            INSERT IGNORE INTO _SchemaSmith_IndexesToDrop (TableName, IndexName, IsUnique)
            SELECT CONVERT(ei.TableName USING utf8mb4), CONVERT(ei.IndexName USING utf8mb4), COALESCE(ei.NonUnique = 0, 0)
            FROM _SchemaSmith_Step8Idx ei
            INNER JOIN _SchemaSmith_Tables t
                ON SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
            WHERE UPPER(ei.IndexName COLLATE utf8mb4_unicode_ci) != _utf8mb4'PRIMARY' COLLATE utf8mb4_unicode_ci
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_Indexes i
                  WHERE SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(i.TableName)) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(i.IndexName)) = SchemaSmith_NameKeyCI(ei.IndexName)
              )
              AND NOT EXISTS (
                  SELECT 1 FROM SchemaSmith_ProductOwnership po
                  WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
                    AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                    AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
                    AND SchemaSmith_OwnedNameMatches(po.ObjectName, ei.TableName, ei.IndexName) = 1
              )
              AND NOT EXISTS (
                  SELECT 1 FROM _SchemaSmith_IndexRenames r
                  WHERE SchemaSmith_IdentifierKey(r.TableName) = SchemaSmith_IdentifierKey(ei.TableName)
                    AND SchemaSmith_NameKeyCI(r.OldIndexName) = SchemaSmith_NameKeyCI(ei.IndexName)
              );
        END IF;

        -- A declared FULLTEXT index is part of the definition too: it is parsed into _SchemaSmith_FullTextIndexes, not
        -- _SchemaSmith_Indexes, and both axes above read only the latter, so it was dropped as removed or unknown (#530).
        DELETE d FROM _SchemaSmith_IndexesToDrop d
          JOIN _SchemaSmith_FullTextIndexes ft
            ON ft.TableKey = SchemaSmith_IdentifierKey(d.TableName) AND ft.IndexKey = SchemaSmith_NameKeyCI(d.IndexName);

        IF p_WhatIf = 1 THEN
            DELETE d FROM _SchemaSmith_IndexesToDrop d
             WHERE EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                      WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'index' AND a.ActionType = 'wouldDrop'
                        AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(d.TableName, '.', d.IndexName) USING utf8mb4) COLLATE utf8mb4_bin);
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop indexes not declared for this deploy');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`')
            FROM _SchemaSmith_IndexesToDrop;

            -- #363: WhatIf twin of the ELSE-branch 'index'/'dropped' audit; same source + AuditName form.
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'index', CONCAT(TableName, '.', IndexName), 'wouldDrop'
            FROM _SchemaSmith_IndexesToDrop;
        ELSE
            -- No foreign key is dropped to make way: an index a key still needs -- on its own table, or a unique index
            -- another table's key references -- raises 1553 below and is kept. A key the package drops goes in
            -- ForeignKeyQuench, and the next deploy drops the index.
            -- Now drop the unknown indexes
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Drop indexes not declared for this deploy');

            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropIdxStmts;
            CREATE TEMPORARY TABLE _SchemaSmith_DropIdxStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, LogMsg TEXT, Stmt TEXT, AuditName TEXT,
                                                          TableName VARCHAR(128) COLLATE utf8mb4_bin, AlterStmt TEXT, OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF')
                ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            INSERT INTO _SchemaSmith_DropIdxStmts (LogMsg, Stmt, AuditName, TableName, AlterStmt)
            SELECT
                CONCAT('  Drop index not declared for this deploy: ', TableName, '.', IndexName),
                CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '` ON `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '`'),
                CONCAT(TableName, '.', IndexName), TableName,
                CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` DROP INDEX `', SchemaSmith_EscapeBackticks(IndexName), '`')
            FROM _SchemaSmith_IndexesToDrop;
            UPDATE _SchemaSmith_DropIdxStmts s
              JOIN _SchemaSmith_Tables t ON t.TableKey = SchemaSmith_IdentifierKey(s.TableName)
               SET s.OnlineMode = t.OnlineMode;

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropIdxStmts) INTO @ss_id;
            WHILE @ss_id IS NOT NULL DO
                SELECT LogMsg, Stmt, AuditName, TableName, AlterStmt, OnlineMode INTO @ss_log, @exec_sql, @ss_auditname, @ss_tbl, @ss_online_sql_alter, @ss_online_mode
                  FROM _SchemaSmith_DropIdxStmts WHERE RowId = @ss_id;
                -- Said once the drop happened: an index the engine keeps for a foreign key gets only its Kept line.
                PREPARE stmt FROM @exec_sql;
                -- An index a foreign key on the table still needs cannot be dropped (1553): MySQL creates one for any
                -- key with no declared index. It is kept, with its ownership; once the key goes, a later deploy drops it.
                SET @ss_fk_needs_index := 0;
                SET @ss_online_form := NULL;
                BEGIN
                    DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                    -- The only index keying an AUTO_INCREMENT column cannot be dropped either (1075).
                    DECLARE CONTINUE HANDLER FOR 1075 SET @ss_fk_needs_index := 2;
                    IF @ss_online_mode = 'OFF' THEN
                        EXECUTE stmt;
                    ELSE
                        CALL SchemaSmith_ExecuteOnline(@ss_online_sql_alter, @ss_online_mode, 0, 0, p_DatabaseName, @ss_tbl, @ss_online_form);
                    END IF;
                END;
                IF @ss_fk_needs_index > 0 THEN
                    -- A kept index the product owns is a declared removal the deploy did not apply: a warning, as on the other
                    -- engines. One it does not own (the index the engine made for a foreign key) is information.
                    SELECT (SELECT COUNT(*) FROM SchemaSmith_ProductOwnership po
                                            WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                                              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                              AND po.ObjectType COLLATE utf8mb4_unicode_ci = 'INDEX' COLLATE utf8mb4_unicode_ci
                                              AND SchemaSmith_OwnedNameMatches(po.ObjectName, @ss_tbl, SUBSTRING(@ss_auditname, CHAR_LENGTH(@ss_tbl) + 2)) = 1) INTO @ss_kept_owned;
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT(IF(@ss_kept_owned > 0, '  WARNING: Kept index ', '  Kept index '), @ss_auditname,
                                                    IF(@ss_fk_needs_index = 2, ': the AUTO_INCREMENT column needs it', ': a foreign key needs it')));
                    DELETE FROM _SchemaSmith_IndexesToDrop
                     WHERE CONCAT(TableName, '.', IndexName) = CONVERT(@ss_auditname USING utf8mb4) COLLATE utf8mb4_bin;
                ELSE
                    -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @ss_log);
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (CONNECTION_ID(), 'index', @ss_auditname, 'dropped', @ss_online_form);
                END IF;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_DropIdxStmts WHERE RowId > @ss_id) INTO @ss_id;
            END WHILE;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DropIdxStmts;

            -- Remove dropped indexes from ProductOwnership
            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_IndexesToDrop itd
                ON SchemaSmith_OwnedNameMatches(po.ObjectName, itd.TableName, itd.IndexName) = 1
            WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci;
        END IF;

        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IndexesToDrop;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Step8Idx;
    END IF;

    -- =======================
    -- STEP 9: ADD DECLARED APPLICATION-TIME PERIODS TO EXISTING TABLES
    -- =======================
    -- MariaDB `ALTER TABLE ... ADD PERIOD FOR <name>(start, end)`. A new table gets its periods inside
    -- the CREATE (MissingTableAndColumnQuench); this is the existing-table half.
    --
    -- WHY LAST: a period can only be declared once its columns exist, and by this point every column
    -- pass in this procedure has run. The ordering rule is satisfied by placement rather than by a
    -- check that could drift out of step with it.
    --
    -- GATED ON 11.4, NOT 10.4.3, and the difference is the whole reason this is careful. Deciding
    -- whether to ADD requires knowing whether the period is already present, and
    -- INFORMATION_SCHEMA.PERIODS -- the only catalog that can answer -- does not arrive until 11.4.
    -- Below that SchemaSmith_TablePeriodsJson returns '[]' because it genuinely cannot see, and acting
    -- on that would emit ADD PERIOD on every deploy for a period that already exists and fail the run.
    -- So below 11.4 an existing table is left alone and the reason is logged, rather than guessed at.
    --
    -- MySQL never reaches this: it has no periods, so _SchemaSmith_Periods is always empty there.
    -- Enters when there is period work of EITHER kind. The declared-periods test alone was not enough:
    -- removing a table's only period leaves _SchemaSmith_Periods empty for it, and MariaDB permits at
    -- most one period per table, so gating solely on "something is declared" made the drop unreachable
    -- in exactly the case it exists for.
    -- Counted in TWO statements, not one OR-ed EXISTS. MySQL and MariaDB refuse to reference the same
    -- TEMPORARY table twice in a single statement -- "Can't reopen table" (1137) -- and both arms need
    -- _SchemaSmith_Tables. Folding them into one expression cost 37 tests across the suite.
    SELECT (SELECT COUNT(*) FROM _SchemaSmith_Periods pd
                       INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName
                       WHERE COALESCE(t.NewTable, 0) = 0) INTO @ss_pd_work;
    SET @ss_pd_work = COALESCE(@ss_pd_work, 0) + (SELECT COUNT(*) FROM _SchemaSmith_Tables t
                       WHERE COALESCE(t.NewTable, 0) = 0
                         AND COALESCE(t.DropPeriodsRemovedFromProduct, @ss_drop_periods_removed, 0) = 1);

    -- Enters when there is period work of EITHER kind. The declared-periods test alone was not enough:
    -- removing a table's only period leaves _SchemaSmith_Periods empty for it, and MariaDB permits at
    -- most one period per table, so gating solely on "something is declared" made the drop unreachable
    -- in exactly the case it exists for.
    IF COALESCE(@ss_pd_work, 0) > 0 THEN

        IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1104 THEN

            -- ---- DROP a period the package no longer declares -------------------------------------
            -- Off unless asked for. Extraction OMITS the Periods key when a table has none, so a package
            -- authored before periods existed -- or extracted from 10.4.3-11.3, where the catalog cannot
            -- report them -- reads as "no periods declared" while the table plainly has one. Dropping on
            -- that absence would remove a declaration the package never had the chance to make, which is
            -- why this is one of the two Drop...RemovedFromProduct flags that default to FALSE --
            -- DropEventsRemovedFromProduct is the other, for the same reason a package may predate
            -- the feature, and DropUnknownIndexes defaults off as well.
            --
            -- Ordered before the ADD below so a period whose COLUMNS changed is replaced in a single
            -- deploy -- drop then add -- rather than the add colliding with the period already there.
            --
            -- Not data-destructive, and that is verified rather than assumed: on 11.4.12 DROP PERIOD FOR
            -- leaves every column in place and takes only the period and its backing check constraint.
            -- What is lost is the temporal semantics, not rows and not columns.
            IF EXISTS (SELECT 1 FROM _SchemaSmith_Tables t2
                       WHERE COALESCE(t2.NewTable, 0) = 0
                         -- Table tier wins over the environment tier, nearest declaration first --
                         -- the same shape as every other drop flag. Neither set means off.
                         AND COALESCE(t2.DropPeriodsRemovedFromProduct, @ss_drop_periods_removed, 0) = 1) THEN
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PeriodsToDrop;
                CREATE TEMPORARY TABLE _SchemaSmith_PeriodsToDrop (
                    RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
                    TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
                    PeriodName VARCHAR(128) NOT NULL
                ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

                -- Only tables the package contains. There is deliberately NO "and the package already
                -- declares a period" guard: MariaDB permits at most ONE application-time period per
                -- table (error 4154), so such a guard would make the drop impossible to ever fire --
                -- removing the only period leaves nothing to satisfy it. The FLAG is the safety here,
                -- not a shape test: it is off by default, so a package that predates periods is
                -- untouched, and turning it on is the operator saying the package is authoritative.
                -- DYNAMIC, and not for style: JSON_TABLE is MySQL 8.0.4+ / MariaDB 10.6+, and a stored
                -- procedure that so much as MENTIONS it fails to CREATE below those versions -- MySQL 5.7
                -- and MariaDB 10.2 are both supported floors, and both took the whole kindle down with a
                -- parser error before this was deferred. The runtime 11.4 gate above never gets a chance:
                -- parsing happens at CREATE. Every other JSON_TABLE in this codebase was already replaced
                -- with a version-agnostic aggregation for exactly this reason (see BootstrapTableQuench
                -- and ParseTableJson); this one is gated to 11.4 anyway, so deferring the parse to EXECUTE
                -- is enough and keeps the set-based shape.
                SET @ss_pdd_sql = CONCAT(
                    'INSERT INTO _SchemaSmith_PeriodsToDrop (TableName, PeriodName) ',
                    'SELECT t.TableName, ',
                    '       SchemaSmith_SafeBacktickWrap(JSON_UNQUOTE(JSON_EXTRACT(live.PeriodJson, ''$.Name''))) ',
                    'FROM _SchemaSmith_Tables t ',
                    'JOIN JSON_TABLE( ',
                    '        SchemaSmith_TablePeriodsJson(', QUOTE(p_DatabaseName), ', ',
                    '            SchemaSmith_StripBacktickWrapping(t.TableName)), ',
                    '        ''$[*]'' COLUMNS (PeriodJson JSON PATH ''$'')) live ',
                    'WHERE COALESCE(t.NewTable, 0) = 0 ',
                    '  AND COALESCE(t.DropPeriodsRemovedFromProduct, @ss_drop_periods_removed, 0) = 1 ',
                    '  AND NOT EXISTS ( ',
                    '      SELECT 1 FROM _SchemaSmith_Periods d ',
                    '      WHERE d.TableName = t.TableName ',
                    '        AND CAST(SchemaSmith_StripBacktickWrapping(d.PeriodName) AS BINARY) ',
                    '          = CAST(JSON_UNQUOTE(JSON_EXTRACT(live.PeriodJson, ''$.Name'')) AS BINARY))');
                PREPARE ss_pdd_stmt FROM @ss_pdd_sql;
                EXECUTE ss_pdd_stmt;
                DEALLOCATE PREPARE ss_pdd_stmt;

                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_PeriodsToDrop) INTO @ss_pdd_id;
                WHILE @ss_pdd_id IS NOT NULL DO
                    SELECT TableName, PeriodName INTO @ss_pdd_table, @ss_pdd_name
                      FROM _SchemaSmith_PeriodsToDrop WHERE RowId = @ss_pdd_id;

                    -- A protected environment drops nothing by absence, whatever a table declares: the period is
                    -- recorded as one PreventDrop kept, as a column or table is.
                    IF p_CaptureWouldDrop = 1 THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('  Kept application-time period removed from product (PreventDrop): ',
                                SchemaSmith_StripBacktickWrapping(@ss_pdd_table), '.',
                                SchemaSmith_StripBacktickWrapping(@ss_pdd_name)));
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'period',
                                CONCAT(SchemaSmith_StripBacktickWrapping(@ss_pdd_table), '.',
                                       SchemaSmith_StripBacktickWrapping(@ss_pdd_name)), 'dropSuppressed');
                    ELSE
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Dropping application-time period removed from product: ',
                            SchemaSmith_StripBacktickWrapping(@ss_pdd_table), '.',
                            SchemaSmith_StripBacktickWrapping(@ss_pdd_name)));

                    IF p_WhatIf = 0 THEN
                        -- DROP PERIOD FOR, not the DROP PERIOD the engine's own 4158 message suggests --
                        -- that shorthand does not parse.
                        SET @ss_pdd_stmt = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.', @ss_pdd_table,
                                                  ' DROP PERIOD FOR ', @ss_pdd_name);
                        PREPARE ss_pdd_exec FROM @ss_pdd_stmt;
                        EXECUTE ss_pdd_exec;
                        DEALLOCATE PREPARE ss_pdd_exec;

                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'period',
                                CONCAT(SchemaSmith_StripBacktickWrapping(@ss_pdd_table), '.',
                                       SchemaSmith_StripBacktickWrapping(@ss_pdd_name)), 'dropped');
                    ELSE
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'period',
                                CONCAT(SchemaSmith_StripBacktickWrapping(@ss_pdd_table), '.',
                                       SchemaSmith_StripBacktickWrapping(@ss_pdd_name)), 'wouldDrop');
                    END IF;
                    END IF;

                    SELECT (SELECT MIN(RowId) FROM _SchemaSmith_PeriodsToDrop WHERE RowId > @ss_pdd_id) INTO @ss_pdd_id;
                END WHILE;

                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_PeriodsToDrop;
            END IF;

            SET @ss_pd_done = 0;
            SELECT (SELECT MIN(pd.RowId) FROM _SchemaSmith_Periods pd
                              INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName
                              WHERE COALESCE(t.NewTable, 0) = 0) INTO @ss_pd_id;
            WHILE @ss_pd_id IS NOT NULL DO
                SELECT pd.TableName, pd.PeriodName, pd.StartColumn, pd.EndColumn
                  INTO @ss_pd_table, @ss_pd_name, @ss_pd_start, @ss_pd_end
                  FROM _SchemaSmith_Periods pd WHERE pd.RowId = @ss_pd_id;

                -- Present already? Compared against the live catalog through the same reader extraction
                -- uses, so the two can never disagree about what "already there" means.
                IF JSON_SEARCH(SchemaSmith_TablePeriodsJson(p_DatabaseName,
                                   SchemaSmith_StripBacktickWrapping(@ss_pd_table)),
                               'one', SchemaSmith_StripBacktickWrapping(@ss_pd_name),
                               NULL, '$[*].Name') IS NULL THEN
                    SET @ss_pd_sql = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.', @ss_pd_table,
                                            ' ADD PERIOD FOR ', @ss_pd_name,
                                            '(', @ss_pd_start, ', ', @ss_pd_end, ')');
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Adding application-time period: ',
                            SchemaSmith_StripBacktickWrapping(@ss_pd_table), '.',
                            SchemaSmith_StripBacktickWrapping(@ss_pd_name)));

                    IF p_WhatIf = 0 THEN
                        SET @ss_pd_stmt = @ss_pd_sql;
                        PREPARE ss_pd_exec FROM @ss_pd_stmt;
                        EXECUTE ss_pd_exec;
                        DEALLOCATE PREPARE ss_pd_exec;

                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'period',
                                CONCAT(SchemaSmith_StripBacktickWrapping(@ss_pd_table), '.',
                                       SchemaSmith_StripBacktickWrapping(@ss_pd_name)), 'created');
                    ELSE
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'period',
                                CONCAT(SchemaSmith_StripBacktickWrapping(@ss_pd_table), '.',
                                       SchemaSmith_StripBacktickWrapping(@ss_pd_name)), 'wouldCreate');
                    END IF;
                END IF;

                SELECT (SELECT MIN(pd.RowId) FROM _SchemaSmith_Periods pd
                                  INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName
                                  WHERE COALESCE(t.NewTable, 0) = 0 AND pd.RowId > @ss_pd_id) INTO @ss_pd_id;
            END WHILE;
        ELSE
            -- Not a degrade row: nothing was suppressed and nothing was lost. The period may well
            -- already be correct; this server simply cannot be asked, so convergence is declined rather
            -- than attempted blind.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Application-time period on an existing table not reconciled '
                   '(needs MariaDB 11.4 to read the current state): ',
                   SchemaSmith_StripBacktickWrapping(pd.TableName), '.',
                   SchemaSmith_StripBacktickWrapping(pd.PeriodName))
            FROM _SchemaSmith_Periods pd
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName
            WHERE COALESCE(t.NewTable, 0) = 0;
        END IF;
    END IF;

    -- A caller that did not say leaves the removed foreign keys to the foreign-key step, which is told.
    IF COALESCE(@ss_drop_foreign_keys_removed, 0) = 1 THEN
        CALL SchemaSmith_DropRemovedForeignKeys(p_ProductName, p_DatabaseName, p_WhatIf);
    END IF;
END//

DELIMITER ;
