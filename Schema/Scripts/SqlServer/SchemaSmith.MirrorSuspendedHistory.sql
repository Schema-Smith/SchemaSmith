-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.MirrorSuspendedHistory', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.MirrorSuspendedHistory
GO
-- With versioning suspended, a column change reaches the current table only, and versioning cannot come back on until
-- the history table matches it by name, type, collation and nullability (probed: nullability is checked too). Make it
-- match: drop what the current table no longer has, add what it gained, and restate what differs.
-- New columns go on in the current table's order: versioning compares the two by position.
CREATE PROCEDURE SchemaSmith.MirrorSuspendedHistory
    @WhatIf BIT
AS
BEGIN
  SET NOCOUNT ON
  DECLARE @v_SQL NVARCHAR(MAX)
  IF OBJECT_ID('tempdb..#SuspendedTemporal') IS NOT NULL DROP TABLE #SuspendedTemporal
  SELECT [CurrentId] = ep.major_id, [HistoryName] = CAST(ep.[value] AS NVARCHAR(600)),
         [HistoryId] = OBJECT_ID(CAST(ep.[value] AS NVARCHAR(600)))
    INTO #SuspendedTemporal
    FROM sys.extended_properties ep
    JOIN #Tables t WITH (NOLOCK) ON OBJECT_ID(t.[Schema] + '.' + t.[Name]) = ep.major_id
    WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.[name] = N'SchemaSmith_SuspendedHistory'
  IF EXISTS (SELECT 1 FROM #SuspendedTemporal WITH (NOLOCK))
  BEGIN
  RAISERROR('Mirror column changes onto the history tables of suspended temporal tables', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST(x.Stmt AS NVARCHAR(MAX))
                           FROM (SELECT 1 AS Ord, hc.column_id AS ColumnId, 'ALTER TABLE ' + s.HistoryName + ' DROP COLUMN ' + QUOTENAME(hc.[name]) + ';' AS Stmt
                                   FROM #SuspendedTemporal s WITH (NOLOCK)
                                   JOIN sys.columns hc ON hc.[object_id] = s.HistoryId
                                   WHERE NOT EXISTS (SELECT * FROM sys.columns c2 WHERE c2.[object_id] = s.CurrentId AND c2.[name] = hc.[name])
                                 UNION ALL
                                 SELECT 2, cc.column_id, 'ALTER TABLE ' + s.HistoryName + ' ADD ' + QUOTENAME(cc.[name]) + ' ' + CASE WHEN t.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(t.[schema_id])) + '.' ELSE '' END + QUOTENAME(t.[name]) +
         CASE WHEN t.is_user_defined = 1 THEN ''
              WHEN t.[name] IN ('varchar', 'char', 'varbinary', 'binary') THEN '(' + CASE WHEN cc.max_length = -1 THEN 'MAX' ELSE CAST(cc.max_length AS VARCHAR(10)) END + ')'
              WHEN t.[name] IN ('nvarchar', 'nchar') THEN '(' + CASE WHEN cc.max_length = -1 THEN 'MAX' ELSE CAST(cc.max_length / 2 AS VARCHAR(10)) END + ')'
              WHEN t.[name] IN ('decimal', 'numeric') THEN '(' + CAST(cc.[precision] AS VARCHAR(10)) + ',' + CAST(cc.scale AS VARCHAR(10)) + ')'
              WHEN t.[name] IN ('datetime2', 'time', 'datetimeoffset') THEN '(' + CAST(cc.scale AS VARCHAR(10)) + ')'
              ELSE '' END +
         CASE WHEN cc.collation_name IS NOT NULL THEN ' COLLATE ' + cc.collation_name ELSE '' END + ' NULL;'
                                   FROM #SuspendedTemporal s WITH (NOLOCK)
                                   JOIN sys.columns cc ON cc.[object_id] = s.CurrentId
                                   JOIN sys.types t ON t.user_type_id = cc.user_type_id
                                   WHERE NOT EXISTS (SELECT * FROM sys.columns h2 WHERE h2.[object_id] = s.HistoryId AND h2.[name] = cc.[name])
                                 UNION ALL
                                 SELECT 3, cc.column_id, 'ALTER TABLE ' + s.HistoryName + ' ALTER COLUMN ' + QUOTENAME(cc.[name]) + ' ' + CASE WHEN t.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(t.[schema_id])) + '.' ELSE '' END + QUOTENAME(t.[name]) +
         CASE WHEN t.is_user_defined = 1 THEN ''
              WHEN t.[name] IN ('varchar', 'char', 'varbinary', 'binary') THEN '(' + CASE WHEN cc.max_length = -1 THEN 'MAX' ELSE CAST(cc.max_length AS VARCHAR(10)) END + ')'
              WHEN t.[name] IN ('nvarchar', 'nchar') THEN '(' + CASE WHEN cc.max_length = -1 THEN 'MAX' ELSE CAST(cc.max_length / 2 AS VARCHAR(10)) END + ')'
              WHEN t.[name] IN ('decimal', 'numeric') THEN '(' + CAST(cc.[precision] AS VARCHAR(10)) + ',' + CAST(cc.scale AS VARCHAR(10)) + ')'
              WHEN t.[name] IN ('datetime2', 'time', 'datetimeoffset') THEN '(' + CAST(cc.scale AS VARCHAR(10)) + ')'
              ELSE '' END +
         CASE WHEN cc.collation_name IS NOT NULL THEN ' COLLATE ' + cc.collation_name ELSE '' END +
                                        CASE WHEN cc.is_nullable = 1 THEN ' NULL' ELSE ' NOT NULL' END + ';'
                                   FROM #SuspendedTemporal s WITH (NOLOCK)
                                   JOIN sys.columns cc ON cc.[object_id] = s.CurrentId
                                   JOIN sys.types t ON t.user_type_id = cc.user_type_id
                                   JOIN sys.columns hc ON hc.[object_id] = s.HistoryId AND hc.[name] = cc.[name]
                                   WHERE cc.user_type_id <> hc.user_type_id OR cc.max_length <> hc.max_length
                                      OR cc.[precision] <> hc.[precision] OR cc.scale <> hc.scale
                                      OR ISNULL(cc.collation_name, '') <> ISNULL(hc.collation_name, '')
                                      OR cc.is_nullable <> hc.is_nullable) x
                           ORDER BY x.Ord, x.ColumnId
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  END
  ELSE RAISERROR('Skipping history tables: no temporal table has versioning suspended', 10, 100) WITH NOWAIT
END
