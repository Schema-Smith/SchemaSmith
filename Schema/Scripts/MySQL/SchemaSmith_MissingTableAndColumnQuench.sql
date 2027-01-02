-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_MissingTableAndColumnQuench//

CREATE PROCEDURE SchemaSmith_MissingTableAndColumnQuench(
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- This procedure creates missing tables and adds missing columns.
    -- It reads from the _SchemaSmith_Tables and _SchemaSmith_Columns temp tables
    -- which are populated by the JSON parsing in SchemaSmith_ParseTableJson.
    --
    -- Column ordering:
    --   - Non-generated columns are ordered by OrdinalPosition
    --   - Generated columns are added after non-generated columns, ordered by
    --     DependencyLevel (to handle dependencies between generated columns)
    --     then by OrdinalPosition

    DECLARE v_Done INT DEFAULT FALSE;
    DECLARE v_Sql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_StatusTableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_StatusVariant VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_CompressionClause TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_CreateErrNo INT DEFAULT 0;
    DECLARE v_NoPunchHole TINYINT DEFAULT 0;
    -- Catalog reads go through the keyed snapshots in SchemaSmith_CatalogSnapshot; the one direct read (ROUTINES)
    -- uses the same case-insensitive schema prefilter followed by the exact key compare.
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);

    -- Cursor for CREATE TABLE statements (non-generated columns only, ordered by OrdinalPosition).
    -- Still cursor-driven in create_tables_loop below: each new table is a distinct standalone
    -- CREATE TABLE statement (not an ALTER clause), so there is nothing to fold into a single
    -- multi-clause statement, and MySQL PREPARE only accepts one statement at a time.
    DECLARE cur_NewTables CURSOR FOR
        SELECT
            t.TableName,
            t.VariantName,
            CONCAT(
                'CREATE TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' (',
                GROUP_CONCAT(c.ColumnScript ORDER BY c.OrdinalPosition SEPARATOR ', '),
                COALESCE(t.AutoIncrementKeyClause, ''),
                COALESCE(
                    (SELECT CONCAT(', PRIMARY KEY (', i.EmitColumns, ')')
                     FROM _SchemaSmith_Indexes i
                     WHERE i.TableName = t.TableName AND i.IsPrimaryKey = 1),
                    ''
                ),
                -- Application-time periods (MariaDB 10.4.3+). Inside the CREATE rather than a follow-up
                -- ALTER because a period's columns must already exist when it is declared, and here they
                -- provably do. Suppressed below the threshold so the table still deploys -- the same
                -- degrade shape as a column SRID -- rather than failing the whole CREATE on a clause the
                -- engine cannot parse. MySQL never has rows here.
                COALESCE(
                    (SELECT GROUP_CONCAT(CONCAT(', PERIOD FOR ', pd.PeriodName, '(', pd.StartColumn, ', ', pd.EndColumn, ')')
                                         ORDER BY pd.PeriodName SEPARATOR '')
                     FROM _SchemaSmith_Periods pd
                     WHERE pd.TableName = t.TableName
                       AND SchemaSmith_SupportsApplicationTimePeriods() = 1),
                    ''
                ),
                -- Declared system-time period columns (MariaDB): their period, in the CREATE with the columns.
                COALESCE(
                    (SELECT CONCAT(', PERIOD FOR SYSTEM_TIME(', sp.StartColumn, ', ', sp.EndColumn, ')')
                     FROM _SchemaSmith_SystemPeriods sp
                     WHERE sp.TableName = t.TableName AND t.IsSystemVersioned = 1),
                    ''
                ),
                ') ENGINE=', COALESCE(t.Engine, 'InnoDB'),
                -- DEFAULT CHARACTER SET / COLLATE -- the table's declared collation, which this option list omitted
                -- entirely while carrying ENGINE, ROW_FORMAT, the CREATE_OPTIONS four, encryption, AUTO_INCREMENT,
                -- COMMENT, TABLESPACE and DATA DIRECTORY. Without it a table declaring utf8mb3_general_ci was created
                -- at the SERVER default, so every string column relying on the table default got the wrong collation --
                -- silently, and collation decides case sensitivity and sort order, hence comparison and uniqueness.
                -- Found by deploying Demos/{MySQL,MariaDB}/Sakila, which nothing had ever done.
                -- The charset is DERIVED from the collation's prefix rather than read from a separate column: that is
                -- the form the table-collation change pass in ModifiedTableQuench already uses, the table-level
                -- CharacterSet is not parsed into _SchemaSmith_Tables at all, and deriving it guarantees the two agree.
                CASE WHEN t.Collation IS NOT NULL AND t.Collation != ''
                     THEN CONCAT(' DEFAULT CHARACTER SET ', SUBSTRING_INDEX(t.Collation, '_', 1), ' COLLATE ', t.Collation)
                     -- A table that names only its character set gets that set's default collation, as in plain DDL.
                     WHEN t.CharacterSet IS NOT NULL
                     THEN CONCAT(' DEFAULT CHARACTER SET ', t.CharacterSet)
                     ELSE '' END,
                CASE WHEN t.RowFormat IS NOT NULL AND t.RowFormat != ''
                     THEN CONCAT(' ROW_FORMAT=', t.RowFormat)
                     ELSE '' END,
                -- The CREATE_OPTIONS four. Engine-gated in SQL as well as by the domain's Platforms scoping,
                -- because a hand-authored package can still name a property its schema does not declare, and
                -- each of these is a hard syntax error on the other engine. Option names sit inside string
                -- literals, so nothing here resolves at CREATE PROCEDURE time.
                CASE WHEN t.Compression IS NOT NULL AND t.Compression != '' AND VERSION() NOT LIKE '%MariaDB%'
                     THEN CONCAT(' COMPRESSION=''', t.Compression, '''')
                     ELSE '' END,
                CASE WHEN t.KeyBlockSize IS NOT NULL
                     THEN CONCAT(' KEY_BLOCK_SIZE=', t.KeyBlockSize)
                     ELSE '' END,
                CASE WHEN t.PageCompressed = 1 AND VERSION() LIKE '%MariaDB%'
                     THEN ' PAGE_COMPRESSED=1'
                     ELSE '' END,
                CASE WHEN t.PageCompressed = 1 AND t.PageCompressionLevel IS NOT NULL AND VERSION() LIKE '%MariaDB%'
                     THEN CONCAT(' PAGE_COMPRESSION_LEVEL=', t.PageCompressionLevel)
                     ELSE '' END,
                -- At-rest encryption (F2a), same engine-gated shape as the compression pair above:
                -- MySQL's ENCRYPTION='Y'|'N' string vs MariaDB's ENCRYPTED=YES bool (+ ENCRYPTION_KEY_ID).
                CASE WHEN t.Encryption IS NOT NULL AND t.Encryption != '' AND VERSION() NOT LIKE '%MariaDB%'
                     THEN CONCAT(' ENCRYPTION=''', t.Encryption, '''')
                     ELSE '' END,
                CASE WHEN t.Encrypted = 1 AND VERSION() LIKE '%MariaDB%'
                     THEN ' ENCRYPTED=YES'
                     ELSE '' END,
                CASE WHEN t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL AND VERSION() LIKE '%MariaDB%'
                     THEN CONCAT(' ENCRYPTION_KEY_ID=', t.EncryptionKeyId)
                     ELSE '' END,
                CASE WHEN t.AutoIncrementValue IS NOT NULL
                     THEN CONCAT(' AUTO_INCREMENT=', t.AutoIncrementValue)
                     ELSE '' END,
                -- Escaping matches the established _SchemaSmith_FullTextIndexes.Comment form (double
                -- the embedded single quotes) -- see SchemaSmith_IndexOnlyQuench.sql.
                CASE WHEN t.Comment IS NOT NULL AND t.Comment != ''
                     THEN CONCAT(' COMMENT=', QUOTE(t.Comment), '')
                     ELSE '' END,
                -- General tablespace placement (F2b), MySQL only -- like the CREATE_OPTIONS four above,
                -- engine-gated in SQL as well as by the domain's Platforms scoping, because a
                -- hand-authored package can still name this on a MariaDB target and MariaDB has no general
                -- tablespaces at all. UNQUOTED (`TABLESPACE name`, not `TABLESPACE='name'`) -- MySQL's own
                -- grammar for this clause, unlike the KEY=VALUE CREATE_OPTIONS above. Applied only here, on
                -- CREATE: an existing table whose declared value disagrees with what is deployed is
                -- refused by ModifiedTableQuench (STEP -0.4), never converged -- a move is a full data-file
                -- relocation, the same posture partitioning and system versioning's DROP direction take.
                CASE WHEN t.Tablespace IS NOT NULL AND t.Tablespace != '' AND VERSION() NOT LIKE '%MariaDB%'
                     THEN CONCAT(' TABLESPACE ', t.Tablespace)
                     ELSE '' END,
                -- InnoDB DATA DIRECTORY placement (F2c), BOTH engines -- unlike Tablespace above, no
                -- VERSION() guard: both MySQL and MariaDB support this clause. Applied only here, on
                -- CREATE: an existing table whose declared value disagrees with what is deployed is
                -- refused by ModifiedTableQuench, never converged -- a move is a full data-file relocation,
                -- the same posture Tablespace above takes. MySQL requires the directory to already be
                -- listed in the server's innodb_directories or CREATE fails with its own ERROR 3121 -- that
                -- is user server configuration, like a missing filegroup, not something to gate here.
                CASE WHEN t.DataDirectory IS NOT NULL AND t.DataDirectory != ''
                     THEN CONCAT(' DATA DIRECTORY=', QUOTE(t.DataDirectory), '')
                     ELSE '' END,
                -- System versioning (MariaDB WITH SYSTEM VERSIONING, F1S1). A table option, so it comes before
                -- PARTITION BY: MariaDB refuses it after (1064), so a versioned partitioned table could not be created.
                -- Gated on SchemaSmith_SupportsSystemVersioning() (MariaDB 10.3+; MySQL never): below the floor the
                -- clause is suppressed so the table deploys as an ordinary one, and the degrade guard below reports it.
                CASE WHEN t.IsSystemVersioned = 1 AND SchemaSmith_SupportsSystemVersioning() = 1
                     THEN ' WITH SYSTEM VERSIONING' ELSE '' END,
                -- Partitioning (#partitioning, K3). LAST in the statement, which is where MySQL's own
                -- CREATE TABLE grammar puts it -- after every table option.
                --
                -- Inside the CREATE, never as a follow-up ALTER: ALTER TABLE ... PARTITION BY rewrites
                -- every row, so it is emitted only here, where the table is empty by construction. On an
                -- already-deployed table a mismatch is REFUSED in ModifiedTableQuench instead.
                --
                -- RANGE and LIST name each partition with its boundary and the ORDER matters (RANGE
                -- boundaries must ascend, and the engine rejects a definition where they do not), so the
                -- list is aggregated by Ordinal. HASH and KEY carry a count instead and no list at all.
                CASE WHEN t.PartitionMethod IS NULL THEN ''
                     -- SYSTEM_TIME (MariaDB) the server cannot create is left out; the degrade guard below reports it.
                     WHEN t.PartitionMethod = 'SYSTEM_TIME'
                          AND SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0 THEN ''
                     ELSE CONCAT(' PARTITION BY ', t.PartitionMethod,
                                 -- SYSTEM_TIME has no expression: it partitions the history by INTERVAL or LIMIT, AUTO from 10.9.1.
                                 IF(t.PartitionMethod = 'SYSTEM_TIME',
                                    CONCAT(COALESCE(CONCAT(' INTERVAL ', t.SystemTimeInterval,
                                                           IF(t.SystemTimeStarts IS NULL, '', CONCAT(' STARTS ', QUOTE(t.SystemTimeStarts)))), ''),
                                           COALESCE(CONCAT(' LIMIT ', t.SystemTimeLimit), ''),
                                           IF(t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 1, ' AUTO', '')),
                                    CONCAT(CASE WHEN t.PartitionMethod IN ('KEY', 'LINEAR KEY') AND t.PartitionKeyAlgorithm IS NOT NULL
                                                THEN CONCAT(' ALGORITHM=', t.PartitionKeyAlgorithm) ELSE '' END,
                                           -- KEY () is a valid empty list (the primary key); NULL would empty the whole statement.
                                           ' (', COALESCE(t.PartitionExpression, ''), ')',
                                           -- RANGE and LIST only; the engine names each subpartition <partition>sp<n>.
                                           CASE WHEN t.SubpartitionMethod IS NOT NULL
                                                THEN CONCAT(' SUBPARTITION BY ', t.SubpartitionMethod, ' (', COALESCE(t.SubpartitionExpression, ''), ')',
                                                            CASE WHEN t.SubpartitionCount IS NOT NULL THEN CONCAT(' SUBPARTITIONS ', t.SubpartitionCount) ELSE '' END)
                                                ELSE '' END)),
                                 -- The named list, in declared order: RANGE and LIST with their boundaries, SYSTEM_TIME as HISTORY or
                                 -- CURRENT, HASH and KEY by name alone. ONE read of _SchemaSmith_Partitions in this statement: MySQL
                                 -- cannot reopen a temporary table (1137). A table that names none takes a count instead.
                                 COALESCE((SELECT CONCAT(' (', GROUP_CONCAT(CONCAT('PARTITION ', pt.PartitionName,
                                                                  CASE WHEN t.PartitionMethod LIKE 'LIST%'
                                                                       THEN CONCAT(' VALUES IN (', pt.PartitionValues, ')')
                                                                       WHEN t.PartitionMethod LIKE 'RANGE%'
                                                                       THEN CONCAT(' VALUES LESS THAN (', pt.PartitionValues, ')')
                                                                       WHEN t.PartitionMethod = 'SYSTEM_TIME'
                                                                       THEN IF(UPPER(TRIM(COALESCE(pt.PartitionValues, ''))) = 'CURRENT', ' CURRENT', ' HISTORY')
                                                                       ELSE '' END,
                                                                  CASE WHEN pt.PartitionComment IS NOT NULL
                                                                       THEN CONCAT(' COMMENT = ', QUOTE(pt.PartitionComment)) ELSE '' END)
                                                           ORDER BY pt.Ordinal SEPARATOR ', '), ')')
                                             FROM _SchemaSmith_Partitions pt
                                            WHERE pt.TableName = t.TableName),
                                          CASE WHEN t.PartitionMethod LIKE 'RANGE%' OR t.PartitionMethod LIKE 'LIST%' THEN ' ()'
                                               WHEN t.PartitionCount IS NOT NULL THEN CONCAT(' PARTITIONS ', t.PartitionCount)
                                               ELSE '' END))
                END
            ) AS CreateTableStatement,
            CASE WHEN t.Compression IS NOT NULL AND t.Compression != '' AND VERSION() NOT LIKE '%MariaDB%'
                 THEN CONCAT(' COMPRESSION=''', t.Compression, '''')
                 ELSE '' END AS CompressionClause
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_Columns c ON c.TableName = t.TableName
        WHERE t.NewTable = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
        GROUP BY t.TableName, t.VariantName, t.Engine, t.RowFormat, t.Compression, t.KeyBlockSize,
                 t.PageCompressed, t.PageCompressionLevel, t.Encryption, t.Encrypted, t.EncryptionKeyId,
                 t.AutoIncrementValue, t.Comment, t.Tablespace, t.DataDirectory,
                 t.PartitionMethod, t.PartitionExpression, t.PartitionCount,
                 t.PartitionKeyAlgorithm, t.SubpartitionMethod, t.SubpartitionExpression, t.SubpartitionCount,
                 t.SystemTimeInterval, t.SystemTimeStarts, t.SystemTimeLimit, t.SystemTimeAuto, t.HasPartitionList;

    DECLARE CONTINUE HANDLER FOR NOT FOUND SET v_Done = TRUE;

    SET SESSION group_concat_max_len = 1000000;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'BEGIN MissingTableAndColumnQuench');

    -- Declarations no degrade can rescue are refused before anything is created.
    CALL SchemaSmith_RefuseRenameCircles();
    CALL SchemaSmith_RefuseUnsupportedIndexes();
    CALL SchemaSmith_DegradeVectorIndexes();
    CALL SchemaSmith_DegradeUnsupportedColumnFeatures();

    -- IDEMPOTENCY REFRESH -- this proc is re-CALLed on retryable contention, and it must survive that.
    --
    -- The NewTable / NewColumn flags are computed by ParseTableJson, which is a SEPARATE, EARLIER command.
    -- So on a retry they still describe the catalog as it was BEFORE the failed attempt ran, and anything
    -- that attempt already created is still flagged new -- the create loop replays it and the deploy dies
    -- with "Table 'X' already exists". A transient blip the retry exists to absorb became a failed deploy.
    -- Reproduced on MariaDB 11.8 with the 5-database fleet in Demos/Learn/course7-module-01: four tables
    -- created, contention in the add-columns pass, retry, dead on the first CREATE.
    --
    -- Re-deriving both flags here is what makes ExecuteNonQueryHandlingMessages' documented contract true
    -- ("the convergence procs recompute desired-vs-existing every run") rather than working around it.
    --
    -- ON A FIRST CALL THIS CHANGES NOTHING -- nothing declared-new exists yet, so the UPDATE matches no
    -- row. That is what keeps it low-risk: it is inert except on the replay it exists for.
    --
    -- ONLY NewTable NEEDS THIS. The COLUMN half was already handled: the post-rename clear further down
    -- ("clear NewColumn for any column now present under its (possibly renamed) table") re-derives
    -- NewColumn against the live catalog and its comment names this very failure mode -- "add-columns
    -- below would try to re-add an existing column (duplicate-column error)". So the replay hazard was
    -- understood and fixed for columns and simply never applied to tables. Adding a second column clear
    -- here was redundant, and mutation testing is what showed it: disabling it changed nothing, because
    -- the existing clear already covered the case.
    -- THE TABLE_TYPE FILTER IS LOAD-BEARING. Parse builds its existing-tables snapshot with
    -- TABLE_TYPE IN ('BASE TABLE','SYSTEM VERSIONED'); INFORMATION_SCHEMA.TABLES also lists VIEW (and
    -- SEQUENCE / SYSTEM VIEW on MariaDB). Without the same filter, "exists" here is wider than the flag
    -- being cleared, so a package declaring a table where a VIEW of that name exists -- the ordinary
    -- "replace the view with a real table" migration -- would have NewTable cleared and be skipped, or
    -- fall into ALTER TABLE ... ADD COLUMN and fail with ER_WRONG_OBJECT. Ask the same question parse asked.
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    UPDATE _SchemaSmith_Tables t
       SET t.NewTable = 0
     WHERE t.NewTable = 1
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables x
                    WHERE x.TableKey = t.TableKey
                      AND x.TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED'));


    -- A CustomTableRestore hook restores tables being added in case they were custom-dropped
    -- (recycled) previously; mirrors the SQL Server / PostgreSQL hook.
    SELECT (SELECT COUNT(*) FROM INFORMATION_SCHEMA.ROUTINES
                               WHERE ROUTINE_SCHEMA = v_DbCi AND SchemaSmith_IdentifierKey(ROUTINE_SCHEMA) = v_DbKey
                                 AND ROUTINE_NAME = 'SchemaSmith_CustomTableRestore'
                                 AND ROUTINE_TYPE = 'PROCEDURE') INTO @has_custom_restore;

    -- =========================================================================
    -- Degrade column DEFAULT expressions below MySQL 8.0.13 (extraction already recognises this stored
    -- form -- COLUMN_DEFAULT LIKE '(%' -- see GenerateTableJson). MariaDB has supported expression
    -- defaults since 10.2.1 (MDEV-10134), at/below our 10.2 floor, so SchemaSmith_SupportsDefaultExpression()
    -- never gates MariaDB -- this branch is MySQL-only. Below the threshold DEFAULT (<expr>) is a hard
    -- syntax error (unlike a parse-and-ignored clause), so there is no safe partial emit: 'fail' aborts
    -- naming the offending column(s); 'warn' (default) skips the column entirely -- the CREATE TABLE and
    -- ADD COLUMN emit sites below exclude it via the identical predicate -- and records a 'downgraded'
    -- manifest row per column so the run stays idempotent and visible.
    -- =========================================================================
    IF SchemaSmith_SupportsDefaultExpression() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE (t.NewTable = 1 OR c.NewColumn = 1)
                     AND c.IsAutoIncrement = 0
                     AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
                     AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%') THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column DEFAULT expression unsupported (requires MySQL 8.0.13): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
            SET @ss_msg = CONCAT('Column DEFAULT expressions require MySQL 8.0.13 (detected ',
                                 SchemaSmith_ServerVersionNum(), '); see the deploy log for the unsupported column(s).');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Skipping column (DEFAULT expression requires MySQL 8.0.13 - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (DEFAULT expression, MySQL 8.0.13)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsAutoIncrement = 0
              AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
              AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%';
        END IF;
    END IF;

    -- =========================================================================
    -- Degrade invisible columns below MySQL 8.0.23 / MariaDB 10.3 (mirrors the invisible-index guard in
    -- MissingIndexesAndConstraintsQuench, one level down). Below the threshold the INVISIBLE keyword is a
    -- hard syntax error, so ColumnScript (built in ParseTableJson) never emits it there -- the column is
    -- created visible instead, which is the safe degrade; the CREATE TABLE and ADD COLUMN emit sites below
    -- need no exclusion for it. This block only adds the user-facing report: 'fail' aborts naming the
    -- offending column(s); 'warn' (default) records a 'downgraded' manifest row per column so a
    -- silently-visible column stays discoverable.
    -- =========================================================================
    IF SchemaSmith_SupportsInvisibleColumn() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE (t.NewTable = 1 OR c.NewColumn = 1)
                     AND c.IsInvisible = 1) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible column requires MySQL 8.0.23 / MariaDB 10.3 (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsInvisible = 1;
            SET @ss_msg = 'Invisible column requires MySQL 8.0.23 / MariaDB 10.3 (UnsupportedFeaturePolicy=fail). See the run log for the full list.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Invisible column stored visible (requires MySQL 8.0.23 / MariaDB 10.3 - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsInvisible = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (invisible, MySQL 8.0.23 / MariaDB 10.3)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsInvisible = 1;
        END IF;
    END IF;

    -- =========================================================================
    -- Degrade column SRID restriction below MySQL 8.0.3 (mirrors the invisible-column guard directly
    -- above). MariaDB has no equivalent attribute at any version, so SchemaSmith_SupportsColumnSrid()
    -- is 0 there unconditionally, not a floor it ever crosses -- this block fires for MariaDB the same
    -- way it fires for a genuinely old MySQL. Below the threshold the SRID clause is a hard syntax
    -- error, so ColumnScript (built in ParseTableJson) never emits it there -- the column is created
    -- unrestricted instead, which is the safe degrade; the CREATE TABLE and ADD COLUMN emit sites below
    -- need no exclusion for it. This block only adds the user-facing report: 'fail' aborts naming the
    -- offending column(s); 'warn' (default) records a 'downgraded' manifest row per column so a
    -- silently-unrestricted spatial column stays discoverable.
    -- =========================================================================
    IF SchemaSmith_SupportsColumnSrid() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE (t.NewTable = 1 OR c.NewColumn = 1)
                     AND c.Srid IS NOT NULL) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column SRID requires MySQL 8.0.3 (MariaDB unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.Srid IS NOT NULL;
            SET @ss_msg = 'Column SRID requires MySQL 8.0.3 (MariaDB unsupported) (UnsupportedFeaturePolicy=fail). See the run log for the full list.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column SRID stored unrestricted (requires MySQL 8.0.3, MariaDB unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.Srid IS NOT NULL;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column (SRID, MySQL 8.0.3)',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.Srid IS NOT NULL;
        END IF;
    END IF;

    -- =========================================================================
    -- APPLICATION-TIME PERIOD BELOW THE ENGINE THRESHOLD
    -- =========================================================================
    -- A declared PERIOD FOR needs MariaDB 10.4.3, and MySQL has no equivalent at any version. Below the
    -- threshold the clause is suppressed at CREATE-build time so the table still deploys -- what the user
    -- loses is the period, not the table, which is why the registry records this as Reduced rather than
    -- Skipped.
    --
    -- Suppressing it SILENTLY would be the failure this whole guard exists to prevent: the table would
    -- come out looking correct and quietly missing a declared part of its schema. 'fail' refuses the
    -- deploy naming the periods; 'warn' (default) records a 'downgraded' manifest row per period so the
    -- loss stays discoverable afterwards.
    IF SchemaSmith_SupportsApplicationTimePeriods() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Periods pd
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Application-time period requires MariaDB 10.4.3 (MySQL unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(pd.TableName), '.', SchemaSmith_StripBacktickWrapping(pd.PeriodName))
            FROM _SchemaSmith_Periods pd
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName;
            SET @ss_msg = 'Application-time period needs MariaDB 10.4.3 (UnsupportedFeaturePolicy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Application-time period not created (requires MariaDB 10.4.3, MySQL unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(pd.TableName), '.', SchemaSmith_StripBacktickWrapping(pd.PeriodName))
            FROM _SchemaSmith_Periods pd
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'table without its PERIOD FOR clause',
                   CONCAT(SchemaSmith_StripBacktickWrapping(pd.TableName), '.', SchemaSmith_StripBacktickWrapping(pd.PeriodName)), 'downgraded'
            FROM _SchemaSmith_Periods pd
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = pd.TableName;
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
    -- Degrade per-column history exclusion below MariaDB 10.3.4 / on MySQL at any version (#408).
    -- Mirrors the application-time-period guard directly above, and for the same reason: ParseTableJson
    -- suppresses the WITHOUT SYSTEM VERSIONING clause when the gate is 0 (below the floor the keyword is
    -- a hard syntax error), so the column is created WITHOUT the exclusion -- meaning it silently starts
    -- keeping history the package said not to keep. Suppressing that silently is the failure this guard
    -- exists to prevent. Reduced, not Skipped: the column is still created, only its exclusion is lost.
    -- =========================================================================
    IF SchemaSmith_SupportsSystemVersioning() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                   INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                   WHERE (t.NewTable = 1 OR c.NewColumn = 1)
                     AND c.IsWithoutSystemVersioning = 1) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Per-column history exclusion requires MariaDB 10.3.4 (MySQL unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsWithoutSystemVersioning = 1;
            SET @ss_msg = 'Per-column history exclusion needs MariaDB 10.3.4 (UnsupportedFeaturePolicy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Column history exclusion not applied (requires MariaDB 10.3.4, MySQL unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName))
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsWithoutSystemVersioning = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'column without its WITHOUT SYSTEM VERSIONING clause',
                   CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'downgraded'
            FROM _SchemaSmith_Columns c
            INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
            WHERE (t.NewTable = 1 OR c.NewColumn = 1)
              AND c.IsWithoutSystemVersioning = 1;
        END IF;
    END IF;

    -- =========================================================================
    -- Degrade table-level system versioning below MariaDB 10.3 / on MySQL at any version (F1S1). Mirrors
    -- the per-column history exclusion guard directly above, and for the same reason: the CREATE TABLE
    -- CONCAT above suppresses the trailing WITH SYSTEM VERSIONING clause when the gate is 0, so a new
    -- table declaring IsSystemVersioned would otherwise deploy as an ORDINARY table -- silently losing
    -- the versioning the package asked for. Suppressing that silently is the failure this guard exists
    -- to prevent.
    --
    -- Skip, not Reduced: the WHOLE table's versioning is dropped here, not merely a part of it (unlike
    -- the column-level exclusion above, which loses only the exclusion while the column itself survives).
    --
    -- Scope: t.NewTable = 1 only -- THIS FILE's scope, not the product's. An existing table's
    -- versioning IS converged, by ModifiedTableQuench STEP 7.5 (ALTER ... ADD SYSTEM VERSIONING
    -- applies; DROP is refused, because dropping it discards the history). This previously read as a
    -- statement about the product rather than about this pass.
    -- =========================================================================
    IF SchemaSmith_SupportsSystemVersioning() = 0
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                   WHERE t.NewTable = 1
                     AND t.IsSystemVersioned = 1) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  System versioning requires MariaDB 10.3 (MySQL unsupported) (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1
              AND t.IsSystemVersioned = 1;
            SET @ss_msg = 'System versioning needs MariaDB 10.3 (UnsupportedFeaturePolicy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Table deployed without system versioning (requires MariaDB 10.3, MySQL unsupported - downgraded): ',
                   SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1
              AND t.IsSystemVersioned = 1;
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'table without its WITH SYSTEM VERSIONING clause',
                   SchemaSmith_StripBacktickWrapping(t.TableName), 'downgraded'
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1
              AND t.IsSystemVersioned = 1;
        END IF;
    END IF;


    -- SYSTEM_TIME partitioning a server cannot create (no system versioning, or a count or STARTS below MariaDB 10.5)
    -- is left off the CREATE above, and AUTO below 10.9.1. A versioned table without its history partitioning is still a
    -- correct table, so each is a downgrade rather than a failure, unless the policy says fail.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
               WHERE t.PartitionMethod = 'SYSTEM_TIME'
                 AND (SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0
                      OR (t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 0))) THEN
        IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  SYSTEM_TIME partitioning this server cannot create (UnsupportedFeaturePolicy=fail): ',
                   SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            WHERE t.PartitionMethod = 'SYSTEM_TIME'
              AND (SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0
                   OR (t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 0));
            SET @ss_msg = 'SYSTEM_TIME partitioning needs a newer MariaDB (UnsupportedFeaturePolicy=fail). See the run log.';
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        ELSE
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(),
                   CONCAT(IF(SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0,
                             '  Table deployed without its SYSTEM_TIME partitioning (needs system versioning, and MariaDB 10.5 for a count or STARTS - downgraded): ',
                             '  SYSTEM_TIME partitioning deployed without AUTO (requires MariaDB 10.9.1 - downgraded): '),
                          SchemaSmith_StripBacktickWrapping(t.TableName))
            FROM _SchemaSmith_Tables t
            WHERE t.PartitionMethod = 'SYSTEM_TIME'
              AND (SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0
                   OR (t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 0));
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(),
                   IF(SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0,
                      'table without its SYSTEM_TIME partitioning', 'SYSTEM_TIME partitioning without AUTO'),
                   SchemaSmith_StripBacktickWrapping(t.TableName), 'downgraded'
            FROM _SchemaSmith_Tables t
            WHERE t.PartitionMethod = 'SYSTEM_TIME'
              AND (SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0
                   OR (t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 0));
        END IF;
    END IF;

    IF p_WhatIf = 1 THEN
        -- WhatIf mode: output the actual SQL that would be executed
        CALL SchemaSmith_MarkTableRenames(p_DatabaseName);

        -- Declarative renames would run here (before add-columns). Log the statements only.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('RENAME TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                      SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.OldName)), '` TO `',
                      SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.TableName)), '`')
        FROM _SchemaSmith_Tables t
        JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
        ORDER BY r.Pass, t.TableName;

        -- #781: the renames this run would make, recorded as a deploy records the ones it makes; then the working set
        -- names each renamed table as the server still does, so the column renames below are found in it.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), 'wouldRename', SchemaSmith_StripBacktickWrapping(t.OldName)
        FROM _SchemaSmith_Tables t
        JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
        ORDER BY r.Pass, t.TableName;
        CALL SchemaSmith_PreviewTableRenames();
        CALL SchemaSmith_MarkColumnRenames(p_DatabaseName);

        -- The rename of a column whose own check cannot be read is refused by the deploy (see the real-path block below).
        IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT DISTINCT CONNECTION_ID(), CONCAT('  WARNING: Would refuse to rename ', SchemaSmith_StripBacktickWrapping(c.TableName), '.', r.LiveName, ' to ', SchemaSmith_StripBacktickWrapping(c.ColumnName),
                   ': the column has a CHECK of its own, which MariaDB before 10.2.22 cannot read back, so the rename would remove it. Rename the column in a script that restates the CHECK, or upgrade the server.')
            FROM _SchemaSmith_Columns c
            JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
            JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                ON SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(r.LiveName)
            WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND tc.CONSTRAINT_TYPE = 'CHECK';
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT DISTINCT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', r.LiveName), 'wouldRefuse', CONCAT('MariaDB before 10.2.22 cannot read back its CHECK, so the rename to ', SchemaSmith_StripBacktickWrapping(c.ColumnName), ' would remove it')
            FROM _SchemaSmith_Columns c
            JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
            JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                ON SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(r.LiveName)
            WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND tc.CONSTRAINT_TYPE = 'CHECK';
        END IF;

        -- Descriptive (version-agnostic) preview: the executed DDL is RENAME COLUMN or, below MySQL 8.0 /
        -- MariaDB 10.5.2, CHANGE COLUMN preserving the current definition (see the real-path block below).
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Rename column `', SchemaSmith_EscapeBackticks(r.LiveName),
                      '` to `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '` on `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.TableName)), '`')
        FROM _SchemaSmith_Columns c
        JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
        ORDER BY r.Pass, c.TableName, c.ColumnName;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'wouldRename',
               CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', r.LiveName)
        FROM _SchemaSmith_Columns c
        JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
        ORDER BY r.Pass, c.TableName, c.ColumnName;
        CALL SchemaSmith_PreviewColumnRenames(p_DatabaseName);

        IF @has_custom_restore = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Attempt custom table restore for tables being added');
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('CALL SchemaSmith_CustomTableRestore(''', CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_unicode_ci, ''', ''', SchemaSmith_StripBacktickWrapping(t.TableName), ''')')
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1;
        END IF;

        -- Step 1: Show CREATE TABLE statements (set-based; same CONCAT shape as cur_NewTables).
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing tables');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(
                      'CREATE TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', t.TableName, ' (',
                      GROUP_CONCAT(c.ColumnScript ORDER BY c.OrdinalPosition SEPARATOR ', '),
                      COALESCE(t.AutoIncrementKeyClause, ''),
                      COALESCE(
                          (SELECT CONCAT(', PRIMARY KEY (', i.EmitColumns, ')')
                           FROM _SchemaSmith_Indexes i
                           WHERE i.TableName = t.TableName AND i.IsPrimaryKey = 1),
                          ''
                      ),
                      ') ENGINE=', COALESCE(t.Engine, 'InnoDB'),
                      -- DEFAULT CHARACTER SET / COLLATE -- the table's declared collation, which this option list omitted
                      -- entirely while carrying ENGINE, ROW_FORMAT, the CREATE_OPTIONS four, encryption, AUTO_INCREMENT,
                      -- COMMENT, TABLESPACE and DATA DIRECTORY. Without it a table declaring utf8mb3_general_ci was created
                      -- at the SERVER default, so every string column relying on the table default got the wrong collation --
                      -- silently, and collation decides case sensitivity and sort order, hence comparison and uniqueness.
                      -- Found by deploying Demos/{MySQL,MariaDB}/Sakila, which nothing had ever done.
                      -- The charset is DERIVED from the collation's prefix rather than read from a separate column: that is
                      -- the form the table-collation change pass in ModifiedTableQuench already uses, the table-level
                      -- CharacterSet is not parsed into _SchemaSmith_Tables at all, and deriving it guarantees the two agree.
                      CASE WHEN t.Collation IS NOT NULL AND t.Collation != ''
                           THEN CONCAT(' DEFAULT CHARACTER SET ', SUBSTRING_INDEX(t.Collation, '_', 1), ' COLLATE ', t.Collation)
                           -- A table that names only its character set gets that set's default collation, as in plain DDL.
                           WHEN t.CharacterSet IS NOT NULL
                           THEN CONCAT(' DEFAULT CHARACTER SET ', t.CharacterSet)
                           ELSE '' END,
                      CASE WHEN t.RowFormat IS NOT NULL AND t.RowFormat != ''
                           THEN CONCAT(' ROW_FORMAT=', t.RowFormat)
                           ELSE '' END,
                      -- The CREATE_OPTIONS four. Engine-gated in SQL as well as by the domain's Platforms scoping,
                      -- because a hand-authored package can still name a property its schema does not declare, and
                      -- each of these is a hard syntax error on the other engine. Option names sit inside string
                      -- literals, so nothing here resolves at CREATE PROCEDURE time.
                      CASE WHEN t.Compression IS NOT NULL AND t.Compression != '' AND VERSION() NOT LIKE '%MariaDB%'
                           THEN CONCAT(' COMPRESSION=''', t.Compression, '''')
                           ELSE '' END,
                      CASE WHEN t.KeyBlockSize IS NOT NULL
                           THEN CONCAT(' KEY_BLOCK_SIZE=', t.KeyBlockSize)
                           ELSE '' END,
                      CASE WHEN t.PageCompressed = 1 AND VERSION() LIKE '%MariaDB%'
                           THEN ' PAGE_COMPRESSED=1'
                           ELSE '' END,
                      CASE WHEN t.PageCompressed = 1 AND t.PageCompressionLevel IS NOT NULL AND VERSION() LIKE '%MariaDB%'
                           THEN CONCAT(' PAGE_COMPRESSION_LEVEL=', t.PageCompressionLevel)
                           ELSE '' END,
                      -- At-rest encryption (F2a) -- must match the real-path cur_NewTables CONCAT above exactly.
                      CASE WHEN t.Encryption IS NOT NULL AND t.Encryption != '' AND VERSION() NOT LIKE '%MariaDB%'
                           THEN CONCAT(' ENCRYPTION=''', t.Encryption, '''')
                           ELSE '' END,
                      CASE WHEN t.Encrypted = 1 AND VERSION() LIKE '%MariaDB%'
                           THEN ' ENCRYPTED=YES'
                           ELSE '' END,
                      CASE WHEN t.Encrypted = 1 AND t.EncryptionKeyId IS NOT NULL AND VERSION() LIKE '%MariaDB%'
                           THEN CONCAT(' ENCRYPTION_KEY_ID=', t.EncryptionKeyId)
                           ELSE '' END,
                      CASE WHEN t.AutoIncrementValue IS NOT NULL
                           THEN CONCAT(' AUTO_INCREMENT=', t.AutoIncrementValue)
                           ELSE '' END,
                      CASE WHEN t.Comment IS NOT NULL AND t.Comment != ''
                           THEN CONCAT(' COMMENT=', QUOTE(t.Comment), '')
                           ELSE '' END,
                      -- General tablespace placement (F2b) -- must match the real-path cur_NewTables CONCAT above exactly.
                      CASE WHEN t.Tablespace IS NOT NULL AND t.Tablespace != '' AND VERSION() NOT LIKE '%MariaDB%'
                           THEN CONCAT(' TABLESPACE ', t.Tablespace)
                           ELSE '' END,
                      -- DATA DIRECTORY placement (F2c) -- must match the real-path cur_NewTables CONCAT above exactly.
                      CASE WHEN t.DataDirectory IS NOT NULL AND t.DataDirectory != ''
                           THEN CONCAT(' DATA DIRECTORY=', QUOTE(t.DataDirectory), '')
                           ELSE '' END,
                      -- System versioning (MariaDB WITH SYSTEM VERSIONING, F1S1). A table option, so it comes before
                      -- PARTITION BY: MariaDB refuses it after (1064), so a versioned partitioned table could not be created.
                      -- Gated on SchemaSmith_SupportsSystemVersioning() (MariaDB 10.3+; MySQL never): below the floor the
                      -- clause is suppressed so the table deploys as an ordinary one, and the degrade guard below reports it.
                      CASE WHEN t.IsSystemVersioned = 1 AND SchemaSmith_SupportsSystemVersioning() = 1
                           THEN ' WITH SYSTEM VERSIONING' ELSE '' END,
                      -- Partitioning (#partitioning, K3) -- must match the real-path emit above exactly,
                      -- or the WhatIf preview shows a statement the live run would not issue.
                      CASE WHEN t.PartitionMethod IS NULL THEN ''
                           -- SYSTEM_TIME (MariaDB) the server cannot create is left out; the degrade guard below reports it.
                           WHEN t.PartitionMethod = 'SYSTEM_TIME'
                                AND SchemaSmith_SystemTimePartitionable(t.HasPartitionList, t.SystemTimeStarts IS NOT NULL) = 0 THEN ''
                           ELSE CONCAT(' PARTITION BY ', t.PartitionMethod,
                                       -- SYSTEM_TIME has no expression: it partitions the history by INTERVAL or LIMIT, AUTO from 10.9.1.
                                       IF(t.PartitionMethod = 'SYSTEM_TIME',
                                          CONCAT(COALESCE(CONCAT(' INTERVAL ', t.SystemTimeInterval,
                                                                 IF(t.SystemTimeStarts IS NULL, '', CONCAT(' STARTS ', QUOTE(t.SystemTimeStarts)))), ''),
                                                 COALESCE(CONCAT(' LIMIT ', t.SystemTimeLimit), ''),
                                                 IF(t.SystemTimeAuto = 1 AND SchemaSmith_SupportsSystemTimeAutoPartitions() = 1, ' AUTO', '')),
                                          CONCAT(CASE WHEN t.PartitionMethod IN ('KEY', 'LINEAR KEY') AND t.PartitionKeyAlgorithm IS NOT NULL
                                                      THEN CONCAT(' ALGORITHM=', t.PartitionKeyAlgorithm) ELSE '' END,
                                                 -- KEY () is a valid empty list (the primary key); NULL would empty the whole statement.
                                           ' (', COALESCE(t.PartitionExpression, ''), ')',
                                                 -- RANGE and LIST only; the engine names each subpartition <partition>sp<n>.
                                                 CASE WHEN t.SubpartitionMethod IS NOT NULL
                                                      THEN CONCAT(' SUBPARTITION BY ', t.SubpartitionMethod, ' (', COALESCE(t.SubpartitionExpression, ''), ')',
                                                                  CASE WHEN t.SubpartitionCount IS NOT NULL THEN CONCAT(' SUBPARTITIONS ', t.SubpartitionCount) ELSE '' END)
                                                      ELSE '' END)),
                                       -- The named list, in declared order: RANGE and LIST with their boundaries, SYSTEM_TIME as HISTORY or
                                       -- CURRENT, HASH and KEY by name alone. ONE read of _SchemaSmith_Partitions in this statement: MySQL
                                       -- cannot reopen a temporary table (1137). A table that names none takes a count instead.
                                       COALESCE((SELECT CONCAT(' (', GROUP_CONCAT(CONCAT('PARTITION ', pt.PartitionName,
                                                                        CASE WHEN t.PartitionMethod LIKE 'LIST%'
                                                                             THEN CONCAT(' VALUES IN (', pt.PartitionValues, ')')
                                                                             WHEN t.PartitionMethod LIKE 'RANGE%'
                                                                             THEN CONCAT(' VALUES LESS THAN (', pt.PartitionValues, ')')
                                                                             WHEN t.PartitionMethod = 'SYSTEM_TIME'
                                                                             THEN IF(UPPER(TRIM(COALESCE(pt.PartitionValues, ''))) = 'CURRENT', ' CURRENT', ' HISTORY')
                                                                             ELSE '' END,
                                                                        CASE WHEN pt.PartitionComment IS NOT NULL
                                                                             THEN CONCAT(' COMMENT = ', QUOTE(pt.PartitionComment)) ELSE '' END)
                                                                 ORDER BY pt.Ordinal SEPARATOR ', '), ')')
                                                   FROM _SchemaSmith_Partitions pt
                                                  WHERE pt.TableName = t.TableName),
                                                CASE WHEN t.PartitionMethod LIKE 'RANGE%' OR t.PartitionMethod LIKE 'LIST%' THEN ' ()'
                                                     WHEN t.PartitionCount IS NOT NULL THEN CONCAT(' PARTITIONS ', t.PartitionCount)
                                                     ELSE '' END))
                      END)
        FROM _SchemaSmith_Tables t
        INNER JOIN _SchemaSmith_Columns c ON c.TableName = t.TableName
        WHERE t.NewTable = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
        GROUP BY t.TableName, t.VariantName, t.Engine, t.RowFormat, t.Compression, t.KeyBlockSize,
                 t.PageCompressed, t.PageCompressionLevel, t.Encryption, t.Encrypted, t.EncryptionKeyId,
                 t.AutoIncrementValue, t.Comment, t.Tablespace, t.DataDirectory,
                 t.PartitionMethod, t.PartitionExpression, t.PartitionCount,
                 t.PartitionKeyAlgorithm, t.SubpartitionMethod, t.SubpartitionExpression, t.SubpartitionCount,
                 t.SystemTimeInterval, t.SystemTimeStarts, t.SystemTimeLimit, t.SystemTimeAuto, t.HasPartitionList;

        -- Step 2: Show ALTER TABLE ADD COLUMN for new columns on existing tables (set-based;
        -- one row per column, matching the per-column statement the ELSE branch would issue
        -- one-at-a-time before it folds them into a single ALTER per table).
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add missing columns to existing tables');
        CALL SchemaSmith_StageOnlineApply();
        CALL SchemaSmith_StageAddedColumnChecks(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                      ' ADD COLUMN ',
                      -- WhatIf preview must match the real run: strip WITHOUT SYSTEM VERSIONING on a
                      -- not-yet-versioned table exactly as the ELSE branch's exec does (MariaDB 4124).
                      CASE WHEN ist.TABLE_TYPE = 'SYSTEM VERSIONED' THEN c.ColumnScript
                           ELSE REPLACE(c.ColumnScript, ' WITHOUT SYSTEM VERSIONING', '') END,
                      COALESCE(op.Clause, ''), IF(ac.RowId IS NULL, '', ', ALGORITHM=COPY'),
                      CASE WHEN t.OnlineMode = 'OFF' THEN '' WHEN ac.RowId IS NOT NULL THEN ' (online: LOCK=NONE)'
                           ELSE ' (online: ALGORITHM=INSTANT, else INPLACE, LOCK=NONE)' END)
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_OnlineColumnPositions op ON op.TableName = c.TableName AND op.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_AddedColumnChecks ac ON ac.TableName = c.TableName AND ac.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = c.TableKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
        ORDER BY c.TableName, c.OrdinalPosition;

        -- #363: WhatIf twins of the ELSE-branch 'table'/'created' (cursor loop) and 'column'/'created'
        -- audits. Set-based over the same temp-table sources; the new-table's own columns are covered
        -- by the table row (NewTable = 0 only for the column twin), matching the real audits.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), 'wouldCreate'
        FROM _SchemaSmith_Tables t
        WHERE t.NewTable = 1;

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'wouldCreate'
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        WHERE t.NewTable = 0
          AND c.NewColumn = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0);

    ELSE
        -- =======================
        -- DECLARATIVE RENAMES (OldName) — run BEFORE create/add-columns
        -- =======================
        -- Table + column renames execute here, ahead of add-columns, so a carried column (unchanged
        -- across the rename) or a newly-added column targets the post-rename table name — parity with
        -- SQL Server / PostgreSQL, which rename before adding columns. Names compare through their keys
        -- (see SchemaSmith_CatalogSnapshot).
        CALL SchemaSmith_MarkTableRenames(p_DatabaseName);
        -- Pass 1 means the new name is absent from a catalog read, which can miss a table another session is altering.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AbsentNames;
        CREATE TEMPORARY TABLE _SchemaSmith_AbsentNames (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_AbsentNames (TABLE_NAME)
        SELECT SchemaSmith_StripBacktickWrapping(t.TableName) FROM _SchemaSmith_Tables t WHERE t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = 1);
        CALL SchemaSmith_ConfirmAbsent(p_DatabaseName);

        -- A rename runs only onto a name no table has by then, so any ownership row under that name, whichever product
        -- wrote it, describes a table that is gone (one dropped by hand) or one renamed just before. Cleared first, it can
        -- neither collide with the renamed table's rows, which move next, nor claim objects on the renamed table.
        SELECT (SELECT MIN(Pass) FROM _SchemaSmith_TableRenameReady) INTO @v_rename_pass;
        WHILE @v_rename_pass IS NOT NULL DO
            DELETE po FROM SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_Tables t
                ON t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = @v_rename_pass)
               AND ((po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'TABLE' COLLATE utf8mb4_unicode_ci
                     AND SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)))
                    OR (po.ObjectType COLLATE utf8mb4_unicode_ci IN ('INDEX', 'FOREIGN KEY', 'CHECK CONSTRAINT')
                        AND SUBSTRING(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName)) + 1, 1) = '.'
                        AND SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName))))
                            = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName))))
            WHERE SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName);
            UPDATE SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_Tables t
                ON t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = @v_rename_pass)
               AND SchemaSmith_IdentifierKey(po.ObjectName) = t.OldNameKey
            SET po.ObjectName = SchemaSmith_StripBacktickWrapping(t.TableName)
            WHERE SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'TABLE' COLLATE utf8mb4_unicode_ci;
            UPDATE SchemaSmith_ProductOwnership po
            INNER JOIN _SchemaSmith_Tables t
                ON t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = @v_rename_pass)
               AND SUBSTRING(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.OldName)) + 1, 1) = '.'
               AND SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.OldName)))) = t.OldNameKey
            SET po.ObjectName = CONCAT(SchemaSmith_StripBacktickWrapping(t.TableName), SUBSTRING(po.ObjectName FROM CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.OldName)) + 1))
            WHERE SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND po.ObjectType COLLATE utf8mb4_unicode_ci IN ('INDEX', 'FOREIGN KEY', 'CHECK CONSTRAINT');
            -- What was recorded about its expressions follows too, or each would read as changed.
            DELETE em FROM SchemaSmith_ExpressionMap em
            INNER JOIN _SchemaSmith_Tables t
                ON t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = @v_rename_pass)
               AND SchemaSmith_IdentifierKey(em.ObjectTable) = t.TableKey
            WHERE SchemaSmith_IdentifierKey(em.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName);
            UPDATE SchemaSmith_ExpressionMap em
            INNER JOIN _SchemaSmith_Tables t
                ON t.RowId IN (SELECT RowId FROM _SchemaSmith_TableRenameReady WHERE Pass = @v_rename_pass)
               AND SchemaSmith_IdentifierKey(em.ObjectTable) = t.OldNameKey
            SET em.ObjectTable = SchemaSmith_StripBacktickWrapping(t.TableName)
            WHERE SchemaSmith_IdentifierKey(em.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName);
            SELECT (SELECT MIN(Pass) FROM _SchemaSmith_TableRenameReady WHERE Pass > @v_rename_pass) INTO @v_rename_pass;
        END WHILE;
        -- A name a rename frees and the package declares again is a new table; parse found the name still in use.
        UPDATE _SchemaSmith_Tables t SET t.NewTable = 1 WHERE EXISTS (SELECT 1 FROM _SchemaSmith_TableNamesReused u WHERE u.RowId = t.RowId);

        -- Table renames: fold all old->new pairs into one multi-target RENAME TABLE, which makes them left to right, then drain.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenameStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_TableRenameStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_TableRenameStmts (Stmt)
        SELECT CONCAT('RENAME TABLE ',
                      GROUP_CONCAT(
                          CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.OldName)), '` TO `',
                                 SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.TableName)), '`')
                          ORDER BY r.Pass, t.TableName SEPARATOR ', '))
        FROM _SchemaSmith_Tables t
        JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
        HAVING COUNT(*) > 0;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Rename table `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.OldName)), '` to `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(t.TableName)), '`')
        FROM _SchemaSmith_Tables t
        JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
        ORDER BY r.Pass, t.TableName;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_TableRenameStmts) INTO @v_tablerename_id;
        WHILE @v_tablerename_id IS NOT NULL DO
            SELECT Stmt INTO @exec_sql FROM _SchemaSmith_TableRenameStmts WHERE RowId = @v_tablerename_id;
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_TableRenameStmts WHERE RowId > @v_tablerename_id) INTO @v_tablerename_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TableRenameStmts;
        -- #781: each rename made, recorded.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(t.TableName), 'renamed', SchemaSmith_StripBacktickWrapping(t.OldName)
        FROM _SchemaSmith_Tables t
        JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
        ORDER BY r.Pass, t.TableName;

        -- Column renames: fold each table's column renames into one multi-clause ALTER, then drain.
        -- Catalog-based predicate (old column present, new column absent) so a column rename that
        -- rides a table rename also fires — its parse-time NewColumn flag is unreliable because the
        -- new table name did not exist when the flag was computed.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColRenameStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_ColRenameStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT,
                                                            TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- `ALTER TABLE ... RENAME COLUMN old TO new` needs MySQL 8.0 / MariaDB 10.5.2+. Below that
        -- (MySQL 5.7 / MariaDB 10.2-10.5) reproduce the rename with `CHANGE COLUMN old new <def>`,
        -- reconstructing the OLD column's current definition from INFORMATION_SCHEMA (type / charset /
        -- collate / nullability / generated / auto_increment / comment). DEFAULT is intentionally OMITTED:
        -- the subsequent ModifiedTableQuench pass reconciles the column to its desired default in the same
        -- deploy, which sidesteps the cross-engine COLUMN_DEFAULT-quoting divergence (MySQL 5.7 returns
        -- string defaults unquoted, MariaDB/8.0 quoted) and keeps the rename data-preserving. INVISIBLE
        -- (MySQL 8.0.23 / MariaDB 10.3) is omitted for the same reason and reconciled the same way -- see
        -- InvisibleColumnGatingTests.RenameOfInvisibleColumnNullableNoDefault_InRenameColumnFallbackBand_VisibilityPredicateAloneRestoresInvisible,
        -- which isolates that predicate and reddens if it's removed. ON UPDATE CURRENT_TIMESTAMP[(n)] is
        -- omitted here too, for the same reason: it is unconditionally dropped by this CHANGE COLUMN and
        -- restored by ModifiedTableQuench's ON UPDATE compare against the new column name in the same deploy.
        CALL SchemaSmith_MarkColumnRenames(p_DatabaseName);

        -- CHANGE COLUMN restates the column, and before MariaDB 10.2.22 its own check cannot be read to be restated: #1079.
        IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT DISTINCT CONNECTION_ID(), CONCAT('  Refused to rename ', SchemaSmith_StripBacktickWrapping(c.TableName), '.', r.LiveName, ' to ', SchemaSmith_StripBacktickWrapping(c.ColumnName),
                   ': the column has a CHECK of its own, which MariaDB before 10.2.22 cannot read back, so the rename would remove it. Rename the column in a script that restates the CHECK, or upgrade the server.')
            FROM _SchemaSmith_Columns c
            JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
            JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                ON SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(r.LiveName)
            WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
              AND tc.CONSTRAINT_TYPE = 'CHECK';
            IF ROW_COUNT() > 0 THEN
                SET @ss_msg = 'A renamed column has a CHECK this server cannot read back, which the rename would remove. See the deploy log.';
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
            END IF;
        END IF;

        -- MySQL refuses to rename a column that a functional key part (3837), a generated column (3108) or a check
        -- constraint (3959) reads; MariaDB rewrites all three itself. A declared functional index or check is dropped
        -- ahead of the rename and put back by the index or check pass; a declared generated column is re-stated over the
        -- new name in the rename's own ALTER. One the package does not declare could not be put back, so the deploy
        -- stops by name before anything is renamed.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameDependents;
        CREATE TEMPORARY TABLE _SchemaSmith_RenameDependents (
            Kind VARCHAR(16) COLLATE utf8mb4_bin NOT NULL,
            TableName VARCHAR(130) COLLATE utf8mb4_bin NOT NULL,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            DependentName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
            Declared TINYINT NOT NULL DEFAULT 0,
            PRIMARY KEY (Kind, TableKey, DependentName)
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;
        IF VERSION() NOT LIKE '%MariaDB%' THEN
            INSERT IGNORE INTO _SchemaSmith_RenameDependents (Kind, TableName, TableKey, DependentName)
            SELECT 'column', c.TableName, c.TableKey, g.COLUMN_NAME
              FROM _SchemaSmith_Columns c
              JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
              JOIN _SchemaSmith_CatColumns g ON g.TableKey = c.TableKey
             WHERE CONVERT(g.EXTRA USING utf8mb4) LIKE '%GENERATED%'
               AND LOCATE(CAST(CONCAT('`', SchemaSmith_EscapeBackticks(r.LiveName), '`') AS BINARY), CAST(g.GENERATION_EXPRESSION AS BINARY)) > 0;
            -- STATISTICS.EXPRESSION is 8.0.13, and a catalog column is resolved when the procedure is created, so it is
            -- only ever named in a prepared statement.
            IF SchemaSmith_ServerVersionPatchNum() >= 80013 THEN
                SET @ss_rename_db = p_DatabaseName;
                SET @ss_rename_sql = CONCAT(
                    'INSERT IGNORE INTO _SchemaSmith_RenameDependents (Kind, TableName, TableKey, DependentName) ',
                    'SELECT ''index'', c.TableName, c.TableKey, s.INDEX_NAME FROM _SchemaSmith_Columns c ',
                    'JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId ',
                    'JOIN INFORMATION_SCHEMA.STATISTICS s ON s.TABLE_SCHEMA = ? AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = c.TableKey ',
                    'WHERE s.EXPRESSION IS NOT NULL ',
                    'AND LOCATE(CAST(CONCAT(''`'', r.LiveName, ''`'') AS BINARY), CAST(s.EXPRESSION AS BINARY)) > 0');
                PREPARE stmt FROM @ss_rename_sql;
                EXECUTE stmt USING @ss_rename_db;
                DEALLOCATE PREPARE stmt;
            END IF;
            -- CHECK_CONSTRAINTS is 8.0.16, named in a prepared statement for the same reason. MySQL names a check per
            -- database, so its name alone pairs it with the table's TABLE_CONSTRAINTS row.
            IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
                SET @ss_rename_db = p_DatabaseName;
                SET @ss_rename_sql = CONCAT(
                    'INSERT IGNORE INTO _SchemaSmith_RenameDependents (Kind, TableName, TableKey, DependentName) ',
                    'SELECT ''check'', c.TableName, c.TableKey, tc.CONSTRAINT_NAME FROM _SchemaSmith_Columns c ',
                    'JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId ',
                    'JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc ON tc.TABLE_SCHEMA = ? AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@ss_rename_db) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @ss_rename_db, LOWER(@ss_rename_db)) USING utf8mb3)) */ AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = c.TableKey ',
                    'AND tc.CONSTRAINT_TYPE = ''CHECK'' ',
                    'JOIN INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc ON cc.CONSTRAINT_SCHEMA = tc.TABLE_SCHEMA AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) AND cc.CONSTRAINT_NAME = tc.CONSTRAINT_NAME ',
                    'WHERE LOCATE(CAST(CONCAT(''`'', SchemaSmith_EscapeBackticks(r.LiveName), ''`'') AS BINARY), ',
                    'CAST(SchemaSmith_CheckClauseText(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)) AS BINARY)) > 0');
                PREPARE stmt FROM @ss_rename_sql;
                EXECUTE stmt USING @ss_rename_db;
                DEALLOCATE PREPARE stmt;
            END IF;
        END IF;
        UPDATE _SchemaSmith_RenameDependents d SET d.Declared = 1
         WHERE d.Kind = 'index'
           AND EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                        WHERE i.TableKey = d.TableKey AND i.IndexKey = SchemaSmith_NameKeyCI(d.DependentName));
        UPDATE _SchemaSmith_RenameDependents d SET d.Declared = 1
         WHERE d.Kind = 'check'
           AND EXISTS (SELECT 1 FROM _SchemaSmith_CheckConstraints k
                        WHERE k.TableKey = d.TableKey AND k.ConstraintKey = SchemaSmith_NameKeyCI(d.DependentName));
        UPDATE _SchemaSmith_RenameDependents d SET d.Declared = 1
         WHERE d.Kind = 'column'
           AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                        WHERE c.TableKey = d.TableKey AND c.ColumnKey = SchemaSmith_NameKeyCI(d.DependentName)
                          AND c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) <> '');
        IF EXISTS (SELECT 1 FROM _SchemaSmith_RenameDependents WHERE Declared = 0) THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  A column rename would break ', Kind, ' ', SchemaSmith_StripBacktickWrapping(TableName), '.', DependentName,
                                           ', which the package does not declare. Declare it in the table''s JSON, or drop it in a Before script.')
              FROM _SchemaSmith_RenameDependents WHERE Declared = 0;
            SELECT (SELECT LEFT(CONCAT('A column rename would break undeclared ', Kind, ' ', DependentName, ' on ',
                                              SchemaSmith_StripBacktickWrapping(TableName), '; see the deploy log.'), 128)
                             FROM _SchemaSmith_RenameDependents WHERE Declared = 0 ORDER BY TableName, DependentName LIMIT 1) INTO @ss_msg;
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop functional index `', SchemaSmith_EscapeBackticks(DependentName), '` on ', TableName, ' ahead of a column rename')
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'index';
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'index', CONCAT(SchemaSmith_StripBacktickWrapping(TableName), '.', DependentName), 'dropped'
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'index';
        INSERT INTO _SchemaSmith_ColRenameStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', TableName,
                      ' DROP INDEX `', REPLACE(DependentName, '`', '``'), '`')
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'index';
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop check `', SchemaSmith_EscapeBackticks(DependentName), '` on ', TableName, ' ahead of a column rename')
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'check';
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'constraint', CONCAT(SchemaSmith_StripBacktickWrapping(TableName), '.', DependentName), 'dropped'
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'check';
        INSERT INTO _SchemaSmith_ColRenameStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', TableName,
                      ' DROP CHECK `', SchemaSmith_EscapeBackticks(DependentName), '`')
          FROM _SchemaSmith_RenameDependents WHERE Kind = 'check';

        -- MariaDB lists a column's own check under the column's name, but RENAME COLUMN keeps listing it under the old one, for
        -- good, and CHANGE COLUMN drops a check it does not restate. So a column with one is always renamed by CHANGE COLUMN,
        -- the check restated over the new names; the modify pass then keeps or removes it, and logs it, as for any column.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenamedColumnChecks;
        CREATE TEMPORARY TABLE _SchemaSmith_RenamedColumnChecks (
            RowId INT NOT NULL PRIMARY KEY,
            TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
            Clause TEXT
        ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 1 THEN
            INSERT INTO _SchemaSmith_RenamedColumnChecks (RowId, TableKey, Clause)
            SELECT c.RowId, c.TableKey, SchemaSmith_ColumnLevelCheck(p_DatabaseName, SchemaSmith_StripBacktickWrapping(c.TableName), r.LiveName)
              FROM _SchemaSmith_Columns c
              JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId;
            DELETE FROM _SchemaSmith_RenamedColumnChecks WHERE Clause IS NULL;
            -- One rename at a time, in their order: a check can read several renamed columns of its table, and in a chain one
            -- column's new name is the next one's old name.
            SELECT IF(EXISTS (SELECT 1 FROM _SchemaSmith_RenamedColumnChecks), (SELECT MIN(Pass * 1000000000 + RowId) FROM _SchemaSmith_ColRenameReady), NULL) INTO @v_checkrename_id;
            WHILE @v_checkrename_id IS NOT NULL DO
                UPDATE _SchemaSmith_RenamedColumnChecks k
                  JOIN _SchemaSmith_Columns c ON c.RowId = MOD(@v_checkrename_id, 1000000000) AND c.TableKey = k.TableKey
                  JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
                   SET k.Clause = REPLACE(k.Clause COLLATE utf8mb4_bin, CONCAT('`', SchemaSmith_EscapeBackticks(r.LiveName), '`') COLLATE utf8mb4_bin,
                                          CONCAT('`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '`') COLLATE utf8mb4_bin);
                SELECT (SELECT MIN(Pass * 1000000000 + RowId) FROM _SchemaSmith_ColRenameReady WHERE Pass * 1000000000 + RowId > @v_checkrename_id) INTO @v_checkrename_id;
            END WHILE;
        END IF;

        INSERT INTO _SchemaSmith_ColRenameStmts (Stmt, TableKey)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName, ' ',
                      GROUP_CONCAT(
                          IF(SchemaSmith_SupportsRenameColumn() = 1 AND rc.Clause IS NULL,
                             CONCAT('RENAME COLUMN `', SchemaSmith_EscapeBackticks(r.LiveName),
                                    '` TO `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '`'),
                             CONCAT('CHANGE COLUMN `', SchemaSmith_EscapeBackticks(r.LiveName),
                                    '` `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '` ',
                                    CONVERT(isc.COLUMN_TYPE USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                    IF(isc.CHARACTER_SET_NAME IS NOT NULL,
                                       CONCAT(' CHARACTER SET ', CONVERT(isc.CHARACTER_SET_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                              ' COLLATE ', CONVERT(isc.COLLATION_NAME USING utf8mb4) COLLATE utf8mb4_unicode_ci), ''),
                                    IF(CONVERT(isc.EXTRA USING utf8mb4) LIKE '%GENERATED%',
                                       CONCAT(' GENERATED ALWAYS AS (', CONVERT(isc.GENERATION_EXPRESSION USING utf8mb4) COLLATE utf8mb4_unicode_ci, ') ',
                                              IF(CONVERT(isc.EXTRA USING utf8mb4) LIKE '%STORED%', 'STORED', 'VIRTUAL')), ''),
                                    -- MariaDB rejects NULL / NOT NULL on a generated column (1064).
                                    IF(VERSION() LIKE '%MariaDB%' AND CONVERT(isc.EXTRA USING utf8mb4) LIKE '%GENERATED%', '',
                                       IF(CONVERT(isc.IS_NULLABLE USING utf8mb4) = 'NO', ' NOT NULL', ' NULL')),
                                    IF(CONVERT(isc.EXTRA USING utf8mb4) LIKE '%auto_increment%', ' AUTO_INCREMENT', ''),
                                    IF(COALESCE(CONVERT(isc.COLUMN_COMMENT USING utf8mb4), '') <> '',
                                       CONCAT(' COMMENT ', QUOTE(CONVERT(isc.COLUMN_COMMENT USING utf8mb4) COLLATE utf8mb4_unicode_ci)), ''),
                                    IF(rc.Clause IS NOT NULL,
                                       CONCAT(IF(isc.COLUMN_DEFAULT IS NULL OR CONVERT(isc.EXTRA USING utf8mb4) LIKE '%GENERATED%', '',
                                                 CONCAT(' DEFAULT ', CONVERT(isc.COLUMN_DEFAULT USING utf8mb4) COLLATE utf8mb4_unicode_ci)),
                                              COALESCE(CONCAT(' ON UPDATE ', SchemaSmith_ColumnOnUpdateClause(isc.EXTRA)), ''),
                                              IF(CONVERT(isc.EXTRA USING utf8mb4) LIKE '%INVISIBLE%', ' INVISIBLE', ''),
                                              IF(CONVERT(isc.EXTRA USING utf8mb4) LIKE '%WITHOUT SYSTEM VERSIONING%', ' WITHOUT SYSTEM VERSIONING', ''),
                                              ' CHECK (', rc.Clause, ')'), '')))
                          ORDER BY c.ColumnName SEPARATOR ', ')),
               MIN(c.TableKey)
        FROM _SchemaSmith_Columns c
        JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
        JOIN _SchemaSmith_CatColumns isc
            ON isc.TableKey = c.TableKey
           AND CAST(isc.COLUMN_NAME AS BINARY) = CAST(r.LiveName AS BINARY)
        LEFT JOIN _SchemaSmith_RenamedColumnChecks rc ON rc.RowId = c.RowId
        GROUP BY c.TableName;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenamedColumnChecks;

        UPDATE _SchemaSmith_ColRenameStmts s
          JOIN (SELECT d.TableKey, GROUP_CONCAT(CONCAT('MODIFY COLUMN ', c.ColumnScript) ORDER BY c.ColumnName SEPARATOR ', ') AS Clauses
                  FROM _SchemaSmith_RenameDependents d
                  JOIN _SchemaSmith_Columns c ON c.TableKey = d.TableKey AND c.ColumnKey = SchemaSmith_NameKeyCI(d.DependentName)
                 WHERE d.Kind = 'column'
                 GROUP BY d.TableKey) m ON m.TableKey = s.TableKey
           SET s.Stmt = CONCAT(s.Stmt, ', ', m.Clauses);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RenameDependents;

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Rename column `', SchemaSmith_EscapeBackticks(r.LiveName),
                      '` to `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '` on `', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.TableName)), '`')
        FROM _SchemaSmith_Columns c
        JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
        ORDER BY r.Pass, c.TableName, c.ColumnName;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ColRenameStmts) INTO @v_colrename_id;
        WHILE @v_colrename_id IS NOT NULL DO
            SELECT Stmt INTO @exec_sql FROM _SchemaSmith_ColRenameStmts WHERE RowId = @v_colrename_id;
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_ColRenameStmts WHERE RowId > @v_colrename_id) INTO @v_colrename_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ColRenameStmts;
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'renamed',
               CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', r.LiveName)
        FROM _SchemaSmith_Columns c
        JOIN _SchemaSmith_ColRenameReady r ON r.RowId = c.RowId
        ORDER BY r.Pass, c.TableName, c.ColumnName;
        SELECT (SELECT MIN(Pass) FROM _SchemaSmith_ColRenameReady) INTO @v_rename_pass;
        WHILE @v_rename_pass IS NOT NULL DO
            DELETE em FROM SchemaSmith_ExpressionMap em
            INNER JOIN _SchemaSmith_Columns c
                ON c.RowId IN (SELECT RowId FROM _SchemaSmith_ColRenameReady WHERE Pass = @v_rename_pass)
               AND SchemaSmith_IdentifierKey(em.ObjectTable) = c.TableKey AND SchemaSmith_NameKeyCI(em.ObjectName) = c.ColumnKey
            WHERE SchemaSmith_IdentifierKey(em.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND em.ObjectKind = 'COLUMN' AND SchemaSmith_NameKeyCI(em.ObjectName) <> c.OldNameKey;
            UPDATE SchemaSmith_ExpressionMap em
            INNER JOIN _SchemaSmith_Columns c
                ON c.RowId IN (SELECT RowId FROM _SchemaSmith_ColRenameReady WHERE Pass = @v_rename_pass)
               AND SchemaSmith_IdentifierKey(em.ObjectTable) = c.TableKey AND SchemaSmith_NameKeyCI(em.ObjectName) = c.OldNameKey
            SET em.ObjectName = SchemaSmith_StripBacktickWrapping(c.ColumnName)
            WHERE SchemaSmith_IdentifierKey(em.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
              AND em.ObjectKind = 'COLUMN';
            SELECT (SELECT MIN(Pass) FROM _SchemaSmith_ColRenameReady WHERE Pass > @v_rename_pass) INTO @v_rename_pass;
        END WHILE;

        -- After renames, clear NewColumn for any column now present under its (possibly renamed)
        -- table: parse flagged carried/renamed columns as new because it checked under the
        -- post-rename table name, which did not exist yet. Without this, add-columns below would try
        -- to re-add an existing column (duplicate-column error). Mirrors the CustomTableRestore fixup.
        CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
        UPDATE _SchemaSmith_Columns c
        SET c.NewColumn = 0
        WHERE c.NewColumn = 1
          AND EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns ic
                      WHERE ic.TableKey = c.TableKey AND ic.ColumnKey = c.ColumnKey);
        CALL SchemaSmith_FlagColumnsRenamesLeftNew();

        -- CustomTableRestore hook: attempt to restore tables being added in case they were
        -- custom-dropped (recycled) previously, then mark any that now exist as not-new so the
        -- create step below does not recreate them empty (preserving restored data).
        IF @has_custom_restore = 1 THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Attempt custom table restore for tables being added');

            -- Each restore is a standalone CALL statement, not an ALTER clause that can fold into
            -- another table's statement, so materialize one CALL per table and drain via WHILE
            -- instead of the per-row cursor this replaces.
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RestoreStmts;
            CREATE TEMPORARY TABLE _SchemaSmith_RestoreStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT)
                ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            INSERT INTO _SchemaSmith_RestoreStmts (Stmt)
            SELECT CONCAT('CALL SchemaSmith_CustomTableRestore(''', CONVERT(p_DatabaseName USING utf8mb4) COLLATE utf8mb4_unicode_ci, ''', ''', SchemaSmith_StripBacktickWrapping(t.TableName), ''')')
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1;

            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RestoreStmts) INTO @v_restore_id;
            WHILE @v_restore_id IS NOT NULL DO
                SELECT Stmt INTO @exec_sql FROM _SchemaSmith_RestoreStmts WHERE RowId = @v_restore_id;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
                SELECT (SELECT MIN(RowId) FROM _SchemaSmith_RestoreStmts WHERE RowId > @v_restore_id) INTO @v_restore_id;
            END WHILE;
            DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RestoreStmts;

            CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
            -- Which of them the hook brought back, as SQL Server says.
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  ', SchemaSmith_StripBacktickWrapping(t.TableName), ' Restored')
            FROM _SchemaSmith_Tables t
            WHERE t.NewTable = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables ist WHERE ist.TableKey = t.TableKey);
            UPDATE _SchemaSmith_Tables t
            SET t.NewTable = 0
            WHERE t.NewTable = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatTables ist WHERE ist.TableKey = t.TableKey);

            -- NewColumn was set at parse time, before the restore brought the table back, so the
            -- restored table's columns are still flagged as new. Clear the flag for any column that
            -- now exists so the add-columns step does not try to re-add it (duplicate column error).
            CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);
            UPDATE _SchemaSmith_Columns c
            SET c.NewColumn = 0
            WHERE c.NewColumn = 1
              AND EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns ic
                          WHERE ic.TableKey = c.TableKey AND ic.ColumnKey = c.ColumnKey);
        END IF;

        -- A table about to be created does not exist, so any ownership row under its name, whichever product wrote it,
        -- describes a table that is gone (one dropped by hand). Cleared before the create, it cannot claim an object a
        -- later hand change adds under the same name. After the restore hook, so a table it brought back keeps its rows.
        -- "Does not exist" came from a catalog read, which can miss a table another session is altering; confirmed first.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AbsentNames;
        CREATE TEMPORARY TABLE _SchemaSmith_AbsentNames (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_AbsentNames (TABLE_NAME)
        SELECT SchemaSmith_StripBacktickWrapping(t.TableName) FROM _SchemaSmith_Tables t WHERE t.NewTable = 1;
        CALL SchemaSmith_ConfirmAbsent(p_DatabaseName);
        DELETE po FROM SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_Tables t
            ON t.NewTable = 1
           AND ((po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'TABLE' COLLATE utf8mb4_unicode_ci
                 AND SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName)))
                OR (po.ObjectType COLLATE utf8mb4_unicode_ci IN ('INDEX', 'FOREIGN KEY', 'CHECK CONSTRAINT')
                    AND SUBSTRING(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName)) + 1, 1) = '.'
                    AND SchemaSmith_IdentifierKey(LEFT(po.ObjectName, CHAR_LENGTH(SchemaSmith_StripBacktickWrapping(t.TableName))))
                        = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(t.TableName))))
        WHERE SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName);

        -- Step 1: Create new tables (with non-generated columns only)
        -- INTRINSIC — left as a cursor. Each new table is a distinct standalone CREATE TABLE
        -- statement (not an ALTER clause), so there is nothing to fold into a single multi-clause
        -- statement, and MySQL PREPARE only accepts one statement at a time.
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing tables');
        SET v_Done = FALSE;
        OPEN cur_NewTables;

        create_tables_loop: LOOP
            FETCH cur_NewTables INTO v_StatusTableName, v_StatusVariant, v_Sql, v_CompressionClause;
            IF v_Done THEN
                LEAVE create_tables_loop;
            END IF;

            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Create table ', v_StatusTableName,
                CASE WHEN COALESCE(v_StatusVariant, '') <> '' THEN CONCAT(' (variant: ', v_StatusVariant, ')') ELSE '' END));
            SET @exec_sql = v_Sql;
            PREPARE stmt FROM @exec_sql;
            SET v_NoPunchHole = 0;
            BEGIN
                -- MySQL refuses COMPRESSION, creating nothing, when the data directory's filesystem cannot punch
                -- holes (error 4029; Windows, for one). That is the server's environment rather than the package, so
                -- it goes through the unsupported-feature policy instead of failing the deploy outright.
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_CreateErrNo = MYSQL_ERRNO;
                    IF v_CreateErrNo <> 4029 OR v_CompressionClause = '' THEN
                        RESIGNAL;
                    END IF;
                    SET v_NoPunchHole = 1;
                END;
                -- Tests stand in for a filesystem without hole punching (every CI server has it) by raising the
                -- engine's own error, so the path below is the one a real 4029 takes.
                IF @schemasmith_no_punch_hole_override = 1 AND v_CompressionClause <> '' THEN
                    SIGNAL SQLSTATE 'HY000' SET MYSQL_ERRNO = 4029, MESSAGE_TEXT = 'Punch hole not supported (simulated)';
                END IF;
                EXECUTE stmt;
            END;
            IF v_NoPunchHole = 1 THEN
                DEALLOCATE PREPARE stmt;
                IF SchemaSmith_UnsupportedFeaturePolicy() = 'fail' THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Page compression needs a filesystem that supports hole punching (UnsupportedFeaturePolicy=fail): ',
                            SchemaSmith_StripBacktickWrapping(v_StatusTableName)));
                    SET @ss_msg = 'Page compression needs a filesystem that supports hole punching (UnsupportedFeaturePolicy=fail). See the run log.';
                    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
                END IF;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Table created without page compression (the server''s filesystem cannot punch holes - downgraded): ',
                        SchemaSmith_StripBacktickWrapping(v_StatusTableName)));
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                VALUES (CONNECTION_ID(), 'table without its COMPRESSION option', SchemaSmith_StripBacktickWrapping(v_StatusTableName), 'downgraded');
                -- The option list follows every column definition, so the clause is its last occurrence.
                SET @exec_sql = INSERT(v_Sql,
                                       CHAR_LENGTH(v_Sql) - LOCATE(REVERSE(v_CompressionClause), REVERSE(v_Sql)) - CHAR_LENGTH(v_CompressionClause) + 2,
                                       CHAR_LENGTH(v_CompressionClause), '');
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
            END IF;
            -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'table', SchemaSmith_StripBacktickWrapping(v_StatusTableName), 'created');
            DEALLOCATE PREPARE stmt;
        END LOOP;

        CLOSE cur_NewTables;

        -- Step 2: Add non-generated columns to existing tables
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Add missing columns to existing tables');
        CALL SchemaSmith_StageOnlineApply();
        CALL SchemaSmith_StageAddedColumnChecks(p_DatabaseName);
        CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Add column: ',
                      CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName,
                             ' ADD COLUMN ',
                             -- Match the exec below: strip WITHOUT SYSTEM VERSIONING on a not-yet-versioned table.
                             CASE WHEN ist.TABLE_TYPE = 'SYSTEM VERSIONED' THEN c.ColumnScript
                                  ELSE REPLACE(c.ColumnScript, ' WITHOUT SYSTEM VERSIONING', '') END,
                             COALESCE(op.Clause, ''), IF(ac.RowId IS NULL, '', ', ALGORITHM=COPY')),
                      CASE WHEN COALESCE(c.VariantName, '') <> '' THEN CONCAT(' (variant: ', c.VariantName, ')') ELSE '' END)
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_OnlineColumnPositions op ON op.TableName = c.TableName AND op.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_AddedColumnChecks ac ON ac.TableName = c.TableName AND ac.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = c.TableKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
        ORDER BY c.TableName, c.OrdinalPosition;

        -- Fold each table's missing-column adds into one multi-clause ALTER, materialize, execute.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AddColumnStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_AddColumnStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT,
                                                            TableName VARCHAR(128) COLLATE utf8mb4_bin, Mode VARCHAR(8), Form VARCHAR(16),
                                                            CopyRows TINYINT NOT NULL DEFAULT 0)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_AddColumnStmts (Stmt, TableName, Mode, CopyRows)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', c.TableName, ' ',
                      -- Strip WITHOUT SYSTEM VERSIONING from the ADD COLUMN clause when the target table is
                      -- not (yet) system-versioned: MariaDB refuses that clause on an ALTER ADD COLUMN
                      -- against a non-versioned table (ERROR 4124), which aborts the whole deploy for a table
                      -- that is only CONVERGING to versioned in this same run (STEP 7.5 of ModifiedTableQuench
                      -- adds the versioning AFTER this pass). The clause is valid inline on CREATE (unchanged)
                      -- and on ADD COLUMN against an already-versioned table (kept). The column's exclusion is
                      -- (re)applied post-versioning by ModifiedTableQuench's exclusion pass.
                      -- In declared order, each AFTER the one before it, so a column added ahead of another is there
                      -- when the later one names it (OnlineApply; no position under OFF, which appends as always).
                      GROUP_CONCAT(CONCAT('ADD COLUMN ',
                          CASE WHEN ist.TABLE_TYPE = 'SYSTEM VERSIONED' THEN c.ColumnScript
                               ELSE REPLACE(c.ColumnScript, ' WITHOUT SYSTEM VERSIONING', '') END,
                          COALESCE(op.Clause, ''))
                          ORDER BY c.OrdinalPosition, c.RowId SEPARATOR ', '),
                      IF(MAX(ac.RowId) IS NULL, '', ', ALGORITHM=COPY')),
               c.TableName, t.OnlineMode, IF(MAX(ac.RowId) IS NULL, 0, 1)
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_OnlineColumnPositions op ON op.TableName = c.TableName AND op.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_AddedColumnChecks ac ON ac.TableName = c.TableName AND ac.ColumnName = c.ColumnName
        LEFT JOIN _SchemaSmith_CatTables ist
            ON ist.TableKey = c.TableKey
        WHERE t.NewTable = 0
          AND c.NewColumn = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0)
        GROUP BY c.TableName, ist.TABLE_TYPE, t.OnlineMode;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_AddColumnStmts) INTO @v_addcol_id;
        WHILE @v_addcol_id IS NOT NULL DO
            SELECT Stmt, Mode, SchemaSmith_StripBacktickWrapping(TableName), CopyRows INTO @exec_sql, @ss_online_mode, @ss_online_table, @ss_copy_rows
              FROM _SchemaSmith_AddColumnStmts WHERE RowId = @v_addcol_id;
            CALL SchemaSmith_ExecuteOnline(@exec_sql, @ss_online_mode, 1, IF(@ss_copy_rows = 1, 2, 0), p_DatabaseName, @ss_online_table, @ss_online_form);
            UPDATE _SchemaSmith_AddColumnStmts SET Form = @ss_online_form WHERE RowId = @v_addcol_id;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_AddColumnStmts WHERE RowId > @v_addcol_id) INTO @v_addcol_id;
        END WHILE;

        -- Object-change audit (#243 E5): one row per physical column added to an existing table.
        -- Set-based over temp tables only (no INFORMATION_SCHEMA — not the #337 segfault shape).
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
        SELECT CONNECTION_ID(), 'column', CONCAT(SchemaSmith_StripBacktickWrapping(c.TableName), '.', SchemaSmith_StripBacktickWrapping(c.ColumnName)), 'created', s.Form
        FROM _SchemaSmith_Columns c
        INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
        LEFT JOIN _SchemaSmith_AddColumnStmts s ON s.TableName = c.TableName
        WHERE t.NewTable = 0
          AND c.NewColumn = 1
          AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
          AND NOT (c.IsAutoIncrement = 0 AND c.DefaultValue IS NOT NULL AND TRIM(c.DefaultValue) LIKE '(%' AND SchemaSmith_SupportsDefaultExpression() = 0);
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AddColumnStmts;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_OnlineColumnPositions;

    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AddedColumnChecks;

END//

DELIMITER ;
