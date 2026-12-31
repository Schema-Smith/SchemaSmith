-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ListWhatColumnChangesTakeOff', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ListWhatColumnChangesTakeOff
GO
-- Fills the caller's #ColumnPassObjects with each rule that comes off for a column change in #ColumnChanges and can go back
-- once the columns have changed: a unique index, an index the package does not declare, a foreign key and a check. [WholePass]
-- marks those that need the whole column pass in one transaction; a check on a column that is only altered has its own.
-- [Refuses] marks those that refuse a row.
-- Not on a computed column, which the indexes step adds, nor on one the package drops.
CREATE PROCEDURE SchemaSmith.ListWhatColumnChangesTakeOff
AS
BEGIN
  SET NOCOUNT ON
  DELETE #ColumnPassObjects
  INSERT #ColumnPassObjects ([Schema], [TableName], [Name], [WholePass], [Refuses])
  SELECT DISTINCT cc.[Schema], cc.[TableName], i.[name] COLLATE DATABASE_DEFAULT, 1, i.is_unique
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN sys.indexes i ON i.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND i.[type] IN (1, 2, 5, 6)
    LEFT JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
                                  AND COL_NAME(ic.[object_id], ic.column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT
    CROSS APPLY (SELECT [InFilter] = CASE WHEN i.filter_definition LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%' THEN 1 ELSE 0 END) f
   WHERE cc.[DefinitionChanged] = 1 AND cc.[DropOnly] = 0 AND cc.[ColumnScript] NOT LIKE 'AS (%'
     AND (ic.column_id IS NOT NULL OR f.[InFilter] = 1)
     AND (i.is_unique = 1
          OR NOT EXISTS (SELECT 1 FROM #Indexes d WITH (NOLOCK)
                          WHERE d.[Schema] = cc.[Schema] AND d.[TableName] = cc.[TableName] AND SchemaSmith.fn_StripBracketWrapping(d.[IndexName]) = i.[name] COLLATE DATABASE_DEFAULT))
     AND NOT (cc.[MustSwapColumn] = 0 AND cc.[MustDropAndRecreate] = 0 AND f.[InFilter] = 0 AND i.[type] IN (1, 2)
              AND EXISTS (SELECT 1 FROM SchemaSmith.fn_ColumnOnlyWidens(i.[object_id], cc.[ColumnName], cc.[ColumnScript]) w
                           WHERE w.[BecomesNullable] = 0 OR i.is_primary_key = 0))
  INSERT #ColumnPassObjects ([Schema], [TableName], [Name], [WholePass], [Refuses])
  SELECT DISTINCT cc.[Schema], cc.[TableName], fk.[name] COLLATE DATABASE_DEFAULT, 1, 1
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN sys.foreign_key_columns fc ON (fc.parent_object_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                        AND COL_NAME(fc.parent_object_id, fc.parent_column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT)
                                    OR (fc.referenced_object_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
                                        AND COL_NAME(fc.referenced_object_id, fc.referenced_column_id) = SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) COLLATE DATABASE_DEFAULT)
    JOIN sys.foreign_keys fk ON fk.[object_id] = fc.constraint_object_id
   WHERE cc.[DefinitionChanged] = 1 AND cc.[DropOnly] = 0 AND cc.[ColumnScript] NOT LIKE 'AS (%'
  INSERT #ColumnPassObjects ([Schema], [TableName], [Name], [WholePass], [Refuses])
  SELECT cc.[Schema], cc.[TableName], ck.[name] COLLATE DATABASE_DEFAULT, MAX(CASE WHEN cc.[MustSwapColumn] = 1 OR cc.[MustDropAndRecreate] = 1 THEN 1 ELSE 0 END), 1
    FROM #ColumnChanges cc WITH (NOLOCK)
    JOIN sys.check_constraints ck ON ck.parent_object_id = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName])
   WHERE cc.[DefinitionChanged] = 1 AND cc.[DropOnly] = 0 AND cc.[ColumnScript] NOT LIKE 'AS (%'
     AND ck.[definition] LIKE '%' + REPLACE(REPLACE(REPLACE(QUOTENAME(SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])), '[', '[[]'), '%', '[%]'), '_', '[_]') + '%'
   GROUP BY cc.[Schema], cc.[TableName], ck.[name]
END
