-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- XML ingest twin of ParseTableJsonIntoTempTables.sql, selected below the OPENJSON compat cliff
-- (compatibility level < 130) or via Target:CompatEncoding=legacy. Reads an ambient @TableDefinitions XML
-- variable (declared by the caller). Each block shreds with .nodes()/.value() into a derived projection
-- that reproduces the exact column set the JSON script's OPENJSON WITH produced, so the surrounding
-- projection/gate logic is identical to the JSON twin and the 8 consumed temp tables come out identical.
-- Booleans arrive as 'true'/'false' text (see ModelXmlSerializer); a direct BIT cast of 'true' errors, so
-- each is CASEd. Each <Table> subtree is carried in [TableXml] for the nested CROSS APPLY .nodes().

  DECLARE @v_SQL NVARCHAR(MAX) = ''
  SET NOCOUNT ON
  RAISERROR('Parse Tables from Xml', 10, 100) WITH NOWAIT

  -- Accept @TableDefinitions whether it is XML-typed (standalone callers declare @TableDefinitions XML) or
  -- NVARCHAR(MAX) (when inlined via {{ParseJson}} into TableQuench, whose param is NVARCHAR(MAX) — .nodes()
  -- cannot bind to an nvarchar). CONVERT(XML, <xml>) is a no-op; CONVERT(XML, <nvarchar>) parses the text.
  DECLARE @v_TableXml XML = CONVERT(XML, @TableDefinitions)

  -- I5: missing/blank [Schema] is a programmer error after slice-1's SchemaDefaultResolver (see JSON twin).
  IF EXISTS (SELECT 1 FROM @v_TableXml.nodes('/Tables/Table') AS X(t)
                 WHERE NULLIF(RTRIM(ISNULL(t.value('(Schema/text())[1]', 'NVARCHAR(500)'), '')), '') IS NULL)
  BEGIN
    DECLARE @v_BadTable NVARCHAR(500) =
      (SELECT TOP 1 ISNULL(t.value('(Name/text())[1]', 'NVARCHAR(500)'), '<unnamed>') FROM @v_TableXml.nodes('/Tables/Table') AS X(t)
         WHERE NULLIF(RTRIM(ISNULL(t.value('(Schema/text())[1]', 'NVARCHAR(500)'), '')), '') IS NULL);
    DECLARE @v_Msg NVARCHAR(2000) = 'Table XML is missing Schema for table ''' + @v_BadTable + '''. ' +
      'Schema must be populated before reaching ParseTableXmlIntoTempTables — this is a programmer error. ' +
      'In production the SchemaDefaultResolver fills Schema with the platform default or the {{SchemaName}} token; ' +
      'a blank value here means a caller bypassed Template.Load or substituted the token away.';
    RAISERROR('%s', 16, 1, @v_Msg);
  END

  IF OBJECT_ID('tempdb..#TableDefinitions') IS NOT NULL DROP TABLE #TableDefinitions
  -- [_RowId] gives each parsed row a unique identifier for the per-row ShouldApply DELETE (see JSON twin).
  -- [TableXml] carries the whole <Table> element so the nested blocks below re-navigate with .nodes().
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         [Schema] = SchemaSmith.fn_SafeBracketWrap(t.value('(Schema/text())[1]', 'NVARCHAR(500)')), [Name] = SchemaSmith.fn_SafeBracketWrap(t.value('(Name/text())[1]', 'NVARCHAR(500)')), [CompressionType] = ISNULL(NULLIF(RTRIM(t.value('(CompressionType/text())[1]', 'NVARCHAR(100)')), ''), 'NONE'),
         [XmlCompression] = ISNULL(t.value('(XmlCompression/text())[1]', 'BIT'), 0),
         [IsTemporal] = CONVERT(BIT, CASE LOWER(t.value('(IsTemporal/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), [UpdateFillFactor] = ISNULL(CONVERT(BIT, CASE LOWER(t.value('(UpdateFillFactor/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), 0),
         -- History table identity/retention -- see JSON twin (schema/name left NULL when absent, retention
         -- normalized to a canonical plural-unit form so it compares like-for-like with the live state).
         [HistoryTableSchema] = SchemaSmith.fn_SafeBracketWrap(t.value('(HistoryTableSchema/text())[1]', 'NVARCHAR(500)')),
         [HistoryTableName] = SchemaSmith.fn_SafeBracketWrap(t.value('(HistoryTableName/text())[1]', 'NVARCHAR(500)')),
         [HistoryRetentionPeriod] = SchemaSmith.fn_NormalizeTemporalRetentionPeriod(t.value('(HistoryRetentionPeriod/text())[1]', 'NVARCHAR(50)')),
         -- Filegroup placement (#filegroups) -- see JSON twin for the left-NULL-when-absent rationale.
         [FileGroup] = SchemaSmith.fn_SafeBracketWrap(t.value('(FileGroup/text())[1]', 'NVARCHAR(500)')),
         -- Partition placement (#partitioning) -- see JSON twin.
         [PartitionScheme] = SchemaSmith.fn_SafeBracketWrap(t.value('(PartitionScheme/text())[1]', 'NVARCHAR(500)')),
         [PartitionColumn] = SchemaSmith.fn_SafeBracketWrap(t.value('(PartitionColumn/text())[1]', 'NVARCHAR(500)')),
         [FileStreamFileGroup] = SchemaSmith.fn_SafeBracketWrap(t.value('(FileStreamFileGroup/text())[1]', 'NVARCHAR(500)')),
         [TextImageFileGroup] = SchemaSmith.fn_SafeBracketWrap(t.value('(TextImageFileGroup/text())[1]', 'NVARCHAR(500)')),
         [CdcFilegroup] = SchemaSmith.fn_SafeBracketWrap(t.value('(CdcFilegroup/text())[1]', 'NVARCHAR(500)')),
         [CdcSupportsNetChanges] = CONVERT(BIT, CASE LOWER(t.value('(CdcSupportsNetChanges/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [CdcIndexName] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(CdcIndexName/text())[1]', 'NVARCHAR(500)')), '')),
         [TableXml] = t.query('.'),
         [ShouldApplyExpression] = t.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'), [VariantName] = t.value('(VariantName/text())[1]', 'NVARCHAR(128)'), [GraphType] = CASE UPPER(RTRIM(ISNULL(t.value('(GraphType/text())[1]', 'NVARCHAR(10)'), 'None')) COLLATE Latin1_General_BIN2) WHEN 'NODE' THEN 'Node' WHEN 'EDGE' THEN 'Edge' WHEN 'NONE' THEN 'None' ELSE RTRIM(ISNULL(t.value('(GraphType/text())[1]', 'NVARCHAR(10)'), 'None')) END, [Ledger] = CASE UPPER(RTRIM(ISNULL(t.value('(Ledger/text())[1]', 'NVARCHAR(12)'), 'Off')) COLLATE Latin1_General_BIN2) WHEN 'OFF' THEN 'Off' WHEN 'APPENDONLY' THEN 'AppendOnly' WHEN 'UPDATABLE' THEN 'Updatable' ELSE RTRIM(ISNULL(t.value('(Ledger/text())[1]', 'NVARCHAR(12)'), 'Off')) END, [MemoryOptimized] = ISNULL(CONVERT(BIT, CASE LOWER(t.value('(MemoryOptimized/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), 0), [Durability] = RTRIM(ISNULL(NULLIF(t.value('(Durability/text())[1]', 'NVARCHAR(20)'), ''), 'SCHEMA_AND_DATA')), [EnableCDC] = CONVERT(BIT, CASE LOWER(t.value('(EnableCDC/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), [EnableChangeTracking] = CONVERT(BIT, CASE LOWER(t.value('(EnableChangeTracking/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), [TrackColumnsUpdated] = ISNULL(CONVERT(BIT, CASE LOWER(t.value('(TrackColumnsUpdated/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), 0), [OldName] = SchemaSmith.fn_SafeBracketWrap(t.value('(OldName/text())[1]', 'NVARCHAR(500)')),
         [DropColumnsRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropColumnsRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [DropForeignKeysRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropForeignKeysRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [DropCheckConstraintsRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropCheckConstraintsRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [DropExcludeConstraintsRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropExcludeConstraintsRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [DropStatisticsRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropStatisticsRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [DropIndexesRemovedFromProduct] = CONVERT(BIT, CASE LOWER(t.value('(DropIndexesRemovedFromProduct/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         -- RebuildPolicy -- see the JSON twin for why the SENTINEL (did this table declare a policy AT ALL?)
         -- matters and why a per-field COALESCE against the passed-in tier is wrong. The presence test is
         -- "any child of <RebuildPolicy> carries a text node" rather than "the <RebuildPolicy> element
         -- exists": an undeclared policy serializes as a JSON null, which DeserializeXNode renders as an
         -- EMPTY <RebuildPolicy/> element, so element existence alone would read a null policy as declared.
         [RebuildPolicyMode] = t.value('(RebuildPolicy/Mode/text())[1]', 'NVARCHAR(20)'),
         [RebuildPolicyThreshold] = t.value('(RebuildPolicy/Threshold/text())[1]', 'INT'),
         [RebuildPolicyOnOrderMismatch] = CONVERT(BIT, CASE LOWER(t.value('(RebuildPolicy/OnOrderMismatch/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
         [RebuildPolicySpecified] = CONVERT(BIT, t.exist('RebuildPolicy/*/text()')),
         [PreventDrop] = ISNULL(CONVERT(BIT, CASE LOWER(t.value('(PreventDrop/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END), 0),
         [OnlineApply] = CONVERT(VARCHAR(10), NULLIF(LTRIM(RTRIM(t.value('(OnlineApply/text())[1]', 'NVARCHAR(20)'))), '')),
         -- Omitted stays NULL (leave the database's description alone), '' stays '' (remove it): an empty element has
         -- no text node, so its presence is what says '', not its text. An MS_Description
         -- left inside Extensions.ExtendedProperties, where extraction used to put it, still counts.
         [Description] = CASE WHEN t.exist('Description') = 1 THEN ISNULL(t.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') WHEN t.exist('Extensions/ExtendedProperties/p[@n="MS_Description"]') = 1 THEN ISNULL(t.value('(Extensions/ExtendedProperties/p[@n="MS_Description"]/text())[1]', 'NVARCHAR(MAX)'), '') END,
         [LedgerViewSchema] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/Schema/text())[1]', 'NVARCHAR(500)')), '')),
         [LedgerViewName] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/Name/text())[1]', 'NVARCHAR(500)')), '')),
         [LedgerTransactionIdColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/TransactionIdColumn/text())[1]', 'NVARCHAR(500)')), '')),
         [LedgerSequenceNumberColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/SequenceNumberColumn/text())[1]', 'NVARCHAR(500)')), '')),
         [LedgerOperationTypeColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/OperationTypeColumn/text())[1]', 'NVARCHAR(500)')), '')),
         [LedgerOperationTypeDescColumn] = SchemaSmith.fn_SafeBracketWrap(NULLIF(RTRIM(t.value('(LedgerView/OperationTypeDescColumn/text())[1]', 'NVARCHAR(500)')), ''))
    INTO #TableDefinitions
    FROM @v_TableXml.nodes('/Tables/Table') AS X(t);

  -- Upper-cased in an UPDATE, after the column has the database's collation: SQL Server before 2016 refuses a COLLATE
  -- around an expression that has another (Msg 445), which a fold in the SELECT ... INTO above would need.
  UPDATE #TableDefinitions
     SET [Durability] = UPPER([Durability] COLLATE Latin1_General_BIN2), [OnlineApply] = UPPER([OnlineApply] COLLATE Latin1_General_BIN2)

  -- Identify Tables to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #TableDefinitions WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #TableDefinitions WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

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

  -- The masks the server has, for the columns that do not say. Filled, with what a table leaves out about versioning, here.
  IF OBJECT_ID('tempdb..#LiveMasks') IS NOT NULL DROP TABLE #LiveMasks
  CREATE TABLE #LiveMasks ([Schema] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [ColumnName] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL,
                           -- The column the package declares it as: its new name where a rename is still to come.
                           [DeclaredAs] NVARCHAR(260) COLLATE DATABASE_DEFAULT NULL, [LiveId] INT NOT NULL, [MaskFunction] NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL, [Undeclared] BIT NOT NULL)
  EXEC SchemaSmith.KeepUndeclaredProtections @Step = 'tables'
  UPDATE #TableDefinitions SET [IsTemporal] = 0 WHERE [IsTemporal] IS NULL

  IF EXISTS (SELECT 1 FROM #LiveMasks)
  BEGIN
    CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
    INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
      SELECT x.[Schema], x.[TableName], x.[OldName], x.[Name], 1, CASE WHEN COLUMNPROPERTY(x.[LiveId], x.[Name], 'ColumnId') IS NULL THEN 0 ELSE 1 END
        FROM (SELECT DISTINCT l.[Schema], l.[TableName], l.[LiveId], [OldName] = SchemaSmith.fn_StripBracketWrapping(col.value('(OldName/text())[1]', 'NVARCHAR(500)')),
                     [Name] = SchemaSmith.fn_StripBracketWrapping(col.value('(Name/text())[1]', 'NVARCHAR(500)'))
                FROM #LiveMasks l
                JOIN #TableDefinitions t ON t.[Schema] = l.[Schema] AND t.[Name] = l.[TableName]
                CROSS APPLY t.[TableXml].nodes('/Table/Columns') AS Y(col)
                WHERE col.exist('OldName/text()') = 1) x
        WHERE COLUMNPROPERTY(x.[LiveId], x.[OldName], 'ColumnId') IS NOT NULL
    IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
    UPDATE m SET [DeclaredAs] = r.[Name]
      FROM #LiveMasks m
      JOIN #RenamePlan r ON r.[Schema] = m.[Schema] AND r.[TableName] = m.[TableName] AND r.[OldName] = m.[ColumnName]
    DROP TABLE #RenamePlan
    UPDATE m
      SET [Undeclared] = 1
      FROM #LiveMasks m
      JOIN #TableDefinitions t ON t.[Schema] = m.[Schema] AND t.[Name] = m.[TableName]
      CROSS APPLY t.[TableXml].nodes('/Table/Columns') AS Y(col)
      WHERE col.exist('DataMaskFunction') = 0
        AND m.[DeclaredAs] = SchemaSmith.fn_StripBracketWrapping(col.value('(Name/text())[1]', 'NVARCHAR(500)'))
  END

  IF OBJECT_ID('tempdb..#Tables') IS NOT NULL DROP TABLE #Tables
  SELECT [Schema], [Name], [CompressionType], [XmlCompression], [IsTemporal], [PeriodStart] = CAST(NULL AS NVARCHAR(200)), [PeriodStartType] = CAST(NULL AS NVARCHAR(100)), [PeriodStartHidden] = CAST(NULL AS BIT), [PeriodEnd] = CAST(NULL AS NVARCHAR(200)), [PeriodEndType] = CAST(NULL AS NVARCHAR(100)), [PeriodEndHidden] = CAST(NULL AS BIT), [HistoryTableSchema], [HistoryTableName], [HistoryRetentionPeriod], [FileGroup], [PartitionScheme], [PartitionColumn], [FileStreamFileGroup], [TextImageFileGroup], [UpdateFillFactor], [EnableCDC], [CdcFilegroup], [CdcSupportsNetChanges], [CdcIndexName], [EnableChangeTracking], [TrackColumnsUpdated], [GraphType], [Ledger], [MemoryOptimized], [Durability], [OldName], [VariantName],
         CONVERT(BIT, CASE WHEN OBJECT_ID([Schema] + '.' + [Name], 'U') IS NULL AND OBJECT_ID([Schema] + '.' + [OldName], 'U') IS NULL THEN 1 ELSE 0 END) AS NewTable,
         [DropColumnsRemovedFromProduct], [DropForeignKeysRemovedFromProduct], [DropCheckConstraintsRemovedFromProduct], [DropExcludeConstraintsRemovedFromProduct], [DropStatisticsRemovedFromProduct], [DropIndexesRemovedFromProduct],
         [RebuildPolicyMode], [RebuildPolicyThreshold], [RebuildPolicyOnOrderMismatch], [RebuildPolicySpecified],
         ISNULL([PreventDrop], 0) AS [PreventDrop], [OnlineApply], [Description], [LedgerViewSchema], [LedgerViewName], [LedgerTransactionIdColumn], [LedgerSequenceNumberColumn], [LedgerOperationTypeColumn], [LedgerOperationTypeDescColumn]
    INTO #Tables
    FROM #TableDefinitions WITH (NOLOCK);

  RAISERROR('Parse Columns from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#Columns') IS NOT NULL DROP TABLE #Columns
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [ColumnName] = SchemaSmith.fn_SafeBracketWrap(c.[ColumnName]),
         -- Canonicalize DATETIME2/TIME/DATETIMEOFFSET to explicit (7) — see JSON twin for the rationale.
         [DataType] = CASE UPPER(LTRIM(RTRIM(SchemaSmith.fn_NormalizeDataType(c.[DataType]))) COLLATE Latin1_General_BIN2)
                            WHEN 'DATETIME2' THEN 'DATETIME2(7)'
                            WHEN 'TIME' THEN 'TIME(7)'
                            WHEN 'DATETIMEOFFSET' THEN 'DATETIMEOFFSET(7)'
                            ELSE SchemaSmith.fn_NormalizeDataType(c.[DataType]) END,
         [Nullable] = ISNULL(c.[Nullable], 0),
         -- The value AS DECLARED, NULL when the package omitted it. A computed column's nullability is the
         -- engine's to derive unless the author states one, and only an explicit value may narrow it.
         [NullableDeclared] = c.[Nullable],
         c.[Default], c.[CheckExpression], c.[ComputedExpression], [Persisted] = ISNULL(c.[Persisted], 0),
         [Sparse] = ISNULL(c.[Sparse], 0), [FileStream] = ISNULL(c.[FileStream], 0), [IsColumnSet] = ISNULL(c.[IsColumnSet], 0), [BackfillExistingRows] = ISNULL(c.[BackfillExistingRows], 0), [AnsiPadding] = c.[AnsiPadding],
         -- See the JSON twin for PaddingApplies.
         [PaddingApplies] = CONVERT(BIT, CASE WHEN RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND ISNULL(c.[IsColumnSet], 0) = 0 AND ISNULL(c.[FileStream], 0) = 0 AND ISNULL(c.[EncryptionType], 'NONE') = 'NONE' AND ISNULL(t.[Ledger], 'Off') = 'Off'
                                               AND EXISTS (SELECT 1 FROM sys.types ty
                                                            WHERE ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT(SchemaSmith.fn_NormalizeDataType(c.[DataType]), CHARINDEX('(', SchemaSmith.fn_NormalizeDataType(c.[DataType]) + '(', CASE WHEN CHARINDEX(']', SchemaSmith.fn_NormalizeDataType(c.[DataType])) = 0 THEN 1 ELSE LEN(SchemaSmith.fn_NormalizeDataType(c.[DataType])) - CHARINDEX(']', REVERSE(SchemaSmith.fn_NormalizeDataType(c.[DataType]))) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT(SchemaSmith.fn_NormalizeDataType(c.[DataType]), CHARINDEX('(', SchemaSmith.fn_NormalizeDataType(c.[DataType]) + '(', CASE WHEN CHARINDEX(']', SchemaSmith.fn_NormalizeDataType(c.[DataType])) = 0 THEN 1 ELSE LEN(SchemaSmith.fn_NormalizeDataType(c.[DataType])) - CHARINDEX(']', REVERSE(SchemaSmith.fn_NormalizeDataType(c.[DataType]))) + 1 END) - 1)) COLLATE Latin1_General_BIN2)))
                                                              AND TYPE_NAME(ty.system_type_id) IN ('char', 'varchar', 'binary', 'varbinary'))
                                              THEN 1 ELSE 0 END),
         -- See the JSON twin: an alias type carries its own collation, so its column never names one.
         [Collation] = CASE WHEN EXISTS (SELECT 1 FROM sys.types ty WHERE ty.is_user_defined = 1 AND ty.is_table_type = 0 AND ty.is_assembly_type = 0 AND ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT(c.[DataType], CHARINDEX('(', c.[DataType] + '(', CASE WHEN CHARINDEX(']', c.[DataType]) = 0 THEN 1 ELSE LEN(c.[DataType]) - CHARINDEX(']', REVERSE(c.[DataType])) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT(c.[DataType], CHARINDEX('(', c.[DataType] + '(', CASE WHEN CHARINDEX(']', c.[DataType]) = 0 THEN 1 ELSE LEN(c.[DataType]) - CHARINDEX(']', REVERSE(c.[DataType])) + 1 END) - 1)) COLLATE Latin1_General_BIN2)))) THEN 'IGNORE' ELSE RTRIM(ISNULL(c.[Collation], '')) END, [DataMaskFunction] = RTRIM(ISNULL(c.[DataMaskFunction], '')),
         [EncryptionType] = ISNULL(c.[EncryptionType], 'NONE'), [EncryptionKey] = RTRIM(ISNULL(c.[EncryptionKey], '')), [EncryptionAlgorithm] = RTRIM(ISNULL(c.[EncryptionAlgorithm], '')),
         [GeneratedAlways] = CAST(NULLIF(RTRIM(c.[GeneratedAlways]), '') AS NVARCHAR(20)), [Hidden] = c.[Hidden],
         [OldName] = SchemaSmith.fn_SafeBracketWrap(c.[OldName]),
         CONVERT(BIT, CASE WHEN (RTRIM(ISNULL([ComputedExpression], '')) <> '' OR NOT EXISTS (SELECT * FROM #Tables x WHERE x.[Name] = t.[Name] AND x.[Schema] = t.[Schema] AND x.NewTable = 1))
                            AND COLUMNPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name], 'U'), SchemaSmith.fn_StripBracketWrapping([ColumnName]), 'ColumnId') IS NULL
                            AND COLUMNPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[OldName], 'U'), SchemaSmith.fn_StripBracketWrapping([ColumnName]), 'ColumnId') IS NULL
                            AND COLUMNPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name], 'U'), SchemaSmith.fn_StripBracketWrapping(c.[OldName]), 'ColumnId') IS NULL
                           THEN 1 ELSE 0 END) AS NewColumn,
         SchemaSmith.fn_SafeBracketWrap(c.[ColumnName]) + ' ' +
         CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) <> '' THEN 'AS (' + ComputedExpression + ')' + CASE WHEN ISNULL(c.[Persisted], 0) = 1 THEN ' PERSISTED' ELSE '' END
                                                                                                     -- A computed column is created NOT NULL only when the package says so. Defaulting an omitted Nullable to
                                                                                                     -- NOT NULL here dropped an existing nullable column and failed to put it back when a row's expression
                                                                                                     -- evaluated to NULL -- the deploy aborted with the column gone.
                                                                                                     + CASE WHEN ISNULL(c.[Persisted], 0) = 1 AND c.[Nullable] = 0 THEN ' NOT NULL' ELSE '' END
              -- See the JSON twin (ParseTableJsonIntoTempTables.sql) for why a column set gets its own
              -- branch instead of the COLLATE/SPARSE/MASKED/ENCRYPTED/NULL/DEFAULT chain below.
              WHEN ISNULL([IsColumnSet], 0) = 1 THEN SchemaSmith.fn_NormalizeDataType(c.[DataType]) + ' COLUMN_SET FOR ALL_SPARSE_COLUMNS'
              -- SQL Server takes a mask before IDENTITY or ROWGUIDCOL and refuses it after.
              ELSE CASE WHEN RTRIM(ISNULL([DataMaskFunction], '')) <> '' AND SchemaSmith.fn_ServerMajorVersion() >= 13
                        THEN ISNULL(STUFF(SchemaSmith.fn_NormalizeDataType(c.[DataType]), COALESCE(NULLIF(CHARINDEX(' IDENTITY', SchemaSmith.fn_NormalizeDataType(c.[DataType])), 0), NULLIF(CHARINDEX(' ROWGUIDCOL', SchemaSmith.fn_NormalizeDataType(c.[DataType])), 0)), 0, ' MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''')'), SchemaSmith.fn_NormalizeDataType(c.[DataType]))
                        ELSE SchemaSmith.fn_NormalizeDataType(c.[DataType]) END +
                   CASE WHEN ISNULL([FileStream], 0) = 1 THEN ' FILESTREAM' ELSE '' END +
                   CASE WHEN RTRIM(ISNULL([Collation], '')) NOT IN ('IGNORE', '') AND NOT EXISTS (SELECT 1 FROM sys.types ty WHERE ty.is_user_defined = 1 AND ty.is_table_type = 0 AND ty.is_assembly_type = 0 AND ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT(c.[DataType], CHARINDEX('(', c.[DataType] + '(', CASE WHEN CHARINDEX(']', c.[DataType]) = 0 THEN 1 ELSE LEN(c.[DataType]) - CHARINDEX(']', REVERSE(c.[DataType])) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT(c.[DataType], CHARINDEX('(', c.[DataType] + '(', CASE WHEN CHARINDEX(']', c.[DataType]) = 0 THEN 1 ELSE LEN(c.[DataType]) - CHARINDEX(']', REVERSE(c.[DataType])) + 1 END) - 1)) COLLATE Latin1_General_BIN2)))) THEN ' COLLATE ' + [Collation] ELSE '' END +
                   CASE WHEN ISNULL([Sparse], 0) = 1 THEN ' SPARSE' ELSE '' END +
                   -- MASKED WITH / ENCRYPTED WITH are 2016 (major 13). The column DDL is assembled here at parse
                   -- time, so this is the one place the create-path emit is suppressed below the floor;
                   -- DegradeUnsupportedFeatures reports the downgrade and neutralizes the source columns for the
                   -- ALTER/detection passes. Kept gate-consistent with that proc's < 13 check.
                   CASE WHEN RTRIM(ISNULL([DataMaskFunction], '')) <> '' AND SchemaSmith.fn_ServerMajorVersion() >= 13 AND COALESCE(NULLIF(CHARINDEX(' IDENTITY', SchemaSmith.fn_NormalizeDataType(c.[DataType])), 0), NULLIF(CHARINDEX(' ROWGUIDCOL', SchemaSmith.fn_NormalizeDataType(c.[DataType])), 0)) IS NULL THEN ' MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''')' ELSE '' END +
                   CASE WHEN RTRIM(ISNULL([EncryptionType], 'NONE')) <> 'NONE' AND SchemaSmith.fn_ServerMajorVersion() >= 13
                        THEN ' ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = ' + [EncryptionKey] + ', ENCRYPTION_TYPE = ' + [EncryptionType] + ', ALGORITHM = N''' + REPLACE([EncryptionAlgorithm], '''', '''''') + ''')'
                        ELSE '' END +
                   -- A ledger table's generated column (2022): the role, and HIDDEN when declared. Only ever in a CREATE TABLE.
                   ISNULL(CASE UPPER(c.[GeneratedAlways] COLLATE Latin1_General_BIN2) WHEN 'TRANSACTIONIDSTART' THEN ' GENERATED ALWAYS AS TRANSACTION_ID START'
                                                  WHEN 'TRANSACTIONIDEND' THEN ' GENERATED ALWAYS AS TRANSACTION_ID END'
                                                  WHEN 'SEQUENCENUMBERSTART' THEN ' GENERATED ALWAYS AS SEQUENCE_NUMBER START'
                                                  WHEN 'SEQUENCENUMBEREND' THEN ' GENERATED ALWAYS AS SEQUENCE_NUMBER END' END +
                          CASE WHEN ISNULL(c.[Hidden], 0) = 1 THEN ' HIDDEN' ELSE '' END, '') +
                   CASE WHEN ISNULL(Nullable, 0) = 1 THEN ' NULL' ELSE ' NOT NULL' END +
                   CASE WHEN RTRIM(ISNULL([Default], '')) <> '' THEN ' DEFAULT ' + [Default] ELSE '' END
              END AS [ColumnScript],
         c.[ShouldApplyExpression], c.[VariantName], c.[Description]
    INTO #Columns
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Columns') AS Y(col)
    CROSS APPLY (SELECT
      [ColumnName] = col.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [DataType] = col.value('(DataType/text())[1]', 'NVARCHAR(MAX)'),
      [GeneratedAlways] = col.value('(GeneratedAlways/text())[1]', 'NVARCHAR(20)'),
      [Hidden] = CONVERT(BIT, CASE LOWER(col.value('(Hidden/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Nullable] = CONVERT(BIT, CASE LOWER(col.value('(Nullable/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Default] = col.value('(Default/text())[1]', 'NVARCHAR(MAX)'),
      [CheckExpression] = col.value('(CheckExpression/text())[1]', 'NVARCHAR(MAX)'),
      [ComputedExpression] = col.value('(ComputedExpression/text())[1]', 'NVARCHAR(MAX)'),
      [Persisted] = CONVERT(BIT, CASE LOWER(col.value('(Persisted/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Sparse] = CONVERT(BIT, CASE LOWER(col.value('(Sparse/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [FileStream] = CONVERT(BIT, CASE LOWER(col.value('(FileStream/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [IsColumnSet] = CONVERT(BIT, CASE LOWER(col.value('(IsColumnSet/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [BackfillExistingRows] = CONVERT(BIT, CASE LOWER(col.value('(BackfillExistingRows/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [AnsiPadding] = CONVERT(BIT, CASE LOWER(col.value('(AnsiPadding/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Collation] = col.value('(Collation/text())[1]', 'NVARCHAR(500)'),
      -- See the JSON twin: left out, the column keeps the live mask.
      [DataMaskFunction] = CASE WHEN col.exist('DataMaskFunction') = 1 OR col.value('(ComputedExpression/text())[1]', 'NVARCHAR(MAX)') IS NOT NULL
                                     OR ISNULL(UPPER(col.value('(EncryptionType/text())[1]', 'NVARCHAR(100)')), 'NONE') <> 'NONE'
                                THEN col.value('(DataMaskFunction/text())[1]', 'NVARCHAR(500)')
                                ELSE (SELECT TOP 1 m.[MaskFunction] FROM #LiveMasks m
                                       WHERE m.[Schema] = t.[Schema] AND m.[TableName] = t.[Name]
                                         AND m.[DeclaredAs] = SchemaSmith.fn_StripBracketWrapping(col.value('(Name/text())[1]', 'NVARCHAR(500)'))) END,
      [EncryptionType] = col.value('(EncryptionType/text())[1]', 'NVARCHAR(100)'),
      [EncryptionKey] = col.value('(EncryptionKey/text())[1]', 'NVARCHAR(500)'),
      [EncryptionAlgorithm] = col.value('(EncryptionAlgorithm/text())[1]', 'NVARCHAR(500)'),
      [ShouldApplyExpression] = col.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = col.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [OldName] = col.value('(OldName/text())[1]', 'NVARCHAR(500)'),
      [Description] = CASE WHEN col.exist('Description') = 1 THEN ISNULL(col.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') WHEN col.exist('Extensions/ExtendedProperties/p[@n="MS_Description"]') = 1 THEN ISNULL(col.value('(Extensions/ExtendedProperties/p[@n="MS_Description"]/text())[1]', 'NVARCHAR(MAX)'), '') END
      ) c;

  UPDATE #Columns SET [EncryptionType] = UPPER([EncryptionType] COLLATE Latin1_General_BIN2) WHERE [EncryptionType] <> 'NONE'

  -- Identify Columns to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #Columns WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #Columns WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  IF EXISTS (SELECT 1 FROM #LiveMasks) EXEC SchemaSmith.KeepUndeclaredProtections @Step = 'columns'

  -- The declared period columns go onto their table row and off #Columns, so no ordinary column pass sees them.
  IF EXISTS (SELECT 1 FROM #Columns WITH (NOLOCK) WHERE UPPER([GeneratedAlways] COLLATE Latin1_General_BIN2) IN ('ROWSTART', 'ROWEND')) EXEC SchemaSmith.LiftPeriodColumns
  -- A ledger table's declared generated columns, by role (sys.columns.generated_always_type 7-10). Filled by
  -- LiftLedgerColumns; on an existing table they are off #Columns and converge in LedgerQuench.
  IF OBJECT_ID('tempdb..#LedgerColumns') IS NOT NULL DROP TABLE #LedgerColumns
  CREATE TABLE #LedgerColumns ([Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
                               [RoleType] TINYINT NOT NULL, [ColumnName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL, [Hidden] BIT NOT NULL)
  IF EXISTS (SELECT 1 FROM #Columns WITH (NOLOCK) WHERE UPPER([GeneratedAlways] COLLATE Latin1_General_BIN2) IN ('TRANSACTIONIDSTART', 'TRANSACTIONIDEND', 'SEQUENCENUMBERSTART', 'SEQUENCENUMBEREND')) EXEC SchemaSmith.LiftLedgerColumns

  -- Don't try to apply tables without columns, except an edge table, which needs none of its own
  DELETE FROM #Tables
    WHERE NOT EXISTS (SELECT * FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = #Tables.[Schema] AND c.[TableName] = #Tables.[Name])
      AND ISNULL(#Tables.[GraphType], '') <> 'Edge'
  DELETE FROM #TableDefinitions
    WHERE NOT EXISTS (SELECT * FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = #TableDefinitions.[Schema] AND c.[TableName] = #TableDefinitions.[Name])
      AND ISNULL(#TableDefinitions.[GraphType], '') <> 'Edge'

  RAISERROR('Parse Indexes from Xml', 10, 100) WITH NOWAIT
  -- Graph key parts (#graph): an index over $from_id / $to_id is four hidden columns in the catalog; the staging
  -- table maps them back to the two names a package can write, and marks the graph_id column no package can.
  IF OBJECT_ID('tempdb..#GraphKeyParts') IS NOT NULL DROP TABLE #GraphKeyParts
  CREATE TABLE #GraphKeyParts ([object_id] INT NOT NULL, [column_id] INT NOT NULL, [graph_type] INT NOT NULL, [PseudoName] NVARCHAR(10) COLLATE DATABASE_DEFAULT NULL)
  EXEC SchemaSmith.StageGraphKeyParts

  IF OBJECT_ID('tempdb..#Indexes') IS NOT NULL DROP TABLE #Indexes
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [IndexName] = SchemaSmith.fn_SafeBracketWrap(i.[IndexName]), [CompressionType] = CASE WHEN ISNULL(i.[ColumnStore], 0) = 1 AND ISNULL(NULLIF(RTRIM(i.[CompressionType]), ''), 'NONE') = 'NONE' THEN 'COLUMNSTORE' ELSE ISNULL(NULLIF(RTRIM(i.[CompressionType]), ''), 'NONE') END, [XmlCompression] = ISNULL(i.[XmlCompression], 0), [PrimaryKey] = ISNULL(i.[PrimaryKey], 0),
         [Unique] = COALESCE(NULLIF(i.[Unique], 0), NULLIF(i.[PrimaryKey], 0), i.[UniqueConstraint], 0),
         [UniqueConstraint] = ISNULL(i.[UniqueConstraint], 0), [Clustered] = ISNULL(i.[Clustered], 0), [ColumnStore] = ISNULL(i.[ColumnStore], 0), [FillFactor] = ISNULL(NULLIF(i.[FillFactor], 0), 100),
         i.[FilterExpression], [FileGroup] = SchemaSmith.fn_SafeBracketWrap(i.[FileGroup]),
         [PartitionScheme] = SchemaSmith.fn_SafeBracketWrap(i.[PartitionScheme]), [PartitionColumn] = SchemaSmith.fn_SafeBracketWrap(i.[PartitionColumn]), [BucketCount] = i.[BucketCount], [UpdateFillFactor] = CONVERT(BIT, CASE WHEN @UpdateFillFactor = 1 OR t.[UpdateFillFactor] = 1 OR i.[UpdateFillFactor] = 1 THEN 1 ELSE 0 END),
         [IndexColumns] = STUFF((SELECT ',' + CASE WHEN UPPER(RTRIM([value]) COLLATE Latin1_General_BIN2) LIKE '% DESC'
                                                   THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM([value]), 1, LEN(RTRIM([value])) - 5)) + ' DESC'
                                                   WHEN UPPER(RTRIM([value]) COLLATE Latin1_General_BIN2) LIKE '% ASC'
                                                   THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM([value]), 1, LEN(RTRIM([value])) - 4))
                                                   ELSE SchemaSmith.fn_SafeBracketWrap([value])
                                                   END
                             FROM SchemaSmith.fn_SplitList(i.[IndexColumns], ',')
                             WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''
                             ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [IncludeColumns] = STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap([value])
                               FROM SchemaSmith.fn_SplitList(i.[IncludeColumns], ',')
                               WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''
                               ORDER BY SchemaSmith.fn_SafeBracketWrap([value]) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [IgnoreDuplicateKey] = ISNULL(i.[IgnoreDuplicateKey], 0), [PadIndex] = ISNULL(i.[PadIndex], 0), [Disabled] = ISNULL(i.[Disabled], 0),
         [Order] = STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap([value])
                            FROM SchemaSmith.fn_SplitList(i.[Order], ',')
                            WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> ''
                            ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         i.[ShouldApplyExpression], i.[VariantName], i.[Description]
    INTO #Indexes
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Indexes') AS Y(idx)
    CROSS APPLY (SELECT
      [IndexName] = idx.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [CompressionType] = idx.value('(CompressionType/text())[1]', 'NVARCHAR(100)'),
      [XmlCompression] = idx.value('(XmlCompression/text())[1]', 'BIT'),
      [PrimaryKey] = CONVERT(BIT, CASE LOWER(idx.value('(PrimaryKey/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Unique] = CONVERT(BIT, CASE LOWER(idx.value('(Unique/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [UniqueConstraint] = CONVERT(BIT, CASE LOWER(idx.value('(UniqueConstraint/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Clustered] = CONVERT(BIT, CASE LOWER(idx.value('(Clustered/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [ColumnStore] = CONVERT(BIT, CASE LOWER(idx.value('(ColumnStore/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [IgnoreDuplicateKey] = CONVERT(BIT, CASE LOWER(idx.value('(IgnoreDuplicateKey/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [PadIndex] = CONVERT(BIT, CASE LOWER(idx.value('(PadIndex/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Disabled] = CONVERT(BIT, CASE LOWER(idx.value('(Disabled/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Order] = idx.value('(Order/text())[1]', 'NVARCHAR(MAX)'),
      [FillFactor] = idx.value('(FillFactor/text())[1]', 'TINYINT'),
      [FilterExpression] = idx.value('(FilterExpression/text())[1]', 'NVARCHAR(MAX)'),
      [IndexColumns] = idx.value('(IndexColumns/text())[1]', 'NVARCHAR(MAX)'),
      [IncludeColumns] = idx.value('(IncludeColumns/text())[1]', 'NVARCHAR(MAX)'),
      [FileGroup] = idx.value('(FileGroup/text())[1]', 'NVARCHAR(500)'),
      [PartitionScheme] = idx.value('(PartitionScheme/text())[1]', 'NVARCHAR(500)'),
      [PartitionColumn] = idx.value('(PartitionColumn/text())[1]', 'NVARCHAR(500)'),
      [BucketCount] = idx.value('(BucketCount/text())[1]', 'INT'),
      [UpdateFillFactor] = CONVERT(BIT, CASE LOWER(idx.value('(UpdateFillFactor/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [ShouldApplyExpression] = idx.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = idx.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [Description] = CASE WHEN idx.exist('Description') = 1 THEN ISNULL(idx.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') WHEN idx.exist('Extensions/ExtendedProperties/p[@n="MS_Description"]') = 1 THEN ISNULL(idx.value('(Extensions/ExtendedProperties/p[@n="MS_Description"]/text())[1]', 'NVARCHAR(MAX)'), '') END
      ) i;

  -- A nonclustered columnstore index has no key: its columns are included columns, which is how they are read back. Declared
  -- in IndexColumns instead, they are moved there, so the index is created and compares equal to its extraction.
  UPDATE #Indexes
     SET [IncludeColumns] = STUFF((SELECT ',' + [value]
                                     FROM SchemaSmith.fn_SplitList([IndexColumns], ',')
                                     ORDER BY [value] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [IndexColumns] = NULL
   WHERE [ColumnStore] = 1 AND [Clustered] = 0 AND RTRIM(ISNULL([IncludeColumns], '')) = '' AND RTRIM(ISNULL([IndexColumns], '')) <> ''

  -- Identify Indexes to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #Indexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #Indexes WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse XML Indexes from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#XmlIndexes') IS NOT NULL DROP TABLE #XmlIndexes
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [IndexName] = SchemaSmith.fn_SafeBracketWrap(i.[IndexName]), i.[IsPrimary],
         [Column] = SchemaSmith.fn_SafeBracketWrap(i.[Column]), [PrimaryIndex] = SchemaSmith.fn_SafeBracketWrap(i.[PrimaryIndex]),
         [SecondaryIndexType] = i.[SecondaryIndexType], [XmlCompression] = ISNULL(i.[XmlCompression], 0), i.[ShouldApplyExpression], i.[VariantName],
         i.[Description], i.[Selective], i.[ForPath], [KindPrefix] = CAST(NULL AS NVARCHAR(20)), [KindSuffix] = CAST(NULL AS NVARCHAR(MAX))
    INTO #XmlIndexes
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/XmlIndexes') AS Y(xi)
    CROSS APPLY (SELECT
      [IndexName] = xi.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [IsPrimary] = CONVERT(BIT, CASE LOWER(xi.value('(IsPrimary/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Column] = xi.value('(Column/text())[1]', 'NVARCHAR(500)'),
      [PrimaryIndex] = xi.value('(PrimaryIndex/text())[1]', 'NVARCHAR(500)'),
      [SecondaryIndexType] = xi.value('(SecondaryIndexType/text())[1]', 'NVARCHAR(500)'),
      [XmlCompression] = xi.value('(XmlCompression/text())[1]', 'BIT'),
      [ShouldApplyExpression] = xi.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = xi.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [Selective] = CASE WHEN xi.exist('Selective') = 1 THEN xi.query('Selective') END,
      [ForPath] = xi.value('(ForPath/text())[1]', 'NVARCHAR(200)'),
      [Description] = CASE WHEN xi.exist('Description') = 1 THEN ISNULL(xi.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') END
      ) i;

  UPDATE #XmlIndexes SET [SecondaryIndexType] = UPPER([SecondaryIndexType] COLLATE Latin1_General_BIN2)
{{ParseSelectiveXmlIndexesXml}}

  -- Identify XmlIndexes to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #XmlIndexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #XmlIndexes WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse Spatial Indexes from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SpatialIndexes') IS NOT NULL DROP TABLE #SpatialIndexes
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
  INSERT INTO #SpatialIndexes ([_RowId], [Schema], [TableName], [IndexName], [Column], [Tessellation], [XMin], [YMin], [XMax], [YMax],
                               [Level1], [Level2], [Level3], [Level4], [CellsPerObject], [FillFactor], [CompressionType], [ShouldApplyExpression], [VariantName], [Description])
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], s.[IndexName], s.[Column], s.[Tessellation], s.[XMin], s.[YMin], s.[XMax], s.[YMax],
         s.[Level1], s.[Level2], s.[Level3], s.[Level4], s.[CellsPerObject], s.[FillFactor], s.[CompressionType], s.[ShouldApplyExpression], s.[VariantName], s.[Description]
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/SpatialIndexes') AS Y(sx)
    CROSS APPLY (SELECT
      [IndexName] = sx.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [Column] = sx.value('(Column/text())[1]', 'NVARCHAR(500)'),
      [Tessellation] = sx.value('(Tessellation/text())[1]', 'NVARCHAR(30)'),
      [XMin] = sx.value('(BoundingBox/XMin/text())[1]', 'FLOAT'),
      [YMin] = sx.value('(BoundingBox/YMin/text())[1]', 'FLOAT'),
      [XMax] = sx.value('(BoundingBox/XMax/text())[1]', 'FLOAT'),
      [YMax] = sx.value('(BoundingBox/YMax/text())[1]', 'FLOAT'),
      [Level1] = sx.value('(Grids/Level1/text())[1]', 'NVARCHAR(10)'),
      [Level2] = sx.value('(Grids/Level2/text())[1]', 'NVARCHAR(10)'),
      [Level3] = sx.value('(Grids/Level3/text())[1]', 'NVARCHAR(10)'),
      [Level4] = sx.value('(Grids/Level4/text())[1]', 'NVARCHAR(10)'),
      [CellsPerObject] = sx.value('(CellsPerObject/text())[1]', 'INT'),
      [FillFactor] = sx.value('(FillFactor/text())[1]', 'TINYINT'),
      [CompressionType] = sx.value('(CompressionType/text())[1]', 'NVARCHAR(100)'),
      [ShouldApplyExpression] = sx.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = sx.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [Description] = CASE WHEN sx.exist('Description') = 1 THEN ISNULL(sx.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') END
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

{{JsonIndexesTable}}
{{ParseJsonIndexesXml}}
  RAISERROR('Parse Foreign Keys from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ForeignKeys') IS NOT NULL DROP TABLE #ForeignKeys
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [KeyName] = SchemaSmith.fn_SafeBracketWrap(f.[KeyName]),
         [RelatedTableSchema] = SchemaSmith.fn_SafeBracketWrap(f.[RelatedTableSchema]), [RelatedTable] = SchemaSmith.fn_SafeBracketWrap(f.[RelatedTable]),
         [Columns] = STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap([value]) FROM SchemaSmith.fn_SplitList(f.[Columns], ',') WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '' ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [RelatedColumns] = STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap([value]) FROM SchemaSmith.fn_SplitList(f.[RelatedColumns], ',') WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '' ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         [DeleteAction] = ISNULL(NULLIF(LTRIM(RTRIM([DeleteAction])), ''), 'NO ACTION'),
         [UpdateAction] = ISNULL(NULLIF(LTRIM(RTRIM([UpdateAction])), ''), 'NO ACTION'),
         f.[ShouldApplyExpression], f.[VariantName],
         [Enforced] = CONVERT(BIT, f.[Enforced]), [Validated] = CONVERT(BIT, f.[Validated]), [NotForReplication] = CONVERT(BIT, f.[NotForReplication])
    INTO #ForeignKeys
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/ForeignKeys') AS Y(fk)
    CROSS APPLY (SELECT
      [KeyName] = fk.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [Columns] = fk.value('(Columns/text())[1]', 'NVARCHAR(MAX)'),
      [RelatedTableSchema] = fk.value('(RelatedTableSchema/text())[1]', 'NVARCHAR(500)'),
      [RelatedTable] = fk.value('(RelatedTable/text())[1]', 'NVARCHAR(500)'),
      [RelatedColumns] = fk.value('(RelatedColumns/text())[1]', 'NVARCHAR(MAX)'),
      [ShouldApplyExpression] = fk.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = fk.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [DeleteAction] = fk.value('(DeleteAction/text())[1]', 'NVARCHAR(20)'),
      [UpdateAction] = fk.value('(UpdateAction/text())[1]', 'NVARCHAR(20)'),
      [Enforced] = CONVERT(BIT, CASE LOWER(fk.value('(Enforced/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Validated] = CONVERT(BIT, CASE LOWER(fk.value('(Validated/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [NotForReplication] = CONVERT(BIT, CASE LOWER(fk.value('(NotForReplication/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END)
      ) f;

  UPDATE #ForeignKeys
     SET [DeleteAction] = UPPER([DeleteAction] COLLATE Latin1_General_BIN2), [UpdateAction] = UPPER([UpdateAction] COLLATE Latin1_General_BIN2)

  -- I5: post-parse RelatedTableSchema check — identical to JSON twin.
  IF EXISTS (SELECT 1 FROM #ForeignKeys WITH (NOLOCK)
               WHERE [RelatedTableSchema] IS NULL OR [RelatedTableSchema] IN ('[]', '[ ]', ''))
  BEGIN
    DECLARE @v_BadFk NVARCHAR(500) =
      (SELECT TOP 1 ISNULL([KeyName], '<unnamed>') FROM #ForeignKeys WITH (NOLOCK)
         WHERE [RelatedTableSchema] IS NULL OR [RelatedTableSchema] IN ('[]', '[ ]', ''));
    DECLARE @v_FkMsg NVARCHAR(2000) = 'Foreign key ''' + @v_BadFk + ''' is missing RelatedTableSchema. ' +
      'RelatedTableSchema must be populated before reaching ParseTableXmlIntoTempTables — this is a programmer error. ' +
      'In production the SchemaDefaultResolver fills RelatedTableSchema with the platform default for regular templates ' +
      'or {{SchemaName}} for schema templates; a blank value here means a caller bypassed Template.Load.';
    RAISERROR('%s', 16, 1, @v_FkMsg);
  END

  -- Identify ForeignKeys to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #ForeignKeys WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #ForeignKeys WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse Edge Constraints from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#EdgeConstraints') IS NOT NULL DROP TABLE #EdgeConstraints
  -- Edge constraints (#graph, SQL Server 2019); the JSON twin's shape and ClauseSet rule, read from the XML form.
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         [Schema] = SchemaSmith.fn_SafeBracketWrap(t.[Schema]), [TableName] = SchemaSmith.fn_SafeBracketWrap(t.[Name]), [ConstraintName] = SchemaSmith.fn_SafeBracketWrap(e.[ConstraintName]),
         [DeleteAction] = CASE WHEN UPPER(RTRIM(ISNULL(e.[DeleteAction], '')) COLLATE Latin1_General_BIN2) = 'CASCADE' THEN 'CASCADE' ELSE 'NO ACTION' END,
         [ClauseSet] = cs.[ClauseSet],
         e.[ShouldApplyExpression], e.[VariantName]
    INTO #EdgeConstraints
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/EdgeConstraints') AS Y(ec)
    -- The clauses as a sorted set, each "[s].[from] TO [s].[to]"; a bare table name is in the edge table's own schema.
    CROSS APPLY (SELECT [ClauseSet] = STUFF((SELECT ', ' + ISNULL(QUOTENAME(PARSENAME(cl.value('(FromTable/text())[1]', 'NVARCHAR(500)'), 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(cl.value('(FromTable/text())[1]', 'NVARCHAR(500)'), 1)) + ' TO ' +
                                                       ISNULL(QUOTENAME(PARSENAME(cl.value('(ToTable/text())[1]', 'NVARCHAR(500)'), 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(cl.value('(ToTable/text())[1]', 'NVARCHAR(500)'), 1))
                                             FROM Y.ec.nodes('Clauses') AS Z(cl)
                                             ORDER BY ISNULL(QUOTENAME(PARSENAME(cl.value('(FromTable/text())[1]', 'NVARCHAR(500)'), 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(cl.value('(FromTable/text())[1]', 'NVARCHAR(500)'), 1)) + ' TO ' +
                                                      ISNULL(QUOTENAME(PARSENAME(cl.value('(ToTable/text())[1]', 'NVARCHAR(500)'), 2)), SchemaSmith.fn_SafeBracketWrap(t.[Schema])) + '.' + QUOTENAME(PARSENAME(cl.value('(ToTable/text())[1]', 'NVARCHAR(500)'), 1))
                                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')) cs
    CROSS APPLY (SELECT
      [ConstraintName] = ec.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [DeleteAction] = ec.value('(DeleteAction/text())[1]', 'NVARCHAR(20)'),
      [ShouldApplyExpression] = ec.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = ec.value('(VariantName/text())[1]', 'NVARCHAR(128)')
      ) e;

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #EdgeConstraints WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #EdgeConstraints WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse Table Level Check Constraints from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#CheckConstraints') IS NOT NULL DROP TABLE #CheckConstraints
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], c.[ConstraintName], c.[Expression], c.[ShouldApplyExpression], c.[VariantName],
         [Enforced] = CONVERT(BIT, c.[Enforced]), [Validated] = CONVERT(BIT, c.[Validated]), [NotForReplication] = CONVERT(BIT, c.[NotForReplication])
    INTO #CheckConstraints
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/CheckConstraints') AS Y(cc)
    CROSS APPLY (SELECT
      [ConstraintName] = cc.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [Expression] = cc.value('(Expression/text())[1]', 'NVARCHAR(MAX)'),
      [ShouldApplyExpression] = cc.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = cc.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
      [Enforced] = CONVERT(BIT, CASE LOWER(cc.value('(Enforced/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [Validated] = CONVERT(BIT, CASE LOWER(cc.value('(Validated/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END),
      [NotForReplication] = CONVERT(BIT, CASE LOWER(cc.value('(NotForReplication/text())[1]', 'VARCHAR(8)') COLLATE Latin1_General_BIN2) WHEN 'true' THEN 1 WHEN 'false' THEN 0 END)
      ) c;

  -- Every component's Extensions.ExtendedProperties bag, one row per name. The ingest XML carries the bag as
  -- <ExtendedProperties><p n="Name">Value</p>...</ExtendedProperties>, because a property's name need not be an
  -- element name. ExtendedPropertyQuench matches the rows to the components that survive the ShouldApply pruning.
  IF OBJECT_ID('tempdb..#ExtendedProperties') IS NOT NULL DROP TABLE #ExtendedProperties
  CREATE TABLE #ExtendedProperties
  (
    [ObjectType] NVARCHAR(20) COLLATE DATABASE_DEFAULT NOT NULL,
    [Schema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [TableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [ObjectName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
    [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    [Value] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )
  INSERT INTO #ExtendedProperties ([ObjectType], [Schema], [TableName], [ObjectName], [Name], [Value])
  SELECT 'table', t.[Schema], t.[Name], NULL, p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'column', t.[Schema], t.[Name], col.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Columns') AS Y(col)
    CROSS APPLY col.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], idx.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Indexes') AS Y(idx)
    CROSS APPLY idx.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'foreignKey', t.[Schema], t.[Name], fk.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/ForeignKeys') AS Y(fk)
    CROSS APPLY fk.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'constraint', t.[Schema], t.[Name], cc.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/CheckConstraints') AS Y(cc)
    CROSS APPLY cc.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], idx.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/XmlIndexes') AS Y(idx)
    CROSS APPLY idx.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], idx.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/SpatialIndexes') AS Y(idx)
    CROSS APPLY idx.nodes('Extensions/ExtendedProperties/p') AS P(p)
  UNION ALL
  SELECT 'index', t.[Schema], t.[Name], idx.value('(Name/text())[1]', 'NVARCHAR(500)'), p.value('(@n)[1]', 'NVARCHAR(128)'), p.value('(text())[1]', 'NVARCHAR(MAX)')
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/JsonIndexes') AS Y(idx)
    CROSS APPLY idx.nodes('Extensions/ExtendedProperties/p') AS P(p)

  -- Identify CheckConstraints to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'DELETE FROM #CheckConstraints WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');'
                           FROM #CheckConstraints WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse Statistics from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#Statistics') IS NOT NULL DROP TABLE #Statistics
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [StatisticName] = SchemaSmith.fn_SafeBracketWrap(s.[StatisticName]), [SampleSize] = ISNULL(s.[SampleSize], 0), s.[FilterExpression],
         [Columns] = STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap([value]) FROM SchemaSmith.fn_SplitList(s.[Columns], ',') WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '' ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         s.[ShouldApplyExpression], s.[VariantName]
    INTO #Statistics
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/Statistics') AS Y(st)
    CROSS APPLY (SELECT
      [StatisticName] = st.value('(Name/text())[1]', 'NVARCHAR(500)'),
      [SampleSize] = st.value('(SampleSize/text())[1]', 'TINYINT'),
      [FilterExpression] = st.value('(FilterExpression/text())[1]', 'NVARCHAR(MAX)'),
      [Columns] = st.value('(Columns/text())[1]', 'NVARCHAR(MAX)'),
      [ShouldApplyExpression] = st.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = st.value('(VariantName/text())[1]', 'NVARCHAR(128)')
      ) s;

  -- Identify Statistics to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #Statistics WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #Statistics WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  RAISERROR('Parse Full Text Indexes from Xml', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#FullTextIndexes') IS NOT NULL DROP TABLE #FullTextIndexes
  SELECT [_RowId] = ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
         t.[Schema], t.[Name] AS [TableName], [FullTextCatalog] = SchemaSmith.fn_SafeBracketWrap(f.[FullTextCatalog]), [KeyIndex] = SchemaSmith.fn_SafeBracketWrap(f.[KeyIndex]),
         -- Guarded like StopList beside it. Unguarded, this concatenates into the CREATE FULLTEXT INDEX
         -- statement, and T-SQL concatenation with NULL yields NULL -- the whole statement becomes NULL and
         -- NO index is created, with no error and no log line. Reachable from an ordinary package: the C#
         -- default is AUTO, but an explicit "ChangeTracking": null in a table file overwrites it. 'AUTO'
         -- here matches that C# default, so an omitted and an explicitly-null value behave the same.
         [ChangeTracking] = COALESCE(NULLIF(RTRIM(f.[ChangeTracking]), ''), 'AUTO'),
         [StopList] = CASE WHEN UPPER(SchemaSmith.fn_StripBracketWrapping(RTRIM(f.[StopList])) COLLATE Latin1_General_BIN2) = 'OFF' THEN 'OFF' ELSE SchemaSmith.fn_SafeBracketWrap(COALESCE(NULLIF(RTRIM(f.[StopList]), ''), 'SYSTEM')) END,
         -- Full-text LANGUAGE churn: same round-trip contract as the JSON twin -- peel off a trailing
         -- "LANGUAGE nnnn" suffix before bracket-wrapping the column (+ optional TYPE COLUMN) part, then
         -- reattach it, so this matches the live-side build in ModifiedTableQuench.sql byte-for-byte.
         [Columns] = STUFF((SELECT ',' + CASE WHEN RTRIM([value]) LIKE '% LANGUAGE [0-9]%'
                                              THEN SchemaSmith.fn_SafeBracketWrapFullTextColumn(LEFT(RTRIM([value]), CHARINDEX(' LANGUAGE ', RTRIM([value])) - 1)) +
                                                   ' LANGUAGE ' + SUBSTRING(RTRIM([value]), CHARINDEX(' LANGUAGE ', RTRIM([value])) + 10, 4000)
                                              -- A column may carry STATISTICAL_SEMANTICS with no LANGUAGE. Without this
                                              -- branch the token is bracket-wrapped into the column name and never matches
                                              -- the live side, churning the index on every deploy. (JSON twin: same shape.)
                                              WHEN RTRIM([value]) LIKE '% STATISTICAL[_]SEMANTICS'
                                                   THEN SchemaSmith.fn_SafeBracketWrapFullTextColumn(LEFT(RTRIM([value]), CHARINDEX(' STATISTICAL_SEMANTICS', RTRIM([value])) - 1)) +
                                                        ' STATISTICAL_SEMANTICS'
                                              ELSE SchemaSmith.fn_SafeBracketWrapFullTextColumn([value])
                                              END
                      FROM SchemaSmith.fn_SplitList(f.[Columns], ',') WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM([value]))) <> '' ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
         f.[ShouldApplyExpression], f.[VariantName]
    INTO #FullTextIndexes
    FROM #TableDefinitions t WITH (NOLOCK)
    CROSS APPLY t.[TableXml].nodes('/Table/FullTextIndex') AS Y(ft)
    CROSS APPLY (SELECT
      [Columns] = ft.value('(Columns/text())[1]', 'NVARCHAR(MAX)'),
      [FullTextCatalog] = ft.value('(FullTextCatalog/text())[1]', 'NVARCHAR(500)'),
      [KeyIndex] = ft.value('(KeyIndex/text())[1]', 'NVARCHAR(500)'),
      [ChangeTracking] = ft.value('(ChangeTracking/text())[1]', 'NVARCHAR(500)'),
      [StopList] = ft.value('(StopList/text())[1]', 'NVARCHAR(500)'),
      [ShouldApplyExpression] = ft.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
      [VariantName] = ft.value('(VariantName/text())[1]', 'NVARCHAR(128)')
      ) f;

  -- Identify FullTextIndexes to skip based on ShouldApply expression (scoped by [_RowId]) — identical to JSON twin.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #FullTextIndexes WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect([ShouldApplyExpression]) + ');' AS NVARCHAR(MAX))
                           FROM #FullTextIndexes WITH (NOLOCK)
                           WHERE RTRIM(ISNULL([ShouldApplyExpression], '')) <> ''
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)

  -- A table with 2+ surviving full-text variants cannot be honored — identical to JSON twin.
  IF EXISTS (SELECT 1 FROM #FullTextIndexes WITH (NOLOCK) GROUP BY [Schema], [TableName] HAVING COUNT(*) > 1)
  BEGIN
    DECLARE @v_FTDupTable NVARCHAR(1010) =
      (SELECT TOP 1 [Schema] + '.' + [TableName] FROM #FullTextIndexes WITH (NOLOCK) GROUP BY [Schema], [TableName] HAVING COUNT(*) > 1 ORDER BY [Schema], [TableName]);
    DECLARE @v_FTDupMsg NVARCHAR(2000) = 'Multiple full-text index variants matched on this target for table ' + @v_FTDupTable +
      '. SQL Server allows one full-text index per table — ShouldApplyExpressions must be mutually exclusive.';
    RAISERROR('%s', 16, 1, @v_FTDupMsg);
  END
