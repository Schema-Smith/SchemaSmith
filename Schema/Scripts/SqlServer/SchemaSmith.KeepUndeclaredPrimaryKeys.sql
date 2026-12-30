-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.KeepUndeclaredPrimaryKeys', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.KeepUndeclaredPrimaryKeys
GO
-- A primary key a table's declaration leaves out is kept, with a warning: it leaves the caller's #IndexesRemovedFromProduct and
-- #ExistingIndexes, which every drop by absence reads, and is listed in #KeptPrimaryKeys. A table that declares another
-- primary key, or an index under the key's own name, has said what it wants. Only a key the run would otherwise drop is named:
-- one the product owns, or any under DropUnknownIndexes. The caller creates #KeptPrimaryKeys.
CREATE PROCEDURE SchemaSmith.KeepUndeclaredPrimaryKeys
  @DropUnknownIndexes BIT
AS
BEGIN
  SET NOCOUNT ON
  IF NOT EXISTS (SELECT 1 FROM #KeptPrimaryKeys)
  BEGIN
    INSERT #KeptPrimaryKeys ([Schema], [TableName], [IndexName])
      SELECT t.[Schema], t.[Name], si.[name]
        FROM #Tables t WITH (NOLOCK)
        JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name]) AND si.is_primary_key = 1
        WHERE NOT EXISTS (SELECT 1 FROM #Indexes i WITH (NOLOCK)
                           WHERE i.[Schema] = t.[Schema] AND i.[TableName] = t.[Name]
                             AND (i.[PrimaryKey] = 1 OR SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = si.[name] COLLATE DATABASE_DEFAULT))
          AND (@DropUnknownIndexes = 1
               OR EXISTS (SELECT 1 FROM #IndexesRemovedFromProduct ir WITH (NOLOCK)
                           WHERE ir.[Schema] = t.[Schema] AND ir.[TableName] = t.[Name] AND SchemaSmith.fn_StripBracketWrapping(ir.[IndexName]) = si.[name] COLLATE DATABASE_DEFAULT))
    DECLARE @v_SQL NVARCHAR(MAX) = (SELECT 'RAISERROR(''  WARNING: Kept primary key ' + REPLACE(REPLACE(k.[Schema] + '.' + k.[TableName] + '.' + QUOTENAME(k.[IndexName]), '''', ''''''), '%', '%%') +
                                           ': the package does not declare it. An entry in Indexes with "PrimaryKey": true declares it; to remove it, drop it in a script'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                                      FROM #KeptPrimaryKeys k
                                      ORDER BY k.[Schema], k.[TableName]
                                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)
    DECLARE @v_Displaced NVARCHAR(MAX) =
      STUFF((SELECT DISTINCT ', ' + i.[Schema] + '.' + i.[TableName] + '.' + i.[IndexName] + ' (' + QUOTENAME(k.[IndexName]) + ')'
               FROM #KeptPrimaryKeys k
               JOIN #Indexes i WITH (NOLOCK) ON i.[Schema] = k.[Schema] AND i.[TableName] = k.[TableName] AND i.[Clustered] = 1
               JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(k.[Schema] + '.' + k.[TableName]) AND si.[name] = k.[IndexName] COLLATE DATABASE_DEFAULT AND si.[type] = 1
               FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_Displaced IS NOT NULL
      RAISERROR('A declared clustered index would replace a clustered primary key the package does not declare: %s. Declare the primary key as it should be, or drop it in a Before script. Nothing has been changed.', 16, 1, @v_Displaced)
  END
  IF OBJECT_ID('tempdb..#IndexesRemovedFromProduct') IS NOT NULL
    DELETE ir
      FROM #IndexesRemovedFromProduct ir
      JOIN #KeptPrimaryKeys k ON k.[Schema] = ir.[Schema] AND k.[TableName] = ir.[TableName] AND k.[IndexName] = SchemaSmith.fn_StripBracketWrapping(ir.[IndexName])
  IF OBJECT_ID('tempdb..#ExistingIndexes') IS NOT NULL
    DELETE ei
      FROM #ExistingIndexes ei
      JOIN #KeptPrimaryKeys k ON k.[Schema] = ei.[xSchema] AND k.[TableName] = ei.[xTableName] AND k.[IndexName] = ei.[xIndexName]
END
