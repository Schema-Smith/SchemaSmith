-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

IF OBJECT_ID('SchemaSmith.DestructiveChangeGate', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.DestructiveChangeGate
GO
CREATE PROCEDURE SchemaSmith.DestructiveChangeGate
  @Policy VARCHAR(5) = 'allow',
  @Accept NVARCHAR(MAX) = NULL,
  @WhatIf BIT = 0,
  @IncludeColumns BIT = 1
AS
BEGIN
  SET NOCOUNT ON
  -- H3. What this step removes -- tables and columns dropped because the package no longer declares them -- with each
  -- table's row count from the catalog (never COUNT(*), which would scan exactly the big tables this is for), recorded in
  -- the change audit. Under 'fail' the step is refused before anything in it is dropped, unless the change is named in
  -- @Accept: ';schema.table;' accepts every change to the table, ';schema.table.column;' one column, both without
  -- delimiters, as SchemaQuench renders the list, and compared under the database's collation, as its names are. Reads the caller's #TablesRemovedFromProduct and, with
  -- @IncludeColumns, #ColumnChanges, #Columns, #Tables and #SuppressedColumnDrops.
  DECLARE @v_Accept NVARCHAR(MAX) = ISNULL(@Accept, ''),
          @v_List NVARCHAR(MAX)
  DECLARE @v_Changes TABLE (Kind VARCHAR(16), TableName NVARCHAR(300), ObjectName NVARCHAR(512), Detail NVARCHAR(400) NULL,
                            EstimatedRows BIGINT NULL, Accepted BIT NOT NULL DEFAULT 0, Disposition VARCHAR(16) NULL)

  -- A partitioned table removed from the product is refused by name by DropTablesRemovedFromProduct, the guard that answers
  -- for it; the gate stands aside so that is the message the deploy stops on.
  IF EXISTS (SELECT 1 FROM #TablesRemovedFromProduct t
              WHERE (SELECT COUNT(*) FROM sys.partitions p
                      WHERE p.[object_id] = OBJECT_ID(t.[Schema] + '.' + QUOTENAME(t.TableName)) AND p.index_id < 2) > 1)
    RETURN

  -- A table the drop hook takes is not dropped by SchemaSmith: Detail names the hook, and the lines say where the table went.
  INSERT @v_Changes (Kind, TableName, ObjectName, Detail, EstimatedRows)
    SELECT 'table drop', SchemaSmith.fn_StripBracketWrapping(t.[Schema]) + '.' + t.TableName, SchemaSmith.fn_StripBracketWrapping(t.[Schema]) + '.' + t.TableName,
           CASE WHEN OBJECT_ID('SchemaSmith.CustomTableDrop') IS NOT NULL THEN 'SchemaSmith.CustomTableDrop' END,
           (SELECT SUM(p.[rows]) FROM sys.partitions p WHERE p.[object_id] = OBJECT_ID(t.[Schema] + '.' + QUOTENAME(t.TableName)) AND p.index_id < 2)
      FROM #TablesRemovedFromProduct t

  IF @IncludeColumns = 1
    INSERT @v_Changes (Kind, TableName, ObjectName, EstimatedRows)
      SELECT 'column drop', SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]),
             SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]),
             (SELECT SUM(p.[rows]) FROM sys.partitions p WHERE p.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND p.index_id < 2)
        FROM #ColumnChanges cc
        JOIN #Tables t ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
        WHERE cc.DropOnly = 1 AND t.NewTable = 0
          AND NOT EXISTS (SELECT 1 FROM #SuppressedColumnDrops s
                           WHERE s.[Schema] = cc.[Schema] AND s.[TableName] = cc.[TableName] AND s.[ColumnName] = cc.[ColumnName])

  -- A column whose type change rounds, cuts or substitutes values without an error (fn_ColumnChangeLoss), and every column
  -- the deploy drops and adds again, whatever the reason, because it comes back without its values. Two lose nothing: a
  -- computed column that stays computed, which is derived data, and one whose values a rebuild copies. A rebuild copies none
  -- into a computed column or a column set. A change that fails on data that does not fit loses nothing either.
  IF @IncludeColumns = 1
    INSERT @v_Changes (Kind, TableName, ObjectName, Detail, EstimatedRows)
      SELECT CASE WHEN cc.MustDropAndRecreate = 1 THEN 'column replaced' ELSE 'type change' END,
             SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]),
             SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]),
             LEFT(CASE WHEN cc.MustDropAndRecreate = 1
                       THEN CASE WHEN sc.is_computed = 1 THEN 'computed' WHEN sc.is_column_set = 1 THEN 'column set' ELSE lt.LiveType END + ' -> ' +
                            CASE WHEN RTRIM(ISNULL(c.[ComputedExpression], '')) <> '' THEN 'computed' WHEN c.[IsColumnSet] = 1 THEN 'column set'
                                 WHEN op.[IsIdentity] = 1 AND sc.is_identity = 0 AND sc.is_computed = 0 THEN 'IDENTITY'
                                 ELSE LTRIM(RTRIM(c.[DataType] COLLATE Latin1_General_BIN2)) END
                       ELSE lt.LiveType + ' -> ' + LTRIM(RTRIM(c.[DataType] COLLATE Latin1_General_BIN2)) END, 400),
             (SELECT SUM(p.[rows]) FROM sys.partitions p WHERE p.[object_id] = sc.[object_id] AND p.index_id < 2)
        FROM #ColumnChanges cc
        JOIN #Tables t ON t.[Schema] = cc.[Schema] AND t.[Name] = cc.[TableName]
        JOIN #Columns c ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = cc.[ColumnName]
        JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(sc.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
        CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
        -- An alias type is judged by the type it stands for, on both sides; its own name is no type the function knows (#930).
        OUTER APPLY (SELECT ty.system_type_id, ty.max_length, ty.[precision], ty.scale FROM sys.types ty
                      WHERE ty.user_type_id = TYPE_ID(op.[TypeOnly]) AND ty.is_user_defined = 1 AND ty.is_table_type = 0 AND ty.is_assembly_type = 0) alias
        -- TYPE_NAME is catalog metadata: in a contained database it carries the catalog collation, not the database's, so the
        -- whole value keeps the binary one. No COLLATE DATABASE_DEFAULT around it: SQL Server before 2016 refuses that (Msg 445).
        CROSS APPLY (SELECT LiveType = MAX(CASE WHEN ty.[Side] = 'live' THEN ty.[Spelled] END), AliasOf = MAX(CASE WHEN ty.[Side] = 'alias' THEN ty.[Spelled] END)
                       FROM (SELECT v.[Side],
                                    [Spelled] = UPPER(TYPE_NAME(v.TypeId) COLLATE Latin1_General_BIN2)
                                                + CASE WHEN TYPE_NAME(v.TypeId) IN ('varchar', 'char', 'varbinary', 'binary')
                                                            THEN '(' + CASE WHEN v.MaxLength = -1 THEN 'MAX' ELSE CAST(v.MaxLength AS VARCHAR(10)) END + ')'
                                                       WHEN TYPE_NAME(v.TypeId) IN ('nvarchar', 'nchar')
                                                            THEN '(' + CASE WHEN v.MaxLength = -1 THEN 'MAX' ELSE CAST(v.MaxLength / 2 AS VARCHAR(10)) END + ')'
                                                       WHEN TYPE_NAME(v.TypeId) IN ('decimal', 'numeric')
                                                            THEN '(' + CAST(v.NumPrecision AS VARCHAR(10)) + ',' + CAST(v.NumScale AS VARCHAR(10)) + ')'
                                                       WHEN TYPE_NAME(v.TypeId) IN ('datetime2', 'time', 'datetimeoffset')
                                                            THEN '(' + CAST(v.NumScale AS VARCHAR(10)) + ')'
                                                       WHEN TYPE_NAME(v.TypeId) = 'float'
                                                            THEN '(' + CAST(v.NumPrecision AS VARCHAR(10)) + ')'
                                                       WHEN v.TypeId = 255
                                                            THEN '(' + CAST((v.MaxLength - 8) / CASE WHEN v.NumScale = 1 THEN 2 ELSE 4 END AS VARCHAR(10))
                                                                 + CASE WHEN v.NumScale = 1 THEN ', FLOAT16' ELSE '' END + ')'
                                                       ELSE '' END
                               -- vector (255) is listed as an alias of varbinary, so it is read by its own id.
                               FROM (VALUES ('live', CASE WHEN sc.user_type_id = 255 THEN sc.user_type_id ELSE sc.system_type_id END, sc.max_length, sc.[precision], sc.scale),
                                            ('alias', alias.system_type_id, alias.max_length, alias.[precision], alias.scale)) v([Side], TypeId, MaxLength, NumPrecision, NumScale)) ty) lt
        WHERE cc.DropOnly = 0 AND t.NewTable = 0 AND (sc.is_computed = 0 OR RTRIM(ISNULL(c.[ComputedExpression], '')) = '')
          AND ((cc.MustDropAndRecreate = 1
                AND (RTRIM(ISNULL(c.[ComputedExpression], '')) <> '' OR c.[IsColumnSet] = 1
                     OR NOT EXISTS (SELECT 1 FROM #RebuildElection r WHERE r.[Schema] = cc.[Schema] AND r.[TableName] = cc.[TableName])))
               OR (cc.MustDropAndRecreate = 0 AND cc.[TypeChanged] = 1
                   AND SchemaSmith.fn_ColumnChangeLoss(lt.LiveType, COALESCE(lt.AliasOf, c.[DataType] COLLATE Latin1_General_BIN2)) = 'loses'))

  IF NOT EXISTS (SELECT 1 FROM @v_Changes) RETURN

  -- A computed column declared as it is, over a column that goes, holds that column (error 4922): whatever the policy, the
  -- step stops before it changes anything. One declared with another expression is replaced.
  IF @IncludeColumns = 1 AND EXISTS (SELECT 1 FROM @v_Changes WHERE Kind = 'column drop')
  BEGIN
    DECLARE @v_Held TABLE (ObjectName NVARCHAR(512), Why NVARCHAR(400))
    INSERT INTO @v_Held (ObjectName, Why)
    SELECT r.ObjectName, ' is no longer in the package, but computed column ' + r.Reader + ', which the package declares, reads it'
                           FROM (SELECT DISTINCT d.ObjectName, Reader = sc.[name] COLLATE DATABASE_DEFAULT
                                   FROM @v_Changes d
                                   JOIN #ColumnChanges cc ON cc.DropOnly = 1 AND d.Kind = 'column drop'
                                                         AND d.ObjectName = SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]) + '.' + SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
                                   JOIN sys.columns gone ON gone.[object_id] = OBJECT_ID(cc.[Schema] + '.' + cc.[TableName]) AND QUOTENAME(gone.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
                                   JOIN sys.sql_expression_dependencies sd ON sd.referencing_id = gone.[object_id] AND sd.referenced_id = gone.[object_id]
                                                                          AND sd.referenced_minor_id = gone.column_id AND sd.referencing_minor_id > 0
                                   JOIN sys.computed_columns sc ON sc.[object_id] = gone.[object_id] AND sc.column_id = sd.referencing_minor_id
                                   JOIN #Columns c ON c.[Schema] = cc.[Schema] AND c.[TableName] = cc.[TableName] AND c.[ColumnName] = QUOTENAME(sc.[name]) COLLATE DATABASE_DEFAULT
                                  WHERE NOT EXISTS (SELECT 1 FROM #ColumnChanges x WHERE x.[Schema] = c.[Schema] AND x.[TableName] = c.[TableName] AND x.[ColumnName] = c.[ColumnName]
                                                                                   AND (x.MustDropAndRecreate = 1 OR x.[DefinitionChanged] = 1))) r
    IF @WhatIf = 1
      INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
      SELECT @@SPID, 'column', h.ObjectName, 'wouldRefuse', 'it' + h.Why FROM @v_Held h
    SET @v_List = STUFF((SELECT '; column ' + h.ObjectName + h.Why FROM @v_Held h ORDER BY h.ObjectName, h.Why
                          FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF LEN(@v_List) > 1400 SET @v_List = LEFT(@v_List, 1400) + '...'
    IF @v_List IS NOT NULL AND @WhatIf = 1
      RAISERROR('  WARNING: Would refuse the column change: %s. Keep the column in the package, or change or remove the computed one', 10, 100, @v_List) WITH NOWAIT
    ELSE IF @v_List IS NOT NULL
    BEGIN
      RAISERROR('Column change refused: %s. Keep the column in the package, or change or remove the computed one. Nothing in this step was dropped or altered; tables and columns already added or renamed stay.', 16, 1, @v_List)
      RETURN
    END
  END

  -- The keys, checks, indexes and statistics over the column go with it, another table's key too, and nothing puts back one
  -- the package does not declare: whoever accepts the column under 'fail' accepts that too, so Detail names it.
  IF @IncludeColumns = 1 AND @Policy = 'fail' AND EXISTS (SELECT 1 FROM @v_Changes WHERE Kind = 'column drop')
  BEGIN
    CREATE TABLE #GateGoingNames (ObjectName NVARCHAR(512) COLLATE DATABASE_DEFAULT)
    CREATE TABLE #GateGoing (ObjectName NVARCHAR(512) COLLATE DATABASE_DEFAULT, [Schema] NVARCHAR(300) COLLATE DATABASE_DEFAULT, TableName NVARCHAR(300) COLLATE DATABASE_DEFAULT, [object_id] INT, column_id INT, [Pattern] NVARCHAR(600) COLLATE DATABASE_DEFAULT)
    CREATE TABLE #GateTaken (ObjectName NVARCHAR(512) COLLATE DATABASE_DEFAULT, [Label] NVARCHAR(900) COLLATE DATABASE_DEFAULT)
    INSERT #GateGoingNames (ObjectName) SELECT ObjectName FROM @v_Changes WHERE Kind = 'column drop'
    -- Dynamic, so that only a run that needs these catalog reads compiles them.
    EXEC sp_executesql N'
    INSERT #GateGoing (ObjectName, [Schema], TableName, [object_id], column_id, [Pattern])
      SELECT d.ObjectName, cc.[Schema], cc.[TableName], c.[object_id], c.column_id, ''%'' + REPLACE(REPLACE(REPLACE(QUOTENAME(c.[name]), ''['', ''[[]''), ''%'', ''[%]''), ''_'', ''[_]'') COLLATE DATABASE_DEFAULT + ''%''
        FROM #GateGoingNames d
        JOIN #ColumnChanges cc ON cc.DropOnly = 1
                              AND d.ObjectName = SchemaSmith.fn_StripBracketWrapping(cc.[Schema]) + ''.'' + SchemaSmith.fn_StripBracketWrapping(cc.[TableName]) + ''.'' + SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName])
        JOIN sys.columns c ON c.[object_id] = OBJECT_ID(cc.[Schema] + ''.'' + cc.[TableName]) AND QUOTENAME(c.[name]) = cc.[ColumnName] COLLATE DATABASE_DEFAULT
    INSERT #GateTaken (ObjectName, [Label])
      SELECT g.ObjectName, ''foreign key '' + (OBJECT_SCHEMA_NAME(fk.parent_object_id) + ''.'' + OBJECT_NAME(fk.parent_object_id) + ''.'' + fk.[name]) COLLATE DATABASE_DEFAULT
        FROM #GateGoing g
        JOIN sys.foreign_key_columns fc ON (fc.parent_object_id = g.[object_id] AND fc.parent_column_id = g.column_id) OR (fc.referenced_object_id = g.[object_id] AND fc.referenced_column_id = g.column_id)
        JOIN sys.foreign_keys fk ON fk.[object_id] = fc.constraint_object_id
       WHERE NOT EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                          WHERE f.[Schema] = QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) COLLATE DATABASE_DEFAULT AND f.[TableName] = QUOTENAME(OBJECT_NAME(fk.parent_object_id)) COLLATE DATABASE_DEFAULT
                            AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = fk.[name] COLLATE DATABASE_DEFAULT)
      UNION
      SELECT g.ObjectName, CASE WHEN i.is_primary_key = 1 THEN ''primary key '' WHEN i.is_unique_constraint = 1 THEN ''unique constraint '' ELSE ''index '' END
                           + (OBJECT_SCHEMA_NAME(i.[object_id]) + ''.'' + OBJECT_NAME(i.[object_id]) + ''.'' + i.[name]) COLLATE DATABASE_DEFAULT
        FROM #GateGoing g
        JOIN sys.indexes i ON i.[object_id] = g.[object_id] AND i.index_id > 0 AND i.is_hypothetical = 0
       WHERE (i.filter_definition COLLATE DATABASE_DEFAULT LIKE g.[Pattern]
              OR EXISTS (SELECT 1 FROM sys.index_columns ic WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.column_id = g.column_id))
         AND NOT EXISTS (SELECT 1 FROM #Indexes x WITH (NOLOCK) WHERE x.[Schema] = g.[Schema] AND x.[TableName] = g.TableName AND SchemaSmith.fn_StripBracketWrapping(x.[IndexName]) = i.[name] COLLATE DATABASE_DEFAULT)
         AND NOT EXISTS (SELECT 1 FROM #XmlIndexes x WITH (NOLOCK) WHERE x.[Schema] = g.[Schema] AND x.[TableName] = g.TableName AND SchemaSmith.fn_StripBracketWrapping(x.[IndexName]) = i.[name] COLLATE DATABASE_DEFAULT)
         AND NOT EXISTS (SELECT 1 FROM #SpatialIndexes x WITH (NOLOCK) WHERE x.[Schema] = g.[Schema] AND x.[TableName] = g.TableName AND SchemaSmith.fn_StripBracketWrapping(x.[IndexName]) = i.[name] COLLATE DATABASE_DEFAULT)
      UNION
      SELECT g.ObjectName, ''check constraint '' + (OBJECT_SCHEMA_NAME(ck.parent_object_id) + ''.'' + OBJECT_NAME(ck.parent_object_id) + ''.'' + ck.[name]) COLLATE DATABASE_DEFAULT
        FROM #GateGoing g
        JOIN sys.check_constraints ck ON ck.parent_object_id = g.[object_id] AND ck.[definition] COLLATE DATABASE_DEFAULT LIKE g.[Pattern]
       WHERE NOT EXISTS (SELECT 1 FROM #CheckConstraints x WITH (NOLOCK) WHERE x.[Schema] = g.[Schema] AND x.[TableName] = g.TableName AND SchemaSmith.fn_StripBracketWrapping(x.[ConstraintName]) = ck.[name] COLLATE DATABASE_DEFAULT)
      UNION
      SELECT g.ObjectName, ''statistics '' + (OBJECT_SCHEMA_NAME(st.[object_id]) + ''.'' + OBJECT_NAME(st.[object_id]) + ''.'' + st.[name]) COLLATE DATABASE_DEFAULT
        FROM #GateGoing g
        JOIN sys.stats st ON st.[object_id] = g.[object_id] AND st.user_created = 1
       WHERE (st.filter_definition COLLATE DATABASE_DEFAULT LIKE g.[Pattern]
              OR EXISTS (SELECT 1 FROM sys.stats_columns sc WHERE sc.[object_id] = st.[object_id] AND sc.stats_id = st.stats_id AND sc.column_id = g.column_id))
         AND NOT EXISTS (SELECT 1 FROM #Statistics x WITH (NOLOCK) WHERE x.[Schema] = g.[Schema] AND x.[TableName] = g.TableName AND SchemaSmith.fn_StripBracketWrapping(x.[StatisticName]) = st.[name] COLLATE DATABASE_DEFAULT)'
    UPDATE d SET Detail = CASE WHEN LEN(l.[List]) > 400 THEN LEFT(l.[List], 397) + '...' ELSE l.[List] END
      FROM @v_Changes d
      CROSS APPLY (SELECT [List] = STUFF((SELECT ', ' + t.[Label] FROM #GateTaken t WHERE t.ObjectName = d.ObjectName ORDER BY t.[Label] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')) l
     WHERE d.Kind = 'column drop'
    DROP TABLE #GateTaken
    DROP TABLE #GateGoing
    DROP TABLE #GateGoingNames
  END

  UPDATE @v_Changes
     SET Accepted = CASE WHEN CHARINDEX(';' + ObjectName + ';', @v_Accept) > 0
                           OR CHARINDEX(';' + TableName + ';', @v_Accept) > 0 THEN 1 ELSE 0 END
  UPDATE @v_Changes
     SET Disposition = CASE WHEN Accepted = 1 THEN 'accepted'
                            WHEN @Policy = 'fail' THEN CASE WHEN @WhatIf = 1 THEN 'wouldRefuse' ELSE 'refused' END
                            WHEN @Policy = 'warn' THEN 'warned'
                            ELSE 'allowed' END

  INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode, Detail, EstimatedRows)
    SELECT @@SPID, Kind, ObjectName, 'destructive', Disposition, Detail, EstimatedRows FROM @v_Changes

  IF EXISTS (SELECT 1 FROM @v_Changes WHERE Disposition = 'refused')
  BEGIN
    SET @v_List = STUFF((SELECT '; ' + CASE Kind WHEN 'table drop' THEN 'table ' + ObjectName + ISNULL(' handed to the drop hook ' + Detail, ' dropped')
                                                 WHEN 'column drop' THEN 'column ' + ObjectName + ' dropped' + ISNULL(' together with ' + Detail, '')
                                                 ELSE Kind + ' ' + ObjectName + ' ' + ISNULL(Detail, '') END
                                -- Grouped by thousands (1,200), as the summary writes it; FORMAT is 2012+, so through MONEY's style 1.
                                + CASE WHEN EstimatedRows IS NULL THEN ''
                                       ELSE ' (about ' + REPLACE(CONVERT(NVARCHAR(30), CAST(EstimatedRows AS MONEY), 1), '.00', '')
                                            + CASE WHEN EstimatedRows = 1 THEN ' row)' ELSE ' rows)' END END
                           FROM @v_Changes WHERE Disposition = 'refused' ORDER BY ObjectName
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF LEN(@v_List) > 1400 SET @v_List = LEFT(@v_List, 1400) + '...'
    RAISERROR('Destructive change refused (DestructiveChangePolicy is fail): %s. Nothing in this step was dropped or altered; tables and columns already added or renamed stay. Name each one in AcceptDestructive to proceed, restore it to the package, or keep it with DropColumnsRemovedFromProduct or PreventDrop.', 16, 1, @v_List)
  END
END
