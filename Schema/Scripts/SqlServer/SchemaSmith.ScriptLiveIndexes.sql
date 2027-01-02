-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ScriptLiveIndexes', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ScriptLiveIndexes
GO
-- Writes into [CreateSql] of each row of the caller's #LiveIndexScripts the statements that make the live index [IndexId] of
-- table or view [ObjectId] as it is now, on [TargetTable] (in brackets, schema first; NULL for the table itself): a primary key, a
-- unique constraint, an index or a columnstore index, with its options, place, disabled state and extended properties.
-- [Online] = 1 builds it with ONLINE = ON; [BesideTable] = 1 names no place, so it goes where the table is. Nothing is run. XML, spatial and JSON indexes are left NULL.
-- The columns that came after SQL Server 2008 R2 are read in dynamic SQL.
CREATE PROCEDURE SchemaSmith.ScriptLiveIndexes
AS
BEGIN
  SET NOCOUNT ON
  IF OBJECT_ID('tempdb..#LiveIndexOptions') IS NOT NULL DROP TABLE #LiveIndexOptions
  CREATE TABLE #LiveIndexOptions ([ObjectId] INT NOT NULL, [IndexId] INT NOT NULL, [Options] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NOT NULL,
                                  [OrderColumns] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL)
  INSERT #LiveIndexOptions ([ObjectId], [IndexId], [Options]) SELECT DISTINCT [ObjectId], [IndexId], '' FROM #LiveIndexScripts
  IF SchemaSmith.fn_ServerMajorVersion() >= 12
    EXEC sp_executesql N'UPDATE o SET [Options] = o.[Options] + '', STATISTICS_INCREMENTAL = ON'' FROM #LiveIndexOptions o
                           JOIN sys.stats st ON st.[object_id] = o.[ObjectId] AND st.stats_id = o.[IndexId] WHERE st.is_incremental = 1'
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
    EXEC sp_executesql N'UPDATE o SET [Options] = o.[Options] + '', COMPRESSION_DELAY = '' + CAST(i.compression_delay AS NVARCHAR(10)) FROM #LiveIndexOptions o
                           JOIN sys.indexes i ON i.[object_id] = o.[ObjectId] AND i.index_id = o.[IndexId] WHERE i.compression_delay > 0'
  IF SchemaSmith.fn_ServerMajorVersion() >= 15
    EXEC sp_executesql N'UPDATE o SET [Options] = o.[Options] + '', OPTIMIZE_FOR_SEQUENTIAL_KEY = ON'' FROM #LiveIndexOptions o
                           JOIN sys.indexes i ON i.[object_id] = o.[ObjectId] AND i.index_id = o.[IndexId] WHERE i.optimize_for_sequential_key = 1'
  IF SchemaSmith.fn_ServerMajorVersion() >= 16
    EXEC sp_executesql N'UPDATE o
                            SET [Options] = o.[Options] + ISNULL((SELECT '', XML_COMPRESSION = ON'' + CASE WHEN ds.[type] = ''PS'' THEN '' ON PARTITIONS ('' + CAST(p.partition_number AS NVARCHAR(10)) + '')'' ELSE '''' END
                                                                    FROM sys.partitions p JOIN sys.indexes i ON i.[object_id] = p.[object_id] AND i.index_id = p.index_id
                                                                    JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
                                                                   WHERE p.[object_id] = o.[ObjectId] AND p.index_id = o.[IndexId] AND p.xml_compression = 1
                                                                   ORDER BY p.partition_number FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), ''''),
                                [OrderColumns] = STUFF((SELECT '', '' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) FROM sys.index_columns ic
                                                         WHERE ic.[object_id] = o.[ObjectId] AND ic.index_id = o.[IndexId] AND ic.column_store_order_ordinal > 0
                                                         ORDER BY ic.column_store_order_ordinal FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')
                           FROM #LiveIndexOptions o'

  UPDATE s
     SET [CreateSql] =
           CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1
                THEN 'ALTER TABLE ' + n.[Target] + ' ADD CONSTRAINT ' + n.[Index] + CASE WHEN i.is_primary_key = 1 THEN ' PRIMARY KEY' ELSE ' UNIQUE' END +
                     CASE WHEN i.[type] = 1 THEN ' CLUSTERED (' ELSE ' NONCLUSTERED (' END + c.[KeyColumns] + ')'
                WHEN i.[type] = 5 THEN 'CREATE CLUSTERED COLUMNSTORE INDEX ' + n.[Index] + ' ON ' + n.[Target] + ISNULL(' ORDER (' + x.[OrderColumns] + ')', '')
                WHEN i.[type] = 6 THEN 'CREATE NONCLUSTERED COLUMNSTORE INDEX ' + n.[Index] + ' ON ' + n.[Target] + ' (' + c.[OtherColumns] + ')' + ISNULL(' ORDER (' + x.[OrderColumns] + ')', '')
                ELSE 'CREATE ' + CASE WHEN i.is_unique = 1 THEN 'UNIQUE ' ELSE '' END + CASE WHEN i.[type] = 1 THEN 'CLUSTERED' ELSE 'NONCLUSTERED' END +
                     ' INDEX ' + n.[Index] + ' ON ' + n.[Target] + ' (' + c.[KeyColumns] + ')' + ISNULL(' INCLUDE (' + c.[OtherColumns] + ')', '') END +
           CASE WHEN i.has_filter = 1 THEN ' WHERE ' + i.filter_definition COLLATE DATABASE_DEFAULT ELSE '' END +
           ISNULL(' WITH (' + STUFF(NULLIF(
             CASE WHEN i.is_padded = 1 THEN ', PAD_INDEX = ON' ELSE '' END +
             CASE WHEN i.fill_factor > 0 THEN ', FILLFACTOR = ' + CAST(i.fill_factor AS NVARCHAR(3)) ELSE '' END +
             CASE WHEN i.[ignore_dup_key] = 1 THEN ', IGNORE_DUP_KEY = ON' ELSE '' END +
             CASE WHEN i.[type] IN (1, 2) AND EXISTS (SELECT 1 FROM sys.stats st WHERE st.[object_id] = i.[object_id] AND st.stats_id = i.index_id AND st.no_recompute = 1) THEN ', STATISTICS_NORECOMPUTE = ON' ELSE '' END +
             CASE WHEN i.[type] IN (1, 2) AND i.[allow_row_locks] = 0 THEN ', ALLOW_ROW_LOCKS = OFF' ELSE '' END +
             CASE WHEN i.[type] IN (1, 2) AND i.[allow_page_locks] = 0 THEN ', ALLOW_PAGE_LOCKS = OFF' ELSE '' END +
             x.[Options] +
             ISNULL((SELECT ', DATA_COMPRESSION = ' + p.data_compression_desc COLLATE DATABASE_DEFAULT +
                            CASE WHEN ds.[type] = 'PS' THEN ' ON PARTITIONS (' + CAST(p.partition_number AS NVARCHAR(10)) + ')' ELSE '' END
                       FROM sys.partitions p
                      WHERE p.[object_id] = i.[object_id] AND p.index_id = i.index_id AND p.data_compression_desc NOT IN ('NONE', 'COLUMNSTORE')
                      ORDER BY p.partition_number FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '') +
             CASE WHEN s.[Online] = 1 THEN ', ONLINE = ON' ELSE '' END, ''), 1, 2, '') + ')', '') +
           CASE WHEN ds.[type] IN ('FG', 'PS') AND s.[BesideTable] = 0
                THEN ' ON ' + QUOTENAME(ds.[name]) COLLATE DATABASE_DEFAULT +
                     ISNULL('(' + (SELECT QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) FROM sys.index_columns ic
                                    WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.partition_ordinal = 1) COLLATE DATABASE_DEFAULT + ')', '')
                ELSE '' END + ';' + CHAR(13) + CHAR(10) +
           CASE WHEN i.is_disabled = 1 THEN 'ALTER INDEX ' + n.[Index] + ' ON ' + n.[Target] + ' DISABLE;' + CHAR(13) + CHAR(10) ELSE '' END +
           -- A key's properties can stand on the constraint, on its index or on both.
           ISNULL((SELECT 'EXEC sys.sp_addextendedproperty N''' + REPLACE(ep.[name], '''', '''''') + ''', N''' + REPLACE(CAST(ep.[value] AS NVARCHAR(MAX)), '''', '''''') +
                          ''', N''SCHEMA'', N''' + REPLACE(PARSENAME(n.[Target], 2), '''', '''''') + CASE WHEN OBJECTPROPERTY(i.[object_id], 'IsView') = 1 THEN ''', N''VIEW'', N''' ELSE ''', N''TABLE'', N''' END + REPLACE(PARSENAME(n.[Target], 1), '''', '''''') +
                          CASE WHEN ep.class = 7 THEN ''', N''INDEX'', N''' ELSE ''', N''CONSTRAINT'', N''' END + REPLACE(i.[name], '''', '''''') + ''';' + CHAR(13) + CHAR(10)
                     FROM sys.extended_properties ep
                    WHERE (ep.class = 7 AND ep.major_id = i.[object_id] AND ep.minor_id = i.index_id)
                       OR (ep.class = 1 AND ep.minor_id = 0 AND ep.major_id = (SELECT kc.[object_id] FROM sys.key_constraints kc
                                                                                WHERE kc.parent_object_id = i.[object_id] AND kc.unique_index_id = i.index_id))
                    ORDER BY ep.class, ep.[name] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), '')
    FROM #LiveIndexScripts s
    JOIN sys.indexes i ON i.[object_id] = s.[ObjectId] AND i.index_id = s.[IndexId]
    JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
    JOIN #LiveIndexOptions x ON x.[ObjectId] = s.[ObjectId] AND x.[IndexId] = s.[IndexId]
    CROSS APPLY (SELECT [Index] = QUOTENAME(i.[name]) COLLATE DATABASE_DEFAULT,
                        [Target] = ISNULL(s.[TargetTable], QUOTENAME(OBJECT_SCHEMA_NAME(i.[object_id])) + '.' + QUOTENAME(OBJECT_NAME(i.[object_id]))) COLLATE DATABASE_DEFAULT) n
    -- The column a partitioned index is placed by is in sys.index_columns too, neither a key column nor an included one.
    CROSS APPLY (SELECT [KeyColumns] = STUFF((SELECT ', ' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id)) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                                                FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                                               ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') COLLATE DATABASE_DEFAULT,
                        [OtherColumns] = STUFF((SELECT ', ' + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))
                                                  FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.is_included_column = 1
                                                 ORDER BY ic.index_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') COLLATE DATABASE_DEFAULT) c
   WHERE i.[type] IN (1, 2, 5, 6)
END
