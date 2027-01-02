-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- WORKING-SET SHAPES ARE DECLARED, NOT INFERRED (2026-09-20). Each temp table below is an explicit
-- CREATE TABLE + INSERT rather than a SELECT ... INTO. Two reasons, and the second is the one that
-- matters: SQL owns the shapes so a second ingestion path cannot silently desync from this one, and a
-- PARAMETERIZED insert cannot reach a session-scoped temp table that does not already exist --
-- sp_executesql runs in a nested scope, where SELECT ... INTO #X creates a table that dies with the
-- scope (Msg 208 on the next phase call). That is the prerequisite for bulk-loading the working set
-- from C# instead of shipping the whole model as inlined command text.
--
-- The shapes were MEASURED from tempdb against the SELECT ... INTO forms these replace, verified
-- payload-independent, and the converted script re-measured byte-for-byte identical. Do not hand-edit a
-- type here to "fix" something; re-measure.
--
-- ParseTableXmlIntoTempTables.sql is DELIBERATELY left on SELECT ... INTO. That path serves targets
-- below the OPENJSON cliff and the bulk design bypasses both encodings, so it gains nothing from this
-- and is expensive to certify (it needs the genuine old-binary sweep). The asymmetry is a decision, not
-- an oversight.

-- IDENTIFIER COLUMNS ARE NVARCHAR(200), NOT NVARCHAR(MAX), AND THE WORKING SET IS INDEXED.
-- Every one of these tables is joined to the others on schema/table/column name. As NVARCHAR(MAX) those
-- names cannot be indexed and cannot be compared cheaply, so each correlated join degraded into a scan
-- with LOB comparisons once per outer row -- the single cause behind the largest costs measured across
-- this pipeline. A sysname is 128 characters and bracket-wrapping adds two, so 200 truncates nothing
-- that SQL Server could have created in the first place, and it leaves the two-column index key at 800
-- bytes, inside the 900-byte limit.
--
-- Expressions, column lists, nested JSON and generated script fragments stay NVARCHAR(MAX): those are
-- genuinely unbounded, and narrowing one would silently corrupt a package rather than slow it down.

  DECLARE @v_SQL NVARCHAR(MAX) = ''
  SET NOCOUNT ON
  -- ===== WORKING-SET SHAPES =====
  -- Every temp table is created up front, before any of them is filled, so that an ingestion
  -- path OTHER than the JSON shred below can put rows in them: the caller runs everything above
  -- the INGEST SPLIT marker, loads its own rows, then runs everything below it with
  -- @BulkIngested = 1 so the shred statements are skipped while NORMALIZE, DERIVE and the
  -- ShouldApply gating still run. Interleaved CREATEs made that impossible.

  DROP TABLE IF EXISTS #TableDefinitions
  -- [_RowId] gives each parsed row a unique identifier so the per-row ShouldApply DELETE
  -- below targets exactly the source row whose expression evaluated false. Without it,
  -- the DELETE matched on (Schema, Name) and would silently wipe both rows when two
  -- entries shared a name with mutually exclusive ShouldApply expressions.
  -- Merge note (2026-06-02): main added [_RowId] (kept) AND swapped the Schema column to
  -- ISNULL([Schema], 'dbo') as a silent-fallback. Schema-templates replaced silent fallback
  -- with explicit THROW upstream (lines 22-25 above), so the ISNULL is intentionally NOT
  -- applied here — strict-fail wins on schema-templates because [Schema] is guaranteed
  -- non-blank by the time we reach this SELECT.
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  -- NULLABILITY NOTE: the measured shape had CompressionType/XmlCompression/IsTemporal/
  -- UpdateFillFactor/MemoryOptimized/EnableCDC/EnableChangeTracking/TrackColumnsUpdated/PreventDrop
  -- as NOT NULL, because it was measured against a SELECT ... INTO whose projection had already
  -- applied the ISNULL defaults. Those defaults now live in the NORMALIZE pass, so the INGEST insert
  -- carries raw NULLs through and the columns have to accept them (Msg 515 otherwise). Post-NORMALIZE
  -- they are still never NULL.
  CREATE TABLE #TableDefinitions
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Name] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CompressionType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [XmlCompression] BIT NULL,
    [IsTemporal] BIT NULL,
    [UpdateFillFactor] BIT NULL,
    [HistoryTableSchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [HistoryTableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [HistoryRetentionPeriod] NVARCHAR(50) COLLATE DATABASE_DEFAULT NULL,
    [FileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionScheme] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [FileStreamFileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TextImageFileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CdcFilegroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CdcSupportsNetChanges] BIT NULL,
    [CdcIndexName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Indexes] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [XmlIndexes] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [SpatialIndexes] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [JsonIndexes] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Columns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Statistics] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [FullTextIndex] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ForeignKeys] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [CheckConstraints] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [EdgeConstraints] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [GraphType] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Ledger] NVARCHAR(12) COLLATE DATABASE_DEFAULT NULL,
    [MemoryOptimized] BIT NULL,
    [Durability] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [EnableCDC] BIT NULL,
    [EnableChangeTracking] BIT NULL,
    [TrackColumnsUpdated] BIT NULL,
    [OldName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [DropColumnsRemovedFromProduct] BIT NULL,
    [DropForeignKeysRemovedFromProduct] BIT NULL,
    [DropCheckConstraintsRemovedFromProduct] BIT NULL,
    [DropExcludeConstraintsRemovedFromProduct] BIT NULL,
    [DropStatisticsRemovedFromProduct] BIT NULL,
    [DropIndexesRemovedFromProduct] BIT NULL,
    [RebuildPolicyMode] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [RebuildPolicyThreshold] INT NULL,
    [RebuildPolicyOnOrderMismatch] BIT NULL,
    [RebuildPolicySpecified] BIT NULL,
    [PreventDrop] BIT NULL,
    [OnlineApply] VARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [LedgerViewSchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerViewName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerTransactionIdColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerSequenceNumberColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerOperationTypeColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerOperationTypeDescColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL
  )

  -- The recorded foreign keys a deploy would forget instead of restoring, for a preview: its own step does not forget them.
  IF OBJECT_ID('tempdb..#SchemaSmithSetAsideGivenUp') IS NOT NULL DROP TABLE #SchemaSmithSetAsideGivenUp
  CREATE TABLE #SchemaSmithSetAsideGivenUp
  (
    [ChildSchema] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [ChildTable] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [KeyName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL
  )

  -- The foreign keys a table rebuild in this run sets aside, as it read them from the catalog: the foreign-key pass restores
  -- these without question, and checks every other row in SchemaSmith.RebuildSetAsideForeignKeys before restoring it.
  IF OBJECT_ID('tempdb..#SchemaSmithSetAsideThisRun') IS NOT NULL DROP TABLE #SchemaSmithSetAsideThisRun
  CREATE TABLE #SchemaSmithSetAsideThisRun
  (
    [ChildSchema] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [ChildTable] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [KeyName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [ParentSchema] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [ParentTable] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [ChildColumnNames] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NOT NULL,
    [ReferencedColumnNames] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NOT NULL,
    [DeleteAction] NVARCHAR(60) COLLATE DATABASE_DEFAULT NOT NULL,
    [UpdateAction] NVARCHAR(60) COLLATE DATABASE_DEFAULT NOT NULL,
    [NotForReplication] BIT NOT NULL,
    [WasTrusted] BIT NOT NULL,
    [WasEnabled] BIT NOT NULL
  )

  DROP TABLE IF EXISTS #Tables
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #Tables
  (
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Name] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CompressionType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
    [XmlCompression] BIT NOT NULL,
    [IsTemporal] BIT NOT NULL,
    -- The declared period columns (GeneratedAlways RowStart / RowEnd), lifted off #Columns below so that no ordinary
    -- column pass sees them. NULL when the package declares none: the convention on a new table, unmanaged on an old one.
    [PeriodStart] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PeriodStartType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [PeriodStartHidden] BIT NULL,
    [PeriodEnd] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PeriodEndType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [PeriodEndHidden] BIT NULL,
    [HistoryTableSchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [HistoryTableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [HistoryRetentionPeriod] NVARCHAR(50) COLLATE DATABASE_DEFAULT NULL,
    [FileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionScheme] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [FileStreamFileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TextImageFileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [UpdateFillFactor] BIT NOT NULL,
    [EnableCDC] BIT NULL,
    [CdcFilegroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CdcSupportsNetChanges] BIT NULL,
    [CdcIndexName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [EnableChangeTracking] BIT NULL,
    [TrackColumnsUpdated] BIT NOT NULL,
    [GraphType] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Ledger] NVARCHAR(12) COLLATE DATABASE_DEFAULT NULL,
    [MemoryOptimized] BIT NOT NULL,
    [Durability] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [OldName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [NewTable] BIT NULL,
    [DropColumnsRemovedFromProduct] BIT NULL,
    [DropForeignKeysRemovedFromProduct] BIT NULL,
    [DropCheckConstraintsRemovedFromProduct] BIT NULL,
    [DropExcludeConstraintsRemovedFromProduct] BIT NULL,
    [DropStatisticsRemovedFromProduct] BIT NULL,
    [DropIndexesRemovedFromProduct] BIT NULL,
    [RebuildPolicyMode] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [RebuildPolicyThreshold] INT NULL,
    [RebuildPolicyOnOrderMismatch] BIT NULL,
    [RebuildPolicySpecified] BIT NULL,
    [PreventDrop] BIT NOT NULL,
    [OnlineApply] VARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [LedgerViewSchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerViewName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerTransactionIdColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerSequenceNumberColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerOperationTypeColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [LedgerOperationTypeDescColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #Columns
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  -- Columns NORMALIZE fills are NULLable on ingest: each was NOT NULL only because the old SELECT
  -- applied its ISNULL/COALESCE inline, so the shape recorded the transform rather than a requirement.
  -- Post-NORMALIZE they are still never NULL.
  CREATE TABLE #Columns
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ColumnName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [DataType] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Nullable] BIT NULL,
    [NullableDeclared] BIT NULL,
    [Default] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [CheckExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ComputedExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Persisted] BIT NULL,
    [Sparse] BIT NULL,
    [FileStream] BIT NULL,
    [IsColumnSet] BIT NULL,
    [BackfillExistingRows] BIT NULL,
    [AnsiPadding] BIT NULL,
    [PaddingApplies] BIT NULL,
    [Collation] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [DataMaskFunction] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [EncryptionType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [EncryptionKey] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [EncryptionAlgorithm] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [GeneratedAlways] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [Hidden] BIT NULL,
    [OldName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [NewColumn] BIT NULL,
    [ColumnScript] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #Indexes
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  -- Columns NORMALIZE fills are NULLable on ingest: each was NOT NULL only because the old SELECT
  -- applied ISNULL/COALESCE inline, so the constraint recorded the transform rather than a requirement.
  CREATE TABLE #Indexes
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [IndexName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [CompressionType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [XmlCompression] BIT NULL,
    [PrimaryKey] BIT NULL,
    [Unique] INT NULL,
    [UniqueConstraint] BIT NULL,
    [Clustered] BIT NULL,
    [ColumnStore] BIT NULL,
    [FillFactor] TINYINT NULL,
    [FilterExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [FileGroup] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionScheme] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PartitionColumn] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [BucketCount] INT NULL,
    [UpdateFillFactor] BIT NULL,
    [IndexColumns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [IncludeColumns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [IgnoreDuplicateKey] BIT NULL,
    [PadIndex] BIT NULL,
    [Disabled] BIT NULL,
    [Order] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #XmlIndexes
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #XmlIndexes
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [IndexName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [IsPrimary] BIT NULL,
    [Column] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [PrimaryIndex] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [SecondaryIndexType] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [XmlCompression] BIT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    -- A selective XML index's declaration as JSON, and the path a secondary selective index is FOR; KindPrefix and
    -- KindSuffix are what every create and compare renders around the index's name, table and column.
    [Selective] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ForPath] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KindPrefix] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [KindSuffix] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )

  -- A JSON index's key is one column and a set of paths, so it has its own working set too.
{{JsonIndexesTable}}
  DROP TABLE IF EXISTS #SpatialIndexes
  -- A spatial index's key is one column and a tessellation, so it has its own working set, as #XmlIndexes does.
  -- Every attribute but the column is NULL when the package omits it: the engine's default on create, not compared after.
  CREATE TABLE #SpatialIndexes
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [IndexName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Column] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Tessellation] NVARCHAR(30) COLLATE DATABASE_DEFAULT NULL,
    [XMin] FLOAT NULL,
    [YMin] FLOAT NULL,
    [XMax] FLOAT NULL,
    [YMax] FLOAT NULL,
    [Level1] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Level2] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Level3] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [Level4] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL,
    [CellsPerObject] INT NULL,
    [FillFactor] TINYINT NULL,
    [CompressionType] NVARCHAR(100) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [Description] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #ForeignKeys
  -- Merge note (2026-06-02): main added [_RowId] (kept) AND swapped RelatedTableSchema to
  -- ISNULL(f.[RelatedTableSchema], 'dbo'). Schema-templates added the explicit THROW
  -- check (I5, below the SELECT INTO) instead of a silent fallback, so ISNULL is
  -- intentionally NOT applied here — the post-parse check catches blank RelatedTableSchema
  -- loudly rather than silently rewriting it to 'dbo'.
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #ForeignKeys
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [RelatedTableSchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [RelatedTable] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Columns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [RelatedColumns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    -- NULLable on ingest, non-null after NORMALIZE. The measured shape had these NOT NULL because the
    -- old SELECT applied ISNULL(..., 'NO ACTION') inline -- the constraint was recording the transform,
    -- not a requirement. Ingest now carries raw values, so the column has to admit them; the value
    -- every consumer sees is unchanged, which is what the equality harness checks.
    [DeleteAction] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [UpdateAction] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    -- NULL on ingest, the default after NORMALIZE (1, 1, 0).
    [Enforced] BIT NULL,
    [Validated] BIT NULL,
    [NotForReplication] BIT NULL
  )

  DROP TABLE IF EXISTS #CheckConstraints
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #CheckConstraints
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ConstraintName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [Expression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    [Enforced] BIT NULL,
    [Validated] BIT NULL,
    [NotForReplication] BIT NULL
  )

  -- Graph key parts (#graph): an index over $from_id / $to_id is four hidden columns in the catalog; the staging
  -- table maps them back to the two names a package can write, and marks the graph_id column no package can.
  IF OBJECT_ID('tempdb..#GraphKeyParts') IS NOT NULL DROP TABLE #GraphKeyParts
  CREATE TABLE #GraphKeyParts ([object_id] INT NOT NULL, [column_id] INT NOT NULL, [graph_type] INT NOT NULL, [PseudoName] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL)
  EXEC SchemaSmith.StageGraphKeyParts


  DROP TABLE IF EXISTS #EdgeConstraints
  -- Edge constraints (#graph, SQL Server 2019). ClauseSet is the CONNECTION clauses as emitted and compared: each
  -- "[s].[from] TO [s].[to]", sorted, comma-separated, so declaration order never counts as a change.
  CREATE TABLE #EdgeConstraints
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ConstraintName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [DeleteAction] NVARCHAR(20) COLLATE DATABASE_DEFAULT NULL,
    [ClauseSet] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #Statistics
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #Statistics
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [StatisticName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    -- NULLable on ingest, defaulted by NORMALIZE -- NOT NULL recorded the old inline ISNULL.
    [SampleSize] TINYINT NULL,
    [FilterExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Columns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #FullTextIndexes
  -- Shape measured from tempdb against the SELECT INTO this replaces, then round-trip
  -- verified: declaring it explicitly is what lets the INSERT be parameterized later.
  CREATE TABLE #FullTextIndexes
  (
    [_RowId] BIGINT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [FullTextCatalog] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyIndex] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ChangeTracking] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [StopList] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [Columns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [ShouldApplyExpression] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    [VariantName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #ExtendedProperties
  -- One row per name in a component's Extensions.ExtendedProperties bag, read by ExtendedPropertyQuench.
  CREATE TABLE #ExtendedProperties
  (
    [ObjectType] NVARCHAR(20) COLLATE DATABASE_DEFAULT NOT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ObjectName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [Value] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )

  DROP TABLE IF EXISTS #LedgerColumns
  -- A ledger table's declared generated columns, by role (sys.columns.generated_always_type 7-10). Above the split, as
  -- every table LedgerQuench reads after this script must be: below it, the caller's sp_executesql drops it on return.
  CREATE TABLE #LedgerColumns ([Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
                               [RoleType] TINYINT NOT NULL, [ColumnName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL, [Hidden] BIT NOT NULL)

  -- ===== INGEST SPLIT =====

  -- The fill half has to be safe to run twice against the same working set. It is retried on transient
  -- contention, and the retry re-executes THIS half only -- the tables are created once, above, and are
  -- not re-created between attempts. Without the reset, a deadlock partway through would leave the rows
  -- that had already committed in place and the retry would add a second copy of them.
  -- TRUNCATE rather than DELETE: no foreign keys point at these, and on the first run they are empty.
  TRUNCATE TABLE #Tables
  TRUNCATE TABLE #Indexes
  TRUNCATE TABLE #XmlIndexes
  TRUNCATE TABLE #SpatialIndexes
  TRUNCATE TABLE #JsonIndexes
  TRUNCATE TABLE #ForeignKeys
  TRUNCATE TABLE #CheckConstraints
  TRUNCATE TABLE #Statistics
  TRUNCATE TABLE #FullTextIndexes
  TRUNCATE TABLE #ExtendedProperties
  TRUNCATE TABLE #LedgerColumns

  -- The reset lives inside the region, not with the shared ones above: a client that built these rows
  -- loaded them BEFORE this half ran, and a reset outside the region would wipe them and leave the table
  -- empty for every consumer below.
  TRUNCATE TABLE #TableDefinitions
  -- Everything to the END marker exists only to turn the JSON payload into rows. An ingest path that
  -- produces those rows itself removes this region outright rather than guarding it at runtime: a
  -- skipped-but-present shred still has to be compiled, and the compile of a statement over a payload
  -- this size is part of what the other path exists to avoid. The missing-Schema guard sits inside the
  -- region because it, too, only reads the payload -- a client that built the rows has already seen the
  -- model and checks it there.
  RAISERROR('Parse Tables from Json', 10, 100) WITH NOWAIT

  -- I5: missing/blank [Schema] is a programmer error after slice-1's SchemaDefaultResolver.
  -- The canonical Load path fills Schema with the platform default ('dbo' / 'public') or the
  -- {{SchemaName}} token; a blank value here means a caller built the JSON without going
  -- through Template.Load (or a downstream substitution swallowed the token). Silently
  -- defaulting to dbo here is data-loss-equivalent for schema templates — fail loud.
  IF EXISTS (SELECT 1 FROM OPENJSON(@TableDefinitions) WITH ([Schema] NVARCHAR(500) '$.Schema', [Name] NVARCHAR(500) '$.Name')
                 WHERE NULLIF(RTRIM(ISNULL([Schema], '')), '') IS NULL)
  BEGIN
    DECLARE @v_BadTable NVARCHAR(500) =
      (SELECT TOP 1 ISNULL([Name], '<unnamed>') FROM OPENJSON(@TableDefinitions) WITH ([Schema] NVARCHAR(500) '$.Schema', [Name] NVARCHAR(500) '$.Name')
         WHERE NULLIF(RTRIM(ISNULL([Schema], '')), '') IS NULL);
    DECLARE @v_Msg NVARCHAR(2000) = 'Table JSON is missing Schema for table ''' + @v_BadTable + '''. ' +
      'Schema must be populated before reaching ParseTableJsonIntoTempTables — this is a programmer error. ' +
      'In production the SchemaDefaultResolver fills Schema with the platform default or the {{SchemaName}} token; ' +
      'a blank value here means a caller bypassed Template.Load or substituted the token away.';
    THROW 51000, @v_Msg, 1;
  END

  INSERT INTO #TableDefinitions ([_RowId], [Schema], [Name], [CompressionType], [XmlCompression], [IsTemporal], [UpdateFillFactor], [HistoryTableSchema], [HistoryTableName], [HistoryRetentionPeriod], [FileGroup], [PartitionScheme], [PartitionColumn], [FileStreamFileGroup], [TextImageFileGroup], [CdcFilegroup], [CdcSupportsNetChanges], [CdcIndexName], [Indexes], [XmlIndexes], [SpatialIndexes], [JsonIndexes], [Columns], [Statistics], [FullTextIndex], [ForeignKeys], [CheckConstraints], [EdgeConstraints], [ShouldApplyExpression], [VariantName], [GraphType], [Ledger], [MemoryOptimized], [Durability], [EnableCDC], [EnableChangeTracking], [TrackColumnsUpdated], [OldName], [DropColumnsRemovedFromProduct], [DropForeignKeysRemovedFromProduct], [DropCheckConstraintsRemovedFromProduct], [DropExcludeConstraintsRemovedFromProduct], [DropStatisticsRemovedFromProduct], [DropIndexesRemovedFromProduct], [RebuildPolicyMode], [RebuildPolicyThreshold], [RebuildPolicyOnOrderMismatch], [RebuildPolicySpecified], [PreventDrop], [OnlineApply], [Description], [LedgerViewSchema], [LedgerViewName], [LedgerTransactionIdColumn], [LedgerSequenceNumberColumn], [LedgerOperationTypeColumn], [LedgerOperationTypeDescColumn])
  -- INGEST ONLY -- raw values straight off the shred. Every transform that used to live in this
  -- SELECT moved to the NORMALIZE pass below, so a second ingestion path (C# bulk-loading these rows
  -- instead of shredding JSON) gets the identical treatment from one definition rather than a
  -- reimplementation. [RebuildPolicySpecified] is the one exception that stays here: it is read from
  -- the PRESENCE of the '$.RebuildPolicy' object, which is a shred-only fact -- the object itself is
  -- never stored, so NORMALIZE could not recompute it. The bulk path supplies the bit directly.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         [Schema], [Name], [CompressionType], [XmlCompression],
         [IsTemporal], [UpdateFillFactor],
         [HistoryTableSchema], [HistoryTableName], [HistoryRetentionPeriod],
         [FileGroup],
         [PartitionScheme], [PartitionColumn],
         [FileStreamFileGroup],
         [TextImageFileGroup],
         [CdcFilegroup],
         [CdcSupportsNetChanges],
         [CdcIndexName],
         [Indexes], [XmlIndexes], [SpatialIndexes], [JsonIndexes], [Columns], [Statistics], [FullTextIndex], [ForeignKeys], [CheckConstraints], [EdgeConstraints],
         [ShouldApplyExpression], [VariantName], [GraphType], [Ledger], [MemoryOptimized], [Durability], [EnableCDC], [EnableChangeTracking], [TrackColumnsUpdated], [OldName],
         [DropColumnsRemovedFromProduct], [DropForeignKeysRemovedFromProduct], [DropCheckConstraintsRemovedFromProduct], [DropExcludeConstraintsRemovedFromProduct], [DropStatisticsRemovedFromProduct], [DropIndexesRemovedFromProduct],
         [RebuildPolicyMode], [RebuildPolicyThreshold], [RebuildPolicyOnOrderMismatch],
         [RebuildPolicySpecified] = CONVERT(BIT, CASE WHEN [RebuildPolicyJson] IS NOT NULL THEN 1 ELSE 0 END),
         -- NULL stays NULL (omitted: leave the database's description alone); '' stays '' (remove it). An
         -- MS_Description left inside Extensions.ExtendedProperties, where extraction used to put it, still counts.
         [PreventDrop], [OnlineApply] = UPPER(NULLIF(LTRIM(RTRIM([OnlineApply])), '') COLLATE Latin1_General_BIN2), [Description] = COALESCE([Description], [LegacyDescription]),
         [LedgerViewSchema], [LedgerViewName], [LedgerTransactionIdColumn], [LedgerSequenceNumberColumn], [LedgerOperationTypeColumn], [LedgerOperationTypeDescColumn]
    FROM OPENJSON(@TableDefinitions) WITH (
      [Schema] NVARCHAR(500) '$.Schema',
      [Name] NVARCHAR(500) '$.Name',
      [CompressionType] NVARCHAR(100) '$.CompressionType',
      [XmlCompression] BIT '$.XmlCompression',
      [IsTemporal] BIT '$.IsTemporal',
      [HistoryTableSchema] NVARCHAR(500) '$.HistoryTableSchema',
      [HistoryTableName] NVARCHAR(500) '$.HistoryTableName',
      [HistoryRetentionPeriod] NVARCHAR(50) '$.HistoryRetentionPeriod',
      [FileGroup] NVARCHAR(500) '$.FileGroup',
      [PartitionScheme] NVARCHAR(500) '$.PartitionScheme',
      [PartitionColumn] NVARCHAR(500) '$.PartitionColumn',
      [FileStreamFileGroup] NVARCHAR(500) '$.FileStreamFileGroup',
      [TextImageFileGroup] NVARCHAR(500) '$.TextImageFileGroup',
      [UpdateFillFactor] BIT '$.UpdateFillFactor',
      [OldName] NVARCHAR(500) '$.OldName',
	  [Indexes] NVARCHAR(MAX) '$.Indexes' AS JSON,
	  [XmlIndexes] NVARCHAR(MAX) '$.XmlIndexes' AS JSON,
	  [SpatialIndexes] NVARCHAR(MAX) '$.SpatialIndexes' AS JSON,
	  [JsonIndexes] NVARCHAR(MAX) '$.JsonIndexes' AS JSON,
      [Columns] NVARCHAR(MAX) '$.Columns' AS JSON,
	  [Statistics] NVARCHAR(MAX) '$.Statistics' AS JSON,
	  [FullTextIndex] NVARCHAR(MAX) '$.FullTextIndex' AS JSON,
      [ForeignKeys] NVARCHAR(MAX) '$.ForeignKeys' AS JSON,
      [CheckConstraints] NVARCHAR(MAX) '$.CheckConstraints' AS JSON,
      [EdgeConstraints] NVARCHAR(MAX) '$.EdgeConstraints' AS JSON,
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [EnableCDC] BIT '$.EnableCDC',
      [CdcFilegroup] NVARCHAR(500) '$.CdcFilegroup',
      [CdcSupportsNetChanges] BIT '$.CdcSupportsNetChanges',
      [CdcIndexName] NVARCHAR(500) '$.CdcIndexName',
      [GraphType] NVARCHAR(10) '$.GraphType',
      [Ledger] NVARCHAR(12) '$.Ledger',
      [MemoryOptimized] BIT '$.MemoryOptimized',
      [Durability] NVARCHAR(20) '$.Durability',
      [EnableChangeTracking] BIT '$.EnableChangeTracking',
      [TrackColumnsUpdated] BIT '$.TrackColumnsUpdated',
      [DropColumnsRemovedFromProduct] BIT '$.DropColumnsRemovedFromProduct',
      [DropForeignKeysRemovedFromProduct] BIT '$.DropForeignKeysRemovedFromProduct',
      [DropCheckConstraintsRemovedFromProduct] BIT '$.DropCheckConstraintsRemovedFromProduct',
      [DropExcludeConstraintsRemovedFromProduct] BIT '$.DropExcludeConstraintsRemovedFromProduct',
      [DropStatisticsRemovedFromProduct] BIT '$.DropStatisticsRemovedFromProduct',
      [DropIndexesRemovedFromProduct] BIT '$.DropIndexesRemovedFromProduct',
      [RebuildPolicyMode] NVARCHAR(20) '$.RebuildPolicy.Mode',
      [RebuildPolicyThreshold] INT '$.RebuildPolicy.Threshold',
      [RebuildPolicyOnOrderMismatch] BIT '$.RebuildPolicy.OnOrderMismatch',
      -- The OBJECT, read only to answer "did this table declare a policy at all?" -- see the sentinel above.
      [RebuildPolicyJson] NVARCHAR(MAX) '$.RebuildPolicy' AS JSON,
      [PreventDrop] BIT '$.PreventDrop',
      [OnlineApply] NVARCHAR(20) '$.OnlineApply',
      [Description] NVARCHAR(MAX) '$.Description',
      [LegacyDescription] NVARCHAR(MAX) '$.Extensions.ExtendedProperties.MS_Description',
      [LedgerViewSchema] NVARCHAR(500) '$.LedgerView.Schema',
      [LedgerViewName] NVARCHAR(500) '$.LedgerView.Name',
      [LedgerTransactionIdColumn] NVARCHAR(500) '$.LedgerView.TransactionIdColumn',
      [LedgerSequenceNumberColumn] NVARCHAR(500) '$.LedgerView.SequenceNumberColumn',
      [LedgerOperationTypeColumn] NVARCHAR(500) '$.LedgerView.OperationTypeColumn',
      [LedgerOperationTypeDescColumn] NVARCHAR(500) '$.LedgerView.OperationTypeDescColumn'
      ) t;
  

  -- NORMALIZE -- defaults, identifier bracket-wrapping and canonicalization, applied to whatever is in
  -- the table regardless of how it got there. Every transform here is idempotent: fn_SafeBracketWrap
  -- strips before it wraps, and each ISNULL/RTRIM/UPPER is a no-op on an already-normalized value. That
  -- is what lets the child shreds below keep reading wrapped [Schema]/[Name] off this table while the
  -- bulk path supplies raw ones and has them wrapped right here.
  UPDATE #TableDefinitions
    SET [Schema] = SchemaSmith.fn_SafeBracketWrap([Schema]),
        [Name] = SchemaSmith.fn_SafeBracketWrap([Name]),
        [CompressionType] = ISNULL(NULLIF(RTRIM([CompressionType]), ''), 'NONE'),
        [XmlCompression] = ISNULL([XmlCompression], 0),
        [UpdateFillFactor] = ISNULL([UpdateFillFactor], 0),
        -- History table identity/retention (#depth-gap): schema/name left NULL (not defaulted) so the
        -- apply-side quench can tell "unset -> use SchemaSmith's own <Table>_Hist default" apart from an
        -- explicit value. Retention is canonicalized (singular unit -> plural, e.g. "5 YEAR" -> "5 YEARS")
        -- so a hand-authored singular form compares equal to the plural form the live-state read and
        -- extraction both produce -- see fn_NormalizeTemporalRetentionPeriod.
        [HistoryTableSchema] = SchemaSmith.fn_SafeBracketWrap([HistoryTableSchema]),
        [HistoryTableName] = SchemaSmith.fn_SafeBracketWrap([HistoryTableName]),
        [HistoryRetentionPeriod] = SchemaSmith.fn_NormalizeTemporalRetentionPeriod([HistoryRetentionPeriod]),
        -- Filegroup placement (#filegroups): left NULL (not defaulted) when absent, same as
        -- HistoryTableSchema/Name above, so the apply side can tell "unset -> SQL Server's own default
        -- filegroup" apart from an explicit declaration.
        [FileGroup] = SchemaSmith.fn_SafeBracketWrap([FileGroup]),
        -- Partition placement (#partitioning): same null-means-unmanaged contract as [FileGroup] above.
        [PartitionScheme] = SchemaSmith.fn_SafeBracketWrap([PartitionScheme]),
        [PartitionColumn] = SchemaSmith.fn_SafeBracketWrap([PartitionColumn]),
        [FileStreamFileGroup] = SchemaSmith.fn_SafeBracketWrap([FileStreamFileGroup]),
        [TextImageFileGroup] = SchemaSmith.fn_SafeBracketWrap([TextImageFileGroup]),
        -- CDC change-table placement (#417): NULL means unmanaged; CdcPreflight applies the template default.
        [CdcFilegroup] = SchemaSmith.fn_SafeBracketWrap([CdcFilegroup]),
        [CdcIndexName] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([CdcIndexName]), '')),
        [GraphType] = CASE UPPER(RTRIM(ISNULL([GraphType], 'None')) COLLATE Latin1_General_BIN2) WHEN 'NODE' THEN 'Node' WHEN 'EDGE' THEN 'Edge' WHEN 'NONE' THEN 'None' ELSE RTRIM(ISNULL([GraphType], 'None')) END,
        [Ledger] = CASE UPPER(RTRIM(ISNULL([Ledger], 'Off')) COLLATE Latin1_General_BIN2) WHEN 'OFF' THEN 'Off' WHEN 'APPENDONLY' THEN 'AppendOnly' WHEN 'UPDATABLE' THEN 'Updatable' ELSE RTRIM(ISNULL([Ledger], 'Off')) END,
        [MemoryOptimized] = ISNULL([MemoryOptimized], 0),
        [Durability] = UPPER(RTRIM(ISNULL(NULLIF([Durability], ''), 'SCHEMA_AND_DATA')) COLLATE Latin1_General_BIN2),
        [TrackColumnsUpdated] = ISNULL([TrackColumnsUpdated], 0),
        [OldName] = SchemaSmith.fn_SafeBracketWrap([OldName]),
        [PreventDrop] = ISNULL([PreventDrop], 0),
        [LedgerViewSchema] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerViewSchema]), '')),
        [LedgerViewName] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerViewName]), '')),
        [LedgerTransactionIdColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerTransactionIdColumn]), '')),
        [LedgerSequenceNumberColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerSequenceNumberColumn]), '')),
        [LedgerOperationTypeColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerOperationTypeColumn]), '')),
        [LedgerOperationTypeDescColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM([LedgerOperationTypeDescColumn]), ''))

  -- Identify Tables to skip based on ShouldApply expression
  -- Scoped by [_RowId] so each generated DELETE targets exactly the source row whose
  -- expression evaluated false (no collateral damage to siblings with the same Name).
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #TableDefinitions WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #TableDefinitions WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)

  -- The masks the server has, for the columns that do not say. Filled, with what a table leaves out about versioning, here.
  IF OBJECT_ID('tempdb..#LiveMasks') IS NOT NULL DROP TABLE #LiveMasks
  CREATE TABLE #LiveMasks ([Schema] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [ColumnName] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL,
                           -- The column the package declares it as: its new name where a rename is still to come.
                           [DeclaredAs] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [LiveId] INT NOT NULL, [MaskFunction] NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL, [Undeclared] BIT NOT NULL)
  EXEC SchemaSmith.KeepUndeclaredProtections @Step = 'tables'
  UPDATE #TableDefinitions SET [IsTemporal] = 0 WHERE [IsTemporal] IS NULL

  INSERT INTO #Tables ([Schema], [Name], [CompressionType], [XmlCompression], [IsTemporal], [HistoryTableSchema], [HistoryTableName], [HistoryRetentionPeriod], [FileGroup], [PartitionScheme], [PartitionColumn], [FileStreamFileGroup], [TextImageFileGroup], [UpdateFillFactor], [EnableCDC], [CdcFilegroup], [CdcSupportsNetChanges], [CdcIndexName], [EnableChangeTracking], [TrackColumnsUpdated], [GraphType], [Ledger], [MemoryOptimized], [Durability], [OldName], [VariantName], [NewTable], [DropColumnsRemovedFromProduct], [DropForeignKeysRemovedFromProduct], [DropCheckConstraintsRemovedFromProduct], [DropExcludeConstraintsRemovedFromProduct], [DropStatisticsRemovedFromProduct], [DropIndexesRemovedFromProduct], [RebuildPolicyMode], [RebuildPolicyThreshold], [RebuildPolicyOnOrderMismatch], [RebuildPolicySpecified], [PreventDrop], [OnlineApply], [Description], [LedgerViewSchema], [LedgerViewName], [LedgerTransactionIdColumn], [LedgerSequenceNumberColumn], [LedgerOperationTypeColumn], [LedgerOperationTypeDescColumn])
  SELECT [Schema], [Name], [CompressionType], [XmlCompression], [IsTemporal], [HistoryTableSchema], [HistoryTableName], [HistoryRetentionPeriod], [FileGroup], [PartitionScheme], [PartitionColumn], [FileStreamFileGroup], [TextImageFileGroup], [UpdateFillFactor], [EnableCDC], [CdcFilegroup], [CdcSupportsNetChanges], [CdcIndexName], [EnableChangeTracking], [TrackColumnsUpdated], [GraphType], [Ledger], [MemoryOptimized], [Durability], [OldName], [VariantName],
         CONVERT(BIT, CASE WHEN OBJECT_ID([Schema] + '.' + [Name], 'U') IS NULL AND OBJECT_ID([Schema] + '.' + [OldName], 'U') IS NULL THEN 1 ELSE 0 END) AS NewTable,
         [DropColumnsRemovedFromProduct], [DropForeignKeysRemovedFromProduct], [DropCheckConstraintsRemovedFromProduct], [DropExcludeConstraintsRemovedFromProduct], [DropStatisticsRemovedFromProduct], [DropIndexesRemovedFromProduct],
         [RebuildPolicyMode], [RebuildPolicyThreshold], [RebuildPolicyOnOrderMismatch], [RebuildPolicySpecified],
         ISNULL([PreventDrop], 0) AS [PreventDrop], [OnlineApply], [Description], [LedgerViewSchema], [LedgerViewName], [LedgerTransactionIdColumn], [LedgerSequenceNumberColumn], [LedgerOperationTypeColumn], [LedgerOperationTypeDescColumn]
    FROM #TableDefinitions WITH (NOLOCK);
  
  -- Removed outright by an ingest path that supplies these rows itself, for the same reason as
  -- #TableDefinitions: a skipped-but-present shred is still compiled, and this is the expensive one --
  -- 6,938 ms of a 1,783-table parse against ~125 ms for the other six child tables combined.
  TRUNCATE TABLE #Columns
  RAISERROR('Parse Columns from Json', 10, 100) WITH NOWAIT
  INSERT INTO #Columns ([_RowId], [Schema], [TableName], [ColumnName], [DataType], [Nullable], [Default], [CheckExpression], [ComputedExpression], [Persisted], [Sparse], [FileStream], [IsColumnSet], [BackfillExistingRows], [AnsiPadding], [Collation], [DataMaskFunction], [EncryptionType], [EncryptionKey], [EncryptionAlgorithm], [GeneratedAlways], [Hidden], [OldName], [ShouldApplyExpression], [VariantName], [Description])
  -- INGEST ONLY -- raw values straight off the shred, exactly as the other tables do it. Every default,
  -- bracket-wrap, type canonicalization and the whole ColumnScript build moved to the NORMALIZE pass
  -- below, so a second ingestion path supplying these rows gets the identical treatment from one
  -- definition rather than a reimplementation. ColumnScript in particular MUST stay here: it is built
  -- from fn_ServerMajorVersion(), so it is a fact about the target server, not about the model.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], c.[ColumnName],
         c.[DataType], c.[Nullable], c.[Default], c.[CheckExpression],
         c.[ComputedExpression], c.[Persisted], c.[Sparse], c.[FileStream], c.[IsColumnSet],
         c.[BackfillExistingRows], c.[AnsiPadding], c.[Collation], c.[DataMaskFunction], c.[EncryptionType],
         c.[EncryptionKey], c.[EncryptionAlgorithm], c.[GeneratedAlways], c.[Hidden], c.[OldName],
         c.[ShouldApplyExpression], c.[VariantName], [Description] = COALESCE(c.[Description], c.[LegacyDescription])
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(Columns) WITH (
      [ColumnName] NVARCHAR(500) '$.Name',
      [DataType] NVARCHAR(MAX) '$.DataType',
      [Nullable] BIT '$.Nullable',
      [Default] NVARCHAR(MAX) '$.Default',
      [CheckExpression] NVARCHAR(MAX) '$.CheckExpression',
      [ComputedExpression] NVARCHAR(MAX) '$.ComputedExpression',
      [Persisted] BIT '$.Persisted',
      [Sparse] BIT '$.Sparse',
      [FileStream] BIT '$.FileStream',
      [IsColumnSet] BIT '$.IsColumnSet',
      [BackfillExistingRows] BIT '$.BackfillExistingRows',
      [AnsiPadding] BIT '$.AnsiPadding',
      [Collation] NVARCHAR(500) '$.Collation',
      [DataMaskFunction] NVARCHAR(500) '$.DataMaskFunction',
      [EncryptionType] NVARCHAR(100) '$.EncryptionType',
      [EncryptionKey] NVARCHAR(500) '$.EncryptionKey',
      [EncryptionAlgorithm] NVARCHAR(500) '$.EncryptionAlgorithm',
      [GeneratedAlways] NVARCHAR(20) '$.GeneratedAlways',
      [Hidden] BIT '$.Hidden',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [OldName] NVARCHAR(500) '$.OldName',
      [Description] NVARCHAR(MAX) '$.Description',
      [LegacyDescription] NVARCHAR(MAX) '$.Extensions.ExtendedProperties.MS_Description'
      ) c;

  -- NullableDeclared FIRST, and in its own statement, because it must capture whether the package
  -- declared Nullable AT ALL -- NULL meaning "omitted, let the engine decide". The very next UPDATE
  -- defaults Nullable to 0, which would destroy that distinction. Separating them is deliberate: the
  -- same value read one statement later means something different, and that is how a previously fixed
  -- bug came back (a computed column narrowed to NOT NULL that the package never declared).
  --
  -- It is derived here rather than supplied by an ingest path, so neither producer has to know the rule.
  UPDATE #Columns SET [NullableDeclared] = [Nullable]

  -- A column that does not set DataMaskFunction keeps the live mask; an empty string takes it off.
  IF EXISTS (SELECT 1 FROM #LiveMasks)
  BEGIN
    CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
    INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
      SELECT x.[Schema], x.[TableName], x.[OldName], x.[Name], 1, CASE WHEN COLUMNPROPERTY(x.[LiveId], x.[Name], 'ColumnId') IS NULL THEN 0 ELSE 1 END
        FROM (SELECT DISTINCT l.[Schema], l.[TableName], l.[LiveId], [OldName] = SchemaSmith.fn_StripBracketWrapping(c.[OldName]), [Name] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                FROM #LiveMasks l
                JOIN #Columns c WITH (NOLOCK) ON SchemaSmith.fn_SafeBracketWrap(c.[Schema]) = l.[Schema] AND SchemaSmith.fn_SafeBracketWrap(c.[TableName]) = l.[TableName]
                WHERE RTRIM(ISNULL(c.[OldName], '')) <> '') x
        WHERE COLUMNPROPERTY(x.[LiveId], x.[OldName], 'ColumnId') IS NOT NULL
    IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
    UPDATE m SET [DeclaredAs] = r.[Name]
      FROM #LiveMasks m
      JOIN #RenamePlan r ON r.[Schema] = m.[Schema] AND r.[TableName] = m.[TableName] AND r.[OldName] = m.[ColumnName]
    DROP TABLE #RenamePlan
    UPDATE m
      SET [Undeclared] = 1
      FROM #LiveMasks m
      JOIN #Columns c ON SchemaSmith.fn_SafeBracketWrap(c.[Schema]) = m.[Schema] AND SchemaSmith.fn_SafeBracketWrap(c.[TableName]) = m.[TableName]
                     AND m.[DeclaredAs] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
      WHERE c.[DataMaskFunction] IS NULL
    UPDATE c
      SET [DataMaskFunction] = m.[MaskFunction]
      FROM #Columns c
      JOIN #LiveMasks m ON SchemaSmith.fn_SafeBracketWrap(c.[Schema]) = m.[Schema] AND SchemaSmith.fn_SafeBracketWrap(c.[TableName]) = m.[TableName]
                       AND m.[DeclaredAs] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
      WHERE c.[DataMaskFunction] IS NULL AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND ISNULL(NULLIF(RTRIM(c.[EncryptionType]), ''), 'NONE') = 'NONE'
  END

  -- NORMALIZE -- every default, canonicalization and derived value for #Columns, applied to whatever is
  -- in the table however it got there. Idempotent throughout: fn_SafeBracketWrap strips before it wraps,
  -- fn_NormalizeDataType is a no-op on an already-normal type, and each ISNULL/RTRIM is a no-op on a
  -- normalized value. That is what lets the shred hand over raw rows and a client hand over the same raw
  -- rows and both end up identical.
  UPDATE #Columns
    SET [Schema] = SchemaSmith.fn_SafeBracketWrap([Schema]),
        [TableName] = SchemaSmith.fn_SafeBracketWrap([TableName]),
        [ColumnName] = SchemaSmith.fn_SafeBracketWrap([ColumnName]),
        [OldName] = SchemaSmith.fn_SafeBracketWrap([OldName]),
        [Nullable] = ISNULL([Nullable], 0),
        [Persisted] = ISNULL([Persisted], 0),
        [Sparse] = ISNULL([Sparse], 0),
        [FileStream] = ISNULL([FileStream], 0),
        [IsColumnSet] = ISNULL([IsColumnSet], 0),
        [BackfillExistingRows] = ISNULL([BackfillExistingRows], 0),
        [EncryptionType] = ISNULL(UPPER([EncryptionType] COLLATE Latin1_General_BIN2), 'NONE'),
        [EncryptionKey] = RTRIM(ISNULL([EncryptionKey], '')),
        [EncryptionAlgorithm] = RTRIM(ISNULL([EncryptionAlgorithm], '')),
        -- Empty string, not NULL: the XML twin produces '' for these and the two paths are asserted
        -- equal row for row, so a NULL here is a real difference rather than a cosmetic one.
        [Collation] = RTRIM(ISNULL([Collation], '')),
        [DataMaskFunction] = RTRIM(ISNULL([DataMaskFunction], ''))

  -- An alias type carries its own collation and SQL Server refuses COLLATE on one (Msg 452), so a column of one never
  -- names a collation and is never compared on it.
  UPDATE #Columns
    SET [Collation] = 'IGNORE'
    WHERE EXISTS (SELECT 1 FROM sys.types ty
                   WHERE ty.is_user_defined = 1 AND ty.is_table_type = 0 AND ty.is_assembly_type = 0
                     AND ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT([DataType], CHARINDEX('(', [DataType] + '(', CASE WHEN CHARINDEX(']', [DataType]) = 0 THEN 1 ELSE LEN([DataType]) - CHARINDEX(']', REVERSE([DataType])) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT([DataType], CHARINDEX('(', [DataType] + '(', CASE WHEN CHARINDEX(']', [DataType]) = 0 THEN 1 ELSE LEN([DataType]) - CHARINDEX(']', REVERSE([DataType])) + 1 END) - 1)) COLLATE Latin1_General_BIN2))))

  -- ColumnScript SECOND, because it is built FROM the values normalized above -- the wrapped name, the
  -- canonicalized type, the defaulted flags. It also reads fn_ServerMajorVersion(), which makes it a fact
  -- about the target server rather than about the model, and therefore something no client ingest path
  -- can supply. This is the line between what the model knows and what only the server knows.
  UPDATE #Columns
    SET [ColumnScript] =
         [ColumnName] + ' ' +
         -- For computed columns only the expression is needed
         CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) <> '' THEN 'AS (' + ComputedExpression + ')' + CASE WHEN ISNULL([Persisted], 0) = 1 THEN ' PERSISTED' ELSE '' END
                                                                                                     -- A computed column is created NOT NULL only when the package says so. Defaulting an omitted Nullable to
                                                                                                     -- NOT NULL here dropped an existing nullable column and failed to put it back when a row's expression
                                                                                                     -- evaluated to NULL -- the deploy aborted with the column gone.
                                                                                                     + CASE WHEN ISNULL([Persisted], 0) = 1 AND [NullableDeclared] = 0 THEN ' NOT NULL' ELSE '' END
              -- A column set is an aggregating XML column: no COLLATE/SPARSE/MASKED/ENCRYPTED/NULL/DEFAULT
              -- clause is legal on it, and SQL Server only accepts adding one (a) at CREATE TABLE time or
              -- (b) via ALTER TABLE in the SAME statement as the sparse columns it aggregates -- both of
              -- which this proc already satisfies by batching a table's new columns into one CREATE/ADD
              -- (see MissingTableAndColumnQuench.sql). A column set added to a table that already has
              -- standalone sparse columns from a prior deploy is left to the engine's own (clear) rejection
              -- rather than pre-validated here.
              WHEN ISNULL([IsColumnSet], 0) = 1 THEN SchemaSmith.fn_NormalizeDataType([DataType]) + ' COLUMN_SET FOR ALL_SPARSE_COLUMNS'
              -- Otherwise build the column definition
              -- SQL Server takes a mask before IDENTITY or ROWGUIDCOL and refuses it after.
              ELSE CASE WHEN RTRIM(ISNULL([DataMaskFunction], '')) <> '' AND SchemaSmith.fn_ServerMajorVersion() >= 13
                        THEN ISNULL(STUFF(SchemaSmith.fn_NormalizeDataType([DataType]), COALESCE(NULLIF(CHARINDEX(' IDENTITY', SchemaSmith.fn_NormalizeDataType([DataType])), 0), NULLIF(CHARINDEX(' ROWGUIDCOL', SchemaSmith.fn_NormalizeDataType([DataType])), 0)), 0, ' MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''')'), SchemaSmith.fn_NormalizeDataType([DataType]))
                        ELSE SchemaSmith.fn_NormalizeDataType([DataType]) END +
                   CASE WHEN ISNULL([FileStream], 0) = 1 THEN ' FILESTREAM' ELSE '' END +
                   CASE WHEN RTRIM(ISNULL([Collation], '')) NOT IN ('IGNORE', '') THEN ' COLLATE ' + [Collation] ELSE '' END +
                   CASE WHEN ISNULL([Sparse], 0) = 1 THEN ' SPARSE' ELSE '' END +
                   -- MASKED WITH / ENCRYPTED WITH are 2016 (major 13). The column DDL is assembled here at parse
                   -- time, so this is the one place the create-path emit is suppressed below the floor;
                   -- DegradeUnsupportedFeatures reports the downgrade and neutralizes the source columns for the
                   -- ALTER/detection passes. Kept gate-consistent with that proc's < 13 check.
                   CASE WHEN RTRIM(ISNULL([DataMaskFunction], '')) <> '' AND SchemaSmith.fn_ServerMajorVersion() >= 13 AND COALESCE(NULLIF(CHARINDEX(' IDENTITY', SchemaSmith.fn_NormalizeDataType([DataType])), 0), NULLIF(CHARINDEX(' ROWGUIDCOL', SchemaSmith.fn_NormalizeDataType([DataType])), 0)) IS NULL THEN ' MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''')' ELSE '' END +
                   CASE WHEN RTRIM(ISNULL([EncryptionType], 'NONE')) <> 'NONE' AND SchemaSmith.fn_ServerMajorVersion() >= 13
                        THEN ' ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = ' + [EncryptionKey] + ', ENCRYPTION_TYPE = ' + [EncryptionType] + ', ALGORITHM = N''' + REPLACE([EncryptionAlgorithm], '''', '''''') + ''')'
                        ELSE '' END +
                   -- A ledger table's generated column (2022): the role, and HIDDEN when declared. Only ever in a CREATE TABLE.
                   ISNULL(CASE UPPER([GeneratedAlways] COLLATE Latin1_General_BIN2) WHEN 'TRANSACTIONIDSTART' THEN ' GENERATED ALWAYS AS TRANSACTION_ID START'
                                                  WHEN 'TRANSACTIONIDEND' THEN ' GENERATED ALWAYS AS TRANSACTION_ID END'
                                                  WHEN 'SEQUENCENUMBERSTART' THEN ' GENERATED ALWAYS AS SEQUENCE_NUMBER START'
                                                  WHEN 'SEQUENCENUMBEREND' THEN ' GENERATED ALWAYS AS SEQUENCE_NUMBER END' END +
                          CASE WHEN ISNULL([Hidden], 0) = 1 THEN ' HIDDEN' ELSE '' END, '') +
                   CASE WHEN ISNULL(Nullable, 0) = 1 THEN ' NULL' ELSE ' NOT NULL' END +
                   CASE WHEN RTRIM(ISNULL([Default], '')) <> '' THEN ' DEFAULT ' + [Default] ELSE '' END
              END

  -- Whether ANSI_PADDING means anything for the column: only char, varchar, binary and varbinary record it (alias types
  -- resolved to their base type). AnsiPadding stays NULL when the package omits it, which leaves the column unmanaged.
  UPDATE #Columns
    SET [PaddingApplies] = CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) = '' AND [IsColumnSet] = 0 AND [FileStream] = 0 AND [EncryptionType] = 'NONE'
                                 -- A ledger table pads every column whatever ANSI_PADDING says, so the setting never applies there.
                                 AND NOT EXISTS (SELECT 1 FROM #Tables lt WITH (NOLOCK)
                                                  WHERE lt.[Schema] = #Columns.[Schema] AND lt.[Name] = #Columns.[TableName] AND ISNULL(lt.[Ledger], 'Off') <> 'Off')
                                 AND EXISTS (SELECT 1 FROM sys.types ty
                                              WHERE ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT(SchemaSmith.fn_NormalizeDataType([DataType]), CHARINDEX('(', SchemaSmith.fn_NormalizeDataType([DataType]) + '(', CASE WHEN CHARINDEX(']', SchemaSmith.fn_NormalizeDataType([DataType])) = 0 THEN 1 ELSE LEN(SchemaSmith.fn_NormalizeDataType([DataType])) - CHARINDEX(']', REVERSE(SchemaSmith.fn_NormalizeDataType([DataType]))) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT(SchemaSmith.fn_NormalizeDataType([DataType]), CHARINDEX('(', SchemaSmith.fn_NormalizeDataType([DataType]) + '(', CASE WHEN CHARINDEX(']', SchemaSmith.fn_NormalizeDataType([DataType])) = 0 THEN 1 ELSE LEN(SchemaSmith.fn_NormalizeDataType([DataType])) - CHARINDEX(']', REVERSE(SchemaSmith.fn_NormalizeDataType([DataType]))) + 1 END) - 1)) COLLATE Latin1_General_BIN2)))
                                                AND TYPE_NAME(ty.system_type_id) IN ('char', 'varchar', 'binary', 'varbinary'))
                                THEN 1 ELSE 0 END

  -- DataType canonicalization runs LAST, after ColumnScript has been built from the un-suffixed type.
  -- ModifiedTableQuench compares against USER_TYPE + DATETIME_PRECISION, which reads back as e.g.
  -- "DATETIME2(7)", so a JSON-declared "DATETIME2" must canonicalize to match or every re-quench sees
  -- false drift and emits a destructive ALTER COLUMN. The EMITTED DDL must NOT carry the suffix, which
  -- is why the order matters rather than being incidental.
  UPDATE #Columns
    SET [DataType] = CASE WHEN UPPER(LTRIM(RTRIM(SchemaSmith.fn_NormalizeDataType([DataType]))) COLLATE Latin1_General_BIN2) IN ('DATETIME2', 'TIME', 'DATETIMEOFFSET')
                           THEN UPPER(LTRIM(RTRIM(SchemaSmith.fn_NormalizeDataType([DataType]))) COLLATE Latin1_General_BIN2) + '(7)'
                           ELSE SchemaSmith.fn_NormalizeDataType([DataType]) END




  -- DERIVE -- catalog-dependent, so it runs after the rows exist and however they got there. The
  -- predicate is unchanged from the SELECT it moved out of, with t.* replaced by the row's own carried
  -- [Schema]/[TableName] and the parent's [OldName] joined back from #TableDefinitions (the only field
  -- it needed that #Columns does not carry itself).
  -- The parent's [OldName] is fetched through a SMALL KEYED lookup rather than joined straight off
  -- #TableDefinitions. Both tables key on NVARCHAR(MAX) columns, and LOB types cannot be hash-join
  -- keys -- SQL Server degrades to nested loops, which measured 65 SECONDS over 33,877 column rows
  -- against 27s for the entire parse before this pass existed. Narrowing the keys to NVARCHAR(400) and
  -- indexing them restores a normal join. The inline version this replaced never paid it: the parent
  -- row was already in scope from the CROSS APPLY, so there was no join at all.
  -- EVERYTHING THIS DECISION NEEDS, KEYED AND READ ONCE.
  --
  -- The working set stores every identifier as NVARCHAR(MAX), which cannot be indexed and cannot be
  -- compared cheaply. Deciding "is this a new column?" per row therefore meant, for each of 33,877
  -- declared columns: a correlated scan of all 1,783 parent rows comparing two LOB columns, plus three
  -- COLUMNPROPERTY(OBJECT_ID(...), fn_StripBracketWrapping(...)) calls -- catalog lookups behind a
  -- scalar UDF, which also pins the statement to a serial plan. Measured at 19,512 ms on that model,
  -- two thirds of the whole parse and more than the JSON shred feeding it.
  --
  -- Both halves are hoisted into keyed lookups built once. Parent facts (its OldName, and whether it is
  -- a new table) collapse to one row per table; the live columns come from a single scan of sys.columns.
  -- Names are matched in the bracket-wrapped form the working set already stores, so nothing is stripped
  -- per row.
  DROP TABLE IF EXISTS #ParentLookup;
  CREATE TABLE #ParentLookup
  (
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [Name] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [OldName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    -- Whether the PARENT is being created by this run. Replaces a correlated NOT EXISTS over #Tables
    -- that ran once per column and compared LOB columns to do it.
    [ParentIsNew] BIT NOT NULL
  )
  INSERT INTO #ParentLookup ([Schema], [Name], [OldName], [ParentIsNew])
  SELECT CONVERT(NVARCHAR(200), td.[Schema]), CONVERT(NVARCHAR(200), td.[Name]),
         CONVERT(NVARCHAR(200), td.[OldName]),
         CONVERT(BIT, CASE WHEN MAX(CASE WHEN x.[NewTable] = 1 THEN 1 ELSE 0 END) = 1 THEN 1 ELSE 0 END)
    FROM #TableDefinitions td WITH (NOLOCK)
    LEFT JOIN #Tables x WITH (NOLOCK)
      ON CONVERT(NVARCHAR(200), x.[Schema]) = CONVERT(NVARCHAR(200), td.[Schema])
     AND CONVERT(NVARCHAR(200), x.[Name]) = CONVERT(NVARCHAR(200), td.[Name])
   GROUP BY CONVERT(NVARCHAR(200), td.[Schema]), CONVERT(NVARCHAR(200), td.[Name]), CONVERT(NVARCHAR(200), td.[OldName]);
  CREATE CLUSTERED INDEX [ix_ParentLookup] ON #ParentLookup ([Schema], [Name]);

  -- The live columns. COLLATE DATABASE_DEFAULT is not incidental: a temp table's columns take TEMPDB's
  -- collation while OBJECT_ID resolves a name in the DATABASE's, so comparing under the database default
  -- both avoids a collation conflict and keeps the answer the one the catalog would have given.
  DROP TABLE IF EXISTS #ExistingColumns;
  CREATE TABLE #ExistingColumns
  (
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ColumnName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL
  )
  INSERT INTO #ExistingColumns ([Schema], [TableName], [ColumnName])
  SELECT QUOTENAME(s.[name]), QUOTENAME(o.[name]), QUOTENAME(col.[name])
    FROM sys.columns col
    JOIN sys.objects o ON o.[object_id] = col.[object_id] AND o.[type] = 'U'
    JOIN sys.schemas s ON s.[schema_id] = o.[schema_id];
  -- Keyed on schema+table only: three NVARCHAR(200) columns exceed the 900-byte index key limit, and a
  -- seek to the table with the column name as a residual is the same work -- a table has few columns.
  CREATE CLUSTERED INDEX [ix_ExistingColumns] ON #ExistingColumns ([Schema], [TableName]);

  -- The declared columns, narrowed ONCE. Every identifier in the working set is NVARCHAR(MAX), so each
  -- comparison below would otherwise be a LOB comparison repeated per row and per lookup. One pass
  -- converts them to a width that can be indexed and compared cheaply; [_RowId] carries the result back.
  DROP TABLE IF EXISTS #ColumnKeys;
  CREATE TABLE #ColumnKeys
  (
    [_RowId] BIGINT NULL,
    [KeySchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyTableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyColumnName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyOldName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [IsComputed] BIT NOT NULL
  )
  INSERT INTO #ColumnKeys ([_RowId], [KeySchema], [KeyTableName], [KeyColumnName], [KeyOldName], [IsComputed])
  SELECT [_RowId], CONVERT(NVARCHAR(200), [Schema]), CONVERT(NVARCHAR(200), [TableName]),
         CONVERT(NVARCHAR(200), [ColumnName]), CONVERT(NVARCHAR(200), [OldName]),
         CONVERT(BIT, CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) <> '' THEN 1 ELSE 0 END)
    FROM #Columns WITH (NOLOCK);
  CREATE CLUSTERED INDEX [ix_ColumnKeys] ON #ColumnKeys ([_RowId]);

  UPDATE c
     SET [NewColumn] = CONVERT(BIT, CASE WHEN (k.[IsComputed] = 1 OR ISNULL(td.[ParentIsNew], 0) = 0)
                            AND NOT EXISTS (SELECT * FROM #ExistingColumns e
                                             WHERE e.[Schema] = k.[KeySchema] COLLATE DATABASE_DEFAULT
                                               AND e.[TableName] = k.[KeyTableName] COLLATE DATABASE_DEFAULT
                                               AND e.[ColumnName] = k.[KeyColumnName] COLLATE DATABASE_DEFAULT)
                            -- Not a new column if it exists by current name in the table being renamed from (table rename scenario)
                            AND NOT EXISTS (SELECT * FROM #ExistingColumns e
                                             WHERE e.[Schema] = k.[KeySchema] COLLATE DATABASE_DEFAULT
                                               AND e.[TableName] = td.[OldName] COLLATE DATABASE_DEFAULT
                                               AND e.[ColumnName] = k.[KeyColumnName] COLLATE DATABASE_DEFAULT)
                            -- Not a new column if the column's own OldName exists (column rename scenario)
                            AND NOT EXISTS (SELECT * FROM #ExistingColumns e
                                             WHERE e.[Schema] = k.[KeySchema] COLLATE DATABASE_DEFAULT
                                               AND e.[TableName] = k.[KeyTableName] COLLATE DATABASE_DEFAULT
                                               AND e.[ColumnName] = k.[KeyOldName] COLLATE DATABASE_DEFAULT)
                           THEN 1 ELSE 0 END)
    FROM #Columns c
    JOIN #ColumnKeys k ON k.[_RowId] = c.[_RowId]
    LEFT JOIN #ParentLookup td ON td.[Schema] = k.[KeySchema] AND td.[Name] = k.[KeyTableName];
  DROP TABLE IF EXISTS #ColumnKeys;
  DROP TABLE IF EXISTS #ParentLookup;
  DROP TABLE IF EXISTS #ExistingColumns;

  -- Identify Columns to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #Columns WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #Columns WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)

  IF EXISTS (SELECT 1 FROM #LiveMasks) EXEC SchemaSmith.KeepUndeclaredProtections @Step = 'columns'

  -- The declared period columns go onto their table row and off #Columns, so no ordinary column pass sees them.
  IF EXISTS (SELECT 1 FROM #Columns WITH (NOLOCK) WHERE UPPER([GeneratedAlways] COLLATE Latin1_General_BIN2) IN ('ROWSTART', 'ROWEND')) EXEC SchemaSmith.LiftPeriodColumns
  -- A ledger table's declared generated columns, by role; on an existing table they converge in LedgerQuench.
  IF EXISTS (SELECT 1 FROM #Columns WITH (NOLOCK) WHERE UPPER([GeneratedAlways] COLLATE Latin1_General_BIN2) IN ('TRANSACTIONIDSTART', 'TRANSACTIONIDEND', 'SEQUENCENUMBERSTART', 'SEQUENCENUMBEREND')) EXEC SchemaSmith.LiftLedgerColumns

  -- Don't try to apply tables without columns, except an edge table, which needs none of its own
  DELETE FROM #Tables
    WHERE NOT EXISTS (SELECT * FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = #Tables.[Schema] AND c.[TableName] = #Tables.[Name])
      AND ISNULL(#Tables.[GraphType], '') <> 'Edge'
  DELETE FROM #TableDefinitions
    WHERE NOT EXISTS (SELECT * FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = #TableDefinitions.[Schema] AND c.[TableName] = #TableDefinitions.[Name])
      AND ISNULL(#TableDefinitions.[GraphType], '') <> 'Edge'

  RAISERROR('Parse Indexes from Json', 10, 100) WITH NOWAIT
  INSERT INTO #Indexes ([_RowId], [Schema], [TableName], [IndexName], [CompressionType], [XmlCompression], [PrimaryKey], [Unique], [UniqueConstraint], [Clustered], [ColumnStore], [FillFactor], [FilterExpression], [FileGroup], [PartitionScheme], [PartitionColumn], [BucketCount], [UpdateFillFactor], [IndexColumns], [IncludeColumns], [IgnoreDuplicateKey], [PadIndex], [Disabled], [Order], [ShouldApplyExpression], [VariantName], [Description])
  -- INGEST ONLY -- raw values; NORMALIZE below owns every transform, so a second ingestion path gets
  -- the same treatment from the same code rather than a reimplementation of these rules.
  -- [UpdateFillFactor] is computed here, not in NORMALIZE: it combines the @UpdateFillFactor parameter
  -- with the PARENT table's flag, and the parent row is in scope here.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], i.[IndexName], i.[CompressionType], i.[XmlCompression], i.[PrimaryKey],
         i.[Unique],
         i.[UniqueConstraint], i.[Clustered], i.[ColumnStore], i.[FillFactor],
         i.[FilterExpression], i.[FileGroup],
         i.[PartitionScheme], i.[PartitionColumn], [BucketCount] = i.[BucketCount],
         [UpdateFillFactor] = CONVERT(BIT, CASE WHEN @UpdateFillFactor = 1 OR t.[UpdateFillFactor] = 1 OR i.[UpdateFillFactor] = 1 THEN 1 ELSE 0 END),
         i.[IndexColumns],
         i.[IncludeColumns],
         i.[IgnoreDuplicateKey], i.[PadIndex], i.[Disabled], i.[Order],
         i.[ShouldApplyExpression], i.[VariantName], [Description] = COALESCE(i.[Description], i.[LegacyDescription])
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(Indexes) WITH (
      [IndexName] NVARCHAR(500) '$.Name',
      [CompressionType] NVARCHAR(100) '$.CompressionType',
      [XmlCompression] BIT '$.XmlCompression',
      [PrimaryKey] BIT '$.PrimaryKey',
      [Unique] BIT '$.Unique',
	  [UniqueConstraint] BIT '$.UniqueConstraint',
      [Clustered] BIT '$.Clustered',
      [ColumnStore] BIT '$.ColumnStore',
      [IgnoreDuplicateKey] BIT '$.IgnoreDuplicateKey',
      [PadIndex] BIT '$.PadIndex',
      [Disabled] BIT '$.Disabled',
      [Order] NVARCHAR(MAX) '$.Order',
      [FillFactor] TINYINT '$.FillFactor',
      [FilterExpression] NVARCHAR(MAX) '$.FilterExpression',
      [IndexColumns] NVARCHAR(MAX) '$.IndexColumns',
      [IncludeColumns] NVARCHAR(MAX) '$.IncludeColumns',
      [FileGroup] NVARCHAR(500) '$.FileGroup',
      [PartitionScheme] NVARCHAR(500) '$.PartitionScheme',
      [PartitionColumn] NVARCHAR(500) '$.PartitionColumn',
      [BucketCount] INT '$.BucketCount',
      [UpdateFillFactor] BIT '$.UpdateFillFactor',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [Description] NVARCHAR(MAX) '$.Description',
      [LegacyDescription] NVARCHAR(MAX) '$.Extensions.ExtendedProperties.MS_Description'
      ) i;
  
  -- NORMALIZE -- one definition, applied however the rows arrived. Every assignment reads the row's
  -- PRE-UPDATE values (SQL Server evaluates the whole SET list against the old row), so [Unique] still
  -- sees the raw [PrimaryKey]/[UniqueConstraint] even though those are being defaulted in the same
  -- statement -- which is what keeps this a faithful move rather than a re-ordering.
  UPDATE #Indexes
     SET [IndexName]        = SchemaSmith.fn_SafeBracketWrap([IndexName]),
         [CompressionType]  = CASE WHEN ISNULL([ColumnStore], 0) = 1 AND ISNULL(NULLIF(RTRIM([CompressionType]), ''), 'NONE') = 'NONE' THEN 'COLUMNSTORE' ELSE ISNULL(NULLIF(RTRIM([CompressionType]), ''), 'NONE') END,
         [XmlCompression]   = ISNULL([XmlCompression], 0),
         [PrimaryKey]       = ISNULL([PrimaryKey], 0),
         [Unique]           = COALESCE(NULLIF([Unique], 0), NULLIF([PrimaryKey], 0), [UniqueConstraint], 0),
         [UniqueConstraint] = ISNULL([UniqueConstraint], 0),
         [Clustered]        = ISNULL([Clustered], 0),
         [ColumnStore]      = ISNULL([ColumnStore], 0),
         [FillFactor]       = ISNULL(NULLIF([FillFactor], 0), 100),
         [FileGroup]        = SchemaSmith.fn_SafeBracketWrap([FileGroup]),
         [PartitionScheme]  = SchemaSmith.fn_SafeBracketWrap([PartitionScheme]),
         [PartitionColumn]  = SchemaSmith.fn_SafeBracketWrap([PartitionColumn]),
         [IndexColumns]     = (SELECT STRING_AGG(CAST(CASE WHEN UPPER(RTRIM([value]) COLLATE Latin1_General_BIN2) LIKE '% DESC'
                                                           THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM([value]), 1, LEN(RTRIM([value])) - 5)) + ' DESC'
                                                           WHEN UPPER(RTRIM([value]) COLLATE Latin1_General_BIN2) LIKE '% ASC'
                                                           THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM([value]), 1, LEN(RTRIM([value])) - 4))
                                                           ELSE SchemaSmith.fn_SafeBracketWrap([value])
                                                           END AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                                 FROM SchemaSmith.fn_SplitList([IndexColumns], ',')
                                WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''),
         [IncludeColumns]   = (SELECT STRING_AGG(SchemaSmith.fn_SafeBracketWrap([value]), ',') WITHIN GROUP (ORDER BY SchemaSmith.fn_SafeBracketWrap([value]))
                                 FROM SchemaSmith.fn_SplitList([IncludeColumns], ',')
                                WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''),
         [IgnoreDuplicateKey] = ISNULL([IgnoreDuplicateKey], 0),
         [PadIndex]         = ISNULL([PadIndex], 0),
         [Disabled]         = ISNULL([Disabled], 0),
         -- The ordered-columnstore column list, in declared order (it is the sort order).
         [Order]            = (SELECT STRING_AGG(CAST(SchemaSmith.fn_SafeBracketWrap([value]) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                                 FROM SchemaSmith.fn_SplitList([Order], ',')
                                WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '');

  -- A nonclustered columnstore index has no key: its columns are included columns, which is how they are read back. Declared
  -- in IndexColumns instead, they are moved there, so the index is created and compares equal to its extraction.
  UPDATE #Indexes
     SET [IncludeColumns] = STUFF((SELECT ',' + [value]
                                     FROM SchemaSmith.fn_SplitList([IndexColumns], ',')
                                     ORDER BY [value] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [IndexColumns] = NULL
   WHERE [ColumnStore] = 1 AND [Clustered] = 0 AND RTRIM(ISNULL([IncludeColumns], '')) = '' AND RTRIM(ISNULL([IndexColumns], '')) <> ''

  -- Identify Indexes to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #Indexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #Indexes WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)
  
  RAISERROR('Parse XML Indexes from Json', 10, 100) WITH NOWAIT
  INSERT INTO #XmlIndexes ([_RowId], [Schema], [TableName], [IndexName], [IsPrimary], [Column], [PrimaryIndex], [SecondaryIndexType], [XmlCompression], [ShouldApplyExpression], [VariantName], [Selective], [ForPath], [Description])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         -- INGEST ONLY -- NORMALIZE below owns the transforms.
         t.[Schema], t.[Name] AS [TableName], i.[IndexName], i.[IsPrimary],
         i.[Column], i.[PrimaryIndex],
         UPPER(i.[SecondaryIndexType] COLLATE Latin1_General_BIN2), i.[XmlCompression], i.[ShouldApplyExpression], i.[VariantName], i.[Selective], i.[ForPath], i.[Description]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(XmlIndexes) WITH (
      [IndexName] NVARCHAR(500) '$.Name',
      [IsPrimary] BIT '$.IsPrimary',
      [Column] NVARCHAR(500) '$.Column',
      [PrimaryIndex] NVARCHAR(500) '$.PrimaryIndex',
	  [SecondaryIndexType] NVARCHAR(500) '$.SecondaryIndexType',
      [XmlCompression] BIT '$.XmlCompression',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [Selective] NVARCHAR(MAX) '$.Selective' AS JSON,
      [ForPath] NVARCHAR(200) '$.ForPath',
      [Description] NVARCHAR(MAX) '$.Description'
      ) i;

  -- NORMALIZE -- one definition, applied however the rows arrived.
  UPDATE #XmlIndexes
     SET [IndexName]    = SchemaSmith.fn_SafeBracketWrap([IndexName]),
         [Column]       = SchemaSmith.fn_SafeBracketWrap([Column]),
         [PrimaryIndex] = SchemaSmith.fn_SafeBracketWrap([PrimaryIndex]),
         [XmlCompression] = ISNULL([XmlCompression], 0);
{{ParseSelectiveXmlIndexesJson}}

  -- Identify XmlIndexes to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #XmlIndexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #XmlIndexes WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)
  
  RAISERROR('Parse Spatial Indexes from Json', 10, 100) WITH NOWAIT
  INSERT INTO #SpatialIndexes ([_RowId], [Schema], [TableName], [IndexName], [Column], [Tessellation], [XMin], [YMin], [XMax], [YMax],
                               [Level1], [Level2], [Level3], [Level4], [CellsPerObject], [FillFactor], [CompressionType], [ShouldApplyExpression], [VariantName], [Description])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         -- INGEST ONLY -- NORMALIZE below owns the transforms.
         t.[Schema], t.[Name] AS [TableName], s.[IndexName], s.[Column], s.[Tessellation], s.[XMin], s.[YMin], s.[XMax], s.[YMax],
         s.[Level1], s.[Level2], s.[Level3], s.[Level4], s.[CellsPerObject], s.[FillFactor], s.[CompressionType], s.[ShouldApplyExpression], s.[VariantName], s.[Description]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(SpatialIndexes) WITH (
      [IndexName] NVARCHAR(500) '$.Name',
      [Column] NVARCHAR(500) '$.Column',
      [Tessellation] NVARCHAR(30) '$.Tessellation',
      [XMin] FLOAT '$.BoundingBox.XMin',
      [YMin] FLOAT '$.BoundingBox.YMin',
      [XMax] FLOAT '$.BoundingBox.XMax',
      [YMax] FLOAT '$.BoundingBox.YMax',
      [Level1] NVARCHAR(10) '$.Grids.Level1',
      [Level2] NVARCHAR(10) '$.Grids.Level2',
      [Level3] NVARCHAR(10) '$.Grids.Level3',
      [Level4] NVARCHAR(10) '$.Grids.Level4',
      [CellsPerObject] INT '$.CellsPerObject',
      [FillFactor] TINYINT '$.FillFactor',
      [CompressionType] NVARCHAR(100) '$.CompressionType',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [Description] NVARCHAR(MAX) '$.Description'
      ) s;

  -- NORMALIZE -- names wrapped, the scheme and densities in upper case, however the rows arrived.
  UPDATE #SpatialIndexes
     SET [IndexName]    = SchemaSmith.fn_SafeBracketWrap([IndexName]),
         [Column]       = SchemaSmith.fn_SafeBracketWrap([Column]),
         [Tessellation] = UPPER(NULLIF(RTRIM([Tessellation]), '') COLLATE Latin1_General_BIN2),
         [Level1]       = UPPER(NULLIF(RTRIM([Level1]), '') COLLATE Latin1_General_BIN2),
         [Level2]       = UPPER(NULLIF(RTRIM([Level2]), '') COLLATE Latin1_General_BIN2),
         [Level3]       = UPPER(NULLIF(RTRIM([Level3]), '') COLLATE Latin1_General_BIN2),
         [Level4]       = UPPER(NULLIF(RTRIM([Level4]), '') COLLATE Latin1_General_BIN2),
         [FillFactor]   = NULLIF([FillFactor], 0),
         [CompressionType] = UPPER(NULLIF(RTRIM([CompressionType]), '') COLLATE Latin1_General_BIN2);

  -- Identify SpatialIndexes to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #SpatialIndexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #SpatialIndexes WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

{{ParseJsonIndexesJson}}
  RAISERROR('Parse Foreign Keys from Json', 10, 100) WITH NOWAIT
  -- I5: missing/blank RelatedTableSchema is a programmer error after slice-1's resolver
  -- (which fills it from the platform default for regular templates or {{SchemaName}} for
  -- schema templates). Silent 'dbo' fallback here is data-loss-equivalent — fail loud.
  -- Implementation note: this check runs against the #ForeignKeys temp table AFTER the
  -- main FK parse below, not against the raw @TableDefinitions JSON. Running it earlier
  -- against the JSON ran into OPENJSON 'AS JSON' edge cases with single-object inputs
  -- (the kindling JSON for SchemaSmith's own bootstrap tables passes a single object).
  -- Post-parse the check is uniform across object / array inputs.

  INSERT INTO #ForeignKeys ([_RowId], [Schema], [TableName], [KeyName], [RelatedTableSchema], [RelatedTable], [Columns], [RelatedColumns], [DeleteAction], [UpdateAction], [ShouldApplyExpression], [VariantName], [Enforced], [Validated], [NotForReplication])
  -- INGEST ONLY -- raw values straight off the shred. Every transform that used to live in this SELECT
  -- moved to the NORMALIZE pass below, so that a second ingestion path (C# bulk-loading these rows
  -- instead of shredding JSON) gets the identical treatment from one definition rather than a
  -- reimplementation. Two producers of one working set is the drift risk the whole design turns on.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], f.[KeyName],
         f.[RelatedTableSchema], f.[RelatedTable],
         f.[Columns],
         f.[RelatedColumns],
         f.[DeleteAction],
         f.[UpdateAction],
         f.[ShouldApplyExpression], f.[VariantName],
         f.[Enforced], f.[Validated], f.[NotForReplication]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(ForeignKeys) WITH (
      [KeyName] NVARCHAR(500) '$.Name',
      [Columns] NVARCHAR(MAX) '$.Columns',
      [RelatedTableSchema] NVARCHAR(500) '$.RelatedTableSchema',
      [RelatedTable] NVARCHAR(500) '$.RelatedTable',
      [RelatedColumns] NVARCHAR(MAX) '$.RelatedColumns',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [DeleteAction] NVARCHAR(20) '$.DeleteAction',
      [UpdateAction] NVARCHAR(20) '$.UpdateAction',
      [Enforced] BIT '$.Enforced',
      [Validated] BIT '$.Validated',
      [NotForReplication] BIT '$.NotForReplication'
      ) f;

  -- I5: post-parse RelatedTableSchema check. fn_SafeBracketWrap(NULL) returns NULL
  -- (string concat with NULL yields NULL), and fn_SafeBracketWrap('') returns '[]'.
  -- Both sentinels indicate a blank input — fail loud rather than letting downstream
  -- code emit DDL against an unintended schema.
  -- NORMALIZE -- one definition, applied however the rows arrived (JSON shred today, bulk-loaded
  -- rows tomorrow). Identifier bracket-wrapping, the comma-list rebuild that drops empty entries, and
  -- the NO ACTION defaulting were all inline in the SELECT above; reproducing them in C# instead would
  -- have been a second implementation of the same rules, which is precisely how the two paths diverge.
  UPDATE #ForeignKeys
     SET [KeyName]           = SchemaSmith.fn_SafeBracketWrap([KeyName]),
         [RelatedTableSchema] = SchemaSmith.fn_SafeBracketWrap([RelatedTableSchema]),
         [RelatedTable]      = SchemaSmith.fn_SafeBracketWrap([RelatedTable]),
         [Columns]           = (SELECT STRING_AGG(CAST(SchemaSmith.fn_SafeBracketWrap([value]) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                                  FROM SchemaSmith.fn_SplitList([Columns], ',')
                                 WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''),
         [RelatedColumns]    = (SELECT STRING_AGG(CAST(SchemaSmith.fn_SafeBracketWrap([value]) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                                  FROM SchemaSmith.fn_SplitList([RelatedColumns], ',')
                                 WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''),
         -- Upper-cased: in a case-sensitive database "cascade" did not equal the catalog's CASCADE, and the key was re-created on
         -- every deploy. Under a binary collation, as a Turkish database would upper-case i to a dotted I.
         [DeleteAction]      = UPPER(ISNULL(NULLIF(LTRIM(RTRIM([DeleteAction])), ''), 'NO ACTION') COLLATE Latin1_General_BIN2),
         [UpdateAction]      = UPPER(ISNULL(NULLIF(LTRIM(RTRIM([UpdateAction])), ''), 'NO ACTION') COLLATE Latin1_General_BIN2);

  IF EXISTS (SELECT 1 FROM #ForeignKeys WITH (NOLOCK)
               WHERE [RelatedTableSchema] IS NULL OR [RelatedTableSchema] IN ('[]', '[ ]', ''))
  BEGIN
    DECLARE @v_BadFk NVARCHAR(500) =
      (SELECT TOP 1 ISNULL([KeyName], '<unnamed>') FROM #ForeignKeys WITH (NOLOCK)
         WHERE [RelatedTableSchema] IS NULL OR [RelatedTableSchema] IN ('[]', '[ ]', ''));
    DECLARE @v_FkMsg NVARCHAR(2000) = 'Foreign key ''' + @v_BadFk + ''' is missing RelatedTableSchema. ' +
      'RelatedTableSchema must be populated before reaching ParseTableJsonIntoTempTables — this is a programmer error. ' +
      'In production the SchemaDefaultResolver fills RelatedTableSchema with the platform default for regular templates ' +
      'or {{SchemaName}} for schema templates; a blank value here means a caller bypassed Template.Load.';
    THROW 51000, @v_FkMsg, 1;
  END

  -- Identify ForeignKeys to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #ForeignKeys WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #ForeignKeys WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)

  RAISERROR('Parse Table Level Check Constraints from Json', 10, 100) WITH NOWAIT
  INSERT INTO #CheckConstraints ([_RowId], [Schema], [TableName], [ConstraintName], [Expression], [ShouldApplyExpression], [VariantName], [Enforced], [Validated], [NotForReplication])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], c.[ConstraintName], c.[Expression], c.[ShouldApplyExpression], c.[VariantName],
         c.[Enforced], c.[Validated], c.[NotForReplication]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(CheckConstraints) WITH (
      [ConstraintName] NVARCHAR(500) '$.Name',
      [Expression] NVARCHAR(MAX) '$.Expression',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName',
      [Enforced] BIT '$.Enforced',
      [Validated] BIT '$.Validated',
      [NotForReplication] BIT '$.NotForReplication'
      ) c;

  -- Every component's Extensions.ExtendedProperties bag, one row per name, as written. ExtendedPropertyQuench
  -- matches the rows to the components that survive the ShouldApply pruning below, so nothing is pruned here.
  INSERT INTO #ExtendedProperties ([ObjectType], [Schema], [TableName], [ObjectName], [Name], [Value])
  SELECT 'table', t.[Schema], t.[Name], NULL, ep.[key], ep.[value]
    FROM OPENJSON(@TableDefinitions) WITH ([Schema] NVARCHAR(500) '$.Schema', [Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) t
    CROSS APPLY OPENJSON(t.[Eps]) ep
   WHERE t.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'column', t.[Schema], t.[Name], c.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[Columns]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) c
    CROSS APPLY OPENJSON(c.[Eps]) ep
   WHERE c.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], i.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[Indexes]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) i
    CROSS APPLY OPENJSON(i.[Eps]) ep
   WHERE i.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'foreignKey', t.[Schema], t.[Name], k.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[ForeignKeys]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) k
    CROSS APPLY OPENJSON(k.[Eps]) ep
   WHERE k.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'constraint', t.[Schema], t.[Name], cc.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[CheckConstraints]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) cc
    CROSS APPLY OPENJSON(cc.[Eps]) ep
   WHERE cc.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], i.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[XmlIndexes]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) i
    CROSS APPLY OPENJSON(i.[Eps]) ep
   WHERE i.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], i.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[SpatialIndexes]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) i
    CROSS APPLY OPENJSON(i.[Eps]) ep
   WHERE i.[Eps] IS NOT NULL
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], i.[Name], ep.[key], ep.[value]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(t.[JsonIndexes]) WITH ([Name] NVARCHAR(500) '$.Name', [Eps] NVARCHAR(MAX) '$.Extensions.ExtendedProperties' AS JSON) i
    CROSS APPLY OPENJSON(i.[Eps]) ep
   WHERE i.[Eps] IS NOT NULL

  -- Identify CheckConstraints to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG('DELETE FROM #CheckConstraints WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');', CHAR(13) + CHAR(10))
    FROM #CheckConstraints WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)
  
  RAISERROR('Parse Edge Constraints from Json', 10, 100) WITH NOWAIT
  INSERT INTO #EdgeConstraints ([_RowId], [Schema], [TableName], [ConstraintName], [DeleteAction], [ClauseSet], [ShouldApplyExpression], [VariantName])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         SchemaSmith.fn_SafeBracketWrap(t.[Schema]), SchemaSmith.fn_SafeBracketWrap(t.[Name]), SchemaSmith.fn_SafeBracketWrap(e.[ConstraintName]),
         CASE WHEN UPPER(RTRIM(ISNULL(e.[DeleteAction], '')) COLLATE Latin1_General_BIN2) = 'CASCADE' THEN 'CASCADE' ELSE 'NO ACTION' END,
         -- A bare table name is in the edge table's own schema, as SQL Server resolves it; a qualified one keeps its schema.
         (SELECT STRING_AGG(CAST(x.[Clause] AS NVARCHAR(MAX)), ', ') WITHIN GROUP (ORDER BY x.[Clause])
            FROM OPENJSON(e.[Clauses]) WITH ([FromTable] NVARCHAR(500) '$.FromTable', [ToTable] NVARCHAR(500) '$.ToTable') c
            CROSS APPLY (SELECT [Clause] = ISNULL(QUOTENAME(PARSENAME(c.[FromTable], 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(c.[FromTable], 1)) + ' TO ' +
                                            ISNULL(QUOTENAME(PARSENAME(c.[ToTable], 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(c.[ToTable], 1))) x),
         e.[ShouldApplyExpression], e.[VariantName]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON(EdgeConstraints) WITH (
      [ConstraintName] NVARCHAR(500) '$.Name',
      [DeleteAction] NVARCHAR(20) '$.DeleteAction',
      [Clauses] NVARCHAR(MAX) '$.Clauses' AS JSON,
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName'
      ) e;

  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #EdgeConstraints WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #EdgeConstraints WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)

  RAISERROR('Parse Statistics from Json', 10, 100) WITH NOWAIT
  INSERT INTO #Statistics ([_RowId], [Schema], [TableName], [StatisticName], [SampleSize], [FilterExpression], [Columns], [ShouldApplyExpression], [VariantName])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         -- INGEST ONLY -- NORMALIZE below owns the transforms.
         t.[Schema], t.[Name] AS [TableName], s.[StatisticName], s.[SampleSize], s.[FilterExpression],
         s.[Columns],
         s.[ShouldApplyExpression], s.[VariantName]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON([Statistics]) WITH (
      [StatisticName] NVARCHAR(500) '$.Name',
      [SampleSize] TINYINT '$.SampleSize',
      [FilterExpression] NVARCHAR(MAX) '$.FilterExpression',
      [Columns] NVARCHAR(MAX) '$.Columns',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName'
      ) s;

  -- NORMALIZE -- one definition, applied however the rows arrived.
  UPDATE #Statistics
     SET [StatisticName] = SchemaSmith.fn_SafeBracketWrap([StatisticName]),
         [SampleSize]    = ISNULL([SampleSize], 0),
         [Columns]       = (SELECT STRING_AGG(CAST(SchemaSmith.fn_SafeBracketWrap([value]) AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                              FROM SchemaSmith.fn_SplitList([Columns], ',')
                             WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '');

  -- Identify Statistics to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #Statistics WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #Statistics WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)
  
  RAISERROR('Parse Full Text Indexes from Json', 10, 100) WITH NOWAIT
  INSERT INTO #FullTextIndexes ([_RowId], [Schema], [TableName], [FullTextCatalog], [KeyIndex], [ChangeTracking], [StopList], [Columns], [ShouldApplyExpression], [VariantName])
  -- INGEST ONLY -- raw values; NORMALIZE below owns every transform, including the LANGUAGE and
  -- STATISTICAL_SEMANTICS handling, so a second ingestion path cannot reimplement them differently.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], f.[FullTextCatalog], f.[KeyIndex],
         f.[ChangeTracking],
         f.[StopList],
         f.[Columns],
         f.[ShouldApplyExpression], f.[VariantName]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY OPENJSON([FullTextIndex]) WITH (
      [Columns] NVARCHAR(MAX) '$.Columns',
      [FullTextCatalog] NVARCHAR(500) '$.FullTextCatalog',
      [KeyIndex] NVARCHAR(500) '$.KeyIndex',
      [ChangeTracking] NVARCHAR(500) '$.ChangeTracking',
      [StopList] NVARCHAR(500) '$.StopList',
      [ShouldApplyExpression] NVARCHAR(MAX) '$.ShouldApplyExpression',
      [VariantName] NVARCHAR(128) '$.VariantName'
      ) f;

  -- NORMALIZE -- one definition, applied however the rows arrived.
  UPDATE #FullTextIndexes
     SET [FullTextCatalog] = SchemaSmith.fn_SafeBracketWrap([FullTextCatalog]),
         [KeyIndex]        = SchemaSmith.fn_SafeBracketWrap([KeyIndex]),
         -- Guarded like StopList beside it. Unguarded, this concatenates into the CREATE FULLTEXT INDEX
         -- statement, and T-SQL concatenation with NULL yields NULL -- the whole statement becomes NULL
         -- and NO index is created, with no error and no log line. Reachable from an ordinary package:
         -- the C# default is AUTO, but an explicit "ChangeTracking": null in a table file overwrites it.
         -- 'AUTO' here matches that C# default, so omitted and explicitly-null behave the same.
         [ChangeTracking]  = COALESCE(NULLIF(RTRIM([ChangeTracking]), ''), 'AUTO'),
         [StopList]        = CASE WHEN UPPER(SchemaSmith.fn_StripBracketWrapping(RTRIM([StopList])) COLLATE Latin1_General_BIN2) = 'OFF' THEN 'OFF' ELSE SchemaSmith.fn_SafeBracketWrap(COALESCE(NULLIF(RTRIM([StopList]), ''), 'SYSTEM')) END,
         -- Full-text LANGUAGE churn: a per-column "LANGUAGE nnnn" suffix must round-trip byte-identical
         -- against the live-side build in ModifiedTableQuench.sql (drift compares these as strings). Peel
         -- it off before bracket-wrapping the column (+ optional TYPE COLUMN) part -- same shape as the
         -- " DESC" handling for IndexColumns -- then reattach it; the LCID is variable-length so it is
         -- located and sliced rather than trimmed by a fixed count. Mirrors IndexOnlyQuench.sql's
         -- declared-side parse exactly.
         [Columns]         = (SELECT STRING_AGG(CAST(CASE WHEN RTRIM([value]) LIKE '% LANGUAGE [0-9]%'
                                                   THEN SchemaSmith.fn_SafeBracketWrapFullTextColumn(LEFT(RTRIM([value]), CHARINDEX(' LANGUAGE ', RTRIM([value])) - 1)) +
                                                        ' LANGUAGE ' + SUBSTRING(RTRIM([value]), CHARINDEX(' LANGUAGE ', RTRIM([value])) + 10, 4000)
                                                   -- A column may carry STATISTICAL_SEMANTICS with no LANGUAGE. Without this branch the whole
                                                   -- token would be bracket-wrapped as part of the column name ([Body STATISTICAL_SEMANTICS]),
                                                   -- which never matches the live-side render and churns the index on every deploy.
                                                   WHEN RTRIM([value]) LIKE '% STATISTICAL[_]SEMANTICS'
                                                        THEN SchemaSmith.fn_SafeBracketWrapFullTextColumn(LEFT(RTRIM([value]), CHARINDEX(' STATISTICAL_SEMANTICS', RTRIM([value])) - 1)) +
                                                             ' STATISTICAL_SEMANTICS'
                                                   ELSE SchemaSmith.fn_SafeBracketWrapFullTextColumn([value])
                                                   END AS NVARCHAR(MAX)), ',') WITHIN GROUP (ORDER BY [Ordinal])
                                FROM SchemaSmith.fn_SplitList([Columns], ',')
                               WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '');

  -- Identify FullTextIndexes to skip based on ShouldApply expression (scoped by [_RowId])
  SELECT @v_SQL = STRING_AGG(CAST('DELETE FROM #FullTextIndexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX)), CHAR(13) + CHAR(10))
    FROM #FullTextIndexes WITH (NOLOCK)
    WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
  EXEC(@v_SQL)

  -- A table with 2+ surviving variants cannot be honored: SQL Server allows ONE full-text index per table
  IF EXISTS (SELECT 1 FROM #FullTextIndexes WITH (NOLOCK) GROUP BY [Schema], [TableName] HAVING COUNT(*) > 1)
  BEGIN
    DECLARE @v_FTDupTable NVARCHAR(1010) =
      (SELECT TOP 1 [Schema] + '.' + [TableName] FROM #FullTextIndexes WITH (NOLOCK) GROUP BY [Schema], [TableName] HAVING COUNT(*) > 1 ORDER BY [Schema], [TableName]);
    DECLARE @v_FTDupMsg NVARCHAR(2000) = 'Multiple full-text index variants matched on this target for table ' + @v_FTDupTable +
      '. SQL Server allows one full-text index per table — ShouldApplyExpressions must be mutually exclusive.';
    THROW 51000, @v_FTDupMsg, 1;
  END
