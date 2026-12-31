-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.fn_ColumnOnlyWidens', 'IF') IS NOT NULL DROP FUNCTION SchemaSmith.fn_ColumnOnlyWidens
GO
-- One row when a column's change makes a varchar, nvarchar or varbinary longer (not MAX) and nothing else, except that it may
-- become nullable: SQL Server makes that change under a key or an index on the column. @ColumnScript is the declared definition.
CREATE FUNCTION SchemaSmith.fn_ColumnOnlyWidens (@ObjectId INT, @ColumnName NVARCHAR(500), @ColumnScript NVARCHAR(MAX))
RETURNS TABLE
AS
RETURN
  SELECT [BecomesNullable] = CAST(CASE WHEN sc.is_nullable = 0 AND s.[NotNull] = 0 THEN 1 ELSE 0 END AS BIT)
    FROM sys.columns sc
    CROSS APPLY (SELECT [Script] = LTRIM(UPPER(@ColumnScript COLLATE Latin1_General_BIN2)),
                        [NotNull] = CASE WHEN @ColumnScript LIKE '% NOT NULL' THEN 1 ELSE 0 END,
                        [Sparse] = CASE WHEN @ColumnScript LIKE '% SPARSE %' THEN 1 ELSE 0 END) s
    CROSS APPLY (SELECT [Open] = CHARINDEX('(', s.[Script]), [Close] = CHARINDEX(')', s.[Script])) p
    CROSS APPLY (SELECT [Type] = RTRIM(LEFT(s.[Script], CASE WHEN p.[Open] > 0 THEN p.[Open] - 1 ELSE 0 END)),
                        [Length] = CASE WHEN p.[Close] > p.[Open] + 1 THEN LTRIM(RTRIM(SUBSTRING(s.[Script], p.[Open] + 1, p.[Close] - p.[Open] - 1))) ELSE '' END) t
   WHERE sc.[object_id] = @ObjectId
     AND sc.[name] = SchemaSmith.fn_StripBracketWrapping(@ColumnName) COLLATE DATABASE_DEFAULT
     AND sc.user_type_id = sc.system_type_id AND sc.max_length > 0
     AND TYPE_NAME(sc.system_type_id) IN ('varchar', 'nvarchar', 'varbinary')
     AND t.[Type] = UPPER(TYPE_NAME(sc.system_type_id)) COLLATE Latin1_General_BIN2
     AND CASE WHEN LEN(t.[Length]) BETWEEN 1 AND 4 AND t.[Length] NOT LIKE '%[^0-9]%' THEN CAST(t.[Length] AS INT) ELSE 0 END
         > sc.max_length / CASE WHEN TYPE_NAME(sc.system_type_id) = 'nvarchar' THEN 2 ELSE 1 END
     AND (sc.collation_name IS NULL OR @ColumnScript + ' ' LIKE '% COLLATE ' + REPLACE(sc.collation_name, '_', '[_]') COLLATE DATABASE_DEFAULT + ' %')
     AND s.[Sparse] = sc.is_sparse
     AND NOT (s.[NotNull] = 1 AND sc.is_nullable = 1)
     AND @ColumnScript NOT LIKE '% ENCRYPTED WITH %'
