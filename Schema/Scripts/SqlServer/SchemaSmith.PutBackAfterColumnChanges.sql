-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.PutBackAfterColumnChanges', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.PutBackAfterColumnChanges
GO
-- Puts back what the column pass took off its tables, before the pass's transaction commits (@OneTransaction = 1): the keys
-- and indexes of #ColumnPassIndexes as they were, the checks as declared, and the foreign keys of #ColumnPassForeignKeys as
-- they were. The later steps then find them there, and a declared change of one is theirs to make. Without the transaction
-- only an index the package does not declare comes back here; the later steps make the rest. A preview lists those indexes.
CREATE PROCEDURE SchemaSmith.PutBackAfterColumnChanges
  @WhatIf BIT, @OneTransaction BIT
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_SQL NVARCHAR(MAX)
  DECLARE @c_Reason NVARCHAR(400) = 'it goes back in the transaction of the column changes, which holds the table'

  IF EXISTS (SELECT 1 FROM #ColumnPassIndexes)
  BEGIN
    RAISERROR('Put Back Keys And Indexes Taken Off For Column Changes', 10, 100) WITH NOWAIT
    SELECT @v_SQL = (SELECT 'RAISERROR(''  Creating ' + REPLACE(REPLACE(p.[Kind] + ' ' + p.[Schema] + '.' + p.[TableName] + '.' + QUOTENAME(p.[IndexName]), '''', ''''''), '%', '%%') +
                            CASE WHEN p.[Online] = 1 THEN ' (online)' WHEN m.[Mode] IS NOT NULL THEN ' (offline: ' + @c_Reason + ')' ELSE '' END + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                            p.[CreateSql] +
                            -- The indexes step replaces a changed key and counts that, so its way off and back here is not counted.
                            CASE WHEN p.[Changed] = 1
                                 THEN 'DELETE SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ObjectType = ''' + REPLACE(p.[Kind], '''', '''''') + ''' AND ActionType = ''dropped'' AND ObjectName = N''' + REPLACE(p.[Schema] + '.' + p.[TableName] + '.' + QUOTENAME(p.[IndexName]), '''', '''''') + ''';' + CHAR(13) + CHAR(10) +
                                      'INSERT SchemaSmith.PendingIndexSwaps ([SessionId], [Schema], [TableName], [IndexName]) VALUES (0, N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(p.[Schema]), '''', '''''') + ''', N''' +
                                      REPLACE(SchemaSmith.fn_StripBracketWrapping(p.[TableName]), '''', '''''') + ''', N''' + REPLACE(p.[IndexName], '''', '''''') + ''');' + CHAR(13) + CHAR(10)
                                 ELSE 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ' + CASE WHEN p.[Kind] = 'constraint' THEN '''constraint''' ELSE '''index''' END + ', N''' + REPLACE(p.[Schema] + '.' + p.[TableName] + '.' + QUOTENAME(p.[IndexName]), '''', '''''') + ''', ''created'', ' +
                                      CASE WHEN p.[Online] = 1 THEN '''online''' WHEN m.[Mode] IS NOT NULL THEN '''unavailable''' ELSE 'NULL' END + ');' + CHAR(13) + CHAR(10) END
                       FROM #ColumnPassIndexes p WITH (NOLOCK)
                       LEFT JOIN #OnlineTables m WITH (NOLOCK) ON m.[Schema] = p.[Schema] AND m.[Name] = p.[TableName] AND m.[Mode] <> 'OFF'
                      WHERE p.[LostBecause] IS NULL AND (p.[Declared] = 0 OR (@OneTransaction = 1 AND @WhatIf = 0))
                      ORDER BY p.[Schema], p.[TableName], p.[IsClustered] DESC, p.[IndexName]
                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
    SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: ' + REPLACE(REPLACE(p.[Kind] + ' ' + p.[Schema] + '.' + p.[TableName] + '.' + QUOTENAME(p.[IndexName]), '''', ''''''), '%', '%%') +
                            CASE WHEN @WhatIf = 1 THEN ' would be dropped and not made' ELSE ' was dropped and is not made' END + ' again: the package does not declare it, and ' + REPLACE(REPLACE(p.[LostBecause], '''', ''''''), '%', '%%') +
                            '. Declare it in the package, or make it again by hand.'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                       FROM #ColumnPassIndexes p WITH (NOLOCK)
                      WHERE p.[LostBecause] IS NOT NULL
                      ORDER BY p.[Schema], p.[TableName], p.[IndexName]
                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END
  IF @OneTransaction = 0 OR @WhatIf = 1 RETURN

  -- A check that reads a column the indexes step has yet to add waits for it there.
  IF OBJECT_ID('tempdb..#ColumnPassAbsent') IS NOT NULL DROP TABLE #ColumnPassAbsent
  SELECT c.[Schema], c.[TableName], [Name] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
    INTO #ColumnPassAbsent
    FROM #Columns c WITH (NOLOCK)
   WHERE EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK) WHERE fc.[InUnit] = 0 AND fc.[Schema] = c.[Schema] AND fc.[TableName] = c.[TableName])
     AND COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName]), SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), 'ColumnId') IS NULL
  SELECT @v_SQL = (SELECT 'RAISERROR(''  Adding check constraint ' + REPLACE(REPLACE(k.[Label], '''', ''''''), '%', '%%') + CASE WHEN m.[Mode] IS NOT NULL THEN ' (not covered by OnlineApply)' ELSE '' END + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                          k.[AddSql] + CHAR(13) + CHAR(10) +
                          'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''constraint'', N''' + REPLACE(k.[Label], '''', '''''') + ''', ''created'', ' +
                          CASE WHEN m.[Mode] IS NOT NULL THEN '''notCovered''' ELSE 'NULL' END + ');' + CHAR(13) + CHAR(10)
                     FROM (SELECT ck.[Schema], ck.[TableName], [Expression] = ck.[Expression], [Label] = ck.[Schema] + '.' + ck.[TableName] + '.' + ck.[ConstraintName],
                                  [AddSql] = 'ALTER TABLE ' + ck.[Schema] + '.' + ck.[TableName] + CASE WHEN ISNULL(ck.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' +
                                             QUOTENAME(SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName])) + ' CHECK ' + CASE WHEN ISNULL(ck.[NotForReplication], 0) = 1 THEN 'NOT FOR REPLICATION ' ELSE '' END + '(' + ck.[Expression] + ');'
                             FROM #CheckConstraints ck WITH (NOLOCK)
                            WHERE OBJECT_ID(ck.[Schema] + '.' + QUOTENAME(SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]))) IS NULL
                              AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                                           WHERE fc.[InUnit] = 0 AND fc.[Schema] = ck.[Schema] AND fc.[TableName] = ck.[TableName]
                                             AND fc.[CheckName] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]))
                           UNION ALL
                           SELECT c.[Schema], c.[TableName], c.[CheckExpression], c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ' (check)',
                                  'ALTER TABLE ' + c.[Schema] + '.' + c.[TableName] + ' ADD CHECK (' + c.[CheckExpression] + ');'
                             FROM #Columns c WITH (NOLOCK)
                            WHERE RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
                              AND EXISTS (SELECT 1 FROM #ChecksToDropForChanges fc WITH (NOLOCK)
                                           WHERE fc.[InUnit] = 0 AND fc.[Schema] = c.[Schema] AND fc.[TableName] = c.[TableName]
                                             AND fc.[CheckColumn] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                                             AND NOT EXISTS (SELECT 1 FROM #CheckConstraints ck WITH (NOLOCK)
                                                              WHERE ck.[Schema] = fc.[Schema] AND ck.[TableName] = fc.[TableName]
                                                                AND SchemaSmith.fn_StripBracketWrapping(ck.[ConstraintName]) = fc.[CheckName] COLLATE DATABASE_DEFAULT))) k
                     LEFT JOIN #OnlineTables m WITH (NOLOCK) ON m.[Schema] = k.[Schema] AND m.[Name] = k.[TableName] AND m.[Mode] <> 'OFF'
                    WHERE NOT EXISTS (SELECT 1 FROM #ColumnPassAbsent a
                                       WHERE a.[Schema] = k.[Schema] AND a.[TableName] = k.[TableName] AND CHARINDEX(a.[Name], k.[Expression]) > 0)
                    ORDER BY k.[Label]
                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
  IF @v_SQL IS NOT NULL
  BEGIN
    RAISERROR('Put Back Check Constraints Taken Off For Column Changes', 10, 100) WITH NOWAIT
    EXEC(@v_SQL)
  END

  -- A foreign key goes back only where SQL Server takes it now: both ends of one type, and a key to reference. One that does
  -- not, or whose declared form differs, stays recorded for ForeignKeyQuench.
  IF NOT EXISTS (SELECT 1 FROM #ColumnPassForeignKeys) RETURN
  IF OBJECT_ID('tempdb..#ColumnPassKeyColumns') IS NOT NULL DROP TABLE #ColumnPassKeyColumns
  SELECT s.[ChildSchema], s.[ChildTable], s.[KeyName], [Ordinal] = x.[n].value('@i', 'INT'), [ChildColumn] = x.[n].value('.', 'NVARCHAR(128)') COLLATE DATABASE_DEFAULT,
         [ChildId] = OBJECT_ID(QUOTENAME(s.[ChildSchema]) + '.' + QUOTENAME(s.[ChildTable])), [ParentId] = OBJECT_ID(QUOTENAME(s.[ParentSchema]) + '.' + QUOTENAME(s.[ParentTable])),
         [ParentColumn] = CAST(NULL AS NVARCHAR(128)) COLLATE DATABASE_DEFAULT
    INTO #ColumnPassKeyColumns
    FROM SchemaSmith.RebuildSetAsideForeignKeys s
    JOIN #ColumnPassForeignKeys p ON p.[ChildSchema] = s.[ChildSchema] COLLATE DATABASE_DEFAULT AND p.[ChildTable] = s.[ChildTable] COLLATE DATABASE_DEFAULT AND p.[KeyName] = s.[KeyName] COLLATE DATABASE_DEFAULT
    CROSS APPLY (SELECT [Names] = CAST(s.[ChildColumnNames] AS XML)) d
    CROSS APPLY d.[Names].nodes('/c') x([n])
  UPDATE k SET [ParentColumn] = x.[n].value('.', 'NVARCHAR(128)')
    FROM #ColumnPassKeyColumns k
    JOIN SchemaSmith.RebuildSetAsideForeignKeys s ON s.[ChildSchema] = k.[ChildSchema] AND s.[ChildTable] = k.[ChildTable] AND s.[KeyName] = k.[KeyName]
    CROSS APPLY (SELECT [Names] = CAST(s.[ReferencedColumnNames] AS XML)) d
    CROSS APPLY d.[Names].nodes('/c') x([n])
   WHERE x.[n].value('@i', 'INT') = k.[Ordinal]
  IF OBJECT_ID('tempdb..#ColumnPassKeysBack') IS NOT NULL DROP TABLE #ColumnPassKeysBack
  SELECT s.[ChildSchema], s.[ChildTable], s.[KeyName], t.[Child], [Definition] = t.[Definition], s.[WasTrusted], s.[WasEnabled]
    INTO #ColumnPassKeysBack
    FROM SchemaSmith.RebuildSetAsideForeignKeys s
    JOIN #ColumnPassForeignKeys p ON p.[ChildSchema] = s.[ChildSchema] COLLATE DATABASE_DEFAULT AND p.[ChildTable] = s.[ChildTable] COLLATE DATABASE_DEFAULT AND p.[KeyName] = s.[KeyName] COLLATE DATABASE_DEFAULT
    CROSS APPLY (SELECT [Child] = QUOTENAME(s.[ChildSchema]) + '.' + QUOTENAME(s.[ChildTable]),
                        [Definition] = CAST('(' + STUFF((SELECT ',' + QUOTENAME(k.[ChildColumn]) FROM #ColumnPassKeyColumns k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName]
                                                          ORDER BY k.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ') REFERENCES ' +
                                            QUOTENAME(s.[ParentSchema]) + '.' + QUOTENAME(s.[ParentTable]) + ' (' +
                                            STUFF((SELECT ',' + QUOTENAME(k.[ParentColumn]) FROM #ColumnPassKeyColumns k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName]
                                                    ORDER BY k.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') +
                                            ') ON DELETE ' + s.[DeleteAction] + ' ON UPDATE ' + s.[UpdateAction] + CASE WHEN s.[NotForReplication] = 1 THEN ' NOT FOR REPLICATION' ELSE '' END AS NVARCHAR(MAX)) COLLATE DATABASE_DEFAULT) t
   WHERE OBJECT_ID(QUOTENAME(s.[ChildSchema]) + '.' + QUOTENAME(s.[KeyName])) IS NULL
     AND NOT EXISTS (SELECT 1 FROM #ColumnPassKeyColumns k
                       LEFT JOIN sys.columns c ON c.[object_id] = k.[ChildId] AND c.[name] = k.[ChildColumn] COLLATE DATABASE_DEFAULT
                       LEFT JOIN sys.columns r ON r.[object_id] = k.[ParentId] AND r.[name] = k.[ParentColumn] COLLATE DATABASE_DEFAULT
                      WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName]
                        AND (c.column_id IS NULL OR r.column_id IS NULL OR c.system_type_id <> r.system_type_id OR c.max_length <> r.max_length OR c.[precision] <> r.[precision] OR c.scale <> r.scale
                             OR ISNULL(c.collation_name, '') <> ISNULL(r.collation_name, '')))
     AND EXISTS (SELECT 1 FROM sys.indexes i
                  WHERE i.[object_id] = OBJECT_ID(QUOTENAME(s.[ParentSchema]) + '.' + QUOTENAME(s.[ParentTable])) AND i.is_unique = 1 AND i.has_filter = 0 AND i.is_disabled = 0
                    AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic
                                     WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                                       AND NOT EXISTS (SELECT 1 FROM #ColumnPassKeyColumns k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName]
                                                          AND k.[ParentColumn] = COL_NAME(ic.[object_id], ic.column_id) COLLATE DATABASE_DEFAULT))
                    AND (SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.key_ordinal > 0)
                        = (SELECT COUNT(*) FROM #ColumnPassKeyColumns k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName]))
     AND NOT EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                      WHERE f.[Schema] = QUOTENAME(s.[ChildSchema]) COLLATE DATABASE_DEFAULT AND f.[TableName] = QUOTENAME(s.[ChildTable]) COLLATE DATABASE_DEFAULT
                        AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = s.[KeyName] COLLATE DATABASE_DEFAULT
                        AND t.[Definition] <> '(' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ') ON DELETE ' + f.[DeleteAction] + ' ON UPDATE ' + f.[UpdateAction] +
                                              CASE WHEN ISNULL(f.[NotForReplication], s.[NotForReplication]) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END)
  IF NOT EXISTS (SELECT 1 FROM #ColumnPassKeysBack) RETURN
  RAISERROR('Put Back Foreign Keys Taken Off For Column Changes', 10, 100) WITH NOWAIT
  SELECT @v_SQL = (SELECT 'RAISERROR(''  Adding foreign key ' + REPLACE(REPLACE(b.[Child] + '.' + QUOTENAME(b.[KeyName]), '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                          'ALTER TABLE ' + b.[Child] + ' WITH ' + CASE WHEN b.[WasTrusted] = 1 THEN 'CHECK' ELSE 'NOCHECK' END + ' ADD CONSTRAINT ' + QUOTENAME(b.[KeyName]) + ' FOREIGN KEY ' + b.[Definition] + ';' + CHAR(13) + CHAR(10) +
                          CASE WHEN b.[WasEnabled] = 0 THEN 'ALTER TABLE ' + b.[Child] + ' NOCHECK CONSTRAINT ' + QUOTENAME(b.[KeyName]) + ';' + CHAR(13) + CHAR(10) ELSE '' END +
                          'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE(b.[Child] + '.' + QUOTENAME(b.[KeyName]), '''', '''''') + ''', ''created'', ' +
                          CASE WHEN EXISTS (SELECT 1 FROM #OnlineTables m WITH (NOLOCK) WHERE m.[Schema] + '.' + m.[Name] = b.[Child] AND m.[Mode] <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END + ');' + CHAR(13) + CHAR(10)
                     FROM #ColumnPassKeysBack b
                    ORDER BY b.[Child], b.[KeyName]
                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
  EXEC(@v_SQL)
  DELETE s FROM SchemaSmith.RebuildSetAsideForeignKeys s
    JOIN #ColumnPassKeysBack b ON b.[ChildSchema] = s.[ChildSchema] AND b.[ChildTable] = s.[ChildTable] AND b.[KeyName] = s.[KeyName]
  DELETE m FROM #SchemaSmithSetAsideThisRun m
    JOIN #ColumnPassKeysBack b ON b.[ChildSchema] = m.[ChildSchema] COLLATE DATABASE_DEFAULT AND b.[ChildTable] = m.[ChildTable] COLLATE DATABASE_DEFAULT AND b.[KeyName] = m.[KeyName] COLLATE DATABASE_DEFAULT
END
