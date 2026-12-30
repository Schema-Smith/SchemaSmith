-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.GenerateTableJSON', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.GenerateTableJSON
GO
CREATE PROCEDURE SchemaSmith.GenerateTableJSON 
  @p_Schema SYSNAME = 'dbo',
  @p_Table SYSNAME,
  @p_ObjectOrder SYSNAME = 'Name'
  -- 'Name' (default, alphabetical) or 'Physical' (the table's own column order).
  --
  -- COLUMNS ONLY, and that is the whole story rather than a layering detail. Indexes, foreign keys,
  -- check constraints, statistics and XML indexes are ALWAYS emitted in name order below, whatever
  -- this argument says: 'Physical' has no meaning for a set with no physical sequence. This proc is
  -- the only thing that orders them -- nothing re-sequences the lists after it returns. A comment
  -- here used to say the caller did, and it was describing a helper that had no callers.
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
-- SchemaSmith-internal extended properties to exclude from extraction (one-line change to add new names)
DECLARE @InternalEPNames TABLE ([Name] NVARCHAR(128))
INSERT @InternalEPNames VALUES (N'ProductName'), (N'PreventDrop'), (N'SchemaSmith_SuspendedHistory')  -- PreventDrop is a SchemaSmith ownership marker, not a user extended property (#270)

-- Ledger (#ledger) is SQL Server 2022, and this proc is a plain CREATE PROCEDURE -- every column it
-- names is bound when the proc is created, so a static sys.tables.ledger_type_desc reference would fail
-- to create the helper at all on a 2017 or 2019 target. Read it through a version-guarded dynamic
-- statement instead, which stays NULL below 2022 where ledger tables cannot exist. Same pattern the XML
-- twin already uses for its 2016/2017-only reads.
DECLARE @v_Ledger NVARCHAR(12) = NULL
IF SchemaSmith.fn_ServerMajorVersion() >= 16
  EXEC sp_executesql N'
    SELECT @p_Ledger = CASE ledger_type_desc WHEN ''APPEND_ONLY_LEDGER_TABLE'' THEN ''AppendOnly''
                                             WHEN ''UPDATABLE_LEDGER_TABLE'' THEN ''Updatable'' END
      FROM sys.tables
     WHERE [object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + ''.'' + QUOTENAME(@p_Table));',
    N'@p_Schema NVARCHAR(128), @p_Table NVARCHAR(128), @p_Ledger NVARCHAR(12) OUTPUT',
    @p_Schema = @p_Schema, @p_Table = @p_Table, @p_Ledger = @v_Ledger OUTPUT
-- The ledger view (2022), written only for the members that differ from the engine's defaults.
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

DECLARE @v_CdcFilegroup NVARCHAR(260) = NULL
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  EXEC sp_executesql N'
    SELECT @p_Fg = CASE WHEN fg.is_default = 0 THEN QUOTENAME(fg.[name]) END
      FROM (SELECT TOP 1 ct.filegroup_name FROM cdc.change_tables ct WITH (NOLOCK)
             WHERE ct.source_object_id = OBJECT_ID(QUOTENAME(@p_Schema) + ''.'' + QUOTENAME(@p_Table))
             ORDER BY ct.create_date DESC, ct.[object_id] DESC) newest
      JOIN sys.filegroups fg ON fg.[name] = newest.filegroup_name;',
    N'@p_Schema NVARCHAR(128), @p_Table NVARCHAR(128), @p_Fg NVARCHAR(260) OUTPUT',
    @p_Schema = @p_Schema, @p_Table = @p_Table, @p_Fg = @v_CdcFilegroup OUTPUT
-- #426. Net changes from the newest capture instance, emitted only when ON: off is what an unset value deploys, so
-- a package whose instances have it off gains no key. CdcIndexName only when the instance identifies rows by an index
-- other than the primary key, which is what an unset value deploys. Both need the index to still exist, since a
-- declaration naming a missing one is refused.
DECLARE @v_CdcNetChanges BIT = NULL, @v_CdcIndexName NVARCHAR(260) = NULL
IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  EXEC sp_executesql N'
    SELECT TOP 1 @p_Net = CASE WHEN ct.supports_net_changes = 1 AND i.index_id IS NOT NULL THEN 1 ELSE 0 END,
                 @p_Idx = CASE WHEN i.is_primary_key = 0 THEN QUOTENAME(i.[name]) END
      FROM cdc.change_tables ct WITH (NOLOCK)
      LEFT JOIN sys.indexes i ON i.[object_id] = ct.source_object_id AND i.[name] = ct.index_name
     WHERE ct.source_object_id = OBJECT_ID(QUOTENAME(@p_Schema) + ''.'' + QUOTENAME(@p_Table))
     ORDER BY ct.create_date DESC, ct.[object_id] DESC;',
    N'@p_Schema NVARCHAR(128), @p_Table NVARCHAR(128), @p_Net BIT OUTPUT, @p_Idx NVARCHAR(260) OUTPUT',
    @p_Schema = @p_Schema, @p_Table = @p_Table, @p_Net = @v_CdcNetChanges OUTPUT, @p_Idx = @v_CdcIndexName OUTPUT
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
     WHERE ec.parent_object_id = OBJECT_ID(QUOTENAME(@p_Schema) + ''.'' + QUOTENAME(@p_Table))',
    N'@p_Schema NVARCHAR(128), @p_Table NVARCHAR(128)', @p_Schema = @p_Schema, @p_Table = @p_Table
{{CollectSelectiveXmlIndexes}}
{{CollectJsonIndexes}}
SELECT [Line] FROM SchemaSmith.fn_FormatJson((
SELECT QUOTENAME(TABLE_SCHEMA) AS [Schema],
       QUOTENAME(TABLE_NAME) AS [Name],
       -- sys.partitions is one row PER PARTITION, and compression can legitimately differ across
       -- partitions of the same index -- a scalar read here raised Msg 512 on a partitioned table.
       -- Aggregate instead: a single shared value round-trips as before; non-uniform compression
       -- emits 'MIXED', a sentinel outside Quench's managed NONE/ROW/PAGE/COLUMNSTORE* set so
       -- re-deploy leaves an already-mixed table alone rather than flattening it to one value.
       COALESCE((SELECT CASE COUNT(DISTINCT p.data_compression_desc)
                           WHEN 0 THEN NULL
                           WHEN 1 THEN MIN(p.data_compression_desc)
                           ELSE 'MIXED'
                         END COLLATE DATABASE_DEFAULT
                   FROM sys.partitions AS p
                   WHERE p.[object_id] = st.[object_id]
                     AND p.index_id < 2), 'NONE') AS [CompressionType],
       -- {{XmlCompressionRead}} resolves to p.xml_compression on SQL Server 2025+ and to a NULL literal
       -- below it, because the COLUMN DOES NOT EXIST before 2025 and naming it would stop this procedure
       -- being created at all. Resolved at kindle time by ForgeKindler, which knows the server version
       -- before it creates anything; see the comment there. NULL means "this server cannot report it",
       -- which SchemaTongs turns into "keep what the package already said" rather than a silent drop.
       (SELECT CASE WHEN MAX(CONVERT(TINYINT, {{XmlCompressionRead}})) = 1 THEN CONVERT(BIT, 1) END
          FROM sys.partitions AS p
          WHERE p.[object_id] = st.[object_id]
            AND p.index_id < 2) AS [XmlCompression],
       -- Filegroup placement (#filegroups): emit only when the table's data (heap/clustered index,
       -- index_id 0/1) lives on a non-default filegroup, so an ordinary table on PRIMARY (or whatever
       -- the target's default filegroup is) stays exactly as minimal as before this change. Filegroups
       -- predate every supported SQL Server version -- no version gate needed.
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
       -- FILESTREAM_ON. Read from the table's filestream data space, which is NOT implied by having
       -- FILESTREAM columns: dropping the last one leaves the assignment behind.
       (SELECT ds.[name] FROM sys.data_spaces ds
         WHERE ds.data_space_id = st.filestream_data_space_id) AS [FileStreamFileGroup],
       -- TEXTIMAGE_ON. Like FILESTREAM_ON above, read from the table's own data space rather than
       -- inferred from its columns -- dropping the last large-object column leaves the assignment.
       -- Only emitted when it is NOT the default filegroup, so an ordinary table gains no key.
       (SELECT lds.[name] FROM sys.data_spaces lds
         JOIN sys.filegroups lfg ON lfg.data_space_id = lds.data_space_id AND lfg.is_default = 0
        WHERE lds.data_space_id = st.lob_data_space_id) AS [TextImageFileGroup],
       -- Emitted only when tracked, like EnableChangeTracking: an explicit false would turn CDC off on a target where it
       -- was enabled outside the package.
       CASE WHEN st.is_tracked_by_cdc = 1 THEN CAST(1 AS BIT) END AS [EnableCDC],
       @v_CdcFilegroup AS [CdcFilegroup],
       CASE WHEN @v_CdcNetChanges = 1 THEN CAST(1 AS BIT) END AS [CdcSupportsNetChanges],
       @v_CdcIndexName AS [CdcIndexName],
       -- Graph tables (#graph). Emitted only when the table IS one, so no existing package gains a
       -- "GraphType": "None" on every table. is_node/is_edge are 2017+, which the JSON tier requires.
       CASE WHEN st.is_node = 1 THEN 'Node' WHEN st.is_edge = 1 THEN 'Edge' END AS [GraphType],
       -- Memory-optimized (#J1). is_memory_optimized and durability_desc are SQL Server 2014 columns,
       -- referenced statically here because the JSON extraction path only ever runs on 2016+ (OPENJSON) --
       -- the XML path is the one that reaches 2008-2012 and gates them. Emitted only when the table IS
       -- memory-optimized, so an ordinary table's package gains no key.
       CASE WHEN st.is_memory_optimized = 1 THEN CONVERT(BIT, 1) END AS [MemoryOptimized],
       CASE WHEN st.is_memory_optimized = 1 THEN st.durability_desc END AS [Durability],
       -- Ledger (#ledger, 2022+). Emitted only when the table IS one. ledger_type_desc is 2022, so
       -- it is read through a version-gated helper rather than referenced here -- see @v_Ledger.
       @v_Ledger AS [Ledger],
       JSON_QUERY(CASE WHEN COALESCE(@v_LvSchema, @v_LvName, @v_LvTx, @v_LvSeq, @v_LvOp, @v_LvOpDesc) IS NOT NULL
                       THEN (SELECT @v_LvSchema AS [Schema], @v_LvName AS [Name], @v_LvTx AS [TransactionIdColumn], @v_LvSeq AS [SequenceNumberColumn],
                                    @v_LvOp AS [OperationTypeColumn], @v_LvOpDesc AS [OperationTypeDescColumn] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) END) AS [LedgerView],
       -- Table-level Change Tracking round-trip. Emitted only when ON, like IsTemporal above: every
       -- extracted package would otherwise gain "EnableChangeTracking": false on every table.
       -- sys.change_tracking_tables shipped with Change Tracking in 2008, so it is safe to read
       -- statically at the floor -- SchemaSmith.fn_RebuildBlockedReason already does.
       CASE WHEN ctt.[object_id] IS NOT NULL THEN CAST(1 AS BIT) END AS [EnableChangeTracking],
       CASE WHEN ctt.is_track_columns_updated_on = 1 THEN CAST(1 AS BIT) END AS [TrackColumnsUpdated],
       -- System-versioning round-trip (#369): emit IsTemporal so an extracted temporal table re-deploys
       -- as temporal (previously omitted -> silently lost on round-trip). Only when true, to keep non-
       -- temporal tables minimal. sys.tables.temporal_type is 2016+ (safe at the current 2017 floor;
       -- gate this + generated_always_type below when the SQL Server floor drops below 2016).
       CASE WHEN st.temporal_type = 2 THEN CAST(1 AS BIT) END AS [IsTemporal],
       -- History table identity/retention (#depth-gap): emit only when they deviate from SchemaSmith's own
       -- apply-side default (same schema, "<Table>_Hist", INFINITE retention) so a default-named temporal
       -- table's JSON stays exactly as minimal as it was before this change. history_table_id is 2016;
       -- history_retention_period(_unit_desc) are 2017 (system-versioned tables are 2016, a retention
       -- policy on them is 2017). Both are safe to reference STATICALLY here -- but because of the
       -- ENCODING gate, not the server floor: CompatEncoding selects JSON only at major >= 14 (the JSON
       -- path's STRING_AGG is 2017), so this proc never kindles on a binary lacking either. The XML twin
       -- has no such shield and must gate the retention reads at >= 14 explicitly; see the note there.
       CASE WHEN st.temporal_type = 2 AND (hs.[name] <> TABLE_SCHEMA OR h.[name] <> TABLE_NAME + '_Hist')
            THEN QUOTENAME(hs.[name]) END AS [HistoryTableSchema],
       CASE WHEN st.temporal_type = 2 AND (hs.[name] <> TABLE_SCHEMA OR h.[name] <> TABLE_NAME + '_Hist')
            THEN QUOTENAME(h.[name]) END AS [HistoryTableName],
       -- Reads history_retention_period_unit_desc ('DAY'/'WEEK'/'MONTH'/'YEAR'/'INFINITE') rather than the
       -- numeric history_retention_period_unit code: the desc needs no separately-maintained code table
       -- (its 4 finite values pluralize by simple string concatenation), which is exactly what went wrong
       -- here once already -- the numeric codes actually measured on a live server are 3/4/5/6 for
       -- DAY/WEEK/MONTH/YEAR, not the 1/2/3/4 a first pass assumed from documentation. An ELSE branch this
       -- CASE cannot reach today (the 5 values above are exhaustive) still forces a loud runtime error
       -- rather than a silently-dropped-to-NULL retention if Microsoft ever adds a unit: CONVERT(INT,
       -- <text>) always fails to convert non-numeric text, so the surrounding CONVERT(NVARCHAR(10), ...)
       -- keeps this branch's static type consistent with its siblings while still raising Msg 245 with the
       -- offending unit named in the message text.
       -- INFINITE is written out: a package that leaves the property out leaves the live retention alone.
       CASE WHEN st.temporal_type = 2 AND st.history_retention_period_unit_desc = 'INFINITE' THEN 'INFINITE'
            WHEN st.temporal_type = 2
            THEN CAST(st.history_retention_period AS NVARCHAR(10)) + ' ' +
                 CASE st.history_retention_period_unit_desc
                   WHEN 'DAY' THEN 'DAYS' WHEN 'WEEK' THEN 'WEEKS' WHEN 'MONTH' THEN 'MONTHS' WHEN 'YEAR' THEN 'YEARS'
                   ELSE CONVERT(NVARCHAR(10), CONVERT(INT, 'Unrecognized SYSTEM_VERSIONING retention unit: ' + ISNULL(st.history_retention_period_unit_desc, CONVERT(NVARCHAR(20), st.history_retention_period_unit))))
                 END
            END AS [HistoryRetentionPeriod],
       -- Emit the sticky drop-protection marker first-class (only when set true, so unprotected tables stay minimal).
       -- Read from the PreventDrop extended property (excluded from generic Extensions via @InternalEPNames). #270
       CASE WHEN (SELECT CONVERT(NVARCHAR(50), [value])
                    FROM fn_listextendedproperty(N'PreventDrop', N'Schema', @p_Schema, N'Table', @p_Table, default, default)) = 'true'
            THEN CAST(1 AS BIT) END AS [PreventDrop],
       -- MS_Description is the one extended property with a key of its own; it stays out of the ExtendedProperties bag below.
       (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, default, default)) AS [Description],
       (SELECT *
          FROM (SELECT QUOTENAME(c.COLUMN_NAME) AS [Name],
                       CASE WHEN ut.is_user_defined = 1 THEN USER_TYPE_NAME ELSE UPPER(USER_TYPE COLLATE Latin1_General_BIN2) END + SchemaSmith.fn_ColumnTypeArguments(USER_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, ISNULL(NUMERIC_SCALE, sc.scale), DATETIME_PRECISION,
                                               CASE WHEN sc.xml_collection_id <> 0
                                                    THEN (SELECT CASE WHEN sc.is_xml_document = 1 THEN 'DOCUMENT ' ELSE '' END + QUOTENAME(SCHEMA_NAME(xc.[schema_id])) + '.' + QUOTENAME(xc.[name]) FROM sys.xml_schema_collections xc WHERE xc.xml_collection_id = sc.xml_collection_id)
                                                    END,
                                               sc.is_rowguidcol) +
                                          CASE WHEN ic.column_id IS NOT NULL
                                               THEN ' IDENTITY(' + CONVERT(NVARCHAR(20), ic.seed_value) + ', ' + CONVERT(NVARCHAR(20), ic.increment_value) + ')' +
                                                    CASE WHEN ic.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END
                                               ELSE '' END AS [DataType],                   
                       CAST(CASE WHEN c.IS_NULLABLE = 'YES' THEN 1 ELSE 0 END AS BIT) AS [Nullable],
		               -- A bound default (parent_object_id 0) is left out; the warning at the top names it.
		               -- A period column's default is the one the deploy writes to fill existing rows, not the author's.
		               CASE WHEN sc.generated_always_type IN (1, 2) THEN NULL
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
                       ISNULL(cc.is_persisted, CAST(0 AS BIT)) AS [Persisted],
                       sc.is_sparse AS [Sparse],
                       -- FILESTREAM round-trip. Emitted only when set, so no existing package gains
                       -- a false on every column. Both catalog columns predate the 2008 floor.
                       CASE WHEN sc.is_filestream = 1 THEN CAST(1 AS BIT) END AS [FileStream],
                       -- Written only for an unpadded column: an omitted AnsiPadding leaves the column unmanaged.
                       CASE WHEN sc.is_ansi_padded = 0 AND TYPE_NAME(sc.system_type_id) IN ('char', 'varchar', 'binary', 'varbinary')
                                 AND cc.[object_id] IS NULL AND sc.encryption_type IS NULL
                            THEN CAST(0 AS BIT) END AS [AnsiPadding],
                       sc.is_column_set AS [IsColumnSet],
                       NULLIF(sc.collation_name, @v_DatabaseCollation) AS [Collation],
                       mc.masking_function COLLATE DATABASE_DEFAULT AS DataMaskFunction,
                       ISNULL(sc.encryption_type_desc, 'NONE') COLLATE DATABASE_DEFAULT AS EncryptionType,
                       (SELECT QUOTENAME(cek.[name])
                          FROM sys.column_encryption_keys cek
                         WHERE cek.column_encryption_key_id = sc.column_encryption_key_id) COLLATE DATABASE_DEFAULT AS EncryptionKey,
                       sc.encryption_algorithm_name COLLATE DATABASE_DEFAULT AS EncryptionAlgorithm,
                       CASE sc.generated_always_type WHEN 1 THEN 'RowStart' WHEN 2 THEN 'RowEnd' WHEN 7 THEN 'TransactionIdStart' WHEN 8 THEN 'TransactionIdEnd' WHEN 9 THEN 'SequenceNumberStart' WHEN 10 THEN 'SequenceNumberEnd' END AS [GeneratedAlways],
                       CASE WHEN sc.generated_always_type IN (1, 2, 7, 8, 9, 10) AND sc.is_hidden = 1 THEN CAST(1 AS BIT) END AS [Hidden],
                       (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Column', c.COLUMN_NAME)) AS [Description],
                       JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Column', c.COLUMN_NAME) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description') + '}}') AS [Extensions]
                  FROM INFORMATION_SCHEMA.COLUMNS c
                  JOIN sys.columns sc ON sc.[object_id] = st.[object_id] AND sc.[name] = c.COLUMN_NAME
                  -- USER_TYPE_NAME is what the file holds for an alias type: each part bracketed only when DDL needs it
                  -- ([My Code], [Code (eu)], [Order]), so the column can be created from it. USER_TYPE stays bare for
                  -- fn_ColumnTypeArguments.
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
                  LEFT JOIN sys.masked_columns mc ON mc.[object_id] = st.[object_id]
                                                               AND mc.[name] = c.COLUMN_NAME
                  WHERE c.TABLE_SCHEMA = t.TABLE_SCHEMA
                    AND c.TABLE_NAME = t.TABLE_NAME
                    -- Exclude the temporal period columns (GENERATED ALWAYS AS ROW START/END). SchemaSmith
                    -- regenerates ValidFrom/ValidTo from IsTemporal by convention on apply, so emitting them
                    -- as user columns would double-declare them on re-deploy (#369).
                    AND (sc.generated_always_type = 0 OR (sc.generated_always_type IN (1, 2) AND @v_PeriodColumnsDeclared = 1)
                         -- A ledger table's generated column is written only when it is not the engine's own (its name, hidden).
                         OR (sc.generated_always_type IN (7, 8, 9, 10) AND (sc.[name] <> CASE sc.generated_always_type WHEN 7 THEN 'ledger_start_transaction_id' WHEN 8 THEN 'ledger_end_transaction_id' WHEN 9 THEN 'ledger_start_sequence_number' ELSE 'ledger_end_sequence_number' END OR sc.is_hidden = 0)))
                    -- Exclude SQL Server graph pseudo-columns. A node or edge table carries
                    -- system-generated columns ($node_id, $edge_id, $from_id, $to_id, graph_id and
                    -- the *_obj_id pair) whose names end in a per-table GUID, so emitting them
                    -- produces a package that cannot be deployed anywhere -- not even back to the
                    -- database it came from. generated_always_type does NOT catch them (they all
                    -- report 0/NOT_APPLICABLE) and neither does is_hidden (the four $-prefixed ones
                    -- are is_hidden = 0). sys.columns.graph_type is the discriminator: non-null for
                    -- exactly these, null for every user column -- including one merely NAMED like
                    -- them. 2017+, which the JSON ingest tier already requires (STRING_AGG).
                    AND sc.graph_type IS NULL
                    -- and every hidden column: what remains of one after GENERATED ALWAYS and graph is a dropped
                    -- ledger column (2022), kept hidden by the engine; extracted, it came back visible on deploy.
                    -- COLUMNPROPERTY is NULL where IsHidden is unknown (before 2016).
                    AND (ISNULL(COLUMNPROPERTY(st.[object_id], c.COLUMN_NAME, 'IsHidden'), 0) = 0 OR sc.generated_always_type IN (1, 2, 7, 8, 9, 10))) x
          -- Column sequence: 'Name' (default) or 'Physical', the table's own order. The ordinal is looked up
          -- rather than projected: this is SELECT * over the derived table, so adding ORDINAL_POSITION to it
          -- would write the ordinal into the package file. The lookup only runs when Physical is asked for.
          ORDER BY CASE WHEN @p_ObjectOrder = 'Physical'
                        THEN (SELECT c2.ORDINAL_POSITION FROM INFORMATION_SCHEMA.COLUMNS c2
                               WHERE c2.TABLE_SCHEMA = @p_Schema AND c2.TABLE_NAME = @p_Table
                                 AND QUOTENAME(c2.COLUMN_NAME) = x.[Name]) END,
                   CASE WHEN @p_ObjectOrder = 'Physical' THEN NULL ELSE x.[Name] END
          FOR JSON AUTO) AS [Columns],
       (SELECT QUOTENAME([Name]) AS [Name],
               -- Same per-partition aggregation as the table-level [CompressionType] above.
               (SELECT CASE COUNT(DISTINCT p.data_compression_desc)
                          WHEN 0 THEN NULL
                          WHEN 1 THEN MIN(p.data_compression_desc)
                          ELSE 'MIXED'
                        END COLLATE DATABASE_DEFAULT
                  FROM sys.partitions AS p
                  WHERE p.[object_id] = si.[object_id]
                    AND p.index_id = si.index_id) AS [CompressionType],
               -- Same kindle-time resolution as the table-level [XmlCompression] above.
               (SELECT CASE WHEN MAX(CONVERT(TINYINT, {{XmlCompressionRead}})) = 1 THEN CONVERT(BIT, 1) END
                  FROM sys.partitions AS p
                  WHERE p.[object_id] = si.[object_id]
                    AND p.index_id = si.index_id) AS [XmlCompression],
               -- Same emit-only-when-non-default rule as the table-level [FileGroup] above -- a table and
               -- its indexes are commonly split across filegroups on purpose, so this reads si's own
               -- data_space_id independently of the table's.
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
               -- BUCKET_COUNT for a HASH index on a memory-optimized table (#J1). sys.hash_indexes is 2014;
               -- safe statically here because the JSON path is 2016+. NULL for any non-hash index, so an
               -- ordinary index gains no key.
               (SELECT hi.bucket_count FROM sys.hash_indexes hi
                 WHERE hi.[object_id] = si.[object_id] AND hi.index_id = si.index_id) AS [BucketCount],
               is_primary_key AS [PrimaryKey],
               is_unique AS [Unique],
               is_unique_constraint AS [UniqueConstraint], 
               CAST(CASE WHEN [type] IN (1, 5) THEN 1 ELSE 0 END AS BIT) AS [Clustered], 
               CAST(CASE WHEN [type] IN (5, 6) THEN 1 ELSE 0 END AS BIT) AS [ColumnStore], 
               CASE WHEN fill_factor = 100 THEN 0 ELSE fill_factor END AS [FillFactor],
               CONVERT(BIT, ignore_dup_key) AS [IgnoreDuplicateKey],
               CONVERT(BIT, is_padded) AS [PadIndex],
               CONVERT(BIT, is_disabled) AS [Disabled],
               {{ColumnStoreOrderList}} AS [Order],
               (SELECT STRING_AGG(CAST(CASE WHEN g.column_id IS NULL THEN QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) COLLATE DATABASE_DEFAULT ELSE g.PseudoName END + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY key_ordinal)
                  FROM sys.index_columns ic
                  LEFT JOIN #GraphKeyParts g ON g.[object_id] = ic.[object_id] AND g.column_id = ic.column_id
                  WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 0 AND (ic.key_ordinal > 0 OR si.[type] NOT IN (1, 2))) AS [IndexColumns],
               (SELECT STRING_AGG(CAST(QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY index_column_id)
                  FROM sys.index_columns ic
                  WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 1) AS [IncludeColumns],
			   CASE WHEN has_filter = 1 THEN SchemaSmith.fn_StripParenWrapping(filter_definition) ELSE NULL END AS [FilterExpression],
               -- The property may sit on the index or, for a key constraint, on the constraint.
               COALESCE((SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', si.[Name])),
                        (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Constraint', si.[Name]))) AS [Description],
			   JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE([Value], 'json') + '"' AS NVARCHAR(MAX)), ',')
                        FROM (SELECT ISNULL(i.[Name], c.[Name]) AS [Name], RTRIM(COALESCE(CONVERT(NVARCHAR(MAX), c.[Value]) + ' ', '') + COALESCE(CONVERT(NVARCHAR(MAX), i.[Value]), '')) AS [Value]
                                FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', si.[Name]) i
                                FULL OUTER JOIN fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', si.[Name]) c ON i.[Name] = c.[Name]) x
                        WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description')
                   + '}}') AS [Extensions]
          FROM sys.indexes si
          WHERE si.[object_id] = st.[object_id]
            AND NOT EXISTS (SELECT * FROM sys.xml_indexes xi WHERE xi.[object_id] = si.[object_id] AND xi.index_id = si.index_id)
            -- Kinds a package cannot declare yet (spatial, JSON) are left out, and SchemaTongs warns for each.
            AND si.[type] IN ({{RenderableIndexTypes}})
            AND is_hypothetical = 0
            AND index_id > 0
            -- A graph table also gets a system-generated GRAPH_UNIQUE_INDEX_<guid> over its graph_id column.
            -- Both names carry a per-table GUID, so emitting that index is the same undeployable-package
            -- problem as emitting the column. An index a user made over $from_id / $to_id is a different
            -- thing: its key parts render as those names (#GraphKeyParts), which deploy anywhere.
            AND NOT EXISTS (SELECT 1 FROM sys.index_columns gic
                            JOIN #GraphKeyParts gc ON gc.[object_id] = gic.[object_id] AND gc.column_id = gic.column_id
                           WHERE gic.[object_id] = si.[object_id] AND gic.index_id = si.index_id
                             AND gc.graph_type = 1)
          ORDER BY [Name]
          FOR JSON AUTO) AS [Indexes],
       (SELECT QUOTENAME(i.[name] COLLATE DATABASE_DEFAULT) AS [Name],
               QUOTENAME(COL_NAME(i.[Object_id], ic.column_id)) AS [Column],
               CONVERT(BIT, CASE WHEN i.xml_index_type IN (0, 2) THEN 1 ELSE 0 END) AS [IsPrimary],
               (SELECT QUOTENAME([Name] COLLATE DATABASE_DEFAULT) FROM sys.xml_indexes i2 WHERE i2.[object_id] = i.[object_id] AND i2.index_id = i.using_xml_index_id AND i.xml_index_type IN (1, 3)) AS [PrimaryIndex],
               i.secondary_type_desc COLLATE DATABASE_DEFAULT AS [SecondaryIndexType],
               -- An XML index's rows live in an internal node table whose index carries the XML index's name; its
               -- partitions hold the compression. Same kindle-time read as the table-level [XmlCompression].
               (SELECT CASE WHEN MAX(CONVERT(TINYINT, {{XmlCompressionRead}})) = 1 THEN CONVERT(BIT, 1) END
                  FROM sys.internal_tables it
                  JOIN sys.indexes xsi ON xsi.[object_id] = it.[object_id] AND xsi.[name] = i.[name]
                  JOIN sys.partitions p ON p.[object_id] = xsi.[object_id] AND p.index_id = xsi.index_id
                  WHERE it.parent_object_id = i.[object_id]) AS [XmlCompression],
               -- A selective index's namespaces and paths (in declaration order) and a secondary one's path, as collected above.
               JSON_QUERY((SELECT JSON_QUERY((SELECT n.[Prefix], n.[Uri] FROM #SelectiveXmlNamespaces n
                                                WHERE n.[object_id] = i.[object_id] AND n.index_id = i.index_id ORDER BY n.[Prefix] FOR JSON PATH)) AS [Namespaces],
                                  JSON_QUERY((SELECT p.[Name], p.[Path], p.[Type], p.[MaxLength], CASE WHEN p.[Singleton] = 1 THEN CONVERT(BIT, 1) END AS [SingletonCardinality]
                                                FROM #SelectiveXmlPaths p
                                                WHERE p.[object_id] = i.[object_id] AND p.index_id = i.index_id ORDER BY p.path_id FOR JSON PATH)) AS [Paths]
                            WHERE i.xml_index_type = 2
                            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS [Selective],
               (SELECT s.[ForPath] FROM #SelectiveXmlIndexes s WHERE s.[object_id] = i.[object_id] AND s.index_id = i.index_id) AS [ForPath],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', i.[Name])) AS [Description],
			   JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE(x.[Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', i.[Name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description') + '}}') AS [Extensions]
          FROM sys.xml_indexes i
          JOIN sys.index_columns ic ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id
          WHERE i.[object_id] = st.[object_id]
          ORDER BY i.[Name]
          FOR JSON AUTO) AS [XmlIndexes],
       -- Spatial indexes (sys.spatial_indexes, 2008): the column, the scheme, the bounding box (geometry only), the four
       -- grid densities (GRID schemes only) and the cells per object, as the engine holds them; FILLFACTOR when set,
       -- DATA_COMPRESSION when not NONE (it lives on the index's internal table).
       (SELECT QUOTENAME(i.[name] COLLATE DATABASE_DEFAULT) AS [Name],
               QUOTENAME(COL_NAME(i.[object_id], ic.column_id)) AS [Column],
               i.tessellation_scheme COLLATE DATABASE_DEFAULT AS [Tessellation],
               tz.bounding_box_xmin AS [BoundingBox.XMin], tz.bounding_box_ymin AS [BoundingBox.YMin],
               tz.bounding_box_xmax AS [BoundingBox.XMax], tz.bounding_box_ymax AS [BoundingBox.YMax],
               tz.level_1_grid_desc COLLATE DATABASE_DEFAULT AS [Grids.Level1], tz.level_2_grid_desc COLLATE DATABASE_DEFAULT AS [Grids.Level2],
               tz.level_3_grid_desc COLLATE DATABASE_DEFAULT AS [Grids.Level3], tz.level_4_grid_desc COLLATE DATABASE_DEFAULT AS [Grids.Level4],
               tz.cells_per_object AS [CellsPerObject],
               NULLIF(i.fill_factor, 0) AS [FillFactor],
               NULLIF((SELECT MAX(p.data_compression_desc) FROM sys.internal_tables it JOIN sys.partitions p ON p.[object_id] = it.[object_id] AND p.index_id = 1
                        WHERE it.parent_object_id = i.[object_id] AND it.parent_minor_id = i.index_id) COLLATE DATABASE_DEFAULT, 'NONE') AS [CompressionType],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', i.[name])) AS [Description],
               JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE(x.[Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', i.[name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description') + '}}') AS [Extensions]
          FROM sys.spatial_indexes i
          JOIN sys.spatial_index_tessellations tz ON tz.[object_id] = i.[object_id] AND tz.index_id = i.index_id
          JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
          WHERE i.[object_id] = st.[object_id]
          ORDER BY i.[name]
          FOR JSON PATH) AS [SpatialIndexes],
       -- JSON indexes (2025): the column, the paths (left out when the whole document is indexed), the array-search option
       -- when it is on, FILLFACTOR when set, DATA_COMPRESSION when not NONE. Paths sort binary, as the compare renders them.
       (SELECT QUOTENAME(l.[Name]) AS [Name], l.[Column] AS [Column],
               JSON_QUERY((SELECT '[' + STRING_AGG(CAST('"' + STRING_ESCAPE(p.[Path], 'json') + '"' AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY p.[Path] COLLATE Latin1_General_BIN2) + ']'
                             FROM #LiveJsonIndexPaths p
                             WHERE p.[object_id] = l.[object_id] AND p.index_id = l.index_id AND p.[Path] <> '$')) AS [Paths],
               CASE WHEN l.[OptimizeForArraySearch] = 1 THEN CAST(1 AS BIT) END AS [OptimizeForArraySearch],
               l.[FillFactor] AS [FillFactor],
               NULLIF(l.[Compression], 'NONE') AS [CompressionType],
               (SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'Schema', @p_Schema, N'Table', @p_Table, N'Index', l.[Name])) AS [Description],
               JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE(x.[Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Index', l.[Name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description') + '}}') AS [Extensions]
          FROM #LiveJsonIndexes l
          WHERE l.[object_id] = st.[object_id]
          ORDER BY l.[Name]
          FOR JSON PATH) AS [JsonIndexes],
	   (SELECT QUOTENAME([Name]) AS [Name],
               (SELECT STRING_AGG(CAST(QUOTENAME(COL_NAME(fc.[parent_object_id], fc.parent_column_id)) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY fc.constraint_column_id)
                            FROM sys.foreign_key_columns fc
                            WHERE fk.[object_id] = fc.[constraint_object_id]) AS [Columns],
               QUOTENAME(OBJECT_SCHEMA_NAME(referenced_object_id)) AS RelatedTableSchema,
               QUOTENAME(OBJECT_NAME(referenced_object_id)) AS RelatedTable,
               (SELECT STRING_AGG(CAST(QUOTENAME(COL_NAME(fc.[referenced_object_id], fc.referenced_column_id)) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY fc.constraint_column_id)
                            FROM sys.foreign_key_columns fc
                            WHERE fk.[object_id] = fc.[constraint_object_id]) AS [RelatedColumns],
               REPLACE(fk.delete_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT AS [DeleteAction],
               REPLACE(fk.update_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT AS [UpdateAction],
               -- Enforced, Validated and NotForReplication: written only when not the default, so a key in its ordinary
               -- state carries no attribute keys (FOR JSON leaves a NULL out).
               CASE WHEN fk.is_disabled = 1 THEN CAST(0 AS BIT) END AS [Enforced],
               CASE WHEN fk.is_not_trusted = 1 THEN CAST(0 AS BIT) END AS [Validated],
               CASE WHEN fk.is_not_for_replication = 1 THEN CAST(1 AS BIT) END AS [NotForReplication],
               JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', fk.[Name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)) + '}}') AS [Extensions]
          FROM sys.foreign_keys fk
          WHERE fk.parent_object_id = st.[object_id]
          ORDER BY [Name]
          FOR JSON AUTO) AS [ForeignKeys],
       (SELECT QUOTENAME([Name]) AS [Name], 
               (SELECT STRING_AGG(CAST(QUOTENAME(COL_NAME(sc.[object_id], sc.column_id)) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY sc.stats_column_id)
                  FROM sys.stats_columns sc
                  WHERE s.[object_id] = sc.[object_id] AND s.stats_id = sc.stats_id) AS [Columns],
               SchemaSmith.fn_StripParenWrapping([filter_definition]) AS FilterExpression,
			   JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Statistic', s.[Name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)) + '}}') AS [Extensions]
          FROM sys.stats s
          WHERE [object_id] = st.[object_id]
            AND auto_created = 0
            AND user_created = 1
            AND is_temporary = 0
            -- The flags above decide what is a user statistic; a name is not evidence either way.
          ORDER BY [Name]
          FOR JSON AUTO) AS [Statistics],
       (SELECT QUOTENAME([Name]) AS [Name],
               SchemaSmith.fn_StripParenWrapping([definition]) AS [Expression],
               CASE WHEN cc.is_disabled = 1 THEN CAST(0 AS BIT) END AS [Enforced],
               CASE WHEN cc.is_not_trusted = 1 THEN CAST(0 AS BIT) END AS [Validated],
               CASE WHEN cc.is_not_for_replication = 1 THEN CAST(1 AS BIT) END AS [NotForReplication],
               JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, 'Constraint', cc.[Name]) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames)) + '}}') AS [Extensions]
          FROM sys.check_constraints cc
          WHERE parent_object_id = st.[object_id]
            -- Table-level, or bound to a column but not the one system-named check that column's CheckExpression carries.
            AND (parent_column_id = 0
                 OR cc.[name] <> ISNULL((SELECT TOP 1 x.[name] FROM sys.check_constraints x
                                   WHERE x.parent_object_id = cc.parent_object_id AND x.parent_column_id = cc.parent_column_id
                                     AND x.is_system_named = 1
                                   ORDER BY x.[name]), ''))
          ORDER BY [Name]
          FOR JSON AUTO) AS [CheckConstraints],
       (SELECT QUOTENAME(ec.[ConstraintName]) AS [Name],
               (SELECT c.[FromTable], c.[ToTable]
                  FROM #EdgeConstraintsCat c WITH (NOLOCK)
                 WHERE c.[ConstraintName] = ec.[ConstraintName]
                 ORDER BY c.[ClauseNumber]
                 FOR JSON PATH) AS [Clauses],
               ec.[DeleteAction]
          FROM (SELECT DISTINCT [ConstraintName], [DeleteAction] FROM #EdgeConstraintsCat WITH (NOLOCK)) ec
          ORDER BY [Name]
          FOR JSON PATH) AS [EdgeConstraints],
       JSON_QUERY((SELECT FullTextCatalog = QUOTENAME((SELECT c.[name] FROM sys.fulltext_catalogs c WHERE c.fulltext_catalog_id = fi.fulltext_catalog_id)),
               KeyIndex = QUOTENAME((SELECT i.[Name] FROM sys.indexes i WHERE i.[object_id] = fi.[object_id] AND i.[index_id] = fi.[unique_index_id])),
               ChangeTracking = change_tracking_state_desc,
               [StopList] = CASE WHEN fi.stoplist_id IS NULL THEN 'OFF' ELSE QUOTENAME((SELECT fs.[name] FROM sys.fulltext_stoplists fs WHERE fs.stoplist_id = fi.stoplist_id)) END,
               (SELECT STRING_AGG(CAST(QUOTENAME(COL_NAME(fc.[object_id], fc.column_id)) +
                                       CASE WHEN fc.type_column_id IS NOT NULL
                                            THEN ' TYPE COLUMN ' + QUOTENAME(COL_NAME(fc.[object_id], fc.type_column_id)) + ''
                                            ELSE '' END +
                                       -- Full-text LANGUAGE churn: emit only when it deviates from the column's
                                       -- own collation-implied default -- stamping every column would churn every
                                       -- existing full-text index once. Must render byte-identical to the
                                       -- live-side build in IndexOnlyQuench.sql/ModifiedTableQuench.sql; drift
                                       -- detection compares these as strings. c.collation_name comes from a JOIN,
                                       -- not a correlated subquery -- STRING_AGG rejects an aggregate expression
                                       -- containing a subquery. A NULL collation (a non-character column, e.g. a
                                       -- VARBINARY document column indexed via TYPE COLUMN) has no collation-implied
                                       -- default to compare against, so it is always treated as non-default and
                                       -- LANGUAGE is always emitted for it -- the alternative (never emitting) would
                                       -- make such a column's language permanently unrepresentable.
                                       CASE WHEN c.collation_name IS NULL OR fc.language_id <> COLLATIONPROPERTY(c.collation_name, 'LCID')
                                            THEN ' LANGUAGE ' + CAST(fc.language_id AS NVARCHAR(10))
                                            ELSE '' END +
                                       -- STATISTICAL_SEMANTICS is the last of the per-column trio and
                                       -- follows LANGUAGE, matching SQL Server's own DDL order.
                                       CASE WHEN fc.statistical_semantics = 1
                                            THEN ' STATISTICAL_SEMANTICS' ELSE '' END
                                             AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY COL_NAME(fc.[object_id], fc.column_id))
                  FROM sys.fulltext_index_columns fc
                  JOIN sys.columns c ON c.[object_id] = fc.[object_id] AND c.column_id = fc.column_id
                  WHERE fi.[object_id] = fc.[object_id]) AS [Columns]
          FROM sys.fulltext_indexes fi
          WHERE fi.[object_id] = st.[object_id]
          FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)) AS [FullTextIndex],
	   JSON_QUERY('{"ExtendedProperties": {' + (SELECT STRING_AGG(CAST('"' + STRING_ESCAPE([Name], 'json') + '": "' + STRING_ESCAPE(CONVERT(NVARCHAR(MAX), [Value]), 'json') + '"' AS NVARCHAR(MAX)), ',') FROM fn_listextendedproperty(default, 'Schema', @p_Schema, 'Table', @p_Table, default, default) x WHERE x.[Name] COLLATE DATABASE_DEFAULT NOT IN (SELECT [Name] FROM @InternalEPNames) AND x.[Name] COLLATE DATABASE_DEFAULT <> N'MS_Description') + '}}') AS [Extensions]
  FROM INFORMATION_SCHEMA.TABLES t
  JOIN sys.tables st ON st.[object_id] = OBJECT_ID(QUOTENAME(@p_Schema) + '.' + QUOTENAME(@p_Table))
  LEFT JOIN sys.change_tracking_tables ctt ON ctt.[object_id] = st.[object_id]
  LEFT JOIN sys.tables h ON h.[object_id] = st.history_table_id
  LEFT JOIN sys.schemas hs ON hs.[schema_id] = h.[schema_id]
  WHERE TABLE_NAME = @p_Table
    AND TABLE_SCHEMA = @p_Schema
  FOR JSON AUTO, WITHOUT_ARRAY_WRAPPER
), 1)
ORDER BY [LineNo]