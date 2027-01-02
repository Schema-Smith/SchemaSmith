-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.KeepUndeclaredProtections', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.KeepUndeclaredProtections
GO
-- What a package leaves out about system versioning and data masks stays as it is on the server. Both parse scripts call this:
-- @Step 'tables' gives a table that does not set IsTemporal the live value, with its history table, and stages the live
-- masks for the column parse; @Step 'columns' names the masks kept and the masks the package takes off. A table is read
-- under its declared name, or under OldName while its rename is still to come. The 2016 catalog columns are in dynamic SQL.
CREATE PROCEDURE SchemaSmith.KeepUndeclaredProtections
  @Step VARCHAR(10)
AS
BEGIN
  SET NOCOUNT ON
  IF SchemaSmith.fn_ServerMajorVersion() < 13 RETURN
  DECLARE @v_SQL NVARCHAR(MAX)

  IF @Step = 'tables'
  BEGIN
    CREATE TABLE #LiveTables ([_RowId] INT NOT NULL, [object_id] INT NOT NULL)
    CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
    INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
      SELECT t.[Schema], '', t.[OldName], t.[Name], 1, CASE WHEN OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL THEN 0 ELSE 1 END
        FROM #TableDefinitions t WITH (NOLOCK)
        WHERE OBJECT_ID(t.[Schema] + '.' + t.[OldName], 'U') IS NOT NULL
    IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
    INSERT #LiveTables ([_RowId], [object_id])
      SELECT d.[_RowId], OBJECT_ID(d.[Schema] + '.' + ISNULL(r.[OldName], d.[Name]), 'U')
        FROM #TableDefinitions d WITH (NOLOCK)
        LEFT JOIN #RenamePlan r ON r.[Schema] = d.[Schema] AND r.[Name] = d.[Name]
        WHERE OBJECT_ID(d.[Schema] + '.' + ISNULL(r.[OldName], d.[Name]), 'U') IS NOT NULL
          -- A name a rename frees is not this table's yet.
          AND (r.[Name] IS NOT NULL OR NOT EXISTS (SELECT 1 FROM #RenamePlan f WHERE f.[Schema] = d.[Schema] AND f.[OldName] = d.[Name]))

    -- A stopped deploy leaves versioning off with the history table's name on the table: that table is versioned too.
    CREATE TABLE #LiveVersioning ([_RowId] INT NOT NULL, [HistorySchema] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [HistoryName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL)
    EXEC('
    INSERT #LiveVersioning ([_RowId], [HistorySchema], [HistoryName])
      SELECT l.[_RowId], ISNULL(SCHEMA_NAME(h.[schema_id]), PARSENAME(CONVERT(NVARCHAR(600), ep.[value]), 2)), ISNULL(h.[name], PARSENAME(CONVERT(NVARCHAR(600), ep.[value]), 1))
        FROM #LiveTables l
        JOIN sys.tables st ON st.[object_id] = l.[object_id]
        LEFT JOIN sys.tables h ON h.[object_id] = st.history_table_id AND st.temporal_type = 2
        LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = st.[object_id] AND ep.minor_id = 0 AND ep.[name] = N''SchemaSmith_SuspendedHistory''
        WHERE st.temporal_type = 2 OR ep.[name] IS NOT NULL
    INSERT #LiveMasks ([Schema], [TableName], [ColumnName], [DeclaredAs], [LiveId], [MaskFunction], [Undeclared])
      SELECT d.[Schema], d.[Name], mc.[name], mc.[name], l.[object_id], mc.masking_function, 0
        FROM #LiveTables l
        JOIN #TableDefinitions d ON d.[_RowId] = l.[_RowId]
        JOIN sys.masked_columns mc ON mc.[object_id] = l.[object_id] AND mc.is_masked = 1')

    SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: ' + REPLACE(REPLACE(CASE WHEN d.[IsTemporal] IS NULL
                                 THEN 'Kept system versioning on ' + d.[Schema] + '.' + d.[Name] + ': the package does not set it. "IsTemporal": true declares it, "IsTemporal": false switches it off'
                                 ELSE 'Switching system versioning off on ' + d.[Schema] + '.' + d.[Name] + ', as the package declares: no history is kept from now on' END, '''', ''''''), '%', '%%') +
                            ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                       FROM #TableDefinitions d WITH (NOLOCK)
                       JOIN #LiveVersioning v ON v.[_RowId] = d.[_RowId]
                       WHERE ISNULL(d.[IsTemporal], 0) = 0
                       ORDER BY d.[Schema], d.[Name]
                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)

    UPDATE d
      SET [IsTemporal] = 1,
          [HistoryTableSchema] = CASE WHEN d.[HistoryTableName] IS NULL AND d.[HistoryTableSchema] IS NULL THEN QUOTENAME(v.[HistorySchema]) ELSE d.[HistoryTableSchema] END,
          [HistoryTableName] = CASE WHEN d.[HistoryTableName] IS NULL AND d.[HistoryTableSchema] IS NULL THEN QUOTENAME(v.[HistoryName]) ELSE d.[HistoryTableName] END
      FROM #TableDefinitions d
      JOIN #LiveVersioning v ON v.[_RowId] = d.[_RowId]
      WHERE d.[IsTemporal] IS NULL
    RETURN
  END

  SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: ' + REPLACE(REPLACE(CASE WHEN m.[Undeclared] = 1
                               THEN 'Kept the data mask ' + m.[MaskFunction] + ' on ' + c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ': the package does not set it. "DataMaskFunction": "' + m.[MaskFunction] + '" declares it, "DataMaskFunction": "" takes it off'
                               ELSE 'Taking the data mask off ' + c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName] + ', as the package declares: every account that may read the column reads its values' END, '''', ''''''), '%', '%%') +
                          ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                     FROM #Columns c WITH (NOLOCK)
                     JOIN #LiveMasks m WITH (NOLOCK) ON m.[Schema] = c.[Schema] AND m.[TableName] = c.[TableName] AND m.[DeclaredAs] = SchemaSmith.fn_StripBracketWrapping(c.[ColumnName])
                     WHERE RTRIM(ISNULL(c.[ComputedExpression], '')) = ''
                       AND ((m.[Undeclared] = 1 AND c.[DataMaskFunction] <> '') OR (m.[Undeclared] = 0 AND ISNULL(c.[DataMaskFunction], '') = ''))
                     ORDER BY c.[Schema], c.[TableName], c.[ColumnName]
                     FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
  EXEC(@v_SQL)
END
