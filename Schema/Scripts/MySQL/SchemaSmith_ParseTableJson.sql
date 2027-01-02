-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_ParseTableJson//

CREATE PROCEDURE SchemaSmith_ParseTableJson(
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_TableDefinitions LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    -- Loop counters for the JSON_EXTRACT-based shred of p_TableDefinitions (MySQL 5.7 / MariaDB 10.2
    -- compatible replacement for JSON_TABLE, which does not exist on those versions). One outer/inner
    -- counter pair per JSON_TABLE call this procedure used to make; grouped here because MySQL requires
    -- all DECLAREs at the top of the BEGIN block, before any executable statement.
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_TblCnt INT;
    DECLARE v_TblIdx INT;
    DECLARE v_ColOuterCnt INT;
    DECLARE v_ColOuterIdx INT;
    DECLARE v_ColInnerCnt INT;
    DECLARE v_ColInnerIdx INT;
    DECLARE v_IxOuterCnt INT;
    DECLARE v_IxOuterIdx INT;
    DECLARE v_IxInnerCnt INT;
    DECLARE v_IxInnerIdx INT;
    DECLARE v_FkOuterCnt INT;
    DECLARE v_FkOuterIdx INT;
    DECLARE v_FkInnerCnt INT;
    DECLARE v_FkInnerIdx INT;
    DECLARE v_ChkOuterCnt INT;
    DECLARE v_ChkOuterIdx INT;
    DECLARE v_ChkInnerCnt INT;
    DECLARE v_ChkInnerIdx INT;
    DECLARE v_FtOuterCnt INT;
    DECLARE v_FtOuterIdx INT;
    DECLARE v_FtInnerCnt INT;
    DECLARE v_FtInnerIdx INT;
    DECLARE v_PdOuterCnt INT;
    DECLARE v_PdOuterIdx INT;
    DECLARE v_PdInnerCnt INT;
    DECLARE v_PdInnerIdx INT;

    -- Parse JSON table definitions into temporary tables for MySQL
    -- These temp tables persist in the session and are used by
    -- SchemaSmith_MissingTableAndColumnQuench, SchemaSmith_ModifiedTableQuench, and SchemaSmith_MissingIndexesAndConstraintsQuench

    -- Drop existing temp tables if they exist
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Tables;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Columns;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Indexes;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ForeignKeys;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CheckConstraints;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FullTextIndexes;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Partitions;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Periods;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse table definitions');

    -- Parse Tables from JSON
    -- RowId is the synthetic primary key so the per-row ShouldApply UPDATE below can target
    -- exactly the source row whose expression evaluated false. Without it, two table entries
    -- sharing a Name with mutually exclusive ShouldApply would either collide on the natural-key
    -- PRIMARY KEY (TableName) at INSERT time or silently mark both rows ShouldApply=0 at UPDATE
    -- time. TableName remains an indexed lookup column but is no longer the uniqueness constraint.
    CREATE TEMPORARY TABLE _SchemaSmith_Tables (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        -- Where the declaration is in the JSON array, which is how its columns, indexes and the rest are read for it alone.
        JsonIndex INT DEFAULT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys (SchemaSmith_IdentifierKey of the unwrapped name), filled once after the parse. Every comparison
        -- with the catalog goes through these; DDL keeps the declared spelling in TableName.
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        OldNameKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        -- The name the table has on the server now: OldName's where a rename is still to come, '' where a rename frees the name.
        LiveTableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        -- NULL when omitted: a new table is created InnoDB, an existing one keeps its engine (as Partitioning,
        -- RowFormat and Tablespace treat an omitted value). Defaulted here, ALTER ... ENGINE = InnoDB converted a
        -- MEMORY, Aria or MyISAM table nobody asked to convert.
        Engine VARCHAR(50) DEFAULT NULL,
        Collation VARCHAR(100) DEFAULT NULL,
        CharacterSet VARCHAR(50) DEFAULT NULL,
        OldName VARCHAR(128) DEFAULT NULL,
        RowFormat VARCHAR(20) DEFAULT NULL,
        Compression VARCHAR(20) DEFAULT NULL,
        KeyBlockSize INT DEFAULT NULL,
        PageCompressed TINYINT DEFAULT 0,
        PageCompressionLevel INT DEFAULT NULL,
        Encryption VARCHAR(1) DEFAULT NULL,
        Encrypted TINYINT DEFAULT NULL,
        EncryptionKeyId INT DEFAULT NULL,
        -- The InnoDB general tablespace this table is placed in (F2b), MySQL only. Placement, applied only
        -- at CREATE -- an existing table whose declared value disagrees with what is deployed is refused
        -- by ModifiedTableQuench (STEP -0.4), never converged. 64 chars matches MySQL's own identifier
        -- ceiling, which a general tablespace name is subject to.
        Tablespace VARCHAR(64) DEFAULT NULL,
        -- The filesystem directory this table's InnoDB data file is placed in (F2c), both engines.
        -- Placement, applied only at CREATE -- an existing table whose declared value disagrees with what
        -- is deployed is refused by ModifiedTableQuench, never converged. 512 chars matches the OUT param
        -- width on SchemaSmith_TableDataDirectory, itself sized to a comfortable filesystem-path ceiling.
        DataDirectory VARCHAR(512) DEFAULT NULL,
        -- Partitioning (#partitioning, K3). Flat on the table rather than a child table because there is at
        -- most ONE of each per table; the per-partition list lives in _SchemaSmith_Partitions below.
        PartitionMethod VARCHAR(20) DEFAULT NULL,
        PartitionExpression TEXT DEFAULT NULL,
        PartitionCount INT DEFAULT NULL,
        PartitionKeyAlgorithm TINYINT DEFAULT NULL,
        SubpartitionMethod VARCHAR(20) DEFAULT NULL,
        SubpartitionExpression TEXT DEFAULT NULL,
        SubpartitionCount INT DEFAULT NULL,
        SystemTimeInterval VARCHAR(64) DEFAULT NULL,
        SystemTimeStarts VARCHAR(32) DEFAULT NULL,
        SystemTimeLimit BIGINT DEFAULT NULL,
        SystemTimeAuto TINYINT NOT NULL DEFAULT 0,
        -- Set once the partition list is parsed: the CREATE needs to know whether one exists, and a statement cannot
        -- read _SchemaSmith_Partitions twice (1137).
        HasPartitionList TINYINT NOT NULL DEFAULT 0,
        AutoIncrementValue BIGINT UNSIGNED DEFAULT NULL,
        -- MySQL's table comment ceiling is 2048 characters (COLUMN_COMMENT/COLUMN varies -- see the
        -- Columns/Indexes temp tables below). No pre-validation against that limit: an over-long
        -- comment is left for the engine's own error at CREATE/ALTER time (matching this codebase's
        -- existing convention for engine-enforced limits elsewhere).
        -- Filled from Description, or from Comment, the pre-2.8 spelling the package may still use.
        Comment VARCHAR(2048) DEFAULT NULL,
        NewTable TINYINT DEFAULT 0,
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        AutoIncrementKeyClause TEXT DEFAULT NULL,
        -- The AUTO_INCREMENT column the clause above keys, when the primary key does not lead with it.
        AutoIncrementColumn VARCHAR(128) DEFAULT NULL,
        DropColumnsRemovedFromProduct TINYINT DEFAULT NULL,
        DropForeignKeysRemovedFromProduct TINYINT DEFAULT NULL,
        DropCheckConstraintsRemovedFromProduct TINYINT DEFAULT NULL,
        DropPeriodsRemovedFromProduct TINYINT DEFAULT NULL,
        DropIndexesRemovedFromProduct TINYINT DEFAULT NULL,
        -- RebuildPolicy resolves MOST-SPECIFIC-WINS on the WHOLE object (ProductQuench.ResolveCascadedPolicy),
        -- so the apply side needs the SENTINEL -- did this table declare a policy at all? -- and not just
        -- the field values. A table declaring only { "Mode": "ALWAYS" } must not inherit a product-level
        -- Threshold, which a per-field COALESCE against the passed-in tier would graft on.
        RebuildPolicyMode VARCHAR(20) DEFAULT NULL,
        RebuildPolicyThreshold INT DEFAULT NULL,
        RebuildPolicyOnOrderMismatch TINYINT DEFAULT NULL,
        RebuildPolicySpecified TINYINT DEFAULT 0,
        PreventDrop TINYINT DEFAULT 0,
        -- F1S1: table-level system versioning (MariaDB WITH SYSTEM VERSIONING). Read here so a new
        -- table's CREATE can emit the clause. An EXISTING table's versioning IS converged, by
        -- ModifiedTableQuench STEP 7.5 -- which reads this same flag -- so this is not a NewTable = 1
        -- value. (It said it was: that was true when written and stopped being true when 7.5 shipped.)
        IsSystemVersioned TINYINT DEFAULT 0,
        -- OnlineApply: the table's own value (OFF, PREFER, REQUIRE; NULL inherits the deploy's), and OnlineMode, the one
        -- in force, which SchemaSmith_StageOnlineApply resolves once NewTable is known.
        OnlineApply VARCHAR(8) DEFAULT NULL,
        OnlineMode VARCHAR(8) NOT NULL DEFAULT 'OFF',
        KEY ix_tables_name (TableName),
        KEY ix_tables_key (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- First, insert all tables from JSON with NewTable = 0 (assume existing)
    -- The NOT EXISTS check against INFORMATION_SCHEMA is done separately via UPDATE
    -- to avoid a MySQL optimizer issue where correlated subqueries with function calls
    -- inside JSON_TABLE context don't re-evaluate correctly for all rows.
    SET v_TblCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_TblIdx = 0;
    WHILE v_TblIdx < v_TblCnt DO
        IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Name'))) IS NOT NULL THEN
            INSERT INTO _SchemaSmith_Tables (JsonIndex, TableName, Engine, Collation, CharacterSet, OldName, RowFormat, Compression, KeyBlockSize, PageCompressed, PageCompressionLevel, Encryption, Encrypted, EncryptionKeyId, Tablespace, DataDirectory, PartitionMethod, PartitionExpression, PartitionCount, PartitionKeyAlgorithm, SubpartitionMethod, SubpartitionExpression, SubpartitionCount, SystemTimeInterval, SystemTimeStarts, SystemTimeLimit, SystemTimeAuto, AutoIncrementValue, Comment, NewTable, ShouldApply, ShouldApplyExpression, VariantName, DropColumnsRemovedFromProduct, DropForeignKeysRemovedFromProduct, DropCheckConstraintsRemovedFromProduct, DropPeriodsRemovedFromProduct, DropIndexesRemovedFromProduct, RebuildPolicyMode, RebuildPolicyThreshold, RebuildPolicyOnOrderMismatch, RebuildPolicySpecified, PreventDrop, IsSystemVersioned, OnlineApply)
            SELECT
                v_TblIdx AS JsonIndex,
                SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Name')))) AS TableName,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Engine')))), '') AS Engine,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Collation')))), '') AS Collation,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].CharacterSet')))), '') AS CharacterSet,
                -- #375: a blank/whitespace OldName means "no rename" -> NULL, not a manufactured `` backtick pair.
                -- Otherwise the OldName IS NOT NULL rename guards fire and two empty-OldName tables collide on
                -- _SchemaSmith_TableRenames.PRIMARY (OldTableName = '') on the second deploy.
                SchemaSmith_SafeBacktickWrap(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].OldName')))), '')) AS OldName,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].RowFormat')))), '') AS RowFormat,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Compression')))), '') AS Compression,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].KeyBlockSize'))) AS KeyBlockSize,
                COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].PageCompressed'))), 0) AS PageCompressed,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].PageCompressionLevel'))) AS PageCompressionLevel,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Encryption')))), '') AS Encryption,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Encrypted'))) AS Encrypted,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].EncryptionKeyId'))) AS EncryptionKeyId,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Tablespace')))), '') AS Tablespace,
                -- Strip a trailing '/' on the DECLARED value so it matches SchemaSmith_TableDataDirectory's
                -- deployed read, which normalizes it off (both engines). Without this, a declared '/x/'
                -- compares unequal to the deployed '/x' and the move-refuse fires on every redeploy forever.
                NULLIF(TRIM(TRAILING '/' FROM TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DataDirectory'))))), '') AS DataDirectory,
                UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.Method')))), '')) AS PartitionMethod,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.Expression')))), '') AS PartitionExpression,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.PartitionCount'))) AS PartitionCount,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.KeyAlgorithm'))) AS PartitionKeyAlgorithm,
                UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.Subpartitioning.Method')))), '')) AS SubpartitionMethod,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.Subpartitioning.Expression')))), '') AS SubpartitionExpression,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.Subpartitioning.Count'))) AS SubpartitionCount,
                UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.SystemTime.Interval')))), '')) AS SystemTimeInterval,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.SystemTime.StartsAt')))), '') AS SystemTimeStarts,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.SystemTime.Limit'))) AS SystemTimeLimit,
                COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Partitioning.SystemTime.Auto'))), 0) AS SystemTimeAuto,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].AutoIncrementValue'))) AS AutoIncrementValue,
                COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Description'))),
                         SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].Comment')))) AS Comment,
                0 AS NewTable,
                1 AS ShouldApply,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].VariantName')))), '') AS VariantName,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DropColumnsRemovedFromProduct'))) AS DropColumnsRemovedFromProduct,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DropForeignKeysRemovedFromProduct'))) AS DropForeignKeysRemovedFromProduct,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DropCheckConstraintsRemovedFromProduct'))) AS DropCheckConstraintsRemovedFromProduct,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DropPeriodsRemovedFromProduct'))) AS DropPeriodsRemovedFromProduct,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].DropIndexesRemovedFromProduct'))) AS DropIndexesRemovedFromProduct,
                NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].RebuildPolicy.Mode')))), '') AS RebuildPolicyMode,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].RebuildPolicy.Threshold'))) AS RebuildPolicyThreshold,
                SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].RebuildPolicy.OnOrderMismatch'))) AS RebuildPolicyOnOrderMismatch,
                -- The sentinel tests the value's TYPE, not mere path presence. JSON_CONTAINS_PATH would
                -- answer 1 for '"RebuildPolicy": null' -- which is exactly what an UNDECLARED policy
                -- serializes to -- and that would stop the product- or environment-level policy from
                -- applying. JSON_TYPE returns 'NULL' there and SQL NULL when the path is absent entirely,
                -- so both fall out as 0.
                COALESCE(JSON_TYPE(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].RebuildPolicy'))) = 'OBJECT', 0) AS RebuildPolicySpecified,
                COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].PreventDrop'))), 0) AS PreventDrop,
                COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].IsSystemVersioned'))), 0) AS IsSystemVersioned,
                UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_TblIdx, '].OnlineApply')))), '')) AS OnlineApply;
        END IF;
        SET v_TblIdx = v_TblIdx + 1;
    END WHILE;

    -- A table's own gate is settled before anything is read for it. Left to the end, the parts of two variants of one
    -- table were read under one name, and the variant that does not apply took the other's with it.
    SET @_ssa_row_id = 0;
    ssa_table_loop: LOOP
        SELECT RowId, CONCAT('DELETE FROM _SchemaSmith_Tables WHERE RowId = ', RowId, ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
          INTO @_ssa_row_id, @_ssa_eval_sql
        FROM _SchemaSmith_Tables WHERE RowId > @_ssa_row_id AND TRIM(ShouldApplyExpression) <> ''
        ORDER BY RowId LIMIT 1;
        IF ROW_COUNT() = 0 THEN LEAVE ssa_table_loop; END IF;
        PREPARE _ssa_stmt FROM @_ssa_eval_sql;
        EXECUTE _ssa_stmt;
        DEALLOCATE PREPARE _ssa_stmt;
    END LOOP;

    UPDATE _SchemaSmith_Tables
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           OldNameKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(OldName));

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Identify new tables');

    -- Snapshot existing tables into a temp table to avoid MySQL optimizer issues
    -- with correlated NOT EXISTS subqueries against INFORMATION_SCHEMA.
    -- The optimizer can cache/materialize INFORMATION_SCHEMA results incorrectly
    -- when used in correlated subqueries (both in JSON_TABLE and UPDATE contexts).
    CALL SchemaSmith_SnapshotCatalogTables(p_DatabaseName);
    CALL SchemaSmith_PlanTableRenames();
    UPDATE _SchemaSmith_Tables t
      LEFT JOIN _SchemaSmith_TableRenameReady r ON r.RowId = t.RowId
      LEFT JOIN _SchemaSmith_TableNamesReused u ON u.RowId = t.RowId
       SET t.LiveTableKey = CASE WHEN r.RowId IS NOT NULL THEN t.OldNameKey WHEN u.RowId IS NOT NULL THEN '' ELSE t.TableKey END;

    -- A table the package leaves Encrypted out of keeps its encryption and its key; false takes the encryption off.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    SELECT CONNECTION_ID(),
           CASE WHEN t.Encrypted IS NULL
                THEN CONCAT('  WARNING: Kept encryption on ', SchemaSmith_StripBacktickWrapping(t.TableName),
                            ': the package does not set it. "Encrypted": true declares it, "Encrypted": false switches it off')
                ELSE CONCAT('  WARNING: Switching encryption off on ', SchemaSmith_StripBacktickWrapping(t.TableName),
                            ', as the package declares: its data is written unencrypted') END
      FROM _SchemaSmith_Tables t
      JOIN _SchemaSmith_CatTables ct ON ct.TableKey = t.LiveTableKey
     WHERE COALESCE(t.Encrypted, 0) = 0 AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ct.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')) AS BINARY) = CAST('YES' AS BINARY)
       AND VERSION() LIKE '%MariaDB%';
    UPDATE _SchemaSmith_Tables t
      JOIN _SchemaSmith_CatTables ct ON ct.TableKey = t.LiveTableKey
       SET t.Encrypted = 1, t.EncryptionKeyId = COALESCE(t.EncryptionKeyId, SchemaSmith_CreateOption(ct.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'))
     WHERE t.Encrypted IS NULL AND CAST(UPPER(COALESCE(SchemaSmith_CreateOption(ct.CREATE_OPTIONS, 'ENCRYPTED'), 'NO')) AS BINARY) = CAST('YES' AS BINARY);
    UPDATE _SchemaSmith_Tables SET Encrypted = 0 WHERE Encrypted IS NULL;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingTables;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingTables (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT IGNORE INTO _SchemaSmith_ExistingTables (TableKey)
    SELECT TableKey FROM _SchemaSmith_CatTables
    -- MariaDB reports a system-versioned table as 'SYSTEM VERSIONED', not 'BASE TABLE'. This list is
    -- what sets NewTable = 1, so filtering on 'BASE TABLE' alone made such a table look new and the
    -- deploy issued a CREATE for a table that already exists. Managing the versioning attribute is a
    -- separate feature; being able to see the table at all is not.
    WHERE TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED');

    -- Now set NewTable = 1 for tables not found in snapshot
    UPDATE _SchemaSmith_Tables t
    SET t.NewTable = 1
    WHERE NOT EXISTS (
        SELECT 1 FROM _SchemaSmith_ExistingTables et
        WHERE et.TableKey = t.TableKey
        OR (t.OldName IS NOT NULL AND et.TableKey = t.OldNameKey)
    );

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingTables;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse columns');

    -- Parse Columns from JSON
    -- RowId is the synthetic primary key (see _SchemaSmith_Tables above). The natural key
    -- (TableName, ColumnName) becomes a regular index for lookup performance. Two same-named
    -- column entries with mutually exclusive ShouldApply expressions can now coexist in
    -- _SchemaSmith_Columns until ShouldApply DELETE removes the one whose expression evaluates false.
    CREATE TEMPORARY TABLE _SchemaSmith_Columns (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys, filled once after the parse: the table's through SchemaSmith_IdentifierKey, the column's and
        -- OldName's through SchemaSmith_NameKeyCI, because the engine compares column names case-insensitively.
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        OldNameKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        -- Where the column is on the server now, as for the table's.
        LiveTableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        LiveColumnKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        OrdinalPosition INT NOT NULL DEFAULT 0,
        DataType VARCHAR(100) NOT NULL,
        IsNullable TINYINT DEFAULT 1,
        NullableDeclared TINYINT DEFAULT 1,
        DefaultValue TEXT DEFAULT NULL,
        -- Independent of DefaultValue: DEFAULT governs INSERT-time initialization, this governs
        -- UPDATE-time refresh. 30 chars comfortably covers 'CURRENT_TIMESTAMP(6)' (the max fractional
        -- precision) with room to spare.
        OnUpdateCurrentTimestamp VARCHAR(30) DEFAULT NULL,
        IsAutoIncrement TINYINT DEFAULT 0,
        GeneratedExpression TEXT DEFAULT NULL,
        GeneratedType VARCHAR(10) DEFAULT NULL,
        -- MariaDB only: a column-level CHECK, named after the column by the engine. NULL on MySQL, whose model has no such key.
        CheckExpression TEXT DEFAULT NULL,
        -- The comparison's view of DataType and CheckExpression. On MariaDB a declared JSON is the engine's longtext with
        -- the json_valid check it adds itself, so the live column is compared with that shape while ColumnScript keeps
        -- the declared JSON; everywhere else these are the declared values.
        CompareDataType VARCHAR(100) DEFAULT NULL,
        CompareCheckExpression TEXT DEFAULT NULL,
        -- MariaDB: a check of the column's own that the package does not declare and the deploy keeps (ModifiedTableQuench).
        KeptCheck TEXT DEFAULT NULL,
        -- 1 when the check kept under the column's name is the table's, which no column definition carries.
        KeptTableCheck TINYINT NOT NULL DEFAULT 0,
        CharacterSet VARCHAR(50) DEFAULT NULL,
        Collation VARCHAR(100) DEFAULT NULL,
        -- 1 when a generated column's declared collation was dropped because the server rejects COLLATE there.
        CollateSkipped TINYINT DEFAULT 0,
        IsInvisible TINYINT DEFAULT 0,
        IsWithoutSystemVersioning TINYINT DEFAULT 0,
        -- MariaDB: a declared system-time period column, 'ROWSTART' or 'ROWEND' (GeneratedAlways). NULL otherwise.
        SystemTimeRole VARCHAR(10) DEFAULT NULL,
        Srid INT DEFAULT NULL,
        -- MySQL's column comment ceiling is 1024 characters. No pre-validation -- see the Tables
        -- temp table Comment column above for the same convention.
        Comment VARCHAR(1024) DEFAULT NULL,
        OldName VARCHAR(128) DEFAULT NULL,
        NewColumn TINYINT DEFAULT 0,
        ColumnScript TEXT DEFAULT NULL,
        DependencyLevel INT DEFAULT 0,
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_columns_table_name (TableName, ColumnName),
        KEY ix_columns_key (TableKey, ColumnKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_ColOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_ColOuterIdx = 0;
    WHILE v_ColOuterIdx < v_ColOuterCnt DO
        SET v_ColInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns'))), 0);
        SET v_ColInnerIdx = 0;
        WHILE v_ColInnerIdx < v_ColInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_ColOuterIdx) THEN
                INSERT INTO _SchemaSmith_Columns (
                    TableName, ColumnName, OrdinalPosition, DataType, IsNullable, NullableDeclared, DefaultValue, OnUpdateCurrentTimestamp,
                    IsAutoIncrement, GeneratedExpression, GeneratedType, CheckExpression,
                    CharacterSet, Collation, IsInvisible, IsWithoutSystemVersioning, SystemTimeRole, Srid, Comment, OldName, NewColumn, ShouldApply, ShouldApplyExpression, VariantName
                )
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Name')))) AS ColumnName,
                    v_ColInnerIdx + 1 AS OrdinalPosition,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].DataType'))) AS DataType,
                    -- An omitted Nullable is false, as it is in the model and on every other engine. The deploy used to
                    -- send the key on every column, so this default never ran for the product; it does now that an
                    -- omitted Nullable stays omitted, and reading it as nullable would loosen every such column.
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Nullable'))), 0) AS IsNullable,
                    JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Nullable')) IS NOT NULL AS NullableDeclared,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Default'))) AS DefaultValue,
                    -- UPPER so a hand-authored lower-case 'current_timestamp(3)' compares equal to the
                    -- canonical form SchemaSmith_ColumnOnUpdateClause extracts from a live target.
                    UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].OnUpdateCurrentTimestamp')))), '')) AS OnUpdateCurrentTimestamp,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].AutoIncrement'))), 0) AS IsAutoIncrement,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].GenerationExpression'))) AS GeneratedExpression,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Generated'))) AS GeneratedType,
                    SchemaSmith_CleanCheckClause(
                        NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].CheckExpression')))), '')) AS CheckExpression,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].CharacterSet'))) AS CharacterSet,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Collation'))) AS Collation,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Invisible'))), 0) AS IsInvisible,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].WithoutSystemVersioning'))), 0) AS IsWithoutSystemVersioning,
                    CASE UPPER(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].GeneratedAlways')))))
                         WHEN 'ROWSTART' THEN 'ROWSTART' WHEN 'ROWEND' THEN 'ROWEND' END AS SystemTimeRole,
                    SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Srid'))) AS Srid,
                    COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Description'))),
                         SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].Comment')))) AS Comment,
                    -- #375: blank/whitespace OldName -> NULL (no rename), same as the table-level OldName above.
                    SchemaSmith_SafeBacktickWrap(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].OldName')))), '')) AS OldName,
                    0 AS NewColumn,
                    1 AS ShouldApply,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ColOuterIdx, '].Columns[', v_ColInnerIdx, '].VariantName')))), '') AS VariantName;
            END IF;
            SET v_ColInnerIdx = v_ColInnerIdx + 1;
        END WHILE;
        SET v_ColOuterIdx = v_ColOuterIdx + 1;
    END WHILE;

    UPDATE _SchemaSmith_Columns
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           ColumnKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(ColumnName)),
           OldNameKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(OldName));

    -- =========================================================================
    -- DATA-TYPE SYNONYM NORMALIZATION (parity with PostgreSQL)
    -- =========================================================================
    -- Every engine has type synonyms, and the catalog reports the BASE name whatever the package
    -- declared. A column authored INTEGER is reported int, so the comparison saw a difference that
    -- was not one and drop/recreated the column on EVERY quench. PostgreSQL has had this mapping
    -- since its parse step; MySQL and MariaDB had case folding and no mapping at all.
    --
    -- Applied HERE, at parse time, for the same reason PostgreSQL does: the authored side is
    -- normalized once, before anything compares, rather than at each of the eight comparison sites.
    -- The catalog side needs nothing -- it is already canonical.
    --
    -- MEASURED, NOT ASSUMED. Each mapping below is what the engine itself reports back for a column
    -- declared with the synonym, probed on MySQL 8.0 and MariaDB 11.4 (identical on both):
    --
    --     INTEGER -> int        DEC(10,2)     -> decimal(10,2)   BOOL    -> tinyint(1)
    --     FIXED   -> decimal    NUMERIC(10,2) -> decimal(10,2)   BOOLEAN -> tinyint(1)
    --     CHARACTER VARYING(50) -> varchar(50)                   CHARACTER(10) -> char(10)
    --
    -- NATIONAL CHARACTER is DELIBERATELY NOT MAPPED even though it also reports char(n): it carries
    -- an implied character set, and collapsing it to CHAR would make a genuine charset difference
    -- compare equal. A false no-change is worse than the churn this removes.
    --
    -- The parenthesised part is never touched -- only the leading keyword is rewritten -- which is the
    -- same trap SchemaSmith_UpperDataType exists for: a naive rewrite turns enum('web') into
    -- ENUM('WEB') and silently changes the column's allowed values. Ordering matters below:
    -- CHARACTER VARYING must be tested before CHARACTER, or the prefix match eats it.
    UPDATE _SchemaSmith_Columns
    SET DataType =
        CASE
            WHEN UPPER(TRIM(DataType)) = 'INTEGER' THEN 'INT'
            WHEN UPPER(TRIM(DataType)) = 'BOOL' THEN 'TINYINT(1)'
            WHEN UPPER(TRIM(DataType)) = 'BOOLEAN' THEN 'TINYINT(1)'
            WHEN UPPER(TRIM(DataType)) LIKE 'CHARACTER VARYING%'
                 THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('CHARACTER VARYING') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'CHARACTER%'
                 THEN CONCAT('CHAR', SUBSTRING(TRIM(DataType), LENGTH('CHARACTER') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NUMERIC%'
                 THEN CONCAT('DECIMAL', SUBSTRING(TRIM(DataType), LENGTH('NUMERIC') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'FIXED%'
                 THEN CONCAT('DECIMAL', SUBSTRING(TRIM(DataType), LENGTH('FIXED') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'DEC(%' OR UPPER(TRIM(DataType)) LIKE 'DEC %' OR UPPER(TRIM(DataType)) = 'DEC'
                 THEN CONCAT('DECIMAL', SUBSTRING(TRIM(DataType), LENGTH('DEC') + 1))
            ELSE DataType
        END
    WHERE DataType IS NOT NULL;

    -- More synonyms, measured the same way (MySQL 8.0.45 and MariaDB 11.4.12 agree except where noted):
    --     REAL -> double (float under REAL_AS_FLOAT)   DOUBLE PRECISION -> double   FLOAT4 -> float   FLOAT8 -> double
    --     INT1 -> tinyint  INT2 -> smallint  INT3, MIDDLEINT -> mediumint  INT4 -> int  INT8 -> bigint
    --     LONG, LONG VARCHAR -> mediumtext   LONG VARBINARY -> mediumblob
    --     GEOMETRYCOLLECTION -> geomcollection on MySQL 8.0+; MariaDB and 5.7 report geometrycollection
    -- Only the keyword is rewritten, by the same keyword-then-rest split as above. The national types
    -- (NVARCHAR, NCHAR, NATIONAL CHAR/VARCHAR, NCHAR VARCHAR) report varchar/char in utf8mb3, so they fold to
    -- VARCHAR/CHAR AND take that character set when none is declared: comparing them as plain VARCHAR would
    -- call a latin1 column equal to a declared NVARCHAR one.
    UPDATE _SchemaSmith_Columns
    SET CharacterSet = 'utf8mb3'
    WHERE (CharacterSet IS NULL OR TRIM(CharacterSet) = '')
      AND (UPPER(TRIM(DataType)) LIKE 'NATIONAL %' OR UPPER(TRIM(DataType)) LIKE 'NVARCHAR%' OR UPPER(TRIM(DataType)) LIKE 'NCHAR%');

    UPDATE _SchemaSmith_Columns
    SET DataType =
        CASE
            WHEN UPPER(TRIM(DataType)) LIKE 'DOUBLE PRECISION%' THEN CONCAT('DOUBLE', SUBSTRING(TRIM(DataType), LENGTH('DOUBLE PRECISION') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'LONG VARBINARY%' THEN CONCAT('MEDIUMBLOB', SUBSTRING(TRIM(DataType), LENGTH('LONG VARBINARY') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'LONG VARCHAR%' THEN CONCAT('MEDIUMTEXT', SUBSTRING(TRIM(DataType), LENGTH('LONG VARCHAR') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NATIONAL CHARACTER VARYING%' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NATIONAL CHARACTER VARYING') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NATIONAL CHAR VARYING%' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NATIONAL CHAR VARYING') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NATIONAL VARCHAR%' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NATIONAL VARCHAR') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NATIONAL CHARACTER%' THEN CONCAT('CHAR', SUBSTRING(TRIM(DataType), LENGTH('NATIONAL CHARACTER') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NATIONAL CHAR%' THEN CONCAT('CHAR', SUBSTRING(TRIM(DataType), LENGTH('NATIONAL CHAR') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NCHAR VARCHAR%' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NCHAR VARCHAR') + 1))
            WHEN UPPER(TRIM(DataType)) LIKE 'NCHAR VARYING%' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NCHAR VARYING') + 1))
            ELSE
                CASE UPPER(SUBSTRING_INDEX(SUBSTRING_INDEX(TRIM(DataType), '(', 1), ' ', 1))
                    WHEN 'REAL' THEN CONCAT(IF(@@SESSION.sql_mode LIKE '%REAL_AS_FLOAT%', 'FLOAT', 'DOUBLE'), SUBSTRING(TRIM(DataType), LENGTH('REAL') + 1))
                    WHEN 'FLOAT4' THEN CONCAT('FLOAT', SUBSTRING(TRIM(DataType), LENGTH('FLOAT4') + 1))
                    WHEN 'FLOAT8' THEN CONCAT('DOUBLE', SUBSTRING(TRIM(DataType), LENGTH('FLOAT8') + 1))
                    WHEN 'INT1' THEN CONCAT('TINYINT', SUBSTRING(TRIM(DataType), LENGTH('INT1') + 1))
                    WHEN 'INT2' THEN CONCAT('SMALLINT', SUBSTRING(TRIM(DataType), LENGTH('INT2') + 1))
                    WHEN 'INT3' THEN CONCAT('MEDIUMINT', SUBSTRING(TRIM(DataType), LENGTH('INT3') + 1))
                    WHEN 'MIDDLEINT' THEN CONCAT('MEDIUMINT', SUBSTRING(TRIM(DataType), LENGTH('MIDDLEINT') + 1))
                    WHEN 'INT4' THEN CONCAT('INT', SUBSTRING(TRIM(DataType), LENGTH('INT4') + 1))
                    WHEN 'INT8' THEN CONCAT('BIGINT', SUBSTRING(TRIM(DataType), LENGTH('INT8') + 1))
                    WHEN 'LONG' THEN CONCAT('MEDIUMTEXT', SUBSTRING(TRIM(DataType), LENGTH('LONG') + 1))
                    WHEN 'NVARCHAR' THEN CONCAT('VARCHAR', SUBSTRING(TRIM(DataType), LENGTH('NVARCHAR') + 1))
                    WHEN 'NCHAR' THEN CONCAT('CHAR', SUBSTRING(TRIM(DataType), LENGTH('NCHAR') + 1))
                    WHEN 'GEOMETRYCOLLECTION' THEN
                        IF(VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 800,
                           CONCAT('GEOMCOLLECTION', SUBSTRING(TRIM(DataType), LENGTH('GEOMETRYCOLLECTION') + 1)), DataType)
                    WHEN 'GEOMCOLLECTION' THEN
                        IF(VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 800,
                           DataType, CONCAT('GEOMETRYCOLLECTION', SUBSTRING(TRIM(DataType), LENGTH('GEOMCOLLECTION') + 1)))
                    ELSE DataType
                END
        END
    WHERE DataType IS NOT NULL;

    -- ENUM/SET members lose trailing spaces when the column is created.
    UPDATE _SchemaSmith_Columns
    SET DataType = SchemaSmith_TrimEnumMembers(DataType)
    WHERE UPPER(TRIM(DataType)) LIKE 'ENUM%' OR UPPER(TRIM(DataType)) LIKE 'SET%';

    -- The BINARY attribute on a character type (VARCHAR(10) BINARY) is the character set's _bin collation, and is
    -- stored and reported as that: the attribute is not in the reported type. It is written that way here, in the
    -- character set the column ends up in -- its own, else its table's (declared, else as deployed), else the
    -- database's. An explicit Collation wins, as the engine lets it.
    UPDATE _SchemaSmith_Columns c
      JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
    SET c.Collation = CONCAT(COALESCE(NULLIF(TRIM(c.CharacterSet), ''),
                                      NULLIF(TRIM(t.CharacterSet), ''),
                                      (SELECT co.CHARACTER_SET_NAME FROM information_schema.COLLATIONS co WHERE co.COLLATION_NAME = TRIM(t.Collation) LIMIT 1),
                                      (SELECT co.CHARACTER_SET_NAME FROM information_schema.TABLES it
                                         JOIN information_schema.COLLATIONS co ON co.COLLATION_NAME = it.TABLE_COLLATION
                                        WHERE it.TABLE_SCHEMA = p_DatabaseName AND SchemaSmith_IdentifierKey(it.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName) /*M! AND (@@lower_case_table_names = 2 OR it.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_DatabaseName, LOWER(p_DatabaseName)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR it.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(it.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND it.TABLE_NAME = SchemaSmith_StripBacktickWrapping(c.TableName) LIMIT 1),
                                      (SELECT DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = p_DatabaseName LIMIT 1)),
                             '_bin'),
        c.DataType = TRIM(LEFT(TRIM(c.DataType), CHAR_LENGTH(TRIM(c.DataType)) - CHAR_LENGTH('BINARY')))
    WHERE UPPER(TRIM(c.DataType)) LIKE '% BINARY'
      AND (c.Collation IS NULL OR TRIM(c.Collation) = '')
      AND UPPER(TRIM(c.DataType)) REGEXP '^(VARCHAR|CHAR|TINYTEXT|TEXT|MEDIUMTEXT|LONGTEXT|ENUM|SET)';

    -- MariaDB 11.x collations that belong to no one character set (uca1400_ai_ci: listed with a NULL CHARACTER_SET_NAME)
    -- are stored under the character set's full name, utf8mb4_uca1400_ai_ci. Declared that way, the table or column is
    -- written with the full name here, in the character set it ends up in.
    UPDATE _SchemaSmith_Tables t
    SET t.Collation = CONCAT(COALESCE(NULLIF(TRIM(t.CharacterSet), ''),
                                      (SELECT DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = p_DatabaseName LIMIT 1)),
                             '_', TRIM(t.Collation))
    WHERE EXISTS (SELECT 1 FROM information_schema.COLLATIONS co WHERE co.COLLATION_NAME = TRIM(t.Collation) AND co.CHARACTER_SET_NAME IS NULL);
    UPDATE _SchemaSmith_Columns c
      JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
    SET c.Collation = CONCAT(COALESCE(NULLIF(TRIM(c.CharacterSet), ''),
                                      NULLIF(TRIM(t.CharacterSet), ''),
                                      (SELECT co.CHARACTER_SET_NAME FROM information_schema.COLLATIONS co WHERE co.COLLATION_NAME = TRIM(t.Collation) LIMIT 1),
                                      (SELECT co.CHARACTER_SET_NAME FROM information_schema.TABLES it
                                         JOIN information_schema.COLLATIONS co ON co.COLLATION_NAME = it.TABLE_COLLATION
                                        WHERE it.TABLE_SCHEMA = p_DatabaseName AND SchemaSmith_IdentifierKey(it.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName) /*M! AND (@@lower_case_table_names = 2 OR it.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_DatabaseName, LOWER(p_DatabaseName)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR it.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(it.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND it.TABLE_NAME = SchemaSmith_StripBacktickWrapping(c.TableName) LIMIT 1),
                                      (SELECT DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = p_DatabaseName LIMIT 1)),
                             '_', TRIM(c.Collation))
    WHERE EXISTS (SELECT 1 FROM information_schema.COLLATIONS co WHERE co.COLLATION_NAME = TRIM(c.Collation) AND co.CHARACTER_SET_NAME IS NULL);

    -- utf8 is utf8mb3. MySQL 8.0.30 and MariaDB 10.6.1 report it, and its collations, under the mb3 name
    -- (utf8mb3_general_ci); earlier servers under utf8 (utf8_general_ci), and each lists only its own form in
    -- COLLATIONS (checked on 8.0.28, 8.0.45, 10.5.29 and 11.4.12). Declared names are written the way this server
    -- reports them, so a package in either form compares equal on both kinds of server.
    SELECT (SELECT COUNT(*) FROM information_schema.COLLATIONS WHERE COLLATION_NAME = 'utf8mb3_general_ci') INTO @ss_utf8_is_mb3;
    UPDATE _SchemaSmith_Columns
    SET CharacterSet = CASE WHEN @ss_utf8_is_mb3 > 0 AND LOWER(TRIM(CharacterSet)) = 'utf8' THEN 'utf8mb3'
                            WHEN @ss_utf8_is_mb3 = 0 AND LOWER(TRIM(CharacterSet)) = 'utf8mb3' THEN 'utf8'
                            ELSE CharacterSet END,
        Collation = CASE WHEN @ss_utf8_is_mb3 > 0 AND LEFT(LOWER(TRIM(Collation)), 5) = 'utf8_' THEN CONCAT('utf8mb3_', SUBSTRING(TRIM(Collation), 6))
                         WHEN @ss_utf8_is_mb3 = 0 AND LEFT(LOWER(TRIM(Collation)), 8) = 'utf8mb3_' THEN CONCAT('utf8_', SUBSTRING(TRIM(Collation), 9))
                         ELSE Collation END
    WHERE CharacterSet IS NOT NULL OR Collation IS NOT NULL;
    UPDATE _SchemaSmith_Tables
    SET CharacterSet = CASE WHEN @ss_utf8_is_mb3 > 0 AND LOWER(TRIM(CharacterSet)) = 'utf8' THEN 'utf8mb3'
                            WHEN @ss_utf8_is_mb3 = 0 AND LOWER(TRIM(CharacterSet)) = 'utf8mb3' THEN 'utf8'
                            ELSE CharacterSet END,
        Collation = CASE WHEN @ss_utf8_is_mb3 > 0 AND LEFT(LOWER(TRIM(Collation)), 5) = 'utf8_' THEN CONCAT('utf8mb3_', SUBSTRING(TRIM(Collation), 6))
                         WHEN @ss_utf8_is_mb3 = 0 AND LEFT(LOWER(TRIM(Collation)), 8) = 'utf8mb3_' THEN CONCAT('utf8_', SUBSTRING(TRIM(Collation), 9))
                         ELSE Collation END
    WHERE CharacterSet IS NOT NULL OR Collation IS NOT NULL;

    -- A bare length-taking type takes its default length, which is what the catalog reports. Whatever follows the
    -- keyword (DECIMAL UNSIGNED, CHAR BINARY) is kept after it. A length written after a space (DECIMAL (10,2)) is not
    -- bare: the type is left as written.
    UPDATE _SchemaSmith_Columns
    SET DataType =
        CONCAT(CASE UPPER(SUBSTRING_INDEX(TRIM(DataType), ' ', 1))
                   WHEN 'DECIMAL' THEN 'DECIMAL(10,0)'
                   WHEN 'CHAR' THEN 'CHAR(1)'
                   WHEN 'BIT' THEN 'BIT(1)'
                   WHEN 'BINARY' THEN 'BINARY(1)'
               END,
               SUBSTRING(TRIM(DataType), LENGTH(SUBSTRING_INDEX(TRIM(DataType), ' ', 1)) + 1))
    WHERE UPPER(SUBSTRING_INDEX(TRIM(DataType), ' ', 1)) IN ('DECIMAL', 'CHAR', 'BIT', 'BINARY')
      AND LEFT(TRIM(SUBSTRING(TRIM(DataType), LENGTH(SUBSTRING_INDEX(TRIM(DataType), ' ', 1)) + 1)), 1) <> '(';

    -- A decimal with a precision and no scale has scale 0, which the catalog reports: DECIMAL(18) is decimal(18,0).
    -- String functions rather than REGEXP_REPLACE, which MySQL 5.7 lacks.
    UPDATE _SchemaSmith_Columns
    SET DataType = CONCAT(LEFT(TRIM(DataType), LOCATE(')', TRIM(DataType)) - 1), ',0', SUBSTRING(TRIM(DataType), LOCATE(')', TRIM(DataType))))
    WHERE UPPER(TRIM(DataType)) REGEXP '^DECIMAL *\\( *[0-9]+ *\\)';

    -- A fractional-second precision of 0 is the bare type, which is how the catalog reports it: DATETIME(0) is datetime.
    UPDATE _SchemaSmith_Columns
    SET DataType = TRIM(CONCAT(TRIM(LEFT(TRIM(DataType), LOCATE('(', TRIM(DataType)) - 1)), SUBSTRING(TRIM(DataType), LOCATE(')', TRIM(DataType)) + 1)))
    WHERE UPPER(TRIM(DataType)) REGEXP '^(DATETIME|TIMESTAMP|TIME) *\\( *0 *\\)';

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Identify new columns');

    -- Snapshot existing columns (same optimizer workaround as tables)
    CALL SchemaSmith_SnapshotCatalogColumns(p_DatabaseName);

    -- Now set NewColumn = 1 for columns not found in snapshot
    UPDATE _SchemaSmith_Columns c
    SET c.NewColumn = 1
    WHERE NOT EXISTS (
        SELECT 1 FROM _SchemaSmith_CatColumns ec
        WHERE ec.TableKey = c.TableKey
        AND (
            ec.ColumnKey = c.ColumnKey
            OR (c.OldName IS NOT NULL AND ec.ColumnKey = c.OldNameKey)
        )
    );

    UPDATE _SchemaSmith_Columns c
      JOIN _SchemaSmith_Tables t ON t.TableKey = c.TableKey
       SET c.LiveTableKey = t.LiveTableKey, c.LiveColumnKey = c.ColumnKey;
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Columns WHERE OldName IS NOT NULL) THEN
        CALL SchemaSmith_StartRenamePlan();
        INSERT INTO _SchemaSmith_RenamePlan (RowId, ScopeKey, OldKey, NewKey, Pass)
        SELECT c.RowId, c.LiveTableKey, c.OldNameKey, c.ColumnKey, 1 FROM _SchemaSmith_Columns c
         WHERE c.OldName IS NOT NULL
           AND EXISTS (SELECT 1 FROM _SchemaSmith_CatColumns ec WHERE ec.TableKey = c.LiveTableKey AND ec.ColumnKey = c.OldNameKey);
        UPDATE _SchemaSmith_RenamePlan p
          JOIN _SchemaSmith_CatColumns ec ON ec.TableKey = p.ScopeKey AND ec.ColumnKey = p.NewKey
           SET p.Pass = NULL;
        CALL SchemaSmith_OrderRenames();
        UPDATE _SchemaSmith_Columns c
          LEFT JOIN _SchemaSmith_RenamePlan p ON p.RowId = c.RowId
          LEFT JOIN _SchemaSmith_RenameFreed f ON f.ScopeKey = c.LiveTableKey AND f.OldKey = c.ColumnKey
           SET c.LiveColumnKey = CASE WHEN p.RowId IS NOT NULL THEN c.OldNameKey WHEN f.OldKey IS NOT NULL THEN '' ELSE c.ColumnKey END;
    END IF;

    -- A generated column's nullability is the engine's unless the package states one, as on SQL Server. Taking
    -- the live value (nullable for a new column) makes every comparison below agree without touching any of
    -- them. MariaDB cannot declare it at all -- NOT NULL on a generated column is a syntax error there -- so it
    -- is always the engine's. Reading an omission as NOT NULL rewrote such a column on every deploy.
    UPDATE _SchemaSmith_Columns c
      LEFT JOIN _SchemaSmith_CatColumns isc
             ON isc.TableKey = c.LiveTableKey
            AND isc.ColumnKey = c.LiveColumnKey
       SET c.IsNullable = CASE WHEN isc.COLUMN_NAME IS NULL OR isc.IS_NULLABLE = 'YES'
                                    -- Only a column that is ALREADY generated has a nullability to keep; a plain column
                                    -- being converted keeps nothing of its old NOT NULL.
                                    OR COALESCE(isc.GENERATION_EXPRESSION, '') = '' THEN 1 ELSE 0 END
     WHERE c.GeneratedExpression IS NOT NULL AND TRIM(c.GeneratedExpression) != ''
       AND (c.NullableDeclared = 0 OR VERSION() LIKE '%MariaDB%');

    -- An unquoted NULL default is no default: the catalog reports it as SQL NULL, so the text compared unequal and
    -- MODIFY ... DEFAULT NULL ran on every deploy (an error on a MySQL 5.7 TIMESTAMP NOT NULL). A quoted 'NULL' is a
    -- four-letter string and is left alone.
    UPDATE _SchemaSmith_Columns
       SET DefaultValue = NULL
     WHERE UPPER(TRIM(DefaultValue)) = 'NULL';

    -- Below MySQL 8.0.13 every DEFAULT-expression gate recognises an expression by its leading '(', but the column
    -- script below wraps any default containing '(' -- so a bare function default (curdate(), uuid()) escaped the
    -- gate and reached the server as DEFAULT (curdate()), a syntax error there. Give it the spelling the gates know.
    -- A quoted literal is a plain default on every version and is left alone (the script below does not wrap it
    -- there either). Only below 8.0.13: elsewhere the declared text is compared with the live default, unchanged.
    IF SchemaSmith_SupportsDefaultExpression() = 0 THEN
        UPDATE _SchemaSmith_Columns
           SET DefaultValue = CONCAT('(', TRIM(DefaultValue), ')')
         WHERE DefaultValue IS NOT NULL AND IsAutoIncrement = 0
           AND DefaultValue REGEXP '\\(' AND LEFT(TRIM(DefaultValue), 1) NOT IN ('(', '''', '"')
           AND UPPER(TRIM(DefaultValue)) NOT REGEXP '^(CURRENT_TIMESTAMP|NOW|LOCALTIME|LOCALTIMESTAMP)[[:space:]]*\\([0-9]*\\)$';
    END IF;

    -- A column that declares the table's character set and no collation takes the table's collation, as it would in
    -- a CREATE TABLE naming neither. CHARACTER SET on its own gives the character set's DEFAULT collation instead, which
    -- changes sorting, comparison and unique keys whenever the table's collation is not that default -- and extraction
    -- omits a column collation equal to the table's, so every such column was redeployed in the wrong one. Resolved
    -- here, before anything compares, so the column script and every modified-column check see the same value.
    -- A collation name starts with its character set's name and an underscore, on both engines.
    UPDATE _SchemaSmith_Columns c
      JOIN _SchemaSmith_Tables t ON t.TableKey = c.TableKey
       SET c.Collation = TRIM(t.Collation)
     WHERE (c.Collation IS NULL OR TRIM(c.Collation) = '')
       AND c.CharacterSet IS NOT NULL AND TRIM(c.CharacterSet) != ''
       AND t.Collation IS NOT NULL
       AND TRIM(t.Collation) LIKE CONCAT(TRIM(c.CharacterSet), '\\_%');

    -- An existing character column that declares neither a character set nor a collation keeps the ones it has. A
    -- MODIFY made for any other reason restates the column, and without them the engine moves it to the table's
    -- default -- a silent conversion of its data. Only for a character type: the live values must not be pinned on
    -- a column whose declared type no longer takes them.
    UPDATE _SchemaSmith_Columns c
      JOIN _SchemaSmith_CatColumns isc ON isc.TableKey = c.LiveTableKey AND isc.ColumnKey = c.LiveColumnKey
       SET c.CharacterSet = isc.CHARACTER_SET_NAME, c.Collation = isc.COLLATION_NAME
     WHERE (c.CharacterSet IS NULL OR TRIM(c.CharacterSet) = '')
       AND (c.Collation IS NULL OR TRIM(c.Collation) = '')
       AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
       AND isc.CHARACTER_SET_NAME IS NOT NULL
       AND TRIM(c.DataType) REGEXP '^(var)?char|^(tiny|medium|long)?text|^enum|^set';

    -- After every rewrite of DataType above. A declared JSON on MariaDB is compared with the engine's own rendering
    -- (longtext, plus the json_valid check it adds from 10.4.3 -- NULL below, where it adds none); a column that
    -- declares a check of its own keeps that as the comparison.
    UPDATE _SchemaSmith_Columns
       -- A bare VECTOR is stored as vector(2048) on MySQL (probed on 9.7); MariaDB refuses one without its dimension.
       SET CompareDataType = CASE WHEN VERSION() LIKE '%MariaDB%' AND UPPER(TRIM(DataType)) = 'JSON' THEN 'LONGTEXT'
                                  WHEN VERSION() NOT LIKE '%MariaDB%' AND UPPER(TRIM(DataType)) = 'VECTOR' THEN 'VECTOR(2048)'
                                  ELSE DataType END,
           -- Below MariaDB 10.2.22 a check cannot be read back, so a column's own check is skipped (and reported by the
           -- constraints step) like a table's; compared as declared, it re-applied the column on every deploy.
           CompareCheckExpression = CASE WHEN VERSION() LIKE '%MariaDB%' AND SchemaSmith_SupportsCheckConstraints() = 0 THEN NULL
                                         WHEN VERSION() LIKE '%MariaDB%' AND UPPER(TRIM(DataType)) = 'JSON'
                                          AND (CheckExpression IS NULL OR TRIM(CheckExpression) = '')
                                         THEN SchemaSmith_JsonAliasCheck(SchemaSmith_StripBacktickWrapping(ColumnName))
                                         ELSE CheckExpression END;

    -- A generated column's COLLATE is a syntax error on MariaDB before 10.2.37, 10.3.28, 10.4.18 and 10.5.9. There the column
    -- keeps its character set (read from the collation when only that is declared, and the collation names one) in that
    -- set's default collation, and the comparison follows the character set alone, so a redeploy leaves it. The column is
    -- marked here and reported by SchemaSmith_DegradeUnsupportedColumnFeatures once ShouldApply has settled the working set.
    IF SchemaSmith_SupportsGeneratedColumnCollation() = 0 THEN
        UPDATE _SchemaSmith_Columns
           SET CharacterSet = COALESCE(NULLIF(TRIM(CharacterSet), ''),
                                       IF(TRIM(Collation) LIKE '%\\_%', SUBSTRING_INDEX(TRIM(Collation), '_', 1), NULL)),
               Collation = NULL,
               CollateSkipped = 1
         WHERE IFNULL(TRIM(GeneratedExpression), '') != '' AND IFNULL(TRIM(Collation), '') != '';
    END IF;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Build column scripts');

    -- Build ColumnScript for each column
    -- The trailing SRID / INVISIBLE clauses are appended OUTSIDE the generated/regular CASE so they apply
    -- to either form uniformly, mirroring how SchemaSmith_IndexInvisibleClause is appended after an
    -- index's column list rather than folded into it. SRID is gated behind SchemaSmith_SupportsColumnSrid()
    -- (MySQL 8.0.3+; MariaDB never), INVISIBLE behind SchemaSmith_SupportsInvisibleColumn() (MySQL 8.0.23 /
    -- MariaDB 10.3): below its floor each keyword is a hard syntax error, so suppressing it here (rather
    -- than at each of the CREATE TABLE / ADD COLUMN / MODIFY COLUMN emit sites that consume ColumnScript)
    -- is the single point that keeps a declared SRID / invisible column safely degrading everywhere. SRID
    -- is placed immediately after the type/nullability/default block, matching MySQL's own reference-manual
    -- rendering ("g GEOMETRY NOT NULL SRID 4326") -- the form a user hand-authoring the JSON would recognize.
    UPDATE _SchemaSmith_Columns
    SET ColumnScript = CONCAT(
        ColumnName, ' ',
        CASE
            -- A system-time period column (MariaDB): the type and the role, nothing else; the engine owns the value.
            WHEN SystemTimeRole IS NOT NULL AND SchemaSmith_SupportsSystemVersioning() = 1 THEN
                CONCAT(SchemaSmith_UpperDataType(DataType), ' GENERATED ALWAYS AS ROW ', CASE SystemTimeRole WHEN 'ROWSTART' THEN 'START' ELSE 'END' END)
            WHEN GeneratedExpression IS NOT NULL AND TRIM(GeneratedExpression) != '' THEN
                CONCAT(
                    SchemaSmith_UpperDataType(DataType),
                    -- A generated column's own character set and collation, as on a regular column; left out, the
                    -- column took the expression's and the compare re-issued the same MODIFY on every deploy.
                    CASE WHEN CharacterSet IS NOT NULL AND TRIM(CharacterSet) != ''
                         THEN CONCAT(' CHARACTER SET ', CharacterSet) ELSE '' END,
                    CASE WHEN Collation IS NOT NULL AND TRIM(Collation) != ''
                         THEN CONCAT(' COLLATE ', Collation) ELSE '' END,
                    ' GENERATED ALWAYS AS (', GeneratedExpression, ') ',
                    COALESCE(UPPER(GeneratedType), 'VIRTUAL'),
                    CASE WHEN IsNullable = 0 AND VERSION() NOT LIKE '%MariaDB%' THEN ' NOT NULL' ELSE '' END
                )
            ELSE
                CONCAT(
                    SchemaSmith_UpperDataType(DataType),
                    CASE WHEN CharacterSet IS NOT NULL AND TRIM(CharacterSet) != ''
                         THEN CONCAT(' CHARACTER SET ', CharacterSet) ELSE '' END,
                    CASE WHEN Collation IS NOT NULL AND TRIM(Collation) != ''
                         THEN CONCAT(' COLLATE ', Collation) ELSE '' END,
                    CASE WHEN IsNullable = 1 THEN ' NULL' ELSE ' NOT NULL' END,
                    CASE WHEN IsAutoIncrement = 1 THEN ' AUTO_INCREMENT' ELSE '' END,
                    CASE WHEN DefaultValue IS NOT NULL AND TRIM(DefaultValue) != '' AND IsAutoIncrement = 0
                         THEN CONCAT(' DEFAULT ',
                              -- A default containing '(' is wrapped so a function default (UUID()) emits as
                              -- MySQL 8.0.13's expression-default form. The temporal defaults must NOT be:
                              -- CURRENT_TIMESTAMP(3) and its synonyms are ordinary column defaults that
                              -- predate expression defaults entirely, and wrapping them turns a clause every
                              -- version accepts into a hard syntax error below 8.0.13.
                              -- A quoted value is a literal whatever it contains (#520): wrapping 'n/a (unknown)' made it
                              -- an expression default the compare never equalled, so the column re-altered every deploy.
                              CASE WHEN DefaultValue REGEXP '\\(' AND LEFT(DefaultValue, 1) != '('
                                    AND LEFT(TRIM(DefaultValue), 1) NOT IN ('''', '"')
                                    AND UPPER(TRIM(DefaultValue)) NOT REGEXP
                                        '^(CURRENT_TIMESTAMP|NOW|LOCALTIME|LOCALTIMESTAMP)[[:space:]]*\\([0-9]*\\)$'
                                   THEN CONCAT('(', DefaultValue, ')')
                                   ELSE DefaultValue END)
                         ELSE '' END,
                    -- ON UPDATE must immediately follow the DEFAULT clause per MySQL/MariaDB's own
                    -- column_definition grammar (unlike SRID/INVISIBLE/COMMENT below, which are trailing
                    -- options appended after this whole block) -- placed inside this CONCAT rather than
                    -- with those. No SchemaSmith_Supports... gate: the clause predates both floors.
                    CASE WHEN OnUpdateCurrentTimestamp IS NOT NULL AND TRIM(OnUpdateCurrentTimestamp) != ''
                         THEN CONCAT(' ON UPDATE ', OnUpdateCurrentTimestamp) ELSE '' END
                )
        END,
        CASE WHEN Srid IS NOT NULL AND SchemaSmith_SupportsColumnSrid() = 1 THEN CONCAT(' SRID ', Srid) ELSE '' END,
        CASE WHEN IsInvisible = 1 AND SchemaSmith_SupportsInvisibleColumn() = 1 THEN ' INVISIBLE' ELSE '' END,
        -- COMMENT is placed last, after SRID/INVISIBLE, matching MySQL's own trailing-option
        -- placement and the identical pattern already used for FULLTEXT index comments below.
        -- Escaping (double the embedded single quotes) mirrors that same established form -- see
        -- _SchemaSmith_FullTextIndexes.Comment's CREATE/ADD FULLTEXT INDEX emit in
        -- SchemaSmith_IndexOnlyQuench.sql.
        CASE WHEN Comment IS NOT NULL AND Comment != '' THEN CONCAT(' COMMENT ', QUOTE(Comment), '') ELSE '' END,
        -- Truly last: MariaDB accepts this clause either side of COMMENT (verified on 11.4), so it goes
        -- where the grammar documents it rather than interleaved. Gated the same way SRID and INVISIBLE
        -- are -- below MariaDB 10.3, and on MySQL at any version, the keyword is a hard syntax error, so
        -- suppressing it at this single build point degrades a declared column safely everywhere rather
        -- than failing the statement. #408
        CASE WHEN IsWithoutSystemVersioning = 1 AND SchemaSmith_SupportsSystemVersioning() = 1
             THEN ' WITHOUT SYSTEM VERSIONING' ELSE '' END,
        -- MariaDB's column-level check rides the column definition, so CREATE, ADD and MODIFY all carry it and a
        -- MODIFY without it removes it. MySQL has no column-level check and its model never supplies one.
        CASE WHEN CheckExpression IS NOT NULL AND TRIM(CheckExpression) != '' AND VERSION() LIKE '%MariaDB%'
                  AND SchemaSmith_SupportsCheckConstraints() = 1
             THEN CONCAT(' CHECK (', CheckExpression, ')') ELSE '' END
    );

    -- Declared system-time period columns (MariaDB). A new table takes them in its CREATE, with PERIOD FOR SYSTEM_TIME;
    -- on a table that exists they come off _SchemaSmith_Columns, so no column pass adds, alters or reorders them, and
    -- ModifiedTableQuench adds them to a table that still has the implicit pair. LiveEndColumn is the table's own
    -- explicit ROW END column when it has one: MariaDB adds it to every unique key, so the keys compare with it.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_SystemPeriods;
    CREATE TEMPORARY TABLE _SchemaSmith_SystemPeriods (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY,
        StartColumn VARCHAR(130) DEFAULT NULL,
        StartScript TEXT DEFAULT NULL,
        EndColumn VARCHAR(130) DEFAULT NULL,
        EndScript TEXT DEFAULT NULL,
        LiveEndColumn VARCHAR(130) DEFAULT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF SchemaSmith_SupportsSystemVersioning() = 1 THEN
        INSERT INTO _SchemaSmith_SystemPeriods (TableName, StartColumn, StartScript)
        SELECT c.TableName, c.ColumnName, c.ColumnScript FROM _SchemaSmith_Columns c WHERE c.SystemTimeRole = 'ROWSTART';
        UPDATE _SchemaSmith_SystemPeriods sp
          JOIN _SchemaSmith_Columns c ON c.TableName = sp.TableName AND c.SystemTimeRole = 'ROWEND'
           SET sp.EndColumn = c.ColumnName, sp.EndScript = c.ColumnScript;
        DELETE FROM _SchemaSmith_SystemPeriods WHERE EndColumn IS NULL;
        UPDATE _SchemaSmith_SystemPeriods sp
           SET sp.LiveEndColumn = (SELECT CONCAT('`', SchemaSmith_EscapeBackticks(c.COLUMN_NAME), '`')
                                     FROM INFORMATION_SCHEMA.COLUMNS c
                                    WHERE c.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR c.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(c.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(c.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName) /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_DatabaseName, LOWER(p_DatabaseName)) USING utf8mb3)) */
                                      AND SchemaSmith_IdentifierKey(c.TABLE_NAME) = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(sp.TableName))
                                      AND c.GENERATION_EXPRESSION = 'ROW END' LIMIT 1);
        -- A table this deploy creates gets its declared ROW END column, and MariaDB adds that to its unique keys, so its
        -- keys compare with it as an existing table's do with its live one.
        UPDATE _SchemaSmith_SystemPeriods sp
          JOIN _SchemaSmith_Tables t ON t.TableName = sp.TableName
           SET sp.LiveEndColumn = sp.EndColumn
         WHERE t.NewTable = 1 AND sp.LiveEndColumn IS NULL;
        DELETE c FROM _SchemaSmith_Columns c
          JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
         WHERE t.NewTable = 0 AND c.SystemTimeRole IS NOT NULL;
    END IF;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Calculate generated column dependencies');

    -- Calculate DependencyLevel for generated columns
    -- Level 0: Regular columns (default)
    -- Level 1+: Generated columns, ordered by dependencies on other generated columns
    --
    -- Note: MySQL doesn't allow reopening a temp table in any self-referential context,
    -- so we use TWO separate temp tables and copy between them.

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps2;

    CREATE TEMPORARY TABLE _SchemaSmith_GenColDeps (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnNameStripped VARCHAR(128) NOT NULL,
        GeneratedExpression TEXT NOT NULL,
        DependencyLevel INT DEFAULT 0,
        PRIMARY KEY (TableName, ColumnName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    CREATE TEMPORARY TABLE _SchemaSmith_GenColDeps2 (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnNameStripped VARCHAR(128) NOT NULL,
        GeneratedExpression TEXT NOT NULL,
        DependencyLevel INT DEFAULT 0,
        PRIMARY KEY (TableName, ColumnName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Copy generated columns to first helper table
    INSERT INTO _SchemaSmith_GenColDeps (TableName, ColumnName, ColumnNameStripped, GeneratedExpression)
    SELECT TableName, ColumnName, SchemaSmith_StripBacktickWrapping(ColumnName), GeneratedExpression
    FROM _SchemaSmith_Columns
    WHERE GeneratedExpression IS NOT NULL
      AND TRIM(GeneratedExpression) != '';

    -- Make a copy for self-reference queries
    INSERT INTO _SchemaSmith_GenColDeps2 SELECT * FROM _SchemaSmith_GenColDeps;

    -- Iteratively assign dependency levels
    SET @_ssc_curr_level = 0;
    SET @_ssc_prev_unresolved = -1;

    dep_loop: WHILE @_ssc_curr_level < 10 DO
        SET @_ssc_curr_level = @_ssc_curr_level + 1;

        -- Count unresolved generated columns
        SELECT COUNT(*) INTO @_ssc_curr_unresolved
        FROM _SchemaSmith_GenColDeps
        WHERE DependencyLevel = 0;

        -- If no change from last iteration, we're either done or have a cycle
        IF @_ssc_curr_unresolved = @_ssc_prev_unresolved THEN
            LEAVE dep_loop;
        END IF;
        SET @_ssc_prev_unresolved = @_ssc_curr_unresolved;

        -- If nothing left to resolve, we're done
        IF @_ssc_curr_unresolved = 0 THEN
            LEAVE dep_loop;
        END IF;

        -- Update columns in GenColDeps whose dependencies (checked in GenColDeps2) are all resolved
        -- A column can be resolved if no other unresolved generated column is referenced in its expression
        UPDATE _SchemaSmith_GenColDeps g1
        SET g1.DependencyLevel = @_ssc_curr_level
        WHERE g1.DependencyLevel = 0
          AND NOT EXISTS (
              SELECT 1 FROM _SchemaSmith_GenColDeps2 g2
              WHERE g2.TableName = g1.TableName
                AND g2.DependencyLevel = 0
                AND g2.ColumnName != g1.ColumnName
                AND SchemaSmith_ExpressionReadsColumn(g1.GeneratedExpression, g2.ColumnNameStripped) = 1
          );

        -- Sync the changes back to GenColDeps2
        -- Both hold the same rows. No join in the UPDATE: see SchemaSmith_KeepCutIndexes.
        UPDATE _SchemaSmith_GenColDeps2 g2
        SET g2.DependencyLevel = (SELECT g1.DependencyLevel FROM _SchemaSmith_GenColDeps g1
                                   WHERE g1.TableName = g2.TableName AND g1.ColumnName = g2.ColumnName);
    END WHILE;

    -- Check for circular dependencies (generated columns still at level 0 after all iterations)
    IF EXISTS (
        SELECT 1 FROM _SchemaSmith_GenColDeps
        WHERE DependencyLevel = 0
    ) THEN
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps2;
        SIGNAL SQLSTATE '45000'
        SET MESSAGE_TEXT = 'Circular dependency detected in generated columns. Cannot determine creation order.';
    END IF;

    -- Copy dependency levels back to main columns table
    UPDATE _SchemaSmith_Columns c
    INNER JOIN _SchemaSmith_GenColDeps g
        ON c.TableName = g.TableName AND c.ColumnName = g.ColumnName
    SET c.DependencyLevel = g.DependencyLevel;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_GenColDeps2;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse indexes');

    -- Parse Indexes from JSON
    -- RowId is the synthetic primary key (see _SchemaSmith_Tables above for rationale).
    CREATE TEMPORARY TABLE _SchemaSmith_Indexes (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys, filled once after the parse (see _SchemaSmith_Columns).
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        IsPrimaryKey TINYINT DEFAULT 0,
        IsUnique TINYINT DEFAULT 0,
        IndexType VARCHAR(20) DEFAULT 'BTREE',
        IndexColumns TEXT NOT NULL,
        -- A temporal key (MariaDB): the last key part names a period. CompareColumns is the key as the catalog lists it
        -- (the period's end and start columns in its place), EmitColumns the key as this target can build it.
        WithoutOverlaps TINYINT DEFAULT 0,
        CompareColumns TEXT DEFAULT NULL,
        EmitColumns TEXT DEFAULT NULL,
        IsVisible TINYINT DEFAULT 1,
        -- A VECTOR index's M and DISTANCE (MariaDB 11.7): NULL when not declared, so the server's default applies.
        VectorM INT DEFAULT NULL,
        VectorDistance VARCHAR(20) DEFAULT NULL,
        -- MySQL's index comment ceiling is 1024 characters. No pre-validation -- see the Tables
        -- temp table Comment column above for the same convention.
        Comment VARCHAR(1024) DEFAULT NULL,
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_indexes_table_name (TableName, IndexName),
        KEY ix_indexes_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_IxOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_IxOuterIdx = 0;
    WHILE v_IxOuterIdx < v_IxOuterCnt DO
        SET v_IxInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes'))), 0);
        SET v_IxInnerIdx = 0;
        WHILE v_IxInnerIdx < v_IxInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_IxOuterIdx) THEN
                INSERT INTO _SchemaSmith_Indexes (
                    TableName, IndexName, IsPrimaryKey, IsUnique, IndexType, IndexColumns, WithoutOverlaps, IsVisible, VectorM, VectorDistance, Comment, ShouldApply, ShouldApplyExpression, VariantName
                )
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Name')))) AS IndexName,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].PrimaryKey'))), 0) AS IsPrimaryKey,
                    -- A unique index and a UNIQUE constraint are one object here, so UniqueConstraint makes the index unique too.
                    GREATEST(COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Unique'))), SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].PrimaryKey'))), 0),
                             COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].UniqueConstraint'))), 0)) AS IsUnique,
                    COALESCE(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].IndexType')))), ''), 'BTREE') AS IndexType,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].IndexColumns'))) AS IndexColumns,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].WithoutOverlaps'))), 0) AS WithoutOverlaps,
                    COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Visible'))), 1) AS IsVisible,
                    SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].M'))) AS VectorM,
                    LOWER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Distance')))), '')) AS VectorDistance,
                    COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Description'))),
                         SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].Comment')))) AS Comment,
                    1 AS ShouldApply,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_IxOuterIdx, '].Indexes[', v_IxInnerIdx, '].VariantName')))), '') AS VariantName;
            END IF;
            SET v_IxInnerIdx = v_IxInnerIdx + 1;
        END WHILE;
        SET v_IxOuterIdx = v_IxOuterIdx + 1;
    END WHILE;

    UPDATE _SchemaSmith_Indexes
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           IndexKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(IndexName));

    -- A key part naming its column in another case is respelled as the column, which is how the catalog reports it.
    UPDATE _SchemaSmith_Indexes
       SET IndexColumns = SchemaSmith_RespellIndexColumns(IndexColumns, TableName, p_DatabaseName)
     WHERE IndexColumns IS NOT NULL;

    -- A prefix as long as its column indexes the whole column, and is reported with no prefix; written that way
    -- it compares equal instead of being rebuilt on every deploy.
    UPDATE _SchemaSmith_Indexes
       SET IndexColumns = SchemaSmith_StripFullLengthPrefixes(IndexColumns, TableName)
     WHERE LOCATE('(', IndexColumns) > 0;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse foreign keys');

    -- Parse Foreign Keys from JSON
    -- RowId is the synthetic primary key (see _SchemaSmith_Tables above for rationale).
    CREATE TEMPORARY TABLE _SchemaSmith_ForeignKeys (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        KeyName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys, filled once after the parse (see _SchemaSmith_Columns).
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        KeyNameKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        RelatedTableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        Columns TEXT NOT NULL,
        RelatedTableSchema VARCHAR(128) DEFAULT NULL,
        RelatedTable VARCHAR(128) NOT NULL,
        RelatedColumns TEXT NOT NULL,
        DeleteAction VARCHAR(20) DEFAULT 'NO ACTION',
        UpdateAction VARCHAR(20) DEFAULT 'NO ACTION',
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_fks_table_name (TableName, KeyName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_FkOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_FkOuterIdx = 0;
    WHILE v_FkOuterIdx < v_FkOuterCnt DO
        SET v_FkInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys'))), 0);
        SET v_FkInnerIdx = 0;
        WHILE v_FkInnerIdx < v_FkInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_FkOuterIdx) THEN
                INSERT INTO _SchemaSmith_ForeignKeys (
                    TableName, KeyName, Columns, RelatedTableSchema, RelatedTable, RelatedColumns, DeleteAction, UpdateAction, ShouldApply, ShouldApplyExpression, VariantName
                )
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].Name')))) AS KeyName,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].Columns'))) AS Columns,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].RelatedTableSchema')))), '') AS RelatedTableSchema,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].RelatedTable')))) AS RelatedTable,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].RelatedColumns'))) AS RelatedColumns,
                    COALESCE(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].DeleteAction')))), ''), 'NO ACTION') AS DeleteAction,
                    COALESCE(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].UpdateAction')))), ''), 'NO ACTION') AS UpdateAction,
                    1 AS ShouldApply,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FkOuterIdx, '].ForeignKeys[', v_FkInnerIdx, '].VariantName')))), '') AS VariantName;
            END IF;
            SET v_FkInnerIdx = v_FkInnerIdx + 1;
        END WHILE;
        SET v_FkOuterIdx = v_FkOuterIdx + 1;
    END WHILE;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse check constraints');

    -- Parse Check Constraints from JSON (MySQL 8.0.16+)
    -- RowId is the synthetic primary key (see _SchemaSmith_Tables above for rationale).
    CREATE TEMPORARY TABLE _SchemaSmith_CheckConstraints (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys, filled once after the parse (see _SchemaSmith_Columns).
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        Expression TEXT NOT NULL,
        -- 0 declares NOT ENFORCED (MySQL 8.0.16+; MariaDB has no such state). Omitted is enforced.
        -- NULL when omitted: an existing check's enforcement is converged only when the package declares it.
        Enforced TINYINT NULL,
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_checks_table_name (TableName, ConstraintName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_ChkOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_ChkOuterIdx = 0;
    WHILE v_ChkOuterIdx < v_ChkOuterCnt DO
        SET v_ChkInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints'))), 0);
        SET v_ChkInnerIdx = 0;
        WHILE v_ChkInnerIdx < v_ChkInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_ChkOuterIdx) THEN
                INSERT INTO _SchemaSmith_CheckConstraints (TableName, ConstraintName, Expression, ShouldApply, ShouldApplyExpression, VariantName, Enforced)
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].Name')))) AS ConstraintName,
                    -- Strip the charset introducers and backslash-escaped quotes an extracted CHECK_CLAUSE carries:
                    -- not needed in DDL, and they cause PREPARE failures. SchemaSmith_CleanCheckClause removes only an
                    -- introducer that opens a literal, so a name or text ending in one (`raw_binary`) is kept.
                    SchemaSmith_CleanCheckClause(
                        SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].Expression')))) AS Expression,
                    1 AS ShouldApply,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].VariantName')))), '') AS VariantName,
                    IF(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].Enforced'))) IS NULL, NULL, IF(LOWER(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_ChkOuterIdx, '].CheckConstraints[', v_ChkInnerIdx, '].Enforced')))) = 'false', 0, 1)) AS Enforced;
            END IF;
            SET v_ChkInnerIdx = v_ChkInnerIdx + 1;
        END WHILE;
        SET v_ChkOuterIdx = v_ChkOuterIdx + 1;
    END WHILE;

    -- Note: Tables with just a Name and no columns/indexes are valid for IndexOnlyQuench
    -- scenarios where we want to track that the table is "in the definition" for the purpose
    -- of managing product-owned indexes. All tables in _SchemaSmith_Tables came from the JSON
    -- so they were explicitly included by the user.

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Parse fulltext indexes');

    -- Parse FullText Indexes from JSON
    -- The temp table schema MUST match IndexOnlyQuench's fallback definition exactly
    -- (IndexOnlyQuench.sql has the same CREATE TEMPORARY TABLE IF NOT EXISTS as a fallback;
    -- keep them in lockstep when changing either definition). The earlier helper-temp-table
    -- approach (_SchemaSmith_FTShouldApply) for ShouldApply evaluation was retired so this
    -- table follows the same RowId + ShouldApply+ShouldApplyExpression pattern as the others.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FullTextIndexes;
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_FullTextIndexes (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        -- Name keys, filled once after the parse (see _SchemaSmith_Columns).
        TableKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin DEFAULT NULL,
        Columns TEXT NOT NULL,
        Parser VARCHAR(128) DEFAULT NULL,
        -- Was VARCHAR(255) -- narrower than MySQL's actual 1024-char index-comment ceiling (the same
        -- ceiling used for _SchemaSmith_Indexes.Comment above). Under the default strict SQL mode (the
        -- default since MySQL 5.7 / MariaDB 10.2, this codebase's own floor), inserting a live
        -- FULLTEXT index's comment longer than 255 chars into this staging column raised a hard
        -- 1406 "Data too long" error naming this temp table -- a confusing deploy failure for a
        -- comment the engine itself accepted and stored.
        Comment VARCHAR(1024) DEFAULT NULL,
        ShouldApply TINYINT DEFAULT 1,
        ShouldApplyExpression VARCHAR(4000) DEFAULT NULL,
        VariantName VARCHAR(128) DEFAULT NULL,
        KEY ix_ft_table_name (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_FtOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_FtOuterIdx = 0;
    WHILE v_FtOuterIdx < v_FtOuterCnt DO
        SET v_FtInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes'))), 0);
        SET v_FtInnerIdx = 0;
        WHILE v_FtInnerIdx < v_FtInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_FtOuterIdx) THEN
                INSERT INTO _SchemaSmith_FullTextIndexes (TableName, IndexName, Columns, Parser, Comment, ShouldApply, ShouldApplyExpression, VariantName)
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Name')))) AS IndexName,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Columns'))) AS Columns,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Parser')))), '') AS Parser,
                    COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Description'))),
                         SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].Comment')))) AS Comment,
                    1 AS ShouldApply,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].ShouldApplyExpression')))), '') AS ShouldApplyExpression,
                    NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_FtOuterIdx, '].FullTextIndexes[', v_FtInnerIdx, '].VariantName')))), '') AS VariantName;
            END IF;
            SET v_FtInnerIdx = v_FtInnerIdx + 1;
        END WHILE;
        SET v_FtOuterIdx = v_FtOuterIdx + 1;
    END WHILE;

    -- Application-time periods (MariaDB `PERIOD FOR <name>(start, end)`, 10.4.3+). MariaDB-only by
    -- nature -- MySQL has no equivalent at any version -- but staged by the shared parser because a
    -- MySQL package simply never carries the key, so the loop finds nothing and costs nothing.
    --
    -- SYSTEM_TIME never appears here: extraction excludes it deliberately (the table already declares
    -- that state through IsSystemVersioned), so a package cannot ask for it through this door either.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Periods;
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_Periods (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) NOT NULL,
        PeriodName VARCHAR(128) NOT NULL,
        StartColumn VARCHAR(128) NOT NULL,
        EndColumn VARCHAR(128) NOT NULL,
        KEY ix_pd_table_name (TableName, PeriodName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_PdOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_PdOuterIdx = 0;
    WHILE v_PdOuterIdx < v_PdOuterCnt DO
        SET v_PdInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods'))), 0);
        SET v_PdInnerIdx = 0;
        WHILE v_PdInnerIdx < v_PdInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].Name'))) IS NOT NULL
               AND SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].StartColumn'))) IS NOT NULL
               AND SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].EndColumn'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_PdOuterIdx) THEN
                INSERT INTO _SchemaSmith_Periods (TableName, PeriodName, StartColumn, EndColumn)
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Name')))) AS TableName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].Name')))) AS PeriodName,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].StartColumn')))) AS StartColumn,
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Periods[', v_PdInnerIdx, '].EndColumn')))) AS EndColumn;
            END IF;
            SET v_PdInnerIdx = v_PdInnerIdx + 1;
        END WHILE;
        SET v_PdOuterIdx = v_PdOuterIdx + 1;
    END WHILE;

    -- A temporal key's last part is a period, which the catalog lists as its end and start columns (in that order): that
    -- is the key's compare form. The emit form keeps the period and adds WITHOUT OVERLAPS where the engine has it
    -- (MariaDB 10.5.3) and is the compare form below -- the same key over the period's columns, the recorded downgrade.
    UPDATE _SchemaSmith_Indexes i
      JOIN _SchemaSmith_Periods pd
        ON pd.TableName = i.TableName
       AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(pd.PeriodName))
           = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(TRIM(SUBSTRING_INDEX(i.IndexColumns, ',', -1))))
       SET i.CompareColumns = CONCAT(SUBSTRING(i.IndexColumns, 1, CHAR_LENGTH(i.IndexColumns) - CHAR_LENGTH(SUBSTRING_INDEX(i.IndexColumns, ',', -1))),
                                     pd.EndColumn, ',', pd.StartColumn)
     WHERE i.WithoutOverlaps = 1;
    UPDATE _SchemaSmith_Indexes
       SET CompareColumns = COALESCE(CompareColumns, IndexColumns),
           EmitColumns = CASE WHEN WithoutOverlaps = 1 AND SchemaSmith_SupportsWithoutOverlaps() = 1 THEN CONCAT(IndexColumns, ' WITHOUT OVERLAPS')
                              WHEN WithoutOverlaps = 1 THEN COALESCE(CompareColumns, IndexColumns)
                              ELSE IndexColumns END;
    -- A unique key of a table with explicit system-time columns ends in its ROW END column, put there by MariaDB, so a
    -- key declared without it compares with it. One that already names it is left as it is.
    UPDATE _SchemaSmith_Indexes i
      JOIN _SchemaSmith_SystemPeriods sp ON sp.TableName = i.TableName AND sp.LiveEndColumn IS NOT NULL
       SET i.CompareColumns = CONCAT(i.CompareColumns, ',', sp.LiveEndColumn)
     WHERE (i.IsPrimaryKey = 1 OR i.IsUnique = 1) AND i.WithoutOverlaps = 0
       AND SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(TRIM(SUBSTRING_INDEX(i.CompareColumns, ',', -1))))
           <> SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(sp.LiveEndColumn));


    -- Partitioning (#partitioning, K3): the ORDERED per-partition list. Order is load-bearing -- RANGE
    -- boundaries must ascend and the engine rejects a definition where they do not -- so Ordinal is carried
    -- explicitly rather than relying on insertion order.
    --
    -- Values is NULL for HASH and KEY, which have no boundary: those declare PartitionCount instead and
    -- normally carry no Partitions array at all.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Partitions;
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_Partitions (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        TableName VARCHAR(128) NOT NULL,
        Ordinal INT NOT NULL,
        PartitionName VARCHAR(128) NOT NULL,
        PartitionValues TEXT DEFAULT NULL,
        PartitionComment TEXT DEFAULT NULL,
        KEY ix_pt_table_name (TableName, Ordinal)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_PdOuterCnt = JSON_LENGTH(p_TableDefinitions);
    SET v_PdOuterIdx = 0;
    WHILE v_PdOuterIdx < v_PdOuterCnt DO
        SET v_PdInnerCnt = COALESCE(JSON_LENGTH(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Partitioning.Partitions'))), 0);
        SET v_PdInnerIdx = 0;
        WHILE v_PdInnerIdx < v_PdInnerCnt DO
            IF SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Partitioning.Partitions[', v_PdInnerIdx, '].Name'))) IS NOT NULL
               AND EXISTS (SELECT 1 FROM _SchemaSmith_Tables st WHERE st.JsonIndex = v_PdOuterIdx) THEN
                INSERT INTO _SchemaSmith_Partitions (TableName, Ordinal, PartitionName, PartitionValues, PartitionComment)
                SELECT
                    SchemaSmith_SafeBacktickWrap(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Name')))) AS TableName,
                    v_PdInnerIdx AS Ordinal,
                    SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Partitioning.Partitions[', v_PdInnerIdx, '].Name'))) AS PartitionName,
                    NULLIF(TRIM(COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Partitioning.Partitions[', v_PdInnerIdx, '].Values'))), '')), '') AS PartitionValues,
                    NULLIF(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_TableDefinitions, CONCAT('$[', v_PdOuterIdx, '].Partitioning.Partitions[', v_PdInnerIdx, '].Comment'))), '') AS PartitionComment;
            END IF;
            SET v_PdInnerIdx = v_PdInnerIdx + 1;
        END WHILE;
        SET v_PdOuterIdx = v_PdOuterIdx + 1;
    END WHILE;

    UPDATE _SchemaSmith_Tables t
       SET t.HasPartitionList = 1
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Partitions pt WHERE pt.TableName = t.TableName);

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Evaluate ShouldApplyExpression');

    -- Evaluate ShouldApplyExpression using dynamic SQL (matching SQL Server/PostgreSQL pattern)
    -- Build UPDATE statements into a helper table, then PREPARE/EXECUTE each one
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ShouldApplyEval;
    CREATE TEMPORARY TABLE _SchemaSmith_ShouldApplyEval (
        EvalId INT AUTO_INCREMENT PRIMARY KEY,
        EvalSql TEXT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- Columns: UPDATE ... SET ShouldApply = 0 WHERE NOT (expression)
    -- Scoped by RowId so each generated UPDATE targets exactly the source row whose expression
    -- evaluated false (no collateral damage to siblings sharing the natural-key name).
    INSERT INTO _SchemaSmith_ShouldApplyEval (EvalSql)
    SELECT CONCAT('UPDATE _SchemaSmith_Columns SET ShouldApply = 0 WHERE RowId = ',
                  RowId,
                  ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
    FROM _SchemaSmith_Columns
    WHERE ShouldApplyExpression IS NOT NULL AND TRIM(ShouldApplyExpression) <> '';

    -- Indexes: UPDATE ... SET ShouldApply = 0 WHERE NOT (expression) (scoped by RowId)
    INSERT INTO _SchemaSmith_ShouldApplyEval (EvalSql)
    SELECT CONCAT('UPDATE _SchemaSmith_Indexes SET ShouldApply = 0 WHERE RowId = ',
                  RowId,
                  ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
    FROM _SchemaSmith_Indexes
    WHERE ShouldApplyExpression IS NOT NULL AND TRIM(ShouldApplyExpression) <> '';

    -- ForeignKeys: UPDATE ... SET ShouldApply = 0 WHERE NOT (expression) (scoped by RowId)
    INSERT INTO _SchemaSmith_ShouldApplyEval (EvalSql)
    SELECT CONCAT('UPDATE _SchemaSmith_ForeignKeys SET ShouldApply = 0 WHERE RowId = ',
                  RowId,
                  ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
    FROM _SchemaSmith_ForeignKeys
    WHERE ShouldApplyExpression IS NOT NULL AND TRIM(ShouldApplyExpression) <> '';

    -- CheckConstraints: UPDATE ... SET ShouldApply = 0 WHERE NOT (expression) (scoped by RowId)
    INSERT INTO _SchemaSmith_ShouldApplyEval (EvalSql)
    SELECT CONCAT('UPDATE _SchemaSmith_CheckConstraints SET ShouldApply = 0 WHERE RowId = ',
                  RowId,
                  ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
    FROM _SchemaSmith_CheckConstraints
    WHERE ShouldApplyExpression IS NOT NULL AND TRIM(ShouldApplyExpression) <> '';

    -- FullTextIndexes: UPDATE ... SET ShouldApply = 0 WHERE NOT (expression) (scoped by RowId)
    -- ShouldApply / ShouldApplyExpression now live directly on _SchemaSmith_FullTextIndexes
    -- (the IndexOnlyQuench fallback schema was updated in lockstep), matching the pattern of
    -- the other parser temp tables. The earlier _SchemaSmith_FTShouldApply helper table has been
    -- retired -- it was a workaround for the missing columns and is no longer needed.
    INSERT INTO _SchemaSmith_ShouldApplyEval (EvalSql)
    SELECT CONCAT('UPDATE _SchemaSmith_FullTextIndexes SET ShouldApply = 0 WHERE RowId = ',
                  RowId,
                  ' AND NOT (', SchemaSmith_StripLeadingSelect(ShouldApplyExpression), ')')
    FROM _SchemaSmith_FullTextIndexes
    WHERE ShouldApplyExpression IS NOT NULL AND TRIM(ShouldApplyExpression) <> '';

    -- Execute each statement via PREPARE/EXECUTE loop
    SET @_ssa_eval_id = 0;
    ssa_eval_loop: LOOP
        SELECT EvalId, EvalSql INTO @_ssa_eval_id, @_ssa_eval_sql
        FROM _SchemaSmith_ShouldApplyEval WHERE EvalId > @_ssa_eval_id
        ORDER BY EvalId LIMIT 1;
        IF ROW_COUNT() = 0 THEN LEAVE ssa_eval_loop; END IF;
        PREPARE _ssa_stmt FROM @_ssa_eval_sql;
        EXECUTE _ssa_stmt;
        DEALLOCATE PREPARE _ssa_stmt;
    END LOOP;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ShouldApplyEval;

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'ParseTableJson: Apply conditional filters');

    -- Filter out objects where ShouldApply = 0 (conditional deployment). A table that does not apply is already gone.
    DELETE FROM _SchemaSmith_CheckConstraints WHERE ShouldApply = 0;
    DELETE FROM _SchemaSmith_ForeignKeys WHERE ShouldApply = 0;
    DELETE FROM _SchemaSmith_Indexes WHERE ShouldApply = 0;
    DELETE FROM _SchemaSmith_FullTextIndexes WHERE ShouldApply = 0;
    DELETE FROM _SchemaSmith_Columns WHERE ShouldApply = 0;

    -- MySQL: AUTO_INCREMENT column must be indexed (1075), and the CREATE carries only the columns and the primary key.
    -- When the primary key does not lead with the column, or there is none, the CREATE needs another index that does.
    -- Uses JOIN syntax instead of correlated subquery to avoid MySQL temp table re-open restriction.
    UPDATE _SchemaSmith_Tables t
      JOIN _SchemaSmith_Columns c ON c.TableName = t.TableName AND c.IsAutoIncrement = 1
      LEFT JOIN _SchemaSmith_Indexes i ON i.TableName = t.TableName AND i.IsPrimaryKey = 1
       SET t.AutoIncrementColumn = SchemaSmith_StripBacktickWrapping(c.ColumnName),
           t.AutoIncrementKeyClause = CONCAT(', KEY (`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '`)')
     WHERE i.RowId IS NULL
        OR LOCATE(CONCAT('`', SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(c.ColumnName)), '`') COLLATE utf8mb4_unicode_ci, SchemaSmith_NormalizeIndexColumns(i.IndexColumns) COLLATE utf8mb4_unicode_ci) <> 1;

    -- A declared index that leads with the column is that index, created in the CREATE under its own name and options,
    -- so the index pass finds it present. An unnamed KEY is left only when the package declares none: it belongs to no
    -- one, and DropUnknownIndexes then tried to drop it on every deploy.
    UPDATE _SchemaSmith_Tables t
      JOIN _SchemaSmith_Indexes i ON i.TableName = t.TableName AND i.IsPrimaryKey = 0 AND i.ShouldApply = 1
                                 AND UPPER(i.IndexType) IN ('BTREE', 'HASH')
       SET t.AutoIncrementKeyClause = CONCAT(', ', IF(i.IsUnique = 1, 'UNIQUE ', ''), 'KEY ', i.IndexName, ' (', COALESCE(i.EmitColumns, i.IndexColumns), ')',
                                             IF(UPPER(i.IndexType) = 'HASH', ' USING HASH', ''),
                                             IF(COALESCE(i.Comment, '') <> '', CONCAT(' COMMENT ', QUOTE(i.Comment), ''), ''),
                                             IF(i.IsVisible = 0 AND SchemaSmith_SupportsInvisibleIndex() = 1, SchemaSmith_IndexInvisibleClause(), ''))
     WHERE t.AutoIncrementColumn IS NOT NULL
       AND LOCATE(CONCAT('`', SchemaSmith_EscapeBackticks(t.AutoIncrementColumn), '`') COLLATE utf8mb4_unicode_ci, SchemaSmith_NormalizeIndexColumns(i.IndexColumns) COLLATE utf8mb4_unicode_ci) = 1;

    -- Now that ShouldApply has filtered each temp table down to at most one row per natural
    -- key, promote the natural-key indexes to UNIQUE so MySQL's optimizer can infer functional
    -- dependency in downstream GROUP BY queries (ONLY_FULL_GROUP_BY mode is the default in 8.0+).
    -- These indexes existed as regular KEYs during the INSERT/UPDATE phases so two same-named
    -- rows with mutually exclusive ShouldApplyExpression could coexist until the DELETE pass.
    ALTER TABLE _SchemaSmith_Tables DROP KEY ix_tables_name, ADD UNIQUE KEY uq_tables_name (TableName);
    ALTER TABLE _SchemaSmith_Columns DROP KEY ix_columns_table_name, ADD UNIQUE KEY uq_columns_table_name (TableName, ColumnName);
    ALTER TABLE _SchemaSmith_Indexes DROP KEY ix_indexes_table_name, ADD UNIQUE KEY uq_indexes_table_name (TableName, IndexName);
    ALTER TABLE _SchemaSmith_ForeignKeys DROP KEY ix_fks_table_name, ADD UNIQUE KEY uq_fks_table_name (TableName, KeyName);
    ALTER TABLE _SchemaSmith_CheckConstraints DROP KEY ix_checks_table_name, ADD UNIQUE KEY uq_checks_table_name (TableName, ConstraintName);
    ALTER TABLE _SchemaSmith_FullTextIndexes DROP KEY ix_ft_table_name, ADD UNIQUE KEY uq_ft_table_name (TableName, IndexName);

    UPDATE _SchemaSmith_ForeignKeys
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           KeyNameKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(KeyName)),
           RelatedTableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(RelatedTable));
    UPDATE _SchemaSmith_CheckConstraints
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           ConstraintKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(ConstraintName));
    UPDATE _SchemaSmith_FullTextIndexes
       SET TableKey = SchemaSmith_IdentifierKey(SchemaSmith_StripBacktickWrapping(TableName)),
           IndexKey = SchemaSmith_NameKeyCI(SchemaSmith_StripBacktickWrapping(IndexName));

END//

DELIMITER ;
