-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.PutBackComputedColumns', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.PutBackComputedColumns
GO
-- Adds back, as they were, the computed columns ModifiedTableQuench dropped to change and nothing has added since. SchemaQuench
-- and TableQuench call it when a run fails in between: a new expression the server refuses, or a script that stops the deploy.
-- An index or constraint on such a column went with it, and the next deploy that succeeds creates it.
CREATE PROCEDURE SchemaSmith.PutBackComputedColumns
AS
BEGIN
  SET NOCOUNT ON
  IF OBJECT_ID('tempdb..#DroppedComputedColumns') IS NULL RETURN
  DECLARE @v_Schema NVARCHAR(500), @v_Table NVARCHAR(500), @v_Column NVARCHAR(500), @v_Definition NVARCHAR(MAX), @v_SQL NVARCHAR(MAX),
          @v_Label NVARCHAR(1500), @v_Error NVARCHAR(2048), @v_Shown NVARCHAR(1000)
  DECLARE dropped_cursor CURSOR LOCAL STATIC FOR
    SELECT [Schema], [TableName], [ColumnName], [Definition]
      FROM #DroppedComputedColumns
     WHERE OBJECT_ID([Schema] + '.' + [TableName]) IS NOT NULL
       AND COLUMNPROPERTY(OBJECT_ID([Schema] + '.' + [TableName]), SchemaSmith.fn_StripBracketWrapping([ColumnName]), 'ColumnId') IS NULL
     ORDER BY [Schema], [TableName], [ColumnName]
  OPEN dropped_cursor
  FETCH NEXT FROM dropped_cursor INTO @v_Schema, @v_Table, @v_Column, @v_Definition
  WHILE @@FETCH_STATUS = 0
  BEGIN
    SET @v_Label = @v_Schema + '.' + @v_Table + '.' + @v_Column
    BEGIN TRY
      RAISERROR('  Putting back computed column %s as it was', 10, 100, @v_Label) WITH NOWAIT
      SET @v_SQL = 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' ADD ' + @v_Column + ' ' + @v_Definition
      EXEC(@v_SQL)
      -- The column is there, so the summary must not say it was dropped.
      DELETE FROM SchemaSmith.ChangeAudit
       WHERE [SessionId] = @@SPID AND [ObjectType] = 'column' AND [ActionType] = 'dropped' AND [ObjectName] = @v_Label
    END TRY
    BEGIN CATCH
      SELECT @v_Error = ERROR_MESSAGE(), @v_Shown = LEFT(@v_Definition, 1000)
      RAISERROR('  WARNING: Could not put back computed column %s, which was %s: %s', 10, 100, @v_Label, @v_Shown, @v_Error) WITH NOWAIT
    END CATCH
    FETCH NEXT FROM dropped_cursor INTO @v_Schema, @v_Table, @v_Column, @v_Definition
  END
  CLOSE dropped_cursor
  DEALLOCATE dropped_cursor
END
