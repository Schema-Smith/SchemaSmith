-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.MissingTableAndColumnQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.MissingTableAndColumnQuench
GO
CREATE PROCEDURE SchemaSmith.MissingTableAndColumnQuench
    @WhatIf BIT = 0
AS
BEGIN TRY
  DECLARE @v_SQL NVARCHAR(MAX) = ''

  EXEC SchemaSmith.RefuseRenameCircles

  -- Filegroup placement (#filegroups): a NEW table declaring a filegroup name that does not exist on this
  -- target must fail loudly BEFORE any DDL runs, naming both the table and the filegroup -- not create the
  -- filegroup (that is the user's job -- provisioning stays out of package portability) and not silently
  -- fall back to the default. Only NewTable=1 rows are checked here; an already-existing table's declared
  -- vs. deployed filegroup is a different question (a possible "move"), handled in ModifiedTableQuench.
  RAISERROR('Validate declared table filegroups exist', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #Tables t WITH (NOLOCK)
               WHERE t.NewTable = 1
                 AND t.[FileGroup] IS NOT NULL
                 AND NOT EXISTS (SELECT * FROM sys.filegroups fg WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[FileGroup])))
  BEGIN
    DECLARE @v_FGTable NVARCHAR(1010), @v_FGName NVARCHAR(500)
    SELECT TOP 1 @v_FGTable = t.[Schema] + '.' + t.[Name], @v_FGName = t.[FileGroup]
      FROM #Tables t WITH (NOLOCK)
      WHERE t.NewTable = 1
        AND t.[FileGroup] IS NOT NULL
        AND NOT EXISTS (SELECT * FROM sys.filegroups fg WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[FileGroup]))
    RAISERROR('Table %s declares filegroup %s, which does not exist on this database. SchemaSmith does not create filegroups -- create it on the target first, or correct the declared name.', 16, 1, @v_FGTable, @v_FGName)
  END

  -- Memory-optimized (Hekaton) prerequisites (#J1 / #9). A memory-optimized table needs In-Memory OLTP
  -- support (SERVERPROPERTY('IsXTPSupported') = 1) AND a MEMORY_OPTIMIZED_DATA filegroup (sys.filegroups
  -- type 'FX'). SchemaSmith creates neither and deliberately does NOT degrade a memory-optimized table to an
  -- ordinary disk table (that would silently change its durability and concurrency semantics). Fail here, by
  -- name and BEFORE any DDL, with a clear message rather than letting the raw CREATE error surface -- the
  -- same detect-don't-create posture the filegroup check above takes.
  RAISERROR('Validate memory-optimized prerequisites', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.NewTable = 1 AND t.[MemoryOptimized] = 1)
     AND (CONVERT(INT, ISNULL(SERVERPROPERTY('IsXTPSupported'), 0)) <> 1
          OR NOT EXISTS (SELECT 1 FROM sys.filegroups fg WHERE fg.[type] = 'FX'))
  BEGIN
    DECLARE @v_MoTable NVARCHAR(1010)
    SELECT TOP 1 @v_MoTable = t.[Schema] + '.' + t.[Name]
      FROM #Tables t WITH (NOLOCK) WHERE t.NewTable = 1 AND t.[MemoryOptimized] = 1
    RAISERROR('Table %s is memory-optimized, but this database cannot host one: it needs In-Memory OLTP support (SERVERPROPERTY(''IsXTPSupported'') = 1) and a MEMORY_OPTIMIZED_DATA filegroup. SchemaSmith creates neither and does not degrade a memory-optimized table to a disk table (that would change its durability). Add the filegroup / use a supporting edition, or drop MemoryOptimized.', 16, 1, @v_MoTable)
  END

  -- SS-125. SQL Server 2014's In-Memory OLTP has no foreign keys, CHECK or UNIQUE constraints and no (max) columns on a
  -- memory-optimized table (all 2016), and no computed columns (2017); and 2014 cannot ALTER such a table at all, so
  -- none can be added afterwards. Deploying the table without them would drop integrity the package declares, so the
  -- table is refused here, naming each one, before any DDL.
  IF SchemaSmith.fn_ServerMajorVersion() < 14 AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[MemoryOptimized] = 1)
  BEGIN
    DECLARE @v_MoMajor INT = SchemaSmith.fn_ServerMajorVersion()
    DECLARE @v_MoRefused NVARCHAR(MAX) =
      STUFF((SELECT '; ' + f.[Table] + ' (' + STUFF(f.[Features], 1, 2, '') + ')'
               FROM (SELECT t.[Schema] + '.' + t.[Name] AS [Table],
                            CASE WHEN @v_MoMajor < 13 AND EXISTS (SELECT 1 FROM #ForeignKeys fk WITH (NOLOCK) WHERE fk.[Schema] = t.[Schema] AND fk.[TableName] = t.[Name])
                                 THEN ', foreign keys' ELSE '' END +
                            CASE WHEN @v_MoMajor < 13 AND (EXISTS (SELECT 1 FROM #CheckConstraints ck WITH (NOLOCK) WHERE ck.[Schema] = t.[Schema] AND ck.[TableName] = t.[Name])
                                                           OR EXISTS (SELECT 1 FROM #Columns cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                                                                         AND RTRIM(ISNULL(cc.[CheckExpression], '')) <> ''))
                                 THEN ', CHECK constraints' ELSE '' END +
                            CASE WHEN @v_MoMajor < 13 AND EXISTS (SELECT 1 FROM #Indexes ix WITH (NOLOCK) WHERE ix.[Schema] = t.[Schema] AND ix.[TableName] = t.[Name]
                                                                     AND ix.[PrimaryKey] = 0 AND (ix.[Unique] = 1 OR ix.[UniqueConstraint] = 1))
                                 THEN ', UNIQUE indexes or constraints' ELSE '' END +
                            CASE WHEN @v_MoMajor < 13 AND EXISTS (SELECT 1 FROM #Columns cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                                                                     AND cc.[DataType] LIKE '%(MAX)%')
                                 THEN ', max-length columns' ELSE '' END +
                            CASE WHEN EXISTS (SELECT 1 FROM #Columns cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                                                 AND RTRIM(ISNULL(cc.[ComputedExpression], '')) <> '')
                                 THEN ', computed columns' ELSE '' END AS [Features]
                       FROM #Tables t WITH (NOLOCK)
                      WHERE t.[MemoryOptimized] = 1) f
              WHERE f.[Features] <> ''
              ORDER BY f.[Table]
              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_MoRefused IS NOT NULL
      RAISERROR('A memory-optimized table on SQL Server %d cannot carry what these declare: %s. Memory-optimized tables gain them in SQL Server 2016 (computed columns in 2017), and an existing one cannot be altered to add them on 2014; deploy to a later version, or leave them out of the package.', 16, 1, @v_MoMajor, @v_MoRefused)
  END

  -- Partition placement (#partitioning, K1). Three checks, all BEFORE any DDL, because each one produces
  -- either a wrong physical layout or an engine error that names nothing useful.
  --
  -- (a) The scheme must exist. SchemaSmith does not create partition functions or schemes any more than it
  --     creates filegroups -- provisioning stays the user's job so packages stay portable. Falling back to
  --     the default filegroup would build the wrong layout and report success, which is the failure this
  --     whole feature exists to close.
  RAISERROR('Validate declared partition schemes exist', 10, 100) WITH NOWAIT
  IF EXISTS (SELECT 1
               FROM #Tables t WITH (NOLOCK)
               WHERE t.NewTable = 1
                 AND t.[PartitionScheme] IS NOT NULL
                 AND NOT EXISTS (SELECT * FROM sys.partition_schemes ps
                                  WHERE ps.[name] = SchemaSmith.fn_StripBracketWrapping(t.[PartitionScheme])))
  BEGIN
    DECLARE @v_PsMissingTable NVARCHAR(1010), @v_PsMissingName NVARCHAR(500)
    SELECT TOP 1 @v_PsMissingTable = t.[Schema] + '.' + t.[Name], @v_PsMissingName = t.[PartitionScheme]
      FROM #Tables t WITH (NOLOCK)
      WHERE t.NewTable = 1
        AND t.[PartitionScheme] IS NOT NULL
        AND NOT EXISTS (SELECT * FROM sys.partition_schemes ps
                         WHERE ps.[name] = SchemaSmith.fn_StripBracketWrapping(t.[PartitionScheme]))
    RAISERROR('Table %s declares partition scheme %s, which does not exist on this database. SchemaSmith does not create partition functions or schemes -- create them on the target first, or correct the declared name.', 16, 1, @v_PsMissingTable, @v_PsMissingName)
  END

  -- (b) Both or neither. SQL Server's ON clause needs the column the partition function is applied to, so
  --     half a declaration is not a placement -- and emitting ON <scheme> with no column is a syntax error
  --     whose message names neither the table nor the property. Checked on EVERY declared table, not just
  --     new ones: a half-pair is equally wrong on one that already exists.
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE (t.[PartitionScheme] IS NOT NULL AND t.[PartitionColumn] IS NULL)
                 OR (t.[PartitionScheme] IS NULL AND t.[PartitionColumn] IS NOT NULL))
  BEGIN
    DECLARE @v_PsHalfTable NVARCHAR(1010), @v_PsHalfMissing NVARCHAR(30)
    SELECT TOP 1 @v_PsHalfTable = t.[Schema] + '.' + t.[Name],
                 @v_PsHalfMissing = CASE WHEN t.[PartitionColumn] IS NULL THEN 'PartitionColumn' ELSE 'PartitionScheme' END
      FROM #Tables t WITH (NOLOCK)
      WHERE (t.[PartitionScheme] IS NOT NULL AND t.[PartitionColumn] IS NULL)
         OR (t.[PartitionScheme] IS NULL AND t.[PartitionColumn] IS NOT NULL)
    RAISERROR('Table %s declares one half of a partition placement but not the other -- %s is missing. PartitionScheme and PartitionColumn are declared together or not at all.', 16, 1, @v_PsHalfTable, @v_PsHalfMissing)
  END

  -- (c) Not both placements. A table lives on ONE data space; declaring a filegroup AND a partition scheme
  --     is a contradiction the CREATE would otherwise resolve by clause order, quietly honouring whichever
  --     was emitted. The mirror of this for an ALREADY-DEPLOYED table lives in ModifiedTableQuench.
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE t.[PartitionScheme] IS NOT NULL AND t.[FileGroup] IS NOT NULL)
  BEGIN
    DECLARE @v_PsBothTable NVARCHAR(1010), @v_PsBothFg NVARCHAR(500), @v_PsBothPs NVARCHAR(500)
    SELECT TOP 1 @v_PsBothTable = t.[Schema] + '.' + t.[Name], @v_PsBothFg = t.[FileGroup], @v_PsBothPs = t.[PartitionScheme]
      FROM #Tables t WITH (NOLOCK)
      WHERE t.[PartitionScheme] IS NOT NULL AND t.[FileGroup] IS NOT NULL
    RAISERROR('Table %s declares both filegroup %s and partition scheme %s. A table lives on one data space -- declare one or the other, not both.', 16, 1, @v_PsBothTable, @v_PsBothFg, @v_PsBothPs)
  END

  -- Same check for the other two placement clauses. A FILESTREAM filegroup must additionally BE one
  -- (type 'FD'): naming an ordinary filegroup there fails with the engine's own message, which does not
  -- say which table asked for it.
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE t.[TextImageFileGroup] IS NOT NULL
                AND NOT EXISTS (SELECT * FROM sys.filegroups fg
                                 WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[TextImageFileGroup])))
  BEGIN
    DECLARE @v_TiTable NVARCHAR(1010), @v_TiName NVARCHAR(500)
    SELECT TOP 1 @v_TiTable = t.[Schema] + '.' + t.[Name], @v_TiName = t.[TextImageFileGroup]
      FROM #Tables t WITH (NOLOCK)
     WHERE t.[TextImageFileGroup] IS NOT NULL
       AND NOT EXISTS (SELECT * FROM sys.filegroups fg
                        WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[TextImageFileGroup]))
    RAISERROR('Table %s declares TextImageFileGroup %s, which does not exist on this database. SchemaSmith does not create filegroups -- create it on the target first, or correct the declared name.', 16, 1, @v_TiTable, @v_TiName)
  END

  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE t.[FileStreamFileGroup] IS NOT NULL
                AND NOT EXISTS (SELECT * FROM sys.filegroups fg
                                 WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[FileStreamFileGroup])
                                   AND fg.[type] = 'FD'))
  BEGIN
    DECLARE @v_FsTable NVARCHAR(1010), @v_FsName NVARCHAR(500)
    SELECT TOP 1 @v_FsTable = t.[Schema] + '.' + t.[Name], @v_FsName = t.[FileStreamFileGroup]
      FROM #Tables t WITH (NOLOCK)
     WHERE t.[FileStreamFileGroup] IS NOT NULL
       AND NOT EXISTS (SELECT * FROM sys.filegroups fg
                        WHERE fg.[name] = SchemaSmith.fn_StripBracketWrapping(t.[FileStreamFileGroup])
                          AND fg.[type] = 'FD')
    RAISERROR('Table %s declares FileStreamFileGroup %s, which is not a FILESTREAM filegroup on this database. SchemaSmith does not create filegroups -- create it with CONTAINS FILESTREAM on the target first, or correct the declared name.', 16, 1, @v_FsTable, @v_FsName)
  END

  -- OBJECT_ID returns NULL for a table hidden from this account (a DENY of VIEW DEFINITION, or no right on it) as well as
  -- for one that does not exist. A hidden OldName would be planned as a new, empty table under the new name with the data
  -- left in the old one, so a plain read tells the two apart (208 only when it does not exist) and a hidden one is refused.
  -- The cursor reads a table variable, not the caller's #Tables: a cursor over the caller's temp table made SQL Server
  -- recompile every statement that reads the caller's temp tables, here and in the steps after, on every deploy.
  DECLARE @v_OldTable NVARCHAR(600), @v_NewTable NVARCHAR(600), @v_Probe NVARCHAR(MAX)
  DECLARE @v_UnseenOldNames TABLE (OldTable NVARCHAR(600) NOT NULL, NewTable NVARCHAR(600) NOT NULL)
  INSERT @v_UnseenOldNames (OldTable, NewTable)
    SELECT t.[Schema] + '.' + t.[OldName], t.[Schema] + '.' + t.[Name]
      FROM #Tables t WITH (NOLOCK)
      WHERE ISNULL(SchemaSmith.fn_StripBracketWrapping(t.[OldName]), '') <> ''
        AND OBJECT_ID(t.[Schema] + '.' + t.[OldName]) IS NULL
        AND (OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL
             OR EXISTS (SELECT 1 FROM #Tables f WITH (NOLOCK) WHERE f.[Schema] = t.[Schema] AND f.[OldName] = t.[Name] AND OBJECT_ID(f.[Schema] + '.' + f.[Name]) IS NULL))
  DECLARE old_names CURSOR LOCAL FAST_FORWARD FOR SELECT OldTable, NewTable FROM @v_UnseenOldNames
  OPEN old_names
  FETCH NEXT FROM old_names INTO @v_OldTable, @v_NewTable
  WHILE @@FETCH_STATUS = 0
  BEGIN
    BEGIN TRY
      SET @v_Probe = N'SELECT TOP (0) 1 FROM ' + @v_OldTable
      EXEC (@v_Probe)
    END TRY
    BEGIN CATCH
      IF ERROR_NUMBER() = 208 SET @v_OldTable = NULL
    END CATCH
    IF @v_OldTable IS NOT NULL
      RAISERROR('Table %s declares OldName %s, which exists but is hidden from this account, so it cannot be renamed. Grant VIEW DEFINITION on %s to this account (and remove any DENY of VIEW DEFINITION or CONTROL), or deploy as an account that can see it.', 16, 1, @v_NewTable, @v_OldTable, @v_OldTable)
    FETCH NEXT FROM old_names INTO @v_OldTable, @v_NewTable
  END
  CLOSE old_names
  DEALLOCATE old_names

  -- An old name held by something other than a table (a view, a sequence, a procedure) is not this table under its old
  -- name: renaming it would give the view the declared table's name and record a table rename. Refused, naming what it is.
  DECLARE @v_NotATable NVARCHAR(600), @v_NotATableNew NVARCHAR(600), @v_NotATableKind NVARCHAR(120)
  SELECT TOP 1 @v_NotATable = t.[Schema] + '.' + t.[OldName], @v_NotATableNew = t.[Schema] + '.' + t.[Name],
               @v_NotATableKind = LOWER(REPLACE(o.[type_desc], '_', ' '))
    FROM #Tables t WITH (NOLOCK)
    JOIN sys.objects o ON o.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[OldName])
    WHERE ISNULL(SchemaSmith.fn_StripBracketWrapping(t.[OldName]), '') <> ''
      AND o.[type] <> 'U'
      AND (OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL
           OR EXISTS (SELECT 1 FROM #Tables f WITH (NOLOCK) WHERE f.[Schema] = t.[Schema] AND f.[OldName] = t.[Name] AND OBJECT_ID(f.[Schema] + '.' + f.[Name]) IS NULL))
  IF @v_NotATable IS NOT NULL
  BEGIN
    SET @v_NotATableKind = CASE @v_NotATableKind WHEN 'view' THEN 'a view' WHEN 'sequence object' THEN 'a sequence'
                                                 ELSE 'a ' + REPLACE(@v_NotATableKind, 'sql ', '') END
    RAISERROR('Table %s declares OldName %s, which is %s, not a table, so it cannot be renamed. Remove the OldName, or rename or drop that object first.', 16, 1, @v_NotATableNew, @v_NotATable, @v_NotATableKind)
  END

  -- The package's names reach the server through this database's code page: a letter the page cannot hold arrives as '?' or
  -- a look-alike. So where the package names a stored column whose name the page cannot hold, as a declared column or the
  -- OldName of one, the name arrives folded and cannot name it: deploying the table would add a column under the folded name
  -- and move or drop what is defined on the stored one. Refused before any change. A stored column so named that the package
  -- does not name even folded is not refused: it is dropped as removed from the package, or kept, as the settings say.
  RAISERROR('Validate stored column names survive the code page', 10, 100) WITH NOWAIT
  DECLARE @v_CpTable NVARCHAR(1010) = NULL, @v_CpColumns NVARCHAR(MAX) = NULL
  SELECT TOP 1 @v_CpTable = t.[Schema] + '.' + QUOTENAME(c.TABLE_NAME),
               @v_CpColumns = STUFF((SELECT ', ' + QUOTENAME(c2.COLUMN_NAME)
                                       FROM INFORMATION_SCHEMA.COLUMNS c2
                                       WHERE c2.TABLE_SCHEMA = c.TABLE_SCHEMA AND c2.TABLE_NAME = c.TABLE_NAME
                                         AND CAST(CAST(CAST(c2.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(c2.COLUMN_NAME AS NVARCHAR(MAX)) AS VARBINARY(MAX))
                                         AND EXISTS (SELECT 1 FROM #Columns cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                                                         AND QUOTENAME(CAST(c2.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))) IN (cc.[ColumnName] COLLATE DATABASE_DEFAULT, cc.[OldName] COLLATE DATABASE_DEFAULT))
                                       ORDER BY c2.ORDINAL_POSITION
                                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    FROM #Tables t WITH (NOLOCK)
    JOIN INFORMATION_SCHEMA.COLUMNS c ON t.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(c.TABLE_SCHEMA)
                                     AND (t.[Name] COLLATE DATABASE_DEFAULT = QUOTENAME(c.TABLE_NAME) OR t.[OldName] COLLATE DATABASE_DEFAULT = QUOTENAME(c.TABLE_NAME))
    WHERE CAST(CAST(CAST(c.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(c.COLUMN_NAME AS NVARCHAR(MAX)) AS VARBINARY(MAX))
      AND EXISTS (SELECT 1 FROM #Columns cc WITH (NOLOCK) WHERE cc.[Schema] = t.[Schema] AND cc.[TableName] = t.[Name]
                                                     AND QUOTENAME(CAST(c.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))) IN (cc.[ColumnName] COLLATE DATABASE_DEFAULT, cc.[OldName] COLLATE DATABASE_DEFAULT))
    ORDER BY t.[Schema], c.TABLE_NAME
  -- A declared foreign key names the columns it references on another table, which the package may not declare: such a
  -- column, named folded, is refused the same way.
  IF @v_CpTable IS NULL
    SELECT TOP 1 @v_CpTable = QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME), @v_CpColumns = QUOTENAME(c.COLUMN_NAME)
      FROM #ForeignKeys fk WITH (NOLOCK)
      JOIN INFORMATION_SCHEMA.COLUMNS c ON fk.[RelatedTableSchema] COLLATE DATABASE_DEFAULT = QUOTENAME(c.TABLE_SCHEMA)
                                       AND fk.[RelatedTable] COLLATE DATABASE_DEFAULT IN (QUOTENAME(c.TABLE_NAME), QUOTENAME(CAST(c.TABLE_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))))
      WHERE CAST(CAST(CAST(c.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(c.COLUMN_NAME AS NVARCHAR(MAX)) AS VARBINARY(MAX))
        AND CHARINDEX(QUOTENAME(CAST(c.COLUMN_NAME COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))), fk.[RelatedColumns] COLLATE DATABASE_DEFAULT) > 0
      ORDER BY c.TABLE_SCHEMA, c.TABLE_NAME, c.ORDINAL_POSITION
  IF @v_CpTable IS NOT NULL
    RAISERROR('Table %s holds columns whose stored names have a letter this database''s code page cannot hold: %s. The package declares them, but each name reaches the server as the code page gives it and cannot name the stored column, so the table is not deployed: it would gain a column under that name, and what is defined on the stored column would be moved or dropped. Rename those columns to names the code page holds, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later).', 16, 1, @v_CpTable, @v_CpColumns)

  -- The same for a table: the package names one whose stored name the code page cannot hold, as a declared table, the OldName
  -- of one, or the table a declared foreign key references, but the name arrives folded and matches the stored table only in
  -- that form. Deploying would create an empty table under the folded name beside it, or drop the foreign key and fail to put
  -- it back. Refused before any change. An owned table so named that the package does not name even folded is left out of the
  -- tables dropped for leaving the product, in ModifiedTableQuench.
  DECLARE @v_CpStoredTable NVARCHAR(1010) = NULL, @v_CpFoldedTable NVARCHAR(1010) = NULL
  SELECT TOP 1 @v_CpStoredTable = QUOTENAME(s.[name]) + '.' + QUOTENAME(o.[name]), @v_CpFoldedTable = QUOTENAME(s.[name]) + '.' + QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))
    FROM sys.tables o
    JOIN sys.schemas s ON s.[schema_id] = o.[schema_id]
    WHERE CAST(CAST(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(o.[name] AS NVARCHAR(MAX)) AS VARBINARY(MAX))
      AND (EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
                    WHERE t.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(s.[name])
                      AND QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))) IN (t.[Name] COLLATE DATABASE_DEFAULT, t.[OldName] COLLATE DATABASE_DEFAULT))
           OR EXISTS (SELECT 1 FROM #ForeignKeys fk WITH (NOLOCK)
                       WHERE fk.[RelatedTableSchema] COLLATE DATABASE_DEFAULT = QUOTENAME(s.[name]) AND fk.[RelatedTable] COLLATE DATABASE_DEFAULT = QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))))
    ORDER BY s.[name], o.[name]
  IF @v_CpStoredTable IS NOT NULL
    RAISERROR('Table %s has a stored name with a letter this database''s code page cannot hold. The package names it, but the name reaches the server as %s and cannot name the table, so nothing is deployed: an empty table would be created under that name beside it, or a foreign key to it dropped. Rename the table to a name the code page holds, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later).', 16, 1, @v_CpStoredTable, @v_CpFoldedTable)

  -- The same for a schema: the package names a table in a stored schema whose name the code page cannot hold, as a declared
  -- table (or its OldName) or the table a declared foreign key references, but the schema's name arrives folded and matches it
  -- only in that form. Deploying would create the table again in a schema of the folded name, where one exists, or drop the
  -- foreign key and fail to put it back. Refused before any change. A schema so named that holds no table the package names
  -- is not refused: a declared table there is new, and lands as any new name does.
  DECLARE @v_CpStoredSchema NVARCHAR(500) = NULL, @v_CpFoldedSchema NVARCHAR(500) = NULL
  SELECT TOP 1 @v_CpStoredSchema = QUOTENAME(sc.[name]), @v_CpFoldedSchema = QUOTENAME(CAST(sc.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))
    FROM sys.schemas sc
    WHERE CAST(CAST(CAST(sc.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(CAST(sc.[name] AS NVARCHAR(MAX)) AS VARBINARY(MAX))
      AND EXISTS (SELECT 1 FROM sys.tables o
                   WHERE o.[schema_id] = sc.[schema_id]
                     AND (EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
                                   WHERE t.[Schema] COLLATE DATABASE_DEFAULT = QUOTENAME(CAST(sc.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))
                                     AND (t.[Name] COLLATE DATABASE_DEFAULT IN (QUOTENAME(o.[name]), QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))))
                                          OR t.[OldName] COLLATE DATABASE_DEFAULT IN (QUOTENAME(o.[name]), QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX))))))
                          OR EXISTS (SELECT 1 FROM #ForeignKeys fk WITH (NOLOCK)
                                      WHERE fk.[RelatedTableSchema] COLLATE DATABASE_DEFAULT = QUOTENAME(CAST(sc.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))
                                        AND fk.[RelatedTable] COLLATE DATABASE_DEFAULT IN (QUOTENAME(o.[name]), QUOTENAME(CAST(o.[name] COLLATE DATABASE_DEFAULT AS VARCHAR(MAX)))))))
    ORDER BY sc.[name]
  IF @v_CpStoredSchema IS NOT NULL
    RAISERROR('Schema %s has a stored name with a letter this database''s code page cannot hold. The package names it, but the name reaches the server as %s and cannot name the schema, so nothing is deployed: a table would be created in a schema of that name, or a foreign key into it dropped. Rename the schema to a name the code page holds, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later).', 16, 1, @v_CpStoredSchema, @v_CpFoldedSchema)

  -- Two declared names the server needs unique that reach it alike: a name with letters the code page cannot hold arrives
  -- changed, so two can arrive the same (or a look-alike and a plain one), and the package can also declare a name twice.
  -- Deploying would drop what the stored names carry and stop part way at the second name. Refused before any change.
  DECLARE @v_DupKind NVARCHAR(20) = NULL, @v_DupScope NVARCHAR(1010) = NULL, @v_DupName NVARCHAR(500) = NULL
  ;WITH d AS (
    SELECT CAST('columns' AS NVARCHAR(20)) AS [Kind], CAST(c.[Schema] + '.' + c.[TableName] AS NVARCHAR(1010)) AS [Scope], CAST(SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) AS NVARCHAR(500)) COLLATE DATABASE_DEFAULT AS [Nm] FROM #Columns c WITH (NOLOCK)
    UNION ALL SELECT 'indexes', i.[Schema] + '.' + i.[TableName], SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) COLLATE DATABASE_DEFAULT FROM #Indexes i WITH (NOLOCK)
    UNION ALL SELECT 'tables or constraints', i.[Schema], SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) COLLATE DATABASE_DEFAULT FROM #Indexes i WITH (NOLOCK) WHERE i.[PrimaryKey] = 1 OR i.[UniqueConstraint] = 1
    UNION ALL SELECT 'tables or constraints', cc.[Schema], SchemaSmith.fn_StripBracketWrapping(cc.[ConstraintName]) COLLATE DATABASE_DEFAULT FROM #CheckConstraints cc WITH (NOLOCK)
    UNION ALL SELECT 'tables or constraints', fk.[Schema], SchemaSmith.fn_StripBracketWrapping(fk.[KeyName]) COLLATE DATABASE_DEFAULT FROM #ForeignKeys fk WITH (NOLOCK)
    UNION ALL SELECT 'tables or constraints', t.[Schema], SchemaSmith.fn_StripBracketWrapping(t.[Name]) COLLATE DATABASE_DEFAULT FROM #Tables t WITH (NOLOCK)
  )
  SELECT TOP 1 @v_DupKind = d.[Kind], @v_DupScope = d.[Scope], @v_DupName = d.[Nm]
    FROM d
    WHERE ISNULL(d.[Nm], '') <> ''
    GROUP BY d.[Kind], d.[Scope], d.[Nm]
    HAVING COUNT(*) > 1
    ORDER BY d.[Kind], d.[Scope], d.[Nm]
  IF @v_DupName IS NOT NULL
    RAISERROR('The package declares two %s in %s that reach the server under the same name, %s. A name with letters this database''s code page cannot hold arrives changed, so two names can arrive alike; or the package declares the name twice. Nothing is deployed. Rename one so that the two differ in letters the code page holds, or deploy to a database with a UTF-8 collation (SQL Server 2019 and later).', 16, 1, @v_DupKind, @v_DupScope, @v_DupName)

  RAISERROR('Handle Table Renames', 10, 100) WITH NOWAIT
  -- #781: the renames this step makes, recorded once it has made them (or, under WhatIf, would make them).
  IF OBJECT_ID('tempdb..#RenamedTables') IS NOT NULL DROP TABLE #RenamedTables
  IF OBJECT_ID('tempdb..#RenamePlan') IS NOT NULL DROP TABLE #RenamePlan
  CREATE TABLE #RenamePlan ([Schema] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [TableName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldName] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL,
                            [Name] NVARCHAR(450) COLLATE DATABASE_DEFAULT NOT NULL, [OldLive] BIT NOT NULL, [NameLive] BIT NOT NULL, [Pass] INT NULL)
  INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
    SELECT t.[Schema], '', t.[OldName], t.[Name], 1, CASE WHEN OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL THEN 0 ELSE 1 END
      FROM #Tables t WITH (NOLOCK)
      WHERE OBJECT_ID(t.[Schema] + '.' + t.[OldName], 'U') IS NOT NULL
  IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
  SELECT [Schema], [OldName], [Name], [Pass] INTO #RenamedTables FROM #RenamePlan
  -- A name a rename frees and the package declares again is a new table.
  IF OBJECT_ID('tempdb..#ReusedTableNames') IS NOT NULL DROP TABLE #ReusedTableNames
  SELECT t.[Schema], t.[Name]
    INTO #ReusedTableNames
    FROM #Tables t WITH (NOLOCK)
    WHERE EXISTS (SELECT 1 FROM #RenamedTables r WHERE r.[Schema] = t.[Schema] AND r.[OldName] = t.[Name])
      AND NOT EXISTS (SELECT 1 FROM #RenamedTables r WHERE r.[Schema] = t.[Schema] AND r.[Name] = t.[Name])
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Rename ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[OldName], '''', ''''''), '%', '%%') + ' to ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'EXEC sp_rename N''' + REPLACE((t.[Schema] + '.' + t.[OldName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Name]), '''', '''''') + ''';' + CHAR(13) + CHAR(10) AS NVARCHAR(MAX))
                           FROM #RenamedTables t WITH (NOLOCK)
                           ORDER BY t.[Pass], t.[Schema], t.[Name]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT @@SPID, 'table', (r.[Schema] + '.' + r.[Name]) COLLATE DATABASE_DEFAULT, CASE WHEN @WhatIf = 1 THEN 'wouldRename' ELSE 'renamed' END,
           (r.[Schema] + '.' + r.[OldName]) COLLATE DATABASE_DEFAULT
      FROM #RenamedTables r WITH (NOLOCK)
  -- What was recorded about its expressions follows a table or column, or each would read as changed.
  DECLARE @v_RenamePass INT = CASE WHEN @WhatIf = 0 THEN (SELECT MIN([Pass]) FROM #RenamedTables) END
  WHILE @v_RenamePass IS NOT NULL
  BEGIN
    DELETE m
      FROM SchemaSmith.ExpressionMap m
      JOIN #RenamedTables r ON m.[ObjectSchema] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[Schema]) AND m.[ObjectTable] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[Name])
      WHERE r.[Pass] = @v_RenamePass
    UPDATE m
      SET [ObjectTable] = SchemaSmith.fn_StripBracketWrapping(r.[Name])
      FROM SchemaSmith.ExpressionMap m
      JOIN #RenamedTables r ON m.[ObjectSchema] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[Schema]) AND m.[ObjectTable] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[OldName])
      WHERE r.[Pass] = @v_RenamePass
    SET @v_RenamePass = (SELECT MIN([Pass]) FROM #RenamedTables WHERE [Pass] > @v_RenamePass)
  END

  -- #781: a preview only prints a rename, so every later step would find the table under its old name and nothing under
  -- the new one, and plan a create and a drop. Under WhatIf the working set names it as the server still does, so the
  -- preview plans what the deploy does after the rename; its audit rows are respelled to the new name in SchemaQuench.
  IF @WhatIf = 1 AND EXISTS (SELECT 1 FROM #RenamedTables WITH (NOLOCK))
  BEGIN
    -- A name declared again is previewed under a name no table has, which SchemaQuench takes back off the audit rows.
    IF OBJECT_ID('tempdb..#PreviewTableNames') IS NOT NULL DROP TABLE #PreviewTableNames
    SELECT [Schema], [Name], [PreviewName] = [OldName]
      INTO #PreviewTableNames
      FROM #RenamedTables
    UNION ALL
    SELECT [Schema], [Name], '[new:' + SUBSTRING([Name], 2, LEN([Name])) FROM #ReusedTableNames
    UPDATE x SET [Name] = r.[PreviewName] FROM #Tables x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[Name]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #Columns x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #Indexes x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #XmlIndexes x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #SpatialIndexes x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #JsonIndexes x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #ForeignKeys x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [RelatedTable] = r.[PreviewName] FROM #ForeignKeys x JOIN #PreviewTableNames r ON r.[Schema] = x.[RelatedTableSchema] AND r.[Name] = x.[RelatedTable]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #CheckConstraints x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #EdgeConstraints x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #Statistics x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #FullTextIndexes x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = r.[PreviewName] FROM #LedgerColumns x JOIN #PreviewTableNames r ON r.[Schema] = x.[Schema] AND r.[Name] = x.[TableName]
    UPDATE x SET [TableName] = SchemaSmith.fn_StripBracketWrapping(r.[PreviewName])
      FROM #ExtendedProperties x JOIN #PreviewTableNames r ON r.[Schema] = SchemaSmith.fn_SafeBracketWrap(x.[Schema]) AND r.[Name] = SchemaSmith.fn_SafeBracketWrap(x.[TableName])
  END

  -- Parse asked before the renames, when a name declared again was still in use.
  UPDATE t
    SET [NewTable] = 1
    FROM #Tables t
    JOIN #ReusedTableNames n ON n.[Schema] = t.[Schema] AND t.[Name] IN (n.[Name], '[new:' + SUBSTRING(n.[Name], 2, LEN(n.[Name])))
    WHERE OBJECT_ID(t.[Schema] + '.' + t.[Name]) IS NULL

  RAISERROR('Drop Objects That Block Column Renames', 10, 100) WITH NOWAIT
  -- sp_rename refuses a column while a check constraint, a computed column, a filtered index or a filtered statistic
  -- reads it (15336, 5074), and will not rename a computed column at all (4928). Those come off here, found through
  -- sys.sql_expression_dependencies, and the passes that add missing computed columns, indexes, statistics and checks
  -- put them back from the package under the new name. One the package does not declare could not be put back, so
  -- the deploy stops by name before anything is dropped.
  DELETE #RenamePlan
  INSERT #RenamePlan ([Schema], [TableName], [OldName], [Name], [OldLive], [NameLive])
    SELECT c.[Schema], c.[TableName], c.[OldName], c.[ColumnName], 1,
           CASE WHEN COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName]), SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), 'AllowsNull') IS NULL THEN 0 ELSE 1 END
      FROM #Columns c WITH (NOLOCK)
      WHERE COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]), 'AllowsNull') IS NOT NULL
  IF EXISTS (SELECT 1 FROM #RenamePlan) EXEC SchemaSmith.OrderRenames
  IF OBJECT_ID('tempdb..#ReusedColumnNames') IS NOT NULL DROP TABLE #ReusedColumnNames
  SELECT c.[Schema], c.[TableName], c.[ColumnName]
    INTO #ReusedColumnNames
    FROM #Columns c WITH (NOLOCK)
    WHERE EXISTS (SELECT 1 FROM #RenamePlan r WHERE r.[Schema] = c.[Schema] AND r.[TableName] = c.[TableName] AND r.[OldName] = c.[ColumnName])
      AND NOT EXISTS (SELECT 1 FROM #RenamePlan r WHERE r.[Schema] = c.[Schema] AND r.[TableName] = c.[TableName] AND r.[Name] = c.[ColumnName])
  IF OBJECT_ID('tempdb..#RenamingColumns') IS NOT NULL DROP TABLE #RenamingColumns
  SELECT c.[Schema], c.[TableName], TableId = OBJECT_ID(c.[Schema] + '.' + c.[TableName]),
         ColumnId = COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]), 'ColumnId')
    INTO #RenamingColumns
    FROM #RenamePlan c

  -- A computed column cannot read another, so the computed columns to drop are one step from a renaming column.
  IF OBJECT_ID('tempdb..#RenameBlockingColumns') IS NOT NULL DROP TABLE #RenameBlockingColumns
  SELECT DISTINCT r.[Schema], r.[TableName], r.TableId, ColumnId = sc.column_id, ColumnName = sc.[name] COLLATE DATABASE_DEFAULT
    INTO #RenameBlockingColumns
    FROM #RenamingColumns r WITH (NOLOCK)
    JOIN sys.computed_columns sc ON sc.[object_id] = r.TableId
    WHERE sc.column_id = r.ColumnId
       OR EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d
                   WHERE d.referencing_class = 1 AND d.referencing_id = r.TableId AND d.referencing_minor_id = sc.column_id
                     AND d.referenced_id = r.TableId AND d.referenced_minor_id = r.ColumnId)

  IF OBJECT_ID('tempdb..#RenameBlockers') IS NOT NULL DROP TABLE #RenameBlockers
  ;WITH ReadColumns AS (SELECT [Schema], [TableName], TableId, ColumnId FROM #RenamingColumns WITH (NOLOCK)
                        UNION SELECT [Schema], [TableName], TableId, ColumnId FROM #RenameBlockingColumns WITH (NOLOCK))
  SELECT DISTINCT b.[Schema], b.[TableName], b.[Kind], b.[ObjectName], b.[ParentColumn], b.[DropOrder],
         [AuditType] = CASE b.[Kind] WHEN 'index' THEN 'index' ELSE 'constraint' END,
         [AuditName] = b.[Schema] + '.' + b.[TableName] + '.' + CASE b.[Kind] WHEN 'check' THEN b.[ObjectName] ELSE QUOTENAME(b.[ObjectName]) END,
         [Declared] = CAST(0 AS BIT)
    INTO #RenameBlockers
    FROM (-- Filtered indexes and statistics, and checks, that read a renaming column or a computed column being dropped
          SELECT rc.[Schema], rc.[TableName],
                 [Kind] = CASE d.referencing_class WHEN 7 THEN 'index' WHEN 9 THEN 'statistic' ELSE 'check' END,
                 [ObjectName] = (CASE d.referencing_class WHEN 7 THEN i.[name] WHEN 9 THEN s.[name] ELSE ck.[name] END) COLLATE DATABASE_DEFAULT,
                 [ParentColumn] = COL_NAME(ck.parent_object_id, NULLIF(ck.parent_column_id, 0)) COLLATE DATABASE_DEFAULT,
                 [DropOrder] = CASE d.referencing_class WHEN 7 THEN 1 WHEN 9 THEN 3 ELSE 4 END
            FROM ReadColumns rc
            JOIN sys.sql_expression_dependencies d ON d.referenced_id = rc.TableId AND d.referenced_minor_id = rc.ColumnId
            LEFT JOIN sys.indexes i ON d.referencing_class = 7 AND i.[object_id] = d.referencing_id AND i.index_id = d.referencing_minor_id
            LEFT JOIN sys.stats s ON d.referencing_class = 9 AND s.[object_id] = d.referencing_id AND s.stats_id = d.referencing_minor_id
            LEFT JOIN sys.check_constraints ck ON d.referencing_class = 1 AND d.referencing_minor_id = 0 AND ck.[object_id] = d.referencing_id
            WHERE i.index_id IS NOT NULL OR s.stats_id IS NOT NULL OR ck.[object_id] IS NOT NULL
          UNION ALL
          -- Indexes, key constraints and created statistics on a computed column being dropped
          SELECT bc.[Schema], bc.[TableName],
                 [Kind] = CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1 THEN 'constraint' ELSE 'index' END,
                 [ObjectName] = i.[name] COLLATE DATABASE_DEFAULT, NULL,
                 [DropOrder] = CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1 THEN 2 ELSE 1 END
            FROM #RenameBlockingColumns bc WITH (NOLOCK)
            JOIN sys.index_columns ic ON ic.[object_id] = bc.TableId AND ic.column_id = bc.ColumnId
            JOIN sys.indexes i ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id
          UNION ALL
          SELECT bc.[Schema], bc.[TableName], 'statistic', s.[name] COLLATE DATABASE_DEFAULT, NULL, 3
            FROM #RenameBlockingColumns bc WITH (NOLOCK)
            JOIN sys.stats_columns sc ON sc.[object_id] = bc.TableId AND sc.column_id = bc.ColumnId
            JOIN sys.stats s ON s.[object_id] = sc.[object_id] AND s.stats_id = sc.stats_id AND s.user_created = 1) b

  -- A column-level check is declared as its column's CheckExpression, under the column's new name when it is the one
  -- being renamed; everything else by its own name.
  UPDATE b SET [Declared] = 1
    FROM #RenameBlockers b
    WHERE (b.[Kind] IN ('index', 'constraint')
           AND EXISTS (SELECT 1 FROM #Indexes i WITH (NOLOCK)
                        WHERE i.[Schema] = b.[Schema] AND i.[TableName] = b.[TableName]
                          AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = b.[ObjectName]))
       OR (b.[Kind] = 'statistic'
           AND EXISTS (SELECT 1 FROM #Statistics s WITH (NOLOCK)
                        WHERE s.[Schema] = b.[Schema] AND s.[TableName] = b.[TableName]
                          AND SchemaSmith.fn_StripBracketWrapping(s.[StatisticName]) = b.[ObjectName]))
       OR (b.[Kind] = 'check'
           AND (EXISTS (SELECT 1 FROM #CheckConstraints k WITH (NOLOCK)
                         WHERE k.[Schema] = b.[Schema] AND k.[TableName] = b.[TableName]
                           AND SchemaSmith.fn_StripBracketWrapping(k.[ConstraintName]) = b.[ObjectName])
                OR EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                            WHERE c.[Schema] = b.[Schema] AND c.[TableName] = b.[TableName]
                              AND b.[ParentColumn] IN (SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]))
                              AND RTRIM(ISNULL(c.[CheckExpression], '')) <> '')))

  DECLARE @v_RenameUndeclared NVARCHAR(MAX) =
    STUFF((SELECT ', ' + x.[Name]
             FROM (SELECT [Name] = b.[Kind] + ' ' + b.[Schema] + '.' + b.[TableName] + '.' + QUOTENAME(b.[ObjectName])
                     FROM #RenameBlockers b WITH (NOLOCK)
                     WHERE b.[Declared] = 0
                   UNION ALL
                   SELECT 'computed column ' + bc.[Schema] + '.' + bc.[TableName] + '.' + QUOTENAME(bc.[ColumnName])
                     FROM #RenameBlockingColumns bc WITH (NOLOCK)
                     WHERE NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                        WHERE c.[Schema] = bc.[Schema] AND c.[TableName] = bc.[TableName]
                                          AND bc.[ColumnName] IN (SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]))
                                          AND RTRIM(ISNULL(c.[ComputedExpression], '')) <> '')) x
             ORDER BY x.[Name]
             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_RenameUndeclared IS NOT NULL
    RAISERROR('A column rename needs %s dropped first, which the package does not declare, so nothing in this run could put it back. Declare it in the table''s JSON, or drop it in a Before script.', 16, 1, @v_RenameUndeclared)

  -- A key a foreign key references cannot be dropped (3725): stop by name before the first drop, not partway through.
  DECLARE @v_RenameReferenced NVARCHAR(MAX) =
    STUFF((SELECT ', ' + QUOTENAME(b.[ObjectName]) + ' (referenced by ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.'
                  + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]) + ')'
             FROM #RenameBlockers b WITH (NOLOCK)
             JOIN sys.indexes i ON i.[object_id] = OBJECT_ID(b.[Schema] + '.' + b.[TableName]) AND i.[name] COLLATE DATABASE_DEFAULT = b.[ObjectName]
             JOIN sys.foreign_keys fk ON fk.referenced_object_id = i.[object_id] AND fk.key_index_id = i.index_id
             WHERE b.[Kind] IN ('index', 'constraint')
             ORDER BY b.[ObjectName], fk.[name]
             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_RenameReferenced IS NOT NULL
    RAISERROR('A column rename needs %s dropped first, and a foreign key references it. Drop the foreign key in a Before script (declare it to have it put back), or rename the column with a migration script.', 16, 1, @v_RenameReferenced)

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping ' + REPLACE(REPLACE(b.[Kind], '''', ''''''), '%', '%%') + ' ' + REPLACE(REPLACE(b.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(b.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(b.[ObjectName]), '''', ''''''), '%', '%%') + ' before a column rename'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE b.[Kind]
                                       WHEN 'index' THEN 'DROP INDEX ' + QUOTENAME(b.[ObjectName]) + ' ON ' + b.[Schema] + '.' + b.[TableName] + ';'
                                       WHEN 'statistic' THEN 'DROP STATISTICS ' + b.[Schema] + '.' + b.[TableName] + '.' + QUOTENAME(b.[ObjectName]) + ';'
                                       ELSE 'ALTER TABLE ' + b.[Schema] + '.' + b.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(b.[ObjectName]) + ';'
                                       END + CHAR(13) + CHAR(10) +
                                  CASE WHEN b.[Kind] = 'statistic' THEN ''
                                       ELSE 'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, N''' + REPLACE(b.[AuditType], '''', '''''') + ''', N''' + REPLACE(b.[AuditName] COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
                                       END AS NVARCHAR(MAX))
                           FROM #RenameBlockers b WITH (NOLOCK)
                           ORDER BY b.[DropOrder], b.[Schema], b.[TableName], b.[ObjectName]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, b.[AuditType], b.[AuditName], 'wouldDrop'
        FROM #RenameBlockers b WITH (NOLOCK)
        WHERE b.[Kind] <> 'statistic'

  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Dropping computed column ' + REPLACE(REPLACE(bc.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(bc.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(bc.[ColumnName]), '''', ''''''), '%', '%%') + ' before a column rename'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + bc.[Schema] + '.' + bc.[TableName] + ' DROP COLUMN ' + QUOTENAME(bc.[ColumnName]) + ';' AS NVARCHAR(MAX))
                           FROM #RenameBlockingColumns bc WITH (NOLOCK)
                           ORDER BY bc.[Schema], bc.[TableName], bc.ColumnId
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  -- Parse flagged them as existing; the computed-column pass adds only what is new.
  IF @WhatIf = 0
    UPDATE c SET [NewColumn] = 1
      FROM #Columns c
      JOIN #RenameBlockingColumns bc WITH (NOLOCK) ON bc.[Schema] = c.[Schema] AND bc.[TableName] = c.[TableName]
                                               AND bc.[ColumnName] IN (SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]))
      WHERE RTRIM(ISNULL(c.[ComputedExpression], '')) <> ''

  RAISERROR('Handle Column Renames', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#RenamedColumns') IS NOT NULL DROP TABLE #RenamedColumns
  -- Without a computed column dropped above: it is added back under its new name.
  SELECT c.[Schema], c.[TableName], c.[OldName], [ColumnName] = c.[Name], c.[Pass]
    INTO #RenamedColumns
    FROM #RenamePlan c
    WHERE COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName]), SchemaSmith.fn_StripBracketWrapping(c.[OldName]), 'AllowsNull') IS NOT NULL
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Rename ' + REPLACE(REPLACE(c.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[OldName], '''', ''''''), '%', '%%') + ' to ' + REPLACE(REPLACE(c.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(c.[ColumnName], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'EXEC sp_rename N''' + REPLACE((c.[Schema] + '.' + c.[TableName] + '.' + c.[OldName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), '''', '''''') + ''', ''COLUMN'';' + CHAR(13) + CHAR(10) AS NVARCHAR(MAX))
                           FROM #RenamedColumns c WITH (NOLOCK)
                           ORDER BY c.[Pass], c.[Schema], c.[TableName], c.[ColumnName]
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    SELECT @@SPID, 'column', (r.[Schema] + '.' + r.[TableName] + '.' + r.[ColumnName]) COLLATE DATABASE_DEFAULT, CASE WHEN @WhatIf = 1 THEN 'wouldRename' ELSE 'renamed' END,
           (r.[Schema] + '.' + r.[TableName] + '.' + r.[OldName]) COLLATE DATABASE_DEFAULT
      FROM #RenamedColumns r WITH (NOLOCK)
  SET @v_RenamePass = CASE WHEN @WhatIf = 0 THEN (SELECT MIN([Pass]) FROM #RenamedColumns) END
  WHILE @v_RenamePass IS NOT NULL
  BEGIN
    DELETE m
      FROM SchemaSmith.ExpressionMap m
      JOIN #RenamedColumns r ON m.[ObjectSchema] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[Schema]) AND m.[ObjectTable] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[TableName])
                            AND m.[ObjectKind] = 'COLUMN' AND m.[ObjectName] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[ColumnName])
      WHERE r.[Pass] = @v_RenamePass
    UPDATE m
      SET [ObjectName] = SchemaSmith.fn_StripBracketWrapping(r.[ColumnName])
      FROM SchemaSmith.ExpressionMap m
      JOIN #RenamedColumns r ON m.[ObjectSchema] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[Schema]) AND m.[ObjectTable] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[TableName])
                            AND m.[ObjectKind] = 'COLUMN' AND m.[ObjectName] COLLATE DATABASE_DEFAULT = SchemaSmith.fn_StripBracketWrapping(r.[OldName])
      WHERE r.[Pass] = @v_RenamePass
    SET @v_RenamePass = (SELECT MIN([Pass]) FROM #RenamedColumns WHERE [Pass] > @v_RenamePass)
  END

  -- #781: as for tables above, under WhatIf the working set names a renamed column as the server still does, in its own
  -- row and in every column list that names it (lists are bracketed by parse). Expressions are left as written.
  IF @WhatIf = 1 AND EXISTS (SELECT 1 FROM #RenamedColumns WITH (NOLOCK))
  BEGIN
    -- What the deploy drops before the rename and the later passes put back, which this preview's later passes find in place.
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, b.[AuditType], b.[AuditName], 'wouldCreate'
        FROM #RenameBlockers b WITH (NOLOCK)
        WHERE b.[Kind] <> 'statistic'
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'column', (bc.[Schema] + '.' + bc.[TableName] + '.' + QUOTENAME(bc.[ColumnName])) COLLATE DATABASE_DEFAULT, 'wouldCreate'
        FROM #RenameBlockingColumns bc WITH (NOLOCK)

    DECLARE @v_RnSchema NVARCHAR(500), @v_RnTable NVARCHAR(500), @v_RnOld NVARCHAR(500), @v_RnNew NVARCHAR(500)
    DECLARE RenamedColumnCursor CURSOR LOCAL FAST_FORWARD FOR
      -- A name declared again moves aside first; then the last rename of a chain, so no name is taken back twice.
      SELECT x.[Schema], x.[TableName], x.[OldName], x.[ColumnName]
        FROM (SELECT [Schema], [TableName], [OldName] = '[new:' + SUBSTRING([ColumnName], 2, LEN([ColumnName])), [ColumnName], [Pass] = 2147483647 FROM #ReusedColumnNames
              UNION ALL
              SELECT [Schema], [TableName], [OldName], [ColumnName], [Pass] FROM #RenamedColumns) x
        ORDER BY x.[Pass] DESC
    OPEN RenamedColumnCursor
    FETCH NEXT FROM RenamedColumnCursor INTO @v_RnSchema, @v_RnTable, @v_RnOld, @v_RnNew
    WHILE @@FETCH_STATUS = 0
    BEGIN
      UPDATE #Columns SET [ColumnName] = @v_RnOld WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable AND [ColumnName] = @v_RnNew
      UPDATE #Tables SET [PartitionColumn] = @v_RnOld WHERE [Schema] = @v_RnSchema AND [Name] = @v_RnTable AND [PartitionColumn] = @v_RnNew
      UPDATE #Indexes
         SET [IndexColumns] = REPLACE([IndexColumns], @v_RnNew, @v_RnOld),
             [Order] = REPLACE([Order], @v_RnNew, @v_RnOld),
             [PartitionColumn] = CASE WHEN [PartitionColumn] = @v_RnNew THEN @v_RnOld ELSE [PartitionColumn] END,
             -- Included columns are kept sorted, as they are read back.
             [IncludeColumns] = STUFF((SELECT ',' + REPLACE(s.[value], @v_RnNew, @v_RnOld)
                                         FROM SchemaSmith.fn_SplitList([IncludeColumns], ',') s
                                         ORDER BY REPLACE(s.[value], @v_RnNew, @v_RnOld)
                                         FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')
       WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable
      UPDATE #XmlIndexes SET [Column] = @v_RnOld WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable AND [Column] = @v_RnNew
      UPDATE #SpatialIndexes SET [Column] = @v_RnOld WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable AND [Column] = @v_RnNew
      UPDATE #JsonIndexes SET [Column] = @v_RnOld WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable AND [Column] = @v_RnNew
      UPDATE #ForeignKeys SET [Columns] = REPLACE([Columns], @v_RnNew, @v_RnOld) WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable
      UPDATE #ForeignKeys SET [RelatedColumns] = REPLACE([RelatedColumns], @v_RnNew, @v_RnOld) WHERE [RelatedTableSchema] = @v_RnSchema AND [RelatedTable] = @v_RnTable
      UPDATE #Statistics SET [Columns] = REPLACE([Columns], @v_RnNew, @v_RnOld) WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable
      UPDATE #FullTextIndexes SET [Columns] = REPLACE([Columns], @v_RnNew, @v_RnOld) WHERE [Schema] = @v_RnSchema AND [TableName] = @v_RnTable
      UPDATE #ExtendedProperties SET [ObjectName] = SchemaSmith.fn_StripBracketWrapping(@v_RnOld)
       WHERE [ObjectType] = 'column' AND SchemaSmith.fn_SafeBracketWrap([Schema]) = @v_RnSchema AND SchemaSmith.fn_SafeBracketWrap([TableName]) = @v_RnTable
         AND SchemaSmith.fn_SafeBracketWrap([ObjectName]) = @v_RnNew
      FETCH NEXT FROM RenamedColumnCursor INTO @v_RnSchema, @v_RnTable, @v_RnOld, @v_RnNew
    END
    CLOSE RenamedColumnCursor
    DEALLOCATE RenamedColumnCursor
  END

  IF OBJECT_ID('SchemaSmith.CustomTableRestore') IS NOT NULL
  BEGIN
    RAISERROR('Attempt custom table restore for tables being added in case they were custom dropped previously', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('EXEC SchemaSmith.CustomTableRestore N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Schema]), '''', '''''') + ''', N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(t.[Name]), '''', '''''') + ''';' AS NVARCHAR(MAX))
                             FROM #Tables t WITH (NOLOCK)
                             WHERE NewTable = 1
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ' Restored'', 10, 100) WITH NOWAIT;' AS NVARCHAR(MAX))
                             FROM #Tables t WITH (NOLOCK)
                             WHERE NewTable = 1
                               AND OBJECT_ID([Schema] + '.' + [Name], 'U') IS NOT NULL
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  END

  -- IDEMPOTENCY REFRESH -- this proc is re-EXECed on retryable contention, and it must survive that.
  --
  -- Re-derive both flags against the live catalog, so a declared object that ALREADY EXISTS is routed to
  -- the reconcile passes instead of having its creation replayed.
  --
  -- WHY THIS IS HERE ON *THIS* ENGINE, stated carefully, because the obvious reason is wrong. On the MySQL
  -- family the reason is a contention retry: there the quench proc is re-CALLed on its own, while the flags
  -- were computed by an earlier command, so a replay re-creates whatever the failed attempt already made.
  -- **SQL Server does not have that exposure.** DatabaseQuench sends the parse FILL half and the quench in
  -- ONE command text, and the fill TRUNCATEs and re-derives the working set -- ParseTableJsonIntoTempTables
  -- says so explicitly ("the fill half has to be safe to run twice against the same working set"). So a
  -- retry here already re-computes the flags, and this UPDATE is not what makes the retry safe.
  --
  -- What it DOES fix on this engine is a SIMULTANEOUS TABLE AND COLUMN RENAME, which has nothing to do with
  -- retries. Declare table a -> b and, inside it, column x -> y. All three of parse's NewColumn exclusions
  -- miss: y does not exist under a, and b does not exist yet, so x-under-b misses too. NewColumn stays 1.
  -- Both rename passes above then run, y now genuinely exists, and the add-columns pass emitted
  -- ALTER TABLE b ADD y -> "Column names in each table must be unique". Placed after both renames, this
  -- clears the flag and the deploy converges. That is the testable justification, and it needs no
  -- contention harness.
  --
  -- ON A FIRST PASS THIS CHANGES NOTHING: nothing declared-new exists yet, so neither UPDATE matches a row.
  --
  -- THE TABLE HALF WAS ALREADY HERE, gated behind IF OBJECT_ID('SchemaSmith.CustomTableRestore') IS NOT NULL
  -- -- a hook almost no deployment installs. Ungating it changes nothing for hook users: it was the last
  -- statement inside that block and it is now the first after it, so the order relative to the restore calls
  -- is unchanged.
  --
  -- THE 'U' TYPE FILTER IS LOAD-BEARING, NOT TIDINESS. Parse asks OBJECT_ID(..., 'U'); without the same
  -- filter here, "exists" is strictly wider than the flag being cleared. OBJECT_ID with no type resolves a
  -- VIEW, and COLUMNPROPERTY returns a ColumnId for a view's columns (both measured on 2022) -- so a package
  -- declaring a table where a VIEW of that name exists, the ordinary "replace the view with a real table"
  -- migration, had both flags cleared and was SILENTLY SKIPPED, reporting success with the table absent.
  -- Before ungating, that case failed loudly with Msg 2714, which names the object. Losing an accurate error
  -- for a silent no-op is strictly worse than the bug being fixed.
  UPDATE #Tables
    SET NewTable = 0
    WHERE NewTable = 1
      AND OBJECT_ID([Schema] + '.' + [Name], 'U') IS NOT NULL

  UPDATE #Columns
    SET NewColumn = 0
    WHERE NewColumn = 1
      AND COLUMNPROPERTY(OBJECT_ID([Schema] + '.' + [TableName], 'U'),
                         SchemaSmith.fn_StripBracketWrapping([ColumnName]), 'ColumnId') IS NOT NULL

  -- And the other way: parse looked for a renamed table's columns under the name another table still had, and for a column
  -- whose name a rename has since freed. Asked again for those tables only.
  IF EXISTS (SELECT 1 FROM #RenamedTables) OR EXISTS (SELECT 1 FROM #RenamedColumns)
    UPDATE c
      SET NewColumn = 1
      FROM #Columns c
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = c.[Schema] AND t.[Name] = c.[TableName]
      WHERE c.NewColumn = 0
        AND (t.NewTable = 0 OR RTRIM(ISNULL(c.[ComputedExpression], '')) <> '')
        AND COLUMNPROPERTY(OBJECT_ID(c.[Schema] + '.' + c.[TableName], 'U'), SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), 'ColumnId') IS NULL
        AND (EXISTS (SELECT 1 FROM #RenamedTables r WHERE r.[Schema] = c.[Schema] AND c.[TableName] IN (r.[Name], r.[OldName], '[new:' + SUBSTRING(r.[OldName], 2, LEN(r.[OldName]))))
             OR EXISTS (SELECT 1 FROM #RenamedColumns r WHERE r.[Schema] = c.[Schema] AND r.[TableName] = c.[TableName]))

  -- A table still new here is created below, so a ProductOwnership row under its name (a memory-optimized table's),
  -- whichever product wrote it, describes a table that is gone. Left, it would claim the new table.
  IF @WhatIf = 0
    DELETE po
      FROM SchemaSmith.ProductOwnership po
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] COLLATE DATABASE_DEFAULT = po.[Schema] COLLATE DATABASE_DEFAULT
                                  AND t.[Name] COLLATE DATABASE_DEFAULT = QUOTENAME(po.[TableName]) COLLATE DATABASE_DEFAULT
      WHERE t.NewTable = 1


  -- TEXTIMAGE_ON is REJECTED by SQL Server (error 1709) on a table with no large-object column, and that
  -- message names neither the table nor the property. A template-level declaration would otherwise break
  -- every ordinary table in the package. FILESTREAM columns are deliberately excluded -- 1709 says
  -- "non-FILESTREAM varbinary(max)", and a FILESTREAM column does not satisfy the clause.
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
              WHERE t.[TextImageFileGroup] IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                 WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name]
                                   AND ISNULL(c.[FileStream], 0) = 0
                                   AND (UPPER(REPLACE(c.[DataType], ' ', '') COLLATE Latin1_General_BIN2) LIKE '%(MAX)%'
                                        OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) IN ('TEXT', 'NTEXT', 'IMAGE', 'XML')
                                        OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) LIKE 'XML(%')))
  BEGIN
    DECLARE @v_NoLobTable NVARCHAR(1010)
    SELECT TOP 1 @v_NoLobTable = t.[Schema] + '.' + t.[Name]
      FROM #Tables t WITH (NOLOCK)
     WHERE t.[TextImageFileGroup] IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                        WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name]
                          AND ISNULL(c.[FileStream], 0) = 0
                          AND (UPPER(REPLACE(c.[DataType], ' ', '') COLLATE Latin1_General_BIN2) LIKE '%(MAX)%'
                               OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) IN ('TEXT', 'NTEXT', 'IMAGE', 'XML')
                               OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) LIKE 'XML(%'))
    RAISERROR('Table %s declares TextImageFileGroup but has no large-object column to place. SQL Server rejects TEXTIMAGE_ON on such a table (error 1709). Large-object columns are text, ntext, image, xml, and the (MAX) types -- a FILESTREAM column does not count. Remove TextImageFileGroup, or declare a large-object column.', 16, 1, @v_NoLobTable)
  END

  -- SQL Server adds no column set to a table that already has a sparse column (1734). Refused here, so that a preview says so.
  DECLARE @v_SetBesideSparse NVARCHAR(MAX) = STUFF((
    SELECT ', ' + c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName]
      FROM #Columns c WITH (NOLOCK)
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = c.[Schema] AND t.[Name] = c.[TableName]
     WHERE t.[NewTable] = 0 AND c.[NewColumn] = 1 AND c.[IsColumnSet] = 1
       AND EXISTS (SELECT 1 FROM sys.columns s WHERE s.[object_id] = OBJECT_ID(c.[Schema] + '.' + c.[TableName]) AND s.is_sparse = 1)
     ORDER BY c.[Schema], c.[TableName], c.[ColumnName] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_SetBesideSparse IS NOT NULL
  BEGIN
    IF LEN(@v_SetBesideSparse) > 1000 SET @v_SetBesideSparse = LEFT(@v_SetBesideSparse, 1000) + '...'
    RAISERROR('A column set cannot be added to a table that already has a sparse column: %s. SQL Server refuses it. Nothing was changed. A table gets its column set when it is created, or in the deploy that adds its first sparse columns.', 16, 1, @v_SetBesideSparse)
  END

  -- THE COLUMNS OF THE TABLES BEING CREATED, KEYED ONCE.
  --
  -- The CREATE TABLE text below is assembled with correlated subqueries over #Columns, one per table.
  -- #Columns stores every identifier as NVARCHAR(MAX), which cannot be indexed, so each of those
  -- subqueries scanned the whole column set and compared two LOB values to find its table's rows. On a
  -- 1,783-table model (33,877 columns) that is ~60 million LOB comparisons, and building this one
  -- statement's string measured 62,254 ms -- six times the entire JSON parse that precedes it, and paid
  -- on a real deploy exactly as it is under WhatIf.
  --
  -- Narrowing the join keys once, into something that can carry a clustered index, turns each of those
  -- scans into a seek. The per-column decisions the subqueries used to re-evaluate are resolved here
  -- too, so the correlated part is reduced to a lookup.
  -- OBJECT_ID form, not DROP TABLE IF EXISTS: that syntax is SQL Server 2016+ and this procedure is
  -- kindled on every supported version down to 2008. Using it here failed the kindle outright on
  -- 2008 R2, 2012 and 2014 with 'Incorrect syntax near the keyword IF' -- so no test ran at all on
  -- those instances, which is how it reached the genuine-binary sweep rather than a unit test.
  IF OBJECT_ID('tempdb..#AddTableColumns') IS NOT NULL DROP TABLE #AddTableColumns
  CREATE TABLE #AddTableColumns
  (
    [KeySchema] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [KeyTableName] NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    [_RowId] BIGINT NULL,
    [ColumnScript] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL,
    -- Whether the column belongs in the CREATE at all: computed columns and the FILESTREAM column are
    -- added afterwards, the latter because it needs a unique constraint first.
    [InCreate] BIT NOT NULL,
    [SparseOrColumnSet] BIT NOT NULL,
    [NewColumn] BIT NOT NULL,
    -- ANSI_PADDING is fixed when a column is created, and every ALTER COLUMN pads it whatever the session says. So a
    -- table or ADD holding an unpadded column runs under SET ANSI_PADDING OFF, and the padded character columns
    -- created alongside it are padded again afterwards with RepadScript, an ALTER COLUMN that changes nothing else.
    [PaddingOff] BIT NOT NULL,
    [RepadScript] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL
  )
  INSERT INTO #AddTableColumns ([KeySchema], [KeyTableName], [_RowId], [ColumnScript], [InCreate], [SparseOrColumnSet], [NewColumn], [PaddingOff], [RepadScript])
  SELECT CONVERT(NVARCHAR(200), c.[Schema]), CONVERT(NVARCHAR(200), c.[TableName]), c.[_RowId], c.[ColumnScript],
         CONVERT(BIT, CASE WHEN RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0 THEN 1 ELSE 0 END),
         CONVERT(BIT, CASE WHEN ISNULL(c.[Sparse], 0) = 1 OR ISNULL(c.[IsColumnSet], 0) = 1 THEN 1 ELSE 0 END),
         ISNULL(c.[NewColumn], 0),
         CONVERT(BIT, CASE WHEN c.[PaddingApplies] = 1 AND c.[AnsiPadding] = 0 THEN 1 ELSE 0 END),
         CASE WHEN c.[PaddingApplies] = 1 AND ISNULL(c.[AnsiPadding], 1) = 1
              THEN c.[ColumnName] + ' ' + SchemaSmith.fn_NormalizeDataType(c.[DataType]) +
                   CASE WHEN RTRIM(ISNULL(c.[Collation], '')) NOT IN ('IGNORE', '') THEN ' COLLATE ' + c.[Collation] ELSE '' END +
                   CASE WHEN ISNULL(c.[Sparse], 0) = 1 THEN ' SPARSE' ELSE '' END +
                   CASE WHEN ISNULL(c.[Nullable], 0) = 1 THEN ' NULL' ELSE ' NOT NULL' END
              END
    FROM #Columns c WITH (NOLOCK);
  CREATE CLUSTERED INDEX [ix_AddTableColumns] ON #AddTableColumns ([KeySchema], [KeyTableName], [_RowId]);

  RAISERROR('Add New Tables', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding new table ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') +
                                  REPLACE(CASE WHEN RTRIM(ISNULL(t.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(t.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  -- The statement runs inside EXEC(N'...'), so every quote in it -- a name's, a default's -- is doubled, once.
                                  'EXEC(N''' + REPLACE((CASE WHEN t.[HasPaddingOff] = 1 THEN 'SET ANSI_PADDING OFF; ' ELSE '' END +
                                  'CREATE TABLE ' + t.[Schema] + '.' + t.[Name] +
                                  -- An edge table may have no columns of its own, and then takes no column list: an empty one made the whole
                                  -- statement NULL, which dropped the table from the batch without a word.
                                  ISNULL(' (' + ScriptColumns + InlineIndexes + ')', '') +
                                  -- Filegroup placement (#filegroups): ON comes right after the column list,
                                  -- BEFORE the WITH clause, per CREATE TABLE's own grammar. Existence was
                                  -- already validated above, so this can emit unconditionally.
                                  -- Graph tables (#graph): AS NODE / AS EDGE follows the column list.
                                  -- Create-time only -- SQL Server has no ALTER for it -- so a change on an
                                  -- existing table is refused in ModifiedTableQuench rather than attempted.
                                  CASE WHEN t.[GraphType] = 'Node' THEN ' AS NODE'
                                       WHEN t.[GraphType] = 'Edge' THEN ' AS EDGE' ELSE '' END +
                                  -- Partition placement wins over FileGroup because the two cannot both be
                                  -- declared -- validated above -- so this is a branch, not a precedence
                                  -- rule. ON <scheme>(<column>) is the same clause slot as ON <filegroup>.
                                  CASE WHEN t.[PartitionScheme] IS NOT NULL THEN ' ON ' + t.[PartitionScheme] + '(' + t.[PartitionColumn] + ')'
                                       WHEN t.[FileGroup] IS NOT NULL THEN ' ON ' + t.[FileGroup] ELSE '' END +
                                  -- TEXTIMAGE_ON follows ON, in SQL Server's own clause order. FILESTREAM_ON
                                  -- deliberately does NOT appear here: the FILESTREAM column is withheld from
                                  -- this CREATE (it needs a unique constraint first, see FileStreamColumnQuench),
                                  -- so the table has no FILESTREAM column yet and the clause is rejected.
                                  -- It is applied there instead, by ALTER, before the column is added.
                                  -- Both are create-time only; a change on a deployed table is refused in
                                  -- ModifiedTableQuench rather than silently ignored.
                                  CASE WHEN t.[TextImageFileGroup] IS NOT NULL THEN ' TEXTIMAGE_ON ' + t.[TextImageFileGroup] ELSE '' END +
                                  -- Sparse columns and a COLUMN_SET are incompatible with data compression, and SQL Server 2008
                                  -- REJECTS the clause outright on such a table -- even DATA_COMPRESSION=NONE. Modern servers
                                  -- accept the redundant NONE, so this only fails at the floor, where the XML ingest path runs.
                                  -- One WITH clause, built from whatever applies. Ledger and
                                  -- DATA_COMPRESSION are legal together but must share a single WITH,
                                  -- so each part contributes ', <option>' and the leading comma is
                                  -- stripped once. An empty list emits no WITH at all, which is what
                                  -- keeps a table with neither exactly as it was before ledger existed.
                                  CASE WHEN t.[WithOptions] <> '' THEN ' WITH (' + STUFF(t.[WithOptions], 1, 2, '') + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', '''''') + ''');' + CHAR(13) + CHAR(10) +
                                  CASE WHEN t.[HasPaddingOff] = 1 AND t.[RepadScripts] IS NOT NULL
                                       THEN 'EXEC(N''SET ANSI_PADDING ON; ' + REPLACE(t.[RepadScripts], '''', '''''') + ';'');' + CHAR(13) + CHAR(10) ELSE '' END +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''table'', N''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');' AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        HasPaddingOff = CASE WHEN t.[MemoryOptimized] = 0
                                                              AND EXISTS (SELECT 1 FROM #AddTableColumns C2 WITH (NOLOCK)
                                                                           WHERE C2.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND C2.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name])
                                                                             AND C2.[InCreate] = 1 AND C2.[PaddingOff] = 1) THEN 1 ELSE 0 END,
                                        RepadScripts = STUFF((SELECT '; ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ALTER COLUMN ' + c.[RepadScript]
                                                                FROM #AddTableColumns c WITH (NOLOCK)
                                                               WHERE c.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND c.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name])
                                                                 AND c.[InCreate] = 1 AND c.[RepadScript] IS NOT NULL
                                                               ORDER BY c.[_RowId] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        t.[CompressionType], t.[XmlCompression], t.[FileGroup], t.[PartitionScheme], t.[PartitionColumn], t.[FileStreamFileGroup], t.[TextImageFileGroup], t.[VariantName], t.[GraphType], t.[MemoryOptimized],
                                        -- Memory-optimized indexes must be declared INLINE in the CREATE TABLE
                                        -- (#J1) -- CREATE INDEX is rejected on such a table. Built here from
                                        -- #Indexes; each is NONCLUSTERED (the only kind a memory-optimized
                                        -- table has), HASH with a BUCKET_COUNT when one is declared, and a
                                        -- range index otherwise. The PK is a named constraint; the rest are
                                        -- INDEX clauses. Empty for an ordinary disk table, so nothing changes
                                        -- for one. The ordinary index passes skip memory-optimized tables.
                                        InlineIndexes = CASE WHEN t.[MemoryOptimized] = 1 THEN
                                            ISNULL((SELECT ', ' + SchemaSmith.fn_MemoryOptimizedIndexClause(I.[IndexName], I.[IndexColumns], I.[PrimaryKey], I.[Unique], I.[UniqueConstraint], I.[ColumnStore], I.[BucketCount])
                                                     FROM #Indexes I WITH (NOLOCK)
                                                    WHERE I.[Schema] = t.[Schema] AND I.[TableName] = t.[Name]
                                                    ORDER BY I.[PrimaryKey] DESC, I.[IndexName]
                                                    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')
                                          ELSE '' END,
                                        WithOptions =
                                            -- LEDGER_VIEW only when the package names a member of it; the rest take the engine's defaults.
                                            CASE t.[Ledger] WHEN 'AppendOnly' THEN ', LEDGER = ON (APPEND_ONLY = ON' + ISNULL(', ' + lv.[Clause], '') + ')'
                                                            WHEN 'Updatable'  THEN ', SYSTEM_VERSIONING = ON, LEDGER = ON' + ISNULL(' (' + lv.[Clause] + ')', '')
                                                            ELSE '' END +
                                            -- Memory-optimized (#J1): the WITH that switches on the Hekaton
                                            -- storage engine. DURABILITY defaults to SCHEMA_AND_DATA in the parse.
                                            CASE WHEN t.[MemoryOptimized] = 1 THEN ', MEMORY_OPTIMIZED = ON, DURABILITY = ' + t.[Durability] ELSE '' END +
                                            -- Sparse columns and a COLUMN_SET are incompatible with data compression, and SQL
                                            -- Server 2008 REJECTS the clause outright on such a table -- even DATA_COMPRESSION=NONE.
                                            -- Memory-optimized tables reject DATA_COMPRESSION (and XML_COMPRESSION)
                                            -- outright -- the in-memory engine has no page compression -- so both
                                            -- are suppressed for them here.
                                            CASE WHEN t.[MemoryOptimized] = 0
                                                  AND NOT EXISTS (SELECT 1 FROM #Columns C2 WITH (NOLOCK)
                                                                   WHERE C2.[Schema] = t.[Schema] AND C2.[TableName] = t.[Name]
                                                                     AND (ISNULL(C2.[Sparse], 0) = 1 OR ISNULL(C2.[IsColumnSet], 0) = 1))
                                                      AND ISNULL(t.[CompressionType], 'NONE') IN ('NONE', 'ROW', 'PAGE')
                                                 THEN ', DATA_COMPRESSION=' + ISNULL(t.[CompressionType], 'NONE') ELSE '' END +
                                            -- XML_COMPRESSION joins the same WITH list. Independent of
                                            -- DATA_COMPRESSION -- a table can carry both -- and unaffected by
                                            -- the sparse/COLUMN_SET restriction above, which is specific to data
                                            -- compression. Gated on 2022 by VALUE (fn_ServerMajorVersion), which
                                            -- is safe anywhere; only the CATALOG READ in extraction needs
                                            -- kindle-time composition, because that names a column.
                                            CASE WHEN ISNULL(t.[XmlCompression], 0) = 1 AND t.[MemoryOptimized] = 0 AND SchemaSmith.fn_ServerMajorVersion() >= 16
                                                 THEN ', XML_COMPRESSION = ON' ELSE '' END,
                                        HasSparseOrColumnSet = CASE WHEN EXISTS (SELECT 1 FROM #AddTableColumns C2 WITH (NOLOCK)
                                                                                  WHERE C2.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND C2.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name])
                                                                                    AND C2.[SparseOrColumnSet] = 1) THEN 1 ELSE 0 END,
                                        ScriptColumns = STUFF((SELECT ', ' + [ColumnScript] FROM #AddTableColumns c WITH (NOLOCK) WHERE c.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND c.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name]) AND c.[InCreate] = 1 ORDER BY c.[_RowId] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                           CROSS APPLY (SELECT [Clause] = CASE WHEN COALESCE(t.[LedgerViewSchema], t.[LedgerViewName], t.[LedgerTransactionIdColumn], t.[LedgerSequenceNumberColumn],
                                                                           t.[LedgerOperationTypeColumn], t.[LedgerOperationTypeDescColumn]) IS NOT NULL
                                                              THEN 'LEDGER_VIEW = ' + ISNULL(t.[LedgerViewSchema], t.[Schema]) + '.' +
                                                                   ISNULL(t.[LedgerViewName], SchemaSmith.fn_SafeBracketWrap(SchemaSmith.fn_StripBracketWrapping(t.[Name]) + '_Ledger')) +
                                                                   ISNULL(' (' + STUFF(ISNULL(', TRANSACTION_ID_COLUMN_NAME = ' + t.[LedgerTransactionIdColumn], '') +
                                                                                       ISNULL(', SEQUENCE_NUMBER_COLUMN_NAME = ' + t.[LedgerSequenceNumberColumn], '') +
                                                                                       ISNULL(', OPERATION_TYPE_COLUMN_NAME = ' + t.[LedgerOperationTypeColumn], '') +
                                                                                       ISNULL(', OPERATION_TYPE_DESC_COLUMN_NAME = ' + t.[LedgerOperationTypeDescColumn], ''), 1, 2, '') + ')', '')
                                                         END) lv
                                   WHERE NewTable = 1) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  -- Object-change audit (#363): WhatIf twin of the embedded 'table'/'created' row above. That row
  -- rides the CREATE TABLE DDL (executed only on a real run); under WhatIf the DDL is printed, so
  -- capture the would-create here from the same #Tables state.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'table', t.[Schema] + '.' + t.[Name], 'wouldCreate'
        FROM #Tables t WITH (NOLOCK) WHERE NewTable = 1

  RAISERROR('Add New Physical Columns', 10, 100) WITH NOWAIT
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding ' + REPLACE(REPLACE(CAST(ColumnCount AS NVARCHAR(100)), '''', ''''''), '%', '%%') + ' new columns to ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') +
                                  REPLACE(REPLACE((CASE WHEN RTRIM(ISNULL(VariantList, '')) <> '' THEN ' (variant: ' + VariantList + ')' ELSE '' END) COLLATE DATABASE_DEFAULT, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  CASE WHEN t.[HasPaddingOff] = 1 THEN 'SET ANSI_PADDING OFF;' + CHAR(13) + CHAR(10) ELSE '' END +
                                  'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ADD ' + ColumnScripts + ';' +
                                  CASE WHEN t.[HasPaddingOff] = 1
                                       THEN CHAR(13) + CHAR(10) + 'SET ANSI_PADDING ON;' +
                                            ISNULL(CHAR(13) + CHAR(10) + 'EXEC(''' + REPLACE(t.[RepadScripts], '''', '''''') + ';'');', '')
                                       ELSE '' END AS NVARCHAR(MAX))
                           FROM (SELECT t.[Schema], t.[Name],
                                        HasPaddingOff = CASE WHEN EXISTS (SELECT 1 FROM #AddTableColumns C2 WITH (NOLOCK)
                                                                           WHERE C2.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND C2.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name])
                                                                             AND C2.[NewColumn] = 1 AND C2.[InCreate] = 1 AND C2.[PaddingOff] = 1) THEN 1 ELSE 0 END,
                                        RepadScripts = STUFF((SELECT '; ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ALTER COLUMN ' + c.[RepadScript]
                                                                FROM #AddTableColumns c WITH (NOLOCK)
                                                               WHERE c.[KeySchema] = CONVERT(NVARCHAR(200), t.[Schema]) AND c.[KeyTableName] = CONVERT(NVARCHAR(200), t.[Name])
                                                                 AND c.[NewColumn] = 1 AND c.[InCreate] = 1 AND c.[RepadScript] IS NOT NULL
                                                               ORDER BY c.[_RowId] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        ColumnScripts = STUFF((SELECT ', ' + CAST([ColumnScript] +
                                                              -- WITH VALUES is an ALTER-only clause, and it is per COLUMN, not per statement:
                                                              -- one column in a multi-column ADD can carry it while its neighbours do not
                                                              -- (verified live). It must follow DEFAULT, which is the last clause ColumnScript
                                                              -- emits. Guarded on a default being present because WITH VALUES without one is a
                                                              -- SYNTAX error, not a no-op -- it would fail the whole batch. A column authored
                                                              -- that way is reported by --Validate rather than silently dropped here.
                                                              CASE WHEN ISNULL(c.[BackfillExistingRows], 0) = 1 AND RTRIM(ISNULL(c.[Default], '')) <> ''
                                                                   THEN ' WITH VALUES' ELSE '' END
                                                         AS NVARCHAR(MAX)) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0 ORDER BY c.[_RowId] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, ''),
                                        ColumnCount = (SELECT COUNT(*) FROM #Columns c WITH (NOLOCK) WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0),
                                        VariantList = STUFF((SELECT ', ' + CAST(REPLACE(RTRIM(c.[VariantName]), '''', '''''') AS NVARCHAR(MAX))
                                                               FROM #Columns c WITH (NOLOCK)
                                                               WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0
                                                                 AND RTRIM(ISNULL(c.[VariantName], '')) <> '' FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
                                   FROM #Tables t WITH (NOLOCK)
                                   WHERE NewTable = 0
                                     AND EXISTS (SELECT * FROM #Columns c WHERE c.[Schema] = t.[Schema] AND c.[TableName] = t.[Name] AND c.NewColumn = 1 AND RTRIM(ISNULL([ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0)) t
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)

  IF OBJECT_ID('tempdb..#AddTableColumns') IS NOT NULL DROP TABLE #AddTableColumns

  -- Object-change audit (#243 E5, #363): one row per physical column added to an EXISTING table. New
  -- tables' columns are covered by the table/created row above, so NewTable = 0 only. Per-source-row
  -- (the ALTER above folds a table's new columns into one statement, so this cannot weave into it).
  -- Runs regardless of @WhatIf so a WhatIf preview is captured; the action carries the mode.
  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
    SELECT @@SPID, 'column', c.[Schema] + '.' + c.[TableName] + '.' + c.[ColumnName], CASE WHEN @WhatIf = 1 THEN 'wouldCreate' ELSE 'created' END
      FROM #Columns c WITH (NOLOCK)
      JOIN #Tables t WITH (NOLOCK) ON t.[Schema] = c.[Schema] AND t.[Name] = c.[TableName]
      WHERE t.NewTable = 0 AND c.NewColumn = 1 AND RTRIM(ISNULL(c.[ComputedExpression], '')) = '' AND ISNULL(c.[FileStream], 0) = 0

  SET NOCOUNT OFF
END TRY
BEGIN CATCH
    DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'new tables and columns');
    RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH