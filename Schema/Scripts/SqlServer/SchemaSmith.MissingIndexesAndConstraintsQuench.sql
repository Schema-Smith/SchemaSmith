-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.MissingIndexesAndConstraintsQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.MissingIndexesAndConstraintsQuench
GO
CREATE PROCEDURE SchemaSmith.MissingIndexesAndConstraintsQuench
    @ProductName NVARCHAR(200),
    @WhatIf BIT = 0,
    @OnlineApply VARCHAR(7) = 'OFF',
    @OnlineApplyMaxDuration INT = NULL
AS
DECLARE @v_CallerTransactions INT = @@TRANCOUNT
BEGIN TRY
  DECLARE @v_SQL NVARCHAR(MAX) = ''
  SET NOCOUNT ON

  -- OnlineApply: how each index this pass creates is built (ModifiedTableQuench has already refused a REQUIRE it cannot
  -- meet). OFF for a table this deploy created: it is empty.
  IF OBJECT_ID('tempdb..#OnlineTables') IS NOT NULL DROP TABLE #OnlineTables
  SELECT t.[Schema], t.[Name], [Mode] = CAST(CASE WHEN t.[NewTable] = 1 THEN 'OFF' ELSE COALESCE(t.[OnlineApply], @OnlineApply) END AS VARCHAR(7))
    INTO #OnlineTables
    FROM #Tables t WITH (NOLOCK)
  IF OBJECT_ID('tempdb..#OnlineForms') IS NOT NULL DROP TABLE #OnlineForms
  CREATE TABLE #OnlineForms ([Kind] VARCHAR(16) COLLATE DATABASE_DEFAULT, [Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT,
                             [IndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [Mode] VARCHAR(7) COLLATE DATABASE_DEFAULT,
                             [Form] VARCHAR(12) COLLATE DATABASE_DEFAULT, [Options] NVARCHAR(200) COLLATE DATABASE_DEFAULT, [Reason] NVARCHAR(400) COLLATE DATABASE_DEFAULT)
  IF EXISTS (SELECT 1 FROM #OnlineTables WITH (NOLOCK) WHERE [Mode] <> 'OFF') EXEC SchemaSmith.StageOnlineForms @OnlineApplyMaxDuration = @OnlineApplyMaxDuration

  RAISERROR('Collect index level extended properties', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#IndexProperties') IS NOT NULL DROP TABLE #IndexProperties
  SELECT t.[Schema], t.[Name] AS TableName, objname COLLATE DATABASE_DEFAULT AS IndexName, x.[Name] COLLATE DATABASE_DEFAULT AS PropertyName, CONVERT(NVARCHAR(50), x.[value]) COLLATE DATABASE_DEFAULT AS [value]
  INTO #IndexProperties
  FROM #Tables t WITH (NOLOCK)
           CROSS APPLY fn_listextendedproperty(default, 'Schema', SchemaSmith.fn_StripBracketWrapping(t.[Schema]), 'Table', SchemaSmith.fn_StripBracketWrapping(t.[Name]), 'Index', default) x
  WHERE x.[Name] COLLATE DATABASE_DEFAULT = 'ProductName'

  -- What ModifiedTableQuench could not replace yet, read from the catalog, so a resumed deploy that skips that step does too.
  IF @WhatIf = 0 EXEC SchemaSmith.ReplaceColumnsMadeComputed @Final = 1

  UPDATE #Columns
    SET NewColumn = 0
    WHERE NewColumn = 1
      AND EXISTS (SELECT * 
                    FROM INFORMATION_SCHEMA.COLUMNS c
                    WHERE c.TABLE_SCHEMA = SchemaSmith.fn_StripBracketWrapping(#Columns.[Schema]) 
                      AND c.TABLE_NAME = SchemaSmith.fn_StripBracketWrapping(#Columns.[TableName]) 
                      AND c.COLUMN_NAME = SchemaSmith.fn_StripBracketWrapping(#Columns.[ColumnName]))
      -- Under WhatIf a redefined computed column was not really dropped, but the real run adds it back.
      AND NOT (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                        WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'column'
                                          AND a.ObjectName = #Columns.[Schema] + '.' + #Columns.[TableName] + '.' + #Columns.[ColumnName]))

  RAISERROR('Add New Computed Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding ' + REPLACE(REPLACE(CAST(ColumnCount AS NVARCHAR(100)), '''', ''''''), '%', '%%') + ' new column(s) to ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE((CASE WHEN RTRIM(ISNULL(VariantList, '')) <> '' THEN ' (variant: ' + VariantList + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ADD ' + ScriptColumns + ';' AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        ScriptColumns = STUFF((SELECT ', ' + CAST(c.[ColumnScript] AS NVARCHAR(MAX)) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) <> '' ORDER BY c.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        ColumnCount = (SELECT COUNT(*) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) <> ''),
                                        VariantList = STUFF((SELECT ', ' + CAST(REPLACE(RTRIM(c.[VariantName]), '''', '''''') AS NVARCHAR(MAX))
                                                               FROM #Columns c WITH (NOLOCK)
                                                               WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) <> ''
                                                                 AND RTRIM(ISNULL(c.[VariantName], '')) <> '' FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                                   WHERE EXISTS (SELECT * FROM #Columns c WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) <> '')) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- Object-change audit (#243 E5): one row per computed column added (the ALTER above folds a
  -- table's new computed columns into one statement, so this cannot weave into it).
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
    SELECT @@SPID, 'column', c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName], CASE WHEN @WhatIf = 1 THEN 'wouldCreate' ELSE 'created' END
      FROM #Columns c WITH (NOLOCK)
      WHERE c.NewColumn = 1 AND RTRIM(ISNULL(c.[ComputedExpression], '')) <> ''
        -- A table a preview would create is listed as the table.
        AND OBJECT_ID(c.[Schema] + '.' + c.[TableName]) IS NOT NULL

  -- The computed columns added above are not in the history table yet. ModifiedTableQuench says when there is none.
  IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND minor_id = 0 AND [name] = N'SchemaSmith_SuspendedHistory')
    EXEC SchemaSmith.MirrorSuspendedHistory @WhatIf

  -- Before the indexes, so an index may name a period column: the pair and PERIOD FOR SYSTEM_TIME exist from here on.
  IF EXISTS (SELECT 1 FROM #Tables WITH (NOLOCK) WHERE [IsTemporal] = 1) EXEC SchemaSmith.PeriodColumnQuench @WhatIf
  ELSE RAISERROR('Skipping period columns: no table is declared temporal', 10, 100) WITH NOWAIT

  -- The changed unique indexes and primary keys ModifiedTableQuench left in place (SchemaSmith.PendingIndexSwaps). A
  -- table's are dropped, with the foreign keys on them, and created as declared in one transaction by the pass below, so
  -- stored rows a new one refuses leave the old ones in force. A foreign key whose columns the new key still covers is
  -- put back as it was in that transaction, so a later failure in this step leaves no table without it; ForeignKeyQuench
  -- creates the rest. One transaction per
  -- table, drops first, because the clustered index can move from one to another. A clustered one takes the table's
  -- XML, spatial and JSON (type 9) indexes with it, which the passes after this one create. One a script before this
  -- step dropped is created there as a missing one. The drop holds the table to COMMIT, so a replace is built with the
  -- plain statement under OnlineApply too.
  RAISERROR('Collect Changed Unique Indexes To Replace', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SwapIndexes') IS NOT NULL DROP TABLE #SwapIndexes
  SELECT i.[Schema], i.[TableName], [IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]),
         [IsConstraint] = CAST(CASE WHEN si.is_unique_constraint = 1 OR si.is_primary_key = 1 THEN 1 ELSE 0 END AS BIT),
         [ObjectId] = si.[object_id], [IndexId] = si.index_id, [WasClustered] = CAST(CASE WHEN si.[type] = 1 THEN 1 ELSE 0 END AS BIT),
         [Seq] = ROW_NUMBER() OVER (PARTITION BY i.[Schema], i.[TableName] ORDER BY CASE WHEN i.[Clustered] = 1 THEN 0 ELSE 1 END, i.[IndexName]),
         [Cnt] = COUNT(*) OVER (PARTITION BY i.[Schema], i.[TableName]),
         [NewKeyColumns] = CAST(ISNULL(STUFF((SELECT ',' + c.[Name]
                                                FROM SchemaSmith.fn_SplitList(i.[IndexColumns], ',') s
                                                CROSS APPLY (SELECT [Value] = LTRIM(RTRIM(s.[value]))) v
                                                CROSS APPLY (SELECT [Name] = SchemaSmith.fn_StripBracketWrapping(RTRIM(CASE WHEN v.[Value] LIKE '% DESC' THEN LEFT(v.[Value], LEN(v.[Value]) - 5)
                                                                                                                            WHEN v.[Value] LIKE '% ASC' THEN LEFT(v.[Value], LEN(v.[Value]) - 4)
                                                                                                                            ELSE v.[Value] END))) c
                                               ORDER BY c.[Name] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''), '') AS NVARCHAR(MAX)) COLLATE DATABASE_DEFAULT
    INTO #SwapIndexes
    FROM SchemaSmith.PendingIndexSwaps p
    JOIN #Indexes i WITH (NOLOCK) ON SchemaSmith.fn_StripBracketWrapping(i.[Schema]) = p.[Schema] COLLATE DATABASE_DEFAULT
                                 AND SchemaSmith.fn_StripBracketWrapping(i.[TableName]) = p.[TableName] COLLATE DATABASE_DEFAULT
                                 AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = p.[IndexName] COLLATE DATABASE_DEFAULT
    JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName]) AND si.[name] = p.[IndexName] COLLATE DATABASE_DEFAULT
    WHERE p.[SessionId] = CASE WHEN @WhatIf = 1 THEN @@SPID ELSE 0 END
  -- A replace is not online whatever the build's options: the drop of the old key holds the table to the end of its
  -- transaction. It is built with the plain statement and recorded so, and REQUIRE refuses it (RefuseUnmetOnlineRequire).
  UPDATE ol SET [Form] = 'unavailable', [Options] = '', [Reason] = 'a changed unique key is replaced in one transaction with the drop of the old one, which holds the table'
    FROM #OnlineForms ol
    JOIN #SwapIndexes sw WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = sw.[Schema] AND ol.[TableName] = sw.[TableName] AND ol.[IndexName] = sw.[IndexName]
   WHERE ol.[Mode] <> 'OFF'
  -- WhatIf twin of the drops the replace makes; the create pass and its twin below then preview the re-creation, and
  -- ForeignKeyQuench the keys.
  IF @WhatIf = 1
  BEGIN
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]), 'wouldDrop'
        FROM #SwapIndexes sw WITH (NOLOCK)
        JOIN sys.foreign_keys fk ON fk.referenced_object_id = sw.[ObjectId] AND fk.key_index_id = sw.[IndexId]
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, CASE WHEN sw.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END, sw.[Schema] + '.' + sw.[TableName] + '.' + QUOTENAME(sw.[IndexName]), 'wouldDrop'
        FROM #SwapIndexes sw WITH (NOLOCK)
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT DISTINCT @@SPID, CASE WHEN xi.[type] = 3 THEN 'xmlIndex' ELSE 'index' END, sw.[Schema] + '.' + sw.[TableName] + '.' + QUOTENAME(xi.[name]), 'wouldDrop'
        FROM #SwapIndexes sw WITH (NOLOCK)
        JOIN sys.indexes xi ON xi.[object_id] = sw.[ObjectId] AND xi.[type] IN (3, 4, 9)
       WHERE sw.[WasClustered] = 1
  END

  IF OBJECT_ID('tempdb..#SwapKeysPutBack') IS NOT NULL DROP TABLE #SwapKeysPutBack
  SELECT a.[Schema], a.[TableName], [KeyId] = fk.[object_id],
         [Label] = CAST(QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]) AS NVARCHAR(800)) COLLATE DATABASE_DEFAULT,
         [Script] = CAST('ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) +
                         ' WITH ' + CASE WHEN fk.is_not_trusted = 1 THEN 'NOCHECK' ELSE 'CHECK' END + ' ADD CONSTRAINT ' + QUOTENAME(fk.[name]) + ' FOREIGN KEY (' +
                         STUFF((SELECT ', ' + QUOTENAME(COL_NAME(fkc.parent_object_id, fkc.parent_column_id))
                                  FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                 ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
                         ') REFERENCES ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.referenced_object_id)) + ' (' +
                         STUFF((SELECT ', ' + QUOTENAME(COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id))
                                  FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                 ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
                         ') ON DELETE ' + REPLACE(fk.delete_referential_action_desc, '_', ' ') + ' ON UPDATE ' + REPLACE(fk.update_referential_action_desc, '_', ' ') +
                         CASE WHEN fk.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
                         CASE WHEN fk.is_disabled = 1
                              THEN 'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) +
                                   ' NOCHECK CONSTRAINT ' + QUOTENAME(fk.[name]) + ';' + CHAR(13) + CHAR(10)
                              ELSE '' END AS NVARCHAR(MAX)) COLLATE DATABASE_DEFAULT
    INTO #SwapKeysPutBack
    FROM #SwapIndexes a WITH (NOLOCK)
    JOIN sys.foreign_keys fk ON fk.referenced_object_id = a.[ObjectId] AND fk.key_index_id = a.[IndexId]
   WHERE a.[NewKeyColumns] = ISNULL(STUFF((SELECT ',' + COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id)
                                             FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                            ORDER BY COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id)
                                              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''), '') COLLATE DATABASE_DEFAULT
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', pb.[Label], 'wouldCreate'
        FROM #SwapKeysPutBack pb WITH (NOLOCK)

  RAISERROR('Add Missing Indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) +
                                  CASE WHEN sw.[Seq] = 1
                                       THEN (SELECT 'RAISERROR(''  Replacing ' + REPLACE(REPLACE(CASE WHEN a.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END, '''', ''''''), '%', '%%') + ' ' + REPLACE(REPLACE(a.[Schema] + '.' + a.[TableName] + '.' + QUOTENAME(a.[IndexName]), '''', ''''''), '%', '%%') + ' in one transaction'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                                               FROM #SwapIndexes a WITH (NOLOCK)
                                              WHERE a.[Schema] = sw.[Schema] AND a.[TableName] = sw.[TableName]
                                              ORDER BY a.[Seq]
                                                FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)') +
                                            'SET XACT_ABORT ON;' + CHAR(13) + CHAR(10) + 'BEGIN TRANSACTION;' + CHAR(13) + CHAR(10) +
                                            ISNULL((SELECT 'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + ' DROP CONSTRAINT ' + QUOTENAME(fk.[name]) + ';' + CHAR(13) + CHAR(10) +
                                                           'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10)
                                                      FROM sys.foreign_keys fk
                                                      JOIN #SwapIndexes a WITH (NOLOCK) ON fk.referenced_object_id = a.[ObjectId] AND fk.key_index_id = a.[IndexId]
                                                     WHERE a.[Schema] = sw.[Schema] AND a.[TableName] = sw.[TableName]
                                                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                            -- Secondary XML indexes before the primary they need.
                                            ISNULL((SELECT 'DROP INDEX ' + QUOTENAME(xi.[name]) + ' ON ' + sw.[Schema] + '.' + sw.[TableName] + ';' + CHAR(13) + CHAR(10) +
                                                           'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, N''' + REPLACE(CASE WHEN xi.[type] = 3 THEN 'xmlIndex' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((sw.[Schema] + '.' + sw.[TableName] + '.' + QUOTENAME(xi.[name])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10)
                                                      FROM sys.indexes xi
                                                      LEFT JOIN sys.xml_indexes x ON x.[object_id] = xi.[object_id] AND x.index_id = xi.index_id
                                                     WHERE xi.[object_id] = sw.[ObjectId] AND xi.[type] IN (3, 4, 9)
                                                       AND EXISTS (SELECT 1 FROM #SwapIndexes a WITH (NOLOCK) WHERE a.[ObjectId] = sw.[ObjectId] AND a.[WasClustered] = 1)
                                                     ORDER BY CASE WHEN x.secondary_type IS NOT NULL THEN 0 ELSE 1 END, xi.[name]
                                                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                            -- Nonclustered first: dropping the clustered one before them would rebuild each.
                                            (SELECT CASE WHEN a.[IsConstraint] = 1 THEN 'ALTER TABLE ' + a.[Schema] + '.' + a.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(a.[IndexName]) + ';'
                                                         ELSE 'DROP INDEX ' + QUOTENAME(a.[IndexName]) + ' ON ' + a.[Schema] + '.' + a.[TableName] + ';' END + CHAR(13) + CHAR(10) +
                                                    'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, N''' + REPLACE(CASE WHEN a.[IsConstraint] = 1 THEN 'constraint' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((a.[Schema] + '.' + a.[TableName] + '.' + QUOTENAME(a.[IndexName])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10)
                                               FROM #SwapIndexes a WITH (NOLOCK)
                                              WHERE a.[Schema] = sw.[Schema] AND a.[TableName] = sw.[TableName]
                                              ORDER BY a.[WasClustered], a.[IndexName]
                                                FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
                                       ELSE '' END +
                                  'RAISERROR(''  Creating ' + REPLACE(REPLACE(CASE WHEN i.PrimaryKey = 1 OR i.UniqueConstraint = 1 THEN 'constraint' ELSE 'index' END, '''', ''''''), '%', '%%') + ' ' + REPLACE(REPLACE(i.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[IndexName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(i.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(i.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + REPLACE(REPLACE((CASE WHEN ol.[Form] = 'online' THEN ' (online)' WHEN ol.[Form] = 'resumable' THEN ' (online, resumable)' WHEN ol.[Form] = 'unavailable' THEN ' (offline: ' + ol.[Reason] + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN ISNULL(OBJECTPROPERTY(OBJECT_ID(i.[Schema] + '.' + i.[TableName]), 'TableIsMemoryOptimized'), 0) = 1
                                       THEN 'ALTER TABLE ' + i.[Schema] + '.' + i.[TableName] + ' ADD ' +
                                            SchemaSmith.fn_MemoryOptimizedIndexClause(i.[IndexName], i.[IndexColumns], i.[PrimaryKey], i.[Unique], i.[UniqueConstraint], i.[ColumnStore], i.[BucketCount])
                                       WHEN i.PrimaryKey = 1 OR i.UniqueConstraint = 1
                                       THEN 'ALTER TABLE ' + i.[Schema] + '.' + i.[TableName] + ' ADD CONSTRAINT ' + i.[IndexName] +
                                            CASE WHEN i.PrimaryKey = 1 THEN ' PRIMARY KEY ' WHEN i.UniqueConstraint = 1 THEN ' UNIQUE ' END +
                                            CASE WHEN i.[Clustered] =  1 THEN '' ELSE 'NON' END + 'CLUSTERED (' + i.IndexColumns + ')' +
					                        CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE')
                                                   OR ISNULL(i.[FillFactor], 100) NOT IN (0, 100)
                                                 THEN ' WITH (' +
                                                      CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE') THEN 'DATA_COMPRESSION=' + i.[CompressionType] ELSE '' END +
                                                      CASE WHEN ISNULL(i.[FillFactor], 100) NOT IN (0, 100) 
                                                           THEN CASE WHEN RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE') THEN ', ' ELSE '' END +
                                                                'FILLFACTOR = ' + CAST(i.[FillFactor] AS NVARCHAR(20)) 
                                                           ELSE '' END +
                                                      CASE WHEN i.[IgnoreDuplicateKey] = 1 THEN ', IGNORE_DUP_KEY=ON' ELSE '' END +
                                                      CASE WHEN i.[PadIndex] = 1 THEN ', PAD_INDEX=ON' ELSE '' END +

                                                      -- XML_COMPRESSION rides the same WITH list. Leading comma is safe for the
                                                      -- same reason PAD_INDEX's is: CompressionType is ISNULL'd to 'NONE' in the
                                                      -- parse, so DATA_COMPRESSION always leads. Gated on 2022 by VALUE; only the
                                                      -- catalog READ needs kindle-time composition, because that names a column.
                                                      CASE WHEN (i.[XmlCompression] = 1 OR (i.[Clustered] = 1 AND ISNULL(i.[ColumnStore], 0) = 0 AND ISNULL(xt.[XmlCompression], 0) = 1 AND ISNULL(xt.[MemoryOptimized], 0) = 0))
                                                            AND SchemaSmith.fn_ServerMajorVersion() >= 16 THEN ', XML_COMPRESSION=ON' ELSE '' END +
                                                      CASE WHEN ol.[Options] <> '' THEN ', ' + ol.[Options] ELSE '' END +
							                          ')'
                                                 WHEN ol.[Options] <> '' THEN ' WITH (' + ol.[Options] + ')'
                                                 ELSE '' END +
                                            -- Filegroup placement (#filegroups): ON comes AFTER the WITH
                                            -- clause for ADD CONSTRAINT, per its own grammar (unlike CREATE
                                            -- TABLE, where ON precedes WITH). Existence validated above.
                                            CASE WHEN i.[PartitionScheme] IS NOT NULL THEN ' ON ' + i.[PartitionScheme] + '(' + i.[PartitionColumn] + ')'
                                                 WHEN i.[FileGroup] IS NOT NULL THEN ' ON ' + i.[FileGroup] ELSE '' END
                                       ELSE 'CREATE ' + 
                                            CASE WHEN i.[Unique] = 1 THEN 'UNIQUE ' ELSE '' END +
                                            CASE WHEN i.[Clustered] =  1 THEN '' ELSE 'NON' END + 'CLUSTERED ' +
                                            CASE WHEN i.[ColumnStore] = 1 THEN 'COLUMNSTORE ' ELSE '' END +
                                            'INDEX ' + i.[IndexName] +
                                            ' ON ' + i.[Schema] + '.' + i.[TableName] +
                                            CASE WHEN i.[ColumnStore] = 0 THEN ' (' + i.[IndexColumns] + ')' + CASE WHEN RTRIM(ISNULL(i.[IncludeColumns], '')) <> '' THEN ' INCLUDE (' + i.[IncludeColumns] + ')' ELSE '' END
                                            WHEN i.[ColumnStore] = 1 AND i.[Clustered] = 0 THEN ' (' + i.[IncludeColumns] + ')'
                                            ELSE '' END +
                                            CASE WHEN i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[Order], '')) <> '' THEN ' ORDER (' + i.[Order] + ')' ELSE '' END +
                                            CASE WHEN RTRIM(ISNULL(i.[FilterExpression], '')) <> '' THEN ' WHERE ' + i.[FilterExpression] ELSE '' END +
					                        CASE WHEN (i.[ColumnStore] = 0 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE'))
                                                   OR (i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                                                   OR ISNULL(i.[FillFactor], 100) NOT IN (0, 100)
                                                 THEN ' WITH (' +
                                                      CASE WHEN (i.[ColumnStore] = 0 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE'))
                                                             OR (i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                                                           THEN 'DATA_COMPRESSION=' + i.[CompressionType] ELSE '' END +
                                                      CASE WHEN ISNULL(i.[FillFactor], 100) NOT IN (0, 100) 
                                                           THEN CASE WHEN (i.[ColumnStore] = 0 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('NONE', 'ROW', 'PAGE'))
                                                                       OR (i.[ColumnStore] = 1 AND RTRIM(ISNULL(i.[CompressionType], '')) IN ('COLUMNSTORE', 'COLUMNSTORE_ARCHIVE'))
                                                                     THEN ', ' ELSE '' END +
                                                                'FILLFACTOR = ' + CAST(i.[FillFactor] AS NVARCHAR(20)) 
                                                           ELSE '' END +
                                                      CASE WHEN i.[IgnoreDuplicateKey] = 1 THEN ', IGNORE_DUP_KEY=ON' ELSE '' END +
                                                      CASE WHEN i.[PadIndex] = 1 THEN ', PAD_INDEX=ON' ELSE '' END +

                                                      -- XML_COMPRESSION rides the same WITH list. Leading comma is safe for the
                                                      -- same reason PAD_INDEX's is: CompressionType is ISNULL'd to 'NONE' in the
                                                      -- parse, so DATA_COMPRESSION always leads. Gated on 2022 by VALUE; only the
                                                      -- catalog READ needs kindle-time composition, because that names a column.
                                                      CASE WHEN (i.[XmlCompression] = 1 OR (i.[Clustered] = 1 AND ISNULL(i.[ColumnStore], 0) = 0 AND ISNULL(xt.[XmlCompression], 0) = 1 AND ISNULL(xt.[MemoryOptimized], 0) = 0))
                                                            AND SchemaSmith.fn_ServerMajorVersion() >= 16 THEN ', XML_COMPRESSION=ON' ELSE '' END +
                                                      CASE WHEN ol.[Options] <> '' THEN ', ' + ol.[Options] ELSE '' END +
							                          ')'
                                                 WHEN ol.[Options] <> '' THEN ' WITH (' + ol.[Options] + ')'
                                                 ELSE '' END +
                                            -- Filegroup placement (#filegroups): ON comes AFTER the WITH
                                            -- clause for CREATE INDEX too. Existence validated above.
                                            CASE WHEN i.[PartitionScheme] IS NOT NULL THEN ' ON ' + i.[PartitionScheme] + '(' + i.[PartitionColumn] + ')'
                                                 WHEN i.[FileGroup] IS NOT NULL THEN ' ON ' + i.[FileGroup] ELSE '' END
                                       END + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, N''' + REPLACE(CASE WHEN i.PrimaryKey = 1 OR i.UniqueConstraint = 1 THEN 'constraint' ELSE 'index' END, '''', '''''') + ''', N''' + REPLACE((i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' + CASE WHEN ol.[Form] IS NULL THEN 'NULL' ELSE '''' + ol.[Form] + '''' END + ');' +
                                  CASE WHEN sw.[Seq] = sw.[Cnt]
                                       THEN ISNULL((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  Putting back foreign key ' + REPLACE(REPLACE(pb.[Label], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' +
                                                           CHAR(13) + CHAR(10) + pb.[Script] +
                                                           'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE(pb.[Label], '''', '''''') + ''', ''created'');'
                                                      FROM #SwapKeysPutBack pb WITH (NOLOCK)
                                                     WHERE pb.[Schema] = sw.[Schema] AND pb.[TableName] = sw.[TableName]
                                                     ORDER BY pb.[Label]
                                                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
                                            CHAR(13) + CHAR(10) + 'COMMIT TRANSACTION;'
                                       ELSE '' END
    FROM #Indexes i WITH (NOLOCK)
    -- A clustered index is the table's storage, so it is created with the table's XML compression: left to inherit it,
    -- the key came out uncompressed on SQL Server 2022 CU26 and the fixup then had to rebuild the table.
    LEFT JOIN #Tables xt WITH (NOLOCK) ON xt.[Schema] = i.[Schema] AND xt.[Name] = i.[TableName]
    LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    LEFT JOIN #SwapIndexes sw WITH (NOLOCK) ON sw.[Schema] = i.[Schema] AND sw.[TableName] = i.[TableName] AND sw.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    WHERE (NOT EXISTS (SELECT *
                         FROM sys.indexes si
                         WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                           AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
                        -- Under WhatIf a modified index was not really dropped, but the real run re-creates it.
                        OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                     WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'constraint')
                                                       AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))))
                        OR sw.[IndexName] IS NOT NULL)
      -- Under WhatIf a paused build is still missing from sys.indexes, but the real run resumes it rather than creating it.
      AND NOT (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                        WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldCreate' AND a.ObjectType = 'index' AND a.Mode = 'resumable'
                                          AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))))
    -- A table's replaces run together, first, inside its transaction.
    -- A memory-optimized table takes no ALTER TABLE but the columnstore's own drop while it has one, so that goes on last.
    ORDER BY i.[Schema], i.[TableName], CASE WHEN i.[ColumnStore] = 1 AND ISNULL(OBJECTPROPERTY(OBJECT_ID(i.[Schema] + '.' + i.[TableName]), 'TableIsMemoryOptimized'), 0) = 1 THEN 1 ELSE 0 END, CASE WHEN sw.[IndexName] IS NOT NULL THEN 0 ELSE 1 END, sw.[Seq], CASE WHEN i.[Clustered] =  1 THEN 0 ELSE 1 END, i.[IndexName]
    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'index'/'constraint' 'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, CASE WHEN i.PrimaryKey = 1 OR i.UniqueConstraint = 1 THEN 'constraint' ELSE 'index' END, i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName], 'wouldCreate', ol.[Form]
        FROM #Indexes i WITH (NOLOCK)
        LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'index' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
        WHERE (NOT EXISTS (SELECT * FROM sys.indexes si
                             WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                               AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
                -- Under WhatIf a modified index was not really dropped, but the real run re-creates it.
                OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                            WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'constraint')
                              AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))))
          -- The resume step already listed a paused build it finishes.
          AND NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                           WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldCreate' AND a.ObjectType = 'index' AND a.Mode = 'resumable'
                             AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName])))

  RAISERROR('Add Missing Xml Indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  Creating index ' + REPLACE(REPLACE(i.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(i.[IndexName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(i.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(i.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + REPLACE(REPLACE((CASE WHEN ol.[Form] = 'online' THEN ' (online)' WHEN ol.[Form] = 'resumable' THEN ' (online, resumable)' WHEN ol.[Form] = 'unavailable' THEN ' (offline: ' + ol.[Reason] + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'CREATE ' + i.[KindPrefix] + 
                                  'XML INDEX ' + i.[IndexName] COLLATE DATABASE_DEFAULT + ' ON ' + i.[Schema] + '.' + i.[TableName] + ' (' + i.[Column] + ')' +
                                  i.[KindSuffix] + CASE WHEN i.[XmlCompression] = 1 AND SchemaSmith.fn_ServerMajorVersion() >= 16 THEN ' WITH (XML_COMPRESSION = ON)' ELSE '' END +
                                  ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''xmlIndex'', N''' + REPLACE((i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' + CASE WHEN ol.[Form] IS NULL THEN 'NULL' ELSE '''' + ol.[Form] + '''' END + ');'
    FROM #XmlIndexes i WITH (NOLOCK)
    LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'xmlIndex' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
    WHERE NOT EXISTS (SELECT *
                        FROM sys.xml_indexes si
                        WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                          AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
          -- Under WhatIf a changed XML index was not really dropped, but the real run re-creates it.
          OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                       WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'xmlIndex')
                                         AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))))
    ORDER BY i.[Schema], i.[TableName], CASE WHEN i.IsPrimary =  1 THEN 0 ELSE 1 END, i.[IndexName]
    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'xmlIndex'/'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'xmlIndex', i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName], 'wouldCreate', ol.[Form]
        FROM #XmlIndexes i WITH (NOLOCK)
        LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'xmlIndex' AND ol.[Schema] = i.[Schema] AND ol.[TableName] = i.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName])
        WHERE NOT EXISTS (SELECT * FROM sys.xml_indexes si
                            WHERE si.[object_id] = OBJECT_ID(i.[Schema] + '.' + i.[TableName])
                              AND si.[name] = SchemaSmith.fn_StripBracketWrapping(i.[IndexName]))
              OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                          WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType IN ('index', 'xmlIndex')
                            AND a.ObjectName = i.[Schema] + '.' + i.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(i.[IndexName])))

  -- Versioning suspended by ModifiedTableQuench while a primary key was rebuilt comes back on here, now that the key
  -- exists again, with the history table recorded when it was suspended and the data checked against it. The tables this
  -- covers are excluded from the step after, which would otherwise add a second pair of period columns.
  RAISERROR('Add Missing Spatial Indexes', 10, 100) WITH NOWAIT
  -- One CREATE SPATIAL INDEX per declared index the table does not have (a changed one was dropped by
  -- ModifiedTableQuench). Every option is written only when declared, so the engine's default stands otherwise.
  -- Doubles go through STR so a bounding box is written exactly, whatever the session's float formatting.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Creating spatial index ' + REPLACE(REPLACE(s.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(s.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(s.[IndexName], '''', ''''''), '%', '%%') +
                                  REPLACE(CASE WHEN RTRIM(ISNULL(s.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(s.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + REPLACE(REPLACE((CASE WHEN ol.[Form] = 'online' THEN ' (online)' WHEN ol.[Form] = 'resumable' THEN ' (online, resumable)' WHEN ol.[Form] = 'unavailable' THEN ' (offline: ' + ol.[Reason] + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'CREATE SPATIAL INDEX ' + s.[IndexName] + ' ON ' + s.[Schema] + '.' + s.[TableName] + ' (' + s.[Column] + ')' +
                                  CASE WHEN s.[Tessellation] IS NOT NULL THEN ' USING ' + s.[Tessellation] ELSE '' END +
                                  CASE WHEN o.[Options] <> '' THEN ' WITH (' + STUFF(o.[Options], 1, 2, '') + ')' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''index'', ''' + REPLACE((s.[Schema] + '.' + s.[TableName] + '.' + s.[IndexName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' + CASE WHEN ol.[Form] IS NULL THEN 'NULL' ELSE '''' + ol.[Form] + '''' END + ');' AS NVARCHAR(MAX))
    FROM #SpatialIndexes s WITH (NOLOCK)
    LEFT JOIN #OnlineForms ol WITH (NOLOCK) ON ol.[Kind] = 'spatialIndex' AND ol.[Schema] = s.[Schema] AND ol.[TableName] = s.[TableName]
                                           AND ol.[IndexName] = SchemaSmith.fn_StripBracketWrapping(s.[IndexName])
    CROSS APPLY (SELECT [Options] =
                   CASE WHEN s.[XMin] IS NOT NULL
                        THEN ', BOUNDING_BOX = (' + LTRIM(STR(s.[XMin], 38, 10)) + ', ' + LTRIM(STR(s.[YMin], 38, 10)) + ', ' + LTRIM(STR(s.[XMax], 38, 10)) + ', ' + LTRIM(STR(s.[YMax], 38, 10)) + ')' ELSE '' END +
                   CASE WHEN COALESCE(s.[Level1], s.[Level2], s.[Level3], s.[Level4]) IS NOT NULL
                        THEN ', GRIDS = (' + STUFF(ISNULL(', LEVEL_1 = ' + s.[Level1], '') + ISNULL(', LEVEL_2 = ' + s.[Level2], '') +
                                                   ISNULL(', LEVEL_3 = ' + s.[Level3], '') + ISNULL(', LEVEL_4 = ' + s.[Level4], ''), 1, 2, '') + ')' ELSE '' END +
                   CASE WHEN s.[CellsPerObject] IS NOT NULL THEN ', CELLS_PER_OBJECT = ' + CONVERT(NVARCHAR(10), s.[CellsPerObject]) ELSE '' END +
                   CASE WHEN s.[FillFactor] IS NOT NULL THEN ', FILLFACTOR = ' + CONVERT(NVARCHAR(10), s.[FillFactor]) ELSE '' END +
                   CASE WHEN s.[CompressionType] IS NOT NULL THEN ', DATA_COMPRESSION = ' + s.[CompressionType] ELSE '' END) o
    WHERE OBJECT_ID(s.[Schema] + '.' + s.[TableName]) IS NOT NULL
      AND (INDEXPROPERTY(OBJECT_ID(s.[Schema] + '.' + s.[TableName]), SchemaSmith.fn_StripBracketWrapping(s.[IndexName]), 'IndexID') IS NULL
           -- Under WhatIf a changed spatial index was not really dropped, but the real run re-creates it.
           OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                        WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'index'
                                          AND a.ObjectName = s.[Schema] + '.' + s.[TableName] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(s.[IndexName])))))
    ORDER BY s.[Schema], s.[TableName], s.[IndexName]
    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  -- One CREATE JSON INDEX per declared index the table does not have (a changed one was dropped by ModifiedTableQuench).
{{CreateMissingJsonIndexes}}  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  RAISERROR('Resume System Versioning Suspended For A Primary Key Rebuild', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Resuming system versioning on ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ' + CAST(ep.[value] AS NVARCHAR(600)) + ', DATA_CONSISTENCY_CHECK = ON));' + CHAR(13) + CHAR(10) +
                                  'EXEC sys.sp_dropextendedproperty N''SchemaSmith_SuspendedHistory'', N''SCHEMA'', N''' + REPLACE(SCHEMA_NAME(o.[schema_id]), '''', '''''') + ''', N''TABLE'', N''' + REPLACE(o.[name], '''', '''''') + ''';' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           JOIN sys.objects o ON o.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
                           JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.[object_id] AND ep.minor_id = 0 AND ep.[name] = N'SchemaSmith_SuspendedHistory'
                           WHERE t.IsTemporal = 1
                             AND OBJECTPROPERTY(o.[object_id], 'TableTemporalType') = 0
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  RAISERROR('Turn on Temporal Tracking for tables defined as temporal', 10, 100) WITH NOWAIT
  -- HISTORY_TABLE + HISTORY_RETENTION_PERIOD only take effect here on the transition to versioned; see the
  -- reissue block below for an already-versioned table. ISNULL falls back to today's own-schema/<Table>_Hist
  -- default, so an IsTemporal-only package (HistoryTableSchema/Name both NULL) emits byte-for-byte the same
  -- ALTER as before this change. HistoryRetentionPeriod arrives already normalized to a canonical
  -- plural-unit form from the parse step (fn_NormalizeTemporalRetentionPeriod), so it is used as-is.
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Turn ON Temporal Tracking for ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +

                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ' +
                                       ISNULL(t.[HistoryTableSchema], t.[Schema]) + '.' + QUOTENAME(ISNULL(SchemaSmith.fn_StripBracketWrapping(t.[HistoryTableName]), SchemaSmith.fn_StripBracketWrapping(t.[Name]) + '_Hist')) +
                                       CASE WHEN RTRIM(ISNULL(t.[HistoryRetentionPeriod], '')) <> '' AND NOT (t.[HistoryRetentionPeriod] = 'INFINITE' AND SchemaSmith.fn_ServerMajorVersion() < 14) THEN ', HISTORY_RETENTION_PERIOD = ' + t.[HistoryRetentionPeriod] ELSE '' END +
                                       '));' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''temporal'', ''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           WHERE t.IsTemporal = 1
                             AND OBJECTPROPERTY(OBJECT_ID([Schema] + '.' + [Name]), 'TableTemporalType') = 0
                             AND NOT EXISTS (SELECT * FROM sys.extended_properties ep
                                              WHERE ep.class = 1 AND ep.major_id = OBJECT_ID([Schema] + '.' + [Name])
                                                AND ep.minor_id = 0 AND ep.[name] = N'SchemaSmith_SuspendedHistory')
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)

  -- #depth-gap: re-declaring HISTORY_TABLE on an already-versioned table needs no live-state pre-check --
  -- verified against a live SQL Server: re-issuing the SAME history table is a silent no-op (no error, no
  -- state change), and a DIFFERENT one raises SQL Server's own clear, actionable error (Msg 13757,
  -- "Temporal table '...' already has history table defined. Consider dropping system_versioning first if
  -- you want to use different history table."). That message names the table, states the cause, and gives
  -- the remedy -- strictly better than a hand-written check, so the engine is left to be the drift
  -- detector rather than reading live catalog state ourselves to pre-validate it. No 2016+ version gate is
  -- needed either: OBJECTPROPERTY(...,'TableTemporalType') itself is safe on every SQL Server version
  -- (0/NULL pre-2016, where DegradeUnsupportedFeatures has already forced IsTemporal off).
  RAISERROR('Reconcile history table for already-versioned temporal tables', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ' +
                                       ISNULL(t.[HistoryTableSchema], t.[Schema]) + '.' + QUOTENAME(ISNULL(SchemaSmith.fn_StripBracketWrapping(t.[HistoryTableName]), SchemaSmith.fn_StripBracketWrapping(t.[Name]) + '_Hist')) +
                                       '));' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           WHERE t.IsTemporal = 1
                             AND OBJECTPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), 'TableTemporalType') = 2
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- HISTORY_RETENTION_PERIOD alone IS documented as safely alterable on an already-versioned table (no
  -- OFF/ON cycle, no data at risk). Unlike the history table identity above, this DOES compare against
  -- live state first -- re-issuing the same retention every quench would be indistinguishable from a real
  -- change in the ChangeAudit/log output, so an unchanged retention must stay a true no-op deploy-to-deploy
  -- (see TableQuench_TemporalHistoryAndRetentionTests.TableQuench_RetentionPeriodDeployIsIdempotent).
  -- history_retention_period(_unit_desc) are SQL Server 2017 columns, NOT 2016 -- system-versioned tables
  -- are 2016 but a retention policy on them is 2017 -- so this gates at fn_ServerMajorVersion()>=14, not
  -- >=13. At >=13 an ordinary deploy to a genuine 2016 binary failed with "Invalid column name
  -- 'history_retention_period_unit_desc'" (unconditionally: the column binds for the whole statement even
  -- when no table is system-versioned). Covered by Sql2016TemporalRetentionGateTests, which runs only on
  -- major 13 -- the one version that reproduces it. The dynamic read (same pattern as ModifiedTableQuench's
  -- #RemovedTemporalHistory) also keeps this proc CREATEable on a genuine pre-2016 binary.
  -- The live value is canonicalized to the SAME plural-unit form
  -- fn_NormalizeTemporalRetentionPeriod produces at parse time. Reads history_retention_period_unit_desc
  -- ('DAY'/'WEEK'/'MONTH'/'YEAR'/'INFINITE') rather than the numeric history_retention_period_unit code --
  -- a first pass mapped the numeric codes from documentation (1/2/3/4) and got it wrong: measured live
  -- against a real server, DAY/WEEK/MONTH/YEAR are actually 3/4/5/6. The desc string needs no separately
  -- maintained code table (its 4 finite values pluralize by simple concatenation) and is what actually
  -- shipped correct. An ELSE this CASE cannot reach today (the 5 values above are exhaustive) still forces
  -- a loud Msg 245 rather than a silently-dropped-to-NULL retention if Microsoft ever adds a unit --
  -- CONVERT(INT, <text>) always fails on non-numeric text, and the outer CONVERT(NVARCHAR(50), ...) keeps
  -- this branch's static type matching its siblings so the CASE still compiles.
  RAISERROR('Update history retention period for already-versioned temporal tables', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#LiveTemporalRetention') IS NOT NULL DROP TABLE #LiveTemporalRetention
  CREATE TABLE #LiveTemporalRetention ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL, [Name] NVARCHAR(500) COLLATE DATABASE_DEFAULT NOT NULL,
                                        LiveRetentionText NVARCHAR(50) COLLATE DATABASE_DEFAULT NULL)
  IF SchemaSmith.fn_ServerMajorVersion() >= 14
    EXEC sp_executesql N'
      INSERT INTO #LiveTemporalRetention ([Schema], [Name], LiveRetentionText)
      SELECT t.[Schema], t.[Name],
             CASE mt.history_retention_period_unit_desc
               WHEN ''INFINITE'' THEN ''INFINITE''
               WHEN ''DAY'' THEN CAST(mt.history_retention_period AS NVARCHAR(10)) + '' DAYS''
               WHEN ''WEEK'' THEN CAST(mt.history_retention_period AS NVARCHAR(10)) + '' WEEKS''
               WHEN ''MONTH'' THEN CAST(mt.history_retention_period AS NVARCHAR(10)) + '' MONTHS''
               WHEN ''YEAR'' THEN CAST(mt.history_retention_period AS NVARCHAR(10)) + '' YEARS''
               ELSE CONVERT(NVARCHAR(50), CONVERT(INT, ''Unrecognized SYSTEM_VERSIONING retention unit: '' + ISNULL(mt.history_retention_period_unit_desc, CONVERT(NVARCHAR(20), mt.history_retention_period_unit))))
             END
        FROM #Tables t WITH (NOLOCK)
        JOIN sys.tables mt ON mt.[object_id] = OBJECT_ID(t.[Schema] + ''.'' + t.[Name]) AND mt.temporal_type = 2'

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Updating history retention period for ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' SET (SYSTEM_VERSIONING = ON (HISTORY_RETENTION_PERIOD = ' +
                                       t.[HistoryRetentionPeriod] + '));' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''temporal'', N''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ' (retention)'', ''changed'');' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           JOIN #LiveTemporalRetention L WITH (NOLOCK) ON L.[Schema] = t.[Schema] AND L.[Name] = t.[Name]
                           WHERE t.IsTemporal = 1
                             AND t.[HistoryRetentionPeriod] <> L.LiveRetentionText
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'temporal'/'changed' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'temporal', t.[Schema] + '.' + t.[Name] + ' (retention)', 'wouldChange'
        FROM #Tables t WITH (NOLOCK)
        JOIN #LiveTemporalRetention L WITH (NOLOCK) ON L.[Schema] = t.[Schema] AND L.[Name] = t.[Name]
        WHERE t.IsTemporal = 1
          AND t.[HistoryRetentionPeriod] <> L.LiveRetentionText

  RAISERROR('Add missing ProductName extended property to indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('EXEC sp_addextendedproperty @name = N''ProductName'', @value = N''' + REPLACE(@ProductName, '''', '''''') + ''', ' +
                                                              '@level0type = N''Schema'', @level0name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Schema]), '''', '''''') + ''', ' +
                                                              '@level1type = N''Table'', @level1name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Name]), '''', '''''') + ''', ' +
                                                              '@level2type = N''Index'', @level2name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(i.IndexName), '''', '''''') + ''';' AS NVARCHAR(MAX))
                           FROM #Indexes i WITH (NOLOCK)
                           JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = i.[Schema] AND t.[Name] = i.[TableName]
                           WHERE INDEXPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), SchemaSmith.fn_StripBracketWrapping(i.IndexName), 'IndexID') IS NOT NULL
                             AND t.[MemoryOptimized] = 0  -- memory-optimized indexes are inline and reject extended properties; they live and die with the table
                             AND NOT EXISTS (SELECT * FROM #IndexProperties ip WITH (NOLOCK) WHERE i.[Schema] = ip.[Schema] AND i.TableName = ip.TableName AND SchemaSmith.fn_StripBracketWrapping(i.IndexName) = ip.IndexName AND ip.PropertyName = 'ProductName')
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  RAISERROR('Add missing ProductName extended property to xml, spatial and JSON indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('EXEC sp_addextendedproperty @name = N''ProductName'', @value = N''' + REPLACE(@ProductName, '''', '''''') + ''', ' +
                                                              '@level0type = N''Schema'', @level0name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Schema]), '''', '''''') + ''', ' +
                                                              '@level1type = N''Table'', @level1name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Name]), '''', '''''') + ''', ' +
                                                              '@level2type = N''Index'', @level2name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(i.IndexName), '''', '''''') + ''';' AS NVARCHAR(MAX))
                           FROM (SELECT [Schema], [TableName], [IndexName] FROM #XmlIndexes WITH (NOLOCK)
                                 UNION ALL
                                 SELECT [Schema], [TableName], [IndexName] FROM #SpatialIndexes WITH (NOLOCK)
                                 UNION ALL
                                 SELECT [Schema], [TableName], [IndexName] FROM #JsonIndexes WITH (NOLOCK)) i
                           JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = i.[Schema] AND t.[Name] = i.[TableName]
                           WHERE INDEXPROPERTY(OBJECT_ID(t.[Schema] + '.' + t.[Name]), SchemaSmith.fn_StripBracketWrapping(i.IndexName), 'IndexID') IS NOT NULL
                             AND t.[MemoryOptimized] = 0  -- memory-optimized indexes are inline and reject extended properties; they live and die with the table
                             -- Read live, not from the snapshot: a re-created index gets back the properties its drop captured, so the
                             -- snapshot taken before it was re-created no longer says whether it has one.
                             AND NOT EXISTS (SELECT * FROM fn_listextendedproperty(N'ProductName', 'Schema', SchemaSmith.fn_StripBracketWrapping(t.[Schema]), 'Table', SchemaSmith.fn_StripBracketWrapping(t.[Name]), 'Index', SchemaSmith.fn_StripBracketWrapping(i.IndexName)))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  
  RAISERROR('Add Missing Statistics', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Creating statistics ' + REPLACE(REPLACE(s.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(s.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(s.[StatisticName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(s.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(s.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'CREATE STATISTICS ' + s.[StatisticName] + ' ON ' + s.[Schema] + '.' + s.[TableName] + ' (' + s.[Columns] + ')' +
                                  CASE WHEN RTRIM(ISNULL(s.[FilterExpression], '')) <> '' THEN ' WHERE ' + s.[FilterExpression] ELSE '' END +
                                  CASE WHEN ISNULL(s.[SampleSize], 0) > 0 THEN ' WITH SAMPLE ' + CAST(s.[SampleSize] AS NVARCHAR(20)) + ' PERCENT' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''statistic'', N''' + REPLACE((s.[Schema] + '.' + s.[TableName] + '.' + s.[StatisticName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');' AS NVARCHAR(MAX))
                           FROM #Statistics s WITH (NOLOCK)
                           WHERE NOT EXISTS (SELECT *
                                               FROM sys.stats ss
                                               WHERE ss.[object_id] = OBJECT_ID(s.[Schema] + '.' + s.[TableName])
                                                 AND ss.[name] = SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]))
                              -- Under WhatIf a modified statistic was not really dropped, but the real run re-creates it.
                              OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                           WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'statistic'
                                                             AND a.ObjectName = s.[Schema] + '.' + s.[TableName] + '.' + s.[StatisticName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'statistic'/'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'statistic', s.[Schema] + '.' + s.[TableName] + '.' + s.[StatisticName], 'wouldCreate'
        FROM #Statistics s WITH (NOLOCK)
        WHERE NOT EXISTS (SELECT * FROM sys.stats ss
                            WHERE ss.[object_id] = OBJECT_ID(s.[Schema] + '.' + s.[TableName])
                              AND ss.[name] = SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]))
           OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                       WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'statistic'
                         AND a.ObjectName = s.[Schema] + '.' + s.[TableName] + '.' + s.[StatisticName])

  RAISERROR('Add Missing Defaults', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Altering Column ' + REPLACE(REPLACE(c.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[ColumnName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ADD DEFAULT ' + c.[Default] + ' FOR ' + c.[ColumnName] + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE((c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ' (default)'', ''created'');' AS NVARCHAR(MAX))
                           FROM #Columns c WITH (NOLOCK)
                           WHERE RTRIM(ISNULL(c.[Default], '')) <> ''
                             AND (NOT EXISTS (SELECT *
                                                FROM sys.default_constraints dc
                                                WHERE dc.[parent_object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
                                                  AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(c.ColumnName))
                                  -- Under WhatIf a changed default was not really dropped, but the real run adds it back.
                                  OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                               WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'constraint'
                                                                 AND a.ObjectName = c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (default)')))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded default-constraint 'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'constraint', c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (default)', 'wouldCreate'
        FROM #Columns c WITH (NOLOCK)
        WHERE RTRIM(ISNULL(c.[Default], '')) <> ''
          AND (NOT EXISTS (SELECT * FROM sys.default_constraints dc
                             WHERE dc.[parent_object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
                               AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(c.ColumnName))
               OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                           WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'constraint'
                             AND a.ObjectName = c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (default)'))

  -- A check whose definition changed is replaced here, not dropped by ModifiedTableQuench: the drop and the add run in
  -- one transaction with XACT_ABORT on, so rows the new definition refuses leave the old check in force and the deploy
  -- fails with the engine's error. Changes are found as ModifiedTableQuench found them. A check on a changing column was
  -- dropped there already (ALTER COLUMN needs it gone) and is added below as a missing one.
  RAISERROR('Replace Changed Check Constraints', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#CheckReplace') IS NOT NULL DROP TABLE #CheckReplace
  SELECT cc.[Schema], cc.[TableName], [LiveName] = ck.[name] COLLATE DATABASE_DEFAULT,
         [DropAudit] = CAST(cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName] AS NVARCHAR(4000)),
         [CreateAudit] = CAST(cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName] AS NVARCHAR(4000)),
         [AddSql] = CAST('ALTER TABLE ' + cc.[Schema] + '.' + cc.[TableName] + CASE WHEN ISNULL(cc.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName])) +
                         ' CHECK ' + CASE WHEN ISNULL(cc.[NotForReplication], 0) = 1 THEN 'NOT FOR REPLICATION ' ELSE '' END + '(' + cc.[Expression] + ');' AS NVARCHAR(MAX)),
         [Seq] = 0
    INTO #CheckReplace
    FROM #CheckConstraints cc WITH (NOLOCK)
    JOIN sys.check_constraints ck ON ck.[parent_object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                 AND ck.[name] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName])
    WHERE (SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]) <> SchemaSmith.fn_NormalizeCheckExpression(cc.[Expression])
           AND SchemaSmith.fn_ExpressionMapUnchanged(cc.[Schema], cc.[TableName], 'CHECK', ck.[name], 'expression', cc.[Expression], ck.[definition]) = 0)
       -- NOT FOR REPLICATION is create-time state: a declared change is a replace; an omitted one is left.
       OR ck.is_not_for_replication <> cc.[NotForReplication]
  INSERT #CheckReplace ([Schema], [TableName], [LiveName], [DropAudit], [CreateAudit], [AddSql], [Seq])
    SELECT c.[Schema], c.[TableName], ck.[name] COLLATE DATABASE_DEFAULT,
           c.[Schema] + '.' + c.[TableName] + '.' + ck.[name] COLLATE DATABASE_DEFAULT,
           c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (check)',
           'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ADD CHECK (' + c.[CheckExpression] + ');', 1
      FROM #Columns c WITH (NOLOCK)
      JOIN sys.check_constraints ck ON ck.[parent_object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
                                   AND ck.parent_column_id <> 0
                                   AND COL_NAME(ck.parent_object_id, ck.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
      WHERE RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
        AND SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]) <> SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
        AND SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'CHECK', ck.[name], 'expression', c.[CheckExpression], ck.[definition]) = 0
        AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                         WHERE cc.[Schema] = c.[Schema] AND cc.[TableName] = c.[TableName]
                           AND SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]) = ck.[name] COLLATE DATABASE_DEFAULT)
        -- Another check on the column already matches: this one is left over, and ModifiedTableQuench drops it.
        AND NOT EXISTS (SELECT * FROM sys.check_constraints ck2
                         WHERE ck2.[parent_object_id] = ck.[parent_object_id] AND ck2.parent_column_id = ck.parent_column_id
                           AND ck2.[object_id] <> ck.[object_id]
                           AND (SchemaSmith.fn_NormalizeCheckExpression(ck2.[definition]) = SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
                                OR SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'CHECK', ck2.[name], 'expression', c.[CheckExpression], ck2.[definition]) = 1))
  -- Several live checks on one column, none of them the declared one: the first is replaced by it and the others are
  -- only dropped, after every add, so the declared check is added once and a refusal stops before they go.
  ;WITH n AS (SELECT r.[Seq], [Nth] = ROW_NUMBER() OVER (PARTITION BY r.[CreateAudit] ORDER BY r.[LiveName])
                FROM #CheckReplace r WHERE r.[Seq] > 0)
  UPDATE n SET [Seq] = [Nth]
  UPDATE #CheckReplace SET [AddSql] = '', [CreateAudit] = NULL WHERE [Seq] > 1
  -- Under WhatIf a check on a changing column is still there; ModifiedTableQuench has previewed its drop, and the add
  -- below previews its re-creation.
  IF @WhatIf = 1
    DELETE r FROM #CheckReplace r
     WHERE EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                    WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'constraint'
                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') = REPLACE(REPLACE(r.[Schema] + '.' + r.[TableName] + '.' + r.[LiveName], '[', ''), ']', ''))
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Replacing check constraint ' + REPLACE(REPLACE(r.[DropAudit], '''', ''''''), '%', '%%') + ' in one transaction'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'SET XACT_ABORT ON;' + CHAR(13) + CHAR(10) + 'BEGIN TRANSACTION;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + r.[Schema] + '.' + r.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(r.[LiveName]) + ';' + CHAR(13) + CHAR(10) +
                                  r.[AddSql] + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''constraint'', N''' + REPLACE(r.[DropAudit], '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10) +
                                  CASE WHEN r.[CreateAudit] IS NULL THEN ''
                                       ELSE 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', N''' + REPLACE(r.[CreateAudit], '''', '''''') + ''', ''created'', ' +
                                            CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = r.[Schema] AND ot.[Name] = r.[TableName] AND ot.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');' + CHAR(13) + CHAR(10) END +
                                  'COMMIT TRANSACTION;' AS NVARCHAR(MAX))
                           FROM #CheckReplace r WITH (NOLOCK)
                           ORDER BY r.[Seq], r.[LiveName]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL
  -- A refusal rolls the drop back with the add. Inside this procedure's TRY the engine already dooms the transaction;
  -- XACT_ABORT makes that hold for any error and any caller. A SET inside EXEC lasts only for that batch.
  ELSE IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  RAISERROR('Add Missing Check Constraints', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding check constraint ' + REPLACE(REPLACE(cc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(cc.[ConstraintName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(cc.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(cc.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') +
                                  REPLACE(REPLACE(CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = cc.[Schema] AND ot.[Name] = cc.[TableName] AND ot.[Mode] <> 'OFF') THEN ' (not covered by OnlineApply)' ELSE '' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + cc.[Schema] + '.' + cc.[TableName] + CASE WHEN ISNULL(cc.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName])) +
                                  ' CHECK ' + CASE WHEN ISNULL(cc.[NotForReplication], 0) = 1 THEN 'NOT FOR REPLICATION ' ELSE '' END + '(' + cc.[Expression] + ');' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', N''' + REPLACE((cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' +
                                  CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = cc.[Schema] AND ot.[Name] = cc.[TableName] AND ot.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');' AS NVARCHAR(MAX))
                           FROM #CheckConstraints cc WITH (NOLOCK)
                           WHERE NOT EXISTS (SELECT *
                                               FROM sys.check_constraints sc
                                               WHERE sc.[parent_object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                                 AND sc.[name] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))
                              -- Under WhatIf a changed check was not really dropped, but the real run re-creates it. The drop
                              -- passes name it with its bare name, so the brackets are not compared.
                              OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                           WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'constraint'
                                                             AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '')
                                                               = REPLACE(REPLACE(cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName], '[', ''), ']', '')))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded check-constraint 'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'constraint', cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName], 'wouldCreate',
             CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = cc.[Schema] AND ot.[Name] = cc.[TableName] AND ot.[Mode] <> 'OFF') THEN 'notCovered' END
        FROM #CheckConstraints cc WITH (NOLOCK)
        WHERE NOT EXISTS (SELECT * FROM sys.check_constraints sc
                            WHERE sc.[parent_object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                              AND sc.[name] = SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]))
           OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                       WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'constraint'
                         AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '')
                           = REPLACE(REPLACE(cc.[Schema] + '.' + cc.[TableName] + '.' + cc.[ConstraintName], '[', ''), ']', ''))

  -- WhatIf audits of the replaces above, written after the missing-check pass, which reads 'wouldDrop' as missing.
  IF @WhatIf = 1
  BEGIN
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'constraint', r.[DropAudit], 'wouldDrop' FROM #CheckReplace r WITH (NOLOCK)
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'constraint', r.[CreateAudit], 'wouldCreate',
             CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = r.[Schema] AND ot.[Name] = r.[TableName] AND ot.[Mode] <> 'OFF') THEN 'notCovered' END
        FROM #CheckReplace r WITH (NOLOCK)
  END

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding check constrain to column ' + REPLACE(REPLACE(c.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[ColumnName], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE(CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = c.[Schema] AND ot.[Name] = c.[TableName] AND ot.[Mode] <> 'OFF') THEN ' (not covered by OnlineApply)' ELSE '' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ADD CHECK (' + c.[CheckExpression] + ');' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', ''' + REPLACE((c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (check)') COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' +
                                  CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables ot WITH (NOLOCK) WHERE ot.[Schema] = c.[Schema] AND ot.[Name] = c.[TableName] AND ot.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');' AS NVARCHAR(MAX))
                           FROM #Columns c WITH (NOLOCK)
                           WHERE RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
                             -- A check the package declares by name on the same column is its own entry, not this one.
                             AND NOT EXISTS (SELECT *
                                               FROM sys.check_constraints sc
                                               WHERE sc.[parent_object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName])
                                                 AND COL_NAME(sc.parent_object_id, sc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                                                 AND NOT EXISTS (SELECT * FROM #CheckConstraints cc WITH (NOLOCK)
                                                                  WHERE cc.[Schema] = c.[Schema] AND cc.[TableName] = c.[TableName]
                                                                    AND SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]) = sc.[name] COLLATE DATABASE_DEFAULT))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
  
  RAISERROR('Add Missing FullText Indexes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding fulltext index on ' + REPLACE(REPLACE(fi.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(fi.[TableName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(fi.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(fi.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'CREATE FULLTEXT INDEX ON ' + fi.[Schema] + '.' + fi.[TableName] + ' (' + [Columns] + ') KEY INDEX ' + [KeyIndex] + ' ON ' + [FullTextCatalog] +
                                  ' WITH CHANGE_TRACKING = ' + [ChangeTracking] +
                                  CASE WHEN RTRIM(ISNULL(fi.[StopList], '')) <> '' THEN ', STOPLIST = ' + [StopList] ELSE '' END + ';' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''fullTextIndex'', N''' + REPLACE((fi.[Schema] + '.' + fi.[TableName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');' AS NVARCHAR(MAX))
                           FROM #FullTextIndexes fi WITH (NOLOCK)
                           WHERE NOT EXISTS (SELECT * FROM sys.fulltext_indexes ft WHERE ft.[object_id] = OBJECT_ID(fi.[Schema] + '.' + fi.[TableName]))
                              -- Under WhatIf a changed full-text index was not really dropped, but the real run re-creates it.
                              OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                                           WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'fullTextIndex'
                                                             AND a.ObjectName = fi.[Schema] + '.' + fi.[TableName]))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- #363: WhatIf twin of the embedded 'fullTextIndex'/'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'fullTextIndex', fi.[Schema] + '.' + fi.[TableName], 'wouldCreate'
        FROM #FullTextIndexes fi WITH (NOLOCK)
        WHERE NOT EXISTS (SELECT * FROM sys.fulltext_indexes ft WHERE ft.[object_id] = OBJECT_ID(fi.[Schema] + '.' + fi.[TableName]))
           OR EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                       WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'fullTextIndex'
                         AND a.ObjectName = fi.[Schema] + '.' + fi.[TableName])

  -- The replaced indexes are done with, and a preview's list with the preview.
  DELETE p FROM SchemaSmith.PendingIndexSwaps p
   WHERE p.[SessionId] = CASE WHEN @WhatIf = 1 THEN @@SPID ELSE 0 END
     AND EXISTS (SELECT * FROM #Tables t WITH (NOLOCK)
                  WHERE SchemaSmith.fn_StripBracketWrapping(t.[Schema]) = p.[Schema] COLLATE DATABASE_DEFAULT AND SchemaSmith.fn_StripBracketWrapping(t.[Name]) = p.[TableName] COLLATE DATABASE_DEFAULT)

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
  DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'indexes and keys');
  RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH
