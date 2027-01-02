-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Refuses a run that declares a table another product owns. Called before MissingTableAndColumnQuench, which renames
-- and adds columns, so a refusal leaves the owner's table as it was. A table's owner is its ProductName extended
-- property, or the ProductOwnership row a memory-optimized table carries in its place. A row whose table is gone (dropped
-- by hand) refuses nothing: MissingTableAndColumnQuench clears it ahead of the create.
IF OBJECT_ID('SchemaSmith.ValidateTableOwnership', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ValidateTableOwnership
GO
CREATE PROCEDURE SchemaSmith.ValidateTableOwnership
  @ProductName NVARCHAR(200),
  @WhatIf BIT = 0
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_SQL NVARCHAR(MAX) = ''

  RAISERROR('Validate Table Ownership', 10, 100) WITH NOWAIT
  CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
  INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
    SELECT t.[Schema], '', t.[OldName], t.[Name], 1, CASE WHEN OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL THEN 0 ELSE 1 END
      FROM #Tables t WITH (NOLOCK)
      WHERE OBJECT_ID(t.[Schema] + '.' + t.[OldName], 'U') IS NOT NULL
  IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
  IF OBJECT_ID('tempdb..#ForeignOwners') IS NOT NULL DROP TABLE #ForeignOwners
  SELECT t.[Schema], tgt.[Name], o.[Owner]
    INTO #ForeignOwners
    FROM #Tables t WITH (NOLOCK)
    -- A table declared under a new name is still the old one until the rename.
    CROSS APPLY (SELECT [Name] = ISNULL((SELECT TOP 1 r.[OldName] FROM #RenamePlan r WHERE r.[Schema] = t.[Schema] AND r.[Name] = t.[Name]), t.[Name])) tgt
    CROSS APPLY (SELECT CONVERT(NVARCHAR(200), ep.[value]) COLLATE DATABASE_DEFAULT AS [Owner]
                   FROM sys.extended_properties ep
                   WHERE ep.class = 1
                     AND ep.minor_id = 0
                     AND ep.major_id = OBJECT_ID(t.[Schema] + '.' + tgt.[Name])
                     AND ep.[name] = 'ProductName'
                 UNION ALL
                 SELECT po.[ProductName] COLLATE DATABASE_DEFAULT
                   FROM SchemaSmith.ProductOwnership po
                   WHERE po.[IndexName] = ''
                     AND po.[Schema] COLLATE DATABASE_DEFAULT = t.[Schema]
                     AND QUOTENAME(po.[TableName]) COLLATE DATABASE_DEFAULT = tgt.[Name]
                     AND OBJECT_ID(t.[Schema] + '.' + tgt.[Name]) IS NOT NULL) o
    WHERE o.[Owner] <> @ProductName
      -- Releases up to 2026.12.0 recorded the first 50 characters of a longer name, and a memory-optimized table's record holds 100.
      AND NOT (DATALENGTH(o.[Owner]) IN (100, 200) AND o.[Owner] = LEFT(@ProductName, DATALENGTH(o.[Owner]) / 2))

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Table ' + REPLACE(REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ' no longer exists: creating it clears the ownership record of product [' + REPLACE(REPLACE(po.[ProductName] COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ']'', 10, 100) WITH NOWAIT;' AS NVARCHAR(MAX))
                           FROM #Tables t WITH (NOLOCK)
                           JOIN SchemaSmith.ProductOwnership po ON po.[Schema] COLLATE DATABASE_DEFAULT = t.[Schema]
                                                               AND QUOTENAME(po.[TableName]) COLLATE DATABASE_DEFAULT = t.[Name]
                           WHERE po.[IndexName] = ''
                             AND po.[ProductName] COLLATE DATABASE_DEFAULT <> @ProductName
                             AND OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SQL IS NOT NULL EXEC(@v_SQL)

  IF NOT EXISTS (SELECT * FROM #ForeignOwners) RETURN

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Table ' + REPLACE(REPLACE((f.[Schema] + '.' + f.[Name]) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ' owned by different product. [' + REPLACE(REPLACE(f.[Owner], '''', ''''''), '%', '%%') + ']'', 10, 100) WITH NOWAIT;' AS NVARCHAR(MAX))
                           FROM #ForeignOwners f
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL);

  -- RAISERROR, not THROW: this runs on SQL Server 2008 R2.
  RAISERROR('One or more tables in this quench are already owned by another product', 16, 1)
  RETURN
END
