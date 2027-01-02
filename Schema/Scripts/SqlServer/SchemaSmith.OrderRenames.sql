-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.OrderRenames', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.OrderRenames
GO
-- Which declared renames run, and in which order. The caller's #RenamePlan holds the candidates, with whether the old name
-- and the new one are in use now (TableName is '' for a table). A rename onto a free name runs first; each pass after it
-- takes the renames onto a name the pass before freed. What is left (both names in use, or names that exchange) is removed.
CREATE PROCEDURE SchemaSmith.OrderRenames
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_Pass INT = 1, @v_Found INT
  UPDATE #RenamePlan SET [Pass] = CASE WHEN [OldLive] = 1 AND [NameLive] = 0 THEN 1 END
  SELECT @v_Found = COUNT(*) FROM #RenamePlan WHERE [Pass] = 1
  WHILE @v_Found > 0
  BEGIN
    UPDATE p
      SET [Pass] = @v_Pass + 1
      FROM #RenamePlan p
      WHERE p.[Pass] IS NULL AND p.[OldLive] = 1
        AND EXISTS (SELECT 1 FROM #RenamePlan f WHERE f.[Schema] = p.[Schema] AND f.[TableName] = p.[TableName] AND f.[OldName] = p.[Name] AND f.[Pass] = @v_Pass)
        AND NOT EXISTS (SELECT 1 FROM #RenamePlan o WHERE o.[Schema] = p.[Schema] AND o.[TableName] = p.[TableName] AND o.[OldName] = p.[OldName] AND o.[Pass] IS NOT NULL)
    SET @v_Found = @@ROWCOUNT
    SET @v_Pass = @v_Pass + 1
  END
  DELETE #RenamePlan WHERE [Pass] IS NULL
END
GO

IF OBJECT_ID('SchemaSmith.RefuseRenameCircles', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RefuseRenameCircles
GO
-- Names that the package renames in a circle (a from b while b comes from a): left alone, each object would take the
-- other's shape and keep its own rows. Read from the package only, so a first deploy is refused as the second would be.
CREATE PROCEDURE SchemaSmith.RefuseRenameCircles
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_Circle NVARCHAR(1500), @v_Found INT = 1
  CREATE TABLE #RenameCircles ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                               [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL)
  INSERT #RenameCircles ([Schema], [TableName], [OldName], [Name])
    SELECT t.[Schema], '', t.[OldName], t.[Name]
      FROM #Tables t WITH (NOLOCK)
      WHERE ISNULL(SchemaSmith.fn_StripBracketWrapping(t.[OldName]), '') <> '' AND t.[OldName] <> t.[Name]
    UNION ALL
    SELECT c.[Schema], c.[TableName], c.[OldName], c.[ColumnName]
      FROM #Columns c WITH (NOLOCK)
      WHERE ISNULL(SchemaSmith.fn_StripBracketWrapping(c.[OldName]), '') <> '' AND c.[OldName] <> c.[ColumnName]
  -- A rename that no other leads to, or that leads to no other, is in no circle; what is left when none goes is.
  WHILE @v_Found > 0
  BEGIN
    DELETE r
      FROM #RenameCircles r
      WHERE NOT EXISTS (SELECT 1 FROM #RenameCircles o WHERE o.[Schema] = r.[Schema] AND o.[TableName] = r.[TableName] AND o.[Name] = r.[OldName])
         OR NOT EXISTS (SELECT 1 FROM #RenameCircles o WHERE o.[Schema] = r.[Schema] AND o.[TableName] = r.[TableName] AND o.[OldName] = r.[Name])
    SET @v_Found = @@ROWCOUNT
  END
  SET @v_Circle = STUFF((SELECT ', ' + CASE WHEN r.[TableName] = '' THEN 'table ' + r.[Schema] + '.' ELSE 'column ' + r.[Schema] + '.' + r.[TableName] + '.' END + r.[Name] + ' from ' + r.[OldName]
                           FROM #RenameCircles r
                           ORDER BY r.[Schema], r.[TableName], r.[Name]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_Circle IS NOT NULL
    RAISERROR('The package renames in a circle: %s. No order of renames gets there, so nothing is changed. If the names are still to change, take two deploys: give one of them a third name in the first. If they are right already, take the OldName entries out.', 16, 1, @v_Circle)
END
GO
