-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- INDEX REMOVAL LIVES HERE on SQL Server (@DropIndexesRemovedFromProduct). Placement differs by engine:
-- PostgreSQL also removes here, but MySQL/MariaDB remove in MissingIndexesAndConstraintsQuench instead,
-- whose name reads as add-only. Do not infer an engine's capability from one procedure's signature --
-- that inference produced six wrong conclusions in a single audit. All three engines honour the flag.
IF OBJECT_ID('SchemaSmith.ModifiedTableQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ModifiedTableQuench
GO
CREATE PROCEDURE SchemaSmith.ModifiedTableQuench
  @ProductName NVARCHAR(200),
  @WhatIf BIT = 0,
  @DropUnknownIndexes BIT = 0,
  @DropTablesRemovedFromProduct BIT = 1,
  @DropSchemaBoundDependents BIT = 0,
  @DropColumnsRemovedFromProduct BIT = 1,
  @DropForeignKeysRemovedFromProduct BIT = 1,
  @DropCheckConstraintsRemovedFromProduct BIT = 1,
  @DropExcludeConstraintsRemovedFromProduct BIT = 1,
  @DropStatisticsRemovedFromProduct BIT = 1,
  @DropIndexesRemovedFromProduct BIT = 1,
  @CaptureWouldDrop BIT = 0,
  -- The RESOLVED upper-tier RebuildPolicy (environment -> product -> template), already collapsed to a
  -- single whole policy by ProductQuench.ResolveCascadedPolicy. It applies to a table ONLY when that table
  -- declared no policy of its own; a table that declared one takes ITS policy entire (see the decision
  -- point below). Defaults are the NEVER default of the domain object, so a caller that passes nothing --
  -- every pre-existing caller, and every package with no RebuildPolicy anywhere -- can never elect a rebuild.
  @RebuildPolicyMode NVARCHAR(20) = 'NEVER',
  @RebuildPolicyThreshold INT = NULL,
  @RebuildPolicyOnOrderMismatch BIT = 0,
  -- OnlineApply (OFF, PREFER or REQUIRE), which a table's own OnlineApply overrides, and the minutes a resumable index
  -- build may run before it pauses (NULL: no resumable build).
  @OnlineApply VARCHAR(7) = 'OFF',
  @OnlineApplyMaxDuration INT = NULL,
  -- H3: allow, warn or fail, and the changes named as intended (see DestructiveChangeGate). The default keeps a direct
  -- caller on what a deploy always did.
  @DestructiveChangePolicy VARCHAR(5) = 'allow',
  @AcceptDestructive NVARCHAR(MAX) = NULL,
  -- The tables the product's other templates declare in this database, as <t s="schema" n="table"/> (#753).
  @TablesDeclaredElsewhere XML = NULL
AS
DECLARE @v_CallerTransactions INT = @@TRANCOUNT
BEGIN TRY
  DECLARE @v_SQL NVARCHAR(MAX) = '',
          @v_DatabaseCollation NVARCHAR(200) = CAST(DATABASEPROPERTYEX(DB_NAME(), 'COLLATION') AS NVARCHAR(200))
  SET NOCOUNT ON

  -- OnlineApply: each table's mode, OFF for a table this deploy creates (it is empty).
  IF OBJECT_ID('tempdb..#OnlineTables') IS NOT NULL DROP TABLE #OnlineTables
  SELECT t.[Schema], t.[Name], [Mode] = CAST(CASE WHEN t.[NewTable] = 1 THEN 'OFF' ELSE COALESCE(t.[OnlineApply], @OnlineApply) END AS VARCHAR(7))
    INTO #OnlineTables
    FROM #Tables t WITH (NOLOCK)
  IF SchemaSmith.fn_OnlineOperationsAvailable() = 0 AND EXISTS (SELECT 1 FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] = 'REQUIRE')
  BEGIN
    DECLARE @v_OnlineRequired NVARCHAR(MAX) = STUFF((SELECT ', ' + [Schema] + '.' + [Name] FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] = 'REQUIRE'
                                                      ORDER BY [Schema], [Name] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    RAISERROR('OnlineApply is Require for %s, but this server cannot change an index or a column online: that needs Enterprise or Developer edition, or Azure SQL, on SQL Server 2012 or later. Set OnlineApply to Prefer to deploy with the plain statements.', 16, 1, @v_OnlineRequired)
  END
  IF OBJECT_ID('tempdb..#OnlineForms') IS NOT NULL DROP TABLE #OnlineForms
  CREATE TABLE #OnlineForms ([Kind] VARCHAR(16) COLLATE DATABASE_DEFAULT, [Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                             [IndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [Mode] VARCHAR(7) COLLATE DATABASE_DEFAULT,
                             [Form] VARCHAR(12) COLLATE DATABASE_DEFAULT, [Options] NVARCHAR(200) COLLATE DATABASE_DEFAULT, [Reason] NVARCHAR(400) COLLATE DATABASE_DEFAULT,
                             [Replaced] BIT NOT NULL DEFAULT 0)
  IF EXISTS (SELECT 1 FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] <> 'OFF') EXEC SchemaSmith.StageOnlineForms @OnlineApplyMaxDuration = @OnlineApplyMaxDuration

  EXEC SchemaSmith.ResolvePausedIndexBuilds @OnlineApplyMaxDuration = @OnlineApplyMaxDuration, @WhatIf = @WhatIf
  EXEC SchemaSmith.RestoreSetAsidePolicies @WhatIf = @WhatIf
  RAISERROR('Override table compression to match clustered index', 10, 100) WITH NOWAIT
  UPDATE t
    SET [CompressionType] = CASE WHEN [ColumnStore] = 1 THEN 'COLUMNSTORE' ELSE i.[CompressionType] END
    FROM #Tables t
    JOIN #Indexes i WITH (NOLOCK) ON i.[Schema] = t.[Schema]
                                 AND i.[TableName] = t.[Name]
                                 AND i.[Clustered] = 1
 
  RAISERROR('Get Schema List', 10, 100) WITH NOWAIT
  SELECT DISTINCT t.[Schema]
    INTO #SchemaList
    FROM #Tables t WITH (NOLOCK)

  RAISERROR('Collect table level extended properties', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#TableProperties') IS NOT NULL DROP TABLE #TableProperties
  SELECT [Schema], objname COLLATE DATABASE_DEFAULT AS TableName, x.[Name] COLLATE DATABASE_DEFAULT AS PropertyName, CONVERT(NVARCHAR(200), x.[value]) COLLATE DATABASE_DEFAULT AS [value]
    INTO #TableProperties
    FROM #SchemaList WITH (NOLOCK)
    CROSS APPLY fn_listextendedproperty(default, 'Schema', SchemaSmith.fn_StripBracketWrapping([Schema]), 'Table', default, default, default) x
    WHERE x.[Name] COLLATE DATABASE_DEFAULT IN ('ProductName', 'PreventDrop')

  -- Memory-optimized tables cannot carry extended properties (sp_addextendedproperty raises a
  -- schema-version error on them), so their ownership lives in the SchemaSmith.ProductOwnership tracking
  -- table -- the same table-based ownership fallback PostgreSQL and MySQL use for every table. Fold those
  -- rows into #TableProperties in the SAME shape the extended-property scan produces, so every downstream
  -- ownership check (cross-product validation, PreventDrop protection, drop-by-absence) treats a
  -- memory-optimized table identically to an extended-property-tracked one. Scoped to #SchemaList for
  -- parity with the scan above; PreventDrop is emitted as the 'true'/'false' text the marker uses so the
  -- existing px.[value] = 'true' comparisons match unchanged. IndexName = '' is the table-level marker.
  INSERT INTO #TableProperties ([Schema], TableName, PropertyName, [value])
    SELECT po.[Schema] COLLATE DATABASE_DEFAULT, po.[TableName] COLLATE DATABASE_DEFAULT, 'ProductName', po.[ProductName] COLLATE DATABASE_DEFAULT
      FROM SchemaSmith.ProductOwnership po WITH (NOLOCK)
      JOIN #SchemaList sl WITH (NOLOCK) ON sl.[Schema] = po.[Schema] COLLATE DATABASE_DEFAULT
      WHERE po.[IndexName] = ''
    UNION ALL
    SELECT po.[Schema] COLLATE DATABASE_DEFAULT, po.[TableName] COLLATE DATABASE_DEFAULT, 'PreventDrop', CASE WHEN po.[PreventDrop] = 1 THEN 'true' ELSE 'false' END
      FROM SchemaSmith.ProductOwnership po WITH (NOLOCK)
      JOIN #SchemaList sl WITH (NOLOCK) ON sl.[Schema] = po.[Schema] COLLATE DATABASE_DEFAULT
      WHERE po.[IndexName] = ''

  -- A table another template of the product declares here is still in the product (#753): every pass below that drops,
  -- reports or audits a table for leaving the product reads #TableProperties, so it is left out here. One this template
  -- declares too stays: no such pass takes it, and without its row it would be marked as the product's a second time.
  IF @TablesDeclaredElsewhere IS NOT NULL
    DELETE tp
      FROM #TableProperties tp
      WHERE EXISTS (SELECT 1
                      FROM @TablesDeclaredElsewhere.nodes('/t') d(t)
                      WHERE SchemaSmith.fn_StripBracketWrapping(d.t.value('@s', 'NVARCHAR(256)')) COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(tp.[Schema])
                        AND SchemaSmith.fn_StripBracketWrapping(d.t.value('@n', 'NVARCHAR(256)')) COLLATE DATABASE_DEFAULT = tp.TableName)
        AND NOT EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = tp.[Schema] AND t.[Name] = QUOTENAME(tp.TableName))

  -- Filegroup placement (#filegroups): an EXISTING table (NewTable = 0) whose declared filegroup differs
  -- from where it is currently deployed is a MOVE -- SQL Server rebuild territory (Table Rebuild Triggers,
  -- deferred to RC2), so this errors naming both rather than silently rebuilding it. Declared NULL means
  -- "the database's own default filegroup" (matches the extraction/create-side contract), so an ordinary
  -- table with FileGroup unset -- every existing package -- compares its live default-filegroup placement
  -- against itself and never trips this check.
  -- The template-level CDC defaults (#417, #426) are already resolved into #Tables: SchemaSmith.CdcPreflight does it
  -- before any table is created, on every run, a resumed one included.

  -- Declared-vs-deployed refusals for the attributes SQL Server cannot ALTER (filegroup / LOB / FILESTREAM
  -- placement, partition scheme and column, GraphType, MemoryOptimized, Durability, Ledger, CdcFilegroup)
  -- live in SchemaSmith.ValidateDeclaredTableAttributes and are CALLED rather than inlined.
  --
  -- Why: SQL Server compiles a procedure's statements whether or not they execute, and caches the plan per
  -- object PER DATABASE. Those 328 lines were ~35 catalog statements compiled on every first deploy to
  -- every database, for a feature set most packages never use. Measured here: 40 such statements behind an
  -- always-false guard still cost 14x plan size and 17x first-call time.
  --
  -- The probe below decides whether the call is needed, and deliberately asks TWO questions. A package that
  -- DECLARES one of these attributes obviously needs checking. But so does a package that is SILENT about
  -- an attribute the LIVE table already has -- that is precisely the mismatch that must be refused, and a
  -- declaration-only guard would skip the refusal and let the run attempt ALTERs SQL Server will reject
  -- (or worse, that silently do the wrong thing). Skipping work is safe; skipping a refusal is not.
  DECLARE @v_NeedsAttributeValidation BIT = 0

  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE NULLIF(RTRIM(ISNULL(t.[FileGroup], '')), '') IS NOT NULL
                 OR NULLIF(RTRIM(ISNULL(t.[FileStreamFileGroup], '')), '') IS NOT NULL
                 OR NULLIF(RTRIM(ISNULL(t.[TextImageFileGroup], '')), '') IS NOT NULL
                 OR NULLIF(RTRIM(ISNULL(t.[PartitionScheme], '')), '') IS NOT NULL
                 OR NULLIF(RTRIM(ISNULL(t.[PartitionColumn], '')), '') IS NOT NULL
                 -- Compared against the DEFAULTED values, not against blank. NORMALIZE fills these three
                 -- for every row ('None', 'Off', 'SCHEMA_AND_DATA') before #Tables is populated, on the
                 -- XML tier as well, so a blank test is true for every table that exists -- which made
                 -- this guard unconditionally 1 and cost the extraction the compile saving it was for.
                 OR RTRIM(ISNULL(t.[GraphType], 'None')) <> 'None'
                 OR RTRIM(ISNULL(t.[Ledger], 'Off')) <> 'Off'
                 OR UPPER(RTRIM(ISNULL(t.[Durability], 'SCHEMA_AND_DATA')) COLLATE Latin1_General_BIN2) <> 'SCHEMA_AND_DATA'
                 OR ISNULL(t.[MemoryOptimized], 0) = 1
                 OR t.[CdcFilegroup] IS NOT NULL
                 OR (t.[EnableCDC] = 1 AND t.[CdcSupportsNetChanges] = 1)
                 OR (t.[EnableCDC] = 1 AND t.[CdcIndexName] IS NOT NULL))
    SET @v_NeedsAttributeValidation = 1

  -- Deployed side. Version-composed because the catalog columns arrive in different releases and naming one
  -- on an older binary fails at CREATE PROCEDURE time, not at run time -- this body is kindled for the XML
  -- tier too, so a static reference would make the whole procedure uncreatable there.
  IF @v_NeedsAttributeValidation = 0
  BEGIN
    DECLARE @v_AttrProbe NVARCHAR(MAX) = N'
      SELECT @found = 1
        FROM #Tables t WITH (NOLOCK)
        JOIN sys.tables st ON st.[object_id] = OBJECT_ID(t.[Schema] + ''.'' + t.[Name])
        LEFT JOIN sys.indexes si ON si.[object_id] = st.[object_id] AND si.index_id IN (0, 1)
        LEFT JOIN sys.data_spaces ds ON ds.data_space_id = si.data_space_id
       WHERE ds.[type] = ''PS''
          OR ISNULL(st.lob_data_space_id, 0) <> 0
          OR st.filestream_data_space_id IS NOT NULL'
    IF SchemaSmith.fn_ServerMajorVersion() >= 12 SET @v_AttrProbe = @v_AttrProbe + N' OR st.is_memory_optimized = 1'
    IF SchemaSmith.fn_ServerMajorVersion() >= 14 SET @v_AttrProbe = @v_AttrProbe + N' OR st.is_node = 1 OR st.is_edge = 1'
    IF SchemaSmith.fn_ServerMajorVersion() >= 16 SET @v_AttrProbe = @v_AttrProbe + N' OR st.ledger_type <> 0'
    EXEC sp_executesql @v_AttrProbe, N'@found BIT OUTPUT', @found = @v_NeedsAttributeValidation OUTPUT
  END

  IF @v_NeedsAttributeValidation = 1
    EXEC SchemaSmith.ValidateDeclaredTableAttributes

  -- After the validation, which refuses a Ledger the table does not have: an existing ledger table's names converge.
  IF SchemaSmith.fn_ServerMajorVersion() >= 16 AND EXISTS (SELECT 1 FROM #Tables WITH (NOLOCK) WHERE NewTable = 0 AND ISNULL([Ledger], 'Off') <> 'Off')
    EXEC SchemaSmith.LedgerQuench @WhatIf = @WhatIf



  -- No-drop protection tier (#270): when protected mode is active the caller forces
  -- @DropTablesRemovedFromProduct to 0 so the drop block below never runs. Record the tables that
  -- WOULD have been dropped by absence (owned by this product, absent from the package, not already
  -- sticky-PreventDrop) to the ChangeAudit seam as 'dropSuppressed' so the run can surface a manifest.
  -- Audit rows only -- no DDL -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture tables suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Table ' + REPLACE(REPLACE(tp.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(tp.TableName, '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''table'', N''' + REPLACE((tp.[Schema] + '.' + QUOTENAME(tp.TableName)) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM #TableProperties tp
      WHERE tp.PropertyName = 'ProductName'
        AND CAST(tp.[value] AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400))
        AND NOT EXISTS (SELECT 1
                          FROM #TableProperties px WITH (NOLOCK)
                          WHERE px.[Schema] = tp.[Schema]
                            AND px.TableName = tp.TableName
                            AND px.PropertyName = 'PreventDrop'
                            AND px.[value] = 'true')
        AND NOT EXISTS (SELECT *
                          FROM #Tables t WITH (NOLOCK)
                          WHERE t.[Schema] = tp.[Schema]
                            AND t.[Name] = QUOTENAME(tp.TableName))
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  RAISERROR('Report tables removed from the product but retained by PreventDrop', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Retaining table ' + REPLACE(REPLACE(tp.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(tp.TableName, '''', ''''''), '%', '%%') + ' - removed from product but protected by PreventDrop'', 10, 100) WITH NOWAIT;' AS NVARCHAR(MAX))
                           FROM #TableProperties tp WITH (NOLOCK)
                           WHERE tp.PropertyName = 'ProductName'
                             AND CAST(tp.[value] AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400))
                             AND EXISTS (SELECT 1
                                           FROM #TableProperties px WITH (NOLOCK)
                                           WHERE px.[Schema] = tp.[Schema]
                                             AND px.TableName = tp.TableName
                                             AND px.PropertyName = 'PreventDrop'
                                             AND px.[value] = 'true')
                             AND NOT EXISTS (SELECT *
                                               FROM #Tables t WITH (NOLOCK)
                                               WHERE t.[Schema] = tp.[Schema]
                                                 AND t.[Name] = QUOTENAME(tp.TableName))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- The tables this deploy drops for leaving the product: owned by it, not PreventDrop, no longer declared. Read by the
  -- destructive-change gate and by DropTablesRemovedFromProduct, on both paths below.
  IF OBJECT_ID('tempdb..#TablesRemovedFromProduct') IS NOT NULL DROP TABLE #TablesRemovedFromProduct
  SELECT tp.[Schema], tp.TableName
    INTO #TablesRemovedFromProduct
    FROM #TableProperties tp
    WHERE @DropTablesRemovedFromProduct = 1
      AND tp.PropertyName = 'ProductName'
      AND CAST(tp.[value] AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400))
      AND NOT EXISTS (SELECT 1
                        FROM #TableProperties px WITH (NOLOCK)
                        WHERE px.[Schema] = tp.[Schema]
                          AND px.TableName = tp.TableName
                          AND px.PropertyName = 'PreventDrop'
                          AND px.[value] = 'true')
      AND NOT EXISTS (SELECT *
                        FROM #Tables t WITH (NOLOCK)
                        WHERE t.[Schema] = tp.[Schema]
                          AND t.[Name] = QUOTENAME(tp.TableName))
      AND tp.TableName NOT LIKE 'MSSQL[_]DroppedLedger%'
      -- The package's names reach this procedure through the database's code page, so a stored name with a letter that page
      -- cannot hold matches no declaration: absent from the package proves nothing about such a table. It is kept, below.
      AND CAST(CAST(CAST(tp.TableName COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) = CAST(CAST(tp.TableName AS NVARCHAR(MAX)) AS VARBINARY(MAX))

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  WARNING: Kept table ' + REPLACE(REPLACE((tp.[Schema] + '.' + QUOTENAME(tp.TableName)) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') +
                                  ': its stored name has a letter this database''''s code page cannot hold, so no declared table can name it. Rename it, or drop it by hand if it is meant to go.'', 10, 100) WITH NOWAIT;'
                           FROM #TableProperties tp WITH (NOLOCK)
                           WHERE @DropTablesRemovedFromProduct = 1
                             AND tp.PropertyName = 'ProductName'
                             AND CAST(tp.[value] AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400))
                             AND NOT EXISTS (SELECT 1 FROM #TableProperties px WITH (NOLOCK)
                                              WHERE px.[Schema] = tp.[Schema] AND px.TableName = tp.TableName AND px.PropertyName = 'PreventDrop' AND px.[value] = 'true')
                             AND tp.TableName NOT LIKE 'MSSQL[_]DroppedLedger%'
                             AND CAST(CAST(CAST(tp.TableName COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(tp.TableName AS NVARCHAR(MAX)) AS VARBINARY(MAX))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  -- Compared by the database's collation, or cut at 50 characters as releases up to 2026.12.0 recorded it, or at the 100 a
  -- memory-optimized table's record holds, the owner is this
  -- product; compared exactly it is not. It may be another product's table, so it is kept and named.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  Kept table ' + REPLACE(REPLACE((tp.[Schema] + '.' + QUOTENAME(tp.TableName)) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') +
                                  ': it is recorded for product [' + REPLACE(REPLACE(tp.[value], '''', ''''''), '%', '%%') + '], not [' + REPLACE(REPLACE(@ProductName, '''', ''''''), '%', '%%') +
                                  '], so leaving this package does not drop it. If it is this product''''s, drop it by hand.'', 10, 100) WITH NOWAIT;'
                           FROM #TableProperties tp WITH (NOLOCK)
                           WHERE @DropTablesRemovedFromProduct = 1
                             AND tp.PropertyName = 'ProductName'
                             AND (tp.[value] = @ProductName OR (DATALENGTH(tp.[value]) IN (100, 200) AND tp.[value] = LEFT(@ProductName, DATALENGTH(tp.[value]) / 2)))
                             AND CAST(tp.[value] AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400))
                             AND NOT EXISTS (SELECT 1 FROM #TableProperties px WITH (NOLOCK)
                                              WHERE px.[Schema] = tp.[Schema] AND px.TableName = tp.TableName AND px.PropertyName = 'PreventDrop' AND px.[value] = 'true')
                             AND NOT EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = tp.[Schema] AND t.[Name] = QUOTENAME(tp.TableName))
                             AND tp.TableName NOT LIKE 'MSSQL[_]DroppedLedger%'
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  -- Filegroup placement (#filegroups): a NEW index/constraint declaring a filegroup name that does not
  -- exist on this target must fail loudly BEFORE any DDL runs, naming both the index and the filegroup --
  -- same contract as the table-create check in MissingTableAndColumnQuench.sql. Only indexes not yet
  -- present are checked; an already-existing index's declared vs. deployed filegroup is the "move"
  -- question, checked below.
  RAISERROR('Validate declared index filegroups exist', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #Indexes i WITH (NOLOCK)
               WHERE i.[FileGroup] IS NOT NULL
                 AND NOT EXISTS (SELECT * FROM sys.filegroups fg WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(i.[FileGroup]))
                 AND NOT EXISTS (SELECT * FROM sys.indexes si WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])))
  BEGIN
    DECLARE @v_IdxFGIndex NVARCHAR(1510), @v_IdxFGName NVARCHAR(500)
    SELECT TOP 1 @v_IdxFGIndex = i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName], @v_IdxFGName = i.[FileGroup]
      FROM #Indexes i WITH (NOLOCK)
      WHERE i.[FileGroup] IS NOT NULL
        AND NOT EXISTS (SELECT * FROM sys.filegroups fg WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(i.[FileGroup]))
        AND NOT EXISTS (SELECT * FROM sys.indexes si WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
    RAISERROR('Index %s declares filegroup %s, which does not exist on this database. SchemaSmith does not create filegroups -- create it on the target first, or correct the declared name.', 16, 1, @v_IdxFGIndex, @v_IdxFGName)
  END

  -- Partition placement (#partitioning, K1): the scheme must exist, same contract as the filegroup check
  -- above -- SchemaSmith creates neither a filegroup nor a partition function/scheme.
  RAISERROR('Validate declared index partition schemes exist', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #Indexes i WITH (NOLOCK)
               WHERE i.[PartitionScheme] IS NOT NULL
                 AND NOT EXISTS (SELECT * FROM sys.partition_schemes ps WHERE ps.[name] = SchemaSmith.fn_StripBracketWrapping(i.[PartitionScheme])))
  BEGIN
    DECLARE @v_IdxPsNewIndex NVARCHAR(1510), @v_IdxPsNewName NVARCHAR(500)
    SELECT TOP 1 @v_IdxPsNewIndex = i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName], @v_IdxPsNewName = i.[PartitionScheme]
      FROM #Indexes i WITH (NOLOCK)
      WHERE i.[PartitionScheme] IS NOT NULL
        AND NOT EXISTS (SELECT * FROM sys.partition_schemes ps WHERE ps.[name] = SchemaSmith.fn_StripBracketWrapping(i.[PartitionScheme]))
    RAISERROR('Index %s declares partition scheme %s, which does not exist on this database. SchemaSmith does not create partition functions or schemes -- create them on the target first, or correct the declared name.', 16, 1, @v_IdxPsNewIndex, @v_IdxPsNewName)
  END

  -- Both or neither, the index twin of the table-level pair check in MissingTableAndColumnQuench: ON
  -- <scheme> with no column is a syntax error naming nothing useful.
  IF EXISTS (SELECT 1 FROM #Indexes i WITH (NOLOCK)
              WHERE (i.[PartitionScheme] IS NOT NULL AND i.[PartitionColumn] IS NULL)
                 OR (i.[PartitionScheme] IS NULL AND i.[PartitionColumn] IS NOT NULL))
  BEGIN
    DECLARE @v_IdxPsHalf NVARCHAR(1510), @v_IdxPsHalfMissing NVARCHAR(30)
    SELECT TOP 1 @v_IdxPsHalf = i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName],
                 @v_IdxPsHalfMissing = CASE WHEN i.[PartitionColumn] IS NULL THEN 'PartitionColumn' ELSE 'PartitionScheme' END
      FROM #Indexes i WITH (NOLOCK)
      WHERE (i.[PartitionScheme] IS NOT NULL AND i.[PartitionColumn] IS NULL)
         OR (i.[PartitionScheme] IS NULL AND i.[PartitionColumn] IS NOT NULL)
    RAISERROR('Index %s declares one half of a partition placement but not the other -- %s is missing. PartitionScheme and PartitionColumn are declared together or not at all.', 16, 1, @v_IdxPsHalf, @v_IdxPsHalfMissing)
  END

  -- Everything below compares a declared table with one that existed before this deploy, so a deploy that created
  -- every table it declares only stamps their ownership. Nothing below is then compiled.
  IF NOT EXISTS (SELECT 1 FROM #Tables WITH (NOLOCK) WHERE [NewTable] = 0)
  BEGIN
    RAISERROR('Skipping table modifications: no declared table existed before this deploy', 10, 100) WITH NOWAIT
    EXEC SchemaSmith.DestructiveChangeGate @Policy = @DestructiveChangePolicy, @Accept = @AcceptDestructive, @WhatIf = @WhatIf, @IncludeColumns = 0
    IF @DropTablesRemovedFromProduct = 1
      EXEC SchemaSmith.DropTablesRemovedFromProduct @ProductName = @ProductName, @WhatIf = @WhatIf
    EXEC SchemaSmith.StampTableOwnership @ProductName = @ProductName, @WhatIf = @WhatIf
    RETURN
  END

  RAISERROR('Collect index level extended properties', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexProperties') IS NOT NULL DROP TABLE #IndexProperties
  SELECT t.[Schema], t.[Name] AS TableName, objname COLLATE DATABASE_DEFAULT AS IndexName, x.[Name] COLLATE DATABASE_DEFAULT AS PropertyName, CASE WHEN DATALENGTH(CONVERT(NVARCHAR(200), x.[value])) = 100 AND CONVERT(NVARCHAR(200), x.[value]) COLLATE DATABASE_DEFAULT = LEFT(@ProductName, 50) THEN @ProductName ELSE CONVERT(NVARCHAR(200), x.[value]) END COLLATE DATABASE_DEFAULT AS [value], CONVERT(NVARCHAR(200), x.[value]) COLLATE DATABASE_DEFAULT AS [Recorded]
    INTO #IndexProperties
    FROM #Tables t WITH (NOLOCK)
    CROSS APPLY fn_listextendedproperty(default, 'Schema', SchemaSmith.fn_StripBracketWrapping(t.[Schema]), 'Table', SchemaSmith.fn_StripBracketWrapping(t.[Name]), 'Index', default) x
    WHERE x.[Name] COLLATE DATABASE_DEFAULT = 'ProductName'

  RAISERROR('Identify indexes removed from the product', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexesRemovedFromProduct') IS NOT NULL DROP TABLE #IndexesRemovedFromProduct
  -- A constraint by what the index is, not by whether any object in the schema has its name: a view or a default named
  -- like a plain index made its removal a DROP CONSTRAINT, which fails.
  SELECT xp.[Schema], xp.TableName, xp.IndexName,
         IsConstraint = CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes si
                                                WHERE si.[object_id] = OBJECT_ID(xp.[Schema] + '.' + xp.TableName)
                                                  AND si.[name] = xp.IndexName COLLATE DATABASE_DEFAULT
                                                  AND (si.is_primary_key = 1 OR si.is_unique_constraint = 1))
                                  THEN 1 ELSE 0 END AS BIT)
    INTO #IndexesRemovedFromProduct
    FROM #IndexProperties xp
    WHERE xp.[value] = @ProductName
      AND NOT EXISTS (SELECT * 
                        FROM #Indexes i WITH (NOLOCK) 
                        WHERE i.[Schema] = xp.[Schema] 
                          AND i.TableName = xp.TableName
                          AND i.IndexName = QUOTENAME(xp.IndexName))
      AND NOT EXISTS (SELECT *
                        FROM #XmlIndexes i WITH (NOLOCK)
                        WHERE i.[Schema] = xp.[Schema]
                          AND i.TableName = xp.TableName
                          AND i.IndexName = QUOTENAME(xp.IndexName))
      AND NOT EXISTS (SELECT *
                        FROM #SpatialIndexes i WITH (NOLOCK)
                        WHERE i.[Schema] = xp.[Schema]
                          AND i.TableName = xp.TableName
                          AND i.IndexName = QUOTENAME(xp.IndexName))
      AND NOT EXISTS (SELECT *
                        FROM #JsonIndexes i WITH (NOLOCK)
                        WHERE i.[Schema] = xp.[Schema]
                          AND i.TableName = xp.TableName
                          AND i.IndexName = QUOTENAME(xp.IndexName))

  -- Compared by the database's collation, or cut at 50 characters as releases up to 2026.12.0 recorded it, the owner is this
  -- product; compared exactly it is not. It may be another product's index, so it is kept, and named below.
  IF OBJECT_ID('tempdb..#IndexesOfAnotherSpelling') IS NOT NULL DROP TABLE #IndexesOfAnotherSpelling
  SELECT ir.[Schema], ir.TableName, ir.IndexName, xp.[Recorded]
    INTO #IndexesOfAnotherSpelling
    FROM #IndexesRemovedFromProduct ir WITH (NOLOCK)
    JOIN #IndexProperties xp WITH (NOLOCK) ON xp.[Schema] = ir.[Schema] AND xp.TableName = ir.TableName AND xp.IndexName = ir.IndexName
    WHERE CAST(xp.[Recorded] AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400))
  DELETE ir
    FROM #IndexesRemovedFromProduct ir
    JOIN #IndexesOfAnotherSpelling o ON o.[Schema] = ir.[Schema] AND o.TableName = ir.TableName AND o.IndexName = ir.IndexName

  IF OBJECT_ID('tempdb..#KeptPrimaryKeys') IS NOT NULL DROP TABLE #KeptPrimaryKeys
  CREATE TABLE #KeptPrimaryKeys ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [IndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL)
  EXEC SchemaSmith.KeepUndeclaredPrimaryKeys @DropUnknownIndexes = @DropUnknownIndexes

  -- 2016-era per-column catalog metadata (dynamic data masking + Always Encrypted) is version-gated so this
  -- shared apply proc CREATEs on a genuine pre-2016 binary: a STATIC sys.masked_columns / encryption_* column
  -- reference is a CREATE-time binding error below 2016. Stage it via a fn_ServerMajorVersion()>=13 guarded
  -- dynamic INSERT (the 2016 identifiers live only in the string); #ColumnChanges below LEFT JOINs #ColMeta
  -- instead of the 2016 columns. Empty below 2016 (no masked/encrypted columns exist there) so the ISNULL
  -- defaults preserve behavior.
  RAISERROR('Stage version-gated column metadata (masking, Always Encrypted)', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ColMeta') IS NOT NULL DROP TABLE #ColMeta
  -- Column names carry an Existing* prefix so they do NOT collide with the model's unqualified [EncryptionType]
  -- / [EncryptionAlgorithm] references in #ColumnChanges (which would make those ambiguous).
  CREATE TABLE #ColMeta
  (
    [object_id] INT NOT NULL,
    column_id INT NOT NULL,
    ExistingMaskFn NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL,
    ExistingEncType NVARCHAR(64) COLLATE DATABASE_DEFAULT NULL,
    ExistingEncAlgo NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    ExistingEncKey NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
    PRIMARY KEY ([object_id], column_id)
  )
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
    EXEC sp_executesql N'
      INSERT INTO #ColMeta ([object_id], column_id, ExistingMaskFn, ExistingEncType, ExistingEncAlgo, ExistingEncKey)
      -- NO NOLOCK ON THESE CATALOG READS. A NOLOCK scan can return the same row twice when pages move
      -- underneath it, and a deploy is exactly when the catalog is being rewritten: with several schemas
      -- of one database quenched at once, another session is creating and altering tables while this
      -- reads. The duplicates land in a table keyed on (object_id, column_id) and the deploy dies with a
      -- primary key violation naming a temp table, which says nothing about the real cause. Observed
      -- intermittently on the multi-schema lifecycle test. These are small catalog reads; the dirty read
      -- bought nothing and cost correctness.
      -- The key by its name: column_encryption_key_database_name is the database a key lives in (NULL for this one),
      -- and comparing that with the declared key name made every encrypted column a change on every deploy.
      -- Only the declared tables, the only ones this procedure joins it to, and one row per column: removing NOLOCK did
      -- not end the duplicate. Catalog views do not isolate another session''s metadata, and the whole-database read
      -- kept seeing the tables other schemas (and their scratch copies) were creating and dropping at that moment.
      SELECT sc.[object_id], sc.column_id, MAX(mc.masking_function), MAX(sc.encryption_type_desc), MAX(sc.encryption_algorithm_name), MAX(cek.[name])
        FROM sys.columns sc
        JOIN sys.tables st ON st.[object_id] = sc.[object_id] AND st.is_ms_shipped = 0
        LEFT JOIN sys.masked_columns mc ON mc.[object_id] = sc.[object_id] AND mc.column_id = sc.column_id
        LEFT JOIN sys.column_encryption_keys cek ON cek.column_encryption_key_id = sc.column_encryption_key_id
       WHERE sc.[object_id] IN (SELECT OBJECT_ID(t.[Schema] + ''.'' + t.[Name]) FROM #Tables t)
       GROUP BY sc.[object_id], sc.column_id'

  RAISERROR('Detect Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ColumnChanges') IS NOT NULL DROP TABLE #ColumnChanges
  SELECT c.[Schema], c.[TableName], c.[ColumnName],
         -- For computed columns, only the expression is needed
         CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) <> ''
              THEN 'AS (' + ComputedExpression + ')' + CASE WHEN c.[Persisted] = 1 THEN ' PERSISTED' ELSE '' END
                                                    + CASE WHEN c.[Persisted] = 1 AND c.[NullableDeclared] = 0 THEN ' NOT NULL' ELSE '' END
              -- Otherwise we need to build the column definition
              ELSE op.[TypeOnly] +
                   -- ALTER COLUMN without COLLATE resets a character column to the database default, and fails (5074) when
                   -- the column is indexed, so a character column always names its collation: the declared one, the
                   -- database default for an empty declaration, or the live one under IGNORE.
                   CASE WHEN [Collation] NOT IN ('IGNORE', '') THEN ' COLLATE ' + [Collation]
                        WHEN NOT EXISTS (SELECT 1 FROM sys.types ty
                                          WHERE ty.user_type_id = ISNULL(TYPE_ID(RTRIM(LEFT([DataType], CHARINDEX('(', [DataType] + '(', CASE WHEN CHARINDEX(']', [DataType]) = 0 THEN 1 ELSE LEN([DataType]) - CHARINDEX(']', REVERSE([DataType])) + 1 END) - 1))), TYPE_ID(LOWER(RTRIM(LEFT([DataType], CHARINDEX('(', [DataType] + '(', CASE WHEN CHARINDEX(']', [DataType]) = 0 THEN 1 ELSE LEN([DataType]) - CHARINDEX(']', REVERSE([DataType])) + 1 END) - 1)) COLLATE Latin1_General_BIN2)))
                                            AND ty.collation_name IS NOT NULL AND ty.is_user_defined = 0) THEN ''
                        WHEN [Collation] = 'IGNORE' THEN ' COLLATE ' + ISNULL(ic.COLLATION_NAME, @v_DatabaseCollation)
                        ELSE ' COLLATE ' + @v_DatabaseCollation END +
                   -- After COLLATE and before NULL / NOT NULL, the one place ALTER COLUMN and ADD both take it.
                   CASE WHEN RTRIM(ISNULL([EncryptionType], 'NONE')) <> 'NONE'
                        THEN ' ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = ' + [EncryptionKey] + ', ENCRYPTION_TYPE = ' + [EncryptionType] + ', ALGORITHM = N''' + REPLACE([EncryptionAlgorithm], '''', '''''') + ''')'
                        ELSE '' END +
                   CASE WHEN [Sparse] = 1 THEN ' SPARSE' ELSE '' END +
                   CASE WHEN Nullable = 1 THEN ' NULL' ELSE ' NOT NULL' END
              END AS [ColumnScript],
         [SpecialColumnScript] = x.[OptionsBefore] + x.[OptionsAfter],
         -- Written into the definition change, which takes the mask off when it does not restate it. NULL for the inserts below.
         [MaskClause] = CASE WHEN d.[DefinitionChanged] = 1 AND [DataMaskFunction] <> '' AND RTRIM(ISNULL([ComputedExpression], '')) = ''
                             THEN ' MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''')' END,
         CAST(CASE WHEN cc.[definition] IS NOT NULL OR RTRIM(ISNULL([ComputedExpression], '')) <> ''
                     OR (ident.column_id IS NULL AND op.[IsIdentity] = 1) -- switching to identity... requires drop and recreate column
                     -- A column set cannot be altered in place (Microsoft docs: "The column set column cannot
                     -- be changed or renamed" -- ALTER COLUMN does not even accept the COLUMN_SET clause), so
                     -- toggling a column into/out of being one goes through drop+recreate like the identity
                     -- switch above. The recreate re-adds it via THIS proc's own "Add Missing Physical Columns"
                     -- step (below), reusing the same #Columns.[ColumnScript] expression the earlier, separate
                     -- MissingTableAndColumnQuench phase builds new columns from -- but the two phases run as
                     -- two SEPARATE statements in two SEPARATE proc calls (SchemaSmith.TableQuench.sql:24-25),
                     -- never batched together. Confirmed (not assumed): a genuinely-new sparse column declared
                     -- in the SAME quench as a conversion is already physically committed by
                     -- MissingTableAndColumnQuench.sql's "Add New Physical Columns" step BEFORE this proc even
                     -- starts, so by the time this drop+recreate's ADD runs, the table already has a sparse
                     -- column -- SQL Server rejects it ("... because the table already contains one or more
                     -- sparse columns"), the same restriction a table with sparse columns from a prior deploy
                     -- hits. This is a real limitation of the two-phase quench design, not pre-validated or
                     -- special-cased here -- see TableQuench_ColumnSetTests.cs for the covered/uncovered shapes.
                     OR sc.is_column_set <> [IsColumnSet]
                   THEN 1 ELSE 0 END AS BIT) AS MustDropAndRecreate,
         CAST(CASE WHEN (ident.column_id IS NOT NULL AND op.[IsIdentity] = 0
                        AND RTRIM(ISNULL([ComputedExpression], '')) = '') -- identity removal (data-preserving swap)
                    OR (ISNULL(cm.ExistingEncType, 'NONE') COLLATE DATABASE_DEFAULT <> [EncryptionType]) -- encryption change (data-preserving swap)
                    -- Another key or algorithm is an encryption change too, which the server cannot make; the guard below refuses it.
                    OR (ISNULL(cm.ExistingEncType, 'NONE') COLLATE DATABASE_DEFAULT <> 'NONE' AND [EncryptionType] <> 'NONE'
                        AND (ISNULL(cm.ExistingEncAlgo, '') COLLATE DATABASE_DEFAULT <> [EncryptionAlgorithm]
                             OR ISNULL(cm.ExistingEncKey, '') COLLATE DATABASE_DEFAULT <> SchemaSmith.fn_StripBracketWrapping([EncryptionKey])))
                   THEN 1 ELSE 0 END AS BIT) AS MustSwapColumn,
         CAST(0 AS BIT) AS DropOnly,
         d.[DefinitionChanged], d0.[TypeChanged], x.[OptionsBefore], x.[OptionsAfter],
         -- An ordinary column made computed keeps its values, and its default, until SQL Server accepts the expression (#929):
         -- ReplaceColumnsMadeComputed drops the one and adds the other together. A preview lists the drop here. No ELSE, so
         -- the column takes the NULL the inserts below leave.
         [DroppedWithTheAdd] = CAST(CASE WHEN @WhatIf = 0 AND RTRIM(ISNULL([ComputedExpression], '')) <> '' AND sc.is_computed = 0 THEN 1 END AS BIT)
    INTO #ColumnChanges
    FROM #Tables t WITH (NOLOCK)
    JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = t.[Schema] 
                                 AND c.[TableName] = t.[Name]
                                 AND c.[NewColumn] = 0
    -- The declared side is compared in the bracket-wrapped form the working set already stores, by
    -- wrapping the catalog's name instead of stripping ours. Calling a scalar function on the join
    -- predicate evaluates it per row and keeps the statement on a serial plan; wrapping the other side
    -- is the same comparison with none of that. Measured on a 1,783-table model: this procedure went
    -- from 35,540 ms to 20,413 ms on a no-op re-deploy, medians of three, ranges not overlapping.
    --
    -- COLLATE DATABASE_DEFAULT because the two sides come from different places: a temp table's columns
    -- take TEMPDB's collation while a catalog name carries the DATABASE's. The old form compared two
    -- database-collated values (the function returns one), so without this the change would work
    -- wherever those two collations happen to agree and fail where they do not.
    JOIN INFORMATION_SCHEMA.COLUMNS ic ON c.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.TABLE_SCHEMA)
                                                     AND c.[TableName] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.TABLE_NAME)
                                                     AND c.[ColumnName] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.COLUMN_NAME)
    JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(QUOTENAME(ic.TABLE_SCHEMA) + '.' + QUOTENAME(ic.TABLE_NAME)) AND sc.[name] = ic.COLUMN_NAME
    JOIN (SELECT CASE WHEN SCHEMA_NAME(st.[schema_id]) IN ('sys', 'dbo')
                      THEN '' ELSE SCHEMA_NAME(st.[schema_id]) + '.' END
                 -- #582: a system alias (sysname) is read as its base type, so it compares by what it stores. Only the
                 -- comparison folds it: a declared SYSNAME is still created as one. No other system type folds: vector is
                 -- listed as an alias of varbinary, but is a type of its own.
                 + CASE WHEN st.is_user_defined = 0 AND st.[name] = 'sysname' THEN TYPE_NAME(st.system_type_id) ELSE st.[name] END
                 -- No COLLATE here: the readers below name the binary one, and SQL Server before 2016 refuses a second,
                 -- different COLLATE over the first, through a derived table too (Msg 445).
                 AS USER_TYPE, st.user_type_id, st.is_user_defined
            FROM sys.types st) st ON st.user_type_id = sc.user_type_id
    LEFT JOIN sys.identity_columns ident ON ident.[Name] = COLUMN_NAME
                                                      AND ident.[object_id] = OBJECT_ID(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME))
    LEFT JOIN sys.computed_columns cc ON c.ColumnName COLLATE DATABASE_DEFAULT = QUOTENAME(cc.[name])
                                                   AND cc.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
    LEFT JOIN #ColMeta cm ON cm.[object_id] = sc.[object_id] AND cm.column_id = sc.column_id
    -- A user-defined type is compared by what it is, not how it is spelled: a declared name that resolves to the live
    -- column's type reads as the catalog's spelling ([sales-eu].[Code] and dbo.Code alike), and the options after it are
    -- compared as written. Comparing the text with its brackets stripped made [a].[b.c] and [a.b].[c] the same type.
    -- Every option is looked for after the name's last ], so a bracketed name holding one ([Row Identity]) is not cut short.
    CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.DataType) op
    CROSS APPLY (SELECT [AfterName] = CASE WHEN CHARINDEX(']', c.DataType) = 0 THEN 1 ELSE LEN(c.DataType) - CHARINDEX(']', REVERSE(c.DataType)) + 1 END) an
    CROSS APPLY (SELECT MIN(v.p) AS [NameEnd]
                   FROM (VALUES (NULLIF(CHARINDEX(' IDENTITY', UPPER(c.DataType COLLATE Latin1_General_BIN2), an.[AfterName]), 0)),
                                (NULLIF(CHARINDEX(' ROWGUIDCOL', UPPER(c.DataType COLLATE Latin1_General_BIN2), an.[AfterName]), 0)),
                                (NULLIF(CHARINDEX(' NOT FOR REPLICATION', UPPER(c.DataType COLLATE Latin1_General_BIN2), an.[AfterName]), 0)),
                                (NULLIF(CHARINDEX('(', c.DataType, an.[AfterName]), 0)),
                                (LEN(c.DataType) + 1)) v(p)) dn
    -- A typed XML column is compared by the collection it names, written the way the catalog side reads it, so
    -- XML(dbo.Notes) and XML([dbo].[Notes]) are one declaration. A name with no schema is the deploying user's default
    -- schema's, as the engine resolves it, and a schema that does not exist matches nothing.
    CROSS APPLY (SELECT [XmlType] = RTRIM(c.DataType)) xt
    CROSS APPLY (SELECT [XmlInner] = CASE WHEN sc.xml_collection_id <> 0 AND UPPER(LTRIM(xt.[XmlType]) COLLATE Latin1_General_BIN2) LIKE 'XML%(%)%'
                                          THEN LTRIM(RTRIM(SUBSTRING(xt.[XmlType], CHARINDEX('(', xt.[XmlType]) + 1,
                                                                     LEN(xt.[XmlType]) - CHARINDEX(')', REVERSE(xt.[XmlType])) - CHARINDEX('(', xt.[XmlType])))) END) xi
    CROSS APPLY (SELECT [XmlDocument] = CASE WHEN UPPER(xi.[XmlInner] COLLATE Latin1_General_BIN2) LIKE 'DOCUMENT %' THEN 1 ELSE 0 END,
                        [XmlName] = LTRIM(CASE WHEN UPPER(xi.[XmlInner] COLLATE Latin1_General_BIN2) LIKE 'DOCUMENT %' THEN SUBSTRING(xi.[XmlInner], 10, 4000)
                                               WHEN UPPER(xi.[XmlInner] COLLATE Latin1_General_BIN2) LIKE 'CONTENT %' THEN SUBSTRING(xi.[XmlInner], 9, 4000)
                                               ELSE xi.[XmlInner] END)) xn
    CROSS APPLY (SELECT [DeclaredType] = CASE WHEN st.is_user_defined = 1 AND TYPE_ID(RTRIM(LEFT(c.DataType, dn.[NameEnd] - 1))) = sc.user_type_id
                                              THEN st.USER_TYPE COLLATE Latin1_General_BIN2 + SUBSTRING(c.DataType, dn.[NameEnd], LEN(c.DataType))
                                              WHEN xn.[XmlName] IS NOT NULL AND xn.[XmlDocument] = sc.is_xml_document
                                                   AND EXISTS (SELECT 1 FROM sys.xml_schema_collections xc
                                                                WHERE xc.xml_collection_id = sc.xml_collection_id
                                                                  AND xc.[name] = PARSENAME(xn.[XmlName], 1)
                                                                  AND xc.[schema_id] = CASE WHEN PARSENAME(xn.[XmlName], 2) IS NULL THEN SCHEMA_ID()
                                                                                            ELSE SCHEMA_ID(PARSENAME(xn.[XmlName], 2)) END)
                                              THEN (SELECT 'XML(' + CASE WHEN sc.is_xml_document = 1 THEN 'DOCUMENT ' ELSE '' END
                                                           + QUOTENAME(SCHEMA_NAME(xc.[schema_id])) + '.' + QUOTENAME(xc.[name]) + ')'
                                                      FROM sys.xml_schema_collections xc WHERE xc.xml_collection_id = sc.xml_collection_id)
                                              ELSE c.DataType END) dt
    -- Of two identities the seed and increment are not compared here: no ALTER changes them (see #SeedsThatDiffer). The options
    -- are the end of both texts.
    CROSS APPLY (SELECT [Compared] = CASE WHEN ident.column_id IS NOT NULL AND op.[IsIdentity] = 1
                                          THEN LEFT(dt.[DeclaredType], LEN(dt.[DeclaredType]) - LEN(c.DataType) + LEN(op.[TypeOnly])) ELSE dt.[DeclaredType] END) dc
    -- The definition test first, then the column options around it, so the WHERE can ask for either (#510): a row
    -- exists when the definition differs or an option does (ROWGUIDCOL, NOT FOR REPLICATION, a mask), and
    -- [DefinitionChanged] says which, and [TypeChanged] whether the type itself differs (the CDC change-table check asks).
    -- An option-only change then neither re-states the definition nor counts as a change the CDC capture instance can
    -- see (#509): the option is compared on its own, and the type comparison ignores the two tokens that spell one.
    -- float32 is a vector's default base type, which the catalog side leaves out.
    CROSS APPLY (SELECT [TypeChanged] = CAST(CASE WHEN RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER((UPPER(USER_TYPE COLLATE Latin1_General_BIN2) + SchemaSmith.fn_ColumnTypeArguments(USER_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, ISNULL(NUMERIC_SCALE, sc.scale), DATETIME_PRECISION,
                                                     CASE WHEN sc.xml_collection_id <> 0
                                                          THEN (SELECT CASE WHEN sc.is_xml_document = 1 THEN 'DOCUMENT ' ELSE '' END + QUOTENAME(SCHEMA_NAME(xc.[schema_id])) + '.' + QUOTENAME(xc.[name]) + '' FROM sys.xml_schema_collections xc WHERE xc.xml_collection_id = sc.xml_collection_id)
                                                          END,
                                                     sc.is_rowguidcol) +
                                                CASE WHEN ident.column_id IS NOT NULL AND op.[IsIdentity] = 0
                                                     THEN ' IDENTITY(' + CONVERT(NVARCHAR(20), ident.seed_value) + ', ' + CONVERT(NVARCHAR(20), ident.increment_value) + ')' +
                                                          CASE WHEN ident.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END
                                                     ELSE '' END) COLLATE Latin1_General_BIN2), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'), ' ROWGUIDCOL', ''), ' NOT FOR REPLICATION', '')  <> REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(CASE WHEN UPPER(LTRIM(RTRIM(c.DataType)) COLLATE Latin1_General_BIN2) = 'SYSNAME' THEN 'NVARCHAR(128)' ELSE UPPER(dc.[Compared] COLLATE Latin1_General_BIN2) END, '(CONTENT ', '('), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), ',FLOAT32)', ')'), 'DECIMAL', 'NUMERIC'), ' ROWGUIDCOL', ''), ' NOT FOR REPLICATION', '') THEN 1 ELSE 0 END AS BIT)) d0
    CROSS APPLY (SELECT [DefinitionChanged] = CAST(CASE WHEN (d0.[TypeChanged] = 1
                  -- A computed column's nullability belongs to the engine unless the package states one: it is derivable from
                  -- the expression, and only a PERSISTED column can be declared NOT NULL at all. Comparing an OMITTED value
                  -- here re-added every such column on every deploy, and (once the emit side agreed with it) dropped an
                  -- existing nullable column and failed to put it back on a table whose rows made the expression NULL.
                  OR (CASE WHEN c.Nullable = 1 THEN 'YES' ELSE 'NO' END <> ic.IS_NULLABLE
                      AND (RTRIM(ISNULL(c.[ComputedExpression], '')) = ''
                           OR (c.[Persisted] = 1 AND c.[NullableDeclared] IS NOT NULL)))
                  OR (ISNULL(CASE WHEN cc.[definition] IS NULL THEN NULL ELSE SchemaSmith.fn_StripParenWrapping(cc.[definition]) END, '') <> ISNULL(c.ComputedExpression, '')
                      -- #242: same question as the check constraints. A computed column has no normalisation at all, so
                      -- every non-trivial expression was dropped and re-added on every deploy -- a table rewrite when
                      -- the column is PERSISTED.
                      AND SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'COLUMN', c.[ColumnName],
                            'computed', c.ComputedExpression, cc.[definition]) = 0)
                  OR ISNULL(cc.is_persisted, 0) <> ISNULL(c.[Persisted], 0))
                  OR sc.is_sparse <> [Sparse]
                  OR sc.is_column_set <> [IsColumnSet]
                  OR (c.[PaddingApplies] = 1 AND c.[AnsiPadding] IS NOT NULL AND sc.is_ansi_padded <> c.[AnsiPadding])
                  OR ([Collation] <> 'IGNORE' AND ISNULL(NULLIF(ic.COLLATION_NAME, @v_DatabaseCollation), '') COLLATE DATABASE_DEFAULT <> ISNULL(NULLIF([Collation], @v_DatabaseCollation), ''))
                  OR ISNULL(cm.ExistingEncType, 'NONE') COLLATE DATABASE_DEFAULT <> [EncryptionType]
                  OR (ISNULL(cm.ExistingEncType, 'NONE') COLLATE DATABASE_DEFAULT <> 'NONE' AND (ISNULL(cm.ExistingEncAlgo, '') COLLATE DATABASE_DEFAULT <> [EncryptionAlgorithm] OR ISNULL(cm.ExistingEncKey, '') COLLATE DATABASE_DEFAULT <> SchemaSmith.fn_StripBracketWrapping([EncryptionKey]))) THEN 1 ELSE 0 END AS BIT)) d
    -- Each option is its own ALTER COLUMN (two in one statement is a syntax error), split around the definition change:
    -- SQL Server will not alter a ROWGUIDCOL column, so the flag comes off before and goes back after; a definition
    -- change restates the declared mask itself ([MaskClause]), so a refused mask leaves the column as it was; NOT FOR
    -- REPLICATION survives the change and is toggled on its own. Probed on 2022.
    CROSS APPLY (SELECT
                   [OptionsBefore] =
                     CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) = ''
                          THEN CASE WHEN sc.is_rowguidcol = 1 AND (op.[IsRowGuidCol] = 0 OR d.[DefinitionChanged] = 1) THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' DROP ROWGUIDCOL;' + CHAR(13) + CHAR(10) ELSE '' END +
                               CASE WHEN op.[IsNotForReplication] = 0 AND ident.is_not_for_replication = 1 THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' DROP NOT FOR REPLICATION;' + CHAR(13) + CHAR(10) ELSE '' END +
                               CASE WHEN d.[DefinitionChanged] = 0 AND cm.ExistingMaskFn IS NOT NULL AND ([DataMaskFunction] = '' OR cm.ExistingMaskFn COLLATE DATABASE_DEFAULT <> [DataMaskFunction]) THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' DROP MASKED;' + CHAR(13) + CHAR(10) ELSE '' END
                          ELSE '' END,
                   [OptionsAfter] =
                     CASE WHEN RTRIM(ISNULL([ComputedExpression], '')) = ''
                          THEN CASE WHEN op.[IsRowGuidCol] = 1 AND (sc.is_rowguidcol = 0 OR d.[DefinitionChanged] = 1) THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' ADD ROWGUIDCOL;' + CHAR(13) + CHAR(10) ELSE '' END +
                               CASE WHEN op.[IsNotForReplication] = 1 AND ident.is_not_for_replication = 0 THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' ADD NOT FOR REPLICATION;' + CHAR(13) + CHAR(10) ELSE '' END +
                               CASE WHEN [DataMaskFunction] <> '' AND d.[DefinitionChanged] = 0 AND (cm.ExistingMaskFn IS NULL OR cm.ExistingMaskFn COLLATE DATABASE_DEFAULT <> [DataMaskFunction])
                                    THEN 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ALTER COLUMN ' + c.[ColumnName] + ' ADD MASKED WITH (FUNCTION = N''' + REPLACE([DataMaskFunction], '''', '''''') + ''');' + CHAR(13) + CHAR(10)
                                    ELSE '' END
                          ELSE '' END) x
    WHERE t.NewTable = 0
      AND (d.[DefinitionChanged] = 1 OR x.[OptionsBefore] + x.[OptionsAfter] <> '')
  
  -- ALTER COLUMN pads a char/varchar/binary/varbinary column whatever the session's ANSI_PADDING, so a column declared
  -- unpadded is replaced instead: added under ANSI_PADDING OFF, copied, and swapped in. A change carried by
  -- SpecialColumnScript (ADD/DROP MASKED, ROWGUIDCOL) is not a redefinition and stays in place.
  UPDATE cc
     SET MustSwapColumn = 1
    FROM #ColumnChanges cc
    JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
    WHERE c.[PaddingApplies] = 1 AND c.[AnsiPadding] = 0
      AND cc.MustDropAndRecreate = 0 AND cc.DropOnly = 0 AND RTRIM(cc.[SpecialColumnScript]) = ''

  RAISERROR('Detect Computed Columns Impacted by Other Column Changes', 10, 100) WITH NOWAIT
  INSERT #ColumnChanges ([Schema], [TableName], [ColumnName], [ColumnScript], [SpecialColumnScript], MustDropAndRecreate, MustSwapColumn, [DropOnly], [DefinitionChanged], [TypeChanged], [OptionsBefore], [OptionsAfter])
    -- An unchanged computed column that reads a column being altered has to come off first: SQL Server refuses the
    -- ALTER COLUMN while anything accesses the column (5074). It is dropped and added back by the computed-column
    -- passes below. Dependencies come from sys.sql_expression_dependencies, which names the exact column a computed
    -- column reads; matching the expression text by LIKE also caught a column whose name contains the changed one.
    -- DISTINCT because one computed column can read several changed columns.
    SELECT DISTINCT c.[Schema], c.[TableName], c.[ColumnName],
           [ColumnScript] = 'AS (' + ComputedExpression + ')' + CASE WHEN c.[Persisted] = 1 THEN ' PERSISTED' ELSE '' END
                                                              + CASE WHEN c.[Persisted] = 1 AND c.[NullableDeclared] = 0 THEN ' NOT NULL' ELSE '' END,
           [SpecialColumnScript] = '',
           MustDropAndRecreate = CAST(1 AS BIT), MustSwapColumn = CAST(0 AS BIT), [DropOnly] = CAST(0 AS BIT), [DefinitionChanged] = CAST(1 AS BIT), [TypeChanged] = CAST(0 AS BIT), [OptionsBefore] = '', [OptionsAfter] = ''
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN sys.columns changed ON changed.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                              AND QUOTENAME(changed.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
      JOIN sys.sql_expression_dependencies d ON d.referencing_id = changed.[object_id]
                                            AND d.referenced_id = changed.[object_id]
                                            AND d.referenced_minor_id = changed.column_id
                                            AND d.referencing_minor_id > 0
      JOIN sys.computed_columns sc ON sc.[object_id] = changed.[object_id] AND sc.column_id = d.referencing_minor_id
      JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema]
                                   AND c.[TableName] = cc.[TableName]
                                   AND c.[ColumnName] = QUOTENAME(sc.[name]) COLLATE DATABASE_DEFAULT
      WHERE NOT EXISTS (SELECT * FROM #ColumnChanges cc2 WITH (NOLOCK) WHERE cc2.[Schema] = c.[Schema] AND cc2.[TableName] = c.[TableName] AND cc2.[ColumnName] = c.[ColumnName])
        -- An option-only change (#509) leaves a computed column in place, except a mask: SQL Server refuses ADD MASKED
        -- while a computed column reads the column (4922), and takes NOT FOR REPLICATION or ROWGUIDCOL on or off under it.
        AND (cc.[DefinitionChanged] = 1 OR cc.[SpecialColumnScript] LIKE '%MASKED%')

  -- Engine-owned columns must never be considered for a drop. They exist because the table is a node or
  -- edge table, not because anything declared them, so the drop-by-absence pass would otherwise try to
  -- remove every one on the SECOND deploy -- and SQL Server refuses with "Internal graph columns cannot
  -- be altered", which turns an unchanged package into a failing one.
  --
  -- sys.columns.graph_type is 2017+, so it is staged behind a version guard rather than referenced
  -- statically: this proc body is kindled for the XML tier too, which reaches older servers. Empty below
  -- 2017, where graph tables cannot exist.
  IF OBJECT_ID('tempdb..#EngineOwnedColumns') IS NOT NULL DROP TABLE #EngineOwnedColumns
  CREATE TABLE #EngineOwnedColumns (TableSchema NVARCHAR(256) COLLATE DATABASE_DEFAULT, TableName NVARCHAR(256) COLLATE DATABASE_DEFAULT, ColumnName NVARCHAR(256) COLLATE DATABASE_DEFAULT)
  IF SchemaSmith.fn_ServerMajorVersion() >= 14
    EXEC sp_executesql N'
      INSERT INTO #EngineOwnedColumns (TableSchema, TableName, ColumnName)
        SELECT SCHEMA_NAME(st.[schema_id]), st.[name], c.[name]
          FROM sys.columns c
          JOIN sys.tables st ON st.[object_id] = c.[object_id]
         WHERE c.graph_type IS NOT NULL
            -- Ledger''s generated columns (AS_TRANSACTION_ID_START/END, AS_SEQUENCE_NUMBER_START/END)
            -- are engine-owned in the same way and hit the same failure: SQL Server refuses to drop
            -- them, so an unchanged package fails on its second deploy. Identified by
            -- generated_always_type rather than by name -- the type codes are what actually mean it.
            OR c.generated_always_type IN (7, 8, 9, 10)'
  -- A column dropped from a ledger table is retained by the engine (MSSQL_DroppedLedgerColumn_<name>_<guid>) and can
  -- never be dropped again. The flag is 2022+, so it gets its own guard.
  IF SchemaSmith.fn_ServerMajorVersion() >= 16
    EXEC sp_executesql N'
      INSERT INTO #EngineOwnedColumns (TableSchema, TableName, ColumnName)
        SELECT SCHEMA_NAME(st.[schema_id]), st.[name], c.[name]
          FROM sys.columns c
          JOIN sys.tables st ON st.[object_id] = c.[object_id]
         WHERE c.is_dropped_ledger_column = 1'

  RAISERROR('Detect Column Drops', 10, 100) WITH NOWAIT
  INSERT #ColumnChanges ([Schema], [TableName], [ColumnName], [ColumnScript], [SpecialColumnScript], MustDropAndRecreate, MustSwapColumn, [DropOnly], [DefinitionChanged], [TypeChanged], [OptionsBefore], [OptionsAfter])
    SELECT t.[Schema], [TableName] = t.[Name], [ColumnName] = QUOTENAME(COLUMN_NAME), '', '', 0, 0, 1, 1, 0, '', ''
      FROM #Tables t WITH (NOLOCK)
      JOIN INFORMATION_SCHEMA.COLUMNS ON t.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(TABLE_SCHEMA)
                                                   AND t.[Name] COLLATE DATABASE_DEFAULT = QUOTENAME(TABLE_NAME) 
      WHERE NOT EXISTS (SELECT * 
                          FROM #Columns c WITH (NOLOCK)
                          WHERE c.[Schema] = t.[Schema]
                            AND c.[TableName] = t.[Name]
                            AND c.[ColumnName] COLLATE DATABASE_DEFAULT = QUOTENAME(COLUMN_NAME))
        -- A temporal table's period columns belong to the engine whatever they are called; keying this on the names
        -- ValidFrom/ValidTo dropped custom-named ones, which the engine refuses. COLUMNPROPERTY is NULL before 2016.
        AND NOT (t.IsTemporal = 1 AND COLUMNPROPERTY(OBJECT_ID(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME)), COLUMN_NAME, 'GeneratedAlwaysType') IN (1, 2))
        AND NOT EXISTS (SELECT 1 FROM #EngineOwnedColumns g WITH (NOLOCK)
                         WHERE g.TableSchema = TABLE_SCHEMA COLLATE DATABASE_DEFAULT AND g.TableName = TABLE_NAME COLLATE DATABASE_DEFAULT
                           AND g.ColumnName = COLUMN_NAME COLLATE DATABASE_DEFAULT)

  -- #358: A DropOnly column whose drop is SUPPRESSED (env PreventDrop forces
  -- @DropColumnsRemovedFromProduct = 0, or the per-table cascade opts out) survives -- so its
  -- dependent objects (index / statistics / FK / default / check) must survive with it. Collect those
  -- columns and exclude them from the dependent-cleanup passes below, which otherwise clear the way for
  -- a column drop that never happens. Genuinely-modified columns (DropOnly = 0) are never listed here,
  -- so their transient drop-and-recreate cleanup is untouched.
  RAISERROR('Identify suppressed column drops whose dependents must be retained', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SuppressedColumnDrops') IS NOT NULL DROP TABLE #SuppressedColumnDrops
  SELECT cc.[Schema], cc.[TableName], cc.[ColumnName]
    INTO #SuppressedColumnDrops
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
    WHERE cc.DropOnly = 1
      AND (@DropColumnsRemovedFromProduct = 0 OR ISNULL(t.[DropColumnsRemovedFromProduct], 1) = 0)

  -- The same dependent-cleanup passes also skip an option-only change (#509, [DefinitionChanged] = 0): NOT FOR REPLICATION,
  -- ROWGUIDCOL and a mask are metadata SQL Server changes under every index, statistic, foreign key, default, check and
  -- fulltext index over the column (probed on 2022), so dropping them would only re-create them. The two dependents a
  -- MASK cannot keep are a computed column and a schema-bound module reading the column, handled where each is collected.

  ----------------------------------------------------------------------------------------------------
  -- THE REBUILD DECISION POINT.
  --
  -- WHY HERE. Column-change detection finished one statement above: #ColumnChanges holds every
  -- modification and every by-absence drop, and #SuppressedColumnDrops names the drops this run will NOT
  -- perform. And nothing has yet touched a table that is STILL DECLARED: everything executed above this
  -- line either turns off temporal tracking for a table no longer declared temporal or drops a table that
  -- left the product entirely. The very next EXEC -- the foreign-key capture and drop immediately below --
  -- is where this procedure starts dismantling the dependent objects OF a declared table, and a rebuild
  -- drops all of those wholesale anyway. A rebuild inheriting a half-dismantled table would have
  -- RebuildTable's pre-rebuild refusals reasoning about a live state that no longer matches the declared
  -- file, so "before the ALTER phases" is the wrong boundary and this one is the right one. Renames land
  -- earlier still, in MissingTableAndColumnQuench, which matters: RebuildTable refuses outright while a
  -- table or column rename is pending, because the copy matches columns by their CURRENT name.
  --
  -- OPT-IN BY CONSTRUCTION, but for a column that gains an identity (#IdentityGained), whose values only a rebuild keeps.
  -- The rest of #RebuildElection is built by a WHERE that only an explicit ALWAYS/THRESHOLD,
  -- or an explicit OnOrderMismatch, can satisfy. A package with no RebuildPolicy anywhere resolves to the
  -- domain object's NEVER default with OnOrderMismatch false
  -- at every level, elects nothing, and this whole block is a no-op: no rebuild, no statement, nothing
  -- added to the run. A rebuild moves user data, so a table that did not ask for one must never get one,
  -- and that has to be structurally true rather than true because the conditions happen not to match.
  --
  -- WHOLE-OBJECT RESOLUTION. [RebuildPolicySpecified] picks WHICH policy applies -- the table's own, or
  -- the resolved upper-tier one passed in -- and then every field comes from that ONE policy. Never a
  -- per-field COALESCE: a table declaring only { "Mode": "ALWAYS" } must not inherit a product's
  -- Threshold. Mirrors ProductQuench.ResolveCascadedPolicy, which collapses the three upper tiers the
  -- same way before this procedure is called.
  ----------------------------------------------------------------------------------------------------

  ----------------------------------------------------------------------------------------------------
  -- COLUMN-ORDER DRIFT, the input to the OnOrderMismatch trigger.
  --
  -- SQL Server cannot reorder existing columns in place (MySQL and MariaDB can, under OnlineApply), so a rebuild is
  -- the only mechanism that can converge a table whose columns are in the wrong order. This pass names the tables
  -- where that is true.
  --
  -- DECLARED ORDER IS [_RowId], because that is what RebuildTable orders the shadow's CREATE by. Detection
  -- and repair MUST read the declared order off the same column: if this pass elected on one definition of
  -- "declared order" and the rebuild produced another, the table would be re-elected on every subsequent
  -- deploy and rebuilt forever -- which on this feature means copying every row of the table, every deploy.
  --
  -- THE COMPARISON IS RELATIVE, NEVER ABSOLUTE. #DeclaredColumnOrder pairs each column’s declared position
  -- with its live ORDINAL_POSITION, and the mismatch test below looks only for an INVERSION -- two columns
  -- whose declared order disagrees with their live order. Comparing the two positions for EQUALITY would be
  -- wrong, and the reason is engine-specific rather than universal (measured 2026-08-27):
  --   * PostgreSQL’s information_schema.ordinal_position is attnum and KEEPS the gap left by every column
  --     ever dropped. A correctly-ordered table that has ever lost a column would show declared 2 against
  --     live 3 and be rebuilt on every single deploy -- the infinite-rebuild trap, and on this feature that
  --     means moving every row of the table every time.
  --   * SQL Server’s INFORMATION_SCHEMA.ORDINAL_POSITION RENUMBERS, so the gap is invisible here. It is
  --     sys.columns.column_id that retains it -- which this query deliberately does not read.
  --   * MySQL renumbers contiguously and never exposes a gap either.
  -- An inversion test never reads a position’s value, only two positions’ order, so a uniform shift by any
  -- number of gaps is invisible to it on every engine and only genuine drift is detected. Writing it this
  -- way means the three engines need no per-engine branch.
  --
  -- THE COMPARED SET IS THE INTERSECTION, which the join produces by construction.
  --   * Declared AND live -- compared. This is the real question.
  --   * Live but NOT declared -- excluded, because it has no declared position to compare. These are the
  --     columns this run drops by absence (a table RETAINING one cannot reach the election at all: the
  --     #SuppressedColumnDrops guard below excludes it), so they will not exist after the run and must not
  --     drag a correctly-ordered table into a rebuild. Including them would re-elect any table with a
  --     retained column forever -- the same infinite loop from the other direction.
  --   * Declared but NOT live -- cannot occur here: MissingTableAndColumnQuench added it earlier in the
  --     same run, so by this line it is live and the join finds it. It needs no special case, and the
  --     comparison is simply over the live set. Note this makes a NEW column in a mid-file position a
  --     genuine mismatch, correctly: the ADD appended it to the end, and only a rebuild can move it.
  ----------------------------------------------------------------------------------------------------
  RAISERROR('Detect declared-vs-deployed column order drift', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#DeclaredColumnOrder') IS NOT NULL DROP TABLE #DeclaredColumnOrder
  SELECT c.[Schema], c.[TableName], c.[ColumnName], [DeclaredPos] = c.[_RowId], [LivePos] = ic.ORDINAL_POSITION
    INTO #DeclaredColumnOrder
    FROM #Columns c WITH (NOLOCK)
    JOIN INFORMATION_SCHEMA.COLUMNS ic
      ON c.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.TABLE_SCHEMA)
     AND c.[TableName] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.TABLE_NAME)
     AND c.[ColumnName] COLLATE DATABASE_DEFAULT = QUOTENAME(ic.COLUMN_NAME)

  IF OBJECT_ID('tempdb..#RebuildOrderMismatch') IS NOT NULL DROP TABLE #RebuildOrderMismatch
  SELECT DISTINCT a.[Schema], a.[TableName]
    INTO #RebuildOrderMismatch
    FROM #DeclaredColumnOrder a WITH (NOLOCK)
    JOIN #DeclaredColumnOrder b WITH (NOLOCK) ON b.[Schema] = a.[Schema]
                                             AND b.[TableName] = a.[TableName]
    WHERE a.[DeclaredPos] < b.[DeclaredPos]
      AND a.[LivePos] > b.[LivePos]

  -- A column this run would swap, or drop and add back -- an identity removal, an encryption change, a column
  -- declared unpadded, a column set or computed column -- can only come back at the END of the table, so when the
  -- package declares another column after it the result is the drift the inversion test above finds on the NEXT
  -- deploy. Counting the pending move now lets OnOrderMismatch rebuild in THIS deploy, with the column where it is
  -- declared, instead of moving it and rebuilding next time. Nothing changes without OnOrderMismatch: the move runs
  -- and the column goes to the end, as documented. SQL Server only -- the other engines alter every such change in
  -- place. A trailing column that is itself moving is not counted as "after", so moves confined to the tail elect
  -- nothing.
  INSERT INTO #RebuildOrderMismatch ([Schema], [TableName])
  SELECT DISTINCT cc.[Schema], cc.[TableName]
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN #DeclaredColumnOrder moved WITH (NOLOCK)
      ON moved.[Schema] = cc.[Schema] AND moved.[TableName] = cc.[TableName] AND moved.[ColumnName] = cc.[ColumnName]
   WHERE cc.[DropOnly] = 0
     AND (cc.MustSwapColumn = 1 OR cc.MustDropAndRecreate = 1)
     AND EXISTS (SELECT 1 FROM #DeclaredColumnOrder later WITH (NOLOCK)
                  WHERE later.[Schema] = cc.[Schema] AND later.[TableName] = cc.[TableName]
                    AND later.[DeclaredPos] > moved.[DeclaredPos]
                    AND NOT EXISTS (SELECT 1 FROM #ColumnChanges tail WITH (NOLOCK)
                                     WHERE tail.[Schema] = later.[Schema] AND tail.[TableName] = later.[TableName]
                                       AND tail.[ColumnName] = later.[ColumnName] AND tail.[DropOnly] = 0
                                       AND (tail.MustSwapColumn = 1 OR tail.MustDropAndRecreate = 1)))
     AND NOT EXISTS (SELECT 1 FROM #RebuildOrderMismatch m WHERE m.[Schema] = cc.[Schema] AND m.[TableName] = cc.[TableName])

  -- Every refusal before the first drop (#511). A refused deploy used to leave behind whatever the steps before the
  -- refusal had already dropped -- the primary keys and indexes over the changing columns, foreign keys the package no
  -- longer declares, full-text indexes -- until a later deploy succeeded. Everything a refusal needs is known once the
  -- column changes are detected, so every check that can end the deploy runs here and the steps below only change things.
  RAISERROR('Verify CDC Capture-Instance Headroom For Tables With Column Changes', 10, 100) WITH NOWAIT
  -- CDC deliberately stays ON through the column work. Disabling it here used to drop the capture
  -- instance outright, discarding every captured change a downstream reader had not yet consumed.
  -- A second instance is created after the column work instead (rotation), and SQL Server permits
  -- only two per table -- so refuse up front rather than failing partway through the column work.
  -- A declared CdcFilegroup the newest capture instance is not on is a rotation reason too (#417): it can only be
  -- honoured by a new instance, and a new instance is exactly what a column change already creates. The same
  -- ceiling applies, for the same reason. So is a declared CdcSupportsNetChanges the newest instance does not have (#426):
  -- SQL Server fixes it per capture instance and cannot alter it in place. And so is a declared CdcIndexName the newest
  -- instance does not identify rows by: the index may be created by this deploy, and CdcQuench runs after it exists.
  -- TableQuench owns #CdcRotate: the rotation itself runs in SchemaSmith.CdcQuench, after every column exists.
  IF OBJECT_ID('tempdb..#CdcRotate') IS NULL
    {{CdcRotateTable}}
  -- Likewise the computed columns dropped below: PutBackComputedColumns reads them when the run fails before the add.
  IF OBJECT_ID('tempdb..#DroppedComputedColumns') IS NULL
    {{DroppedComputedColumnsTable}}
  IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  BEGIN
    DECLARE @v_DefaultFilegroup SYSNAME = (SELECT [name] FROM sys.filegroups WHERE is_default = 1)

    IF OBJECT_ID('tempdb..#CdcCandidates') IS NOT NULL DROP TABLE #CdcCandidates
    SELECT t.[Schema], t.[Name],
           Instances = (SELECT COUNT(*) FROM cdc.change_tables c WITH (NOLOCK) WHERE c.source_object_id = st.[object_id]),
           newest.capture_instance AS NewestInstance,
           -- The catalog reports NULL for "the default filegroup"; resolve it so a comparison never passes on NULL.
           ISNULL(newest.filegroup_name, @v_DefaultFilegroup) AS NewestFilegroup,
           newest.filegroup_name AS NewestFilegroupRaw,
           SchemaSmith.fn_StripBracketWrapping(t.CdcFilegroup) AS DeclaredFilegroup,
           newest.supports_net_changes AS NewestNetChanges,
           t.CdcSupportsNetChanges AS DeclaredNetChanges,
           newest.index_name AS NewestIndexName,
           SchemaSmith.fn_StripBracketWrapping(t.CdcIndexName) AS DeclaredIndexName,
           -- Only a change the capture instance cannot follow rotates (#509): a new stored column, or a column replaced rather than
           -- altered (an identity, column-set or padding change), whose new position the instance does not record. A column
           -- altered in place is carried into the change table by SQL Server itself, a dropped column stays in it as NULL, a
           -- computed column captures NULL whatever its expression, and an option (NOT FOR REPLICATION, ROWGUIDCOL, a mask)
           -- is not captured at all -- so none of those rotates or is refused at the ceiling. Probed on 2017 and 2022.
           ColumnChange = CONVERT(BIT, CASE WHEN EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                                                          WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.[DefinitionChanged] = 1
                                                            AND (cc.MustDropAndRecreate = 1 OR cc.MustSwapColumn = 1) AND cc.[ColumnScript] NOT LIKE 'AS (%')
                                              OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1
                                                                                                  AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '')
                                            THEN 1 ELSE 0 END)
      INTO #CdcCandidates
      FROM #Tables t WITH (NOLOCK)
      JOIN sys.tables st ON st.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
      CROSS APPLY (SELECT TOP 1 ct.capture_instance, ct.filegroup_name, ct.supports_net_changes, ct.index_name
                     FROM cdc.change_tables ct WITH (NOLOCK)
                    WHERE ct.source_object_id = st.[object_id]
                    ORDER BY ct.create_date DESC, ct.[object_id] DESC) newest
      WHERE st.is_tracked_by_cdc = 1 AND t.EnableCDC = 1

    -- Unset means unmanaged: only a DECLARED filegroup can mismatch.
    INSERT #CdcRotate ([Schema], [TableName], OldCaptureInstance, NewFilegroup, NewNetChanges, NewIndexName, Reason)
      SELECT [Schema], [Name], NewestInstance,
             -- A rotation keeps the filegroup it is not told to change: the declared one, else where the old
             -- instance already is. Omitting it (the pre-#417 behaviour) moved a DBA-placed instance to the default.
             COALESCE(DeclaredFilegroup, NewestFilegroupRaw),
             -- The same for net changes: the declared value, else the old instance's own (#426).
             COALESCE(DeclaredNetChanges, NewestNetChanges),
             -- And the index rows are identified by: the declared one, else the old instance's own.
             COALESCE(DeclaredIndexName, NewestIndexName),
             CASE WHEN ColumnChange = 1 THEN 'column'
                  WHEN DeclaredFilegroup IS NOT NULL AND DeclaredFilegroup <> NewestFilegroup THEN 'filegroup'
                  WHEN DeclaredNetChanges IS NOT NULL AND DeclaredNetChanges <> NewestNetChanges THEN 'netchanges'
                  ELSE 'index' END
        FROM #CdcCandidates
       WHERE Instances = 1
         AND (ColumnChange = 1 OR (DeclaredFilegroup IS NOT NULL AND DeclaredFilegroup <> NewestFilegroup)
              OR (DeclaredNetChanges IS NOT NULL AND DeclaredNetChanges <> NewestNetChanges)
              OR (DeclaredIndexName IS NOT NULL AND DeclaredIndexName <> ISNULL(NewestIndexName, '')))

    DECLARE @v_CdcAtCeiling NVARCHAR(MAX) =
      STUFF((SELECT ', ' + [Schema] + '.' + [Name]
               FROM #CdcCandidates
              WHERE Instances >= 2
                AND (ColumnChange = 1 OR (DeclaredFilegroup IS NOT NULL AND DeclaredFilegroup <> NewestFilegroup)
                     OR (DeclaredNetChanges IS NOT NULL AND DeclaredNetChanges <> NewestNetChanges)
                     OR (DeclaredIndexName IS NOT NULL AND DeclaredIndexName <> ISNULL(NewestIndexName, '')))
               FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_CdcAtCeiling IS NOT NULL
      RAISERROR('CDC capture-instance limit reached on: %s. SQL Server permits two capture instances per table and both are already in use, so this column, CdcFilegroup, CdcSupportsNetChanges or CdcIndexName change cannot rotate without discarding change history. Drain the older instance on each listed table and drop it (EXEC sys.sp_cdc_disable_table @source_schema = N''<schema>'', @source_name = N''<table>'', @capture_instance = N''<name>''), then re-run.', 16, 1, @v_CdcAtCeiling)
  END

  -- SQL Server applies a column's type change to every change table that captures it -- in the capture job, after the
  -- fact, a retired instance's included -- and a change the change table's values do not fit (a narrowing over longer
  -- history) fails there and stops capture for the whole database until that instance is dropped (#518). A rotation does
  -- not avoid it: the old instance gets the same ALTER. So each in-place type change on a captured column is tried
  -- against the change tables first, the way the capture job will apply it, and refused before anything changes.
  -- Probed on 2017 and 2022. ALTER COLUMN's conversion errors are an INSERT's, not a CONVERT's (which truncates in
  -- silence), hence the table variable.
  RAISERROR('Verify CDC Change Tables Can Take Each Column Type Change', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
  BEGIN
    DECLARE @v_FitSchema NVARCHAR(256), @v_FitTable NVARCHAR(256), @v_FitColumn NVARCHAR(256), @v_FitType NVARCHAR(MAX),
            @v_FitInstance SYSNAME, @v_FitChangeTable NVARCHAR(600), @v_FitError NVARCHAR(MAX), @v_FitSQL NVARCHAR(MAX),
            @v_FitLongest BIGINT
    -- Staged first, for the same reason as the swap cursor's padding read: a cursor over the caller's #Tables recompiles.
    IF OBJECT_ID('tempdb..#CdcFitProbes') IS NOT NULL DROP TABLE #CdcFitProbes
    SELECT cc.[Schema], cc.[TableName], cc.[ColumnName], [FitType] = REPLACE(REPLACE(cc.[ColumnScript], ' SPARSE', ''), ' NOT NULL', ' NULL'),
           [CaptureInstance] = ct.capture_instance, [ChangeTable] = QUOTENAME(OBJECT_SCHEMA_NAME(ct.[object_id])) + '.' + QUOTENAME(OBJECT_NAME(ct.[object_id]))
      INTO #CdcFitProbes
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
      JOIN sys.tables st ON st.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
      JOIN cdc.change_tables ct WITH (NOLOCK) ON ct.source_object_id = st.[object_id]
      JOIN cdc.captured_columns cap WITH (NOLOCK) ON cap.[object_id] = ct.[object_id]
                                                 AND cap.column_name = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT
     WHERE cc.[TypeChanged] = 1 AND cc.MustDropAndRecreate = 0 AND cc.MustSwapColumn = 0 AND cc.[DropOnly] = 0
       AND cc.[ColumnScript] NOT LIKE '%ENCRYPTED WITH%'
       AND ISNULL(t.EnableCDC, 1) = 1
    DECLARE fit_cur CURSOR LOCAL FAST_FORWARD FOR
      SELECT [Schema], [TableName], [ColumnName], [FitType], [CaptureInstance], [ChangeTable]
        FROM #CdcFitProbes WITH (NOLOCK)
       ORDER BY [Schema], [TableName], [ColumnName], [CaptureInstance]
    OPEN fit_cur
    FETCH NEXT FROM fit_cur INTO @v_FitSchema, @v_FitTable, @v_FitColumn, @v_FitType, @v_FitInstance, @v_FitChangeTable
    WHILE @@FETCH_STATUS = 0 AND @v_FitError IS NULL
    BEGIN
      SET @v_FitSQL = N'DECLARE @fit TABLE ([v] ' + @v_FitType + N'); INSERT @fit ([v]) SELECT ' + @v_FitColumn + N' FROM ' + @v_FitChangeTable + N' WITH (NOLOCK) WHERE ' + @v_FitColumn + N' IS NOT NULL'
      BEGIN TRY
        EXEC sp_executesql @v_FitSQL
      END TRY
      BEGIN CATCH
        SET @v_FitError = ERROR_MESSAGE()
        -- A truncation error names the probe's own table variable, so say how long the longest stored value is instead.
        IF ERROR_NUMBER() IN (2628, 8152)
        BEGIN
          SET @v_FitSQL = N'SELECT @l = MAX(' + CASE WHEN @v_FitType LIKE '%BINARY%' THEN N'DATALENGTH(' ELSE N'LEN(' END + @v_FitColumn + N')) FROM ' + @v_FitChangeTable + N' WITH (NOLOCK)'
          -- LEN takes no text or ntext; for those the engine's own message stands.
          BEGIN TRY
            EXEC sp_executesql @v_FitSQL, N'@l BIGINT OUTPUT', @l = @v_FitLongest OUTPUT
            SET @v_FitError = 'the longest is ' + CONVERT(NVARCHAR(20), @v_FitLongest) + CASE WHEN @v_FitType LIKE '%BINARY%' THEN ' bytes' ELSE ' characters' END
          END TRY
          BEGIN CATCH
            SET @v_FitLongest = NULL
          END CATCH
        END
      END CATCH
      IF @v_FitError IS NULL
        FETCH NEXT FROM fit_cur INTO @v_FitSchema, @v_FitTable, @v_FitColumn, @v_FitType, @v_FitInstance, @v_FitChangeTable
    END
    CLOSE fit_cur
    DEALLOCATE fit_cur
    IF @v_FitError IS NOT NULL
    BEGIN
      DECLARE @v_FitSchemaBare NVARCHAR(256) = SchemaSmith.fn_StripBracketWrapping(@v_FitSchema), @v_FitTableBare NVARCHAR(256) = SchemaSmith.fn_StripBracketWrapping(@v_FitTable)
      RAISERROR('CDC capture would stop on %s.%s: the change to column %s (%s) cannot be applied to change table %s of capture instance %s, which holds values the new type does not take (%s). SQL Server applies a column type change to every change table that captures the column, and the capture job for the whole database fails until it can. No existing column has been altered; earlier steps of the deploy (new tables and columns, renames, Before scripts) may have run. Drain that instance and drop it (EXEC sys.sp_cdc_disable_table @source_schema = N''%s'', @source_name = N''%s'', @capture_instance = N''%s''), then re-run.', 16, 1,
                @v_FitSchema, @v_FitTable, @v_FitColumn, @v_FitType, @v_FitChangeTable, @v_FitInstance, @v_FitError, @v_FitSchemaBare, @v_FitTableBare, @v_FitInstance)
    END
  END

  -- Always Encrypted changes on an existing column cannot be performed server-side on a standard (non-enclave)
  -- deployment: the server holds no Column Master Key and cannot re-encrypt data. Refused in WhatIf too, so the
  -- impossibility is visible in a preview. The operator uses the Before/After full-table rebuild instead. Either way
  -- round: to an encrypted column, or from one, which the server cannot decrypt any more than it can encrypt.
  IF EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.MustSwapColumn = 1 AND (cc.[ColumnScript] LIKE '%ENCRYPTED WITH%'
                                OR EXISTS (SELECT 1 FROM #ColMeta cm WITH (NOLOCK) JOIN sys.columns sc ON sc.[object_id] = cm.[object_id] AND sc.column_id = cm.column_id
                                            WHERE cm.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND sc.[name] = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
                                              AND ISNULL(cm.ExistingEncType, 'NONE') <> 'NONE')))
  BEGIN
    DECLARE @v_AeSchema NVARCHAR(256), @v_AeTable NVARCHAR(256), @v_AeColumn NVARCHAR(256)
    SELECT TOP 1 @v_AeSchema = cc.[Schema], @v_AeTable = cc.[TableName], @v_AeColumn = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
      FROM #ColumnChanges cc WITH (NOLOCK)
      WHERE cc.MustSwapColumn = 1 AND (cc.[ColumnScript] LIKE '%ENCRYPTED WITH%'
                                OR EXISTS (SELECT 1 FROM #ColMeta cm WITH (NOLOCK) JOIN sys.columns sc ON sc.[object_id] = cm.[object_id] AND sc.column_id = cm.column_id
                                            WHERE cm.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND sc.[name] = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
                                              AND ISNULL(cm.ExistingEncType, 'NONE') <> 'NONE'))
      ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName]
    RAISERROR('Always Encrypted: in-place encryption change on %s.%s.[%s] cannot be performed on a standard (non-enclave) server. Use Before/After migration scripts to rebuild the table with the target encryption settings and copy data client-side over a Column Encryption Setting=Enabled connection.', 16, 1, @v_AeSchema, @v_AeTable, @v_AeColumn)
  END

  -- SQL Server gives no existing column an identity, and adding one again numbers the rows afresh, so a column that holds
  -- values gets it in a rebuild, which copies them. One without a value, in an empty table or not, is numbered.
  IF OBJECT_ID('tempdb..#IdentityGained') IS NOT NULL DROP TABLE #IdentityGained
  SELECT cc.[Schema], cc.[TableName], cc.[ColumnName], [HasValues] = CAST(1 AS BIT), [HasNulls] = CAST(0 AS BIT)
    INTO #IdentityGained
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
    CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
    JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(sc.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
   WHERE cc.[MustDropAndRecreate] = 1 AND cc.[DropOnly] = 0 AND op.[IsIdentity] = 1 AND RTRIM(ISNULL(c.[ComputedExpression], '')) = ''
     AND sc.is_identity = 0 AND sc.is_computed = 0
  IF EXISTS (SELECT 1 FROM #IdentityGained)
  BEGIN
    DECLARE @v_GainSchema NVARCHAR(500), @v_GainTable NVARCHAR(500), @v_GainColumn NVARCHAR(500), @v_GainSql NVARCHAR(MAX),
            @v_GainRows BIGINT, @v_GainValues BIGINT, @v_GainStored BIGINT, @v_GainKept NVARCHAR(500)
    DECLARE gain_cursor CURSOR LOCAL STATIC FOR SELECT [Schema], [TableName], [ColumnName] FROM #IdentityGained
    OPEN gain_cursor
    FETCH NEXT FROM gain_cursor INTO @v_GainSchema, @v_GainTable, @v_GainColumn
    WHILE @@FETCH_STATUS = 0
    BEGIN
      SELECT @v_GainRows = NULL, @v_GainValues = NULL
      SELECT @v_GainStored = SUM(p.[rows]) FROM sys.partitions p WHERE p.[object_id] = OBJECT_ID(@v_GainSchema + '.' + @v_GainTable) AND p.index_id < 2
      -- An account that may not read the table, or from which a policy hides rows, cannot say that there are no values.
      SET @v_GainSql = N'SELECT @r = COUNT_BIG(*), @v = COUNT_BIG(' + @v_GainColumn + N') FROM ' + @v_GainSchema + N'.' + @v_GainTable
      BEGIN TRY
        EXEC sp_executesql @v_GainSql, N'@r BIGINT OUTPUT, @v BIGINT OUTPUT', @r = @v_GainRows OUTPUT, @v = @v_GainValues OUTPUT
      END TRY
      BEGIN CATCH
        SELECT @v_GainRows = NULL, @v_GainValues = NULL
      END CATCH
      UPDATE #IdentityGained
         SET [HasValues] = CASE WHEN @v_GainValues = 0 AND @v_GainRows = ISNULL(@v_GainStored, @v_GainRows) THEN 0 ELSE 1 END,
             [HasNulls] = CASE WHEN @v_GainRows > @v_GainValues THEN 1 ELSE 0 END
       WHERE [Schema] = @v_GainSchema AND [TableName] = @v_GainTable AND [ColumnName] = @v_GainColumn
      FETCH NEXT FROM gain_cursor INTO @v_GainSchema, @v_GainTable, @v_GainColumn
    END
    CLOSE gain_cursor
    DEALLOCATE gain_cursor

    SELECT TOP 1 @v_GainSchema = [Schema], @v_GainTable = [TableName], @v_GainColumn = [ColumnName] FROM #IdentityGained WHERE [HasValues] = 1 AND [HasNulls] = 1
    IF @@ROWCOUNT > 0
      RAISERROR('Column %s.%s.%s becomes an identity, and only some of its rows have a value. Nothing was changed. Give every row a value in a Before script, or set the column to NULL in all of them to have the rows numbered.', 16, 1, @v_GainSchema, @v_GainTable, @v_GainColumn)

    SELECT TOP 1 @v_GainSchema = g.[Schema], @v_GainTable = g.[TableName], @v_GainColumn = g.[ColumnName], @v_GainKept = s.[ColumnName]
      FROM #IdentityGained g
      JOIN #SuppressedColumnDrops s WITH (NOLOCK) ON s.[Schema] = g.[Schema] AND s.[TableName] = g.[TableName]
     WHERE g.[HasValues] = 1
    IF @@ROWCOUNT > 0
      RAISERROR('Column %s.%s.%s becomes an identity. To keep its values the table is built again, and that would lose column %s, which the deploy keeps and the package does not declare. Nothing was changed. Declare column %s, or let this deploy drop it.', 16, 1, @v_GainSchema, @v_GainTable, @v_GainColumn, @v_GainKept, @v_GainKept)

    DELETE FROM #IdentityGained WHERE [HasValues] = 0
    SELECT @v_SQL = (SELECT 'RAISERROR(''  ' + REPLACE(REPLACE([Schema] + '.' + [TableName] + '.' + [ColumnName], '''', ''''''), '%', '%%') + ' becomes an identity: the table is built again, and the values stay'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                       FROM #IdentityGained ORDER BY [Schema], [TableName]
                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)
  END

  -- SQL Server changes the seed and the increment of no existing column, so only a rebuild sets what the package declares.
  IF OBJECT_ID('tempdb..#SeedsThatDiffer') IS NOT NULL DROP TABLE #SeedsThatDiffer
  SELECT c.[Schema], c.[TableName], c.[ColumnName], [Declared] = d.[Options], [Live] = l.[Options]
    INTO #SeedsThatDiffer
    FROM #Tables t WITH (NOLOCK)
    JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name]
    JOIN sys.identity_columns ic ON ic.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName]) AND QUOTENAME(ic.[name]) = c.[ColumnName] COLLATE DATABASE_DEFAULT
    CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
    CROSS APPLY (SELECT [Text] = REPLACE(SUBSTRING(c.[DataType], LEN(op.[TypeOnly]) + 1, LEN(c.[DataType])), ' ', '')) o
    CROSS APPLY (SELECT [Options] = CASE WHEN CHARINDEX('(', o.[Text]) = 0 THEN '(1,1)'
                                         ELSE SUBSTRING(o.[Text], CHARINDEX('(', o.[Text]), CHARINDEX(')', o.[Text] + ')') - CHARINDEX('(', o.[Text]) + 1) END COLLATE DATABASE_DEFAULT) d
    CROSS APPLY (SELECT [Options] = '(' + CONVERT(NVARCHAR(40), CONVERT(DECIMAL(38, 0), ic.seed_value)) + ',' + CONVERT(NVARCHAR(40), CONVERT(DECIMAL(38, 0), ic.increment_value)) + ')' COLLATE DATABASE_DEFAULT) l
   WHERE t.[NewTable] = 0 AND op.[IsIdentity] = 1 AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND d.[Options] <> l.[Options]

  -- Before the refusal below, which is not for a table that is rebuilt.
  IF OBJECT_ID('tempdb..#RebuildElection') IS NOT NULL DROP TABLE #RebuildElection
  SELECT p.[Schema], p.[TableName]
    INTO #RebuildElection
    FROM (SELECT t.[Schema], [TableName] = t.[Name],
                 -- The winning policy, taken WHOLE from one level.
                 [Mode] = UPPER(LTRIM(RTRIM(ISNULL(CASE WHEN ISNULL(t.[RebuildPolicySpecified], 0) = 1 THEN t.[RebuildPolicyMode] ELSE @RebuildPolicyMode END, 'NEVER'))) COLLATE Latin1_General_BIN2),
                 [Threshold] = CASE WHEN ISNULL(t.[RebuildPolicySpecified], 0) = 1 THEN t.[RebuildPolicyThreshold] ELSE @RebuildPolicyThreshold END,
                 -- OnOrderMismatch COMPOSES with Mode rather than replacing it -- it is one more OR arm on
                 -- the WHERE below, not a fourth Mode value. { "Mode": "THRESHOLD", "Threshold": 3,
                 -- "OnOrderMismatch": true } therefore reads "rebuild once three modifications pile up OR
                 -- once the column order has drifted", and pairing it with the NEVER default asks for a
                 -- rebuild on order drift and nothing else -- the case the trigger mainly exists for.
                 [OnOrderMismatch] = CONVERT(BIT, ISNULL(CASE WHEN ISNULL(t.[RebuildPolicySpecified], 0) = 1 THEN t.[RebuildPolicyOnOrderMismatch] ELSE @RebuildPolicyOnOrderMismatch END, 0)),
                 [OrderMismatch] = CONVERT(BIT, CASE WHEN EXISTS (SELECT 1 FROM #RebuildOrderMismatch m WITH (NOLOCK)
                                                                    WHERE m.[Schema] = t.[Schema] AND m.[TableName] = t.[Name])
                                                     THEN 1 ELSE 0 END),
                 -- THE THRESHOLD COUNT: column-MODIFICATION passes only, which is what a rebuild actually
                 -- eliminates -- each #ColumnChanges row that is not a pure drop becomes its own ALTER.
                 -- DropOnly rows and option-only rows are excluded (a column drop or an option toggle is
                 -- metadata-only here, so a rebuild saves nothing by absorbing it); column ADDs never reach
                 -- #ColumnChanges at all, having already
                 -- been applied by MissingTableAndColumnQuench before this procedure starts; index /
                 -- constraint / statistics churn is excluded for the same reason. Counting work a rebuild
                 -- does not save would fire rebuilds that cost data movement and buy nothing.
                 [ModificationPasses] = (SELECT COUNT(*) FROM #ColumnChanges cc WITH (NOLOCK)
                                           WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.DropOnly = 0
                                             AND cc.[DefinitionChanged] = 1)  -- an option toggle is metadata a rebuild does not save (#509)
                                        + (SELECT COUNT(*) FROM #SeedsThatDiffer s WITH (NOLOCK)
                                            WHERE s.[Schema] = t.[Schema] AND s.[TableName] = t.[Name]
                                              AND NOT EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                                                               WHERE cc.[Schema] = s.[Schema] AND cc.[TableName] = s.[TableName] AND cc.[ColumnName] = s.[ColumnName] AND cc.[DefinitionChanged] = 1)),
                 [AnyColumnChange] = CONVERT(BIT, CASE WHEN EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                                                                      WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name])
                                                         OR EXISTS (SELECT 1 FROM #SeedsThatDiffer s WITH (NOLOCK)
                                                                      WHERE s.[Schema] = t.[Schema] AND s.[TableName] = t.[Name])
                                                       THEN 1 ELSE 0 END)
            FROM #Tables t WITH (NOLOCK)
            WHERE t.NewTable = 0
              AND OBJECT_ID(t.[Schema] + '.' + t.[Name], 'U') IS NOT NULL
              -- A rebuild is a by-absence destroyer: the old table goes whole and only the DECLARED
              -- definition comes back, so anything this run deliberately declined to drop by absence would
              -- go anyway. #SuppressedColumnDrops is the data-losing case (a column retained by PreventDrop
              -- or by the per-table DropColumnsRemovedFromProduct opt-out), and @CaptureWouldDrop is set
              -- exactly when the environment is in protected mode (ProductQuench sets
              -- CaptureWouldDrop = _protectedMode), which promises to destroy nothing by absence at all.
              -- Either one outranks the policy: declining to rebuild costs an in-place ALTER, rebuilding
              -- anyway costs the user the data that protection existed to keep.
              AND @CaptureWouldDrop = 0
              AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                                WHERE s.[Schema] = t.[Schema] AND s.[TableName] = t.[Name])) p
    WHERE (p.[Mode] = 'ALWAYS' AND p.[AnyColumnChange] = 1)
       OR (p.[Mode] = 'THRESHOLD' AND p.[Threshold] IS NOT NULL AND p.[ModificationPasses] >= p.[Threshold])
       -- Deliberately NOT conjoined with any Mode or with [AnyColumnChange]: drifted column order is a
       -- standing reason to rebuild on its own, and on a table whose columns are merely in the wrong order
       -- there is no column CHANGE to detect -- requiring one would make the trigger unreachable in exactly
       -- the case it was added for.
       OR (p.[OnOrderMismatch] = 1 AND p.[OrderMismatch] = 1)
  -- Whatever the policy, and with PreventDrop too: its settings make the rebuild refuse what it would lose.
  INSERT INTO #RebuildElection ([Schema], [TableName])
    SELECT DISTINCT g.[Schema], g.[TableName]
      FROM #IdentityGained g
     WHERE NOT EXISTS (SELECT 1 FROM #RebuildElection r WHERE r.[Schema] = g.[Schema] AND r.[TableName] = g.[TableName])

  DELETE s FROM #SeedsThatDiffer s WHERE EXISTS (SELECT 1 FROM #RebuildElection r WHERE r.[Schema] = s.[Schema] AND r.[TableName] = s.[TableName])
  IF EXISTS (SELECT 1 FROM #SeedsThatDiffer)
  BEGIN
    SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: ' + REPLACE(REPLACE([Schema] + '.' + [TableName] + '.' + [ColumnName], '''', ''''''), '%', '%%') +
                            ' stays IDENTITY' + REPLACE(REPLACE([Live], '''', ''''''), '%', '%%') + '; the package declares IDENTITY' + REPLACE(REPLACE([Declared], '''', ''''''), '%', '%%') + '. SQL Server changes the seed and increment of no existing column. Set RebuildPolicy ALWAYS in its table file for one deploy to build the table again with them (new rows are still numbered after the last value given out), or declare IDENTITY' + REPLACE(REPLACE([Live], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                       FROM #SeedsThatDiffer ORDER BY [Schema], [TableName], [ColumnName]
                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)
    -- A difference the deploy leaves: a drift check counts it, a preview does not list it as a change.
    IF @WhatIf = 1
      INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT @@SPID, 'column', [Schema] + '.' + [TableName] + '.' + [ColumnName], 'wouldKeep' FROM #SeedsThatDiffer
  END

  -- SQL Server adds no column set to a table that has a sparse column (1734), and a sparse column the package adds is there by
  -- now, so the column would be dropped for nothing. A rebuild creates the two together.
  DECLARE @v_SetBesideSparse NVARCHAR(MAX) = STUFF((
    SELECT ', ' + cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
     WHERE cc.[MustDropAndRecreate] = 1 AND cc.[DropOnly] = 0 AND c.[IsColumnSet] = 1
       AND EXISTS (SELECT 1 FROM #Columns s WITH (NOLOCK) WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[Sparse] = 1)
       AND NOT EXISTS (SELECT 1 FROM #RebuildElection r WITH (NOLOCK) WHERE r.[Schema] = cc.[Schema] AND r.[TableName] = cc.[TableName])
     ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SetBesideSparse IS NOT NULL
  BEGIN
    IF LEN(@v_SetBesideSparse) > 1000 SET @v_SetBesideSparse = LEFT(@v_SetBesideSparse, 1000) + '...'
    RAISERROR('An existing column cannot become a column set while its table has a sparse column: %s. SQL Server refuses to add the column set. Nothing was dropped. Leave the column as it is. To have a column set, declare it under a new name, in the deploy that adds the first sparse column of the table. A sparse column the table already has, one this deploy just added included, has to be dropped first.', 16, 1, @v_SetBesideSparse)
  END

  -- A column that changes between ordinary and computed comes back with other values. In a key, or under another table's foreign
  -- key, those values are what other rows are known by, so no policy lets it happen. A rebuild copies a computed column's values.
  -- A computed one with another expression is refused where a row would get another value, or where that cannot be told, as
  -- when the expression reads a column that is not there yet. Another spelling of the same value is no change to a key.
  DECLARE @v_KeyColumns TABLE ([object_id] INT NOT NULL, [column_id] INT NOT NULL, PRIMARY KEY ([object_id], [column_id]))
  INSERT @v_KeyColumns ([object_id], [column_id])
    SELECT ic.[object_id], ic.column_id FROM sys.index_columns ic JOIN sys.indexes i ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id
     WHERE ic.key_ordinal > 0 AND (i.is_primary_key = 1 OR i.is_unique_constraint = 1)
    UNION
    SELECT fk.referenced_object_id, fk.referenced_column_id FROM sys.foreign_key_columns fk
  DECLARE @v_KeysRecomputed TABLE ([RowId] INT IDENTITY(1, 1) PRIMARY KEY, [Column] NVARCHAR(MAX) NOT NULL, [Stmt] NVARCHAR(MAX) NOT NULL, [Differs] BIT NOT NULL DEFAULT 0)
  INSERT @v_KeysRecomputed ([Column], [Stmt])
    SELECT cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName],
           'IF EXISTS (SELECT 1 FROM ' + cc.[Schema] + '.' + cc.[TableName] + ' WHERE NOT EXISTS (SELECT ' + cc.[ColumnName] + ' INTERSECT SELECT ' + c.[ComputedExpression] + ')) SET @d = 1'
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
      JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(sc.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
      JOIN @v_KeyColumns k ON k.[object_id] = sc.[object_id] AND k.[column_id] = sc.column_id
     WHERE cc.[MustDropAndRecreate] = 1 AND cc.[DropOnly] = 0 AND sc.is_computed = 1 AND RTRIM(ISNULL(c.[ComputedExpression], '')) <> ''
       AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.[object_id] = sc.[object_id] AND p.index_id < 2 AND p.[rows] > 0)
     ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName]
  DECLARE @v_RecomputedId INT = (SELECT MIN([RowId]) FROM @v_KeysRecomputed), @v_RecomputedSql NVARCHAR(MAX), @v_RecomputedDiffers BIT
  WHILE @v_RecomputedId IS NOT NULL
  BEGIN
    SELECT @v_RecomputedSql = [Stmt], @v_RecomputedDiffers = 0 FROM @v_KeysRecomputed WHERE [RowId] = @v_RecomputedId
    BEGIN TRY
      EXEC sp_executesql @v_RecomputedSql, N'@d BIT OUTPUT', @d = @v_RecomputedDiffers OUTPUT
    END TRY
    BEGIN CATCH
      SET @v_RecomputedDiffers = 1
    END CATCH
    UPDATE @v_KeysRecomputed SET [Differs] = @v_RecomputedDiffers WHERE [RowId] = @v_RecomputedId
    SET @v_RecomputedId = (SELECT MIN([RowId]) FROM @v_KeysRecomputed WHERE [RowId] > @v_RecomputedId)
  END
  DECLARE @v_KeyReplaced NVARCHAR(MAX) = ISNULL((SELECT '; ' + [Column] + ' is computed and the package gives it another expression'
                                                   FROM @v_KeysRecomputed WHERE [Differs] = 1 ORDER BY [RowId] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')
  SET @v_KeyReplaced = NULLIF(STUFF(@v_KeyReplaced + ISNULL((
    SELECT '; ' + cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]
           + CASE WHEN sc.is_computed = 1 THEN ' is computed and the package declares it ordinary' ELSE ' is ordinary and the package declares it computed' END
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
      JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(sc.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
     WHERE cc.[MustDropAndRecreate] = 1 AND cc.[DropOnly] = 0
       AND sc.is_computed <> CASE WHEN RTRIM(ISNULL(c.[ComputedExpression], '')) = '' THEN 0 ELSE 1 END
       AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.[object_id] = sc.[object_id] AND p.index_id < 2 AND p.[rows] > 0)
       AND (sc.is_computed = 0 OR NOT EXISTS (SELECT 1 FROM #RebuildElection r WITH (NOLOCK) WHERE r.[Schema] = cc.[Schema] AND r.[TableName] = cc.[TableName]))
       AND EXISTS (SELECT 1 FROM @v_KeyColumns k WHERE k.[object_id] = sc.[object_id] AND k.[column_id] = sc.column_id)
     ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), ''), 1, 2, ''), '')
  IF @v_KeyReplaced IS NOT NULL
  BEGIN
    IF LEN(@v_KeyReplaced) > 1000 SET @v_KeyReplaced = LEFT(@v_KeyReplaced, 1000) + '...'
    RAISERROR('%s. The column is a key, or a foreign key references it, and the change would give its rows other values, so that rows that reference them would name other rows. Nothing was changed. To make a computed key ordinary and keep its values, set RebuildPolicy ALWAYS in the table''s file for that deploy. To make a key computed, or to give a computed key other values, change the table with a script of your own.', 16, 1, @v_KeyReplaced)
  END

  -- A replaced column is dropped and added again, and SQL Server adds a NOT NULL column without a default only to an empty
  -- table (4901), an identity or rowversion column apart. Refused here, in a preview too, while the column is still there.
  DECLARE @v_CannotAddBack NVARCHAR(MAX) = STUFF((
    SELECT ', ' + cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
      CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
     WHERE cc.[MustDropAndRecreate] = 1 AND cc.[MustSwapColumn] = 0 AND cc.[DropOnly] = 0
       AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND c.[Nullable] = 0 AND op.[IsIdentity] = 0
       AND RTRIM(ISNULL(c.[Default], '')) = ''
       AND UPPER(LTRIM(op.[TypeOnly]) COLLATE Latin1_General_BIN2) NOT LIKE 'TIMESTAMP%'
       AND UPPER(LTRIM(op.[TypeOnly]) COLLATE Latin1_General_BIN2) NOT LIKE 'ROWVERSION%'
       AND EXISTS (SELECT 1 FROM sys.partitions p WHERE p.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND p.index_id < 2 AND p.[rows] > 0)
       -- A rebuild copies the values into a new table, so the column is never added.
       AND NOT EXISTS (SELECT 1 FROM #RebuildElection r WITH (NOLOCK) WHERE r.[Schema] = cc.[Schema] AND r.[TableName] = cc.[TableName])
     ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_CannotAddBack IS NOT NULL
  BEGIN
    IF LEN(@v_CannotAddBack) > 1400 SET @v_CannotAddBack = LEFT(@v_CannotAddBack, 1400) + '...'
    RAISERROR('A column that has to be replaced, as a computed one made ordinary, is dropped and added again, and SQL Server cannot add a NOT NULL column without a Default to a table that has rows: %s. Nothing was dropped. Give the column a Default, or deploy it with "Nullable": true, fill it, and then set "Nullable": false.', 16, 1, @v_CannotAddBack)
  END

  -- A changing column's indexes come off first, and SQL Server drops neither the primary key of a durable memory-optimized
  -- table (41321) nor the last index of any (41327). Refused here, in a preview too, before the others come off. 2014
  -- catalog columns, so dynamic SQL.
  IF EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[DefinitionChanged] = 1 AND ISNULL(OBJECTPROPERTY(OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]), 'TableIsMemoryOptimized'), 0) = 1)
  BEGIN
    DECLARE @v_MoTable NVARCHAR(1010), @v_MoColumn NVARCHAR(500), @v_MoIndex NVARCHAR(100)
    EXEC sp_executesql N'
      SELECT TOP 1 @p_Table = cc.[Schema] + ''.'' + cc.[TableName], @p_Column = cc.[ColumnName],
             @p_Index = CASE WHEN i.is_primary_key = 1 AND st.durability = 0 THEN ''its primary key''
                             WHEN (SELECT COUNT(*) FROM sys.indexes n WHERE n.[object_id] = st.[object_id] AND n.[type] <> 0) = 1 THEN ''its only index''
                             ELSE ''one of its indexes, which would all have to go'' END
        FROM #ColumnChanges cc WITH (NOLOCK)
        JOIN sys.tables st ON st.[object_id] = OBJECT_ID(cc.[Schema] + ''.'' + cc.[TableName]) AND st.is_memory_optimized = 1
        JOIN sys.indexes i ON i.[object_id] = st.[object_id] AND i.[type] <> 0
        JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
                                 AND COL_NAME(ic.[object_id], ic.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
       WHERE cc.[DefinitionChanged] = 1
         AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                          WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])
         AND ((i.is_primary_key = 1 AND st.durability = 0)
              OR NOT EXISTS (SELECT 1 FROM sys.indexes o
                              WHERE o.[object_id] = st.[object_id] AND o.[type] <> 0
                                AND NOT EXISTS (SELECT 1 FROM sys.index_columns oc
                                                  JOIN #ColumnChanges x WITH (NOLOCK) ON x.[Schema] = cc.[Schema] AND x.[TableName] = cc.[TableName] AND x.[DefinitionChanged] = 1
                                                                                     AND SchemaSmith.fn_StripBracketWrapping(x.[ColumnName]) = COL_NAME(oc.[object_id], oc.column_id)
                                                 WHERE oc.[object_id] = o.[object_id] AND oc.index_id = o.index_id)))
       ORDER BY cc.[Schema], cc.[TableName], CASE WHEN i.is_primary_key = 1 AND st.durability = 0 THEN 0 ELSE 1 END, cc.[ColumnName]',
      N'@p_Table NVARCHAR(1010) OUTPUT, @p_Column NVARCHAR(500) OUTPUT, @p_Index NVARCHAR(100) OUTPUT', @p_Table = @v_MoTable OUTPUT, @p_Column = @v_MoColumn OUTPUT, @p_Index = @v_MoIndex OUTPUT
    IF @v_MoTable IS NOT NULL
      RAISERROR('Table %s is memory-optimized and column %s, whose definition changes, is in %s. SQL Server changes an indexed column only once its indexes are gone, and it keeps the primary key of a durable table and the last index of any. Nothing in the table was changed: recreate the table in a migration script, or restore the declaration.', 16, 1, @v_MoTable, @v_MoColumn, @v_MoIndex)
  END

  -- The live placement of every declared index, for the two move checks below. #ExistingIndexes is collected only after
  -- the first drops, so the checks read their own table here.
  IF OBJECT_ID('tempdb..#IndexPlacement') IS NOT NULL DROP TABLE #IndexPlacement
  SELECT xSchema = t.[Schema], [xTableName] = t.[Name], [xIndexName] = CAST(si.[Name] AS NVARCHAR(500)) COLLATE DATABASE_DEFAULT,
         -- NULL when the data space is a partition scheme, which is exactly when [xPartitionScheme] is populated instead:
         -- the two are mutually exclusive because an index lives on ONE data space.
         [xFileGroup] = fg.[name] COLLATE DATABASE_DEFAULT,
         [xPartitionScheme] = pds.[name] COLLATE DATABASE_DEFAULT,
         -- The column is read alongside the scheme because the same scheme applied to a different column is a different
         -- physical layout.
         [xPartitionColumn] = (SELECT pc.[name] COLLATE DATABASE_DEFAULT
                                 FROM sys.index_columns pic
                                 JOIN sys.columns pc ON pc.[object_id] = pic.[object_id] AND pc.column_id = pic.column_id
                                WHERE pic.[object_id] = si.[object_id] AND pic.index_id = si.index_id
                                  AND pic.partition_ordinal = 1)
    INTO #IndexPlacement
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
                       AND si.index_id > 0 AND si.is_hypothetical = 0
    LEFT JOIN sys.filegroups fg ON fg.data_space_id = si.data_space_id
    LEFT JOIN sys.data_spaces pds ON pds.data_space_id = si.data_space_id AND pds.[type] = 'PS'
    WHERE t.NewTable = 0

  -- Filegroup placement (#filegroups): an EXISTING index (found live, still declared by name) whose
  -- declared filegroup differs from where it is currently deployed is a MOVE -- same "error, don't rebuild"
  -- contract as the table-level check in MissingTableAndColumnQuench. Declared NULL means "the database's own default filegroup",
  -- so an ordinary index with FileGroup unset never trips this against a live index already on the default.
  RAISERROR('Validate declared index filegroup matches deployed', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #IndexPlacement ei WITH (NOLOCK)
               JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                            AND ei.[xTableName] = i.[TableName]
                                            AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
               WHERE ei.[xFileGroup] IS NOT NULL AND i.[FileGroup] IS NOT NULL
                 AND SchemaSmith.fn_StripBracketWrapping(i.[FileGroup]) <> ei.[xFileGroup])
  BEGIN
    DECLARE @v_IdxMoveIndex NVARCHAR(1510), @v_IdxMoveDeclared NVARCHAR(500), @v_IdxMoveLive NVARCHAR(500)
    SELECT TOP 1 @v_IdxMoveIndex = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName],
                 @v_IdxMoveDeclared = SchemaSmith.fn_StripBracketWrapping(i.[FileGroup]),
                 @v_IdxMoveLive = ei.[xFileGroup]
      FROM #IndexPlacement ei WITH (NOLOCK)
      JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                   AND ei.[xTableName] = i.[TableName]
                                   AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
      WHERE ei.[xFileGroup] IS NOT NULL AND i.[FileGroup] IS NOT NULL
        AND SchemaSmith.fn_StripBracketWrapping(i.[FileGroup]) <> ei.[xFileGroup]
    RAISERROR('Index %s declares filegroup %s, but is currently deployed on filegroup %s. SchemaSmith does not move an existing index to a different filegroup (that is a rebuild) -- migrate it manually, or correct the declared filegroup to match.', 16, 1, @v_IdxMoveIndex, @v_IdxMoveDeclared, @v_IdxMoveLive)
  END

  -- Partition placement (#partitioning, K1): the index-level twin of the table check in MissingTableAndColumnQuench, and refused for
  -- the same reason -- rebuilding an index onto a different scheme rewrites the whole index. Placement is
  -- deliberately absent from [IndexScript], so without this an index whose declared scheme changed would be
  -- SILENTLY left where it is: the ordinary drop-and-recreate path cannot see a difference it never
  -- compares.
  RAISERROR('Validate declared index partition scheme matches deployed', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #IndexPlacement ei WITH (NOLOCK)
               JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                            AND ei.[xTableName] = i.[TableName]
                                            AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
               WHERE i.[PartitionScheme] IS NOT NULL
                 AND (ei.[xPartitionScheme] IS NULL
                      OR SchemaSmith.fn_StripBracketWrapping(i.[PartitionScheme]) <> ei.[xPartitionScheme]
                      OR (ei.[xPartitionColumn] IS NOT NULL
                          AND SchemaSmith.fn_StripBracketWrapping(i.[PartitionColumn]) <> ei.[xPartitionColumn])))
  BEGIN
    DECLARE @v_IdxPsIndex NVARCHAR(1510), @v_IdxPsDeclared NVARCHAR(1010), @v_IdxPsLive NVARCHAR(1010)
    SELECT TOP 1 @v_IdxPsIndex = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName],
                 @v_IdxPsDeclared = SchemaSmith.fn_StripBracketWrapping(i.[PartitionScheme]) + '(' + SchemaSmith.fn_StripBracketWrapping(i.[PartitionColumn]) + ')',
                 @v_IdxPsLive = ISNULL(ei.[xPartitionScheme] + '(' + ISNULL(ei.[xPartitionColumn], '?') + ')', 'filegroup ' + ISNULL(ei.[xFileGroup], 'the database default'))
      FROM #IndexPlacement ei WITH (NOLOCK)
      JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                   AND ei.[xTableName] = i.[TableName]
                                   AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
      WHERE i.[PartitionScheme] IS NOT NULL
        AND (ei.[xPartitionScheme] IS NULL
             OR SchemaSmith.fn_StripBracketWrapping(i.[PartitionScheme]) <> ei.[xPartitionScheme]
             OR (ei.[xPartitionColumn] IS NOT NULL
                 AND SchemaSmith.fn_StripBracketWrapping(i.[PartitionColumn]) <> ei.[xPartitionColumn]))
    RAISERROR('Index %s declares partition placement %s, but is currently deployed on %s. SchemaSmith does not move an existing index onto or between partition schemes -- that rebuilds the whole index. Migrate it manually, or correct the declaration to match.', 16, 1, @v_IdxPsIndex, @v_IdxPsDeclared, @v_IdxPsLive)
  END

  -- A security policy WITH SCHEMABINDING holds every column its predicates pass (5074 / 4922). Unlike a module it is
  -- described in full by the catalog, so it is scripted out here, and dropped and created again around the column pass,
  -- whether or not the package carries it. No error handler runs when the session is killed or the client goes away, so
  -- the drop, the changes and the create are one transaction: whatever ends the deploy, the policy is in force, and its
  -- table stays locked while it is off.
  IF OBJECT_ID('tempdb..#SbPolicies') IS NOT NULL DROP TABLE #SbPolicies
  CREATE TABLE #SbPolicies ([PolicyName] NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NOT NULL)
  IF SchemaSmith.fn_ServerMajorVersion() >= 13 AND EXISTS (SELECT 1 FROM #ColumnChanges WITH (NOLOCK))
  BEGIN
    IF OBJECT_ID('tempdb..#PolicyColumns') IS NOT NULL DROP TABLE #PolicyColumns
    SELECT [ObjectId] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]), cc.[ColumnName]
      INTO #PolicyColumns
      FROM #ColumnChanges cc WITH (NOLOCK)
     WHERE cc.[DropOnly] = 1 AND @DropColumnsRemovedFromProduct = 1
       AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName] AND t.NewTable = 0 AND ISNULL(t.[DropColumnsRemovedFromProduct], 1) = 1)
    -- A policy over a column the package removed could not be created again, so the deploy stops here.
    IF EXISTS (SELECT 1 FROM #PolicyColumns)
    BEGIN
      INSERT #SbPolicies ([PolicyName], [CreateSql]) EXEC SchemaSmith.ScriptPoliciesOverColumns
      IF EXISTS (SELECT 1 FROM #SbPolicies)
      BEGIN
        DECLARE @v_PolicyOver NVARCHAR(1000) = LEFT(STUFF((SELECT ', security policy ' + [PolicyName] FROM #SbPolicies ORDER BY [PolicyName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 1000),
                @v_PolicyGone NVARCHAR(700) = LEFT(STUFF((SELECT ', ' + QUOTENAME(OBJECT_SCHEMA_NAME([ObjectId])) + '.' + QUOTENAME(OBJECT_NAME([ObjectId])) + '.' + [ColumnName]
                                                       FROM #PolicyColumns pc
                                                      WHERE EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.[object_id] = d.referencing_id AND o.[type] = 'SP'
                                                                     WHERE d.referenced_id = pc.[ObjectId] AND d.referenced_minor_id = COLUMNPROPERTY(d.referenced_id, SchemaSmith.fn_StripBracketWrapping(pc.[ColumnName]), 'ColumnId'))
                                                      ORDER BY 1 FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 700)
        RAISERROR('The package no longer has %s, which this policy reads: %s. SQL Server does not drop such a column, and the policy could not be created again without it. Change or drop the policy in a Before script. Nothing was dropped.', 16, 1, @v_PolicyGone, @v_PolicyOver)
        RETURN
      END
    END
    TRUNCATE TABLE #PolicyColumns
    INSERT #PolicyColumns ([ObjectId], [ColumnName])
      SELECT OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]), cc.[ColumnName]
        FROM #ColumnChanges cc WITH (NOLOCK)
       WHERE cc.[DropOnly] = 0 AND (cc.[DefinitionChanged] = 1 OR cc.[SpecialColumnScript] LIKE '%MASKED%')
    INSERT #SbPolicies ([PolicyName], [CreateSql]) EXEC SchemaSmith.ScriptPoliciesOverColumns
  END

  -- OnlineApply: how each column definition change runs, and a REQUIRE that cannot be met is refused here, before
  -- anything on the table has changed.
  IF OBJECT_ID('tempdb..#ColumnOnline') IS NOT NULL DROP TABLE #ColumnOnline
  CREATE TABLE #ColumnOnline ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                              [ColumnName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [Mode] VARCHAR(7) COLLATE DATABASE_DEFAULT,
                              [Form] VARCHAR(12) COLLATE DATABASE_DEFAULT, [Reason] NVARCHAR(4000) COLLATE DATABASE_DEFAULT)
  -- Each guarded step below is skipped when nothing it reads can exist, so it is never compiled. Under OFF every form is
  -- NULL, which is what the readers' LEFT JOIN takes a missing row as.
  IF EXISTS (SELECT 1 FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] <> 'OFF')
  INSERT #ColumnOnline ([Schema], [TableName], [ColumnName], [Mode], [Form], [Reason])
  SELECT cc.[Schema], cc.[TableName], cc.[ColumnName], ot.[Mode], f.[Form], f.[Reason]
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN #OnlineTables ot WITH (NOLOCK) ON ot.[Schema] = cc.[Schema] AND ot.[Name] = cc.[TableName]
    CROSS APPLY SchemaSmith.fn_OnlineAlterColumnForm(ot.[Mode], OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]), cc.[ColumnName], cc.[ColumnScript],
                  CASE WHEN cc.[ColumnScript] LIKE '% ENCRYPTED WITH %'
                         OR EXISTS (SELECT 1 FROM #ColMeta cm JOIN sys.columns sc ON sc.[object_id] = cm.[object_id] AND sc.column_id = cm.column_id
                                     WHERE cm.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(sc.[name]) COLLATE DATABASE_DEFAULT = cc.[ColumnName]
                                       AND ISNULL(cm.ExistingEncType, 'NONE') COLLATE DATABASE_DEFAULT <> 'NONE')
                       THEN 1 ELSE 0 END) f
    WHERE cc.[DefinitionChanged] = 1 AND cc.[MustDropAndRecreate] = 0 AND cc.[MustSwapColumn] = 0 AND cc.[DropOnly] = 0
  ELSE RAISERROR('Skipping online column forms: OnlineApply is Off for every table', 10, 100) WITH NOWAIT
  -- Every table changed in the policies' transaction is held until it commits.
  IF EXISTS (SELECT 1 FROM #SbPolicies)
    UPDATE #ColumnOnline SET [Form] = 'unavailable', [Reason] = 'a security policy over a changing column comes off and back in the same transaction, which holds the table'
      WHERE [Form] = 'online'
  -- The tables whose changes stay out of a transaction: SQL Server alters no memory-optimized table inside one (12331), and
  -- under OnlineApply REQUIRE a column that changes online must not hold its table.
  IF OBJECT_ID('tempdb..#ColumnPassApart') IS NOT NULL DROP TABLE #ColumnPassApart
  SELECT [Schema] = t.[Schema] COLLATE DATABASE_DEFAULT, [TableName] = t.[Name] COLLATE DATABASE_DEFAULT
    INTO #ColumnPassApart
    FROM #Tables t WITH (NOLOCK)
   WHERE OBJECTPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), 'TableIsMemoryOptimized') = 1
  IF OBJECT_ID('tempdb..#ColumnPassObjects') IS NOT NULL DROP TABLE #ColumnPassObjects
  CREATE TABLE #ColumnPassObjects ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT,
                                   [WholePass] BIT, [Refuses] BIT)
  IF EXISTS (SELECT 1 FROM #ColumnOnline WITH (NOLOCK) WHERE [Form] = 'online')
  BEGIN
    -- A rule that comes off for a column change goes back in one transaction with it, which holds the table. PREFER gives the
    -- online form up for that. REQUIRE keeps it, so that table's changes go without, and the run says which rules are off.
    INSERT #ColumnPassApart ([Schema], [TableName])
      SELECT DISTINCT co.[Schema], co.[TableName] FROM #ColumnOnline co WITH (NOLOCK) WHERE co.[Form] = 'online' AND co.[Mode] = 'REQUIRE'
    EXEC SchemaSmith.ListWhatColumnChangesTakeOff
    IF EXISTS (SELECT 1 FROM #ColumnPassObjects o WHERE o.[WholePass] = 1 AND NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = o.[Schema] AND a.[TableName] = o.[TableName]))
      UPDATE #ColumnOnline SET [Form] = 'unavailable', [Reason] = 'a key, foreign key or check on a changing column comes off and back in the same transaction, which holds the table'
        WHERE [Form] = 'online' AND [Mode] = 'PREFER'
    UPDATE co SET [Form] = 'unavailable', [Reason] = 'a check on a changing column comes off and back in the same transaction, which holds the table'
      FROM #ColumnOnline co
     WHERE co.[Form] = 'online' AND co.[Mode] = 'PREFER'
       AND EXISTS (SELECT 1 FROM #ColumnPassObjects o WHERE o.[Schema] = co.[Schema] AND o.[TableName] = co.[TableName])
       AND NOT EXISTS (SELECT 1 FROM #ColumnPassObjects o WHERE o.[Schema] = co.[Schema] AND o.[TableName] = co.[TableName] AND o.[WholePass] = 1)
    DECLARE @v_RulesOff NVARCHAR(1200), @v_RequireTables NVARCHAR(600)
    SELECT @v_RequireTables = LEFT(STUFF((SELECT DISTINCT ', ' + co.[Schema] + '.' + co.[TableName] FROM #ColumnOnline co WITH (NOLOCK) WHERE co.[Form] = 'online' AND co.[Mode] = 'REQUIRE'
                                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 600)
    SELECT @v_RulesOff = LEFT(STUFF((SELECT DISTINCT ', ' + o.[Schema] + '.' + o.[TableName] + '.' + QUOTENAME(o.[Name]) FROM #ColumnPassObjects o
                                      WHERE o.[Refuses] = 1
                                        AND EXISTS (SELECT 1 FROM #ColumnOnline co WITH (NOLOCK) WHERE co.[Schema] = o.[Schema] AND co.[TableName] = o.[TableName] AND co.[Form] = 'online' AND co.[Mode] = 'REQUIRE')
                                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 1200)
    DECLARE @v_OffWhen VARCHAR(10) = CASE WHEN @WhatIf = 1 THEN 'would be' ELSE 'are' END
    IF @v_RequireTables IS NOT NULL AND @v_RulesOff IS NOT NULL
      RAISERROR('  WARNING: These %s off while the columns change, and a row they refuse can get in until they are back: %s. OnlineApply is Require for %s, so the change does not hold the table. With Prefer they go back in one transaction with it, and the table is held.', 10, 100, @v_OffWhen, @v_RulesOff, @v_RequireTables) WITH NOWAIT
  END
  IF EXISTS (SELECT 1 FROM #ColumnOnline WITH (NOLOCK) WHERE [Mode] = 'REQUIRE' AND [Form] = 'unavailable')
  BEGIN
    DECLARE @v_OnlineColumns NVARCHAR(MAX) = STUFF((SELECT '; ' + [Schema] + '.' + [TableName] + '.' + [ColumnName] + ' (' + [Reason] + ')'
                                                     FROM #ColumnOnline WITH (NOLOCK) WHERE [Mode] = 'REQUIRE' AND [Form] = 'unavailable'
                                                     ORDER BY [Schema], [TableName], [ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    RAISERROR('OnlineApply is Require, and these column changes cannot run online: %s. Set the table''s OnlineApply to Prefer to make them with the plain statement.', 16, 1, @v_OnlineColumns)
  END

  -- ALTER COLUMN needs the indexes and foreign keys on a column off, and the indexes step puts them back, so stored rows
  -- the declared unique index or foreign key refuses under the column's new definition, or a NULL in a column declared
  -- NOT NULL, left the table without the key. They are counted here, before anything is dropped, with the conversion and
  -- collation the ALTER applies. Rows written between this read and the ALTER are not seen.
  -- A column is replaced by copying it, and an account without UNMASK reads a masked column's masked values, which the copy
  -- would store. An account that may not set masks fails at the column, after its keys are gone. Both stop here instead.
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
  BEGIN
    DECLARE @v_MaskedCopies NVARCHAR(MAX), @v_MasksNotAllowed NVARCHAR(MAX)
    EXEC sp_executesql N'
      SELECT @p_Copies = STUFF((SELECT '', '' + cc.[Schema] + ''.'' + cc.[TableName] + ''.'' + cc.[ColumnName]
                                  FROM #ColumnChanges cc WITH (NOLOCK)
                                  JOIN sys.masked_columns mc ON mc.[object_id] = OBJECT_ID(cc.[Schema] + ''.'' + cc.[TableName])
                                                            AND mc.[name] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
                                 WHERE cc.[MustSwapColumn] = 1
                                   AND ISNULL(CASE WHEN EXISTS (SELECT 1 FROM sys.fn_builtin_permissions(''OBJECT'') WHERE [permission_name] = ''UNMASK'')
                                        THEN HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(mc.[object_id])) + ''.'' + QUOTENAME(OBJECT_NAME(mc.[object_id])), ''OBJECT'', ''UNMASK'', QUOTENAME(mc.[name]), ''COLUMN'')
                                        ELSE HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), ''DATABASE'', ''UNMASK'') END, 0) = 0
                                 ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName] FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, ''''),
             @p_Masks = CASE WHEN ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), ''DATABASE'', ''ALTER ANY MASK''), 0) = 0
                             THEN STUFF((SELECT '', '' + cc.[Schema] + ''.'' + cc.[TableName] + ''.'' + cc.[ColumnName]
                                           FROM #ColumnChanges cc WITH (NOLOCK)
                                          WHERE cc.[MustDropAndRecreate] = 0 AND cc.[DropOnly] = 0
                                            AND (cc.[MaskClause] IS NOT NULL OR cc.[OptionsBefore] LIKE ''% DROP MASKED;%'' OR cc.[OptionsAfter] LIKE ''% ADD MASKED WITH (%'')
                                          ORDER BY cc.[Schema], cc.[TableName], cc.[ColumnName] FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''') END',
      N'@p_Copies NVARCHAR(MAX) OUTPUT, @p_Masks NVARCHAR(MAX) OUTPUT', @p_Copies = @v_MaskedCopies OUTPUT, @p_Masks = @v_MasksNotAllowed OUTPUT
    IF @v_MaskedCopies IS NOT NULL
    BEGIN
      IF @WhatIf = 1
      BEGIN
        RAISERROR('  WARNING: Would refuse to replace %s: this account lacks UNMASK, so the copy would store masked values in place of the real ones', 10, 100, @v_MaskedCopies) WITH NOWAIT
        INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        VALUES (@@SPID, 'column', LEFT(@v_MaskedCopies, 400), 'wouldRefuse', 'this account lacks UNMASK, so the copy would store masked values in place of the real ones')
      END
      ELSE
        RAISERROR('Replacing %s would lose its values: this account lacks UNMASK, so the copy would store masked values in place of the real ones. Nothing was changed. Grant UNMASK to the deploy account.', 16, 1, @v_MaskedCopies)
    END
    IF @v_MasksNotAllowed IS NOT NULL
    BEGIN
      IF @WhatIf = 1
      BEGIN
        RAISERROR('  WARNING: Would refuse to change %s: this account lacks ALTER ANY MASK, which the change of its data mask needs', 10, 100, @v_MasksNotAllowed) WITH NOWAIT
        INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        VALUES (@@SPID, 'column', LEFT(@v_MasksNotAllowed, 400), 'wouldRefuse', 'this account lacks ALTER ANY MASK, which the change of its data mask needs')
      END
      ELSE
        RAISERROR('Changing %s needs ALTER ANY MASK, which this account lacks, to set or keep its data mask. Nothing was changed. Grant ALTER ANY MASK to the deploy account.', 16, 1, @v_MasksNotAllowed)
    END
  END

  RAISERROR('Check Stored Rows Against The Keys On Changing Columns', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#KeyColumnChanges') IS NOT NULL DROP TABLE #KeyColumnChanges
  SELECT cc.[Schema], cc.[TableName], [ColumnName] = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]),
         [NewType] = CASE WHEN p.[CollateAt] > 0 THEN LEFT(b.[Def], p.[CollateAt] - 1) ELSE b.[Def] END,
         [NewCollation] = CASE WHEN p.[CollateAt] > 0 THEN LTRIM(SUBSTRING(b.[Def], p.[CollateAt] + 9, 4000)) END,
         [ToNotNull] = CAST(CASE WHEN n.[Script] LIKE '% NOT NULL'
                                  AND COLUMNPROPERTY(OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]), SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]), 'AllowsNull') = 1
                                 THEN 1 ELSE 0 END AS BIT)
    INTO #KeyColumnChanges
    FROM #ColumnChanges cc WITH (NOLOCK)
    CROSS APPLY (SELECT [Script] = RTRIM(cc.[ColumnScript])) n
    CROSS APPLY (SELECT [Def] = CASE WHEN n.[Script] LIKE '% NOT NULL' THEN LEFT(n.[Script], LEN(n.[Script]) - 9)
                                     WHEN n.[Script] LIKE '% NULL' THEN LEFT(n.[Script], LEN(n.[Script]) - 5)
                                     ELSE n.[Script] END) d
    CROSS APPLY (SELECT [Def] = RTRIM(CASE WHEN d.[Def] LIKE '% SPARSE' THEN LEFT(d.[Def], LEN(d.[Def]) - 7) ELSE d.[Def] END)) b
    CROSS APPLY (SELECT [CollateAt] = CHARINDEX(' COLLATE ', b.[Def])) p
   WHERE cc.[DefinitionChanged] = 1 AND cc.[DropOnly] = 0
     -- A column that gains or loses an identity is replaced or its table is built again, and its keys have to fit the new type too.
     AND ((cc.[MustDropAndRecreate] = 0 AND cc.[MustSwapColumn] = 0)
          OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                       CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
                       JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName]) AND QUOTENAME(sc.[name]) = c.[ColumnName] COLLATE DATABASE_DEFAULT
                      WHERE c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
                        AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND sc.is_computed = 0 AND sc.is_identity <> op.[IsIdentity]))
     AND cc.[ColumnScript] NOT LIKE '% ENCRYPTED WITH %'

  -- A full-text index's key index is dropped and created outside any transaction (full-text DDL refuses one), so a
  -- changed one is checked the same way, when its declared key columns differ from the live ones.
  IF OBJECT_ID('tempdb..#FullTextKeyChanges') IS NOT NULL DROP TABLE #FullTextKeyChanges
  SELECT i.[Schema], i.[TableName], [KeyName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    INTO #FullTextKeyChanges
    FROM #Indexes i WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) COLLATE DATABASE_DEFAULT
    JOIN sys.fulltext_indexes fi ON fi.[object_id] = si.[object_id] AND fi.unique_index_id = si.index_id
   WHERE (i.[Unique] = 1 OR i.[PrimaryKey] = 1 OR i.[UniqueConstraint] = 1)
     AND ISNULL(STUFF((SELECT ',' + SchemaSmith.fn_StripBracketWrapping(RTRIM(CASE WHEN RTRIM(s.[value]) LIKE '% DESC' THEN LEFT(RTRIM(s.[value]), LEN(RTRIM(s.[value])) - 5)
                                                                                    WHEN RTRIM(s.[value]) LIKE '% ASC' THEN LEFT(RTRIM(s.[value]), LEN(RTRIM(s.[value])) - 4)
                                                                                    ELSE s.[value] END))
                         FROM SchemaSmith.fn_SplitList(i.[IndexColumns], ',') s ORDER BY s.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''), '')
         <> ISNULL(STUFF((SELECT ',' + COL_NAME(ic.[object_id], ic.column_id)
                            FROM sys.index_columns ic WHERE ic.[object_id] = si.[object_id] AND ic.index_id = si.index_id AND ic.key_ordinal > 0
                           ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') COLLATE DATABASE_DEFAULT, '')

  IF EXISTS (SELECT 1 FROM #KeyColumnChanges WITH (NOLOCK)) OR EXISTS (SELECT 1 FROM #FullTextKeyChanges WITH (NOLOCK))
     OR EXISTS (SELECT 1 FROM #ColumnOnline WITH (NOLOCK) WHERE [Form] = 'online')
  BEGIN
    IF OBJECT_ID('tempdb..#KeyColumnLists') IS NOT NULL DROP TABLE #KeyColumnLists
    -- Each declared unique index and foreign key that exists now, one row per key column, the parent's column beside the
    -- child's for a foreign key. A key the deploy creates new has nothing to keep.
    SELECT [Kind] = 'unique index', i.[Schema], i.[TableName], [KeyName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]),
           [Ordinal] = s.[Ordinal], [ColumnName] = SchemaSmith.fn_StripBracketWrapping(RTRIM(CASE WHEN RTRIM(s.[value]) LIKE '% DESC' THEN LEFT(RTRIM(s.[value]), LEN(RTRIM(s.[value])) - 5)
                                                                                                  WHEN RTRIM(s.[value]) LIKE '% ASC' THEN LEFT(RTRIM(s.[value]), LEN(RTRIM(s.[value])) - 4)
                                                                                                  ELSE s.[value] END)),
           [RelatedSchema] = CAST(NULL AS NVARCHAR(200)), [RelatedTable] = CAST(NULL AS NVARCHAR(200)), [RelatedColumn] = CAST(NULL AS NVARCHAR(MAX)),
           [Filter] = NULLIF(RTRIM(ISNULL(i.[FilterExpression], '')), '')
      INTO #KeyColumnLists
      FROM #Indexes i WITH (NOLOCK)
      CROSS APPLY SchemaSmith.fn_SplitList(i.[IndexColumns], ',') s
     WHERE (i.[Unique] = 1 OR i.[PrimaryKey] = 1 OR i.[UniqueConstraint] = 1) AND ISNULL(i.[ColumnStore], 0) = 0
       AND EXISTS (SELECT 1 FROM sys.indexes si WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) COLLATE DATABASE_DEFAULT)
    INSERT INTO #KeyColumnLists ([Kind], [Schema], [TableName], [KeyName], [Ordinal], [ColumnName], [RelatedSchema], [RelatedTable], [RelatedColumn], [Filter])
      SELECT 'foreign key', f.[Schema], f.[TableName], SchemaSmith.fn_StripBracketWrapping(f.[KeyName]), c.[Ordinal], SchemaSmith.fn_StripBracketWrapping(c.[value]),
             ISNULL(NULLIF(RTRIM(ISNULL(f.[RelatedTableSchema], '')), ''), f.[Schema]), f.[RelatedTable], SchemaSmith.fn_StripBracketWrapping(r.[value]), NULL
        FROM #ForeignKeys f WITH (NOLOCK)
        CROSS APPLY SchemaSmith.fn_SplitList(f.[Columns], ',') c
        CROSS APPLY (SELECT rc.[value] FROM SchemaSmith.fn_SplitList(f.[RelatedColumns], ',') rc WHERE rc.[Ordinal] = c.[Ordinal]) r
       WHERE ISNULL(f.[Enforced], 1) = 1 AND ISNULL(f.[Validated], 1) = 1
         AND OBJECT_ID(f.[Schema] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(f.[KeyName])), 'F') IS NOT NULL
    -- A trusted key the package does not declare, which this run keeps: the column change takes it off and the foreign-key
    -- step puts it back, so the same rows and shapes have to fit it. One on a table that drops such keys, or on a table this
    -- deploy drops, is gone by then.
    INSERT INTO #KeyColumnLists ([Kind], [Schema], [TableName], [KeyName], [Ordinal], [ColumnName], [RelatedSchema], [RelatedTable], [RelatedColumn], [Filter])
      SELECT 'foreign key', QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)), QUOTENAME(OBJECT_NAME(fk.parent_object_id)), fk.[name] COLLATE DATABASE_DEFAULT,
             fkc.constraint_column_id, COL_NAME(fkc.parent_object_id, fkc.parent_column_id) COLLATE DATABASE_DEFAULT,
             QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id)), QUOTENAME(OBJECT_NAME(fk.referenced_object_id)),
             COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) COLLATE DATABASE_DEFAULT, NULL
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.[object_id]
       WHERE fk.is_not_trusted = 0 AND fk.is_disabled = 0
         AND EXISTS (SELECT 1 FROM #KeyColumnChanges c WITH (NOLOCK)
                      JOIN sys.foreign_key_columns x ON x.constraint_object_id = fk.[object_id]
                     WHERE (OBJECT_ID(c.[Schema] + '.' + c.[TableName]) = x.parent_object_id AND c.[ColumnName] = COL_NAME(x.parent_object_id, x.parent_column_id) COLLATE DATABASE_DEFAULT)
                        OR (OBJECT_ID(c.[Schema] + '.' + c.[TableName]) = x.referenced_object_id AND c.[ColumnName] = COL_NAME(x.referenced_object_id, x.referenced_column_id) COLLATE DATABASE_DEFAULT))
         AND NOT EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                          WHERE SchemaSmith.fn_StripBracketWrapping(f.[Schema]) = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                            AND SchemaSmith.fn_StripBracketWrapping(f.[TableName]) = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                            AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = fk.[name] COLLATE DATABASE_DEFAULT)
         AND NOT EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
                          WHERE OBJECT_ID(t.[Schema] + '.' + t.[Name]) = fk.parent_object_id
                            AND @DropForeignKeysRemovedFromProduct = 1 AND ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1)
         AND NOT EXISTS (SELECT 1 FROM #TablesRemovedFromProduct r WITH (NOLOCK) WHERE OBJECT_ID(r.[Schema] + '.' + r.[TableName]) = fk.parent_object_id)

    -- A computed column over a changing column takes the change too: a unique index on it is checked with the computed
    -- expression read over the changed columns.
    IF OBJECT_ID('tempdb..#ComputedOnChanging') IS NOT NULL DROP TABLE #ComputedOnChanging
    SELECT DISTINCT c.[Schema], c.[TableName], [ColumnName] = cc.[name] COLLATE DATABASE_DEFAULT, [Definition] = cc.[definition] COLLATE DATABASE_DEFAULT
      INTO #ComputedOnChanging
      FROM #KeyColumnChanges c WITH (NOLOCK)
      JOIN sys.computed_columns cc ON cc.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
     WHERE cc.[definition] LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(c.[ColumnName]), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'

    -- Only the keys a changing column belongs to, on either side, and the changed full-text key indexes.
    DELETE k FROM #KeyColumnLists k
     WHERE NOT EXISTS (SELECT 1 FROM #FullTextKeyChanges f WITH (NOLOCK)
                        WHERE k.[Kind] = 'unique index' AND f.[Schema] = k.[Schema] AND f.[TableName] = k.[TableName] AND f.[KeyName] = k.[KeyName])
       AND NOT EXISTS (SELECT 1 FROM #KeyColumnLists a WITH (NOLOCK)
                        JOIN #ComputedOnChanging cp WITH (NOLOCK) ON cp.[Schema] = a.[Schema] AND cp.[TableName] = a.[TableName] AND cp.[ColumnName] = a.[ColumnName] COLLATE DATABASE_DEFAULT
                       WHERE a.[Kind] = 'unique index' AND a.[Kind] = k.[Kind] AND a.[Schema] = k.[Schema] AND a.[TableName] = k.[TableName] AND a.[KeyName] = k.[KeyName])
       AND NOT EXISTS (SELECT 1 FROM #KeyColumnLists a WITH (NOLOCK)
                        JOIN #KeyColumnChanges c WITH (NOLOCK)
                          ON (c.[Schema] = a.[Schema] AND c.[TableName] = a.[TableName] AND c.[ColumnName] = a.[ColumnName] COLLATE DATABASE_DEFAULT)
                          OR (a.[Kind] = 'foreign key' AND SchemaSmith.fn_StripBracketWrapping(c.[Schema]) = SchemaSmith.fn_StripBracketWrapping(a.[RelatedSchema])
                              AND SchemaSmith.fn_StripBracketWrapping(c.[TableName]) = SchemaSmith.fn_StripBracketWrapping(a.[RelatedTable])
                              AND c.[ColumnName] = a.[RelatedColumn] COLLATE DATABASE_DEFAULT)
                       WHERE a.[Kind] = k.[Kind] AND a.[Schema] = k.[Schema] AND a.[TableName] = k.[TableName] AND a.[KeyName] = k.[KeyName])

    IF OBJECT_ID('tempdb..#KeyRowChecks') IS NOT NULL DROP TABLE #KeyRowChecks
    CREATE TABLE #KeyRowChecks ([RowId] INT IDENTITY(1, 1) PRIMARY KEY, [Subject] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT, [Finding] NVARCHAR(400) COLLATE DATABASE_DEFAULT, [Stmt] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT,
                                [Shape] BIT NOT NULL DEFAULT 0)

    -- A NULL in a column declared NOT NULL fails the ALTER itself, after the keys on the column came off.
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'column ' + c.[Schema] + '.' + c.[TableName] + '.' + QUOTENAME(c.[ColumnName]) + ' as declared NOT NULL', ' hold NULL',
             'SELECT @n = COUNT_BIG(*) FROM ' + c.[Schema] + '.' + c.[TableName] + ' WHERE ' + QUOTENAME(c.[ColumnName]) + ' IS NULL'
        FROM #KeyColumnChanges c WITH (NOLOCK)
       WHERE c.[ToNotNull] = 1
         AND EXISTS (SELECT 1 FROM #KeyColumnLists k WITH (NOLOCK)
                      WHERE k.[Schema] = c.[Schema] AND k.[TableName] = c.[TableName] AND k.[ColumnName] = c.[ColumnName] COLLATE DATABASE_DEFAULT)
       ORDER BY c.[Schema], c.[TableName], c.[ColumnName]

    -- A unique index: the key values repeated under the new definitions; NULLs group together, as the index counts them.
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'unique index ' + k.[Schema] + '.' + k.[TableName] + '.' + QUOTENAME(k.[KeyName]) + ' as declared', ' share a key value',
             'SELECT @n = ISNULL(SUM(x.c), 0) FROM (SELECT COUNT_BIG(*) AS c FROM ' + k.[Schema] + '.' + k.[TableName] + ISNULL(' WHERE ' + MAX(k.[Filter]), '') +
             ' GROUP BY ' + STUFF((SELECT ', ' + CASE WHEN c.[ColumnName] IS NULL THEN QUOTENAME(e.[ColumnName])
                                                     ELSE 'CAST(' + QUOTENAME(e.[ColumnName]) + ' AS ' + c.[NewType] + ')' + ISNULL(' COLLATE ' + c.[NewCollation], '') END
                                   FROM #KeyColumnLists e WITH (NOLOCK)
                                   LEFT JOIN #KeyColumnChanges c WITH (NOLOCK) ON c.[Schema] = e.[Schema] AND c.[TableName] = e.[TableName] AND c.[ColumnName] = e.[ColumnName] COLLATE DATABASE_DEFAULT
                                  WHERE e.[Kind] = k.[Kind] AND e.[Schema] = k.[Schema] AND e.[TableName] = k.[TableName] AND e.[KeyName] = k.[KeyName]
                                  ORDER BY e.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
             ' HAVING COUNT_BIG(*) > 1) x'
        FROM #KeyColumnLists k WITH (NOLOCK)
       WHERE k.[Kind] = 'unique index'
         AND NOT EXISTS (SELECT 1 FROM #KeyColumnLists a WITH (NOLOCK)
                          JOIN #ComputedOnChanging cp WITH (NOLOCK) ON cp.[Schema] = a.[Schema] AND cp.[TableName] = a.[TableName] AND cp.[ColumnName] = a.[ColumnName] COLLATE DATABASE_DEFAULT
                         WHERE a.[Kind] = k.[Kind] AND a.[Schema] = k.[Schema] AND a.[TableName] = k.[TableName] AND a.[KeyName] = k.[KeyName])
       GROUP BY k.[Kind], k.[Schema], k.[TableName], k.[KeyName]
       ORDER BY k.[Schema], k.[TableName], k.[KeyName]

    -- One over a computed column that reads a changing column: the table's stored columns as the change leaves them, the
    -- computed expression read over those.
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'unique index ' + k.[Schema] + '.' + k.[TableName] + '.' + QUOTENAME(k.[KeyName]) + ' as declared', ' share a key value',
             'SELECT @n = ISNULL(SUM(x.c), 0) FROM (SELECT COUNT_BIG(*) AS c FROM (SELECT ' +
             STUFF((SELECT ', ' + CASE WHEN c.[ColumnName] IS NULL THEN QUOTENAME(sc.[name])
                                       ELSE 'CAST(' + QUOTENAME(sc.[name]) + ' AS ' + c.[NewType] + ')' + ISNULL(' COLLATE ' + c.[NewCollation], '') + ' AS ' + QUOTENAME(sc.[name]) END
                      FROM sys.columns sc
                      LEFT JOIN #KeyColumnChanges c WITH (NOLOCK) ON c.[Schema] = k.[Schema] AND c.[TableName] = k.[TableName] AND c.[ColumnName] = sc.[name] COLLATE DATABASE_DEFAULT
                     WHERE sc.[object_id] = OBJECT_ID(k.[Schema] + '.' + k.[TableName]) AND sc.is_computed = 0
                     ORDER BY sc.column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
             ' FROM ' + k.[Schema] + '.' + k.[TableName] + ') s' + ISNULL(' WHERE ' + MAX(k.[Filter]), '') +
             ' GROUP BY ' + STUFF((SELECT ', ' + ISNULL(cp.[Definition], QUOTENAME(e.[ColumnName]))
                                   FROM #KeyColumnLists e WITH (NOLOCK)
                                   LEFT JOIN #ComputedOnChanging cp WITH (NOLOCK) ON cp.[Schema] = e.[Schema] AND cp.[TableName] = e.[TableName] AND cp.[ColumnName] = e.[ColumnName] COLLATE DATABASE_DEFAULT
                                  WHERE e.[Kind] = k.[Kind] AND e.[Schema] = k.[Schema] AND e.[TableName] = k.[TableName] AND e.[KeyName] = k.[KeyName]
                                  ORDER BY e.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
             ' HAVING COUNT_BIG(*) > 1) x'
        FROM #KeyColumnLists k WITH (NOLOCK)
       WHERE k.[Kind] = 'unique index'
         AND EXISTS (SELECT 1 FROM #KeyColumnLists a WITH (NOLOCK)
                      JOIN #ComputedOnChanging cp WITH (NOLOCK) ON cp.[Schema] = a.[Schema] AND cp.[TableName] = a.[TableName] AND cp.[ColumnName] = a.[ColumnName] COLLATE DATABASE_DEFAULT
                     WHERE a.[Kind] = k.[Kind] AND a.[Schema] = k.[Schema] AND a.[TableName] = k.[TableName] AND a.[KeyName] = k.[KeyName])
       GROUP BY k.[Kind], k.[Schema], k.[TableName], k.[KeyName]
       ORDER BY k.[Schema], k.[TableName], k.[KeyName]

    -- A foreign key: child rows with no parent under the new definitions; a row with a NULL key column passes (MATCH SIMPLE).
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'foreign key ' + k.[Schema] + '.' + k.[TableName] + '.' + QUOTENAME(k.[KeyName]) + ' as declared',
             ' have no matching row in ' + MAX(k.[RelatedSchema]) + '.' + MAX(k.[RelatedTable]),
             'SELECT @n = COUNT_BIG(*) FROM ' + k.[Schema] + '.' + k.[TableName] + ' ch WHERE ' +
             STUFF((SELECT ' AND ch.' + QUOTENAME(e.[ColumnName]) + ' IS NOT NULL'
                      FROM #KeyColumnLists e WITH (NOLOCK)
                     WHERE e.[Kind] = k.[Kind] AND e.[Schema] = k.[Schema] AND e.[TableName] = k.[TableName] AND e.[KeyName] = k.[KeyName]
                     ORDER BY e.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 5, '') +
             ' AND NOT EXISTS (SELECT 1 FROM ' + MAX(k.[RelatedSchema]) + '.' + MAX(k.[RelatedTable]) + ' pa WHERE ' +
             STUFF((SELECT ' AND ' + CASE WHEN pc.[ColumnName] IS NULL THEN 'pa.' + QUOTENAME(e.[RelatedColumn])
                                          ELSE 'CAST(pa.' + QUOTENAME(e.[RelatedColumn]) + ' AS ' + pc.[NewType] + ')' + ISNULL(' COLLATE ' + pc.[NewCollation], '') END +
                                   ' = ' + CASE WHEN cc2.[ColumnName] IS NULL THEN 'ch.' + QUOTENAME(e.[ColumnName])
                                                ELSE 'CAST(ch.' + QUOTENAME(e.[ColumnName]) + ' AS ' + cc2.[NewType] + ')' + ISNULL(' COLLATE ' + cc2.[NewCollation], '') END
                      FROM #KeyColumnLists e WITH (NOLOCK)
                      LEFT JOIN #KeyColumnChanges cc2 WITH (NOLOCK) ON cc2.[Schema] = e.[Schema] AND cc2.[TableName] = e.[TableName] AND cc2.[ColumnName] = e.[ColumnName] COLLATE DATABASE_DEFAULT
                      LEFT JOIN #KeyColumnChanges pc WITH (NOLOCK) ON SchemaSmith.fn_StripBracketWrapping(pc.[Schema]) = SchemaSmith.fn_StripBracketWrapping(e.[RelatedSchema])
                                                                  AND SchemaSmith.fn_StripBracketWrapping(pc.[TableName]) = SchemaSmith.fn_StripBracketWrapping(e.[RelatedTable])
                                                                  AND pc.[ColumnName] = e.[RelatedColumn] COLLATE DATABASE_DEFAULT
                     WHERE e.[Kind] = k.[Kind] AND e.[Schema] = k.[Schema] AND e.[TableName] = k.[TableName] AND e.[KeyName] = k.[KeyName]
                     ORDER BY e.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 5, '') + ')'
        FROM #KeyColumnLists k WITH (NOLOCK)
       WHERE k.[Kind] = 'foreign key'
       GROUP BY k.[Kind], k.[Schema], k.[TableName], k.[KeyName]
       ORDER BY k.[Schema], k.[TableName], k.[KeyName]

    -- A foreign key whose sides would differ in type, length or collation once the columns change: SQL Server refuses to
    -- put it back (1778, 1753, 1757) though no row breaks it. A zero-row SELECT INTO gives each side's final type to compare.
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt], [Shape])
      SELECT 'foreign key ' + k.[Schema] + '.' + k.[TableName] + '.' + QUOTENAME(k.[KeyName]) + ' as declared',
             ': its columns would differ in type or collation from the ones they reference in ' + MAX(k.[RelatedSchema]) + '.' + MAX(k.[RelatedTable]) + ', which SQL Server refuses',
             'SELECT TOP (0) ' +
             STUFF((SELECT ', ' + CASE WHEN pc.[ColumnName] IS NULL THEN 'pa.' + QUOTENAME(e.[RelatedColumn])
                                       ELSE 'CAST(pa.' + QUOTENAME(e.[RelatedColumn]) + ' AS ' + pc.[NewType] + ')' +
                                            CASE WHEN pc.[NewCollation] IS NOT NULL THEN ' COLLATE ' + pc.[NewCollation]
                                                 WHEN pc.[NewType] LIKE '%CHAR%' THEN ' COLLATE DATABASE_DEFAULT' ELSE '' END END +
                                  ' AS [p' + CAST(e.[Ordinal] AS NVARCHAR(10)) + '], ' +
                                  CASE WHEN cc2.[ColumnName] IS NULL THEN 'ch.' + QUOTENAME(e.[ColumnName])
                                       ELSE 'CAST(ch.' + QUOTENAME(e.[ColumnName]) + ' AS ' + cc2.[NewType] + ')' +
                                            CASE WHEN cc2.[NewCollation] IS NOT NULL THEN ' COLLATE ' + cc2.[NewCollation]
                                                 WHEN cc2.[NewType] LIKE '%CHAR%' THEN ' COLLATE DATABASE_DEFAULT' ELSE '' END END +
                                  ' AS [c' + CAST(e.[Ordinal] AS NVARCHAR(10)) + ']'
                      FROM #KeyColumnLists e WITH (NOLOCK)
                      LEFT JOIN #KeyColumnChanges cc2 WITH (NOLOCK) ON cc2.[Schema] = e.[Schema] AND cc2.[TableName] = e.[TableName] AND cc2.[ColumnName] = e.[ColumnName] COLLATE DATABASE_DEFAULT
                      LEFT JOIN #KeyColumnChanges pc WITH (NOLOCK) ON SchemaSmith.fn_StripBracketWrapping(pc.[Schema]) = SchemaSmith.fn_StripBracketWrapping(e.[RelatedSchema])
                                                                  AND SchemaSmith.fn_StripBracketWrapping(pc.[TableName]) = SchemaSmith.fn_StripBracketWrapping(e.[RelatedTable])
                                                                  AND pc.[ColumnName] = e.[RelatedColumn] COLLATE DATABASE_DEFAULT
                     WHERE e.[Kind] = k.[Kind] AND e.[Schema] = k.[Schema] AND e.[TableName] = k.[TableName] AND e.[KeyName] = k.[KeyName]
                     ORDER BY e.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
             ' INTO #ss_fk_shape FROM ' + MAX(k.[RelatedSchema]) + '.' + MAX(k.[RelatedTable]) + ' pa CROSS JOIN ' + k.[Schema] + '.' + k.[TableName] + ' ch; ' +
             'SELECT @n = COUNT_BIG(*) FROM tempdb.sys.columns p JOIN tempdb.sys.columns c ON c.[object_id] = p.[object_id] AND c.[name] = ''c'' + SUBSTRING(p.[name], 2, 10) ' +
             'WHERE p.[object_id] = OBJECT_ID(''tempdb..#ss_fk_shape'') AND p.[name] LIKE ''p%'' ' +
             'AND (p.user_type_id <> c.user_type_id OR p.max_length <> c.max_length OR p.[precision] <> c.[precision] OR p.scale <> c.scale ' +
             'OR ISNULL(p.collation_name, '''') <> ISNULL(c.collation_name, '''')); DROP TABLE #ss_fk_shape', 1
        FROM #KeyColumnLists k WITH (NOLOCK)
       WHERE k.[Kind] = 'foreign key'
       GROUP BY k.[Kind], k.[Schema], k.[TableName], k.[KeyName]
       ORDER BY k.[Schema], k.[TableName], k.[KeyName]

    -- A check on a column that changes online is dropped before the change and the declared one added after it, outside
    -- any transaction (an online change cannot share one without blocking the table), so rows the declared check refuses
    -- would leave neither. It is read here over the stored values; a row it leaves unknown (NULL) passes, as a check does.
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'check constraint ' + ck.[Schema] + '.' + ck.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName])) + ' as declared', ' break it',
             'SELECT @n = COUNT_BIG(*) FROM ' + ck.[Schema] + '.' + ck.[TableName] + ' WHERE NOT (' + ck.[Expression] + ')'
        FROM #CheckConstraints ck WITH (NOLOCK)
       WHERE ISNULL(ck.[Validated], 1) = 1
         AND EXISTS (SELECT 1 FROM #ColumnOnline co WITH (NOLOCK)
                      WHERE co.[Schema] = ck.[Schema] AND co.[TableName] = ck.[TableName] AND co.[Form] = 'online'
                        AND ck.[Expression] LIKE '%' + REPLACE(REPLACE(REPLACE(SchemaSmith.fn_StripBracketWrapping(co.[ColumnName]), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%')
       ORDER BY ck.[Schema], ck.[TableName], ck.[ConstraintName]
    INSERT INTO #KeyRowChecks ([Subject], [Finding], [Stmt])
      SELECT 'check on column ' + c.[Schema] + '.' + c.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])) + ' as declared', ' break it',
             'SELECT @n = COUNT_BIG(*) FROM ' + c.[Schema] + '.' + c.[TableName] + ' WHERE NOT (' + c.[CheckExpression] + ')'
        FROM #Columns c WITH (NOLOCK)
       WHERE RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
         AND EXISTS (SELECT 1 FROM #ColumnOnline co WITH (NOLOCK)
                      WHERE co.[Schema] = c.[Schema] AND co.[TableName] = c.[TableName] AND co.[Form] = 'online'
                        AND SchemaSmith.fn_StripBracketWrapping(co.[ColumnName]) = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]))
       ORDER BY c.[Schema], c.[TableName], c.[ColumnName]

    DECLARE @v_KeyCheckId INT, @v_KeyCheckSubject NVARCHAR(MAX), @v_KeyCheckFinding NVARCHAR(400), @v_KeyCheckSql NVARCHAR(MAX), @v_KeyCheckRows BIGINT,
            @v_KeyCheckMessage NVARCHAR(MAX), @v_KeyChecksRefused INT = 0, @v_KeyCheckShape BIT
    SELECT @v_KeyCheckId = MIN([RowId]) FROM #KeyRowChecks WITH (NOLOCK)
    WHILE @v_KeyCheckId IS NOT NULL
    BEGIN
      SELECT @v_KeyCheckSubject = [Subject], @v_KeyCheckFinding = [Finding], @v_KeyCheckSql = [Stmt], @v_KeyCheckShape = [Shape] FROM #KeyRowChecks WITH (NOLOCK) WHERE [RowId] = @v_KeyCheckId
      SET @v_KeyCheckRows = 0
      IF @WhatIf = 0
        EXEC sp_executesql @v_KeyCheckSql, N'@n BIGINT OUTPUT', @n = @v_KeyCheckRows OUTPUT
      ELSE
      -- A type the server does not change the column to, or a stored value that does not convert, ends a deploy here. A
      -- preview goes on, so that it lists the rest; it names the column itself once all is listed.
      BEGIN TRY
        EXEC sp_executesql @v_KeyCheckSql, N'@n BIGINT OUTPUT', @n = @v_KeyCheckRows OUTPUT
      END TRY
      BEGIN CATCH
        SET @v_KeyCheckRows = 0
        SET @v_KeyCheckMessage = ERROR_MESSAGE()
        IF ERROR_NUMBER() NOT IN (206, 220, 232, 235, 241, 242, 244, 245, 248, 257, 295, 296, 529, 2628, 8114, 8115, 8152, 8169)
          RAISERROR('%s', 16, 1, @v_KeyCheckMessage)
      END CATCH
      IF @v_KeyCheckRows > 0
      BEGIN
        SET @v_KeyChecksRefused = @v_KeyChecksRefused + 1
        SET @v_KeyCheckMessage = CASE WHEN @WhatIf = 1 THEN '  WARNING: Would refuse ' + @v_KeyCheckSubject
                                              ELSE '  ' + UPPER(LEFT(@v_KeyCheckSubject, 1)) + SUBSTRING(@v_KeyCheckSubject, 2, 4000) END +
                                         CASE WHEN @v_KeyCheckShape = 1 THEN '' ELSE ': ' + CAST(@v_KeyCheckRows AS NVARCHAR(20)) + ' row(s)' END +
                                         @v_KeyCheckFinding + '; the column, its keys and its checks stay as they are'
        RAISERROR('%s', 10, 100, @v_KeyCheckMessage) WITH NOWAIT
        -- What stored rows decide only warns: a script of the package may correct them first.
        IF @WhatIf = 1 AND @v_KeyCheckShape = 0
          INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
          SELECT @@SPID, CASE WHEN @v_KeyCheckSubject LIKE 'unique index %' THEN 'index' WHEN @v_KeyCheckSubject LIKE 'foreign key %' THEN 'foreignKey'
                              WHEN @v_KeyCheckSubject LIKE 'check constraint %' THEN 'constraint' ELSE 'column' END,
                 LEFT(SUBSTRING(s.[Named], CHARINDEX('[', s.[Named]), 4000), 400), 'wouldFail', LEFT(CAST(@v_KeyCheckRows AS NVARCHAR(20)) + ' row(s)' + @v_KeyCheckFinding, 400)
            FROM (SELECT [Named] = LEFT(@v_KeyCheckSubject, LEN(@v_KeyCheckSubject) - CASE WHEN RIGHT(@v_KeyCheckSubject, 9) = ' NOT NULL' THEN 21 ELSE 12 END)) s
        IF @WhatIf = 1 AND @v_KeyCheckShape = 1
          INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
          VALUES (@@SPID, 'foreignKey', LEFT(REPLACE(REPLACE(@v_KeyCheckSubject, 'foreign key ', ''), ' as declared', ''), 400), 'wouldRefuse', LTRIM(STUFF(@v_KeyCheckFinding, 1, CASE WHEN LEFT(@v_KeyCheckFinding, 1) IN (':', ',') THEN 1 ELSE 0 END, '')))
      END
      SELECT @v_KeyCheckId = MIN([RowId]) FROM #KeyRowChecks WITH (NOLOCK) WHERE [RowId] > @v_KeyCheckId
    END
    IF @v_KeyChecksRefused > 0 AND @WhatIf = 0
      RAISERROR('Stored rows or column types break a unique index, foreign key, check or NOT NULL as declared; nothing was changed. The log above names each.', 16, 1)
  END

  -- The destructive-change gate (H3) runs before every step that takes something away, a dropped schema-bound module and
  -- system versioning switched off among them, and before the rebuilds: a rebuild copies only the declared columns, so a column
  -- the package stopped declaring, or a narrowed one, is lost there just as an in-place drop would lose it.
  RAISERROR('Check destructive changes', 10, 100) WITH NOWAIT
  EXEC SchemaSmith.DestructiveChangeGate @Policy = @DestructiveChangePolicy, @Accept = @AcceptDestructive, @WhatIf = @WhatIf, @IncludeColumns = 1

  RAISERROR('Check for SCHEMABINDING dependents blocking column changes', 10, 100) WITH NOWAIT
  -- SQL Server refuses ALTER COLUMN while a SCHEMABINDING module references the column, with error 4922
  -- ("one or more objects access this column") -- which names neither the module nor what to do about it.
  -- The catalog knows both before the attempt, so say so instead of letting the engine's message through.
  --
  -- SchemaSmith does not drop these on its own initiative: a schemabound view or function is a SCRIPTED
  -- object it does not own, so dropping one it cannot recreate would destroy something the package never
  -- described. The supported answer is to move the module into a schema-bound object folder, which the
  -- deploy drops before the table work and the after-tables object pass puts back in the same run.
  --
  -- sys.sql_modules.is_schema_bound and sys.sql_expression_dependencies both predate the 2008 floor, so
  -- these are safe to reference statically.
  IF EXISTS (SELECT 1 FROM #ColumnChanges WITH (NOLOCK))
  BEGIN
    -- The chain is TRANSITIVE, and the catalog does not hand it over. sys.sql_expression_dependencies
    -- reports only the module bound DIRECTLY to the table, so a flat list holds the inner view but not an
    -- outer one bound to it -- and dropping the inner one then fails with "because it is being referenced
    -- by object <outer>". Walk it, record how deep each module sits, and drop deepest-first. This is the
    -- ordering #323 asked for.
    IF OBJECT_ID('tempdb..#SbChain') IS NOT NULL DROP TABLE #SbChain
    ;WITH SbWalk AS (
      SELECT d.referencing_id AS ModuleId, 1 AS Depth,
             CONVERT(NVARCHAR(600), cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]) AS Blocks
        FROM #ColumnChanges cc WITH (NOLOCK)
        JOIN sys.sql_expression_dependencies d
          ON d.referenced_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
        JOIN sys.sql_modules m
          ON m.[object_id] = d.referencing_id AND m.is_schema_bound = 1
       WHERE (d.referenced_minor_id = 0
          OR d.referenced_minor_id = COLUMNPROPERTY(d.referenced_id,
                 SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]), 'ColumnId'))
         AND (cc.[DefinitionChanged] = 1 OR cc.[SpecialColumnScript] LIKE '%MASKED%')  -- #509
      UNION ALL
      -- A module bound to a module already in the chain must come out BEFORE it. The depth cap is a
      -- cycle guard: SQL Server does not permit a schemabinding cycle, but a recursive CTE with no
      -- ceiling turns any catalog oddity into a runaway query rather than an error.
      SELECT d.referencing_id, w.Depth + 1, w.Blocks
        FROM SbWalk w
        JOIN sys.sql_expression_dependencies d ON d.referenced_id = w.ModuleId
        JOIN sys.sql_modules m
          ON m.[object_id] = d.referencing_id AND m.is_schema_bound = 1
       WHERE w.Depth < 32
    )
    SELECT ModuleId, MAX(Depth) AS Depth, MIN(Blocks) AS Blocks
      INTO #SbChain
      FROM SbWalk
     GROUP BY ModuleId
    OPTION (MAXRECURSION 32)

    -- An indexed view is dropped and recreated by IndexedViewQuench already, so it is not ours to name
    -- or to drop. Removing it here keeps both the blocked list and the drop chain honest.
    DELETE #SbChain
      FROM #SbChain c
     WHERE EXISTS (SELECT 1 FROM sys.indexes i
                    WHERE i.[object_id] = c.ModuleId AND i.index_id > 0)
    DECLARE @v_SbBlocked NVARCHAR(MAX) =
      STUFF((SELECT ', ' + OBJECT_SCHEMA_NAME(c.ModuleId) + '.' + OBJECT_NAME(c.ModuleId) + ' (blocks ' + c.Blocks + ')'
               FROM #SbChain c
              ORDER BY c.Depth, OBJECT_NAME(c.ModuleId)
                FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

    -- WITH ENCRYPTION returns NULL from OBJECT_DEFINITION, so NOTHING can put such a module back --
    -- not SchemaSmith, and not the package's own script, which could not have been extracted from the
    -- server either. Dropping one would be unrecoverable, so it is refused even when the option is on,
    -- and refused BEFORE anything is dropped so a partial run cannot leave it destroyed.
    DECLARE @v_SbEncrypted NVARCHAR(MAX) =
      STUFF((SELECT ', ' + OBJECT_SCHEMA_NAME(c.ModuleId) + '.' + OBJECT_NAME(c.ModuleId)
               FROM #SbChain c
              WHERE OBJECT_DEFINITION(c.ModuleId) IS NULL
              ORDER BY OBJECT_NAME(c.ModuleId)
                FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

    IF @v_SbEncrypted IS NOT NULL
      RAISERROR('Column change blocked by an ENCRYPTED schema-bound module: %s. Its definition cannot be read from the server, so nothing can recreate it once dropped -- DropSchemaBoundDependents deliberately does not extend to it. Remove SCHEMABINDING or the encryption from the listed module(s).', 16, 1, @v_SbEncrypted)

    IF @v_SbBlocked IS NOT NULL AND @DropSchemaBoundDependents = 0
      RAISERROR('Column change blocked by SCHEMABINDING: %s. SQL Server will not alter a column while a schema-bound module references it, and SchemaSmith will not drop a scripted object it cannot put back. Move the listed module(s) into a schema-bound object folder (QuenchSlot AfterTablesObjects) and set DropSchemaBoundDependents so the deploy can drop them around the table work and the after-tables object pass recreates them, or remove SCHEMABINDING from them.', 16, 1, @v_SbBlocked)

    -- Only a module the package declares is put back by this run, so when the deploy says what it declares
    -- (#DeclaredModules, staged by SchemaQuench) one it does not stops the deploy by name before anything is dropped
    -- (#542). Dropping it would lose it, at exit 0.
    IF @v_SbBlocked IS NOT NULL AND @DropSchemaBoundDependents = 1 AND OBJECT_ID('tempdb..#DeclaredModules') IS NOT NULL
    BEGIN
      DECLARE @v_SbUndeclared NVARCHAR(MAX) =
        STUFF((SELECT ', ' + OBJECT_SCHEMA_NAME(c.ModuleId) + '.' + OBJECT_NAME(c.ModuleId)
                 FROM #SbChain c
                WHERE NOT EXISTS (SELECT 1 FROM #DeclaredModules m
                                   WHERE m.[Schema] = OBJECT_SCHEMA_NAME(c.ModuleId) COLLATE DATABASE_DEFAULT
                                     AND m.[Name] = OBJECT_NAME(c.ModuleId) COLLATE DATABASE_DEFAULT)
                ORDER BY OBJECT_NAME(c.ModuleId)
                  FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
      IF @v_SbUndeclared IS NOT NULL
        RAISERROR('Column change blocked by SCHEMABINDING: %s, which the package does not declare, so nothing in this run could put it back and SchemaSmith will not drop it. Add its script to a schema-bound object folder (QuenchSlot AfterTablesObjects), or remove SCHEMABINDING from it. Nothing was changed.', 16, 1, @v_SbUndeclared)
    END

    IF @v_SbBlocked IS NOT NULL AND @DropSchemaBoundDependents = 1
    BEGIN
      -- A DROP takes the module's grants and extended properties with it, and its script does not carry them. They are
      -- captured here and put back by SchemaQuench once the run has re-created the module.
      IF @WhatIf = 0 AND OBJECT_ID('tempdb..#PreservedModulePermissions') IS NOT NULL
      BEGIN
        DECLARE @v_SbId INT, @v_SbSchema NVARCHAR(128), @v_SbName NVARCHAR(128), @v_SbPermissions NVARCHAR(MAX)
        DECLARE sb_permissions CURSOR LOCAL FAST_FORWARD FOR SELECT ModuleId FROM #SbChain
        OPEN sb_permissions
        FETCH NEXT FROM sb_permissions INTO @v_SbId
        WHILE @@FETCH_STATUS = 0
        BEGIN
          SELECT @v_SbSchema = OBJECT_SCHEMA_NAME(@v_SbId), @v_SbName = OBJECT_NAME(@v_SbId)
          EXEC SchemaSmith.CapturePermissions @Schema = @v_SbSchema, @Name = @v_SbName, @Script = @v_SbPermissions OUTPUT
          IF @v_SbPermissions IS NOT NULL
            INSERT #PreservedModulePermissions ([ObjectType], [Schema], [Name], [Script])
              VALUES (CASE WHEN OBJECTPROPERTY(@v_SbId, 'IsView') = 1 THEN 'view' ELSE 'function' END, @v_SbSchema, @v_SbName, @v_SbPermissions)
          FETCH NEXT FROM sb_permissions INTO @v_SbId
        END
        CLOSE sb_permissions
        DEALLOCATE sb_permissions
      END

      -- The audit is written set-based here rather than generated into the script below, so this proc
      -- has two levels of quoting instead of three.
      INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
        SELECT @@SPID, 'schemaBoundModule',
               OBJECT_SCHEMA_NAME(c.ModuleId) + '.' + OBJECT_NAME(c.ModuleId),
               CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
          FROM #SbChain c

      -- Deepest first: an outer module bound to an inner one has to come out before it.
      DECLARE @v_SbDropSql NVARCHAR(MAX) =
        (SELECT 'RAISERROR(''  Drop schema-bound module '
                + REPLACE(REPLACE(OBJECT_SCHEMA_NAME(c.ModuleId), '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(OBJECT_NAME(c.ModuleId), '''', ''''''), '%', '%%')
                + ' - blocks a column change; the after-tables object pass recreates it'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                + 'DROP ' + CASE WHEN so.type = 'V' THEN 'VIEW' ELSE 'FUNCTION' END + ' '
                + QUOTENAME(OBJECT_SCHEMA_NAME(c.ModuleId)) + '.'
                + QUOTENAME(OBJECT_NAME(c.ModuleId)) + CHAR(13) + CHAR(10)
           FROM #SbChain c
           JOIN sys.objects so ON so.[object_id] = c.ModuleId
          ORDER BY c.Depth DESC, OBJECT_NAME(c.ModuleId)
            FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')

      IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SbDropSql ELSE EXEC(@v_SbDropSql)
    END
  END

  IF @WhatIf = 1 AND EXISTS (SELECT 1 FROM #SbPolicies)
  BEGIN
    RAISERROR('Drop Schema-Bound Security Policies Over Changing Columns', 10, 100) WITH NOWAIT
    INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
      SELECT @@SPID, 'securityPolicy', PARSENAME([PolicyName], 2) + '.' + PARSENAME([PolicyName], 1), 'wouldDrop' FROM #SbPolicies
    SELECT @v_SQL = (SELECT 'RAISERROR(''  Drop security policy ' + REPLACE(REPLACE([PolicyName], '''', ''''''), '%', '%%') + ' - it reads a changing column; created again after the column pass'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                              + 'DROP SECURITY POLICY ' + [PolicyName] + CHAR(13) + CHAR(10)
                         FROM #SbPolicies ORDER BY [PolicyName]
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC SchemaSmith.PrintWithNoWait @v_SQL
  END
  DECLARE @v_PolicyUnit BIT = 0

  RAISERROR('Elect tables for rebuild', 10, 100) WITH NOWAIT

  RAISERROR('Turn off Temporal Tracking for tables no longer defined temporal', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Turn OFF Temporal Tracking for ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' SET (SYSTEM_VERSIONING = OFF);' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' DROP PERIOD FOR SYSTEM_TIME;' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''temporal'', ''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           WHERE t.IsTemporal = 0
                             AND OBJECTPROPERTY(OBJECT_ID([Schema] + '.' + [Name]), 'TableTemporalType') = 2
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  IF EXISTS (SELECT 1 FROM #RebuildElection)
  BEGIN
    -- RebuildTable's own transaction nests in this one, and its rollback takes both back.
    IF @WhatIf = 0 AND EXISTS (SELECT 1 FROM #SbPolicies)
    BEGIN
      RAISERROR('Drop Schema-Bound Security Policies Over Changing Columns', 10, 100) WITH NOWAIT
      SET XACT_ABORT ON
      BEGIN TRANSACTION
      SET @v_PolicyUnit = 1
      INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
        SELECT @@SPID, 'securityPolicy', PARSENAME([PolicyName], 2) + '.' + PARSENAME([PolicyName], 1), 'dropped' FROM #SbPolicies
      SELECT @v_SQL = (SELECT 'RAISERROR(''  Drop security policy ' + REPLACE(REPLACE([PolicyName], '''', ''''''), '%', '%%') + ' - it reads a changing column; created again after the column pass'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                              + 'DROP SECURITY POLICY ' + [PolicyName] + CHAR(13) + CHAR(10)
                         FROM #SbPolicies ORDER BY [PolicyName]
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
      EXEC(@v_SQL)
    END
    DECLARE @v_RebuildSchema NVARCHAR(500), @v_RebuildTable NVARCHAR(500)
    DECLARE rebuild_cursor CURSOR LOCAL FAST_FORWARD FOR
      SELECT [Schema], [TableName] FROM #RebuildElection
    OPEN rebuild_cursor
    FETCH NEXT FROM rebuild_cursor INTO @v_RebuildSchema, @v_RebuildTable
    WHILE @@FETCH_STATUS = 0
    BEGIN
      -- @WhatIf goes straight through: RebuildTable prints its whole sequence and records 'wouldRebuild'
      -- without executing anything, and it applies its refusals in BOTH modes. So a policy that elects a
      -- rebuild on a BLOCKED table (temporal, CDC, replicated, Change Tracking) surfaces RebuildTable's
      -- refusal as an error and the quench fails -- deliberately. It does NOT quietly fall back to
      -- altering in place: that would let a package ask for a rebuild and silently get something else,
      -- and the states that block a rebuild are exactly the ones where that difference matters.
      EXEC SchemaSmith.RebuildTable @p_Schema = @v_RebuildSchema, @p_Table = @v_RebuildTable, @p_WhatIf = @WhatIf,
                                    @p_DropUndeclaredKeys = @DropForeignKeysRemovedFromProduct,
                                    @p_DropUnknownIndexes = @DropUnknownIndexes, @p_DropIndexesRemovedFromProduct = @DropIndexesRemovedFromProduct,
                                    @p_DropUndeclaredChecks = @DropCheckConstraintsRemovedFromProduct, @p_DropUndeclaredStatistics = @DropStatisticsRemovedFromProduct
      FETCH NEXT FROM rebuild_cursor INTO @v_RebuildSchema, @v_RebuildTable
    END
    CLOSE rebuild_cursor
    DEALLOCATE rebuild_cursor
    IF @v_PolicyUnit = 1
    BEGIN
      RAISERROR('Create Again The Security Policies Dropped For The Column Pass', 10, 100) WITH NOWAIT
      SELECT @v_SQL = (SELECT [CreateSql] + CHAR(13) + CHAR(10) FROM #SbPolicies ORDER BY [PolicyName]
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
      EXEC(@v_SQL)
      INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
        SELECT @@SPID, 'securityPolicy', PARSENAME([PolicyName], 2) + '.' + PARSENAME([PolicyName], 1), 'created'
          FROM #SbPolicies
      COMMIT TRANSACTION
      SET XACT_ABORT OFF
      SET @v_PolicyUnit = 0
    END

    -- BYPASS THE IN-PLACE COLUMN PHASES. Every column pass below -- the data-preserving swaps, the
    -- computed-column drop-and-recreate, the by-absence column drops -- and every dependent cleanup that
    -- clears the way for one (index, statistics, fulltext, default, check) drives off #ColumnChanges.
    -- Emptying it for a rebuilt table is therefore the WHOLE bypass, in one place, instead of a
    -- "was it rebuilt?" test threaded through a dozen queries where one missed site leaves the table both
    -- rebuilt AND altered. It is also simply true: the replacement was built to the declared definition,
    -- so it has no pending column change left to apply.
    DELETE cc
      FROM #ColumnChanges cc
      JOIN #RebuildElection r WITH (NOLOCK) ON r.[Schema] = cc.[Schema] AND r.[TableName] = cc.[TableName]
    DELETE p
      FROM #SbPolicies p
      WHERE NOT EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d
                          JOIN #ColumnChanges cc WITH (NOLOCK) ON d.referenced_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                         WHERE d.referencing_id = OBJECT_ID(p.[PolicyName]))

    -- The rebuild drops the old table whole and its extended properties go with it. The ownership stamp
    -- further down re-adds ProductName only for tables MISSING from #TableProperties -- a snapshot taken
    -- before the rebuild -- so a rebuilt table would come back unowned and the next deploy would not
    -- recognise it as this product's. Drop its snapshot row so the stamp sees it as missing and re-applies.
    DELETE tp
      FROM #TableProperties tp
      JOIN #RebuildElection r WITH (NOLOCK) ON r.[Schema] = tp.[Schema]
                                           AND SchemaSmith.fn_StripBracketWrapping(r.[TableName]) = tp.TableName

    -- Same staleness on the index side: these rows describe indexes the rebuild took with the table. A key it put on the
    -- new table stays listed: one the product no longer declares is dropped below, as on a table that is not rebuilt.
    DELETE ip
      FROM #IndexProperties ip
      JOIN #RebuildElection r WITH (NOLOCK) ON r.[Schema] = ip.[Schema] AND r.[TableName] = ip.TableName
     WHERE NOT EXISTS (SELECT 1 FROM sys.indexes i
                        WHERE i.[object_id] = OBJECT_ID(ip.[Schema] + '.' + ip.TableName) AND i.[name] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(ip.[IndexName])
                          AND (i.is_unique = 1 OR i.[type] = 1))
    DELETE ir
      FROM #IndexesRemovedFromProduct ir
      JOIN #RebuildElection r WITH (NOLOCK) ON r.[Schema] = ir.[Schema] AND r.[TableName] = ir.TableName
     WHERE NOT EXISTS (SELECT 1 FROM sys.indexes i
                        WHERE i.[object_id] = OBJECT_ID(ir.[Schema] + '.' + ir.TableName) AND i.[name] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(ir.[IndexName])
                          AND (i.is_unique = 1 OR i.[type] = 1))
  END

  -- Every refusal in this step comes before the first drop (#511), and dropping a table is the drop that loses most:
  -- a refused deploy used to have destroyed the tables the package no longer declares, rows included.
  IF @DropTablesRemovedFromProduct = 1
    EXEC SchemaSmith.DropTablesRemovedFromProduct @ProductName = @ProductName, @WhatIf = @WhatIf

  -- No-drop protection tier (#270): when protected mode is active the caller forces
  -- @DropForeignKeysRemovedFromProduct to 0 so the drop block below never runs. Record the foreign
  -- keys that WOULD have been dropped by absence (present on the table, absent from the package,
  -- and the per-table cascade tightening not opting out) to the ChangeAudit seam as 'dropSuppressed' so
  -- the run can surface a manifest. Audit rows only -- no DDL -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture foreign keys suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Foreign key ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(fk.[name] COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE(t.[Schema] + '.' + t.[Name] + '.' + fk.[name] COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM #Tables t WITH (NOLOCK)
      JOIN sys.foreign_keys fk ON fk.parent_object_id = OBJECT_ID(t.[Schema] + '.' + t.[Name])
      WHERE NOT EXISTS (SELECT * FROM #ForeignKeys fk2 WITH (NOLOCK) WHERE t.[Schema] = fk2.[Schema] AND t.[Name] = fk2.[TableName] AND fk.[name] = SchemaSmith.fn_StripBracketWrapping(fk2.[KeyName]))
        AND ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  RAISERROR('Collect Foreign Keys To Drop', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#FKsToDrop') IS NOT NULL DROP TABLE #FKsToDrop
  SELECT t.[Schema], [TableName] = t.[Name], [FKName] = fk.[Name] COLLATE DATABASE_DEFAULT
    INTO #FKsToDrop
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.foreign_keys fk ON fk.parent_object_id = OBJECT_ID(t.[Schema] + '.' + t.[Name])
    WHERE NOT EXISTS (SELECT * FROM #ForeignKeys fk2 WITH (NOLOCK) WHERE t.[Schema] = fk2.[Schema] AND t.[Name] = fk2.[TableName] AND fk.[name] = SchemaSmith.fn_StripBracketWrapping(fk2.[KeyName]))
      AND @DropForeignKeysRemovedFromProduct = 1
      AND ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1

  -- A table rebuild above set aside the keys that reference it (RebuildTable). One on this product's own table that the
  -- package does not declare would be dropped here had the rebuild not taken it first, so it is not put back.
  IF @WhatIf = 1 AND @DropForeignKeysRemovedFromProduct = 1 AND OBJECT_ID('tempdb..#SchemaSmithSetAsideGivenUp') IS NOT NULL
    INSERT #SchemaSmithSetAsideGivenUp ([ChildSchema], [ChildTable], [KeyName])
      SELECT sa.[ChildSchema], sa.[ChildTable], sa.[KeyName]
        FROM SchemaSmith.RebuildSetAsideForeignKeys sa
        JOIN #Tables t WITH (NOLOCK) ON SchemaSmith.fn_StripBracketWrapping(t.[Schema]) = sa.[ChildSchema] COLLATE DATABASE_DEFAULT
                                    AND SchemaSmith.fn_StripBracketWrapping(t.[Name]) = sa.[ChildTable] COLLATE DATABASE_DEFAULT
       WHERE ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1
         AND NOT EXISTS (SELECT 1 FROM #ForeignKeys fk2 WITH (NOLOCK)
                          WHERE fk2.[Schema] = t.[Schema] AND fk2.[TableName] = t.[Name]
                            AND SchemaSmith.fn_StripBracketWrapping(fk2.[KeyName]) = sa.[KeyName] COLLATE DATABASE_DEFAULT)
  IF @WhatIf = 0 AND @DropForeignKeysRemovedFromProduct = 1
    DELETE sa FROM SchemaSmith.RebuildSetAsideForeignKeys sa
      JOIN #Tables t WITH (NOLOCK) ON SchemaSmith.fn_StripBracketWrapping(t.[Schema]) = sa.[ChildSchema] COLLATE DATABASE_DEFAULT
                                  AND SchemaSmith.fn_StripBracketWrapping(t.[Name]) = sa.[ChildTable] COLLATE DATABASE_DEFAULT
     WHERE ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1
       AND NOT EXISTS (SELECT 1 FROM #ForeignKeys fk2 WITH (NOLOCK)
                        WHERE fk2.[Schema] = t.[Schema] AND fk2.[TableName] = t.[Name]
                          AND SchemaSmith.fn_StripBracketWrapping(fk2.[KeyName]) = sa.[KeyName] COLLATE DATABASE_DEFAULT)

  -- WhatIf drops nothing, so a key an earlier step would drop is still in the catalog here; preview it once.
  IF @WhatIf = 1
    DELETE df FROM #FKsToDrop df
     WHERE EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                    WHERE a.SessionId = @@SPID AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                        = REPLACE(REPLACE(df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName], '[', ''), ']', '') COLLATE DATABASE_DEFAULT)

  RAISERROR('Drop Foreign Keys No Longer Defined In The Product', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping foreign Key ' + REPLACE(REPLACE(df.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(df.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(df.[FKName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((df.[Schema] + '.' + QUOTENAME(df.[FKName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + df.[Schema] + '.' + df.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(df.[FKName]) + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #FKsToDrop df WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'foreignKey'/'dropped' audit above.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName], 'wouldDrop'
        FROM #FKsToDrop df WITH (NOLOCK)

  RAISERROR('Identify Fulltext Indexes To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#FTIndexesToDropForChanges') IS NOT NULL DROP TABLE #FTIndexesToDropForChanges
  SELECT DISTINCT cc.[Schema], cc.[TableName]
    INTO #FTIndexesToDropForChanges
    FROM sys.fulltext_index_columns ic
    JOIN #ColumnChanges cc WITH (NOLOCK) ON ic.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                        AND COL_NAME(ic.[object_id], ic.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)
                                        AND cc.[DefinitionChanged] = 1  -- #509
                                        AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                                                          WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])  -- #358

  RAISERROR('Drop FullText Indexes Referencing Modified Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping fulltext index on ' + REPLACE(REPLACE(di.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(di.[TableName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP FULLTEXT INDEX ON ' + di.[Schema] + '.' + di.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''fullTextIndex'', N''' + REPLACE((di.[Schema] + '.' + di.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #FTIndexesToDropForChanges di WITH (NOLOCK)
                           JOIN sys.fulltext_indexes fi ON fi.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName])
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  -- sys.fulltext_index_columns.statistical_semantics is a 2012 column. This proc is NOT swapped on the
  -- legacy tier (see ForgeKindler's SqlServerXmlSwaps) so it is kindled on the 2008 floor too, where a
  -- static reference is a CREATE-time 'invalid column' error -- the whole proc fails to deploy, not just
  -- the semantics clause. Stage through a guarded dynamic INSERT (empty below 2012, where semantic
  -- indexing does not exist) and join to it below.
  DECLARE @v_HasFullTextIndexes BIT = CASE WHEN EXISTS (SELECT 1 FROM sys.fulltext_indexes) THEN 1 ELSE 0 END
  IF OBJECT_ID('tempdb..#SemanticCols') IS NOT NULL DROP TABLE #SemanticCols
  CREATE TABLE #SemanticCols ([object_id] INT NOT NULL, column_id INT NOT NULL)
  IF SchemaSmith.fn_ServerMajorVersion() >= 11 AND @v_HasFullTextIndexes = 1
    EXEC(N'INSERT INTO #SemanticCols ([object_id], column_id) SELECT [object_id], column_id FROM sys.fulltext_index_columns WHERE statistical_semantics = 1')
  IF OBJECT_ID('tempdb..#ExistingFullTextIndexes') IS NOT NULL DROP TABLE #ExistingFullTextIndexes
  CREATE TABLE #ExistingFullTextIndexes ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                         [Columns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT, [FullTextCatalog] NVARCHAR(258) COLLATE DATABASE_DEFAULT,
                                         [KeyIndex] NVARCHAR(258) COLLATE DATABASE_DEFAULT, [ChangeTracking] NVARCHAR(60) COLLATE DATABASE_DEFAULT,
                                         [StopList] NVARCHAR(258) COLLATE DATABASE_DEFAULT)
  -- A column with no collation (xml, varbinary, image) takes the server's default full-text language, so a declaration
  -- without LANGUAGE is that language and must compare equal to it (#606); one that states a LANGUAGE is compared as stated.
  DECLARE @v_DefaultFullTextLanguage INT = (SELECT CONVERT(INT, value_in_use) FROM sys.configurations WHERE [name] = 'default full-text language')
  IF OBJECT_ID('tempdb..#FullTextDeclaredLanguage') IS NOT NULL DROP TABLE #FullTextDeclaredLanguage
  SELECT DISTINCT d.[Schema], d.[TableName], [Entry] = LTRIM(RTRIM(s.[value])) COLLATE DATABASE_DEFAULT
    INTO #FullTextDeclaredLanguage
    FROM #FullTextIndexes d WITH (NOLOCK)
    CROSS APPLY SchemaSmith.fn_SplitList(ISNULL(d.[Columns], ''), ',') s
    WHERE s.[value] LIKE '% LANGUAGE [0-9]%'

  IF @v_HasFullTextIndexes = 1
  BEGIN
  RAISERROR('Collect Existing FullText Indexes', 10, 100) WITH NOWAIT
  INSERT #ExistingFullTextIndexes ([Schema], [TableName], [Columns], [FullTextCatalog], [KeyIndex], [ChangeTracking], [StopList])
  SELECT t.[Schema], [TableName] = t.[Name],
         STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[object_id], fc.column_id)) +
                            CASE WHEN fc.type_column_id IS NOT NULL
                                 THEN ' TYPE COLUMN ' + QUOTENAME(COL_NAME(fc.[object_id], fc.type_column_id)) + ''
                                 ELSE '' END +
                            -- Full-text LANGUAGE churn: LANGUAGE only when it deviates from the column's own
                            -- collation-implied default -- stamping every column would churn every existing
                            -- full-text index once. Must render byte-identical to GenerateTableJson.sql's /
                            -- GenerateTableXml.sql's extraction and the declared-side parse in
                            -- ParseTableJsonIntoTempTables.sql / ParseTableXmlIntoTempTables.sql; drift
                            -- compares these as strings. Mirrors IndexOnlyQuench.sql's live-side build,
                            -- including the JOIN (not subquery) form -- the two rendering forms must never
                            -- be allowed to diverge again. NULL collation (non-character column) has no
                            -- default to compare against, so LANGUAGE is always emitted for it.
                            CASE WHEN (c.collation_name IS NULL AND (fc.language_id <> ISNULL(@v_DefaultFullTextLanguage, -1) OR dl.[Entry] IS NOT NULL))
                                   OR fc.language_id <> COLLATIONPROPERTY(c.collation_name, 'LCID')
                                 THEN ' LANGUAGE ' + CAST(fc.language_id AS NVARCHAR(10))
                                 ELSE '' END +
                            -- Mirrors the extractor's render exactly -- drift compares these as strings,
                            -- so a clause on one side only would drop and repopulate the index every deploy.
                            CASE WHEN EXISTS (SELECT 1 FROM #SemanticCols sc
                                                WHERE sc.[object_id] = fc.[object_id] AND sc.column_id = fc.column_id)
                                 THEN ' STATISTICAL_SEMANTICS' ELSE '' END
            FROM sys.fulltext_index_columns fc
            JOIN sys.columns c ON c.[object_id] = fc.[object_id] AND c.column_id = fc.column_id
            LEFT JOIN #FullTextDeclaredLanguage dl WITH (NOLOCK) ON dl.[Schema] = t.[Schema] AND dl.[TableName] = t.[Name]
                  AND dl.[Entry] LIKE REPLACE(REPLACE(REPLACE(QUOTENAME(COL_NAME(fc.[object_id], fc.column_id)), '[', '[[]'), '%', '[%]'), '_', '[_]') + ' %' COLLATE DATABASE_DEFAULT
            WHERE fi.[object_id] = fc.[object_id]
            ORDER BY COL_NAME(fc.[object_id], fc.column_id) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') AS [Columns],
         FullTextCatalog = QUOTENAME((SELECT c.[name] COLLATE DATABASE_DEFAULT FROM sys.fulltext_catalogs c WHERE c.fulltext_catalog_id = fi.fulltext_catalog_id)),
         KeyIndex = QUOTENAME((SELECT i.[Name] COLLATE DATABASE_DEFAULT FROM sys.indexes i WHERE i.[object_id] = fi.[object_id] AND i.[index_id] = fi.[unique_index_id])),
         ChangeTracking = change_tracking_state_desc COLLATE DATABASE_DEFAULT,
         [StopList] = CASE WHEN fi.stoplist_id IS NULL THEN 'OFF' ELSE QUOTENAME(COALESCE((SELECT fs.[name] COLLATE DATABASE_DEFAULT FROM sys.fulltext_stoplists fs WHERE fs.stoplist_id = fi.stoplist_id), 'SYSTEM')) END
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.fulltext_indexes fi ON fi.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
    WHERE t.NewTable = 0
  END
  ELSE RAISERROR('Skipping full-text index comparison: the database has no full-text index', 10, 100) WITH NOWAIT
  
  RAISERROR('Identify Indexes To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexesToDropForColumnChanges') IS NOT NULL DROP TABLE #IndexesToDropForColumnChanges
  SELECT DISTINCT cc.[Schema], cc.[TableName], IndexName = i.[name],
         IsConstraint = CAST(CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1 THEN 1 ELSE 0 END AS BIT),
         IsUnique = i.is_unique,
         IsClustered = CAST(CASE WHEN i.[type_desc] = 'CLUSTERED' THEN 1 ELSE 0 END AS BIT)
    INTO #IndexesToDropForColumnChanges
    FROM sys.indexes i
    JOIN #ColumnChanges cc WITH (NOLOCK) ON i.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
    AND cc.[DefinitionChanged] = 1  -- #509
    AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                      WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])  -- #358
    LEFT JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id]
                                                AND ic.[index_id] = i.[index_id]
                                                AND COL_NAME(ic.[object_id], ic.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)
    CROSS APPLY (SELECT [InFilter] = CASE WHEN i.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%' THEN 1 ELSE 0 END) f
    WHERE (ic.column_id IS NOT NULL OR f.[InFilter] = 1)
      -- SQL Server makes a varchar, nvarchar or varbinary longer under an index on it, so that index stays.
      AND NOT (cc.MustSwapColumn = 0 AND cc.MustDropAndRecreate = 0 AND cc.[DropOnly] = 0 AND f.[InFilter] = 0 AND i.[type] IN (1, 2)
               AND EXISTS (SELECT 1 FROM SchemaSmith.fn_ColumnOnlyWidens(i.[object_id], cc.[ColumnName], cc.[ColumnScript]) w
                            WHERE w.[BecomesNullable] = 0 OR i.is_primary_key = 0))
  
  -- Handle table compression changes
  RAISERROR('Fixup Table Compression', 10, 100) WITH NOWAIT
  -- One rebuild per table, of only the partitions that differ, as the index fixup below does. Online as the table's own
  -- OnlineApply says, in every statement (whole below 2014, where an online rebuild cannot name one partition).
  IF OBJECT_ID('tempdb..#TableCompressionFixups') IS NOT NULL DROP TABLE #TableCompressionFixups
  SELECT t.[Schema], t.[Name], t.[CompressionType], dr.[Total], dr.[List],
         [Whole] = CASE WHEN dr.[Differing] = dr.[Total] OR (ol.[Online] = 1 AND SchemaSmith.fn_ServerMajorVersion() < 12) THEN 1 ELSE 0 END,
         [With] = ' WITH (DATA_COMPRESSION=' + t.[CompressionType] + CASE WHEN ol.[Online] = 1 THEN ', ONLINE = ON' ELSE '' END + ')'
    INTO #TableCompressionFixups
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.indexes hx ON hx.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND hx.index_id < 2
    JOIN #OnlineTables ot WITH (NOLOCK) ON ot.[Schema] = t.[Schema] AND ot.[Name] = t.[Name]
    CROSS APPLY (SELECT [Online] = CASE WHEN ot.[Mode] <> 'OFF' AND SchemaSmith.fn_OnlineOperationsAvailable() = 1 AND hx.[type] IN (0, 1) THEN 1 ELSE 0 END) ol
    CROSS APPLY SchemaSmith.fn_PartitionCompressionDrift(hx.[object_id], hx.index_id, t.[CompressionType]) dr
    WHERE t.NewTable = 0
      AND t.[CompressionType] IN ('NONE', 'ROW', 'PAGE')
      AND dr.[Differing] > 0

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering table compression for ' + REPLACE(REPLACE(f.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(f.[Name], '''', ''''''), '%', '%%') + ' TO ' + REPLACE(REPLACE(f.[CompressionType], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE(CASE WHEN f.[Whole] = 1 THEN '' ELSE ' (partitions ' + f.[List] + ' of ' + CAST(f.[Total] AS NVARCHAR(10)) + ')' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + f.[Schema] + '.' + f.[Name] + ' REBUILD PARTITION=' +
                                  CASE WHEN f.[Whole] = 1 THEN 'ALL'
                                       ELSE REPLACE(f.[List], ', ', f.[With] + ';' + CHAR(13) + CHAR(10) + 'ALTER TABLE ' + f.[Schema] + '.' + f.[Name] + ' REBUILD PARTITION=') END +
                                  f.[With] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''table'', N''' + REPLACE((f.[Schema] + '.' + f.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' AS NVARCHAR(MAX))
                           FROM #TableCompressionFixups f WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'table'/'modified' (compression) audit above.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'table', f.[Schema] + '.' + f.[Name], 'wouldModify'
        FROM #TableCompressionFixups f WITH (NOLOCK)

  -- Handle index compression changes
  RAISERROR('Fixup Index Compression', 10, 100) WITH NOWAIT
  -- A columnstore index reports COLUMNSTORE (or COLUMNSTORE_ARCHIVE); a declaration that names neither means COLUMNSTORE.
  -- Compared raw, the declared default NONE differed on every run and the rebuild to NONE was refused by the engine.
  -- MIXED is SchemaTongs' word for partitions compressed differently: leave them as they are, as the table fixup does.
  -- One rebuild per index, of only the partitions that differ: the whole index in one statement when every partition
  -- does (and below 2014, where an online rebuild cannot name one partition), otherwise one statement per partition.
  IF OBJECT_ID('tempdb..#IndexCompressionFixups') IS NOT NULL DROP TABLE #IndexCompressionFixups
  SELECT i.[Schema], i.[TableName], i.[IndexName], dz.[Desired], dr.[Total], dr.[List],
         [Whole] = CASE WHEN dr.[Differing] = dr.[Total] OR (ol.[Form] IN ('online', 'resumable') AND SchemaSmith.fn_ServerMajorVersion() < 12) THEN 1 ELSE 0 END,
         [With] = ' WITH (DATA_COMPRESSION=' + dz.[Desired] + CASE WHEN ol.[Form] IN ('online', 'resumable') THEN ', ONLINE = ON' ELSE '' END + ')'
    INTO #IndexCompressionFixups
    FROM #Indexes i WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                       AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    CROSS APPLY (SELECT [Desired] = CAST(CASE WHEN i.[ColumnStore] = 1 THEN CASE WHEN i.[CompressionType] = 'COLUMNSTORE_ARCHIVE' THEN 'COLUMNSTORE_ARCHIVE' ELSE 'COLUMNSTORE' END
                                              ELSE i.[CompressionType] END AS NVARCHAR(60))) dz
    CROSS APPLY SchemaSmith.fn_PartitionCompressionDrift(si.[object_id], si.index_id, dz.[Desired]) dr
    WHERE ISNULL(i.[CompressionType], '') <> 'MIXED' AND dr.[Differing] > 0
      -- A rowstore index declared columnstore, or the reverse, is replaced below; rebuilding it to the other kind's
      -- compression first is refused by the engine (#611).
      AND CASE WHEN si.[type] IN (5, 6) THEN 1 ELSE 0 END = ISNULL(CONVERT(INT, i.[ColumnStore]), 0)

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering index compression for ' + REPLACE(REPLACE(f.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(f.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(f.[IndexName], '''', ''''''), '%', '%%') + ' TO ' + REPLACE(REPLACE(f.[Desired], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE(CASE WHEN f.[Whole] = 1 THEN '' ELSE ' (partitions ' + f.[List] + ' of ' + CAST(f.[Total] AS NVARCHAR(10)) + ')' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER INDEX ' + f.[IndexName] + ' ON ' + f.[Schema] + '.' + f.[TableName] + ' REBUILD PARTITION=' +
                                  CASE WHEN f.[Whole] = 1 THEN 'ALL'
                                       ELSE REPLACE(f.[List], ', ', f.[With] + ';' + CHAR(13) + CHAR(10) + 'ALTER INDEX ' + f.[IndexName] + ' ON ' + f.[Schema] + '.' + f.[TableName] + ' REBUILD PARTITION=') END +
                                  f.[With] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''index'', N''' + REPLACE((f.[Schema] + '.' + f.[TableName] + '.' + f.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' AS NVARCHAR(MAX))
                           FROM #IndexCompressionFixups f WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'index', f.[Schema] + '.' + f.[TableName] + '.' + f.[IndexName], 'wouldModify'
        FROM #IndexCompressionFixups f WITH (NOLOCK)

  -- Handle XML compression changes (table, then index).
  --
  -- ONLY WHERE THE CATALOG CAN ACTUALLY REPORT THE SETTING, and the guard is the SAME kindle-time
  -- decision that composed the column reference -- not a runtime version test, which can disagree with it. sys.partitions.xml_compression
  -- does not exist below 2025, so {{XmlCompressionRead}} resolves to a NULL literal there -- and without
  -- the guard the comparison below would read NULL as 'currently off' and REBUILD every declared-ON
  -- table on every single deploy. A full rebuild per deploy is far worse than not converging.
  --
  -- So on 2022-2024 this property is applied at CREATE and never re-evaluated: the server cannot say
  -- what the current setting is, so there is no drift to detect. Documented on SqlServerTable.
  IF {{XmlCompressionCanRead}} = 1
  BEGIN
    RAISERROR('Fixup Table XML Compression', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering table XML compression for ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                    'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' REBUILD PARTITION=ALL WITH (XML_COMPRESSION=' + CASE WHEN w.[XmlCompression] = 1 THEN 'ON' ELSE 'OFF' END + CASE WHEN ot.[Mode] <> 'OFF' AND SchemaSmith.fn_OnlineOperationsAvailable() = 1 THEN ', ONLINE = ON' ELSE '' END + ');' + CHAR(13) + CHAR(10) +
                                    'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''table'', N''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' AS NVARCHAR(MAX))
                             FROM #Tables t WITH (NOLOCK)
                             CROSS APPLY (SELECT [XmlCompression] = CONVERT(TINYINT, CASE WHEN ISNULL(t.[XmlCompression], 0) = 1 OR EXISTS (SELECT 1 FROM #Indexes ci WITH (NOLOCK) WHERE ci.[Schema] = t.[Schema] AND ci.[TableName] = t.[Name] AND ci.[Clustered] = 1 AND ISNULL(ci.[XmlCompression], 0) = 1) THEN 1 ELSE 0 END)) w
                             -- The rebuild is the table's own, its heap or its clustered index, so it is built as the table's OnlineApply says.
                             JOIN #OnlineTables ot WITH (NOLOCK) ON ot.[Schema] = t.[Schema] AND ot.[Name] = t.[Name]
                             WHERE t.NewTable = 0
                               -- A columnstore table has no XML compression (16210), and a memory-optimized one is never rebuilt.
                               AND NOT EXISTS (SELECT 1 FROM sys.indexes cx WHERE cx.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND cx.[type] = 5)
                               AND ISNULL(OBJECTPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), 'TableIsMemoryOptimized'), 0) = 0
                               -- Once per table, not once per partition.
                               AND EXISTS (SELECT 1 FROM sys.partitions p
                                            WHERE p.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND p.index_id < 2
                                              AND COALESCE(CONVERT(TINYINT, {{XmlCompressionRead}}), 0) <> w.[XmlCompression])
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

    IF @WhatIf = 1
      INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT @@SPID, 'table', t.[Schema] + '.' + t.[Name], 'wouldModify'
          FROM #Tables t WITH (NOLOCK)
          CROSS APPLY (SELECT [XmlCompression] = CONVERT(TINYINT, CASE WHEN ISNULL(t.[XmlCompression], 0) = 1 OR EXISTS (SELECT 1 FROM #Indexes ci WITH (NOLOCK) WHERE ci.[Schema] = t.[Schema] AND ci.[TableName] = t.[Name] AND ci.[Clustered] = 1 AND ISNULL(ci.[XmlCompression], 0) = 1) THEN 1 ELSE 0 END)) w
          WHERE t.NewTable = 0
            -- A columnstore table has no XML compression (16210), and a memory-optimized one is never rebuilt.
            AND NOT EXISTS (SELECT 1 FROM sys.indexes cx WHERE cx.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND cx.[type] = 5)
            AND ISNULL(OBJECTPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), 'TableIsMemoryOptimized'), 0) = 0
            AND EXISTS (SELECT 1 FROM sys.partitions p
                         WHERE p.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND p.index_id < 2
                           AND COALESCE(CONVERT(TINYINT, {{XmlCompressionRead}}), 0) <> w.[XmlCompression])

    RAISERROR('Fixup Index XML Compression', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering index XML compression for ' + REPLACE(REPLACE(i.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[IndexName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                    'ALTER INDEX ' + i.[IndexName] + ' ON ' + i.[Schema] + '.' + i.[TableName] + ' REBUILD PARTITION=ALL WITH (XML_COMPRESSION=' + CASE WHEN w.[XmlCompression] = 1 THEN 'ON' ELSE 'OFF' END + CASE WHEN ol.[Form] IN ('online', 'resumable') THEN ', ONLINE = ON' ELSE '' END + ');' + CHAR(13) + CHAR(10) +
                                    'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''' + REPLACE(CASE WHEN si.is_primary_key = 1 OR si.is_unique_constraint = 1 THEN 'constraint' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' AS NVARCHAR(MAX))
                             FROM #Indexes i WITH (NOLOCK)
                             JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                                                              AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
                             LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                                                    AND ol.[IndexName] = si.[name] COLLATE DATABASE_DEFAULT
                             -- The clustered index is the table's storage, so the table's setting is its setting too: compared
                             -- alone, an index that declared none rebuilt the table's XML compression off on every deploy.
                             LEFT JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = i.[Schema] AND t.[Name] = i.[TableName]
                             CROSS APPLY (SELECT [XmlCompression] = CONVERT(TINYINT, CASE WHEN ISNULL(i.[XmlCompression], 0) = 1
                                                                                            OR (si.[index_id] = 1 AND ISNULL(t.[XmlCompression], 0) = 1) THEN 1 ELSE 0 END)) w
                             -- Once per index, not once per partition.
                             WHERE EXISTS (SELECT 1 FROM sys.partitions p
                                            WHERE p.[object_id] = si.[object_id] AND p.index_id = si.index_id
                                              AND COALESCE(CONVERT(TINYINT, {{XmlCompressionRead}}), 0) <> w.[XmlCompression])
                               -- A columnstore index has no XML compression (16210), and a memory-optimized table's indexes are never rebuilt.
                               AND si.[type] NOT IN (5, 6) AND ISNULL(OBJECTPROPERTY(si.[object_id], 'TableIsMemoryOptimized'), 0) = 0
                               -- The table pass above compares the clustered index's partitions against the same setting and,
                               -- on a real run, rebuilds them; a preview has not, so it would list the clustered index twice.
                               AND NOT (@WhatIf = 1 AND si.[index_id] = 1 AND t.NewTable = 0)
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  END

  RAISERROR('Collect Existing Index Definitions', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ExistingIndexes') IS NOT NULL DROP TABLE #ExistingIndexes
  SELECT xSchema = t.[Schema], [xTableName] = t.[Name], [xIndexName] = CAST(si.[Name] AS NVARCHAR(500)) COLLATE DATABASE_DEFAULT,
         IsConstraint = CAST(CASE WHEN si.is_primary_key = 1 OR si.is_unique_constraint = 1 THEN 1 ELSE 0 END AS BIT),
         IsUnique = si.is_unique, IsClustered = CAST(CASE WHEN si.[type_desc] = 'CLUSTERED' THEN 1 ELSE 0 END AS BIT), [FillFactor] = ISNULL(NULLIF(si.fill_factor, 0), 100),
         -- Placement (filegroup, partition scheme) is deliberately NOT in [IndexScript]: that string drives #IndexChanges'
         -- drop+recreate detection, and a placement difference must ERROR (the move checks above, on #IndexPlacement),
         -- never trigger a silent rebuild via the ordinary "index definition changed" path.
         -- MIXED declares "leave the compression as it is", so the change comparison reads the live value for it.
         [LiveCompression] = ISNULL(p.[data_compression_desc], 'NONE') COLLATE DATABASE_DEFAULT,
         IndexScript = 'CREATE ' +
                       CASE WHEN si.is_unique = 1 THEN 'UNIQUE ' ELSE '' END + 
                       CASE WHEN si.[type] IN (1, 5) THEN '' ELSE 'NON' END + 'CLUSTERED ' +
                       CASE WHEN si.[type] IN (5, 6) THEN 'COLUMNSTORE ' ELSE '' END + 
                       'INDEX ' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT) + ' ON ' + t.[Schema] + '.' + t.[Name] + 
                       CASE WHEN si.[type] NOT IN (5, 6)
                            THEN ' (' + STUFF((SELECT ',' + CASE WHEN g.column_id IS NULL THEN QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) COLLATE DATABASE_DEFAULT ELSE g.PseudoName END + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                                           FROM sys.index_columns ic
                                           LEFT JOIN #GraphKeyParts g ON g.[object_id] = ic.[object_id] AND g.column_id = ic.column_id
                                           WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 0 AND (ic.key_ordinal > 0 OR si.[type] NOT IN (1, 2))
                                           ORDER BY key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')' +
                                 CASE WHEN EXISTS (SELECT * FROM sys.index_columns ic WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 1)
                                      THEN ' INCLUDE (' +
                                           STUFF((SELECT ',' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))
                                              FROM sys.index_columns ic
                                              WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 1
                                              ORDER BY COL_NAME(ic.[object_id], ic.column_id) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')'
                                      ELSE '' END
                            WHEN si.[type] IN (6)
                            THEN ' (' + STUFF((SELECT ',' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))
                                           FROM sys.index_columns ic
                                           WHERE si.[object_id] = ic.[object_id] AND si.index_id = ic.index_id AND is_included_column = 1
                                           ORDER BY COL_NAME(ic.[object_id], ic.column_id) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')'
                            ELSE '' END +
                       ISNULL(' ORDER (' + {{ColumnStoreOrderList}} + ')', '') +
                       CASE WHEN si.has_filter = 1 THEN ' WHERE ' + SchemaSmith.fn_StripParenWrapping(si.filter_definition) ELSE '' END +
                       -- One WITH clause built from an option list. CRITICAL: this string and the
                       -- #IndexChanges comparison string below must be byte-identical, or an index
                       -- carrying one of these options is dropped and recreated on EVERY deploy. Each
                       -- option is emitted only when set, so an index without them produces exactly the
                       -- string it produced before they existed and deployed packages do not churn.
                       -- FILLFACTOR is deliberately absent from both -- it has its own opt-in rebuild
                       -- path (UpdateFillFactor), and folding it in here would rebuild on ordinary drift.
                       CASE WHEN o.[WithOptions] <> '' THEN ' WITH (' + STUFF(o.[WithOptions], 1, 2, '') + ')' ELSE '' END
    INTO #ExistingIndexes
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
                                     AND si.index_id > 0
                                     AND is_hypothetical = 0
                                     -- A disabled index is still the table's index: compared like any other, dropped when its
                                     -- definition changed, and otherwise left for IndexStateQuench to enable or keep disabled.
                                     -- A kind a package cannot declare is neither compared nor dropped. XML (3) has its own scan.
                                     AND si.[type] IN (3, {{RenderableIndexTypes}})
                                     -- The engine's own GRAPH_UNIQUE_INDEX_<guid> over a graph table's graph_id column
                                     -- is neither compared nor dropped: no package can declare it.
                                     AND NOT EXISTS (SELECT 1 FROM sys.index_columns gic
                                                     JOIN #GraphKeyParts g ON g.[object_id] = gic.[object_id] AND g.column_id = gic.column_id
                                                    WHERE gic.[object_id] = si.[object_id] AND gic.index_id = si.index_id AND g.graph_type = 1)
    -- One row per index: a partitioned index's compression is the value its partitions share, or MIXED.
    -- A preview has not run the compression fix-up above, so it reads what the fix-up would leave; otherwise a
    -- compression-only change also predicted the index's drop and re-create (#614).
    CROSS APPLY (SELECT [data_compression_desc] = COALESCE((SELECT TOP 1 f.[Desired] FROM #IndexCompressionFixups f WITH (NOLOCK)
                                                             WHERE @WhatIf = 1 AND f.[Schema] = t.[Schema] AND f.[TableName] = t.[Name]
                                                               AND SchemaSmith.fn_StripBracketWrapping(f.[IndexName]) = si.[name] COLLATE DATABASE_DEFAULT),
                                                            SchemaSmith.fn_PartitionCompression(si.[object_id], si.index_id))) p
    CROSS APPLY (SELECT [WithOptions] =
                   CASE WHEN (si.[type] NOT IN (5, 6) AND ISNULL(p.[data_compression_desc], 'NONE') COLLATE DATABASE_DEFAULT IN ('NONE', 'ROW', 'PAGE'))
                             OR (si.[type] IN (5, 6) AND ISNULL(p.[data_compression_desc], 'NONE') COLLATE DATABASE_DEFAULT IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                        THEN ', DATA_COMPRESSION=' + ISNULL(p.[data_compression_desc], 'NONE') COLLATE DATABASE_DEFAULT ELSE '' END +
                   CASE WHEN si.ignore_dup_key = 1 THEN ', IGNORE_DUP_KEY=ON' ELSE '' END +
                   CASE WHEN si.is_padded = 1 THEN ', PAD_INDEX=ON' ELSE '' END) o
    WHERE t.NewTable = 0
      AND NOT EXISTS (SELECT * FROM sys.xml_indexes xi WHERE xi.[object_id] = si.[object_id] AND xi.index_id = si.index_id)

  EXEC SchemaSmith.KeepUndeclaredPrimaryKeys @DropUnknownIndexes = @DropUnknownIndexes

  RAISERROR('Detect Index Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexChanges') IS NOT NULL DROP TABLE #IndexChanges
  SELECT i.[Schema], i.[TableName], i.[IndexName], ei.[IsConstraint], IsUnique = i.[Unique], IsClustered = i.[Clustered],
         [LiveScript] = ei.IndexScript, [DeclaredScript] = d.[Script], i.[ColumnStore], i.[PadIndex], i.[IgnoreDuplicateKey]
    INTO #IndexChanges
    FROM #ExistingIndexes ei WITH (NOLOCK)
    JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                 AND ei.[xTableName] = i.[TableName]
                                 AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    CROSS APPLY (SELECT [WithOptions] =
                   CASE WHEN (i.[ColumnStore] = 0 AND RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) IN ('NONE', 'ROW', 'PAGE'))
                             OR (i.[ColumnStore] = 1 AND RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                        THEN ', DATA_COMPRESSION=' + RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) ELSE '' END +
                   CASE WHEN i.[IgnoreDuplicateKey] = 1 THEN ', IGNORE_DUP_KEY=ON' ELSE '' END +
                   CASE WHEN i.[PadIndex] = 1 THEN ', PAD_INDEX=ON' ELSE '' END) o
    CROSS APPLY (SELECT [Script] = 'CREATE ' + 
                            CASE WHEN i.[Unique] = 1 THEN 'UNIQUE ' ELSE '' END + 
                            CASE WHEN i.[Clustered] = 1 THEN '' ELSE 'NON' END + 'CLUSTERED ' +
                            CASE WHEN i.[ColumnStore] = 1 THEN 'COLUMNSTORE ' ELSE '' END + 
	                        'INDEX ' + i.[IndexName] + ' ON ' + i.[Schema] + '.' + i.[TableName] +  
                            CASE WHEN i.[ColumnStore] = 0 THEN ' (' + i.[IndexColumns] + ')' + CASE WHEN RTRIM(ISNULL(i.[IncludeColumns], '')) <> '' THEN ' INCLUDE (' + i.[IncludeColumns] + ')' ELSE '' END
                                 WHEN i.[ColumnStore] = 1 AND i.[Clustered] = 0 THEN ' (' + i.[IncludeColumns] + ')'
                                 ELSE '' END +
                                 CASE WHEN i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[Order], '')) <> '' THEN ' ORDER (' + i.[Order] + ')' ELSE '' END +
                            -- #242: the engine's own rendering of the filter when the mapping vouches for it (fn_ExpressionMapEffective).
                            CASE WHEN RTRIM(ISNULL(i.[FilterExpression], '')) <> '' THEN ' WHERE ' + SchemaSmith.fn_ExpressionMapEffective(i.[Schema], i.[TableName], 'INDEX', i.[IndexName], 'filter', i.[FilterExpression], SchemaSmith.fn_StripParenWrapping((SELECT si2.filter_definition FROM sys.indexes si2 WHERE si2.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si2.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])))) ELSE '' END +
                            CASE WHEN o.[WithOptions] <> '' THEN ' WITH (' + STUFF(o.[WithOptions], 1, 2, '') + ')' ELSE '' END) d
    WHERE EXISTS (SELECT * 
                    FROM sys.indexes si
                    WHERE si.[object_id] = OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]) 
                      AND si.[name] COLLATE DATABASE_DEFAULT = ei.[xIndexName])
      AND ei.IndexScript <> d.[Script]

  IF EXISTS (SELECT 1 FROM #IndexChanges WITH (NOLOCK)) EXEC SchemaSmith.RebuildOptionOnlyIndexChanges @WhatIf = @WhatIf

  RAISERROR('Detect Index Renames', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexRenames') IS NOT NULL DROP TABLE #IndexRenames
  SELECT i.[Schema], i.[TableName], [NewName] = i.[IndexName], ei.[IsConstraint], IsUnique = i.[Unique], [OldName] = ei.[xIndexName]
    INTO #IndexRenames
    FROM #ExistingIndexes ei WITH (NOLOCK)
    JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                 AND ei.[xTableName] = i.[TableName]
                                 AND ei.[xIndexName] <> SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    WHERE NOT EXISTS (SELECT * FROM #Indexes i2 WITH (NOLOCK) WHERE i2.[Schema] = ei.[xSchema] AND i2.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i2.[IndexName]) = ei.[xIndexName])
      AND INDEXPROPERTY(OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]), SchemaSmith.fn_StripBracketWrapping(i.[IndexName]), 'IndexID') IS NULL
      -- A PK / unique constraint and a plain index are NOT rename-equivalent even when structurally
      -- identical: renaming a plain unique index into a PK name leaves an index where the constraint
      -- should be, and the PK is then never created (#304). Only rename when constraint-ness matches.
      AND ei.[IsConstraint] = (CASE WHEN i.[PrimaryKey] = 1 OR i.[UniqueConstraint] = 1 THEN 1 ELSE 0 END)
      AND EXISTS (SELECT *
                    FROM sys.indexes si
                    WHERE si.[object_id] = OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName])
                      AND si.[name] COLLATE DATABASE_DEFAULT = ei.[xIndexName])
      AND REPLACE(ei.IndexScript, 'INDEX ' + QUOTENAME(ei.[xIndexName]) + ' ON ', 'INDEX [IndexName] ON ') = 'CREATE ' + 
                                                                  CASE WHEN i.[Unique] = 1 OR i.[PrimaryKey] = 1 THEN 'UNIQUE ' ELSE '' END + 
                                                                  CASE WHEN i.[Clustered] = 1 THEN '' ELSE 'NON' END + 'CLUSTERED ' +
                                                                  CASE WHEN i.[ColumnStore] = 1 THEN 'COLUMNSTORE ' ELSE '' END + 
	                                                              'INDEX [IndexName] ON ' + i.[Schema] + '.' + i.[TableName] + 
                                                                  CASE WHEN i.[ColumnStore] = 0 THEN ' (' + i.[IndexColumns] + ')' + CASE WHEN RTRIM(ISNULL(i.[IncludeColumns], '')) <> '' THEN ' INCLUDE (' + i.[IncludeColumns] + ')' ELSE '' END
                                                                       WHEN i.[ColumnStore] = 1 AND i.[Clustered] = 0 THEN ' (' + i.[IncludeColumns] + ')'
                                                                       ELSE '' END +
                                                                       CASE WHEN i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[Order], '')) <> '' THEN ' ORDER (' + i.[Order] + ')' ELSE '' END +
                                                                  -- #242: keyed on the OLD name -- the mapping row was written under the name the index has now.
                                                                  CASE WHEN RTRIM(ISNULL(i.[FilterExpression], '')) <> '' THEN ' WHERE ' + SchemaSmith.fn_ExpressionMapEffective(i.[Schema], i.[TableName], 'INDEX', ei.[xIndexName], 'filter', i.[FilterExpression], SchemaSmith.fn_StripParenWrapping((SELECT si3.filter_definition FROM sys.indexes si3 WHERE si3.[object_id] = OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]) AND si3.[name] COLLATE DATABASE_DEFAULT = ei.[xIndexName]))) ELSE '' END +
                                                                  CASE WHEN (i.[ColumnStore] = 0 AND RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) IN ('NONE', 'ROW', 'PAGE'))
                                                                         OR (i.[ColumnStore] = 1 AND RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                                                                       THEN ' WITH (DATA_COMPRESSION=' + RTRIM(CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) = 'MIXED' THEN ei.[LiveCompression] ELSE ISNULL(i.[CompressionType], '') END) + ')'
                                                                       ELSE '' END

  -- Indexes alike in all but name pair every old name with every new one. The first old name takes the first new one,
  -- and so on; what is left over is dropped or created. The last two leave one pair for a name whatever matched it.
  DELETE p
    FROM (SELECT [NthOld] = ROW_NUMBER() OVER (PARTITION BY [Schema], [TableName], [NewName] ORDER BY [OldName]),
                 [NthNew] = ROW_NUMBER() OVER (PARTITION BY [Schema], [TableName], [OldName] ORDER BY [NewName])
            FROM #IndexRenames) p
    WHERE p.[NthOld] <> p.[NthNew]
  DELETE rn
    FROM #IndexRenames rn
    WHERE EXISTS (SELECT * FROM #IndexRenames o WHERE o.[Schema] = rn.[Schema] AND o.[TableName] = rn.[TableName] AND o.[NewName] = rn.[NewName] AND o.[OldName] < rn.[OldName])
  DELETE rn
    FROM #IndexRenames rn
    WHERE EXISTS (SELECT * FROM #IndexRenames o WHERE o.[Schema] = rn.[Schema] AND o.[TableName] = rn.[TableName] AND o.[OldName] = rn.[OldName] AND o.[NewName] < rn.[NewName])

  -- Constraint names are one to a schema, so a renamed table's key can take the name its neighbour's key gives up. Any other
  -- holder of the name keeps it: the key is then dropped, and added under its new name once the name is free.
  IF OBJECT_ID('tempdb..#RenamePlan') IS NOT NULL DROP TABLE #RenamePlan
  CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
  INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
    SELECT ir.[Schema], '', QUOTENAME(ir.[OldName]), ir.[NewName], 1, CASE WHEN OBJECT_ID(ir.[Schema] + '.' + ir.[NewName]) IS NULL THEN 0 ELSE 1 END
      FROM #IndexRenames ir WITH (NOLOCK)
      WHERE ir.[IsConstraint] = 1
  IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames

  -- Every index rename and drop this run will make is known from here on, and none has run yet.
  IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1)
    IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) JOIN sys.tables st ON st.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) WHERE st.is_tracked_by_cdc = 1)
      EXEC SchemaSmith.CdcIndexGuard @DropIndexesRemovedFromProduct = @DropIndexesRemovedFromProduct, @DropUnknownIndexes = @DropUnknownIndexes, @ProductName = @ProductName
  
  RAISERROR('Handle Renamed Indexes And Unique Constraints', 10, 100) WITH NOWAIT
  -- A rename names the old name in Detail, as table and column renames do, so its row is not embedded; which entries are
  -- renames rather than drops is read before the renames run.
  IF OBJECT_ID('tempdb..#IndexRenameAudit') IS NOT NULL DROP TABLE #IndexRenameAudit
  SELECT [ObjectType] = CAST(CASE WHEN ir.IsConstraint = 1 THEN 'constraint' ELSE 'index' END AS VARCHAR(20)),
         [ObjectName] = (ir.[Schema] + '.' + ir.[TableName] + '.' + ir.[NewName]) COLLATE DATABASE_DEFAULT,
         [OldObjectName] = (ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT
    INTO #IndexRenameAudit
    FROM #IndexRenames ir WITH (NOLOCK)
    WHERE CASE WHEN ir.IsConstraint = 1 THEN CASE WHEN EXISTS (SELECT 1 FROM #RenamePlan r WHERE r.[Schema] = ir.[Schema] AND r.[OldName] = QUOTENAME(ir.[OldName])) THEN 1 ELSE 0 END
               ELSE CASE WHEN INDEXPROPERTY(OBJECT_ID(ir.[Schema] + '.' + ir.[TableName]), SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), 'IndexID') IS NULL THEN 1 ELSE 0 END END = 1
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Renaming ' + REPLACE(REPLACE([OldName], '''', ''''''), '%', '%%') + ' to ' + REPLACE(REPLACE([NewName], '''', ''''''), '%', '%%') + ' ON ' + REPLACE(REPLACE(ir.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ir.[TableName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN IsConstraint = 1
                                       THEN CASE WHEN r.[Pass] IS NOT NULL
                                                 THEN 'EXEC sp_rename N''' + REPLACE((ir.[Schema] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), '''', '''''') + ''', N''OBJECT'';'
                                                 ELSE 'IF OBJECT_ID(N''' + REPLACE((ir.[Schema] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + ir.[Schema] + '.' + ir.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(ir.[OldName]) + ';' + CHAR(13) + CHAR(10) +
                                                      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                                 END
                                       ELSE CASE WHEN INDEXPROPERTY(OBJECT_ID(ir.[Schema] + '.' + ir.[TableName]), SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), 'IndexID') IS NULL
                                                 THEN 'EXEC sp_rename N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), '''', '''''') + ''', N''INDEX'';'
                                                 ELSE 'IF INDEXPROPERTY(OBJECT_ID(N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + '''), N''' + REPLACE(ir.[OldName], '''', '''''') + ''', ''IndexID'') IS NOT NULL DROP INDEX ' + QUOTENAME(ir.[OldName]) + ' ON ' + ir.[Schema] + '.' + ir.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                                      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''index'', N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                                 END
                                       END AS NVARCHAR(MAX))
                           FROM #IndexRenames ir WITH (NOLOCK)
                           OUTER APPLY (SELECT p.[Pass] FROM #RenamePlan p WHERE ir.[IsConstraint] = 1 AND p.[Schema] = ir.[Schema] AND p.[OldName] = QUOTENAME(ir.[OldName])) r
                           ORDER BY r.[Pass], ir.[Schema], ir.[TableName], ir.[OldName]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT @@SPID, [ObjectType], [ObjectName], CASE WHEN @WhatIf = 1 THEN 'wouldRename' ELSE 'renamed' END, [OldObjectName]
      FROM #IndexRenameAudit WITH (NOLOCK)
  -- #781: a preview only prints the renames, so the later passes would find the index under its old name and plan a drop
  -- and a create. Under WhatIf the declaration takes the name the index has, as it has the declared one after a deploy.
  -- The removed-from-product set was read before the renames: a deploy no longer finds a renamed index under its old name.
  IF @WhatIf = 1
  BEGIN
    UPDATE i SET [IndexName] = QUOTENAME(ir.[OldName])
      FROM #Indexes i
      JOIN #IndexRenames ir WITH (NOLOCK) ON ir.[Schema] = i.[Schema] AND ir.[TableName] = i.[TableName] AND ir.[NewName] = i.[IndexName]
      WHERE ir.[IsConstraint] = 0 OR EXISTS (SELECT 1 FROM #RenamePlan r WHERE r.[Schema] = ir.[Schema] AND r.[OldName] = QUOTENAME(ir.[OldName]))
    DELETE x
      FROM #IndexesRemovedFromProduct x
      JOIN #IndexRenames ir WITH (NOLOCK) ON ir.[Schema] = x.[Schema] AND ir.[TableName] = x.[TableName] AND ir.[OldName] = SchemaSmith.fn_StripBracketWrapping(x.[IndexName])
  END

  {{CollectSelectiveXmlIndexes}}
  IF OBJECT_ID('tempdb..#ExistingXmlIndexes') IS NOT NULL DROP TABLE #ExistingXmlIndexes
  CREATE TABLE #ExistingXmlIndexes ([xSchema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [xTableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                    [xIndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [IndexScript] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT)
  IF EXISTS (SELECT 1 FROM sys.xml_indexes)
  BEGIN
  RAISERROR('Collect Existing XML Index Definitions', 10, 100) WITH NOWAIT
  INSERT #ExistingXmlIndexes ([xSchema], [xTableName], [xIndexName], [IndexScript])
  SELECT xSchema = t.[Schema], [xTableName] = t.[Name], [xIndexName] = CAST(i.[Name] COLLATE DATABASE_DEFAULT AS NVARCHAR(500)),
         IndexScript = 'CREATE ' + ISNULL(s.[KindPrefix], CASE WHEN i.using_xml_index_id IS NULL THEN 'PRIMARY ' ELSE '' END) +
                       'XML INDEX ' + QUOTENAME(i.[name] COLLATE DATABASE_DEFAULT) + ' ON ' + QUOTENAME(OBJECT_SCHEMA_NAME(i.[object_id])) + '.' + QUOTENAME(OBJECT_NAME(i.[object_id])) + ' ' + 
                       '(' + QUOTENAME(COL_NAME(i.[Object_id], ic.column_id)) + ')' + 
                       COALESCE(s.[KindSuffix], CASE WHEN i.using_xml_index_id IS NOT NULL
                            THEN ' USING XML INDEX ' + QUOTENAME((SELECT [Name] FROM sys.xml_indexes i2 WHERE i2.[object_id] = i.[object_id] AND i2.index_id = i.using_xml_index_id) COLLATE DATABASE_DEFAULT) + ' ' +
                                 'FOR ' + i.secondary_type_desc COLLATE DATABASE_DEFAULT
                            ELSE '' END) +
                       CASE WHEN (SELECT MAX(CONVERT(TINYINT, {{XmlCompressionRead}}))
                                    FROM sys.internal_tables it
                                    JOIN sys.indexes xsi ON xsi.[object_id] = it.[object_id] AND xsi.[name] = i.[name]
                                    JOIN sys.partitions p ON p.[object_id] = xsi.[object_id] AND p.index_id = xsi.index_id
                                    WHERE it.parent_object_id = i.[object_id]) = 1
                            THEN ' WITH (XML_COMPRESSION = ON)' ELSE '' END
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.xml_indexes i ON i.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
    JOIN sys.index_columns ic ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id
    LEFT JOIN #SelectiveXmlIndexes s ON s.[object_id] = i.[object_id] AND s.index_id = i.index_id
    WHERE t.NewTable = 0
  END
  ELSE RAISERROR('Skipping XML index comparison: the database has no XML index', 10, 100) WITH NOWAIT

  RAISERROR('Detect Xml Index Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#XmlIndexChanges') IS NOT NULL DROP TABLE #XmlIndexChanges
  SELECT i.[Schema], i.[TableName], i.[IndexName]
    INTO #XmlIndexChanges
    FROM #ExistingXmlIndexes ei WITH (NOLOCK)
    JOIN #XmlIndexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                    AND ei.[xTableName] = i.[TableName]
                                    AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    WHERE EXISTS (SELECT * 
                    FROM sys.xml_indexes si
                    WHERE si.[object_id] = OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]) 
                      AND si.[name] COLLATE DATABASE_DEFAULT = ei.[xIndexName])
      AND ei.IndexScript <> 'CREATE ' + i.[KindPrefix] + 
                            'XML INDEX ' + i.[IndexName] COLLATE DATABASE_DEFAULT + ' ON ' + i.[Schema] + '.' + i.[TableName] + ' (' + i.[Column] + ')' + 
                            i.[KindSuffix] + CASE WHEN {{XmlCompressionCanRead}} = 1 AND i.[XmlCompression] = 1 THEN ' WITH (XML_COMPRESSION = ON)' ELSE '' END
  
  RAISERROR('Detect Xml Index Renames', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#XmlIndexRenames') IS NOT NULL DROP TABLE #XmlIndexRenames
  SELECT i.[Schema], i.[TableName], [NewName] = i.[IndexName], [OldName] = ei.[xIndexName]
    INTO #XmlIndexRenames
    FROM #ExistingXmlIndexes ei WITH (NOLOCK)
    JOIN #XmlIndexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                    AND ei.[xTableName] = i.[TableName]
                                    AND ei.[xIndexName] <> SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    WHERE NOT EXISTS (SELECT * FROM #XmlIndexes i2 WITH (NOLOCK) WHERE i2.[Schema] = ei.[xSchema] AND i2.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i2.[IndexName]) = ei.[xIndexName])
      AND INDEXPROPERTY(OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]), SchemaSmith.fn_StripBracketWrapping(i.[IndexName]), 'IndexID') IS NULL
      AND EXISTS (SELECT * 
                    FROM sys.xml_indexes si
                    WHERE si.[object_id] = OBJECT_ID(ei.[xSchema] + '.' + ei.[xTableName]) 
                      AND si.[name] COLLATE DATABASE_DEFAULT = ei.[xIndexName])
      AND REPLACE(ei.IndexScript, 'XML INDEX ' + QUOTENAME(ei.[xIndexName]) + ' ON ', 'XML INDEX [IndexName] ON ') = 'CREATE ' + i.[KindPrefix] + 
                                                                  'XML INDEX [IndexName] ON ' COLLATE DATABASE_DEFAULT + i.[Schema] + '.' + i.[TableName] + ' (' + i.[Column] + ')' + 
                                                                  i.[KindSuffix] + CASE WHEN {{XmlCompressionCanRead}} = 1 AND i.[XmlCompression] = 1 THEN ' WITH (XML_COMPRESSION = ON)' ELSE '' END

  -- As for other indexes: each old name takes one new one.
  DELETE p
    FROM (SELECT [NthOld] = ROW_NUMBER() OVER (PARTITION BY [Schema], [TableName], [NewName] ORDER BY [OldName]),
                 [NthNew] = ROW_NUMBER() OVER (PARTITION BY [Schema], [TableName], [OldName] ORDER BY [NewName])
            FROM #XmlIndexRenames) p
    WHERE p.[NthOld] <> p.[NthNew]

  -- sp_rename carries a primary's secondaries over, so a secondary whose only difference is the new name of the primary
  -- it is built on is not a change; dropping it would rebuild it for nothing.
  DELETE c
    FROM #XmlIndexChanges c
    JOIN #XmlIndexes i WITH (NOLOCK) ON i.[Schema] = c.[Schema] AND i.[TableName] = c.[TableName] AND i.[IndexName] = c.[IndexName]
    JOIN #ExistingXmlIndexes ei WITH (NOLOCK) ON ei.[xSchema] = i.[Schema] AND ei.[xTableName] = i.[TableName]
                                             AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    JOIN #XmlIndexRenames ir WITH (NOLOCK) ON ir.[Schema] = i.[Schema] AND ir.[TableName] = i.[TableName]
                                          AND SchemaSmith.fn_StripBracketWrapping(ir.[NewName]) = SchemaSmith.fn_StripBracketWrapping(i.[PrimaryIndex])
    WHERE REPLACE(ei.IndexScript, ' USING XML INDEX ' + QUOTENAME(ir.[OldName]) + ' ', ' USING XML INDEX ' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(ir.[NewName])) + ' ') =
          'CREATE ' + i.[KindPrefix] + 'XML INDEX ' + i.[IndexName] COLLATE DATABASE_DEFAULT + ' ON ' + i.[Schema] + '.' + i.[TableName] + ' (' + i.[Column] + ')' +
          i.[KindSuffix] + CASE WHEN {{XmlCompressionCanRead}} = 1 AND i.[XmlCompression] = 1 THEN ' WITH (XML_COMPRESSION = ON)' ELSE '' END

  RAISERROR('Handle Renamed Xml Indexes', 10, 100) WITH NOWAIT
  -- Recorded as the index renames are: under the new name, the old in Detail, read before the renames run.
  IF OBJECT_ID('tempdb..#XmlIndexRenameAudit') IS NOT NULL DROP TABLE #XmlIndexRenameAudit
  SELECT [ObjectName] = (ir.[Schema] + '.' + ir.[TableName] + '.' + ir.[NewName]) COLLATE DATABASE_DEFAULT,
         [OldObjectName] = (ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT
    INTO #XmlIndexRenameAudit
    FROM #XmlIndexRenames ir WITH (NOLOCK)
    WHERE INDEXPROPERTY(OBJECT_ID(ir.[Schema] + '.' + ir.[TableName]), SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), 'IndexID') IS NULL
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Renaming ' + REPLACE(REPLACE([OldName], '''', ''''''), '%', '%%') + ' to ' + REPLACE(REPLACE([NewName], '''', ''''''), '%', '%%') + ' ON ' + REPLACE(REPLACE(ir.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ir.[TableName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN INDEXPROPERTY(OBJECT_ID(ir.[Schema] + '.' + ir.[TableName]), SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), 'IndexID') IS NULL
                                       THEN 'EXEC sp_rename N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(ir.[NewName]), '''', '''''') + ''', N''INDEX'';'
                                       ELSE 'IF INDEXPROPERTY(OBJECT_ID(N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + '''), N''' + REPLACE(ir.[OldName], '''', '''''') + ''', ''IndexID'') IS NOT NULL DROP INDEX ' + QUOTENAME(ir.[OldName]) + ' ON ' + ir.[Schema] + '.' + ir.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                            'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''xmlIndex'', N''' + REPLACE((ir.[Schema] + '.' + ir.[TableName] + '.' + QUOTENAME(ir.[OldName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                       END AS NVARCHAR(MAX))
                           FROM #XmlIndexRenames ir WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT @@SPID, 'xmlIndex', [ObjectName], CASE WHEN @WhatIf = 1 THEN 'wouldRename' ELSE 'renamed' END, [OldObjectName]
      FROM #XmlIndexRenameAudit WITH (NOLOCK)
  -- #781: as for the indexes, under WhatIf the declaration takes the name the XML index has; a secondary names its primary.
  IF @WhatIf = 1
  BEGIN
    UPDATE i SET [PrimaryIndex] = QUOTENAME(ir.[OldName])
      FROM #XmlIndexes i
      JOIN #XmlIndexRenames ir WITH (NOLOCK) ON ir.[Schema] = i.[Schema] AND ir.[TableName] = i.[TableName]
                                          AND SchemaSmith.fn_StripBracketWrapping(ir.[NewName]) = SchemaSmith.fn_StripBracketWrapping(i.[PrimaryIndex])
    UPDATE i SET [IndexName] = QUOTENAME(ir.[OldName])
      FROM #XmlIndexes i
      JOIN #XmlIndexRenames ir WITH (NOLOCK) ON ir.[Schema] = i.[Schema] AND ir.[TableName] = i.[TableName] AND ir.[NewName] = i.[IndexName]
    DELETE x
      FROM #IndexesRemovedFromProduct x
      JOIN #XmlIndexRenames ir WITH (NOLOCK) ON ir.[Schema] = x.[Schema] AND ir.[TableName] = x.[TableName] AND ir.[OldName] = SchemaSmith.fn_StripBracketWrapping(x.[IndexName])
  END

  -- JSON indexes (2025): the live set, read dynamically because sys.json_indexes exists only there.
  RAISERROR('Collect Existing JSON Index Definitions', 10, 100) WITH NOWAIT
{{CollectJsonIndexes}}
  IF OBJECT_ID('tempdb..#ExistingJsonIndexes') IS NOT NULL DROP TABLE #ExistingJsonIndexes
  SELECT xSchema = t.[Schema], [xTableName] = t.[Name], [xIndexName] = CAST(l.[Name] AS NVARCHAR(500))
    INTO #ExistingJsonIndexes
    FROM #Tables t WITH (NOLOCK)
    JOIN #LiveJsonIndexes l WITH (NOLOCK) ON l.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
    WHERE t.NewTable = 0

  RAISERROR('Detect JSON Index Changes', 10, 100) WITH NOWAIT
{{DetectJsonIndexChanges}}

  -- Spatial indexes (sys.spatial_indexes and its tessellation, both 2008). A declared attribute that differs from the
  -- live index re-creates it; an attribute the package omits is not compared, so an index declared by its column alone
  -- keeps whatever the engine chose. fill_factor 0 is the server default, read as 100.
  IF OBJECT_ID('tempdb..#ExistingSpatialIndexes') IS NOT NULL DROP TABLE #ExistingSpatialIndexes
  CREATE TABLE #ExistingSpatialIndexes ([xSchema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [xTableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                        [xIndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [xColumn] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                        [xTessellation] NVARCHAR(60) COLLATE DATABASE_DEFAULT, [xXMin] FLOAT, [xYMin] FLOAT, [xXMax] FLOAT, [xYMax] FLOAT,
                                        [xLevel1] NVARCHAR(60) COLLATE DATABASE_DEFAULT, [xLevel2] NVARCHAR(60) COLLATE DATABASE_DEFAULT,
                                        [xLevel3] NVARCHAR(60) COLLATE DATABASE_DEFAULT, [xLevel4] NVARCHAR(60) COLLATE DATABASE_DEFAULT,
                                        [xCellsPerObject] INT, [xFillFactor] INT, [xCompression] NVARCHAR(60) COLLATE DATABASE_DEFAULT)
  IF EXISTS (SELECT 1 FROM sys.spatial_indexes)
  BEGIN
  RAISERROR('Collect Existing Spatial Index Definitions', 10, 100) WITH NOWAIT
  INSERT #ExistingSpatialIndexes ([xSchema], [xTableName], [xIndexName], [xColumn], [xTessellation], [xXMin], [xYMin], [xXMax], [xYMax],
                                  [xLevel1], [xLevel2], [xLevel3], [xLevel4], [xCellsPerObject], [xFillFactor], [xCompression])
  SELECT xSchema = t.[Schema], [xTableName] = t.[Name], [xIndexName] = CAST(i.[name] COLLATE DATABASE_DEFAULT AS NVARCHAR(500)),
         [xColumn] = CAST(QUOTENAME(COL_NAME(i.[object_id], ic.column_id)) AS NVARCHAR(500)),
         [xTessellation] = CAST(i.tessellation_scheme COLLATE DATABASE_DEFAULT AS NVARCHAR(60)),
         [xXMin] = tz.bounding_box_xmin, [xYMin] = tz.bounding_box_ymin, [xXMax] = tz.bounding_box_xmax, [xYMax] = tz.bounding_box_ymax,
         [xLevel1] = CAST(tz.level_1_grid_desc COLLATE DATABASE_DEFAULT AS NVARCHAR(60)), [xLevel2] = CAST(tz.level_2_grid_desc COLLATE DATABASE_DEFAULT AS NVARCHAR(60)),
         [xLevel3] = CAST(tz.level_3_grid_desc COLLATE DATABASE_DEFAULT AS NVARCHAR(60)), [xLevel4] = CAST(tz.level_4_grid_desc COLLATE DATABASE_DEFAULT AS NVARCHAR(60)),
         [xCellsPerObject] = tz.cells_per_object,
         [xFillFactor] = CASE WHEN i.fill_factor = 0 THEN 100 ELSE i.fill_factor END,
         -- DATA_COMPRESSION lands on the index's internal table, not on the index.
         [xCompression] = CAST(ISNULL((SELECT MAX(p.data_compression_desc) FROM sys.internal_tables it JOIN sys.partitions p ON p.[object_id] = it.[object_id] AND p.index_id = 1
                                        WHERE it.parent_object_id = i.[object_id] AND it.parent_minor_id = i.index_id), 'NONE') COLLATE DATABASE_DEFAULT AS NVARCHAR(60))
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.spatial_indexes i ON i.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
    JOIN sys.spatial_index_tessellations tz ON tz.[object_id] = i.[object_id] AND tz.index_id = i.index_id
    JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
    WHERE t.NewTable = 0
  END
  ELSE RAISERROR('Skipping spatial index comparison: the database has no spatial index', 10, 100) WITH NOWAIT

  RAISERROR('Detect Spatial Index Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SpatialIndexChanges') IS NOT NULL DROP TABLE #SpatialIndexChanges
  SELECT s.[Schema], s.[TableName], s.[IndexName]
    INTO #SpatialIndexChanges
    FROM #ExistingSpatialIndexes ei WITH (NOLOCK)
    JOIN #SpatialIndexes s WITH (NOLOCK) ON ei.[xSchema] = s.[Schema]
                                        AND ei.[xTableName] = s.[TableName]
                                        AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(s.[IndexName])
    WHERE ei.[xColumn] <> s.[Column] COLLATE DATABASE_DEFAULT
       OR (s.[Tessellation] IS NOT NULL AND s.[Tessellation] <> ei.[xTessellation] COLLATE DATABASE_DEFAULT)
       OR (s.[XMin] IS NOT NULL AND (s.[XMin] <> ISNULL(ei.[xXMin], -1E308) OR s.[YMin] <> ISNULL(ei.[xYMin], -1E308)
                                     OR s.[XMax] <> ISNULL(ei.[xXMax], -1E308) OR s.[YMax] <> ISNULL(ei.[xYMax], -1E308)))
       OR (s.[Level1] IS NOT NULL AND s.[Level1] <> ISNULL(ei.[xLevel1], '') COLLATE DATABASE_DEFAULT)
       OR (s.[Level2] IS NOT NULL AND s.[Level2] <> ISNULL(ei.[xLevel2], '') COLLATE DATABASE_DEFAULT)
       OR (s.[Level3] IS NOT NULL AND s.[Level3] <> ISNULL(ei.[xLevel3], '') COLLATE DATABASE_DEFAULT)
       OR (s.[Level4] IS NOT NULL AND s.[Level4] <> ISNULL(ei.[xLevel4], '') COLLATE DATABASE_DEFAULT)
       OR (s.[CellsPerObject] IS NOT NULL AND s.[CellsPerObject] <> ei.[xCellsPerObject])
       OR (s.[FillFactor] IS NOT NULL AND s.[FillFactor] <> ei.[xFillFactor])
       OR (s.[CompressionType] IS NOT NULL AND s.[CompressionType] <> ei.[xCompression] COLLATE DATABASE_DEFAULT)

  -- No-drop protection tier (#270): when protected mode is active the caller forces both
  -- @DropIndexesRemovedFromProduct and @DropUnknownIndexes to 0, so the by-absence arms of the
  -- #IndexesToDrop build below never populate. Record the indexes that WOULD have been dropped by
  -- absence -- exactly the three by-absence arms of that build, each minus its @Drop... env gate:
  -- (a) indexes removed from the product (ownership-stamped, per-table cascade tightening not opting
  -- out), (b) unknown relational indexes, (c) unknown XML indexes. The modified / for-change arms
  -- (#IndexesToDropForColumnChanges, #IndexChanges, #XmlIndexChanges, and the clustered-PK XML cascade)
  -- are transient drop-then-recreate for a declared change and are deliberately EXCLUDED -- capturing
  -- them would falsely report a transient drop as protection-withheld. Audit rows only -- no DDL -- so
  -- this runs regardless of @WhatIf. ObjectType / ObjectName match the 'dropped' index audit byte-for-byte.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture indexes suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  ' + REPLACE(REPLACE([ObjName], '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping ' + REPLACE(REPLACE([ObjType], '''', ''''''), '%', '%%') + ' drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, N''' + REPLACE([ObjType], '''', '''''') + ''', N''' + REPLACE([ObjName], '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM (
        -- Arm (a): indexes removed from the product (ownership-stamped) -- @DropIndexesRemovedFromProduct
        -- env gate stripped; per-table cascade-tightening opt-out (ISNULL(...) = 1) kept.
        SELECT [ObjType] = CASE WHEN ir.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END,
               [ObjName] = ir.[Schema] + '.' + ir.[TableName] + '.' + SchemaSmith.fn_StripBracketWrapping(ir.[IndexName])
          FROM #IndexesRemovedFromProduct ir WITH (NOLOCK)
          JOIN sys.indexes i ON i.[object_id] = OBJECT_ID(ir.[Schema] + '.' + ir.[TableName]) AND i.[Name] = SchemaSmith.fn_StripBracketWrapping(ir.[IndexName])
          WHERE ISNULL((SELECT t.[DropIndexesRemovedFromProduct] FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = ir.[Schema] AND t.[Name] = ir.[TableName]), 1) = 1
        UNION
        -- Arm (b): unknown relational indexes (present in DB, absent from the product) -- @DropUnknownIndexes env gate stripped.
        SELECT [ObjType] = CASE WHEN ei.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END,
               [ObjName] = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName]
          FROM #ExistingIndexes ei WITH (NOLOCK)
          WHERE NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
            AND NOT EXISTS (SELECT * FROM #Indexes i WITH (NOLOCK) WHERE i.[Schema] = ei.[xSchema] AND i.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = ei.[xIndexName])
            -- Not an index that was just RENAMED: it is still in the pre-rename snapshot under its old name,
            -- and without this the deploy logged dropping it (or listed it as a suppressed drop) after renaming it.
            AND NOT EXISTS (SELECT * FROM #IndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = ei.[xSchema] AND rn.[TableName] = ei.[xTableName] AND rn.[OldName] = ei.[xIndexName])
        UNION
        -- Arm (c): unknown XML indexes (present in DB, absent from the product) -- @DropUnknownIndexes env gate stripped; XML indexes are never constraints.
        SELECT [ObjType] = 'index',
               [ObjName] = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName]
          FROM #ExistingXmlIndexes ei WITH (NOLOCK)
          WHERE NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
            AND NOT EXISTS (SELECT * FROM #XmlIndexes i WITH (NOLOCK) WHERE i.[Schema] = ei.[xSchema] AND i.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = ei.[xIndexName])
            -- Not an index that was just RENAMED: it is still in the pre-rename snapshot under its old name,
            -- and without this the deploy logged dropping it (or listed it as a suppressed drop) after renaming it.
            AND NOT EXISTS (SELECT * FROM #XmlIndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = ei.[xSchema] AND rn.[TableName] = ei.[xTableName] AND rn.[OldName] = ei.[xIndexName])
        UNION
        -- Arm (d): unknown spatial indexes, the same as (c).
        SELECT [ObjType] = 'index',
               [ObjName] = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName]
          FROM #ExistingSpatialIndexes ei WITH (NOLOCK)
          WHERE NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
            AND NOT EXISTS (SELECT * FROM #SpatialIndexes s WITH (NOLOCK) WHERE s.[Schema] = ei.[xSchema] AND s.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(s.[IndexName]) = ei.[xIndexName])
        UNION
        -- Arm (e): unknown JSON indexes, the same as (c).
        SELECT [ObjType] = 'index',
               [ObjName] = ei.[xSchema] + '.' + ei.[xTableName] + '.' + ei.[xIndexName]
          FROM #ExistingJsonIndexes ei WITH (NOLOCK)
          WHERE NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
            AND NOT EXISTS (SELECT * FROM #JsonIndexes j WITH (NOLOCK) WHERE j.[Schema] = ei.[xSchema] AND j.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(j.[IndexName]) = ei.[xIndexName])
      ) x
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  EXEC SchemaSmith.RecordIndexOwnerSpelling @ProductName = @ProductName, @DropIndexesRemovedFromProduct = @DropIndexesRemovedFromProduct, @WhatIf = @WhatIf

  RAISERROR('Identify unknown and modified indexes to drop', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexesToDrop') IS NOT NULL DROP TABLE #IndexesToDrop
  SELECT [Schema] = CAST([Schema] AS NVARCHAR(500)), [TableName] = CAST([TableName] AS NVARCHAR(500)), 
         [IndexName] = CAST(SchemaSmith.fn_StripBracketWrapping([IndexName]) AS NVARCHAR(500)), [IsConstraint], [IsUnique] = i.[is_unique], 
         [IsClustered] = CAST(CASE WHEN i.[type_desc] = 'CLUSTERED' THEN 1 ELSE 0 END AS BIT)
    INTO #IndexesToDrop
    FROM #IndexesRemovedFromProduct ir WITH (NOLOCK)
    JOIN sys.indexes i ON i.[object_id] = OBJECT_ID([Schema] + '.' + [TableName]) AND i.[Name] = SchemaSmith.fn_StripBracketWrapping([IndexName])
    -- Removed-from-product (ownership-stamped) drop is gated by the cascade flag + per-table
    -- tightening. The unknown (@DropUnknownIndexes) and modified branches below are unaffected.
    WHERE @DropIndexesRemovedFromProduct = 1
      AND ISNULL((SELECT t.[DropIndexesRemovedFromProduct] FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = ir.[Schema] AND t.[Name] = ir.[TableName]), 1) = 1
  UNION
  SELECT [Schema], [TableName], SchemaSmith.fn_StripBracketWrapping([IndexName]), [IsConstraint], [IsUnique], [IsClustered]
    FROM #IndexesToDropForColumnChanges WITH (NOLOCK)
  UNION
  SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint], [IsUnique], [IsClustered]
    FROM #ExistingIndexes ei WITH (NOLOCK)
    WHERE @DropUnknownIndexes = 1
      -- An index this product owns is DropIndexesRemovedFromProduct's to drop, under the table's own setting.
      AND NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
      AND NOT EXISTS (SELECT * FROM #Indexes i WITH (NOLOCK) WHERE i.[Schema] = ei.[xSchema] AND i.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = ei.[xIndexName])
      -- Not an index that was just RENAMED: it is still in the pre-rename snapshot under its old name,
      -- and without this the deploy logged dropping it (or listed it as a suppressed drop) after renaming it.
      AND NOT EXISTS (SELECT * FROM #IndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = ei.[xSchema] AND rn.[TableName] = ei.[xTableName] AND rn.[OldName] = ei.[xIndexName])
  UNION
  SELECT [Schema], [TableName], SchemaSmith.fn_StripBracketWrapping([IndexName]), [IsConstraint], [IsUnique], [IsClustered]
    FROM #IndexChanges WITH (NOLOCK)
  UNION
  SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #ExistingXmlIndexes ei WITH (NOLOCK)
    WHERE @DropUnknownIndexes = 1
      -- An index this product owns is DropIndexesRemovedFromProduct's to drop, under the table's own setting.
      AND NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
      AND NOT EXISTS (SELECT * FROM #XmlIndexes i WITH (NOLOCK) WHERE i.[Schema] = ei.[xSchema] AND i.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = ei.[xIndexName])
      -- Not an index that was just RENAMED: it is still in the pre-rename snapshot under its old name,
      -- and without this the deploy logged dropping it (or listed it as a suppressed drop) after renaming it.
      AND NOT EXISTS (SELECT * FROM #XmlIndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = ei.[xSchema] AND rn.[TableName] = ei.[xTableName] AND rn.[OldName] = ei.[xIndexName])
  UNION
  SELECT [Schema], [TableName], SchemaSmith.fn_StripBracketWrapping([IndexName]), [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #XmlIndexChanges WITH (NOLOCK)
  UNION
  SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #ExistingSpatialIndexes ei WITH (NOLOCK)
    WHERE @DropUnknownIndexes = 1
      -- An index this product owns is DropIndexesRemovedFromProduct's to drop, under the table's own setting.
      AND NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
      AND NOT EXISTS (SELECT * FROM #SpatialIndexes s WITH (NOLOCK) WHERE s.[Schema] = ei.[xSchema] AND s.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(s.[IndexName]) = ei.[xIndexName])
  UNION
  SELECT [Schema], [TableName], SchemaSmith.fn_StripBracketWrapping([IndexName]), [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #SpatialIndexChanges WITH (NOLOCK)
  UNION
  -- Unknown JSON indexes if we're dropping unknown, and JSON indexes where a declared attribute differs
  SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #ExistingJsonIndexes ei WITH (NOLOCK)
    WHERE @DropUnknownIndexes = 1
      -- An index this product owns is DropIndexesRemovedFromProduct's to drop, under the table's own setting.
      AND NOT EXISTS (SELECT 1 FROM #IndexProperties xp WITH (NOLOCK) WHERE xp.[Schema] = ei.[xSchema] AND xp.[TableName] = ei.[xTableName] AND xp.[IndexName] = ei.[xIndexName] AND xp.[value] = @ProductName)
      AND NOT EXISTS (SELECT * FROM #JsonIndexes j WITH (NOLOCK) WHERE j.[Schema] = ei.[xSchema] AND j.[TableName] = ei.[xTableName] AND SchemaSmith.fn_StripBracketWrapping(j.[IndexName]) = ei.[xIndexName])
  UNION
  SELECT [Schema], [TableName], SchemaSmith.fn_StripBracketWrapping([IndexName]), [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
    FROM #JsonIndexChanges WITH (NOLOCK)

  -- A foreign key this deploy will not re-create references an index it would drop or change, and SQL Server will not
  -- drop such an index while the key exists. Dropping the key first lost it for good, so the index is kept as it is.
  IF OBJECT_ID('tempdb..#IndexesKeptForForeignKeys') IS NOT NULL DROP TABLE #IndexesKeptForForeignKeys
  SELECT DISTINCT di.[Schema], di.[TableName], di.[IndexName],
         [KeyName] = CAST(OBJECT_SCHEMA_NAME(fk.parent_object_id) + '.' + OBJECT_NAME(fk.parent_object_id) + '.' + fk.[name] AS NVARCHAR(800))
    INTO #IndexesKeptForForeignKeys
    FROM #IndexesToDrop di WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT
    JOIN sys.foreign_keys fk ON fk.referenced_object_id = si.[object_id] AND fk.key_index_id = si.index_id
    WHERE 1 = 1
      -- An index dropped because one of its columns changes has to go; the column change cannot run around it.
      AND NOT EXISTS (SELECT * FROM #IndexesToDropForColumnChanges cc WITH (NOLOCK)
                       WHERE cc.[Schema] = di.[Schema] AND cc.[TableName] = di.[TableName] AND SchemaSmith.fn_StripBracketWrapping(cc.[IndexName]) = di.[IndexName])
      -- A key the package declares is dropped below and put back by ForeignKeyQuench.
      AND NOT EXISTS (SELECT * FROM #ForeignKeys k WITH (NOLOCK)
                       WHERE SchemaSmith.fn_StripBracketWrapping(k.[Schema]) = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                         AND SchemaSmith.fn_StripBracketWrapping(k.[TableName]) = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                         AND SchemaSmith.fn_StripBracketWrapping(k.[KeyName]) = fk.[name] COLLATE DATABASE_DEFAULT)
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  WARNING: Kept ' + REPLACE(REPLACE((k.[Schema] + '.' + k.[TableName] + '.' + k.[IndexName]) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') +
                                  ' as it is: foreign key ' + REPLACE(REPLACE(k.[KeyName], '''', ''''''), '%', '%%') + ' references it'', 10, 100) WITH NOWAIT;'
                           FROM #IndexesKeptForForeignKeys k WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  EXEC(@v_SQL)
  DELETE di FROM #IndexesToDrop di
   WHERE EXISTS (SELECT * FROM #IndexesKeptForForeignKeys k WITH (NOLOCK)
                  WHERE k.[Schema] = di.[Schema] AND k.[TableName] = di.[TableName] AND k.[IndexName] = di.[IndexName])

  -- A changed unique index, unique constraint or primary key is not dropped here. MissingIndexesAndConstraintsQuench
  -- drops it, with the foreign keys on it (and a clustered one's XML and spatial indexes), and creates the declared one
  -- in one transaction per table, so stored rows the new one refuses leave the old one in force. Not a columnstore index,
  -- one whose columns change (ALTER COLUMN needs it gone) or a full-text key index (full-text DDL cannot run in a
  -- transaction): those are dropped here as before. Nor one of a memory-optimized table, which takes no DDL in a transaction
  -- (12331): ValidateDeclaredTableAttributes lets only the order of its key columns change, which no row can break. The list is kept in SchemaSmith.PendingIndexSwaps, so a deploy
  -- resumed at the indexes step still replaces them.
  RAISERROR('Defer Changed Unique Indexes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#DeferredIndexSwaps') IS NOT NULL DROP TABLE #DeferredIndexSwaps
  SELECT DISTINCT [Schema] = SchemaSmith.fn_StripBracketWrapping(di.[Schema]), [TableName] = SchemaSmith.fn_StripBracketWrapping(di.[TableName]), di.[IndexName],
         [LogName] = di.[Schema] + '.' + di.[TableName] + '.' + QUOTENAME(di.[IndexName])
    INTO #DeferredIndexSwaps
    FROM #IndexesToDrop di WITH (NOLOCK)
    JOIN #IndexChanges ic WITH (NOLOCK) ON ic.[Schema] = di.[Schema] AND ic.[TableName] = di.[TableName]
                                       AND SchemaSmith.fn_StripBracketWrapping(ic.[IndexName]) = di.[IndexName]
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT
    WHERE (ic.[IsUnique] = 1 OR si.is_primary_key = 1) AND ic.[ColumnStore] = 0 AND si.[type] IN (1, 2)
      AND ISNULL(OBJECTPROPERTY(si.[object_id], 'TableIsMemoryOptimized'), 0) = 0
      AND NOT EXISTS (SELECT * FROM #IndexesToDropForColumnChanges cc WITH (NOLOCK)
                       WHERE cc.[Schema] = di.[Schema] AND cc.[TableName] = di.[TableName] AND SchemaSmith.fn_StripBracketWrapping(cc.[IndexName]) = di.[IndexName])
      AND NOT EXISTS (SELECT * FROM sys.fulltext_indexes fi WHERE fi.[object_id] = si.[object_id] AND fi.unique_index_id = si.index_id)
  DELETE di FROM #IndexesToDrop di
   WHERE EXISTS (SELECT * FROM #DeferredIndexSwaps ds WITH (NOLOCK)
                  WHERE ds.[Schema] = SchemaSmith.fn_StripBracketWrapping(di.[Schema]) AND ds.[TableName] = SchemaSmith.fn_StripBracketWrapping(di.[TableName]) AND ds.[IndexName] = di.[IndexName])
  DELETE p FROM SchemaSmith.PendingIndexSwaps p
   WHERE p.[SessionId] = CASE WHEN @WhatIf = 1 THEN @@SPID ELSE 0 END
     AND EXISTS (SELECT * FROM #Tables t WITH (NOLOCK)
                  WHERE SchemaSmith.fn_StripBracketWrapping(t.[Schema]) = p.[Schema] COLLATE DATABASE_DEFAULT AND SchemaSmith.fn_StripBracketWrapping(t.[Name]) = p.[TableName] COLLATE DATABASE_DEFAULT)
  INSERT SchemaSmith.PendingIndexSwaps ([SessionId], [Schema], [TableName], [IndexName])
    SELECT CASE WHEN @WhatIf = 1 THEN @@SPID ELSE 0 END, ds.[Schema], ds.[TableName], ds.[IndexName] FROM #DeferredIndexSwaps ds WITH (NOLOCK)
  -- A replace is not online whatever the build's options: the drop of the old key holds the table to the end of its
  -- transaction. It is built with the plain statement and recorded so, and REQUIRE refuses it (RefuseUnmetOnlineRequire).
  UPDATE ol SET [Form] = 'unavailable', [Options] = '', [Reason] = 'a changed unique key is replaced in one transaction with the drop of the old one, which holds the table', [Replaced] = 1
    FROM #OnlineForms ol
    JOIN #DeferredIndexSwaps ds WITH (NOLOCK) ON ol.[Kind] = 'index' AND SchemaSmith.fn_StripBracketWrapping(ol.[Schema]) = ds.[Schema]
                                       AND SchemaSmith.fn_StripBracketWrapping(ol.[TableName]) = ds.[TableName] AND ol.[IndexName] = ds.[IndexName]
   WHERE ol.[Mode] <> 'OFF'
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  ' + REPLACE(REPLACE(ds.[LogName], '''', ''''''), '%', '%%') + ' is unique: it is replaced in one transaction when it is recreated'', 10, 100) WITH NOWAIT;'
                           FROM #DeferredIndexSwaps ds WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  -- Need to drop all the XML indexes if we're removing the clustered PK
  INSERT #IndexesToDrop ([Schema], [TableName], [IndexName], [IsConstraint], [IsUnique], [IsClustered])
    SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
      FROM #ExistingXmlIndexes ei WITH (NOLOCK)
      WHERE EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND id.[IsClustered] = 1)
        AND NOT EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND [xIndexName] = [IndexName])
  -- and the spatial indexes, which need the clustered primary key just as XML indexes do; the create pass puts them back.
  INSERT #IndexesToDrop ([Schema], [TableName], [IndexName], [IsConstraint], [IsUnique], [IsClustered])
    SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
      FROM #ExistingSpatialIndexes ei WITH (NOLOCK)
      WHERE EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND id.[IsClustered] = 1)
        AND NOT EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND [xIndexName] = [IndexName])
  -- and the JSON indexes, which cannot exist without it.
  INSERT #IndexesToDrop ([Schema], [TableName], [IndexName], [IsConstraint], [IsUnique], [IsClustered])
    SELECT [xSchema], [xTableName], [xIndexName], [IsConstraint] = 0, [IsUnique] = 0, [IsClustered] = 0
      FROM #ExistingJsonIndexes ei WITH (NOLOCK)
      WHERE EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND id.[IsClustered] = 1)
        AND NOT EXISTS (SELECT * FROM #IndexesToDrop id WITH (NOLOCK) WHERE [xSchema] = [Schema] AND [xTableName] = [TableName] AND [xIndexName] = [IndexName])
  -- A secondary XML index goes with the index it is built on: SQL Server drops it implicitly, so it is listed here and
  -- the manifest records it dropped beside the one that took it (whichever drop runs first, the other finds it gone).
  INSERT #IndexesToDrop ([Schema], [TableName], [IndexName], [IsConstraint], [IsUnique], [IsClustered])
    SELECT DISTINCT id.[Schema], id.[TableName], CAST(sec.[name] COLLATE DATABASE_DEFAULT AS NVARCHAR(500)), 0, 0, 0
      FROM #IndexesToDrop id WITH (NOLOCK)
      JOIN sys.xml_indexes pri ON pri.[object_id] = OBJECT_ID(id.[Schema] + '.' + id.[TableName]) AND pri.[name] COLLATE DATABASE_DEFAULT = id.[IndexName]
      JOIN sys.xml_indexes sec ON sec.[object_id] = pri.[object_id] AND sec.using_xml_index_id = pri.index_id
     WHERE NOT EXISTS (SELECT * FROM #IndexesToDrop x WITH (NOLOCK)
                        WHERE x.[Schema] = id.[Schema] AND x.[TableName] = id.[TableName] AND x.[IndexName] = sec.[name] COLLATE DATABASE_DEFAULT)
  
  -- A system-versioned table's primary key cannot be dropped while versioning is on (13557, which reaches the log only
  -- as "Could not drop constraint"). Both the drops below and the clustered-conflict drop after the column changes take
  -- one off when a key column changes, so versioning is suspended first. The history table it pairs with is recorded on
  -- the table in an extended property: a history table can have any name, and re-enabling with the wrong one would start
  -- an empty history. The column changes are mirrored onto the history table further down, and
  -- MissingIndexesAndConstraintsQuench turns versioning back on once the key exists again. Recorded in the database
  -- rather than in this run, so a run that fails part-way is resumed by the next one.
  -- OnlineApply REQUIRE: refused before any index is dropped.
  IF EXISTS (SELECT 1 FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] = 'REQUIRE') EXEC SchemaSmith.RefuseUnmetOnlineRequire

  RAISERROR('Suspend System Versioning On Temporal Tables Losing Their Primary Key', 10, 100) WITH NOWAIT
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
  BEGIN
    SET @v_SQL = NULL
    EXEC sp_executesql N'SELECT @out = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
         ''RAISERROR(''''  Suspending system versioning on '' + REPLACE(REPLACE(t.[Schema] + ''.'' + t.[Name], '''''''', ''''''''''''), ''%'', ''%%'') + '''''', 10, 100) WITH NOWAIT;'' + CHAR(13) + CHAR(10) +
         ''EXEC sys.sp_addextendedproperty N''''SchemaSmith_SuspendedHistory'''', N'''''' + REPLACE(QUOTENAME(SCHEMA_NAME(h.[schema_id])) + ''.'' + QUOTENAME(h.[name]), '''''''', '''''''''''') +
         '''''', N''''SCHEMA'''', N'''''' + REPLACE(SCHEMA_NAME(st.[schema_id]), '''''''', '''''''''''') + '''''', N''''TABLE'''', N'''''' + REPLACE(st.[name], '''''''', '''''''''''') + '''''';'' + CHAR(13) + CHAR(10) +
         ''ALTER TABLE '' + t.[Schema] + ''.'' + t.[Name] + '' SET (SYSTEM_VERSIONING = OFF);'' AS NVARCHAR(MAX))
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.tables st ON st.[object_id] = OBJECT_ID(t.[Schema] + ''.'' + t.[Name]) AND st.temporal_type = 2
    JOIN sys.tables h ON h.[object_id] = st.history_table_id
    WHERE t.IsTemporal = 1
      AND (EXISTS (SELECT * FROM #IndexesToDrop di WITH (NOLOCK)
                     JOIN sys.indexes si ON si.[object_id] = st.[object_id] AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT AND si.is_primary_key = 1
                    WHERE di.[Schema] = t.[Schema] AND di.[TableName] = t.[Name])
                OR EXISTS (SELECT * FROM #DeferredIndexSwaps ds WITH (NOLOCK)
                    JOIN sys.indexes si ON si.[object_id] = st.[object_id] AND si.[name] = ds.[IndexName] COLLATE DATABASE_DEFAULT AND si.is_primary_key = 1
                    WHERE ds.[Schema] = SchemaSmith.fn_StripBracketWrapping(t.[Schema]) AND ds.[TableName] = SchemaSmith.fn_StripBracketWrapping(t.[Name]))
           OR (EXISTS (SELECT * FROM #Indexes i WITH (NOLOCK)
                        WHERE i.[Schema] = t.[Schema] AND i.[TableName] = t.[Name] AND i.[Clustered] = 1
                          AND NOT EXISTS (SELECT * FROM sys.indexes x WHERE x.[object_id] = st.[object_id] AND x.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) COLLATE DATABASE_DEFAULT))
               AND EXISTS (SELECT * FROM sys.indexes pk WHERE pk.[object_id] = st.[object_id] AND pk.is_primary_key = 1 AND pk.[type] IN (1, 5))))
    FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')', N'@out NVARCHAR(MAX) OUTPUT', @out = @v_SQL OUTPUT
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  END

  RAISERROR('Fixup Modified Fillfactors', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Fixup ' + REPLACE(REPLACE(CASE WHEN IsConstraint = 1 THEN 'constraint' ELSE 'index' END, '''', ''''''), '%', '%%') + ' fillfactor in ' + REPLACE(REPLACE(i.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[IndexName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT; ' +
                                  'ALTER INDEX ' + i.[IndexName] + ' ON ' + i.[Schema] + '.' + i.[TableName] + ' REBUILD WITH (FILLFACTOR = ' + CONVERT(NVARCHAR(5), i.[FillFactor]) + ', SORT_IN_TEMPDB = ON' +
                                  CASE WHEN ol.[Form] IN ('online', 'resumable') THEN ', ONLINE = ON' ELSE '' END + ');' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''' + REPLACE(CASE WHEN ei.IsConstraint = 1 THEN 'constraint' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' AS NVARCHAR(MAX))
                           FROM #ExistingIndexes ei WITH (NOLOCK)
                           JOIN #Indexes i WITH (NOLOCK) ON ei.[xSchema] = i.[Schema]
                                                        AND ei.[xTableName] = i.[TableName]
                                                        AND ei.[xIndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
                           LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                                                  AND ol.[IndexName] = ei.[xIndexName]
                           WHERE i.[UpdateFillFactor] = 1
                             AND ei.[FillFactor] <> i.[FillFactor]
                             -- The indexes step replaces a deferred unique index with its declared fill factor.
                             AND NOT EXISTS (SELECT * FROM #DeferredIndexSwaps ds WITH (NOLOCK)
                                              WHERE ds.[Schema] = SchemaSmith.fn_StripBracketWrapping(i.[Schema]) AND ds.[TableName] = SchemaSmith.fn_StripBracketWrapping(i.[TableName]) AND ds.[IndexName] = ei.[xIndexName])
                             AND NOT EXISTS (SELECT * FROM #IndexesToDrop di WITH (NOLOCK) WHERE di.[Schema] = i.[Schema] AND di.[TableName] = i.[TableName] AND di.[IndexName] = ei.[xIndexName])
                             AND INDEXPROPERTY(OBJECT_ID(i.[Schema] + '.' + i.[TableName]), ei.[xIndexName], 'IndexID') IS NOT NULL
                             -- A preview leaves a modified index in place; the deploy has dropped it by now and rebuilds nothing.
                             AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                              WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'constraint')
                                                                AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(ei.[xIndexName])))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  RAISERROR('Drop FullText Indexes Referencing Unique Indexes That Will Be Dropped', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping fulltext index on ' + REPLACE(REPLACE(ef.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ef.[TableName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP FULLTEXT INDEX ON ' + ef.[Schema] + '.' + ef.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''fullTextIndex'', N''' + REPLACE((ef.[Schema] + '.' + ef.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #IndexesToDrop id WITH (NOLOCK)
                           JOIN #ExistingFullTextIndexes ef WITH (NOLOCK) ON id.[Schema] = ef.[Schema]
                                                                         AND id.[TableName] = ef.[TableName]
                                                                         AND id.[IndexName] = SchemaSmith.fn_StripBracketWrapping(ef.[KeyIndex])
                           JOIN sys.fulltext_indexes fi ON fi.[object_id] = OBJECT_ID(ef.[Schema] + '.' + ef.[TableName])
                           -- A preview drops nothing, so one an earlier pass would drop is still here; count it once.
                           WHERE @WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                             WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'fullTextIndex'
                                                               AND a.ObjectName = ef.[Schema] + '.' + ef.[TableName])
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  -- A key, a foreign key or a check comes off for a column change and goes back when the columns have changed. All of that is
  -- one transaction, so no other session and no stopped deploy finds the rule gone. The tables of #ColumnPassApart cannot be
  -- in it: their keys come back in the later steps. When the template has both kinds, everything from here to the end of the
  -- loop runs twice, first for those tables, and for all that is no column change, then for the others in their transaction.
  -- An index the package does not declare, which this run keeps, goes back either way.
  EXEC SchemaSmith.ListWhatColumnChangesTakeOff
  DECLARE @v_HasColumnUnit BIT = CASE WHEN EXISTS (SELECT 1 FROM #ColumnPassObjects o WHERE o.[WholePass] = 1 AND NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = o.[Schema] AND a.[TableName] = o.[TableName])) THEN 1 ELSE 0 END
  DECLARE @v_ColumnPass TINYINT = 2, @v_ColumnUnit BIT
  IF OBJECT_ID('tempdb..#ColumnChangesLater') IS NOT NULL DROP TABLE #ColumnChangesLater
  SELECT * INTO #ColumnChangesLater FROM #ColumnChanges WHERE 1 = 0
  IF @WhatIf = 0 AND @v_HasColumnUnit = 1 AND EXISTS (SELECT 1 FROM #ColumnPassApart)
  BEGIN
    SET @v_ColumnPass = 1
    INSERT #ColumnChangesLater SELECT * FROM #ColumnChanges cc WHERE NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = cc.[Schema] AND a.[TableName] = cc.[TableName])
    DELETE cc FROM #ColumnChanges cc WHERE NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = cc.[Schema] AND a.[TableName] = cc.[TableName])
    IF OBJECT_ID('tempdb..#IndexesToDropLater') IS NOT NULL DROP TABLE #IndexesToDropLater
    SELECT * INTO #IndexesToDropLater FROM #IndexesToDrop di WHERE NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = di.[Schema] AND a.[TableName] = di.[TableName])
    DELETE di FROM #IndexesToDrop di WHERE NOT EXISTS (SELECT 1 FROM #ColumnPassApart a WHERE a.[Schema] = di.[Schema] AND a.[TableName] = di.[TableName])
    IF OBJECT_ID('tempdb..#SbPoliciesLater') IS NOT NULL DROP TABLE #SbPoliciesLater
    SELECT * INTO #SbPoliciesLater FROM #SbPolicies p
     WHERE EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d JOIN #ColumnChangesLater cc ON d.referenced_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                    WHERE d.referencing_id = OBJECT_ID(p.[PolicyName]))
    DELETE p FROM #SbPolicies p
     WHERE NOT EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d JOIN #ColumnChanges cc ON d.referenced_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                        WHERE d.referencing_id = OBJECT_ID(p.[PolicyName]))
  END
  WHILE @v_ColumnPass <= 2
  BEGIN
  SET @v_ColumnUnit = CASE WHEN @v_ColumnPass = 2 THEN @v_HasColumnUnit ELSE 0 END
  RAISERROR('Identify Keys And Indexes That Go Back After The Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ColumnPassForeignKeys') IS NOT NULL DROP TABLE #ColumnPassForeignKeys
  CREATE TABLE #ColumnPassForeignKeys ([ChildSchema] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [ChildTable] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [KeyName] NVARCHAR(128) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#ColumnPassIndexes') IS NOT NULL DROP TABLE #ColumnPassIndexes
  CREATE TABLE #ColumnPassIndexes ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [IndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                   [ObjectId] INT, [IndexId] INT, [Kind] VARCHAR(12) COLLATE DATABASE_DEFAULT, [IsClustered] BIT, [Declared] BIT, [Changed] BIT, [Online] BIT,
                                   [LostBecause] NVARCHAR(400) COLLATE DATABASE_DEFAULT, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT)
  INSERT #ColumnPassIndexes ([Schema], [TableName], [IndexName], [ObjectId], [IndexId], [Kind], [IsClustered], [Declared], [Changed], [Online], [LostBecause])
  SELECT d.[Schema], d.[TableName], d.[IndexName], i.[object_id], i.index_id, CASE WHEN d.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END, CASE WHEN i.[type] IN (1, 5) THEN 1 ELSE 0 END,
         w.[Declared], CASE WHEN EXISTS (SELECT 1 FROM #IndexChanges ic WITH (NOLOCK) WHERE ic.[Schema] = d.[Schema] AND ic.[TableName] = d.[TableName] AND SchemaSmith.fn_StripBracketWrapping(ic.[IndexName]) = d.[IndexName]) THEN 1 ELSE 0 END,
         CASE WHEN @v_ColumnUnit = 0 AND i.[type] IN (1, 2) AND SchemaSmith.fn_OnlineOperationsAvailable() = 1
                   AND EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = d.[Schema] AND ot.[Name] = d.[TableName] AND ot.[Mode] <> 'OFF') THEN 1 ELSE 0 END,
         CASE WHEN EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                            WHERE cc.[Schema] = d.[Schema] AND cc.[TableName] = d.[TableName] AND cc.[ColumnScript] LIKE 'AS (%'
                              AND (i.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'
                                   OR EXISTS (SELECT 1 FROM sys.index_columns x WHERE x.[object_id] = i.[object_id] AND x.index_id = i.index_id AND COL_NAME(x.[object_id], x.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT)))
              THEN 'a computed column it uses is dropped and added again later in the deploy'
              WHEN EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                             JOIN sys.index_columns x ON x.[object_id] = i.[object_id] AND x.index_id = i.index_id AND x.key_ordinal > 0
                                                     AND COL_NAME(x.[object_id], x.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT
                            WHERE cc.[Schema] = d.[Schema] AND cc.[TableName] = d.[TableName]
                              AND (REPLACE(UPPER(cc.[ColumnScript] COLLATE Latin1_General_BIN2), ' ', '') LIKE '%(MAX)%' OR LTRIM(UPPER(cc.[ColumnScript] COLLATE Latin1_General_BIN2)) LIKE 'XML%'
                                   OR EXISTS (SELECT 1 FROM (VALUES ('TEXT'), ('NTEXT'), ('IMAGE'), ('GEOMETRY'), ('GEOGRAPHY'), ('JSON')) n([Type])
                                               WHERE LTRIM(UPPER(cc.[ColumnScript] COLLATE Latin1_General_BIN2)) + ' ' LIKE n.[Type] + ' %')))
              THEN 'a column of its key changes to a type that no index key can have' END
    FROM #IndexesToDrop d WITH (NOLOCK)
    JOIN sys.indexes i ON i.[object_id] = OBJECT_ID(d.[Schema] + '.' + d.[TableName]) AND i.[name] = d.[IndexName] COLLATE DATABASE_DEFAULT
    CROSS APPLY (SELECT [Declared] = CASE WHEN EXISTS (SELECT 1 FROM #Indexes x WITH (NOLOCK) WHERE x.[Schema] = d.[Schema] AND x.[TableName] = d.[TableName] AND SchemaSmith.fn_StripBracketWrapping(x.[IndexName]) = d.[IndexName]) THEN 1 ELSE 0 END,
                        [Owned] = CASE WHEN EXISTS (SELECT 1 FROM #IndexesRemovedFromProduct ir WITH (NOLOCK) WHERE ir.[Schema] = d.[Schema] AND ir.[TableName] = d.[TableName] AND SchemaSmith.fn_StripBracketWrapping(ir.[IndexName]) = d.[IndexName]) THEN 1 ELSE 0 END,
                        [DropsOwned] = CASE WHEN @DropIndexesRemovedFromProduct = 1 AND ISNULL((SELECT t.[DropIndexesRemovedFromProduct] FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = d.[Schema] AND t.[Name] = d.[TableName]), 1) = 1 THEN 1 ELSE 0 END) w
   WHERE i.[type] IN (1, 2, 5, 6)
     AND ISNULL(OBJECTPROPERTY(i.[object_id], 'TableIsMemoryOptimized'), 0) = 0
     AND EXISTS (SELECT 1 FROM #IndexesToDropForColumnChanges f WITH (NOLOCK) WHERE f.[Schema] = d.[Schema] AND f.[TableName] = d.[TableName] AND SchemaSmith.fn_StripBracketWrapping(f.[IndexName]) = d.[IndexName])
     AND ((w.[Declared] = 1 AND i.is_unique = 1)
          OR (w.[Declared] = 0 AND (EXISTS (SELECT 1 FROM #KeptPrimaryKeys k WITH (NOLOCK) WHERE k.[Schema] = d.[Schema] AND k.[TableName] = d.[TableName] AND k.[IndexName] = d.[IndexName])
                                    OR CASE WHEN w.[Owned] = 1 THEN w.[DropsOwned] ELSE @DropUnknownIndexes END = 0)))
     -- A column that goes takes the indexes on it along.
     AND NOT EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                      WHERE cc.[Schema] = d.[Schema] AND cc.[TableName] = d.[TableName] AND cc.[DropOnly] = 1
                        AND (i.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'
                             OR EXISTS (SELECT 1 FROM sys.index_columns x WHERE x.[object_id] = i.[object_id] AND x.index_id = i.index_id AND COL_NAME(x.[object_id], x.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT)))
  DELETE #ColumnPassIndexes WHERE [LostBecause] IS NOT NULL AND [Declared] = 1
  IF EXISTS (SELECT 1 FROM #ColumnPassIndexes)
  BEGIN
    IF OBJECT_ID('tempdb..#LiveIndexScripts') IS NOT NULL DROP TABLE #LiveIndexScripts
    CREATE TABLE #LiveIndexScripts ([ObjectId] INT NOT NULL, [IndexId] INT NOT NULL, [TargetTable] NVARCHAR(600) COLLATE DATABASE_DEFAULT NULL, [Online] BIT NOT NULL,
                                    [BesideTable] BIT NOT NULL DEFAULT 0, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL)
    INSERT #LiveIndexScripts ([ObjectId], [IndexId], [Online]) SELECT [ObjectId], [IndexId], [Online] FROM #ColumnPassIndexes
    EXEC SchemaSmith.ScriptLiveIndexes
    UPDATE p SET [CreateSql] = s.[CreateSql] FROM #ColumnPassIndexes p JOIN #LiveIndexScripts s ON s.[ObjectId] = p.[ObjectId] AND s.[IndexId] = p.[IndexId]
  END
  IF @v_ColumnUnit = 1
  BEGIN
    IF @WhatIf = 1
      RAISERROR('  The columns would change in one transaction with the keys, foreign keys and checks on them', 10, 100) WITH NOWAIT
    ELSE
    BEGIN
      RAISERROR('  Changing the columns in one transaction with the keys, foreign keys and checks on them', 10, 100) WITH NOWAIT
      SET XACT_ABORT ON
      BEGIN TRANSACTION
      SET @v_PolicyUnit = 1
    END
  END

  -- Another table's key over a column the package removes goes for good, here with its index or below with the column. One the
  -- package does not declare is a protection this change is not about. One it drops itself is not in the catalog any more, or
  -- in a preview is listed already.
  SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: Foreign key ' + REPLACE(REPLACE(w.[KeyName], '''', ''''''), '%', '%%') + ' goes with column ' + REPLACE(REPLACE(MIN(w.[ColumnName]), '''', ''''''), '%', '%%') +
                          ', which the package removes. The package does not declare the key, so nothing puts it back'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                     FROM (SELECT [KeyName] = QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]),
                                  [ColumnName] = cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]
                             FROM sys.foreign_keys fk
                             JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.[object_id]
                             JOIN #ColumnChanges cc WITH (NOLOCK) ON cc.[DropOnly] = 1 AND OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) = fk.referenced_object_id
                                                                 AND SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) = COL_NAME(fc.referenced_object_id, fc.referenced_column_id) COLLATE DATABASE_DEFAULT
                            WHERE fk.parent_object_id <> fk.referenced_object_id
                              AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                                               WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])
                              AND NOT EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                                               WHERE OBJECT_ID(f.[Schema] + '.' + f.[TableName]) = fk.parent_object_id
                                                 AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = fk.[name] COLLATE DATABASE_DEFAULT)
                              AND NOT EXISTS (SELECT 1 FROM #TablesRemovedFromProduct tr WITH (NOLOCK)
                                               WHERE OBJECT_ID(tr.[Schema] + '.' + QUOTENAME(tr.[TableName])) = fk.parent_object_id)
                              AND NOT (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                                WHERE a.SessionId = @@SPID AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                                                                  AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                                                                    = REPLACE(REPLACE(OBJECT_SCHEMA_NAME(fk.parent_object_id) + '.' + OBJECT_NAME(fk.parent_object_id) + '.' + fk.[name], '[', ''), ']', '') COLLATE DATABASE_DEFAULT))) w
                    GROUP BY w.[KeyName]
                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
  IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  RAISERROR('Drop Referencing Foreign Keys When Dropping Unique Indexes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SchemaSmithKeysComingOff') IS NOT NULL DROP TABLE #SchemaSmithKeysComingOff
  CREATE TABLE #SchemaSmithKeysComingOff ([KeyId] INT NOT NULL PRIMARY KEY)
  IF @WhatIf = 0
  BEGIN
    INSERT #SchemaSmithKeysComingOff ([KeyId])
    SELECT DISTINCT fk.[object_id]
      FROM #IndexesToDrop di WITH (NOLOCK)
      JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT
      JOIN sys.foreign_keys fk ON fk.referenced_object_id = si.[object_id] AND fk.key_index_id = si.index_id
      WHERE di.[IsConstraint] = 1 OR di.[IsUnique] = 1
    EXEC SchemaSmith.RecordForeignKeysComingOff
  END
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping foreign Key ' + REPLACE(REPLACE(OBJECT_SCHEMA_NAME(fk.parent_object_id), '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(OBJECT_NAME(fk.parent_object_id), '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(fk.[name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + ' DROP CONSTRAINT ' + QUOTENAME(fk.[name]) + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #IndexesToDrop di WITH (NOLOCK)
                           JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT
                           JOIN sys.foreign_keys fk ON fk.referenced_object_id = si.[object_id] AND fk.key_index_id = si.index_id
                           WHERE (IsConstraint = 1 OR IsUnique = 1)
                             -- The deploy has dropped these tables by now, and their keys with them.
                             AND NOT EXISTS (SELECT 1 FROM #TablesRemovedFromProduct tr WITH (NOLOCK)
                           WHERE OBJECT_ID(tr.[Schema] + '.' + QUOTENAME(tr.[TableName])) = fk.parent_object_id)
                             AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                    WHERE a.SessionId = @@SPID AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                        = REPLACE(REPLACE(OBJECT_SCHEMA_NAME(fk.parent_object_id) + '.' + OBJECT_NAME(fk.parent_object_id) + '.' + fk.[name], '[', ''), ']', '') COLLATE DATABASE_DEFAULT))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT DISTINCT @@SPID, 'foreignKey', QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]), 'wouldDrop'
        FROM #IndexesToDrop di WITH (NOLOCK)
        JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND si.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT
        JOIN sys.foreign_keys fk ON fk.referenced_object_id = si.[object_id] AND fk.key_index_id = si.index_id
        WHERE (IsConstraint = 1 OR IsUnique = 1)
          AND NOT EXISTS (SELECT 1 FROM #TablesRemovedFromProduct tr WITH (NOLOCK)
                           WHERE OBJECT_ID(tr.[Schema] + '.' + QUOTENAME(tr.[TableName])) = fk.parent_object_id)
          AND NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                    WHERE a.SessionId = @@SPID AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                        = REPLACE(REPLACE(OBJECT_SCHEMA_NAME(fk.parent_object_id) + '.' + OBJECT_NAME(fk.parent_object_id) + '.' + fk.[name], '[', ''), ']', '') COLLATE DATABASE_DEFAULT)
  
  RAISERROR('Drop Unknown and Modified Indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  Dropping ' + REPLACE(REPLACE(CASE WHEN IsConstraint = 1 THEN 'constraint' ELSE 'index' END, '''', ''''''), '%', '%%') + ' ' + REPLACE(REPLACE(di.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(di.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(di.[IndexName]), '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN IsConstraint = 1
                                       THEN 'IF OBJECT_ID(N''' + REPLACE((di.[Schema] + '.' + QUOTENAME(di.[IndexName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + di.[Schema] + '.' + di.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(di.[IndexName]) + od.[With] + ';'
                                       WHEN ISNULL(OBJECTPROPERTY(OBJECT_ID(di.[Schema] + '.' + di.[TableName]), 'TableIsMemoryOptimized'), 0) = 1
                                       THEN 'IF INDEXPROPERTY(OBJECT_ID(N''' + REPLACE((di.[Schema] + '.' + di.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + '''), N''' + REPLACE(di.[IndexName], '''', '''''') + ''', ''IndexID'') IS NOT NULL ALTER TABLE ' + di.[Schema] + '.' + di.[TableName] + ' DROP INDEX ' + QUOTENAME(di.[IndexName]) + ';'
                                       ELSE 'IF INDEXPROPERTY(OBJECT_ID(N''' + REPLACE((di.[Schema] + '.' + di.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + '''), N''' + REPLACE(di.[IndexName], '''', '''''') + ''', ''IndexID'') IS NOT NULL DROP INDEX ' + QUOTENAME(di.[IndexName]) + ' ON ' + di.[Schema] + '.' + di.[TableName] + od.[With] + ';'
                                       END + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, N''' + REPLACE(dk.[Kind], '''', '''''') + ''', N''' + REPLACE((di.[Schema] + '.' + di.[TableName] + '.' + QUOTENAME(di.[IndexName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'', ' + CASE WHEN od.[With] <> '' THEN '''online''' ELSE 'NULL' END + ');'
                                  FROM #IndexesToDrop di WITH (NOLOCK)
                                  -- Only a clustered index can be dropped online (3745); its heap is then built without blocking.
                                  CROSS APPLY (SELECT [With] = CASE WHEN di.[IsClustered] = 1 AND @v_ColumnUnit = 0 AND SchemaSmith.fn_OnlineOperationsAvailable() = 1
                                                                         AND EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = di.[Schema] AND ot.[Name] = di.[TableName] AND ot.[Mode] <> 'OFF')
                                                                    THEN ' WITH (ONLINE = ON)' ELSE '' END) od
                                  -- An XML index is recorded as xmlIndex, as its create is, so a re-created one reads as one object.
                                  CROSS APPLY (SELECT [Kind] = CASE WHEN di.IsConstraint = 1 THEN 'constraint'
                                                                    WHEN EXISTS (SELECT 1 FROM sys.xml_indexes x WHERE x.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND x.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT) THEN 'xmlIndex'
                                                                    ELSE 'index' END) dk
                                  -- A memory-optimized table takes no ALTER TABLE but the columnstore's own drop while it has one, so that goes first.
                                  ORDER BY CASE WHEN ISNULL(OBJECTPROPERTY(OBJECT_ID(di.[Schema] + '.' + di.[TableName]), 'TableIsMemoryOptimized'), 0) = 1 AND INDEXPROPERTY(OBJECT_ID(di.[Schema] + '.' + di.[TableName]), di.[IndexName], 'IsColumnstore') = 1 THEN 0 ELSE 1 END, CASE WHEN [IsClustered] = 0 THEN 0 ELSE 1 END
                                  FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'index'/'constraint'/'xmlIndex' 'dropped' audit above.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, dk.[Kind], di.[Schema] + '.' + di.[TableName] + '.' + QUOTENAME(di.[IndexName]), 'wouldDrop'
        FROM #IndexesToDrop di WITH (NOLOCK)
        CROSS APPLY (SELECT [Kind] = CASE WHEN di.IsConstraint = 1 THEN 'constraint'
                                          WHEN EXISTS (SELECT 1 FROM sys.xml_indexes x WHERE x.[object_id] = OBJECT_ID(di.[Schema] + '.' + di.[TableName]) AND x.[name] = di.[IndexName] COLLATE DATABASE_DEFAULT) THEN 'xmlIndex'
                                          ELSE 'index' END) dk

  -- A check or statistics object the package does not declare and the deploy keeps (its drop setting is off) is carried as a
  -- declared one from here on: a column change drops it and puts it back, and it is never taken for its column's own check.
  -- A check on a column that goes, and the check that is its column's own, are left to the passes below.
  RAISERROR('Keep Undeclared Check Constraints And Statistics', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#KeptUndeclared') IS NOT NULL DROP TABLE #KeptUndeclared
  CREATE TABLE #KeptUndeclared ([ObjectClass] VARCHAR(12) COLLATE DATABASE_DEFAULT, [Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                                [ObjectId] INT, [ObjectName] SYSNAME COLLATE DATABASE_DEFAULT)
  INSERT INTO #KeptUndeclared ([ObjectClass], [Schema], [TableName], [ObjectId], [ObjectName])
  SELECT 'check', t.[Schema], t.[Name], ck.[object_id], ck.[name] COLLATE DATABASE_DEFAULT
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.check_constraints ck ON ck.parent_object_id = OBJECT_ID(t.[Schema] + '.' + t.[Name])
   WHERE t.NewTable = 0
     AND NOT EXISTS (SELECT 1 FROM #ColumnChangesLater l WHERE l.[Schema] = t.[Schema] AND l.[TableName] = t.[Name])
     AND (@DropCheckConstraintsRemovedFromProduct = 0 OR t.[DropCheckConstraintsRemovedFromProduct] = 0)
     AND NOT EXISTS (SELECT 1 FROM #CheckConstraints cc WITH (NOLOCK)
                      WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                        AND SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]) = ck.[name] COLLATE DATABASE_DEFAULT)
     AND (EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                   WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.[DefinitionChanged] = 1
                     AND ck.[definition] LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%')
          OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                      WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND RTRIM(ISNULL(c.[CheckExpression], '')) <> '' AND ck.parent_column_id <> 0
                        AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = COL_NAME(ck.parent_object_id, ck.parent_column_id) COLLATE DATABASE_DEFAULT))
     AND NOT EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                      WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.[DropOnly] = 1
                        AND ck.[definition] LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%')
     AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                      WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND RTRIM(ISNULL(c.[CheckExpression], '')) <> '' AND ck.parent_column_id <> 0
                        AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = COL_NAME(ck.parent_object_id, ck.parent_column_id) COLLATE DATABASE_DEFAULT
                        AND (ck.is_system_named = 1
                             OR SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]) = SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
                             OR SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'CHECK', ck.[name], 'expression', c.[CheckExpression], ck.[definition]) = 1))
  INSERT INTO #KeptUndeclared ([ObjectClass], [Schema], [TableName], [ObjectId], [ObjectName])
  SELECT 'statistics', t.[Schema], t.[Name], st.[stats_id], st.[name] COLLATE DATABASE_DEFAULT
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.stats st ON st.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND st.user_created = 1
   WHERE t.NewTable = 0
     AND (@DropStatisticsRemovedFromProduct = 0 OR t.[DropStatisticsRemovedFromProduct] = 0)
     AND NOT EXISTS (SELECT 1 FROM #Statistics s WITH (NOLOCK)
                      WHERE s.[Schema] = t.[Schema] AND s.[TableName] = t.[Name]
                        AND SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]) = st.[name] COLLATE DATABASE_DEFAULT)
     AND EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                  WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.[DefinitionChanged] = 1)
     AND NOT EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                      WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.[DropOnly] = 1
                        AND (EXISTS (SELECT 1 FROM sys.stats_columns sc
                                      WHERE sc.[object_id] = st.[object_id] AND sc.stats_id = st.stats_id
                                        AND COL_NAME(sc.[object_id], sc.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName))
                             OR st.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'))
  INSERT INTO #CheckConstraints ([_RowId], [Schema], [TableName], [ConstraintName], [Expression], [Enforced], [Validated], [NotForReplication])
  SELECT 0, k.[Schema], k.[TableName], QUOTENAME(k.[ObjectName]), SchemaSmith.fn_StripParenWrapping(ck.[definition]),
         CASE WHEN ck.is_disabled = 1 THEN 0 END, CASE WHEN ck.is_not_trusted = 1 THEN 0 END, ck.is_not_for_replication
    FROM #KeptUndeclared k
    JOIN sys.check_constraints ck ON ck.[object_id] = k.[ObjectId]
   WHERE k.[ObjectClass] = 'check'
  INSERT INTO #Statistics ([_RowId], [Schema], [TableName], [StatisticName], [SampleSize], [FilterExpression], [Columns])
  SELECT 0, k.[Schema], k.[TableName], QUOTENAME(k.[ObjectName]), 0, CASE WHEN st.has_filter = 1 THEN SchemaSmith.fn_StripParenWrapping(st.filter_definition) END,
         STUFF((SELECT ',' + QUOTENAME(COL_NAME(sc.[object_id], sc.column_id))
                  FROM sys.stats_columns sc
                 WHERE sc.[object_id] = st.[object_id] AND sc.stats_id = st.stats_id
                 ORDER BY sc.stats_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')
    FROM #KeptUndeclared k
    JOIN sys.stats st ON st.[object_id] = OBJECT_ID(k.[Schema] + '.' + k.[TableName]) AND st.stats_id = k.[ObjectId]
   WHERE k.[ObjectClass] = 'statistics'

  RAISERROR('Identify Statistics To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#StatisticsToDropForChanges') IS NOT NULL DROP TABLE #StatisticsToDropForChanges
  SELECT DISTINCT cc.[Schema], cc.[TableName], [StatName] = i.[name] COLLATE DATABASE_DEFAULT, [UserCreated] = i.user_created
    INTO #StatisticsToDropForChanges
    FROM sys.stats i 
    JOIN #ColumnChanges cc WITH (NOLOCK) ON i.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
    AND cc.[DefinitionChanged] = 1  -- #509
    AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                      WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])  -- #358
    LEFT JOIN sys.stats_columns ic ON ic.[object_id] = i.[object_id]
                                                AND ic.[stats_id] = i.[stats_id]
                                                AND COL_NAME(ic.[object_id], ic.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)
    WHERE (ic.column_id IS NOT NULL
        OR i.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%')
      -- The statistics of an index that stays go with the index, and cannot be dropped on their own.
      AND NOT EXISTS (SELECT 1 FROM sys.indexes x WHERE x.[object_id] = i.[object_id] AND x.index_id = i.stats_id)
  
  RAISERROR('Drop Statistics Referencing Modified Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping statistic ' + REPLACE(REPLACE(id.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(id.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME([StatName]), '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP STATISTICS ' + id.[Schema] + '.' + id.[TableName] + '.' + QUOTENAME([StatName]) + ';' +
                                  -- The engine's own statistics are not the package's objects, so only a user statistic is reported.
                                  CASE WHEN id.[UserCreated] = 1
                                       THEN CHAR(13) + CHAR(10) + 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''statistic'', N''' + REPLACE((id.[Schema] + '.' + id.[TableName] + '.' + QUOTENAME([StatName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                       ELSE '' END AS NVARCHAR(MAX))
                           FROM #StatisticsToDropForChanges id WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  RAISERROR('Identify Foreign Keys To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#FKsToDropForChanges') IS NOT NULL DROP TABLE #FKsToDropForChanges
  SELECT DISTINCT [Schema] = QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) COLLATE DATABASE_DEFAULT, [TableName] = QUOTENAME(OBJECT_NAME(fk.parent_object_id)) COLLATE DATABASE_DEFAULT, FKName = fk.[name]
    INTO #FKsToDropForChanges
    FROM sys.foreign_key_columns fc
    LEFT JOIN sys.foreign_keys fk ON fk.object_id = fc.constraint_object_id
    JOIN #ColumnChanges cc WITH (NOLOCK) ON (OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) = fk.parent_object_id
                                         AND SchemaSmith.fn_StripBracketWrapping(cc.ColumnName) = COL_NAME(fc.[parent_object_id], fc.parent_column_id))
                                         OR (OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) = fk.referenced_object_id
                                         AND SchemaSmith.fn_StripBracketWrapping(cc.ColumnName) = COL_NAME(fc.[referenced_object_id], fc.referenced_column_id))
    WHERE cc.[DefinitionChanged] = 1  -- #509
      AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)  -- #358
                        WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])

  IF @WhatIf = 1
    DELETE df FROM #FKsToDropForChanges df
     WHERE EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                    WHERE a.SessionId = @@SPID AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                        = REPLACE(REPLACE(df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName], '[', ''), ']', '') COLLATE DATABASE_DEFAULT)
        -- The deploy has dropped these tables by now, and their keys with them.
        OR EXISTS (SELECT 1 FROM #TablesRemovedFromProduct tr WITH (NOLOCK)
                    WHERE tr.[Schema] COLLATE DATABASE_DEFAULT = df.[Schema] AND QUOTENAME(tr.[TableName]) COLLATE DATABASE_DEFAULT = df.[TableName])

  -- They come back in ForeignKeyQuench, or when the deploy fails before it. A key the package does not declare comes back as it
  -- was; those the run does not keep (on a table it dropped, or one that drops such keys) were dropped in the steps above.
  IF @WhatIf = 0
  BEGIN
    DELETE #SchemaSmithKeysComingOff
    INSERT #SchemaSmithKeysComingOff ([KeyId])
    SELECT DISTINCT fk.[object_id]
      FROM #FKsToDropForChanges df WITH (NOLOCK)
      JOIN sys.foreign_keys fk ON fk.[name] = df.[FKName] COLLATE DATABASE_DEFAULT
                              AND fk.parent_object_id = OBJECT_ID(df.[Schema] + '.' + df.[TableName])
    EXEC SchemaSmith.RecordForeignKeysComingOff
  END

  RAISERROR('Drop Foreign Keys Referencing Modified Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping foreign Key ' + REPLACE(REPLACE(df.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(df.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(df.[FKName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((df.[Schema] + '.' + QUOTENAME(df.[FKName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + df.[Schema] + '.' + df.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(df.[FKName]) + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #FKsToDropForChanges df WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', df.[Schema] + '.' + df.[TableName] + '.' + df.[FKName], 'wouldDrop'
        FROM #FKsToDropForChanges df WITH (NOLOCK)
  
  RAISERROR('Identify Defaults To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#DefaultsToDropForChanges') IS NOT NULL DROP TABLE #DefaultsToDropForChanges
  SELECT cc.[Schema], cc.[TableName], DefaultName = dc.[name], cc.[ColumnName]
    INTO #DefaultsToDropForChanges
    FROM sys.default_constraints dc
    JOIN #ColumnChanges cc WITH (NOLOCK) ON dc.[parent_object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                        AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)
                                        AND cc.[DefinitionChanged] = 1  -- #509
                                        AND cc.[DroppedWithTheAdd] IS NULL
                                        AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                                                          WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])  -- #358

  RAISERROR('Drop Defaults Referencing Modified Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping default ' + REPLACE(REPLACE(dd.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(dd.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(dd.[DefaultName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((dd.[Schema] + '.' + QUOTENAME(dd.[DefaultName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL BEGIN ALTER TABLE ' + dd.[Schema] + '.' + dd.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(dd.[DefaultName]) + '; ' +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((dd.[Schema] + '.' + dd.[TableName] + '.' + dd.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ' (default)'', ''dropped''); END' AS NVARCHAR(MAX))
                           FROM #DefaultsToDropForChanges dd WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  RAISERROR('Identify Check Constraints To Drop Based On Column Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ChecksToDropForChanges') IS NOT NULL DROP TABLE #ChecksToDropForChanges
  SELECT cc.[Schema], cc.[TableName], CheckName = ck.[name] COLLATE DATABASE_DEFAULT,
         [CheckColumn] = CASE WHEN ck.parent_column_id <> 0 THEN COL_NAME(ck.parent_object_id, ck.parent_column_id) END COLLATE DATABASE_DEFAULT,
         [PlainAlter] = CAST(CASE WHEN cc.[MustDropAndRecreate] = 0 AND cc.[MustSwapColumn] = 0 AND cc.[DropOnly] = 0 THEN 1 ELSE 0 END AS BIT),
         [InUnit] = CAST(0 AS BIT)
    INTO #ChecksToDropForChanges
    FROM sys.check_constraints ck
    JOIN #ColumnChanges cc WITH (NOLOCK) ON ck.[parent_object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) 
                                        AND ((ck.parent_column_id <> 0 AND COL_NAME(ck.parent_object_id, ck.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(cc.ColumnName))
                                          OR (ck.parent_column_id = 0 AND ck.[definition] LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.ColumnName)), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'))
                                        AND cc.[DefinitionChanged] = 1  -- #509
                                        AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s WITH (NOLOCK)
                                                          WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])  -- #358

  -- A check on columns that are only altered waits for 'Alter Columns With The Check Constraints On Them', which drops it,
  -- alters the columns and adds the declared check back in one transaction. One on a column that is swapped, dropped or
  -- created again is dropped here, as is every check on a table with an online column change: the drop's schema lock
  -- would make that change block the table for its whole length.
  IF OBJECT_ID('tempdb..#CheckAlterTables') IS NOT NULL DROP TABLE #CheckAlterTables
  SELECT DISTINCT fc.[Schema], fc.[TableName]
    INTO #CheckAlterTables
    FROM #ChecksToDropForChanges fc WITH (NOLOCK)
   WHERE NOT EXISTS (SELECT 1 FROM #ChecksToDropForChanges f2 WITH (NOLOCK)
                      WHERE f2.[Schema] = fc.[Schema] AND f2.[TableName] = fc.[TableName] AND f2.[CheckName] = fc.[CheckName] AND f2.[PlainAlter] = 0)
     AND NOT EXISTS (SELECT 1 FROM #ColumnOnline co WITH (NOLOCK)
                      WHERE co.[Schema] = fc.[Schema] AND co.[TableName] = fc.[TableName] AND co.[Form] = 'online')
  UPDATE fc SET [InUnit] = 1
    FROM #ChecksToDropForChanges fc
   WHERE EXISTS (SELECT 1 FROM #CheckAlterTables t WITH (NOLOCK) WHERE t.[Schema] = fc.[Schema] AND t.[TableName] = fc.[TableName])
     AND NOT EXISTS (SELECT 1 FROM #ChecksToDropForChanges f2 WITH (NOLOCK)
                      WHERE f2.[Schema] = fc.[Schema] AND f2.[TableName] = fc.[TableName] AND f2.[CheckName] = fc.[CheckName] AND f2.[PlainAlter] = 0)

  RAISERROR('Drop Check Constraints Referencing Modified Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping check constraint ' + REPLACE(REPLACE(fc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(fc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(fc.CheckName, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  -- The audit rides inside the guard: a check matched through two changed columns appears twice
                                  -- here, and only the pass that actually drops it may count it.
                                  'IF OBJECT_ID(N''' + REPLACE((fc.[Schema] + '.' + QUOTENAME(fc.CheckName)) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL BEGIN ALTER TABLE ' + fc.[Schema] + '.' + fc.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(fc.CheckName) + '; ' +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((fc.[Schema] + '.' + fc.[TableName] + '.' + fc.CheckName) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped''); END' AS NVARCHAR(MAX))
                           FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                           WHERE fc.[InUnit] = 0
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  -- WhatIf twin of the embedded audit above and of the drop in the column pass; same source.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT DISTINCT @@SPID, 'constraint', fc.[Schema] + '.' + fc.[TableName] + '.' + fc.CheckName, 'wouldDrop'
        FROM #ChecksToDropForChanges fc WITH (NOLOCK)

  IF EXISTS (SELECT 1 FROM #SbPolicies)
  BEGIN
    -- SQL Server alters no memory-optimized table inside a transaction (12331), so a template with one goes without, and the
    -- policies are recorded for the next deploy to create again (RestoreSetAsidePolicies). Nothing holds the tables then, so
    -- the run, or its preview, says what can be read meanwhile. A disabled policy hides nothing.
    SET @v_PolicyUnit = 1
    IF @v_ColumnUnit = 0
    EXEC sp_executesql N'IF EXISTS (SELECT 1 FROM sys.tables st JOIN #Tables t WITH (NOLOCK) ON OBJECT_ID(t.[Schema] + ''.'' + t.[Name]) = st.[object_id]
                                     WHERE st.is_memory_optimized = 1) SET @p_Unit = 0', N'@p_Unit BIT OUTPUT', @p_Unit = @v_PolicyUnit OUTPUT
    IF @v_PolicyUnit = 0
    BEGIN
      SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: Security policy ' + REPLACE(REPLACE([PolicyName], '''', ''''''), '%', '%%') + CASE WHEN @WhatIf = 1 THEN ' would be' ELSE ' is' END
                                + ' off while the columns change, and other sessions can read the rows it hides: the template has a memory-optimized table, which SQL Server does not alter inside a transaction. Make this change when nobody else reads the table.'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                         FROM #SbPolicies WHERE [CreateSql] LIKE '% WITH (STATE = ON, SCHEMABINDING = ON)%' ORDER BY [PolicyName]
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
      IF @v_SQL IS NOT NULL EXEC(@v_SQL)
    END
  END
  IF @WhatIf = 0 AND EXISTS (SELECT 1 FROM #SbPolicies)
  BEGIN
    RAISERROR('Drop Schema-Bound Security Policies Over Changing Columns', 10, 100) WITH NOWAIT
    IF @v_PolicyUnit = 1
    BEGIN
      IF @v_ColumnUnit = 0
      BEGIN
        SET XACT_ABORT ON
        BEGIN TRANSACTION
      END
    END
    ELSE
    BEGIN
      DECLARE @v_PolicyLock INT
      EXEC @v_PolicyLock = sp_getapplock @Resource = N'SchemaSmith_SecurityPolicyOff', @LockMode = 'Shared', @LockOwner = 'Session'
      IF @v_PolicyLock < 0
        RAISERROR('The column changes stopped before a security policy came off: they waited for another deploy in this database that was creating one again, until the lock timeout ran out. Run again once that deploy finishes.', 16, 1)
      DELETE s FROM SchemaSmith.SetAsideSecurityPolicies s JOIN #SbPolicies p ON p.[PolicyName] = s.[PolicyName] COLLATE DATABASE_DEFAULT
      INSERT SchemaSmith.SetAsideSecurityPolicies ([PolicyName], [CreateSql]) SELECT [PolicyName], [CreateSql] FROM #SbPolicies
    END
    INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
      SELECT @@SPID, 'securityPolicy', PARSENAME([PolicyName], 2) + '.' + PARSENAME([PolicyName], 1), 'dropped' FROM #SbPolicies
    SELECT @v_SQL = (SELECT 'RAISERROR(''  Drop security policy ' + REPLACE(REPLACE([PolicyName], '''', ''''''), '%', '%%') + ' - it reads a changing column; created again after the column pass'', 10, 100) WITH NOWAIT' + CHAR(13) + CHAR(10)
                              + 'DROP SECURITY POLICY ' + [PolicyName] + CHAR(13) + CHAR(10)
                         FROM #SbPolicies ORDER BY [PolicyName]
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)
  END

  RAISERROR('Swap Columns Requiring Data-Preserving Replacement', 10, 100) WITH NOWAIT
  DECLARE @v_SwapSchema NVARCHAR(256), @v_SwapTable NVARCHAR(256), @v_SwapColumn NVARCHAR(256), @v_SwapColumnScript NVARCHAR(MAX), @v_SwapPaddingOff BIT
  DECLARE swap_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT cc.[Schema], cc.[TableName], SchemaSmith.fn_StripBracketWrapping(cc.ColumnName),
           ISNULL(STUFF(cc.[ColumnScript], LEN(cc.[ColumnScript]) - CASE WHEN cc.[ColumnScript] LIKE '% NOT NULL' THEN 8 ELSE 4 END, 0, cc.[MaskClause]), cc.[ColumnScript])
      FROM #ColumnChanges cc WITH (NOLOCK)
      WHERE cc.MustSwapColumn = 1
  OPEN swap_cursor
  FETCH NEXT FROM swap_cursor INTO @v_SwapSchema, @v_SwapTable, @v_SwapColumn, @v_SwapColumnScript
  WHILE @@FETCH_STATUS = 0
  BEGIN
    -- Read here, not in the cursor: a cursor over the caller's #Columns recompiles this procedure's temp-table reads on every call.
    SET @v_SwapPaddingOff = CONVERT(BIT, CASE WHEN EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                                          WHERE c.[Schema] = @v_SwapSchema AND c.[TableName] = @v_SwapTable
                                                            AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = @v_SwapColumn
                                                            AND c.[PaddingApplies] = 1 AND c.[AnsiPadding] = 0) THEN 1 ELSE 0 END)
    -- At most 128 characters: QUOTENAME of a longer name is NULL, and so is every statement built from it.
    DECLARE @v_TempColName NVARCHAR(256) = LEFT(@v_SwapColumn, 118) + '_swap_temp'
    -- The data type without NULL/NOT NULL
    DECLARE @v_SwapDataType NVARCHAR(MAX) = RTRIM(REPLACE(REPLACE(@v_SwapColumnScript, ' NOT NULL', ''), ' NULL', ''))
    -- Non-encrypted swap: add as NULL, copy data, then enforce NOT NULL if needed
    -- Each step must execute separately so SQL Server can resolve column names after ADD
    -- Step 1: Add temp column as NULL (can't add NOT NULL to non-empty table without default)
    -- An unpadded NOT NULL replacement takes a temporary default instead, because step 3's ALTER COLUMN would pad it.
    DECLARE @v_SwapDefaultName NVARCHAR(256) = QUOTENAME(LEFT('DF_SchemaSmith_PadSwap_' + @v_TempColName, 128))
    DECLARE @v_SwapNotNullOff BIT = CASE WHEN @v_SwapPaddingOff = 1 AND @v_SwapColumnScript LIKE '%NOT NULL%' THEN 1 ELSE 0 END
    SET @v_SQL = 'RAISERROR(''  Swapping column ' + REPLACE(REPLACE(@v_SwapSchema, '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(@v_SwapTable, '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(@v_SwapColumn), '''', ''''''), '%', '%%') + ' (data-preserving replacement)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                 CASE WHEN @v_SwapPaddingOff = 1 THEN 'SET ANSI_PADDING OFF;' + CHAR(13) + CHAR(10) ELSE '' END +
                 'ALTER TABLE ' + @v_SwapSchema + '.' + @v_SwapTable + ' ADD ' + QUOTENAME(@v_TempColName) + ' ' + @v_SwapDataType +
                 CASE WHEN @v_SwapNotNullOff = 1
                      THEN ' NOT NULL CONSTRAINT ' + @v_SwapDefaultName + ' DEFAULT ' + CASE WHEN @v_SwapDataType LIKE '%BINARY%' THEN '0x' ELSE '''''' END
                      ELSE ' NULL' END + ';'
    -- A security policy filters the copy for every login, so the rows it hides would keep an empty value when the original is
    -- dropped. The policy goes off and on again in one transaction with the ADD, whose schema lock keeps every reader out
    -- meanwhile. An account that may not see policies cannot tell that one is there, so it stops when it cannot read every row.
    DECLARE @v_SwapAddSql NVARCHAR(MAX) = @v_SQL, @v_SwapPolicyOff NVARCHAR(MAX) = NULL, @v_SwapPolicyUnseen BIT = 0,
            @v_SwapObjectId INT = OBJECT_ID(@v_SwapSchema + '.' + @v_SwapTable)
    IF SchemaSmith.fn_ServerMajorVersion() >= 13
      EXEC sp_executesql N'SELECT @p_Off = (SELECT ''ALTER SECURITY POLICY '' + QUOTENAME(SCHEMA_NAME(sp.[schema_id])) + ''.'' + QUOTENAME(sp.[name]) + '' WITH (STATE = OFF); ''
                                              FROM sys.security_policies sp
                                             WHERE sp.is_enabled = 1
                                               AND EXISTS (SELECT 1 FROM sys.security_predicates p WHERE p.[object_id] = sp.[object_id] AND p.target_object_id = @p_Table)
                                             ORDER BY sp.[object_id] FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''),
                                  @p_Unseen = CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(), ''DATABASE'', ''VIEW DEFINITION'') = 1 THEN 0
                                                   WHEN EXISTS (SELECT 1 FROM sys.tables WHERE [object_id] = @p_Table AND is_memory_optimized = 1) THEN 0 ELSE 1 END',
                         N'@p_Table INT, @p_Off NVARCHAR(MAX) OUTPUT, @p_Unseen BIT OUTPUT', @p_Table = @v_SwapObjectId, @p_Off = @v_SwapPolicyOff OUTPUT, @p_Unseen = @v_SwapPolicyUnseen OUTPUT
    IF @v_SwapPolicyOff IS NULL AND @v_SwapPolicyUnseen = 0
    BEGIN
      IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
    END
    -- Step 2: Copy data from original to temp
    SET @v_SQL = 'UPDATE ' + @v_SwapSchema + '.' + @v_SwapTable + ' SET ' + QUOTENAME(@v_TempColName) + ' = ' + QUOTENAME(@v_SwapColumn) + ';'
    IF @v_SwapPolicyOff IS NOT NULL OR @v_SwapPolicyUnseen = 1
      SET @v_SQL = 'SET XACT_ABORT ON; BEGIN TRANSACTION;' + CHAR(13) + CHAR(10) +
                   'EXEC(N''' + REPLACE(@v_SwapAddSql, '''', '''''') + ''');' + CHAR(13) + CHAR(10) +
                   ISNULL(@v_SwapPolicyOff + CHAR(13) + CHAR(10), '') +
                   CASE WHEN @v_SwapPolicyUnseen = 1
                        THEN 'IF (SELECT COUNT_BIG(*) FROM ' + @v_SwapSchema + '.' + @v_SwapTable + ') < (SELECT SUM(p.[rows]) FROM sys.partitions p WHERE p.[object_id] = ' + CONVERT(VARCHAR(11), @v_SwapObjectId) + ' AND p.index_id IN (0, 1)) ' +
                             'RAISERROR(''Replacing column %s would lose its values in rows this account cannot see: a security policy hides them. Nothing was changed. Deploy as an account that can alter the policy, or switch the policy off for the deploy.'', 16, 1, N''' +
                             REPLACE(@v_SwapSchema + '.' + @v_SwapTable + '.' + QUOTENAME(@v_SwapColumn), '''', '''''') + ''');' + CHAR(13) + CHAR(10)
                        ELSE '' END +
                   'EXEC(N''' + REPLACE(@v_SQL, '''', '''''') + ''');' + CHAR(13) + CHAR(10) +
                   ISNULL(REPLACE(@v_SwapPolicyOff, ' WITH (STATE = OFF); ', ' WITH (STATE = ON); '), '') + 'COMMIT TRANSACTION;'
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
    -- Step 3: If original was NOT NULL, enforce it on the temp column now that data is copied
    IF @v_SwapNotNullOff = 1
    BEGIN
      SET @v_SQL = 'ALTER TABLE ' + @v_SwapSchema + '.' + @v_SwapTable + ' DROP CONSTRAINT ' + @v_SwapDefaultName + ';'
      IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
    END
    ELSE IF @v_SwapColumnScript LIKE '%NOT NULL%'
    BEGIN
      SET @v_SQL = 'ALTER TABLE ' + @v_SwapSchema + '.' + @v_SwapTable + ' ALTER COLUMN ' + QUOTENAME(@v_TempColName) + ' ' + @v_SwapColumnScript + ';'
      IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
    END
    -- Step 4: Drop original column
    SET @v_SQL = 'ALTER TABLE ' + @v_SwapSchema + '.' + @v_SwapTable + ' DROP COLUMN ' + QUOTENAME(@v_SwapColumn) + ';'
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
    -- Step 5: Rename temp to original
    SET @v_SQL = 'EXEC sp_rename N''' + REPLACE((@v_SwapSchema + '.' + @v_SwapTable + '.' + QUOTENAME(@v_TempColName)) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(@v_SwapColumn, '''', '''''') + ''', ''COLUMN'';' + CHAR(13) + CHAR(10) +
                 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''column'', N''' + REPLACE((@v_SwapSchema + '.' + @v_SwapTable + '.' + QUOTENAME(@v_SwapColumn)) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');'
    IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
    -- Step 6: the replacement was built without the declared ROWGUIDCOL, so it goes back on.
    SET @v_SQL = ''
    SELECT @v_SQL = CASE WHEN op.[IsRowGuidCol] = 1 THEN 'ALTER TABLE ' + @v_SwapSchema + '.' + @v_SwapTable + ' ALTER COLUMN ' + QUOTENAME(@v_SwapColumn) + ' ADD ROWGUIDCOL;' ELSE '' END
      FROM #Columns c WITH (NOLOCK)
      CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
      WHERE c.[Schema] = @v_SwapSchema AND c.[TableName] = @v_SwapTable AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = @v_SwapColumn
    IF @v_SQL <> '' BEGIN IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL) END
    FETCH NEXT FROM swap_cursor INTO @v_SwapSchema, @v_SwapTable, @v_SwapColumn, @v_SwapColumnScript
  END
  CLOSE swap_cursor
  DEALLOCATE swap_cursor

  -- An ordinary column that is replaced is added again further down, after the columns it may depend on have changed. An add
  -- that fails there (a Default that does not convert, #927) puts the old column back, so the drop and the add are one
  -- transaction. A template with a memory-optimized table goes without, as SQL Server alters none inside one (12331).
  DECLARE @v_ReplaceUnit BIT = 0
  IF @WhatIf = 0 AND EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                               JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
                              WHERE cc.[MustDropAndRecreate] = 1 AND cc.[MustSwapColumn] = 0 AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '')
  BEGIN
    SET @v_ReplaceUnit = 1
    -- OBJECTPROPERTY and not sys.tables.is_memory_optimized, which 2014 brought.
    IF @v_ColumnUnit = 0 AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE OBJECTPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), 'TableIsMemoryOptimized') = 1)
      SET @v_ReplaceUnit = 0
  END
  IF @v_ReplaceUnit = 1
  BEGIN
    SET XACT_ABORT ON
    BEGIN TRANSACTION
  END

  -- MissingIndexesAndConstraintsQuench adds these back, after scripts the new expression may depend on, so the drop and the
  -- add cannot be one transaction. What each one was is kept until then.
  IF @WhatIf = 0
    INSERT #DroppedComputedColumns ([Schema], [TableName], [ColumnName], [Definition])
      SELECT cc.[Schema], cc.[TableName], cc.[ColumnName],
             'AS ' + sc.[definition] + CASE WHEN sc.is_persisted = 1 THEN ' PERSISTED' + CASE WHEN sc.is_nullable = 0 THEN ' NOT NULL' ELSE '' END ELSE '' END
        FROM #ColumnChanges cc WITH (NOLOCK)
        JOIN sys.computed_columns sc ON sc.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                    AND QUOTENAME(sc.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
        WHERE cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0 AND sc.[definition] IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM #DroppedComputedColumns d WHERE d.[Schema] = cc.[Schema] AND d.[TableName] = cc.[TableName] AND d.[ColumnName] = cc.[ColumnName])

  RAISERROR('Drop Modified Computed Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping columns from ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ' (' + REPLACE(REPLACE(MessageColumns, '''', ''''''), '%', '%%') + ')'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' DROP ' + ScriptColumns + ';' + AuditLines AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        ScriptColumns = STUFF((SELECT ', ' + 'COLUMN ' + [ColumnName] FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0 AND cc.[DroppedWithTheAdd] IS NULL ORDER BY cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        -- One row per column; the column is put back under the same name, so the two read as one change.
                                        AuditLines = (SELECT CHAR(13) + CHAR(10) + 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''column'', N''' + REPLACE((cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                                        FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0 AND cc.[DroppedWithTheAdd] IS NULL ORDER BY cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'),
                                        MessageColumns = STUFF((SELECT ', ' + [ColumnName] FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0 AND cc.[DroppedWithTheAdd] IS NULL ORDER BY cc.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                                   WHERE NewTable = 0
                                     AND EXISTS (SELECT * FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0 AND cc.[DroppedWithTheAdd] IS NULL)) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  -- No-drop protection tier (#270): when protected mode is active the caller forces
  -- @DropColumnsRemovedFromProduct to 0 so the drop block below never runs. Record the columns that
  -- WOULD have been dropped by absence (present on the table, absent from the package -- #ColumnChanges
  -- DropOnly rows -- and the per-table cascade tightening not opting out) to the ChangeAudit seam as
  -- 'dropSuppressed' so the run can surface a manifest. Audit rows only -- no DDL -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture columns suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Column ' + REPLACE(REPLACE(cc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[ColumnName], '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''column'', N''' + REPLACE((cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM #ColumnChanges cc WITH (NOLOCK)
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
      WHERE cc.DropOnly = 1
        AND t.NewTable = 0
        AND ISNULL(t.[DropColumnsRemovedFromProduct], 1) = 1
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  RAISERROR('Drop Columns No Longer Part of The Product Definition', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping columns from ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ' (' + REPLACE(REPLACE(MessageColumns, '''', ''''''), '%', '%%') + ')'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' DROP ' + ScriptColumns + ';' AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        ScriptColumns = STUFF((SELECT ', ' + 'COLUMN ' + [ColumnName] FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.DropOnly = 1 ORDER BY [ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        MessageColumns = STUFF((SELECT ', ' + [ColumnName] FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.DropOnly = 1 ORDER BY [ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                                   WHERE NewTable = 0
                                     AND @DropColumnsRemovedFromProduct = 1
                                     AND ISNULL(t.[DropColumnsRemovedFromProduct], 1) = 1
                                     AND EXISTS (SELECT * FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name] AND cc.DropOnly = 1)) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  -- The column and its data are gone, so the deployment summary says so (#607), as on the other engines.
  IF @DropColumnsRemovedFromProduct = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'column', cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName], CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
        FROM #ColumnChanges cc WITH (NOLOCK)
        JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
        WHERE cc.DropOnly = 1
          AND t.NewTable = 0
          AND ISNULL(t.[DropColumnsRemovedFromProduct], 1) = 1

  RAISERROR('Detect Default Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#DefaultChanges') IS NOT NULL DROP TABLE #DefaultChanges
  SELECT c.[Schema], c.[TableName], c.[ColumnName],
         [DefaultName] = (SELECT [Name]
                          FROM sys.default_constraints dc
                          WHERE dc.parent_object_id = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
                            AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]))
  INTO #DefaultChanges
  FROM #Tables t WITH (NOLOCK)
           JOIN #Columns c WITH (NOLOCK) ON c.[Schema] = t.[Schema]
      AND c.[TableName] = t.[Name]
      AND c.[NewColumn] = 0
           JOIN INFORMATION_SCHEMA.COLUMNS ic ON ic.TABLE_SCHEMA = SchemaSmith.fn_StripBracketWrapping(c.[Schema])
      AND ic.TABLE_NAME = SchemaSmith.fn_StripBracketWrapping(c.[TableName])
      AND ic.COLUMN_NAME = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
  WHERE t.NewTable = 0
    -- The function is not inlineable (it loops), so each call is a separate execution: a column with no default, most of
    -- them, skips it. NULL in either form compares as before.
    AND CASE WHEN ic.COLUMN_DEFAULT IS NULL THEN NULL ELSE SchemaSmith.fn_StripParenWrapping(ic.COLUMN_DEFAULT) END <> ISNULL(c.[Default], 'NULL')
    -- #242: the texts differ, but a reframed default always differs. Ask what was actually applied.
    AND SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'COLUMN', c.[ColumnName], 'default',
          c.[Default], ISNULL(ic.COLUMN_DEFAULT, '')) = 0

  -- Truly new physical columns were added previously, now we need to determine which columns need to be added back due change from computed to physical columns
  UPDATE #Columns 
    SET NewColumn = 0 
    WHERE NewColumn = 1 
      AND RTRIM(ISNULL([ComputedExpression], '')) = ''
  UPDATE c
    SET NewColumn = 1
    FROM #Columns c
    WHERE EXISTS (SELECT * FROM #ColumnChanges cc WITH (NOLOCK) WHERE cc.[Schema] = c.[Schema] AND cc.[TableName] = c.[TableName] and cc.ColumnName = c.ColumnName AND cc.MustDropAndRecreate = 1 AND cc.MustSwapColumn = 0)
       -- Dropped by an attempt that then lost a deadlock or a lock wait: the retry finds no column to compare.
       OR EXISTS (SELECT 1 FROM #DroppedComputedColumns d WITH (NOLOCK) WHERE d.[Schema] = c.[Schema] AND d.[TableName] = c.[TableName] AND d.[ColumnName] = c.[ColumnName]
                     AND COLUMNPROPERTY(OBJECT_ID(d.[Schema] + '.' + d.[TableName]), SchemaSmith.fn_StripBracketWrapping(d.[ColumnName]), 'ColumnId') IS NULL)
  
  EXEC SchemaSmith.StampTableOwnership @ProductName = @ProductName, @WhatIf = @WhatIf

  RAISERROR('Add Missing Physical Columns', 10, 100) WITH NOWAIT
  -- Need to do this a second time for the edge case of replacing a computed column with a physical column
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding ' + REPLACE(REPLACE(CAST(ColumnCount AS NVARCHAR(100)), '''', ''''''), '%', '%%') + ' new columns to ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE((CASE WHEN RTRIM(ISNULL(VariantList, '')) <> '' THEN ' (variant: ' + VariantList + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ADD ' + ColumnScripts + ';' + AuditLines AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        ColumnScripts = STUFF((SELECT ', ' + CAST([ColumnScript] AS NVARCHAR(MAX)) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' ORDER BY c.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        AuditLines = (SELECT CHAR(13) + CHAR(10) + 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''column'', N''' + REPLACE((c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');'
                                                        FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' ORDER BY c.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'),
                                        ColumnCount = (SELECT COUNT(*) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = ''),
                                        VariantList = STUFF((SELECT ', ' + CAST(REPLACE(RTRIM(c.[VariantName]), '''', '''''') AS NVARCHAR(MAX))
                                                               FROM #Columns c WITH (NOLOCK)
                                                               WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = ''
                                                                 AND RTRIM(ISNULL(c.[VariantName], '')) <> '' FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                                   WHERE NewTable = 0
                                     AND EXISTS (SELECT * FROM #Columns c WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '')) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  IF @v_ReplaceUnit = 1
  BEGIN
    COMMIT TRANSACTION
    IF @v_PolicyUnit = 0 SET XACT_ABORT OFF
  END

  RAISERROR('Drop Modified Defaults', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping default ' + REPLACE(REPLACE(dc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(dc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(dc.[DefaultName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((dc.[Schema] + '.' + QUOTENAME(dc.[DefaultName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL BEGIN ALTER TABLE ' + dc.[Schema] + '.' + dc.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(dc.[DefaultName]) + '; ' +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((dc.[Schema] + '.' + dc.[TableName] + '.' + dc.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ' (default)'', ''dropped''); END' AS NVARCHAR(MAX))
                           FROM #DefaultChanges dc WITH (NOLOCK)
                           WHERE dc.[DefaultName] IS NOT NULL
                             AND NOT EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                                              WHERE cc.[Schema] = dc.[Schema] AND cc.[TableName] = dc.[TableName] AND cc.[ColumnName] = dc.[ColumnName] AND cc.[DroppedWithTheAdd] = 1)
                             -- A preview drops nothing, so a default the column-change pass would drop is still here; count it once.
                             AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM #DefaultsToDropForChanges dd WITH (NOLOCK)
                                                              WHERE dd.[Schema] = dc.[Schema] AND dd.[TableName] = dc.[TableName] AND dd.[DefaultName] = dc.[DefaultName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  -- A foreign key whose definition changed is replaced by ForeignKeyQuench, its drop and add in one transaction, so stored
  -- rows the new key refuses leave the old one in force.

  RAISERROR('Collect Existing Statistics Definitions', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ExistingStats') IS NOT NULL DROP TABLE #ExistingStats
  SELECT t.[Schema], [TableName] = t.[Name], [StatsName] = si.[Name] COLLATE DATABASE_DEFAULT,
         StatisticScript = 'CREATE STATISTICS ' +
                           QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT) + ' ON ' + t.[Schema] + '.' + t.[Name] + ' (' +
                           STUFF((SELECT ',' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))
                              FROM sys.stats_columns ic
                              WHERE si.[object_id] = ic.[object_id] AND si.stats_id = ic.stats_id
                              ORDER BY ic.stats_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')' +
                           CASE WHEN si.has_filter = 1 THEN ' WHERE ' + SchemaSmith.fn_StripParenWrapping(si.filter_definition) ELSE '' END 
    INTO #ExistingStats 
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.stats si ON si.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
                                   AND auto_created = 0
                                   AND user_created = 1
                                   -- is_temporary (2012 col) omitted: temporary stats exist only on readable secondaries; SchemaSmith targets a writable primary where it is always 0
                                   -- The flags above decide what is a user statistic; a name is not evidence either way.
    WHERE t.NewTable = 0
  
  RAISERROR('Detect Statistics Changes', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#StatsChanges') IS NOT NULL DROP TABLE #StatsChanges
  SELECT s.[Schema], s.[TableName], s.[StatisticName]
    INTO #StatsChanges
    FROM #Statistics s WITH (NOLOCK)
    JOIN #ExistingStats es WITH (NOLOCK) ON s.[Schema] = es.[Schema]
                                        AND s.[TableName] = es.[TableName]
                                        AND SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]) = es.[StatsName]
    WHERE es.StatisticScript <> 'CREATE STATISTICS ' + s.[StatisticName] + ' ON ' + s.[Schema] + '.' + s.[TableName] + ' (' + s.[Columns] + ')' +
                                CASE WHEN RTRIM(ISNULL(s.[FilterExpression], '')) <> '' THEN ' WHERE ' + SchemaSmith.fn_ExpressionMapEffective(s.[Schema], s.[TableName], 'STATISTIC', s.[StatisticName], 'filter', s.[FilterExpression], SchemaSmith.fn_StripParenWrapping((SELECT st2.filter_definition FROM sys.stats st2 WHERE st2.[object_id] = OBJECT_ID(s.[Schema] + '.' + s.[TableName]) AND st2.[name] = SchemaSmith.fn_StripBracketWrapping(s.[StatisticName])))) ELSE '' END
  
  RAISERROR('Drop Modified Statistics', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping statistics ' + REPLACE(REPLACE(sc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(sc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(sc.[StatisticName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP STATISTICS ' + sc.[Schema] + '.' + sc.[TableName] + '.' + sc.[StatisticName] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''statistic'', N''' + REPLACE((sc.[Schema] + '.' + sc.[TableName] + '.' + sc.[StatisticName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #StatsChanges sc WITH (NOLOCK)
                           -- A preview drops nothing, so a statistic the column-change pass would drop is still here; count it once.
                           WHERE @WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM #StatisticsToDropForChanges sd WITH (NOLOCK)
                                                             WHERE sd.[Schema] = sc.[Schema] AND sd.[TableName] = sc.[TableName]
                                                               AND sd.[StatName] = SchemaSmith.fn_StripBracketWrapping(sc.[StatisticName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  -- No-drop protection tier (#270): when protected mode is active the caller forces
  -- @DropStatisticsRemovedFromProduct to 0 so the drop block below never runs. Record the user-created
  -- statistics that WOULD have been dropped by absence (same by-absence set as the drop pass -- absent
  -- from the product, not already handled by the modified or column-change stats passes, per-table
  -- cascade tightening not opting out) to the ChangeAudit seam as 'dropSuppressed' so the run can surface a
  -- manifest. Audit rows only -- no DDL -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture statistics suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Statistic ' + REPLACE(REPLACE(es.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(es.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(es.[StatsName]), '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''statistic'', N''' + REPLACE((es.[Schema] + '.' + es.[TableName] + '.' + QUOTENAME(es.[StatsName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      -- One that a column change has just dropped is not among the existing ones: it goes back further down.
      FROM (SELECT e.[Schema], e.[TableName], e.[StatsName]
              FROM #ExistingStats e WITH (NOLOCK)
             WHERE NOT EXISTS (SELECT * FROM #Statistics s WITH (NOLOCK)
                                WHERE e.[Schema] = s.[Schema]
                                  AND e.[TableName] = s.[TableName]
                                  AND e.[StatsName] = SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]))
               AND NOT EXISTS (SELECT * FROM #StatisticsToDropForChanges sd WITH (NOLOCK)
                                WHERE e.[Schema] = sd.[Schema]
                                  AND e.[TableName] = sd.[TableName]
                                  AND e.[StatsName] = sd.[StatName])
             UNION
            SELECT k.[Schema], k.[TableName], k.[ObjectName] FROM #KeptUndeclared k WHERE k.[ObjectClass] = 'statistics') es
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = es.[Schema] AND t.[Name] = es.[TableName]
      WHERE t.NewTable = 0
        AND ISNULL(t.[DropStatisticsRemovedFromProduct], 1) = 1
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  -- Drop user-created statistics removed from the product (by-absence), gated by the cascade flag
  -- and per-table tightening. Excludes stats already dropped by the modified pass (#StatsChanges,
  -- still in the product by name) and the column-change pass (#StatisticsToDropForChanges) to avoid
  -- a double DROP STATISTICS. Auto-created stats are already excluded from #ExistingStats.
  RAISERROR('Drop Statistics No Longer Part of The Product Definition', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping statistics ' + REPLACE(REPLACE(es.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(es.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(es.[StatsName]), '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP STATISTICS ' + es.[Schema] + '.' + es.[TableName] + '.' + QUOTENAME(es.[StatsName]) + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''statistic'', N''' + REPLACE((es.[Schema] + '.' + es.[TableName] + '.' + QUOTENAME(es.[StatsName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #ExistingStats es WITH (NOLOCK)
                           JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = es.[Schema] AND t.[Name] = es.[TableName]
                           WHERE t.NewTable = 0
                             AND @DropStatisticsRemovedFromProduct = 1
                             AND ISNULL(t.[DropStatisticsRemovedFromProduct], 1) = 1
                             AND NOT EXISTS (SELECT * FROM #Statistics s WITH (NOLOCK)
                                               WHERE es.[Schema] = s.[Schema]
                                                 AND es.[TableName] = s.[TableName]
                                                 AND es.[StatsName] = SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]))
                             AND NOT EXISTS (SELECT * FROM #StatisticsToDropForChanges sd WITH (NOLOCK)
                                               WHERE es.[Schema] = sd.[Schema]
                                                 AND es.[TableName] = sd.[TableName]
                                                 AND es.[StatsName] = sd.[StatName])
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  RAISERROR('Collect Existing Check Constraints', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ExistingCheckConstraints') IS NOT NULL DROP TABLE #ExistingCheckConstraints
  SELECT t.[Schema], [TableName] = t.[Name], [CheckName] = ck.[name] COLLATE DATABASE_DEFAULT, 
         [CheckColumn] = CASE WHEN ck.parent_column_id <> 0 THEN COL_NAME(ck.parent_object_id, ck.parent_column_id) ELSE NULL END,
         [CheckDefinition] = SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]),
         [LiveDefinition] = ck.[definition] COLLATE DATABASE_DEFAULT,
         [NotForReplication] = ck.is_not_for_replication
    INTO #ExistingCheckConstraints
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.check_constraints ck ON ck.[parent_object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
  
  -- A check whose definition changed is replaced by MissingIndexesAndConstraintsQuench, its drop and add in one
  -- transaction, so rows the new definition refuses leave the old one in force. A check on a column whose definition
  -- changes is dropped by this procedure, because ALTER COLUMN needs it gone (above, or with the column's alter below).

  -- A check on a column that differs from the column's declared check, while another check there matches it, is not
  -- the column's check changed: it is left over (a named check that left the package) and only dropped.
  RAISERROR('Drop Leftover Column Check Constraints', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#LeftoverColumnChecks') IS NOT NULL DROP TABLE #LeftoverColumnChecks
  SELECT DISTINCT ec.[Schema], ec.[TableName], ec.[CheckName]
    INTO #LeftoverColumnChecks
    FROM #ExistingCheckConstraints ec WITH (NOLOCK)
    JOIN #Columns c WITH (NOLOCK) ON ec.[Schema] = c.[Schema]
                                 AND ec.[TableName] = c.[TableName]
                                 AND ec.[CheckColumn] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
    WHERE ISNULL(c.[CheckExpression], '') <> ''
      AND ec.[CheckDefinition] <> SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
      AND SchemaSmith.fn_ExpressionMapUnchanged(ec.[Schema], ec.[TableName], 'CHECK', ec.[CheckName],
            'expression', c.[CheckExpression], ec.[LiveDefinition]) = 0
      AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                       WHERE ec.[Schema] = cc.[Schema] AND ec.[TableName] = cc.[TableName]
                         AND ec.[CheckName] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))
      AND EXISTS (SELECT * FROM #ExistingCheckConstraints ec2 WITH (NOLOCK)
                   WHERE ec2.[Schema] = ec.[Schema] AND ec2.[TableName] = ec.[TableName]
                     AND ec2.[CheckColumn] = ec.[CheckColumn] AND ec2.[CheckName] <> ec.[CheckName]
                     AND (ec2.[CheckDefinition] = SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
                          OR SchemaSmith.fn_ExpressionMapUnchanged(ec2.[Schema], ec2.[TableName], 'CHECK', ec2.[CheckName],
                               'expression', c.[CheckExpression], ec2.[LiveDefinition]) = 1))
      AND NOT EXISTS (SELECT * FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                       WHERE fc.[Schema] = ec.[Schema] AND fc.[TableName] = ec.[TableName] AND fc.[CheckName] = ec.[CheckName])
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping check constraint ' + REPLACE(REPLACE(lc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(lc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(lc.[CheckName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + lc.[Schema] + '.' + lc.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(lc.[CheckName]) + '; ' +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((lc.[Schema] + '.' + lc.[TableName] + '.' + lc.[CheckName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #LeftoverColumnChecks lc WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  -- WhatIf twin of the embedded audit above; same source.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'constraint', lc.[Schema] + '.' + lc.[TableName] + '.' + lc.[CheckName], 'wouldDrop'
        FROM #LeftoverColumnChecks lc WITH (NOLOCK)

  -- No-drop protection tier (#270): when protected mode is active the caller forces
  -- @DropCheckConstraintsRemovedFromProduct to 0 so the drop block below never runs. Record the
  -- table-level check constraints that WOULD have been dropped by absence (same by-absence set as the
  -- drop pass -- table-level only, absent from the product, per-table cascade tightening not opting out)
  -- to the ChangeAudit seam as 'dropSuppressed' so the run can surface a manifest. Audit rows only -- no DDL
  -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture check constraints suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Check constraint ' + REPLACE(REPLACE(ec.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ec.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ec.[CheckName], '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((ec.[Schema] + '.' + ec.[TableName] + '.' + ec.[CheckName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM #ExistingCheckConstraints ec WITH (NOLOCK)
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = ec.[Schema] AND t.[Name] = ec.[TableName]
      WHERE t.NewTable = 0
        AND ISNULL(t.[DropCheckConstraintsRemovedFromProduct], 1) = 1
        AND (EXISTS (SELECT 1 FROM #KeptUndeclared k
                      WHERE k.[ObjectClass] = 'check' AND k.[Schema] = ec.[Schema] AND k.[TableName] = ec.[TableName] AND k.[ObjectName] = ec.[CheckName])
             OR ((ec.[CheckColumn] IS NULL
                  OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                               WHERE c.[Schema] = ec.[Schema]
                                 AND c.[TableName] = ec.[TableName]
                                 AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = ec.[CheckColumn]
                                 AND ISNULL(c.[CheckExpression], '') = ''))
                 AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                                   WHERE ec.[Schema] = cc.[Schema]
                                     AND ec.[TableName] = cc.[TableName]
                                     AND ec.[CheckName] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))))
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  -- Drop named check constraints removed from the product (by-absence). Covers table-level checks
  -- (CheckColumn IS NULL) AND single-column named checks SQL Server stored as column-associated
  -- (CheckColumn set) whose column still exists but no longer carries a CheckExpression -- a genuine
  -- removal, not a modification (a changed non-empty expression stays on the column modify pass above).
  -- Gated by the cascade flag + the per-table tightening (a table may set
  -- DropCheckConstraintsRemovedFromProduct:false to protect its own).
  RAISERROR('Drop Check Constraints No Longer Part of The Product Definition', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping check constraint ' + REPLACE(REPLACE(ec.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ec.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ec.[CheckName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'IF OBJECT_ID(N''' + REPLACE((ec.[Schema] + '.' + QUOTENAME(ec.[CheckName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + ec.[Schema] + '.' + ec.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(ec.[CheckName]) + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((ec.[Schema] + '.' + ec.[TableName] + '.' + ec.[CheckName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #ExistingCheckConstraints ec WITH (NOLOCK)
                           JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = ec.[Schema] AND t.[Name] = ec.[TableName]
                           WHERE (ec.[CheckColumn] IS NULL
                                  OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                               WHERE c.[Schema] = ec.[Schema]
                                                 AND c.[TableName] = ec.[TableName]
                                                 AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = ec.[CheckColumn]
                                                 AND ISNULL(c.[CheckExpression], '') = ''))
                             AND t.NewTable = 0
                             AND @DropCheckConstraintsRemovedFromProduct = 1
                             AND ISNULL(t.[DropCheckConstraintsRemovedFromProduct], 1) = 1
                             AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                                               WHERE ec.[Schema] = cc.[Schema]
                                                 AND ec.[TableName] = cc.[TableName]
                                                 AND ec.[CheckName] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))
                             -- WhatIf drops nothing, so a check the column pass would drop is still in the catalog here; preview it once.
                             AND NOT (@WhatIf = 1 AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                                                               WHERE fc.[Schema] = ec.[Schema] AND fc.[TableName] = ec.[TableName] AND fc.[CheckName] = ec.[CheckName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'constraint'/'dropped' (check) audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'constraint', ec.[Schema] + '.' + ec.[TableName] + '.' + ec.[CheckName], 'wouldDrop'
        FROM #ExistingCheckConstraints ec WITH (NOLOCK)
        JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = ec.[Schema] AND t.[Name] = ec.[TableName]
        WHERE (ec.[CheckColumn] IS NULL
               OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                            WHERE c.[Schema] = ec.[Schema]
                              AND c.[TableName] = ec.[TableName]
                              AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = ec.[CheckColumn]
                              AND ISNULL(c.[CheckExpression], '') = ''))
          AND t.NewTable = 0
          AND @DropCheckConstraintsRemovedFromProduct = 1
          AND ISNULL(t.[DropCheckConstraintsRemovedFromProduct], 1) = 1
          AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                            WHERE ec.[Schema] = cc.[Schema]
                              AND ec.[TableName] = cc.[TableName]
                              AND ec.[CheckName] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))
          AND NOT EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                            WHERE fc.[Schema] = ec.[Schema] AND fc.[TableName] = ec.[TableName] AND fc.[CheckName] = ec.[CheckName])

  RAISERROR('Alter Modified Columns', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ColumnAlters') IS NOT NULL DROP TABLE #ColumnAlters
  SELECT cc.[Schema], cc.[TableName], cc.[ColumnName], [Script] = CAST('RAISERROR(''  Altering Column ' + REPLACE(REPLACE(cc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[ColumnName], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE((CASE WHEN co.[Form] = 'online' THEN ' (online)' WHEN co.[Form] = 'unavailable' THEN ' (offline: ' + co.[Reason] + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  -- The options SQL Server wants off first, the definition when it changed, then the options to put on or
                                  -- back (#510): each its own ALTER COLUMN.
                                  [OptionsBefore] +
                                  CASE WHEN [DefinitionChanged] = 1
                                       THEN 'ALTER TABLE ' + cc.[Schema] + '.' + cc.[TableName] + ' ALTER COLUMN ' + cc.[ColumnName] + ' ' + ISNULL(STUFF([ColumnScript], LEN([ColumnScript]) - CASE WHEN [ColumnScript] LIKE '% NOT NULL' THEN 8 ELSE 4 END, 0, [MaskClause]), [ColumnScript]) +
                                            CASE WHEN co.[Form] = 'online' THEN ' WITH (ONLINE = ON)' ELSE '' END + ';' + CHAR(13) + CHAR(10)
                                       ELSE '' END +
                                  [OptionsAfter] +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''column'', N''' + REPLACE((cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'', ' +
                                  CASE WHEN co.[Form] IS NULL THEN 'NULL' ELSE '''' + co.[Form] + '''' END + ');' AS NVARCHAR(MAX))
    INTO #ColumnAlters
                           FROM #ColumnChanges cc WITH (NOLOCK)
                           LEFT JOIN #ColumnOnline co WITH (NOLOCK) ON co.[Schema] = cc.[Schema] AND co.[TableName] = cc.[TableName] AND co.[ColumnName] = cc.[ColumnName]
                           WHERE [MustDropAndRecreate] = 0
                             AND [MustSwapColumn] = 0
                             AND [DropOnly] = 0
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + ca.[Script]
                           FROM #ColumnAlters ca WITH (NOLOCK)
                           WHERE NOT EXISTS (SELECT 1 FROM #CheckAlterTables t WITH (NOLOCK) WHERE t.[Schema] = ca.[Schema] AND t.[TableName] = ca.[TableName])
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- A table whose checks were left for this step: the checks are dropped, its columns altered and the declared checks
  -- added back in one transaction, so stored rows the new form refuses leave the old column and checks in force.
  IF EXISTS (SELECT 1 FROM #CheckAlterTables WITH (NOLOCK))
  BEGIN
  RAISERROR('Alter Columns With The Check Constraints On Them', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering the columns of ' + REPLACE(REPLACE(t.[Schema] + '.' + t.[TableName], '''', ''''''), '%', '%%') + ' with their check constraints in one transaction'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'SET XACT_ABORT ON;' + CHAR(13) + CHAR(10) + 'BEGIN TRANSACTION;' +
                                  ISNULL((SELECT CHAR(13) + CHAR(10) + 'IF OBJECT_ID(N''' + REPLACE((fc.[Schema] + '.' + QUOTENAME(fc.[CheckName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''') IS NOT NULL BEGIN ALTER TABLE ' + fc.[Schema] + '.' + fc.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(fc.[CheckName]) + '; ' +
                                                 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((fc.[Schema] + '.' + fc.[TableName] + '.' + fc.[CheckName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped''); END'
                                            FROM (SELECT DISTINCT [Schema], [TableName], [CheckName] FROM #ChecksToDropForChanges WITH (NOLOCK) WHERE [InUnit] = 1) fc
                                           WHERE fc.[Schema] = t.[Schema] AND fc.[TableName] = t.[TableName]
                                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                  ISNULL((SELECT CHAR(13) + CHAR(10) + ca.[Script]
                                            FROM #ColumnAlters ca WITH (NOLOCK)
                                           WHERE ca.[Schema] = t.[Schema] AND ca.[TableName] = t.[TableName]
                                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                  -- The named checks the package declares, as the indexes step creates them.
                                  ISNULL((SELECT CHAR(13) + CHAR(10) + 'ALTER TABLE ' + ck.[Schema] + '.' + ck.[TableName] + CASE WHEN ISNULL(ck.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName])) +
                                                 ' CHECK ' + CASE WHEN ISNULL(ck.[NotForReplication], 0) = 1 THEN 'NOT FOR REPLICATION ' ELSE '' END + '(' + ck.[Expression] + ');' + CHAR(13) + CHAR(10) +
                                                 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', N''' + REPLACE((ck.[Schema] + '.' + ck.[TableName] + '.' + ck.[ConstraintName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' +
                                                 CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = ck.[Schema] AND ot.[Name] = ck.[TableName] AND ot.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');'
                                            FROM #CheckConstraints ck WITH (NOLOCK)
                                           WHERE ck.[Schema] = t.[Schema] AND ck.[TableName] = t.[TableName]
                                             AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                                                          WHERE fc.[InUnit] = 1 AND fc.[Schema] = ck.[Schema] AND fc.[TableName] = ck.[TableName]
                                                            AND fc.[CheckName] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]))
                                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                  -- The check each column declares, where a check written on that column was dropped.
                                  ISNULL((SELECT CHAR(13) + CHAR(10) + 'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ADD CHECK (' + c.[CheckExpression] + ');' + CHAR(13) + CHAR(10) +
                                                 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', N''' + REPLACE((c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (check)') COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' +
                                                 CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = c.[Schema] AND ot.[Name] = c.[TableName] AND ot.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');'
                                            FROM #Columns c WITH (NOLOCK)
                                           WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[TableName] AND RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
                                             AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                                                          WHERE fc.[InUnit] = 1 AND fc.[Schema] = c.[Schema] AND fc.[TableName] = c.[TableName]
                                                            AND fc.[CheckColumn] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                                                            AND NOT EXISTS (SELECT 1 FROM #CheckConstraints ck WITH (NOLOCK)
                                                                             WHERE ck.[Schema] = fc.[Schema] AND ck.[TableName] = fc.[TableName]
                                                                               AND SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]) = fc.[CheckName] COLLATE DATABASE_DEFAULT))
                                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                  CHAR(13) + CHAR(10) + 'COMMIT TRANSACTION;' AS NVARCHAR(MAX))
                           FROM #CheckAlterTables t WITH (NOLOCK)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  -- WhatIf twin of a column's check added back above. A named check's is written by the indexes step, which reads this
  -- step's 'wouldDrop' as missing.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'constraint', c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (check)', 'wouldCreate',
             CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = c.[Schema] AND ot.[Name] = c.[TableName] AND ot.[Mode] <> 'OFF') THEN 'notCovered' END
        FROM #Columns c WITH (NOLOCK)
        JOIN #CheckAlterTables t WITH (NOLOCK) ON t.[Schema] = c.[Schema] AND t.[TableName] = c.[TableName]
       WHERE RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
         AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                      WHERE fc.[InUnit] = 1 AND fc.[Schema] = c.[Schema] AND fc.[TableName] = c.[TableName]
                        AND fc.[CheckColumn] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                        AND NOT EXISTS (SELECT 1 FROM #CheckConstraints ck WITH (NOLOCK)
                                         WHERE ck.[Schema] = fc.[Schema] AND ck.[TableName] = fc.[TableName]
                                           AND SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]) = fc.[CheckName] COLLATE DATABASE_DEFAULT))
  END

  -- #363: WhatIf twin of the embedded 'column'/'modified' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'column', cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ColumnName], 'wouldModify', co.[Form]
        FROM #ColumnChanges cc WITH (NOLOCK)
        LEFT JOIN #ColumnOnline co WITH (NOLOCK) ON co.[Schema] = cc.[Schema] AND co.[TableName] = cc.[TableName] AND co.[ColumnName] = cc.[ColumnName]
        WHERE [MustDropAndRecreate] = 0
          AND [MustSwapColumn] = 0
          AND [DropOnly] = 0

  -- Now that the columns a new expression may read are as declared, and before the scripts and objects that read the new one.
  IF @WhatIf = 0 AND @v_PolicyUnit = 0 EXEC SchemaSmith.ReplaceColumnsMadeComputed @Final = 0

  EXEC SchemaSmith.MirrorSuspendedHistory @WhatIf

  EXEC SchemaSmith.PutBackAfterColumnChanges @WhatIf = @WhatIf, @OneTransaction = @v_ColumnUnit

  IF EXISTS (SELECT 1 FROM #SbPolicies) AND @WhatIf = 0
  BEGIN
    RAISERROR('Create Again The Security Policies Dropped For The Column Pass', 10, 100) WITH NOWAIT
    SELECT @v_SQL = (SELECT [CreateSql] + CHAR(13) + CHAR(10) FROM #SbPolicies ORDER BY [PolicyName]
                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)
    INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
      SELECT @@SPID, 'securityPolicy', PARSENAME([PolicyName], 2) + '.' + PARSENAME([PolicyName], 1), 'created'
        FROM #SbPolicies
    IF @v_PolicyUnit = 0
    BEGIN
      DELETE s FROM SchemaSmith.SetAsideSecurityPolicies s JOIN #SbPolicies p ON p.[PolicyName] = s.[PolicyName] COLLATE DATABASE_DEFAULT
      EXEC sp_releaseapplock @Resource = N'SchemaSmith_SecurityPolicyOff', @LockOwner = 'Session'
    END
    DELETE #SbPolicies
  END
  IF @v_PolicyUnit = 1 AND @WhatIf = 0
  BEGIN
    COMMIT TRANSACTION
    SET XACT_ABORT OFF
    SET @v_PolicyUnit = 0
    EXEC SchemaSmith.ReplaceColumnsMadeComputed @Final = 0
  END

  IF @v_ColumnPass = 1
  BEGIN
    DELETE #ColumnChanges
    INSERT #ColumnChanges SELECT * FROM #ColumnChangesLater
    DELETE #ColumnChangesLater
    DELETE #IndexesToDrop
    INSERT #IndexesToDrop SELECT * FROM #IndexesToDropLater
    DELETE #SbPolicies
    INSERT #SbPolicies SELECT * FROM #SbPoliciesLater
  END
  SET @v_ColumnPass = @v_ColumnPass + 1
  END

  RAISERROR('Identify Existing Clustered Index Conflicts', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#MissingClusteredIndexTables') IS NOT NULL DROP TABLE #MissingClusteredIndexTables
  SELECT DISTINCT i.[Schema], i.[TableName]
    INTO #MissingClusteredIndexTables
    FROM #Indexes i WITH (NOLOCK)
    WHERE i.[Clustered] = 1
      AND NOT EXISTS (SELECT * 
                        FROM sys.indexes si
                        WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) 
                          AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
  
  -- A conflicting clustered primary key or unique constraint that other tables' foreign keys reference comes off with
  -- them, and each is put back on the declared key. One the package does not declare can only be put back when the table
  -- will have a primary key or unique constraint over exactly the columns it references; when it will not, the drop
  -- failed with the raw 3727, so the deploy stops by name here, before anything is dropped.
  RAISERROR('Check Foreign Keys On A Conflicting Clustered Key', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#ConflictInboundKeys') IS NOT NULL DROP TABLE #ConflictInboundKeys
  SELECT [ParentSchemaBr] = mct.[Schema], [ParentTableBr] = mct.[TableName],
         [ChildSchema] = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
         [ChildTable] = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
         [KeyName] = fk.[name] COLLATE DATABASE_DEFAULT,
         -- The referenced columns as a sorted set, to compare with a declared key's.
         [ReferencedSet] = CAST((SELECT ',' + COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id)
                                   FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                  ORDER BY COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)') AS NVARCHAR(MAX)) COLLATE DATABASE_DEFAULT,
         [Declared] = CAST(0 AS BIT)
    INTO #ConflictInboundKeys
    FROM #MissingClusteredIndexTables mct WITH (NOLOCK)
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(mct.[Schema] + '.' + mct.[TableName]) AND si.[type] IN (1, 5)
                       AND (si.is_primary_key = 1 OR si.is_unique_constraint = 1)
    JOIN sys.foreign_keys fk ON fk.referenced_object_id = si.[object_id] AND fk.key_index_id = si.index_id

  IF EXISTS (SELECT 1 FROM #ConflictInboundKeys)
  BEGIN
    UPDATE k SET [Declared] = 1
      FROM #ConflictInboundKeys k
     WHERE EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                    WHERE SchemaSmith.fn_StripBracketWrapping(f.[Schema]) = k.[ChildSchema]
                      AND SchemaSmith.fn_StripBracketWrapping(f.[TableName]) = k.[ChildTable]
                      AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = k.[KeyName])

    DECLARE @v_ConflictUnrestorable NVARCHAR(MAX) =
      STUFF((SELECT ', ' + QUOTENAME(k.[ChildSchema]) + '.' + QUOTENAME(k.[ChildTable]) + '.' + QUOTENAME(k.[KeyName])
               FROM #ConflictInboundKeys k
              WHERE k.[Declared] = 0
                AND NOT EXISTS (SELECT 1 FROM #Indexes i WITH (NOLOCK)
                                 WHERE i.[Schema] = k.[ParentSchemaBr] AND i.[TableName] = k.[ParentTableBr]
                                   AND (ISNULL(i.[PrimaryKey], 0) = 1 OR ISNULL(i.[UniqueConstraint], 0) = 1 OR ISNULL(i.[Unique], 0) = 1)
                                   AND RTRIM(ISNULL(i.[FilterExpression], '')) = ''
                                   AND (SELECT ',' + SchemaSmith.fn_StripBracketWrapping(LTRIM(RTRIM(CASE WHEN RTRIM(l.[value]) LIKE '% DESC' THEN LEFT(RTRIM(l.[value]), LEN(RTRIM(l.[value])) - 5) WHEN RTRIM(l.[value]) LIKE '% ASC' THEN LEFT(RTRIM(l.[value]), LEN(RTRIM(l.[value])) - 4) ELSE l.[value] END)))
                                          FROM SchemaSmith.fn_SplitList(i.[IndexColumns], ',') l
                                         ORDER BY SchemaSmith.fn_StripBracketWrapping(LTRIM(RTRIM(CASE WHEN RTRIM(l.[value]) LIKE '% DESC' THEN LEFT(RTRIM(l.[value]), LEN(RTRIM(l.[value])) - 5) WHEN RTRIM(l.[value]) LIKE '% ASC' THEN LEFT(RTRIM(l.[value]), LEN(RTRIM(l.[value])) - 4) ELSE l.[value] END)))
                                         FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)') = k.[ReferencedSet])
              ORDER BY k.[ChildSchema], k.[ChildTable], k.[KeyName]
              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_ConflictUnrestorable IS NOT NULL
      RAISERROR('The declared clustered key replaces one that foreign key(s) %s reference, and the package declares no primary key or unique constraint those keys could reference afterwards. Declare the keys, or a key over the columns they reference, or change the table with Before/After migration scripts.', 16, 1, @v_ConflictUnrestorable)

  END

  RAISERROR('Drop Conflicting Clustered Index', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping ' + REPLACE(REPLACE(CASE WHEN si.is_primary_key = 1 OR si.is_unique_constraint = 1 THEN 'constraint' ELSE 'index' END, '''', ''''''), '%', '%%') + ' ' + REPLACE(REPLACE(mct.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(mct.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(si.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN si.is_primary_key = 1 OR si.is_unique_constraint = 1
                                       THEN 'IF OBJECT_ID(N''' + REPLACE(mct.[Schema] + '.' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT), '''', '''''') + ''') IS NOT NULL ALTER TABLE ' + mct.[Schema] + '.' + mct.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT) + ';'
                                       ELSE 'IF INDEXPROPERTY(OBJECT_ID(N''' + REPLACE((mct.[Schema] + '.' + mct.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + '''), N''' + REPLACE(si.[Name], '''', '''''') + ''', ''IndexID'') IS NOT NULL DROP INDEX ' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT) + ' ON ' + mct.[Schema] + '.' + mct.[TableName] + ';'
                                       END + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''' + REPLACE(CASE WHEN si.is_primary_key = 1 OR si.is_unique_constraint = 1 THEN 'constraint' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((mct.[Schema] + '.' + mct.[TableName] + '.' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT)) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #MissingClusteredIndexTables mct WITH (NOLOCK)
                           JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(mct.[Schema] + '.' + mct.[TableName])
                                                            AND si.[type] IN (1, 5)
                           -- A changed key the indexes step replaces gives up the slot inside its own transaction, before
                           -- the new clustered index is created there; dropped here, a refused replace left the table without it.
                           WHERE NOT EXISTS (SELECT 1 FROM #DeferredIndexSwaps ds WITH (NOLOCK)
                                              WHERE ds.[Schema] = SchemaSmith.fn_StripBracketWrapping(mct.[Schema]) AND ds.[TableName] = SchemaSmith.fn_StripBracketWrapping(mct.[TableName])
                                                AND ds.[IndexName] = si.[name] COLLATE DATABASE_DEFAULT)
                           -- A preview drops nothing, so a clustered index an earlier pass would drop is still here; count it once.
                             AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                             WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'constraint')
                                                               AND a.ObjectName = mct.[Schema] + '.' + mct.[TableName] + '.' + QUOTENAME(si.[Name] COLLATE DATABASE_DEFAULT)))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  -- No-drop protection tier (#270): a full-text index the package no longer declares is kept, and recorded as
  -- 'dropSuppressed' for the manifest. Taking it off the existing set keeps the pass below from comparing it with a
  -- declaration that is not there; a declared one that changed is still rebuilt. One an earlier pass had to drop is
  -- not listed as kept. Audit rows only -- no DDL -- so this runs regardless of @WhatIf.
  IF @CaptureWouldDrop = 1
  BEGIN
    RAISERROR('Capture full-text indexes suppressed by PreventDrop (would drop by absence)', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
      'RAISERROR(''  Full-text index on ' + REPLACE(REPLACE(ei.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ei.[TableName], '''', ''''''), '%', '%%') + ' removed from product but PreventDrop is active -- skipping drop (protected)'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
      'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''fullTextIndex'', N''' + REPLACE((ei.[Schema] + '.' + ei.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropSuppressed'');' AS NVARCHAR(MAX))
      FROM #ExistingFullTextIndexes ei WITH (NOLOCK)
      JOIN sys.fulltext_indexes ft ON ft.[object_id] = OBJECT_ID(ei.[Schema] + '.' + ei.[TableName])
      WHERE NOT EXISTS (SELECT 1 FROM #FullTextIndexes fi WITH (NOLOCK) WHERE fi.[Schema] = ei.[Schema] AND fi.[TableName] = ei.[TableName])
        AND NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                         WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'fullTextIndex'
                           AND a.ObjectName = ei.[Schema] + '.' + ei.[TableName])
      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
    DELETE ei FROM #ExistingFullTextIndexes ei
      WHERE NOT EXISTS (SELECT 1 FROM #FullTextIndexes fi WITH (NOLOCK) WHERE fi.[Schema] = ei.[Schema] AND fi.[TableName] = ei.[TableName])
  END

  -- A full-text index's columns are a set: the order they are declared in is not a change.
  RAISERROR('Drop Modified or Removed FullText Indexes', 10, 100) WITH NOWAIT
  IF @v_HasFullTextIndexes = 1
  BEGIN
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping fulltext index on ' + REPLACE(REPLACE(ei.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(ei.[TableName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'DROP FULLTEXT INDEX ON ' + ei.[Schema] + '.' + ei.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''fullTextIndex'', N''' + REPLACE((ei.[Schema] + '.' + ei.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' AS NVARCHAR(MAX))
                           FROM #ExistingFullTextIndexes ei WITH (NOLOCK)
                           LEFT JOIN #FullTextIndexes fi WITH (NOLOCK) ON fi.[Schema] = ei.[Schema]
                                                                      AND fi.[TableName] = ei.[TableName]
                           JOIN sys.fulltext_indexes ft ON ft.[object_id] = OBJECT_ID(ei.[Schema] + '.' + ei.[TableName])
                           WHERE ((EXISTS (SELECT LTRIM(RTRIM([value])) COLLATE DATABASE_DEFAULT FROM SchemaSmith.fn_SplitList(ISNULL(fi.[Columns], ''), ',') EXCEPT SELECT LTRIM(RTRIM([value])) COLLATE DATABASE_DEFAULT FROM SchemaSmith.fn_SplitList(ISNULL(ei.[Columns], ''), ',')) OR EXISTS (SELECT LTRIM(RTRIM([value])) COLLATE DATABASE_DEFAULT FROM SchemaSmith.fn_SplitList(ISNULL(ei.[Columns], ''), ',') EXCEPT SELECT LTRIM(RTRIM([value])) COLLATE DATABASE_DEFAULT FROM SchemaSmith.fn_SplitList(ISNULL(fi.[Columns], ''), ',')))
                              OR SchemaSmith.fn_StripBracketWrapping(fi.[FullTextCatalog]) <> SchemaSmith.fn_StripBracketWrapping(ei.[FullTextCatalog])
                              OR SchemaSmith.fn_StripBracketWrapping(fi.[KeyIndex]) <> SchemaSmith.fn_StripBracketWrapping(ei.[KeyIndex])
                              OR fi.[ChangeTracking] <> ei.[ChangeTracking]
                              OR RTRIM(ISNULL(fi.[StopList], '')) <> RTRIM(ISNULL(ei.[StopList], ''))
                              OR fi.[TableName] IS NULL)
                             -- A preview drops nothing, so one an earlier pass would drop is still here; count it once.
                             AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                              WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'fullTextIndex'
                                                                AND a.ObjectName = ei.[Schema] + '.' + ei.[TableName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  END
  
  SET NOCOUNT OFF
END TRY
BEGIN CATCH
  -- A unit opened under XACT_ABORT may leave its transaction doomed; nothing below can run until it is rolled back.
  -- A transaction the caller opened, as a drift check does, is the caller's to end while it can still be used.
  IF XACT_STATE() = -1 OR @@TRANCOUNT > @v_CallerTransactions ROLLBACK TRANSACTION;
  -- Versioning suspended for a key's replace goes back on, so a refusal does not leave the table keeping no history. Only on
  -- this run's tables: another schema's run in this database may be between its own suspend and its key's drop.
  IF @WhatIf = 0 AND OBJECT_ID('tempdb..#Tables') IS NOT NULL
  BEGIN
    DECLARE @v_ResumeVersioning NVARCHAR(MAX) =
      (SELECT 'BEGIN TRY ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(o.[schema_id])) + '.' + QUOTENAME(o.[name]) +
              ' SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ' + CAST(ep.[value] AS NVARCHAR(600)) + ', DATA_CONSISTENCY_CHECK = ON)); ' +
              'EXEC sys.sp_dropextendedproperty N''SchemaSmith_SuspendedHistory'', N''SCHEMA'', N''' + REPLACE(SCHEMA_NAME(o.[schema_id]), '''', '''''') +
              ''', N''TABLE'', N''' + REPLACE(o.[name], '''', '''''') + '''; END TRY BEGIN CATCH SET @m = ERROR_MESSAGE(); ' +
              'RAISERROR(''  WARNING: Could not resume system versioning on %s: %s'', 10, 100, N''' +
              REPLACE(QUOTENAME(SCHEMA_NAME(o.[schema_id])) + '.' + QUOTENAME(o.[name]), '''', '''''') + ''', @m) WITH NOWAIT; END CATCH' + CHAR(13) + CHAR(10)
         FROM sys.objects o
         JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.[object_id] AND ep.minor_id = 0 AND ep.[name] = N'SchemaSmith_SuspendedHistory'
        WHERE o.[type] = 'U' AND OBJECTPROPERTY(o.[object_id], 'TableTemporalType') = 0
          AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE OBJECT_ID(t.[Schema] + '.' + t.[Name]) = o.[object_id])
        ORDER BY o.[object_id]
        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    BEGIN TRY
      IF @v_ResumeVersioning IS NOT NULL EXEC(N'DECLARE @m NVARCHAR(2048);' + @v_ResumeVersioning)
    END TRY
    BEGIN CATCH
    END CATCH
  END
  DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'table changes');
  -- A policy dropped for the column pass may be one the package does not carry, so a failure before it was created
  -- again must not lose it. Best effort: the original error is the one reported.
  IF OBJECT_ID('tempdb..#SbPolicies') IS NOT NULL AND @WhatIf = 0
  BEGIN
    DECLARE @v_PolicyRestore NVARCHAR(MAX) =
      (SELECT 'IF OBJECT_ID(N''' + REPLACE([PolicyName], '''', '''''') + ''') IS NULL ' + [CreateSql] + CHAR(13) + CHAR(10)
         FROM #SbPolicies ORDER BY [PolicyName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    BEGIN TRY
      IF @v_PolicyRestore IS NOT NULL EXEC(@v_PolicyRestore)
      DELETE s FROM SchemaSmith.SetAsideSecurityPolicies s JOIN #SbPolicies p ON p.[PolicyName] = s.[PolicyName] COLLATE DATABASE_DEFAULT
    END TRY
    BEGIN CATCH
      DECLARE @v_PolicyNames NVARCHAR(2000) = LEFT(STUFF((SELECT ', ' + [PolicyName] FROM #SbPolicies ORDER BY [PolicyName]
                                                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 2000)
      RAISERROR('Could not create again the security policies dropped for the column pass: %s', 10, 100, @v_PolicyNames) WITH NOWAIT
    END CATCH
    IF APPLOCK_MODE('public', N'SchemaSmith_SecurityPolicyOff', 'Session') <> 'NoLock'
      EXEC sp_releaseapplock @Resource = N'SchemaSmith_SecurityPolicyOff', @LockOwner = 'Session'
  END
  RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH