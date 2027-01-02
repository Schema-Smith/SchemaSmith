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
