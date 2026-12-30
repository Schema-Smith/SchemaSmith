-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- FOR XML PATH twin of SchemaSmith.GenerateTableJSON.sql for the compare/extraction side below the
-- FOR JSON binary floor (SQL Server pre-2016, which lacks FOR JSON/JSON_QUERY entirely). Emits the SAME
-- object shape as the JSON proc but as XML: each array container (Columns/Indexes/XmlIndexes/ForeignKeys/
-- Statistics/CheckConstraints) is a repeated element carrying json:Array="true" so a single-element array
-- does not collapse to an object when C# (ModelXmlSerializer.FromIngestXml -> SerializeXNode) converts it
-- back to JSON for PlatformDeserializer.DeserializeTable. bit values are emitted as 'true'/'false' text so
-- Newtonsoft coerces them into the typed model. No fn_FormatJson/REPLACE wrapper is needed (FOR XML PATH
-- emits well-formed, entity-encoded XML directly).
--
-- Object ExtendedProperties round-trip on the legacy encoding too (B2). EP names are arbitrary sysname
-- (spaces/special chars) so they cannot be XML element names — they are emitted attribute-encoded as
-- <Extensions><ExtendedProperties><p n="Name">Value</p>...>, which ModelXmlSerializer.FromIngestXml rebuilds
-- into the {Name: Value} dict the JSON proc produces. The <Extensions> element is omitted entirely when an
-- object has no non-internal EP (a NULL FOR XML subquery column is dropped), matching the JSON proc where a
-- NULL STRING_AGG collapses Extensions to absent.
--
-- 2016-era catalog reads are version-gated (Slice E) so this procedure CREATEs on a genuine pre-2016 binary,
-- where a STATIC reference to any of them is an "invalid column"/"invalid object" error at CREATE time (not
-- runtime) and reproducible only on a real old binary, never on the modern CI container. The 2016+ reads —
-- sys.tables.temporal_type, sys.columns.generated_always_type, sys.masked_columns.masking_function, and the
-- Always Encrypted metadata (sys.columns.encryption_type_desc/column_encryption_key_id/
-- encryption_algorithm_name + sys.column_encryption_keys) — are staged through a fn_ServerMajorVersion()>=13
-- guarded DYNAMIC statement (the identifiers live only in a string, never in the compiled body). The static
-- SELECT reads @v_IsTemporal and LEFT JOINs #ColMeta, both simply empty/0 on an older binary (which has no
-- temporal/masking/Always-Encrypted objects anyway), so the emitted model degrades cleanly there.
--
-- Note the two DIFFERENT thresholds below, and do not merge them: the 2016 reads gate at >= 13, but the
-- temporal RETENTION reads (sys.tables.history_retention_period / _unit / _unit_desc) are SQL Server 2017
-- and gate at >= 14. Temporal tables are 2016; retention on them is 2017. Putting retention behind >= 13
-- broke every deploy to a genuine 2016 binary.
IF OBJECT_ID('SchemaSmith.GenerateTableXml', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.GenerateTableXml
GO
CREATE PROCEDURE SchemaSmith.GenerateTableXml
  @p_Schema SYSNAME = 'dbo',
  @p_Table SYSNAME,
  @p_ObjectOrder SYSNAME = 'Name'
AS
SET NOCOUNT ON
DECLARE @v_DatabaseCollation NVARCHAR(200) = CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS NVARCHAR(200))
-- The period columns are written only when they differ from the convention a package that omits them gets
-- (ValidFrom / ValidTo, DATETIME2(7), not hidden), so a table built from an IsTemporal-only package re-extracts
-- byte for byte. COLUMNPROPERTY is NULL before 2016, where there are none.
DECLARE @v_PeriodColumnsDeclared BIT = CASE WHEN EXISTS (
  SELECT 1 FROM sys.columns pc
   WHERE pc.[object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table))
     AND COLUMNPROPERTY(pc.[object_id], pc.[name], 'GeneratedAlwaysType') IN (1, 2)
     AND NOT (pc.[name] = CASE COLUMNPROPERTY(pc.[object_id], pc.[name], 'GeneratedAlwaysType') WHEN 1 THEN 'ValidFrom' ELSE 'ValidTo' END
              AND pc.scale = 7 AND ISNULL(COLUMNPROPERTY(pc.[object_id], pc.[name], 'IsHidden'), 0) = 0)) THEN 1 ELSE 0 END
DECLARE @v_ObjectId INT = OBJECT_ID(QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table))
DECLARE @v_IsTemporal BIT = 0
-- History table identity/retention (#depth-gap) -- see JSON twin for the emit-only-when-nonstandard
-- rationale. Populated by the same version-gated dynamic block as @v_IsTemporal below (0/NULL pre-2016).
DECLARE @v_HistTableSchema SYSNAME = NULL, @v_HistTableName SYSNAME = NULL, @v_HistRetentionText NVARCHAR(50) = NULL

-- Internal SchemaSmith ownership markers, excluded from the user Extensions/ExtendedProperties (mirrors the
-- JSON proc). PreventDrop is surfaced as its own top-level property, not a user EP (#270).
DECLARE @InternalEPNames TABLE ([Name] NVARCHAR(128))
INSERT @InternalEPNames VALUES (N'ProductName'), (N'PreventDrop'), (N'SchemaSmith_SuspendedHistory')

CREATE TABLE #ColMeta
(
  [column_id] INT PRIMARY KEY,
  GeneratedAlwaysType TINYINT NOT NULL DEFAULT 0,
  MaskingFunction NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
  EncryptionType NVARCHAR(64) COLLATE DATABASE_DEFAULT NULL,
  EncryptionKey NVARCHAR(388) COLLATE DATABASE_DEFAULT NULL,
  EncryptionAlgorithm NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
)
IF SchemaSmith.fn_ServerMajorVersion() >= 13
  EXEC sp_executesql N'
    INSERT INTO #ColMeta ([column_id], GeneratedAlwaysType, MaskingFunction, EncryptionType, EncryptionKey, EncryptionAlgorithm)
    SELECT sc.column_id, sc.generated_always_type, mc.masking_function, sc.encryption_type_desc,
           (SELECT QUOTENAME(cek.[name]) FROM sys.column_encryption_keys cek WHERE cek.column_encryption_key_id = sc.column_encryption_key_id),
           sc.encryption_algorithm_name
      FROM sys.columns sc
      LEFT JOIN sys.masked_columns mc ON mc.[object_id] = sc.[object_id] AND mc.column_id = sc.column_id
      WHERE sc.[object_id] = @p_ObjId;
    -- History table identity -- see JSON twin (GenerateTableJson.sql) for the emit-only-when-nonstandard
    -- rationale; @p_Schema/@p_Table compare raw (unwrapped) against sys.schemas/sys.tables names, same as
    -- the JSON twin''s TABLE_SCHEMA/TABLE_NAME comparison. temporal_type and history_table_id are genuine
    -- 2016 columns and belong in this >= 13 block. The RETENTION columns are NOT -- they are 2017 -- so
    -- they are read in their own >= 14 block below rather than riding along here.
    SELECT @p_Out = CASE WHEN st.temporal_type = 2 THEN 1 ELSE 0 END,
           @p_HistSchema = CASE WHEN st.temporal_type = 2 AND (hs.[name] <> @p_Schema OR h.[name] <> @p_Table + ''_Hist'') THEN hs.[name] END,
           @p_HistName = CASE WHEN st.temporal_type = 2 AND (hs.[name] <> @p_Schema OR h.[name] <> @p_Table + ''_Hist'') THEN h.[name] END
      FROM sys.tables st
      LEFT JOIN sys.tables h ON h.[object_id] = st.history_table_id
      LEFT JOIN sys.schemas hs ON hs.[schema_id] = h.[schema_id]
      WHERE st.[object_id] = @p_ObjId;',
    N'@p_ObjId INT, @p_Schema SYSNAME, @p_Table SYSNAME, @p_Out BIT OUTPUT, @p_HistSchema SYSNAME OUTPUT, @p_HistName SYSNAME OUTPUT',
    @p_ObjId = @v_ObjectId, @p_Schema = @p_Schema, @p_Table = @p_Table, @p_Out = @v_IsTemporal OUTPUT, @p_HistSchema = @v_HistTableSchema OUTPUT, @p_HistName = @v_HistTableName OUTPUT

-- HISTORY_RETENTION_PERIOD is SQL Server 2017 (major 14), not 2016: system-versioned tables arrived in 2016
-- but their retention policy -- and sys.tables.history_retention_period / _unit / _unit_desc -- arrived a
-- version later. Reading them behind the >= 13 gate above made an ordinary deploy to a genuine SQL Server
-- 2016 binary fail with "Invalid column name 'history_retention_period_unit_desc'", unconditionally and on
-- any table, because the column binds for the whole statement whether or not one is system-versioned.
-- Covered by Sql2016TemporalRetentionGateTests, which runs only on major 13 (the only version that can
-- reproduce it: below 13 this block is skipped, at 14+ the columns exist).
-- Reads history_retention_period_unit_desc rather than the numeric unit code -- see the JSON twin for why
-- (measured live-server codes disagreed with documentation once already). The unreachable ELSE still forces
-- a loud Msg 245 rather than a silently-dropped-to-NULL retention if an unrecognized unit ever appears; the
-- outer CONVERT(NVARCHAR(10), ...) keeps the branch statically typed like its siblings.
IF SchemaSmith.fn_ServerMajorVersion() >= 14
  EXEC sp_executesql N'
    SELECT @p_RetentionText = CASE WHEN st.temporal_type = 2 AND st.history_retention_period_unit_desc = ''INFINITE'' THEN ''INFINITE''
                                    WHEN st.temporal_type = 2
                                    THEN CAST(st.history_retention_period AS NVARCHAR(10)) + '' '' +
                                         CASE st.history_retention_period_unit_desc
                                           WHEN ''DAY'' THEN ''DAYS'' WHEN ''WEEK'' THEN ''WEEKS'' WHEN ''MONTH'' THEN ''MONTHS'' WHEN ''YEAR'' THEN ''YEARS''
                                           ELSE CONVERT(NVARCHAR(10), CONVERT(INT, ''Unrecognized SYSTEM_VERSIONING retention unit: '' + ISNULL(st.history_retention_period_unit_desc, CONVERT(NVARCHAR(20), st.history_retention_period_unit))))
                                         END
                                    END
      FROM sys.tables st
      WHERE st.[object_id] = @p_ObjId;',
    N'@p_ObjId INT, @p_RetentionText NVARCHAR(50) OUTPUT',
    @p_ObjId = @v_ObjectId, @p_RetentionText = @v_HistRetentionText OUTPUT

-- sys.stats.is_temporary is a 2012 column, so a STATIC reference is a CREATE-time "invalid column" error on a
-- pre-2012 binary. Stage the temporary-stat keys via a fn_ServerMajorVersion()>=11 guarded dynamic INSERT (empty
-- below 2012, where temporary statistics cannot exist) and exclude them from the extracted stats list below,
-- matching the JSON twin's `is_temporary = 0` filter (temporary stats appear on Always On readable secondaries).
-- sys.columns.graph_type is 2017+, so a STATIC reference is a CREATE-time "invalid column" error on an
-- older binary. Stage the graph pseudo-column ids behind a fn_ServerMajorVersion()>=14 guard -- empty
-- below 2017, where graph tables cannot exist. graph_type is the only reliable discriminator: these
-- columns report generated_always_type = 0 like any user column, and the four $-prefixed ones are
-- is_hidden = 0. Their names end in a per-table GUID, so emitting them yields a package that cannot be
-- deployed anywhere. Mirrors the JSON twin's `sc.graph_type IS NULL` filter.
-- sys.tables.is_node / is_edge are 2017+, staged behind the same guard as #GraphCols and simply
-- 'None' below 2017, where graph tables cannot exist.
DECLARE @v_GraphType NVARCHAR(10) = NULL
IF SchemaSmith.fn_ServerMajorVersion() >= 14
  EXEC sp_executesql N'SELECT @p_GraphType = CASE WHEN is_node = 1 THEN ''Node'' WHEN is_edge = 1 THEN ''Edge'' END FROM sys.tables WHERE [object_id] = @p_ObjId',
    N'@p_ObjId INT, @p_GraphType NVARCHAR(10) OUTPUT', @p_ObjId = @v_ObjectId, @p_GraphType = @v_GraphType OUTPUT

-- Ledger is 2022, staged the same way and simply NULL below it.
DECLARE @v_Ledger NVARCHAR(12) = NULL
IF SchemaSmith.fn_ServerMajorVersion() >= 16
  EXEC sp_executesql N'SELECT @p_Ledger = CASE ledger_type_desc WHEN ''APPEND_ONLY_LEDGER_TABLE'' THEN ''AppendOnly'' WHEN ''UPDATABLE_LEDGER_TABLE'' THEN ''Updatable'' END FROM sys.tables WHERE [object_id] = @p_ObjId',
    N'@p_ObjId INT, @p_Ledger NVARCHAR(12) OUTPUT', @p_ObjId = @v_ObjectId, @p_Ledger = @v_Ledger OUTPUT
-- The ledger view (2022), written only for the members that differ from the engine's defaults; see the JSON twin.
DECLARE @v_LvSchema NVARCHAR(300), @v_LvName NVARCHAR(300), @v_LvTx NVARCHAR(300), @v_LvSeq NVARCHAR(300), @v_LvOp NVARCHAR(300), @v_LvOpDesc NVARCHAR(300)
IF SchemaSmith.fn_ServerMajorVersion() >= 16
  EXEC sp_executesql N'
    SELECT @p_LvSchema = CASE WHEN OBJECT_SCHEMA_NAME(st.ledger_view_id) <> @p_Schema THEN QUOTENAME(OBJECT_SCHEMA_NAME(st.ledger_view_id)) END,
           @p_LvName = CASE WHEN OBJECT_NAME(st.ledger_view_id) <> @p_Table + ''_Ledger'' THEN QUOTENAME(OBJECT_NAME(st.ledger_view_id)) END,
           @p_LvTx = (SELECT QUOTENAME(vc.[name]) FROM sys.columns vc WHERE vc.[object_id] = st.ledger_view_id AND vc.ledger_view_column_type = 1 AND vc.[name] <> ''ledger_transaction_id''),
           @p_LvSeq = (SELECT QUOTENAME(vc.[name]) FROM sys.columns vc WHERE vc.[object_id] = st.ledger_view_id AND vc.ledger_view_column_type = 2 AND vc.[name] <> ''ledger_sequence_number''),
           @p_LvOp = (SELECT QUOTENAME(vc.[name]) FROM sys.columns vc WHERE vc.[object_id] = st.ledger_view_id AND vc.ledger_view_column_type = 3 AND vc.[name] <> ''ledger_operation_type''),
           @p_LvOpDesc = (SELECT QUOTENAME(vc.[name]) FROM sys.columns vc WHERE vc.[object_id] = st.ledger_view_id AND vc.ledger_view_column_type = 4 AND vc.[name] <> ''ledger_operation_type_desc'')
      FROM sys.tables st WHERE st.[object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + ''.'' + QUOTENAME(@p_Table)) AND st.ledger_view_id IS NOT NULL;',
    N'@p_Schema NVARCHAR(128), @p_Table NVARCHAR(128), @p_LvSchema NVARCHAR(300) OUTPUT, @p_LvName NVARCHAR(300) OUTPUT, @p_LvTx NVARCHAR(300) OUTPUT, @p_LvSeq NVARCHAR(300) OUTPUT, @p_LvOp NVARCHAR(300) OUTPUT, @p_LvOpDesc NVARCHAR(300) OUTPUT',
    @p_Schema = @p_Schema, @p_Table = @p_Table, @p_LvSchema = @v_LvSchema OUTPUT, @p_LvName = @v_LvName OUTPUT, @p_LvTx = @v_LvTx OUTPUT, @p_LvSeq = @v_LvSeq OUTPUT, @p_LvOp = @v_LvOp OUTPUT, @p_LvOpDesc = @v_LvOpDesc OUTPUT

-- CDC change-table filegroup (#417). The cdc schema exists only in a CDC-enabled database, so the read is
-- dynamic and guarded. It takes the NEWEST capture instance first and only then asks whether its filegroup is
-- a non-default one -- filtering to non-default first would report an older instance's placement. NULL (the
-- catalog's "default filegroup") and the default itself both extract no key, so existing packages are unchanged.
DECLARE @v_CdcFilegroup NVARCHAR(260) = NULL
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  EXEC sp_executesql N'SELECT @p_Fg = CASE WHEN fg.is_default = 0 THEN QUOTENAME(fg.[name]) END FROM (SELECT TOP 1 ct.filegroup_name FROM cdc.change_tables ct WITH (NOLOCK) WHERE ct.source_object_id = @p_ObjId ORDER BY ct.create_date DESC, ct.[object_id] DESC) newest JOIN sys.filegroups fg ON fg.[name] = newest.filegroup_name',
    N'@p_ObjId INT, @p_Fg NVARCHAR(260) OUTPUT', @p_ObjId = @v_ObjectId, @p_Fg = @v_CdcFilegroup OUTPUT
-- #426. Net changes and CdcIndexName from the newest capture instance (see the JSON twin).
DECLARE @v_CdcNetChanges BIT = NULL, @v_CdcIndexName NVARCHAR(260) = NULL
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  EXEC sp_executesql N'SELECT TOP 1 @p_Net = CASE WHEN ct.supports_net_changes = 1 AND i.index_id IS NOT NULL THEN 1 ELSE 0 END, @p_Idx = CASE WHEN i.is_primary_key = 0 THEN QUOTENAME(i.[name]) END FROM cdc.change_tables ct WITH (NOLOCK) LEFT JOIN sys.indexes i ON i.[object_id] = ct.source_object_id AND i.[name] = ct.index_name WHERE ct.source_object_id = @p_ObjId ORDER BY ct.create_date DESC, ct.[object_id] DESC',
    N'@p_ObjId INT, @p_Net BIT OUTPUT, @p_Idx NVARCHAR(260) OUTPUT', @p_ObjId = @v_ObjectId, @p_Net = @v_CdcNetChanges OUTPUT, @p_Idx = @v_CdcIndexName OUTPUT

{{CollectSelectiveXmlIndexes}}
{{CollectJsonIndexes}}

-- Memory-optimized (Hekaton) is 2014 (major 12); is_memory_optimized / durability_desc are 2014 columns,
-- staged behind the >= 12 guard (like @v_GraphType/@v_Ledger) and simply 0/NULL below it, where a
-- memory-optimized table cannot exist. Without this the XML tier (compat-100 / genuine 2014) extracted a
-- memory-optimized table as an ordinary one -- the JSON twin reads these; the XML twin did not (#J1/#8).
DECLARE @v_MemoryOptimized BIT = 0, @v_Durability NVARCHAR(20) = NULL
IF SchemaSmith.fn_ServerMajorVersion() >= 12
  EXEC sp_executesql N'SELECT @p_Mo = ISNULL(is_memory_optimized, 0), @p_Dur = CASE WHEN is_memory_optimized = 1 THEN durability_desc END FROM sys.tables WHERE [object_id] = @p_ObjId',
    N'@p_ObjId INT, @p_Mo BIT OUTPUT, @p_Dur NVARCHAR(20) OUTPUT', @p_ObjId = @v_ObjectId, @p_Mo = @v_MemoryOptimized OUTPUT, @p_Dur = @v_Durability OUTPUT

-- Graph key parts (#graph): an index over $from_id / $to_id is four hidden columns in the catalog; the staging
-- table maps them back to the two names a package can write, and marks the graph_id column no package can.
IF OBJECT_ID('tempdb..#GraphKeyParts') IS NOT NULL DROP TABLE #GraphKeyParts
CREATE TABLE #GraphKeyParts ([object_id] INT NOT NULL, [column_id] INT NOT NULL, [graph_type] INT NOT NULL, [PseudoName] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL)
EXEC SchemaSmith.StageGraphKeyParts

-- A bound rule or default (sp_bindrule / sp_bindefault, deprecated since SQL Server 2005) is not modelled. The column is
-- written without it -- a bound default's text is a CREATE DEFAULT no column can carry -- and the warning says so.
DECLARE @v_BoundWarning NVARCHAR(2000)
DECLARE bound_objects CURSOR LOCAL FAST_FORWARD FOR
  SELECT 'WARNING: Column ' + QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table) + '.' + QUOTENAME(sc.[name]) + ' has the bound ' + b.[Kind] + ' ' +
         QUOTENAME(OBJECT_SCHEMA_NAME(b.[object_id])) + '.' + QUOTENAME(OBJECT_NAME(b.[object_id])) + ' (' + b.[Procedure] + '), which is not modelled: the column is written without it.'
    FROM sys.columns sc
    CROSS APPLY (SELECT [Kind] = 'rule', [Procedure] = 'sp_bindrule', [object_id] = sc.rule_object_id WHERE sc.rule_object_id <> 0
                 UNION ALL
                 SELECT 'default', 'sp_bindefault', d.[object_id] FROM sys.objects d WHERE d.[object_id] = sc.default_object_id AND d.parent_object_id = 0) b
   WHERE sc.[object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table))
   ORDER BY sc.column_id, b.[Kind]
OPEN bound_objects
FETCH NEXT FROM bound_objects INTO @v_BoundWarning
WHILE @@FETCH_STATUS = 0
BEGIN
  RAISERROR('%s', 10, 100, @v_BoundWarning) WITH NOWAIT
  FETCH NEXT FROM bound_objects INTO @v_BoundWarning
END
CLOSE bound_objects
DEALLOCATE bound_objects

-- Edge constraints (#graph, 2019+). sys.edge_constraints is read through a version-guarded dynamic statement into
-- a temp table the static SELECT below reads, so this proc CREATEs on 2017 where the view does not exist. One row per
-- clause; the constraint's own attributes repeat on each.
IF OBJECT_ID('tempdb..#EdgeConstraintsCat') IS NOT NULL DROP TABLE #EdgeConstraintsCat
CREATE TABLE #EdgeConstraintsCat ([ConstraintName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL, [DeleteAction] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
                                  [ClauseNumber] INT NOT NULL, [FromTable] NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL, [ToTable] NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL)
IF SchemaSmith.fn_ServerMajorVersion() >= 15
  EXEC sp_executesql N'
    INSERT INTO #EdgeConstraintsCat ([ConstraintName], [DeleteAction], [ClauseNumber], [FromTable], [ToTable])
    SELECT ec.[name], CASE WHEN ec.delete_referential_action = 1 THEN ''CASCADE'' END, cl.clause_number,
           QUOTENAME(OBJECT_SCHEMA_NAME(cl.from_object_id)) + ''.'' + QUOTENAME(OBJECT_NAME(cl.from_object_id)),
           QUOTENAME(OBJECT_SCHEMA_NAME(cl.to_object_id)) + ''.'' + QUOTENAME(OBJECT_NAME(cl.to_object_id))
      FROM sys.edge_constraints ec
      JOIN sys.edge_constraint_clauses cl ON cl.[object_id] = ec.[object_id]
     WHERE ec.parent_object_id = @p_ObjId', N'@p_ObjId INT', @p_ObjId = @v_ObjectId

CREATE TABLE #GraphCols ([column_id] INT NOT NULL)
IF SchemaSmith.fn_ServerMajorVersion() >= 14
  EXEC sp_executesql N'INSERT INTO #GraphCols ([column_id]) SELECT column_id FROM sys.columns WHERE graph_type IS NOT NULL AND [object_id] = @p_ObjId',
    N'@p_ObjId INT', @p_ObjId = @v_ObjectId

CREATE TABLE #TempStats ([object_id] INT NOT NULL, stats_id INT NOT NULL)
IF SchemaSmith.fn_ServerMajorVersion() >= 11
  EXEC sp_executesql N'INSERT INTO #TempStats ([object_id], stats_id) SELECT [object_id], stats_id FROM sys.stats WHERE is_temporary = 1 AND [object_id] = @p_ObjId',
    N'@p_ObjId INT', @p_ObjId = @v_ObjectId

-- sys.fulltext_index_columns.statistical_semantics is a 2012 column, so the same CREATE-time hazard as
-- #TempStats above applies -- staged the same way. Empty below 2012, where semantic indexing does not exist.
CREATE TABLE #SemanticCols ([object_id] INT NOT NULL, column_id INT NOT NULL)
IF SchemaSmith.fn_ServerMajorVersion() >= 11
  EXEC sp_executesql N'INSERT INTO #SemanticCols ([object_id], column_id) SELECT [object_id], column_id FROM sys.fulltext_index_columns WHERE statistical_semantics = 1 AND [object_id] = @p_ObjId',
    N'@p_ObjId INT', @p_ObjId = @v_ObjectId

-- sys.hash_indexes is 2014 (major 12) -- a memory-optimized hash index's bucket_count. Staged behind the
-- >= 12 guard and empty below it, where hash indexes cannot exist, so the index subquery below can LEFT JOIN
-- it unconditionally (#J1/#8; the JSON twin reads bucket_count as a scalar subquery).
CREATE TABLE #HashIndexMeta ([index_id] INT NOT NULL, [bucket_count] BIGINT NULL)
IF SchemaSmith.fn_ServerMajorVersion() >= 12
  EXEC sp_executesql N'INSERT INTO #HashIndexMeta ([index_id], [bucket_count]) SELECT index_id, bucket_count FROM sys.hash_indexes WHERE [object_id] = @p_ObjId',
    N'@p_ObjId INT', @p_ObjId = @v_ObjectId
;WITH XMLNAMESPACES ('http://james.newtonking.com/projects/json' AS json)
SELECT QUOTENAME(TABLE_SCHEMA) AS [Schema],
       QUOTENAME(TABLE_NAME) AS [Name],
       -- Mirrors the JSON proc's per-partition aggregation (see GenerateTableJson.sql): sys.partitions
       -- is one row per partition, and a scalar read raised Msg 512 on a partitioned table. A shared
       -- value round-trips; non-uniform compression across partitions emits the 'MIXED' sentinel.
       COALESCE((SELECT CASE COUNT(DISTINCT p.data_compression_desc)
                           WHEN 0 THEN NULL
                           WHEN 1 THEN MIN(p.data_compression_desc)
                           ELSE 'MIXED'
                         END COLLATE DATABASE_DEFAULT
                   FROM sys.partitions AS p
                   WHERE p.[object_id] = st.[object_id]
                     AND p.index_id < 2), 'NONE') AS [CompressionType],
       -- Filegroup placement (#filegroups) -- see JSON twin (GenerateTableJson.sql) for the
       -- emit-only-when-non-default rationale. Filegroups predate every supported SQL Server version, so
       -- (unlike temporal above) this needs no version gate and no staged dynamic-SQL variable.
       (SELECT QUOTENAME(fg.[name])
          FROM sys.indexes tfg
          JOIN sys.filegroups fg ON fg.data_space_id = tfg.data_space_id
         WHERE tfg.[object_id] = st.[object_id]
           AND tfg.index_id IN (0, 1)
           AND fg.is_default = 0) AS [FileGroup],
       -- Partition placement (#partitioning, K1): the scheme NAME and the column the function is applied
       -- to, read from the table's own data space (heap/clustered index, index_id 0/1). Before this the
       -- [FileGroup] read above joined sys.filegroups on that same data_space_id and simply found no row
       -- when the data space was a partition SCHEME -- so a partitioned table extracted as an ordinary one,
       -- cleanly and silently. Emitted only when the data space really is a scheme, so an unpartitioned
       -- table gains no key and every committed package keeps extracting byte-identically.
       --
       -- sys.data_spaces.type = 'PS' and sys.index_columns.partition_ordinal both predate the supported
       -- floor, so no version gate. partition_ordinal = 1 because SQL Server partitions on ONE column.
       (SELECT QUOTENAME(ds.[name])
          FROM sys.indexes tps
          JOIN sys.data_spaces ds ON ds.data_space_id = tps.data_space_id
         WHERE tps.[object_id] = st.[object_id]
           AND tps.index_id IN (0, 1)
           AND ds.[type] = 'PS') AS [PartitionScheme],
       (SELECT QUOTENAME(pc.[name])
          FROM sys.indexes tps
          JOIN sys.data_spaces ds ON ds.data_space_id = tps.data_space_id
          JOIN sys.index_columns pic ON pic.[object_id] = tps.[object_id]
                                                  AND pic.index_id = tps.index_id
                                                  AND pic.partition_ordinal = 1
          JOIN sys.columns pc ON pc.[object_id] = pic.[object_id]
                                           AND pc.column_id = pic.column_id
         WHERE tps.[object_id] = st.[object_id]
           AND tps.index_id IN (0, 1)
           AND ds.[type] = 'PS') AS [PartitionColumn],
       -- FILESTREAM_ON -- not implied by having FILESTREAM columns; the assignment outlives them.
       (SELECT ds.[name] FROM sys.data_spaces ds
         WHERE ds.data_space_id = st.filestream_data_space_id) AS [FileStreamFileGroup],
       -- TEXTIMAGE_ON. Like FILESTREAM_ON above, read from the table's own data space rather than
       -- inferred from its columns -- dropping the last large-object column leaves the assignment.
       -- Only emitted when it is NOT the default filegroup, so an ordinary table gains no key.
       (SELECT lds.[name] FROM sys.data_spaces lds
         JOIN sys.filegroups lfg ON lfg.data_space_id = lds.data_space_id AND lfg.is_default = 0
        WHERE lds.data_space_id = st.lob_data_space_id) AS [TextImageFileGroup],
       CASE WHEN st.is_tracked_by_cdc = 1 THEN 'true' END AS [EnableCDC],
       @v_CdcFilegroup AS [CdcFilegroup],
       CASE WHEN @v_CdcNetChanges = 1 THEN 'true' END AS [CdcSupportsNetChanges],
       @v_CdcIndexName AS [CdcIndexName],
       @v_GraphType AS [GraphType],
       @v_Ledger AS [Ledger],
       CASE WHEN COALESCE(@v_LvSchema, @v_LvName, @v_LvTx, @v_LvSeq, @v_LvOp, @v_LvOpDesc) IS NOT NULL
            THEN (SELECT @v_LvSchema AS [Schema], @v_LvName AS [Name], @v_LvTx AS [TransactionIdColumn], @v_LvSeq AS [SequenceNumberColumn],
                         @v_LvOp AS [OperationTypeColumn], @v_LvOpDesc AS [OperationTypeDescColumn] FOR XML PATH(''), TYPE) END AS [LedgerView],
       -- Memory-optimized round-trip (#J1/#8): emit only when true, matching the JSON twin. Read into
       -- @v_MemoryOptimized/@v_Durability via the version-gated pre-stage above (0/NULL below 2014).
       CASE WHEN @v_MemoryOptimized = 1 THEN 'true' END AS [MemoryOptimized],
       CASE WHEN @v_MemoryOptimized = 1 THEN @v_Durability END AS [Durability],
       -- Table-level Change Tracking round-trip -- emitted only when ON, like IsTemporal above.
       CASE WHEN ctt.[object_id] IS NOT NULL THEN 'true' END AS [EnableChangeTracking],
       CASE WHEN ctt.is_track_columns_updated_on = 1 THEN 'true' END AS [TrackColumnsUpdated],
       -- System-versioning round-trip (#369): emit IsTemporal only when true. sys.tables.temporal_type is
       -- 2016+, so it is read into @v_IsTemporal via the version-gated dynamic pre-stage above (0 below 2016).
       CASE WHEN @v_IsTemporal = 1 THEN 'true' END AS [IsTemporal],
       -- History table identity/retention -- populated by the version-gated dynamic block above (NULL pre-2016).
       CASE WHEN @v_HistTableSchema IS NOT NULL THEN QUOTENAME(@v_HistTableSchema) END AS [HistoryTableSchema],
       CASE WHEN @v_HistTableName IS NOT NULL THEN QUOTENAME(@v_HistTableName) END AS [HistoryTableName],
       @v_HistRetentionText AS [HistoryRetentionPeriod],
       -- Sticky drop-protection marker (only when set true). Read from the PreventDrop extended property. #270
       CASE WHEN (SELECT CONVERT(NVARCHAR(50), [value])
                    FROM fn_listextendedproperty(N'PreventDrop', N'Schema', @p_Schema, N'Table', @p_Table, default, default)) = 'true'
            THEN 'true' END AS [PreventDrop],
       -- MS_Description is the one extended property with a key of its own; it stays out of the ExtendedProperties bag below.
       (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, default, default)) AS [Description],
       (SELECT 'true' AS [@json:Array],
                       QUOTENAME(c.COLUMN_NAME) AS [Name],
                       CASE WHEN ut.is_user_defined = 1 THEN USER_TYPE_NAME ELSE UPPER(USER_TYPE COLLATE Latin1_General_BIN2) END + SchemaSmith.fn_ColumnTypeArguments(USER_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, ISNULL(NUMERIC_SCALE, sc.scale), DATETIME_PRECISION,
                                               CASE WHEN sc.xml_collection_id <> 0
                                                    THEN (SELECT CASE WHEN sc.is_xml_document = 1 THEN 'DOCUMENT ' ELSE '' END + QUOTENAME(SCHEMA_NAME(xc.[schema_id])) + '.' + QUOTENAME(xc.[name]) FROM sys.xml_schema_collections xc WHERE xc.xml_collection_id = sc.xml_collection_id)
                                                    END,
                                               sc.is_rowguidcol) +
                                          CASE WHEN ic.column_id IS NOT NULL
                                               THEN ' IDENTITY(' + CONVERT(NVARCHAR(20), ic.seed_value) + ', ' + CONVERT(NVARCHAR(20), ic.increment_value) + ')' +
                                                    CASE WHEN ic.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END
                                               ELSE '' END AS [DataType],
                       CASE WHEN c.IS_NULLABLE = 'YES' THEN 'true' ELSE 'false' END AS [Nullable],
		               -- A bound default (parent_object_id 0) is left out; the warning at the top names it.
		               -- See the JSON twin: a period column's default is the deploy's, not the author's.
		               CASE WHEN ISNULL(cm.GeneratedAlwaysType, 0) IN (1, 2) THEN NULL
		                    WHEN NOT EXISTS (SELECT 1 FROM sys.objects bd WHERE bd.[object_id] = sc.default_object_id AND bd.parent_object_id = 0)
		                    THEN NULLIF(SchemaSmith.fn_StripParenWrapping(COLUMN_DEFAULT), 'NULL') END AS [Default],
                       -- A single-column check SQL Server named itself (CK__...) is the column's CheckExpression; one with a
                       -- name of its own stays in CheckConstraints under that name, which the fold used to lose. TOP 1 by
                       -- name: a second system-named check on the same column goes to CheckConstraints too, rather than
                       -- failing the scalar subquery.
                       (SELECT TOP 1 SchemaSmith.fn_StripParenWrapping([definition])
                          FROM sys.check_constraints
                          WHERE parent_object_id = st.[object_id]
                            AND parent_column_id = sc.column_id
                            AND is_system_named = 1
                          ORDER BY [name]) AS [CheckExpression],
                       SchemaSmith.fn_StripParenWrapping(cc.[definition]) AS ComputedExpression,
                       CASE WHEN ISNULL(cc.is_persisted, 0) = 1 THEN 'true' ELSE 'false' END AS [Persisted],
                       CASE WHEN sc.is_sparse = 1 THEN 'true' ELSE 'false' END AS [Sparse],
                       -- FILESTREAM round-trip -- emitted only when set.
                       CASE WHEN sc.is_filestream = 1 THEN 'true' END AS [FileStream],
                       -- Written only for an unpadded column, as the JSON twin.
                       CASE WHEN sc.is_ansi_padded = 0 AND TYPE_NAME(sc.system_type_id) IN ('char', 'varchar', 'binary', 'varbinary')
                                 AND cc.[object_id] IS NULL AND cm.EncryptionType IS NULL
                            THEN 'false' END AS [AnsiPadding],
                       CASE WHEN sc.is_column_set = 1 THEN 'true' ELSE 'false' END AS [IsColumnSet],
                       NULLIF(sc.collation_name, @v_DatabaseCollation) AS [Collation],
                       cm.MaskingFunction COLLATE DATABASE_DEFAULT AS DataMaskFunction,
                       ISNULL(cm.EncryptionType, 'NONE') COLLATE DATABASE_DEFAULT AS EncryptionType,
                       cm.EncryptionKey COLLATE DATABASE_DEFAULT AS EncryptionKey,
                       cm.EncryptionAlgorithm COLLATE DATABASE_DEFAULT AS EncryptionAlgorithm,
                       CASE cm.GeneratedAlwaysType WHEN 1 THEN 'RowStart' WHEN 2 THEN 'RowEnd' WHEN 7 THEN 'TransactionIdStart' WHEN 8 THEN 'TransactionIdEnd' WHEN 9 THEN 'SequenceNumberStart' WHEN 10 THEN 'SequenceNumberEnd' END AS [GeneratedAlways],
                       CASE WHEN ISNULL(cm.GeneratedAlwaysType, 0) IN (1, 2, 7, 8, 9, 10) AND COLUMNPROPERTY(st.[object_id], c.COLUMN_NAME, 'IsHidden') = 1 THEN 'true' END AS [Hidden],
                       (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Column', c.COLUMN_NAME)) AS [Description],
                       (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                          FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Column', c.COLUMN_NAME) ep
                          WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
                          FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
                  FROM INFORMATION_SCHEMA.COLUMNS c
                  JOIN sys.columns sc ON sc.[object_id] = st.[object_id] AND sc.[name] = c.COLUMN_NAME
                  -- USER_TYPE_NAME: as in GenerateTableJson, each part bracketed only when DDL needs it.
                  JOIN (SELECT CASE WHEN SCHEMA_NAME(typ.[schema_id]) IN ('sys', 'dbo')
                                    THEN '' ELSE SCHEMA_NAME(typ.[schema_id]) + '.' END + typ.[name] AS USER_TYPE,
                               CASE WHEN typ.is_user_defined = 0 THEN NULL
                                    WHEN SCHEMA_NAME(typ.[schema_id]) = 'dbo' THEN SchemaSmith.fn_QuoteNameIfNeeded(typ.[name])
                                    ELSE SchemaSmith.fn_QuoteNameIfNeeded(SCHEMA_NAME(typ.[schema_id])) + '.' + SchemaSmith.fn_QuoteNameIfNeeded(typ.[name]) END AS USER_TYPE_NAME, typ.user_type_id, typ.is_user_defined
                          FROM sys.types typ) ut ON ut.user_type_id = sc.user_type_id
                  LEFT JOIN sys.computed_columns cc ON cc.[object_id] = st.[object_id]
                                                                 AND cc.[name] = c.COLUMN_NAME
                  LEFT JOIN sys.identity_columns ic ON ic.[object_id] = st.[object_id]
                                                                 AND ic.[Name] = c.COLUMN_NAME
                  LEFT JOIN #ColMeta cm ON cm.[column_id] = sc.column_id
                  WHERE c.TABLE_SCHEMA = t.TABLE_SCHEMA
                    AND c.TABLE_NAME = t.TABLE_NAME
                    -- Exclude the temporal period columns (GENERATED ALWAYS AS ROW START/END); regenerated
                    -- from IsTemporal on apply (#369). generated_always_type is 2016+ -> staged into #ColMeta
                    -- (0 below 2016, where no period columns exist).
                    AND (ISNULL(cm.GeneratedAlwaysType, 0) = 0 OR (cm.GeneratedAlwaysType IN (1, 2) AND @v_PeriodColumnsDeclared = 1)
                         -- A ledger table's generated column is written only when it is not the engine's own; see the JSON twin.
                         OR (cm.GeneratedAlwaysType IN (7, 8, 9, 10) AND (c.COLUMN_NAME <> CASE cm.GeneratedAlwaysType WHEN 7 THEN 'ledger_start_transaction_id' WHEN 8 THEN 'ledger_end_transaction_id' WHEN 9 THEN 'ledger_start_sequence_number' ELSE 'ledger_end_sequence_number' END OR ISNULL(COLUMNPROPERTY(st.[object_id], c.COLUMN_NAME, 'IsHidden'), 0) = 0)))
                    -- and the graph pseudo-columns staged above (empty below 2017).
                    AND NOT EXISTS (SELECT 1 FROM #GraphCols g WITH (NOLOCK) WHERE g.[column_id] = sc.column_id)
                    -- and every hidden column: what remains of one after GENERATED ALWAYS and graph is a dropped
                    -- ledger column (2022), kept hidden by the engine; extracted, it came back visible on deploy.
                    -- COLUMNPROPERTY is NULL where IsHidden is unknown (before 2016).
                    AND (ISNULL(COLUMNPROPERTY(st.[object_id], c.COLUMN_NAME, 'IsHidden'), 0) = 0 OR ISNULL(cm.GeneratedAlwaysType, 0) IN (1, 2, 7, 8, 9, 10))
                  -- Column sequence: 'Name' (default) or 'Physical', as GenerateTableJSON orders it.
                  ORDER BY CASE WHEN @p_ObjectOrder = 'Physical' THEN c.ORDINAL_POSITION END,
                           CASE WHEN @p_ObjectOrder = 'Physical' THEN NULL ELSE c.COLUMN_NAME END
                  FOR XML PATH('Columns'), TYPE),
       (SELECT 'true' AS [@json:Array],
               QUOTENAME([Name]) AS [Name],
               -- Same per-partition aggregation as the table-level [CompressionType] above.
               (SELECT CASE COUNT(DISTINCT p.data_compression_desc)
                          WHEN 0 THEN NULL
                          WHEN 1 THEN MIN(p.data_compression_desc)
                          ELSE 'MIXED'
                        END COLLATE DATABASE_DEFAULT
                  FROM sys.partitions AS p
                  WHERE p.[object_id] = si.[object_id]
                    AND p.index_id = si.index_id) AS [CompressionType],
               -- Memory-optimized hash-index bucket count (#J1/#8): emit only for a hash index, matching the
               -- JSON twin. #HashIndexMeta is empty below 2014, so this is NULL (dropped) on the old binaries
               -- the XML tier also serves.
               (SELECT him.[bucket_count] FROM #HashIndexMeta him WHERE him.[index_id] = si.index_id) AS [BucketCount],
               -- Same emit-only-when-non-default rule as the table-level [FileGroup] above -- see JSON twin.
               (SELECT QUOTENAME(fg.[name])
                  FROM sys.filegroups fg
                 WHERE fg.data_space_id = si.data_space_id
                   AND fg.is_default = 0) AS [FileGroup],
               -- Partition placement (#partitioning, K1): read from si's OWN data space, independently of
               -- the table's. An index is not required to be aligned -- a nonclustered index on a
               -- partitioned table may sit on one filegroup, and an index on an ordinary heap may itself be
               -- partitioned -- so inferring either from the other would lose a real design.
               (SELECT QUOTENAME(ds.[name])
                  FROM sys.data_spaces ds
                 WHERE ds.data_space_id = si.data_space_id
                   AND ds.[type] = 'PS') AS [PartitionScheme],
               (SELECT QUOTENAME(pc.[name])
                  FROM sys.data_spaces ds
                  JOIN sys.index_columns pic ON pic.[object_id] = si.[object_id]
                                                          AND pic.index_id = si.index_id
                                                          AND pic.partition_ordinal = 1
                  JOIN sys.columns pc ON pc.[object_id] = pic.[object_id]
                                                   AND pc.column_id = pic.column_id
                 WHERE ds.data_space_id = si.data_space_id
                   AND ds.[type] = 'PS') AS [PartitionColumn],
               CASE WHEN is_primary_key = 1 THEN 'true' ELSE 'false' END AS [PrimaryKey],
               CASE WHEN is_unique = 1 THEN 'true' ELSE 'false' END AS [Unique],
               CASE WHEN is_unique_constraint = 1 THEN 'true' ELSE 'false' END AS [UniqueConstraint],
               CASE WHEN [type] IN (1, 5) THEN 'true' ELSE 'false' END AS [Clustered],
               CASE WHEN [type] IN (5, 6) THEN 'true' ELSE 'false' END AS [ColumnStore],
               CASE WHEN fill_factor = 100 THEN 0 ELSE fill_factor END AS [FillFactor],
               CASE WHEN ignore_dup_key = 1 THEN 'true' ELSE 'false' END AS [IgnoreDuplicateKey],
               CASE WHEN is_padded = 1 THEN 'true' ELSE 'false' END AS [PadIndex],
               CASE WHEN is_disabled = 1 THEN 'true' ELSE 'false' END AS [Disabled],
               {{ColumnStoreOrderList}} AS [Order],
               STUFF((SELECT ',' + CASE WHEN g.column_id IS NULL THEN QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) COLLATE DATABASE_DEFAULT ELSE g.PseudoName END + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                  FROM sys.index_columns ic
                  LEFT JOIN #GraphKeyParts g ON g.[object_id] = ic.[object_id] AND g.column_id = ic.column_id
                  WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 0 AND (ic.key_ordinal > 0 OR si.[type] NOT IN (1, 2))
                  ORDER BY key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [IndexColumns],
               STUFF((SELECT ',' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))
                  FROM sys.index_columns ic
                  WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 1
                  ORDER BY index_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [IncludeColumns],
			   CASE WHEN has_filter = 1 THEN SchemaSmith.fn_StripParenWrapping(filter_definition) ELSE NULL END AS [FilterExpression],
               COALESCE((SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', si.[Name])),
                        (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Constraint', si.[Name]))) AS [Description],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM (SELECT ISNULL(i.[Name], c.[Name]) AS [Name], RTRIM(COALESCE(CONVERT(NVARCHAR(MAX), c.[Value]) + ' ', '') + COALESCE(CONVERT(NVARCHAR(MAX), i.[Value]), '')) AS [Value]
                          FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', si.[Name]) i
                          FULL OUTER JOIN fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', si.[Name]) c ON i.[Name] = c.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.indexes si
          WHERE si.[object_id] = st.[object_id]
            AND NOT EXISTS (SELECT * FROM sys.xml_indexes xi WHERE xi.[object_id] = si.[object_id] AND xi.index_id = si.index_id)
            -- Kinds a package cannot declare yet (spatial, JSON) are left out, and SchemaTongs warns for each.
            AND si.[type] IN ({{RenderableIndexTypes}})
            AND is_hypothetical = 0
            AND index_id > 0
            -- GRAPH_UNIQUE_INDEX_<guid> over the graph_id column, which no package can declare. An index a user
            -- made over $from_id / $to_id renders its key parts as those names (#GraphKeyParts) and stays.
            AND NOT EXISTS (SELECT 1 FROM sys.index_columns gic
                            JOIN #GraphKeyParts g ON g.[object_id] = gic.[object_id] AND g.column_id = gic.column_id
                           WHERE gic.[object_id] = si.[object_id] AND gic.index_id = si.index_id AND g.graph_type = 1)
          ORDER BY [Name]
          FOR XML PATH('Indexes'), TYPE),
       (SELECT 'true' AS [@json:Array],
               QUOTENAME(i.[name] COLLATE DATABASE_DEFAULT) AS [Name],
               QUOTENAME(COL_NAME(i.[Object_id], ic.column_id)) AS [Column],
               CASE WHEN i.using_xml_index_id IS NULL THEN 'true' ELSE 'false' END AS [IsPrimary],
               (SELECT QUOTENAME([Name] COLLATE DATABASE_DEFAULT) FROM sys.xml_indexes i2 WHERE i2.[object_id] = i.[object_id] AND i2.index_id = i.using_xml_index_id AND i.using_xml_index_id IS NOT NULL) AS [PrimaryIndex],
               i.secondary_type_desc COLLATE DATABASE_DEFAULT AS [SecondaryIndexType],
               -- See the JSON twin.
               (SELECT (SELECT 'true' AS [@json:Array], n.[Prefix], n.[Uri] FROM #SelectiveXmlNamespaces n
                          WHERE n.[object_id] = i.[object_id] AND n.index_id = i.index_id ORDER BY n.[Prefix] FOR XML PATH('Namespaces'), TYPE),
                       (SELECT 'true' AS [@json:Array], p.[Name], p.[Path], p.[Type], p.[MaxLength], CASE WHEN p.[Singleton] = 1 THEN 'true' END AS [SingletonCardinality]
                          FROM #SelectiveXmlPaths p
                          WHERE p.[object_id] = i.[object_id] AND p.index_id = i.index_id ORDER BY p.path_id FOR XML PATH('Paths'), TYPE)
                  WHERE EXISTS (SELECT 1 FROM #SelectiveXmlIndexes s WHERE s.[object_id] = i.[object_id] AND s.index_id = i.index_id AND s.[ForPath] IS NULL)
                  FOR XML PATH('Selective'), TYPE),
               (SELECT s.[ForPath] FROM #SelectiveXmlIndexes s WHERE s.[object_id] = i.[object_id] AND s.index_id = i.index_id) AS [ForPath],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', i.[Name])) AS [Description],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', i.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.xml_indexes i
          JOIN sys.index_columns ic ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id
          WHERE i.[object_id] = st.[object_id]
          ORDER BY i.[Name]
          FOR XML PATH('XmlIndexes'), TYPE),
       -- Spatial indexes: see the JSON twin.
       (SELECT 'true' AS [@json:Array],
               QUOTENAME(i.[name] COLLATE DATABASE_DEFAULT) AS [Name],
               QUOTENAME(COL_NAME(i.[object_id], ic.column_id)) AS [Column],
               i.tessellation_scheme COLLATE DATABASE_DEFAULT AS [Tessellation],
               tz.bounding_box_xmin AS [BoundingBox/XMin], tz.bounding_box_ymin AS [BoundingBox/YMin],
               tz.bounding_box_xmax AS [BoundingBox/XMax], tz.bounding_box_ymax AS [BoundingBox/YMax],
               tz.level_1_grid_desc COLLATE DATABASE_DEFAULT AS [Grids/Level1], tz.level_2_grid_desc COLLATE DATABASE_DEFAULT AS [Grids/Level2],
               tz.level_3_grid_desc COLLATE DATABASE_DEFAULT AS [Grids/Level3], tz.level_4_grid_desc COLLATE DATABASE_DEFAULT AS [Grids/Level4],
               tz.cells_per_object AS [CellsPerObject],
               NULLIF(i.fill_factor, 0) AS [FillFactor],
               NULLIF((SELECT MAX(p.data_compression_desc) FROM sys.internal_tables it JOIN sys.partitions p ON p.[object_id] = it.[object_id] AND p.index_id = 1
                        WHERE it.parent_object_id = i.[object_id] AND it.parent_minor_id = i.index_id) COLLATE DATABASE_DEFAULT, 'NONE') AS [CompressionType],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', i.[name])) AS [Description],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', i.[name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.spatial_indexes i
          JOIN sys.spatial_index_tessellations tz ON tz.[object_id] = i.[object_id] AND tz.index_id = i.index_id
          JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
          WHERE i.[object_id] = st.[object_id]
          ORDER BY i.[name]
          FOR XML PATH('SpatialIndexes'), TYPE),
       -- JSON indexes: see the JSON twin.
       (SELECT 'true' AS [@json:Array],
               QUOTENAME(l.[Name]) AS [Name], l.[Column] AS [Column],
               (SELECT 'true' AS [@json:Array], p.[Path] AS [text()]
                  FROM #LiveJsonIndexPaths p
                  WHERE p.[object_id] = l.[object_id] AND p.index_id = l.index_id AND p.[Path] <> '$'
                  ORDER BY p.[Path] COLLATE Latin1_General_BIN2
                  FOR XML PATH('Paths'), TYPE),
               CASE WHEN l.[OptimizeForArraySearch] = 1 THEN 'true' END AS [OptimizeForArraySearch],
               l.[FillFactor] AS [FillFactor],
               NULLIF(l.[Compression], 'NONE') AS [CompressionType],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', l.[Name])) AS [Description],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', l.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM #LiveJsonIndexes l
          WHERE l.[object_id] = st.[object_id]
          ORDER BY l.[Name]
          FOR XML PATH('JsonIndexes'), TYPE),
	   (SELECT 'true' AS [@json:Array],
               QUOTENAME([Name]) AS [Name],
               STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[parent_object_id], fc.parent_column_id))
                            FROM sys.foreign_key_columns fc
                            WHERE fk.[object_id] = fc.[constraint_object_id]
                            ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [Columns],
               QUOTENAME(OBJECT_SCHEMA_NAME(referenced_object_id)) AS RelatedTableSchema,
               QUOTENAME(OBJECT_NAME(referenced_object_id)) AS RelatedTable,
               STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[referenced_object_id], fc.referenced_column_id))
                            FROM sys.foreign_key_columns fc
                            WHERE fk.[object_id] = fc.[constraint_object_id]
                            ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [RelatedColumns],
               REPLACE(fk.delete_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT AS [DeleteAction],
               REPLACE(fk.update_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT AS [UpdateAction],
               CASE WHEN fk.is_disabled = 1 THEN 'false' END AS [Enforced],
               CASE WHEN fk.is_not_trusted = 1 THEN 'false' END AS [Validated],
               CASE WHEN fk.is_not_for_replication = 1 THEN 'true' END AS [NotForReplication],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', fk.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.foreign_keys fk
          WHERE fk.parent_object_id = st.[object_id]
          ORDER BY [Name]
          FOR XML PATH('ForeignKeys'), TYPE),
       (SELECT 'true' AS [@json:Array],
               QUOTENAME([Name]) AS [Name],
               STUFF((SELECT ',' + QUOTENAME(COL_NAME(sc.[object_id], sc.column_id))
                  FROM sys.stats_columns sc
                  WHERE s.[object_id] = sc.[object_id] AND s.stats_id = sc.stats_id
                  ORDER BY sc.stats_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [Columns],
               SchemaSmith.fn_StripParenWrapping([filter_definition]) AS FilterExpression,
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Statistic', s.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.stats s
          WHERE [object_id] = st.[object_id]
            AND auto_created = 0
            AND user_created = 1
            AND NOT EXISTS (SELECT 1 FROM #TempStats ts WITH (NOLOCK) WHERE ts.[object_id] = s.[object_id] AND ts.stats_id = s.stats_id)  -- exclude 2012+ temporary stats (staged above; empty pre-2012)
            -- The flags above decide what is a user statistic; a name is not evidence either way.
          ORDER BY [Name]
          FOR XML PATH('Statistics'), TYPE),
       (SELECT 'true' AS [@json:Array],
               QUOTENAME([Name]) AS [Name],
               SchemaSmith.fn_StripParenWrapping([definition]) AS [Expression],
               CASE WHEN cc.is_disabled = 1 THEN 'false' END AS [Enforced],
               CASE WHEN cc.is_not_trusted = 1 THEN 'false' END AS [Validated],
               CASE WHEN cc.is_not_for_replication = 1 THEN 'true' END AS [NotForReplication],
               (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
                  FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', cc.[Name]) ep
                  WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)
                  FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
          FROM sys.check_constraints cc
          WHERE parent_object_id = st.[object_id]
            -- Table-level, or bound to a column but not the one system-named check that column's CheckExpression carries.
            AND (parent_column_id = 0
                 OR cc.[name] <> ISNULL((SELECT TOP 1 x.[name] FROM sys.check_constraints x
                                   WHERE x.parent_object_id = cc.parent_object_id AND x.parent_column_id = cc.parent_column_id
                                     AND x.is_system_named = 1
                                   ORDER BY x.[name]), ''))
          ORDER BY [Name]
          FOR XML PATH('CheckConstraints'), TYPE),
       (SELECT 'true' AS [@json:Array],
               QUOTENAME(ec.[ConstraintName]) AS [Name],
               (SELECT 'true' AS [@json:Array], c.[FromTable], c.[ToTable]
                  FROM #EdgeConstraintsCat c WITH (NOLOCK)
                 WHERE c.[ConstraintName] = ec.[ConstraintName]
                 ORDER BY c.[ClauseNumber]
                 FOR XML PATH('Clauses'), TYPE),
               ec.[DeleteAction]
          FROM (SELECT DISTINCT [ConstraintName], [DeleteAction] FROM #EdgeConstraintsCat WITH (NOLOCK)) ec
          ORDER BY [Name]
          FOR XML PATH('EdgeConstraints'), TYPE),
       (SELECT FullTextCatalog = QUOTENAME((SELECT c.[name] FROM sys.fulltext_catalogs c WHERE c.fulltext_catalog_id = fi.fulltext_catalog_id)),
               KeyIndex = QUOTENAME((SELECT i.[Name] FROM sys.indexes i WHERE i.[object_id] = fi.[object_id] AND i.[index_id] = fi.[unique_index_id])),
               ChangeTracking = change_tracking_state_desc,
               [StopList] = CASE WHEN fi.stoplist_id IS NULL THEN 'OFF' ELSE QUOTENAME((SELECT fs.[name] FROM sys.fulltext_stoplists fs WHERE fs.stoplist_id = fi.stoplist_id)) END,
               STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[object_id], fc.column_id)) +
                                       CASE WHEN fc.type_column_id IS NOT NULL
                                            THEN ' TYPE COLUMN ' + QUOTENAME(COL_NAME(fc.[object_id], fc.type_column_id)) + ''
                                            ELSE '' END +
                                       -- Full-text LANGUAGE churn: same emit-only-when-non-default rule and
                                       -- byte-identical contract as the JSON twin (GenerateTableJson.sql). Kept
                                       -- as a JOIN (not a subquery) here too even though FOR XML PATH's
                                       -- correlated-subquery form would compile -- the two rendering forms must
                                       -- never be allowed to diverge again. NULL collation (non-character
                                       -- column) has no default to compare against, so LANGUAGE is always
                                       -- emitted for it -- see GenerateTableJson.sql for the full rationale.
                                       CASE WHEN c.collation_name IS NULL OR fc.language_id <> COLLATIONPROPERTY(c.collation_name, 'LCID')
                                            THEN ' LANGUAGE ' + CAST(fc.language_id AS NVARCHAR(10))
                                            ELSE '' END
                                       + CASE WHEN EXISTS (SELECT 1 FROM #SemanticCols sc
                                                             WHERE sc.[object_id] = fc.[object_id] AND sc.column_id = fc.column_id)
                                              THEN ' STATISTICAL_SEMANTICS' ELSE '' END
                  FROM sys.fulltext_index_columns fc
                  JOIN sys.columns c ON c.[object_id] = fc.[object_id] AND c.column_id = fc.column_id
                  WHERE fi.[object_id] = fc.[object_id]
                  ORDER BY COL_NAME(fc.[object_id], fc.column_id) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [Columns]
          FROM sys.fulltext_indexes fi
          WHERE fi.[object_id] = st.[object_id]
          FOR XML PATH('FullTextIndex'), TYPE),
       (SELECT ep.[Name] AS [@n], CONVERT(NVARCHAR(MAX), ep.[Value]) AS [*]
          FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, default, default) ep
          WHERE ep.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND ep.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description'
          FOR XML PATH('p'), ROOT('ExtendedProperties'), TYPE) AS [Extensions]
  FROM INFORMATION_SCHEMA.TABLES t
  JOIN sys.tables st ON st.[object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table))
  LEFT JOIN sys.change_tracking_tables ctt ON ctt.[object_id] = st.[object_id]
  WHERE TABLE_NAME = @p_Table
    AND TABLE_SCHEMA = @p_Schema
  FOR XML PATH('Table')
