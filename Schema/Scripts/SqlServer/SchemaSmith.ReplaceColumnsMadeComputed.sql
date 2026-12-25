-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ReplaceColumnsMadeComputed', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ReplaceColumnsMadeComputed
GO
-- Replaces each ordinary column the package declares computed (#Columns against the catalog). SQL Server has no ALTER for it,
-- and the values the drop takes cannot be put back, so a table's columns go only when it accepts every new expression.
-- ModifiedTableQuench calls it with @Final = 0: a refusal there leaves the columns as they are, because the package may
-- create the function an expression calls later. MissingIndexesAndConstraintsQuench calls it again, and then a refusal is the
-- deploy's failure.
CREATE PROCEDURE SchemaSmith.ReplaceColumnsMadeComputed
    @Final BIT
AS
BEGIN
  SET NOCOUNT ON
  SET XACT_ABORT ON
  -- A refusal would doom the caller's transaction.
  IF @Final = 0 AND @@TRANCOUNT > 0 RETURN
  DECLARE @v_CallerTransactions INT = @@TRANCOUNT, @v_Schema NVARCHAR(500), @v_Table NVARCHAR(500), @v_InMemory BIT, @v_Trial BIT,
          @v_Drop NVARCHAR(MAX), @v_Add NVARCHAR(MAX), @v_TrialAdd NVARCHAR(MAX), @v_TrialDrop NVARCHAR(MAX), @v_Names NVARCHAR(2000), @v_Error NVARCHAR(4000)

  IF OBJECT_ID('tempdb..#MadeComputed') IS NOT NULL DROP TABLE #MadeComputed
  SELECT c.[Schema], c.[TableName], c.[ColumnName], c.[ColumnScript], [DefaultName] = dc.[name] COLLATE DATABASE_DEFAULT, [ObjectId] = sc.[object_id],
         [TrialName] = '[SchemaSmith_Trial_' + CAST(ROW_NUMBER() OVER (PARTITION BY sc.[object_id] ORDER BY sc.column_id) AS NVARCHAR(10)) + ']'
    INTO #MadeComputed
    FROM #Columns c WITH (NOLOCK)
    JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName]) AND QUOTENAME(sc.[name]) = c.[ColumnName] COLLATE DATABASE_DEFAULT
    LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = sc.[object_id] AND dc.parent_column_id = sc.column_id
    WHERE RTRIM(ISNULL(c.[ComputedExpression], '')) <> '' AND sc.is_computed = 0

  DECLARE made_computed_cursor CURSOR LOCAL STATIC FOR
    SELECT DISTINCT [Schema], [TableName], CAST(ISNULL(OBJECTPROPERTY([ObjectId], 'TableIsMemoryOptimized'), 0) AS BIT)
      FROM #MadeComputed
     ORDER BY [Schema], [TableName]
  OPEN made_computed_cursor
  FETCH NEXT FROM made_computed_cursor INTO @v_Schema, @v_Table, @v_InMemory
  WHILE @@FETCH_STATUS = 0
  BEGIN
    SELECT @v_Trial = 0,
           @v_Names = LEFT(STUFF((SELECT ', ' + m.[ColumnName] FROM #MadeComputed m WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
                              ORDER BY m.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''), 1000),
           @v_Drop = 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' DROP ' +
                     STUFF((SELECT ISNULL(', CONSTRAINT ' + QUOTENAME(m.[DefaultName]), '') + ', COLUMN ' + m.[ColumnName] FROM #MadeComputed m
                             WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
                             ORDER BY m.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
           @v_Add = 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' ADD ' +
                    STUFF((SELECT ', ' + m.[ColumnScript] FROM #MadeComputed m WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
                            ORDER BY m.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
           @v_TrialAdd = 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' ADD ' +
                         STUFF((SELECT ', ' + m.[TrialName] + STUFF(m.[ColumnScript], 1, LEN(m.[ColumnName]), '') FROM #MadeComputed m
                                 WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
                                 ORDER BY m.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    BEGIN TRY
      RAISERROR('  Replacing %s.%s columns (%s) with the computed columns declared', 10, 100, @v_Schema, @v_Table, @v_Names) WITH NOWAIT
      IF @v_InMemory = 0 BEGIN TRANSACTION
      ELSE
      BEGIN
        -- SQL Server alters no memory-optimized table inside a transaction (12331). The new columns are added under other
        -- names first, so an expression it refuses fails here; one that reads a column being replaced stops the drop.
        -- A run killed in between leaves the trial columns, which are nobody's data.
        SET @v_TrialDrop = (SELECT 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' DROP COLUMN ' + QUOTENAME(sc.[name]) + '; ' FROM sys.columns sc
                             WHERE sc.[object_id] = OBJECT_ID(@v_Schema + '.' + @v_Table) AND sc.is_computed = 1 AND sc.[name] LIKE 'SchemaSmith[_]Trial[_][0-9]%'
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
        IF @v_TrialDrop <> '' EXEC(@v_TrialDrop)
        SET @v_TrialDrop = 'ALTER TABLE ' + @v_Schema + '.' + @v_Table + ' DROP ' +
                           STUFF((SELECT ', COLUMN ' + m.[TrialName] FROM #MadeComputed m WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
                                   ORDER BY m.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
        EXEC(@v_TrialAdd)
        SET @v_Trial = 1
      END
      EXEC(@v_Drop)
      IF @v_Trial = 1
      BEGIN
        SET @v_Trial = 0
        EXEC(@v_TrialDrop)
      END
      EXEC(@v_Add)
      INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT @@SPID, 'constraint', m.[Schema] + '.' + m.[TableName] + '.' + m.[ColumnName] + ' (default)', 'dropped'
          FROM #MadeComputed m WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table AND m.[DefaultName] IS NOT NULL
        UNION ALL
        SELECT @@SPID, 'column', m.[Schema] + '.' + m.[TableName] + '.' + m.[ColumnName], a.[Action]
          FROM #MadeComputed m CROSS JOIN (SELECT 'dropped' UNION ALL SELECT 'created') a ([Action])
         WHERE m.[Schema] = @v_Schema AND m.[TableName] = @v_Table
      IF @v_InMemory = 0 COMMIT TRANSACTION
    END TRY
    BEGIN CATCH
      SELECT @v_Error = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'indexes and keys')
      IF @@TRANCOUNT > @v_CallerTransactions ROLLBACK TRANSACTION
      IF @v_Trial = 1 EXEC(@v_TrialDrop)
      IF @Final = 1 RAISERROR('%s', 16, 1, @v_Error)
      IF @Final = 1 RETURN
      RAISERROR('  SQL Server does not accept that yet, so %s.%s keeps the columns it has until the indexes and constraints step tries again: %s', 10, 100, @v_Schema, @v_Table, @v_Error) WITH NOWAIT
    END CATCH
    FETCH NEXT FROM made_computed_cursor INTO @v_Schema, @v_Table, @v_InMemory
  END
  CLOSE made_computed_cursor
  DEALLOCATE made_computed_cursor
END
