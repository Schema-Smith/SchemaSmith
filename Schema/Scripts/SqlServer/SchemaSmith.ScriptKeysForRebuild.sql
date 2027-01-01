-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ScriptKeysForRebuild', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ScriptKeysForRebuild
GO
-- Writes into @Script the statements that give the table a rebuild puts in place the rules the old one has: its primary key,
-- unique constraints and unique indexes, its checks and its own foreign keys, each as it is now. The later steps then find
-- them there, and a declared change or removal of one is theirs to make. A clustered index that is not unique comes along,
-- so that the others are not built twice. The foreign keys that come along are listed in the caller's #RebuildCarriedForeignKeys.
-- One is left out when a column it reads goes, or when such a column changes and the package does not declare the rule as it
-- is: the old rule could refuse the new values. A foreign key is left out when any of its columns changes, because the other
-- end may not have changed yet.
CREATE PROCEDURE SchemaSmith.ScriptKeysForRebuild
  @ObjectId INT, @SchemaBr NVARCHAR(300), @TableBr NVARCHAR(300), @Script NVARCHAR(MAX) OUTPUT
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_Table NVARCHAR(600) = @SchemaBr + '.' + @TableBr, @v_CrLf NCHAR(2) = CHAR(13) + CHAR(10)
  SET @Script = ''

  -- The live columns: [Gone] is not on the new table, [Changed] is there with another definition.
  IF OBJECT_ID('tempdb..#RebuildKeyColumns') IS NOT NULL DROP TABLE #RebuildKeyColumns
  SELECT [ColumnId] = lc.column_id, [Name] = lc.[name] COLLATE DATABASE_DEFAULT,
         [Pattern] = '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(lc.[name]), '[', '[[]'), '%', '[%]'), '_', '[_]') COLLATE DATABASE_DEFAULT + '%',
         [Gone] = CAST(CASE WHEN EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                          WHERE c.[Schema] = @SchemaBr AND c.[TableName] = @TableBr
                                            AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = lc.[name] COLLATE DATABASE_DEFAULT) THEN 0 ELSE 1 END AS BIT),
         [Changed] = CAST(0 AS BIT)
    INTO #RebuildKeyColumns
    FROM sys.columns lc
   WHERE lc.[object_id] = @ObjectId
  IF OBJECT_ID('tempdb..#ColumnChanges') IS NOT NULL
    UPDATE k SET [Changed] = 1
      FROM #RebuildKeyColumns k
     WHERE EXISTS (SELECT 1 FROM #ColumnChanges cc WITH (NOLOCK)
                    WHERE cc.[Schema] = @SchemaBr AND cc.[TableName] = @TableBr AND cc.[DefinitionChanged] = 1
                      AND SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) = k.[Name])

  IF OBJECT_ID('tempdb..#LiveIndexScripts') IS NOT NULL DROP TABLE #LiveIndexScripts
  CREATE TABLE #LiveIndexScripts ([ObjectId] INT NOT NULL, [IndexId] INT NOT NULL, [TargetTable] NVARCHAR(600) COLLATE DATABASE_DEFAULT NULL, [Online] BIT NOT NULL,
                                  [BesideTable] BIT NOT NULL DEFAULT 0, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL)
  INSERT #LiveIndexScripts ([ObjectId], [IndexId], [Online], [BesideTable])
  SELECT i.[object_id], i.index_id, 0, CASE WHEN i.data_space_id = (SELECT h.data_space_id FROM sys.indexes h WHERE h.[object_id] = @ObjectId AND h.index_id < 2) THEN 1 ELSE 0 END
    FROM sys.indexes i
    CROSS APPLY (SELECT [Gone] = MAX(CAST(k.[Gone] AS INT)), [Changed] = MAX(CAST(k.[Changed] AS INT))
                   FROM #RebuildKeyColumns k
                  WHERE EXISTS (SELECT 1 FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.column_id = k.[ColumnId])
                     OR i.filter_definition COLLATE DATABASE_DEFAULT LIKE k.[Pattern]) r
    CROSS APPLY (SELECT [Columns] = STUFF((SELECT ',' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                                             FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                                            ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') COLLATE DATABASE_DEFAULT) c
   WHERE i.[object_id] = @ObjectId AND i.[type] IN (1, 2) AND (i.is_unique = 1 OR i.[type] = 1) AND i.is_hypothetical = 0
     AND r.[Gone] = 0
     AND (r.[Changed] = 0
          OR (OBJECT_ID('tempdb..#Indexes') IS NOT NULL
              AND EXISTS (SELECT 1 FROM #Indexes d WITH (NOLOCK)
                           WHERE d.[Schema] = @SchemaBr AND d.[TableName] = @TableBr AND SchemaSmith.fn_StripBracketWrapping(d.[IndexName]) = i.[name] COLLATE DATABASE_DEFAULT
                             AND d.[IndexColumns] = c.[Columns]
                             AND ISNULL(SchemaSmith.fn_NormalizeCheckExpression(NULLIF(RTRIM(d.[FilterExpression]), '')), '') = ISNULL(SchemaSmith.fn_NormalizeCheckExpression(i.filter_definition), ''))))
  EXEC SchemaSmith.ScriptLiveIndexes
  SELECT @Script = @Script + ISNULL((SELECT s.[CreateSql] FROM #LiveIndexScripts s JOIN sys.indexes i ON i.[object_id] = s.[ObjectId] AND i.index_id = s.[IndexId]
                                      ORDER BY i.[type], i.index_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')

  -- A check SQL Server named is added without a name, as the check of a column is, unless it is disabled.
  SELECT @Script = @Script + ISNULL((
    SELECT 'ALTER TABLE ' + @v_Table + CASE WHEN ck.is_not_trusted = 1 THEN ' WITH NOCHECK' ELSE '' END + ' ADD ' +
           CASE WHEN ck.is_system_named = 1 AND ck.is_disabled = 0 THEN '' ELSE 'CONSTRAINT ' + QUOTENAME(ck.[name]) + ' ' END +
           'CHECK ' + CASE WHEN ck.is_not_for_replication = 1 THEN 'NOT FOR REPLICATION ' ELSE '' END + '(' + ck.[definition] + ');' + @v_CrLf +
           CASE WHEN ck.is_disabled = 1 THEN 'ALTER TABLE ' + @v_Table + ' NOCHECK CONSTRAINT ' + QUOTENAME(ck.[name]) + ';' + @v_CrLf ELSE '' END
      FROM sys.check_constraints ck
     WHERE ck.parent_object_id = @ObjectId
       AND NOT EXISTS (SELECT 1 FROM #RebuildKeyColumns k WHERE k.[Gone] = 1 AND ck.[definition] COLLATE DATABASE_DEFAULT LIKE k.[Pattern])
       AND (NOT EXISTS (SELECT 1 FROM #RebuildKeyColumns k WHERE k.[Changed] = 1 AND ck.[definition] COLLATE DATABASE_DEFAULT LIKE k.[Pattern])
            OR EXISTS (SELECT 1 FROM #CheckConstraints d WITH (NOLOCK)
                        WHERE d.[Schema] = @SchemaBr AND d.[TableName] = @TableBr AND SchemaSmith.fn_StripBracketWrapping(d.[ConstraintName]) = ck.[name] COLLATE DATABASE_DEFAULT
                          AND SchemaSmith.fn_NormalizeCheckExpression(d.[Expression]) = SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]))
            OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                        WHERE c.[Schema] = @SchemaBr AND c.[TableName] = @TableBr AND RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
                          AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = COL_NAME(ck.parent_object_id, ck.parent_column_id) COLLATE DATABASE_DEFAULT
                          AND SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression]) = SchemaSmith.fn_NormalizeCheckExpression(ck.[definition])))
     ORDER BY ck.[object_id] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')

  -- One that references the table itself needs the key it references to come along too.
  INSERT #RebuildCarriedForeignKeys ([ObjectId])
  SELECT fk.[object_id]
    FROM sys.foreign_keys fk
   WHERE fk.parent_object_id = @ObjectId
     AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns fc
                       JOIN #RebuildKeyColumns k ON k.[ColumnId] = fc.parent_column_id OR (fc.referenced_object_id = @ObjectId AND k.[ColumnId] = fc.referenced_column_id)
                      WHERE fc.constraint_object_id = fk.[object_id] AND (k.[Gone] = 1 OR k.[Changed] = 1))
     AND (fk.referenced_object_id <> @ObjectId OR EXISTS (SELECT 1 FROM #LiveIndexScripts s WHERE s.[IndexId] = fk.key_index_id))
  SELECT @Script = @Script + ISNULL((
    SELECT 'ALTER TABLE ' + @v_Table + ' WITH ' + CASE WHEN fk.is_not_trusted = 1 THEN 'NOCHECK' ELSE 'CHECK' END + ' ADD CONSTRAINT ' + QUOTENAME(fk.[name]) + ' FOREIGN KEY (' +
           STUFF((SELECT ', ' + QUOTENAME(COL_NAME(fc.parent_object_id, fc.parent_column_id)) FROM sys.foreign_key_columns fc
                   WHERE fc.constraint_object_id = fk.[object_id] ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') + ') REFERENCES ' +
           QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.referenced_object_id)) + ' (' +
           STUFF((SELECT ', ' + QUOTENAME(COL_NAME(fc.referenced_object_id, fc.referenced_column_id)) FROM sys.foreign_key_columns fc
                   WHERE fc.constraint_object_id = fk.[object_id] ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') +
           ') ON DELETE ' + REPLACE(fk.delete_referential_action_desc, '_', ' ') + ' ON UPDATE ' + REPLACE(fk.update_referential_action_desc, '_', ' ') +
           CASE WHEN fk.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' + @v_CrLf +
           CASE WHEN fk.is_disabled = 1 THEN 'ALTER TABLE ' + @v_Table + ' NOCHECK CONSTRAINT ' + QUOTENAME(fk.[name]) + ';' + @v_CrLf ELSE '' END
      FROM sys.foreign_keys fk
      JOIN #RebuildCarriedForeignKeys r ON r.[ObjectId] = fk.[object_id]
     ORDER BY fk.[object_id] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')
  SET @Script = NULLIF(@Script, '')
END
