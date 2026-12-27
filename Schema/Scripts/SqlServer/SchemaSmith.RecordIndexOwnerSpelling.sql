-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- An index leaves with the package only when its recorded product is exactly this one. Names the undeclared indexes
-- recorded for another spelling of it, which stay, and rewrites the record of the declared ones, so that they leave when
-- a later package drops them. Reads the callers' work tables, after their index renames.
IF OBJECT_ID('SchemaSmith.RecordIndexOwnerSpelling', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RecordIndexOwnerSpelling
GO
CREATE PROCEDURE SchemaSmith.RecordIndexOwnerSpelling
  @ProductName NVARCHAR(200),
  @DropIndexesRemovedFromProduct BIT,
  @WhatIf BIT = 0
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_SQL NVARCHAR(MAX)

  IF @DropIndexesRemovedFromProduct = 1 AND EXISTS (SELECT 1 FROM #IndexesOfAnotherSpelling WITH (NOLOCK))
  BEGIN
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + 'RAISERROR(''  Kept index ' + REPLACE(REPLACE((o.[Schema] + '.' + o.TableName + '.' + QUOTENAME(o.IndexName)) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') +
                                    ': it is recorded for product [' + REPLACE(REPLACE(o.[Recorded], '''', ''''''), '%', '%%') + '], not [' + REPLACE(REPLACE(@ProductName, '''', ''''''), '%', '%%') +
                                    '], so leaving this package does not drop it. If it is this product''''s, drop it by hand.'', 10, 100) WITH NOWAIT;'
                             FROM #IndexesOfAnotherSpelling o WITH (NOLOCK)
                             WHERE EXISTS (SELECT 1 FROM sys.indexes si WHERE si.[object_id] = OBJECT_ID(o.[Schema] + '.' + o.TableName) AND si.[name] = o.IndexName COLLATE DATABASE_DEFAULT)
                               AND ISNULL((SELECT t.[DropIndexesRemovedFromProduct] FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = o.[Schema] AND t.[Name] = o.TableName), 1) = 1
                               AND NOT EXISTS (SELECT 1 FROM #IndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = o.[Schema] AND rn.[TableName] = o.TableName AND rn.[OldName] = o.IndexName)
                               AND NOT EXISTS (SELECT 1 FROM #XmlIndexRenames rn WITH (NOLOCK) WHERE rn.[Schema] = o.[Schema] AND rn.[TableName] = o.TableName AND rn.[OldName] = o.IndexName)
                             ORDER BY o.[Schema], o.TableName, o.IndexName
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  END

  -- Read live: a renamed index took its record along under its new name.
  RAISERROR('Correct ProductName extended property of indexes recorded in another spelling', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('EXEC sp_updateextendedproperty @name = N''ProductName'', @value = N''' + REPLACE(@ProductName, '''', '''''') + ''', ' +
                                                              '@level0type = N''Schema'', @level0name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(d.[Schema]), '''', '''''') + ''', ' +
                                                              '@level1type = N''Table'', @level1name = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(d.[TableName]), '''', '''''') + ''', ' +
                                                              '@level2type = N''Index'', @level2name = N''' + REPLACE(si.[name], '''', '''''') + ''';' AS NVARCHAR(MAX))
                           FROM (SELECT [Schema], [TableName], [IndexName] FROM #Indexes WITH (NOLOCK)
                                 UNION
                                 SELECT [Schema], [TableName], [IndexName] FROM #XmlIndexes WITH (NOLOCK)
                                 UNION
                                 SELECT [Schema], [TableName], [IndexName] FROM #SpatialIndexes WITH (NOLOCK)
                                 UNION
                                 SELECT [Schema], [TableName], [IndexName] FROM #JsonIndexes WITH (NOLOCK)) d
                           JOIN sys.indexes si ON si.[object_id] = OBJECT_ID(d.[Schema] + '.' + d.[TableName]) AND si.[name] = SchemaSmith.fn_StripBracketWrapping(d.[IndexName]) COLLATE DATABASE_DEFAULT
                           JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = si.[object_id] AND ep.minor_id = si.index_id AND ep.[name] = N'ProductName'
                           CROSS APPLY (SELECT [Recorded] = CONVERT(NVARCHAR(200), ep.[value]) COLLATE DATABASE_DEFAULT) r
                           WHERE (r.[Recorded] = @ProductName OR (DATALENGTH(r.[Recorded]) = 100 AND r.[Recorded] = LEFT(@ProductName, 50)))
                             AND CAST(r.[Recorded] AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400))
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
END
