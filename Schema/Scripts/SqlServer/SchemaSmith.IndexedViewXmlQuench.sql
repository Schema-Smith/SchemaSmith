-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- XML-ingest twin of SchemaSmith.IndexedViewQuench.sql, kindled instead of the JSON version below the
-- OPENJSON compat cliff (compatibility level < 130) or under Target:CompatEncoding=legacy. Same procedure
-- name and behaviour; only the ingest half (the OPENJSON blocks that parse @IndexedViewSchema and each
-- view's index list) is shredded with .nodes()/.value() instead of OPENJSON/JSON_VALUE so the proc CREATEs
-- below compat 130. The compare/emit half (sys.* reads + DDL aggregation) mirrors the JSON twin, but its
-- statement aggregation uses STUFF/FOR XML PATH instead of STRING_AGG so the proc also runs on a pre-2017 binary.

-- Callers pass the active template name + iteration schema so the existing-indexed-views
-- lookup that drives the drop cursor is scoped to that schema. A regular template passes
-- @SchemaName = '' and the lookup covers all schemas. Without this scoping, parallel
-- schema-template iterations treat sibling iterations' indexed views as "removed from
-- product" and race to drop each other's objects.
--
-- Two templates can declare views in one database, so a view also carries the template that declares it
-- (the SchemaSmith_Template extended property), and a template removes only its own.
IF OBJECT_ID('[SchemaSmith].[IndexedViewQuench]', 'P') IS NOT NULL DROP PROCEDURE [SchemaSmith].[IndexedViewQuench]
GO
CREATE PROCEDURE [SchemaSmith].[IndexedViewQuench]
    @ProductName NVARCHAR(200),
    @IndexedViewSchema XML,
    @WhatIf BIT = 0,
    @UpdateFillFactor BIT = 0,
    @TemplateName NVARCHAR(256),
    @SchemaName NVARCHAR(256),
    @DropViewsRemovedFromProduct BIT = 1,
    @DropIndexesRemovedFromProduct BIT = 1,
    @CaptureWouldDrop BIT = 0,
    -- The views the product's other templates declare in this database, <t s="schema" n="view"/> each.
    @ViewsDeclaredElsewhere XML = NULL,
    @DropUnknownIndexes BIT = 0
AS
BEGIN
    SET NOCOUNT ON;

    -- Parse indexed views from the ingest XML via .nodes()/.value() (OPENJSON WITH is a parse error
    -- below compat 130). The IndexXml column carries each view's <Indexes> subtree for the per-view
    -- index shred in the cursor below (the JSON twin carried the same as an AS JSON string).
    -- [_RowId] gives each parsed view a unique identifier so the per-target ShouldApply
    -- DELETE below targets exactly the source row whose expression evaluated false. Without
    -- it, the DELETE matched on (Schema, Name) and would silently wipe both rows when two
    -- same-named variants had mutually exclusive ShouldApply expressions.
    DECLARE @Views TABLE (
        [_RowId] INT,
        ViewSchema NVARCHAR(200),
        ViewName NVARCHAR(200),
        Definition NVARCHAR(MAX),
        IndexXml XML,
        VariantName NVARCHAR(128),
        ShouldApplyExpression NVARCHAR(MAX),
        Description NVARCHAR(MAX)
    );

    INSERT INTO @Views ([_RowId], ViewSchema, ViewName, Definition, IndexXml, VariantName, ShouldApplyExpression, Description)
    SELECT
        ROW_NUMBER() OVER (ORDER BY (SELECT NULL)),
        [SchemaSmith].[fn_StripBracketWrapping](v.value('(Schema/text())[1]', 'NVARCHAR(200)')),
        [SchemaSmith].[fn_StripBracketWrapping](v.value('(Name/text())[1]', 'NVARCHAR(200)')),
        v.value('(Definition/text())[1]', 'NVARCHAR(MAX)'),
        v.query('Indexes'),
        v.value('(VariantName/text())[1]', 'NVARCHAR(128)'),
        v.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)'),
        CASE WHEN v.exist('Description') = 1 THEN ISNULL(v.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '') END
    FROM @IndexedViewSchema.nodes('/IndexedViews/IndexedView') AS X(v);

    -- Evaluate ShouldApplyExpression per-target: remove views whose expression is false.
    -- Scoped by [_RowId] so each generated DELETE targets exactly the source row whose
    -- expression evaluated false (no collateral damage to siblings with the same Name).
    -- The expression is embedded as live SQL (not a string literal), mirroring
    -- ParseTableJsonIntoTempTables.
    -- @Views is a table variable, not visible to the child batch EXEC() spawns, so the
    -- gate DELETEs are built and run against a temp table populated from @Views, then
    -- survivors are reconciled back. Building the aggregate gate SQL directly against
    -- #ViewGate avoids a fragile string REPLACE that a ShouldApplyExpression could corrupt.
    IF OBJECT_ID('tempdb..#ViewGate') IS NOT NULL DROP TABLE #ViewGate;
    SELECT * INTO #ViewGate FROM @Views;
    DECLARE @gateSql NVARCHAR(MAX);
    SELECT @gateSql = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #ViewGate WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect(ShouldApplyExpression) + ');' AS NVARCHAR(MAX))
                             FROM #ViewGate
                             WHERE RTRIM(ISNULL(ShouldApplyExpression, '')) <> ''
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
    IF @gateSql IS NOT NULL
    BEGIN
        EXEC(@gateSql);
        DELETE FROM @Views WHERE [_RowId] NOT IN (SELECT [_RowId] FROM #ViewGate);
    END;
    IF OBJECT_ID('tempdb..#ViewGate') IS NOT NULL DROP TABLE #ViewGate;

    -- Each index's own ShouldApplyExpression: the ones that do not apply here leave their view's list.
    -- Estimated far too high, this read went parallel: 0.15 s for two indexes, 8 ms on one core.
    IF OBJECT_ID('tempdb..#ViewIndexGate') IS NOT NULL DROP TABLE #ViewIndexGate;
    SELECT v.[_RowId], ROW_NUMBER() OVER (PARTITION BY v.[_RowId] ORDER BY Y.idx) AS [Ordinal], Y.idx.query('.') AS [IndexXml],
           Y.idx.value('(ShouldApplyExpression/text())[1]', 'NVARCHAR(MAX)') AS [ShouldApplyExpression]
      INTO #ViewIndexGate
      FROM @Views v
     CROSS APPLY v.IndexXml.nodes('Indexes') AS Y(idx)
     OPTION (MAXDOP 1);
    SET @gateSql = NULL;
    SELECT @gateSql = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('DELETE FROM #ViewIndexGate WHERE [_RowId] = ' + CAST([_RowId] AS NVARCHAR(20)) + ' AND [Ordinal] = ' + CAST([Ordinal] AS NVARCHAR(20)) + ' AND NOT (' + SchemaSmith.fn_StripLeadingSelect(ShouldApplyExpression) + ');' AS NVARCHAR(MAX))
                             FROM #ViewIndexGate
                             WHERE RTRIM(ISNULL(ShouldApplyExpression, '')) <> ''
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
    IF @gateSql IS NOT NULL
    BEGIN
        EXEC(@gateSql);
        UPDATE v
           SET IndexXml = (SELECT g.[IndexXml] AS [*] FROM #ViewIndexGate g WHERE g.[_RowId] = v.[_RowId] ORDER BY g.[Ordinal] FOR XML PATH(''), TYPE)
          FROM @Views v;
    END;
    IF OBJECT_ID('tempdb..#ViewIndexGate') IS NOT NULL DROP TABLE #ViewIndexGate;

    -- A view name with 2+ surviving variants cannot be honored: SQL Server allows ONE view
    -- per (schema, name). ShouldApplyExpressions for same-named variants must be mutually
    -- exclusive on any given target. (Mirrors the FullTextIndex mutual-exclusivity guard.)
    IF EXISTS (SELECT 1 FROM @Views GROUP BY ViewSchema, ViewName HAVING COUNT(*) > 1)
    BEGIN
        DECLARE @v_IvDupView NVARCHAR(1010) =
            (SELECT TOP 1 ViewSchema + '.' + ViewName FROM @Views GROUP BY ViewSchema, ViewName HAVING COUNT(*) > 1 ORDER BY ViewSchema, ViewName);
        DECLARE @v_IvDupMsg NVARCHAR(2000) = 'Multiple indexed view variants matched on this target for view ' + @v_IvDupView +
            '. SQL Server allows one view per name — ShouldApplyExpressions must be mutually exclusive.';
        RAISERROR('%s', 16, 1, @v_IvDupMsg); RETURN;
    END;

    -- Validate ownership: fail if any requested views are owned by a different product
    -- (mirrors PostgreSQL ValidateMaterializedViewOwnership pattern)
    DECLARE @conflictMsg NVARCHAR(MAX);
    SELECT @conflictMsg = STUFF((SELECT CHAR(10)
        + N'Indexed view ' + s.name + N'.' + v.name + N' owned by different product. ['
        + CAST(ep.value AS NVARCHAR(200)) + N'] <> [' + @ProductName + N']'
    FROM @Views rv
    INNER JOIN sys.schemas s ON s.name COLLATE DATABASE_DEFAULT = rv.ViewSchema
    INNER JOIN sys.views v ON v.name COLLATE DATABASE_DEFAULT = rv.ViewName AND v.schema_id = s.schema_id
    INNER JOIN sys.extended_properties ep ON ep.major_id = v.object_id AND ep.minor_id = 0
        AND ep.name = 'SchemaSmith_Product'
    WHERE CAST(ep.value AS NVARCHAR(200)) <> @ProductName
    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '');

    IF @conflictMsg IS NOT NULL
    BEGIN
        EXEC [SchemaSmith].[PrintWithNoWait] @conflictMsg;
        RAISERROR('One or more indexed views in this quench are already owned by another product', 16, 1); RETURN;
    END;

    -- Identify existing indexed views owned by this product
    DECLARE @ExistingViews TABLE (
        SchemaName NVARCHAR(200),
        ViewName NVARCHAR(200),
        ObjectId INT,
        CurrentDefinition NVARCHAR(MAX),
        TemplateName NVARCHAR(256) -- NULL on a view from before views carried their template
    );

    -- @SchemaName = '': regular template, scan-all-schemas (drop-candidate set spans the DB).
    -- @SchemaName <> '': schema-template iteration, scope to the iteration's schema. The
    -- IF/ELSE split (not a single filter predicate) is plan-shape critical — a single query
    -- with `(@SchemaName = N'' OR s.name = @SchemaName)` scans sys.views broadly and S-locks
    -- sysschobjs rows for sibling-schema views, deadlocking against a sibling iteration's
    -- CREATE INDEX (Sch-M on the view, U->X on the same sysschobjs row).
    IF @SchemaName <> N''
    BEGIN
        DECLARE @schemaId INT = SCHEMA_ID(@SchemaName);
        INSERT INTO @ExistingViews
        SELECT @SchemaName, v.name, v.object_id, m.definition,
               (SELECT CAST(t.value AS NVARCHAR(256)) FROM sys.extended_properties t
                 WHERE t.class = 1 AND t.major_id = v.object_id AND t.minor_id = 0 AND t.name = 'SchemaSmith_Template')
        FROM sys.views v
        INNER JOIN sys.sql_modules m ON v.object_id = m.object_id
        WHERE v.schema_id = @schemaId
        AND OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1
        AND EXISTS (
            SELECT 1 FROM sys.extended_properties ep
            WHERE ep.major_id = v.object_id AND ep.minor_id = 0
            AND ep.name = 'SchemaSmith_Product' AND CAST(ep.value AS NVARCHAR(200)) = @ProductName
        );
    END
    ELSE
    BEGIN
        INSERT INTO @ExistingViews
        SELECT s.name, v.name, v.object_id, m.definition,
               (SELECT CAST(t.value AS NVARCHAR(256)) FROM sys.extended_properties t
                 WHERE t.class = 1 AND t.major_id = v.object_id AND t.minor_id = 0 AND t.name = 'SchemaSmith_Template')
        FROM sys.views v
        INNER JOIN sys.schemas s ON v.schema_id = s.schema_id
        INNER JOIN sys.sql_modules m ON v.object_id = m.object_id
        WHERE OBJECTPROPERTY(v.object_id, 'IsIndexed') = 1
        AND EXISTS (
            SELECT 1 FROM sys.extended_properties ep
            WHERE ep.major_id = v.object_id AND ep.minor_id = 0
            AND ep.name = 'SchemaSmith_Product' AND CAST(ep.value AS NVARCHAR(200)) = @ProductName
        );
    END;

    -- A view another template of the product declares here is still in the product. That template takes it over when it
    -- deploys; dropping it here first cost its permissions, and a preview could not say it would come back.
    DECLARE @DeclaredElsewhere TABLE (SchemaName NVARCHAR(256), ViewName NVARCHAR(256));
    INSERT INTO @DeclaredElsewhere (SchemaName, ViewName)
    SELECT SchemaSmith.fn_StripBracketWrapping(d.t.value('@s', 'NVARCHAR(256)')), SchemaSmith.fn_StripBracketWrapping(d.t.value('@n', 'NVARCHAR(256)'))
      FROM @ViewsDeclaredElsewhere.nodes('/t') d(t);

    -- Process removals: views this template declared and no longer does
    -- (Local cursor variables prefixed with @iv* to avoid colliding with the @SchemaName
    -- proc parameter — SQL Server identifiers are case-insensitive.)
    DECLARE @objectId INT, @ivSchema NVARCHAR(200), @ivName NVARCHAR(200);
    DECLARE @sql NVARCHAR(MAX), @msg NVARCHAR(MAX);

    DECLARE remove_cursor CURSOR LOCAL FAST_FORWARD FOR
        SELECT e.ObjectId, e.SchemaName, e.ViewName
        FROM @ExistingViews e
        WHERE e.TemplateName = @TemplateName
        AND EXISTS (SELECT 1 FROM sys.extended_properties ep
                     WHERE ep.class = 1 AND ep.major_id = e.ObjectId AND ep.minor_id = 0 AND ep.name = 'SchemaSmith_Product'
                       AND CAST(CAST(ep.value AS NVARCHAR(200)) AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400)))
        AND NOT EXISTS (SELECT 1 FROM @Views v WHERE v.ViewSchema = e.SchemaName AND v.ViewName = e.ViewName)
        AND NOT EXISTS (SELECT 1 FROM @DeclaredElsewhere d WHERE d.SchemaName = e.SchemaName AND d.ViewName = e.ViewName);

    OPEN remove_cursor;
    FETCH NEXT FROM remove_cursor INTO @objectId, @ivSchema, @ivName;
    WHILE @@FETCH_STATUS = 0
    BEGIN
      IF @DropViewsRemovedFromProduct = 0
      BEGIN
        SET @msg = N'Indexed view ' + @ivSchema + N'.' + @ivName + N' removed from template, skipping drop (DropViewsRemovedFromProduct is off)';
        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
        IF @CaptureWouldDrop = 1
          INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, 'dropSuppressed');
      END
      ELSE
      BEGIN
        SET @msg = N'Dropping removed indexed view ' + @ivSchema + N'.' + @ivName;
        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
        -- Drop nonclustered indexes first
        DECLARE @ncDropSql NVARCHAR(MAX);
        SELECT @ncDropSql = STUFF((SELECT '; ' + 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
        FROM sys.indexes i WHERE i.object_id = @objectId AND i.type > 1
        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
        IF @ncDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @ncDropSql ELSE EXEC sp_executesql @ncDropSql END;

        -- Drop clustered index
        DECLARE @clDropSql NVARCHAR(MAX);
        SELECT @clDropSql = 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
        FROM sys.indexes i WHERE i.object_id = @objectId AND i.type = 1;
        IF @clDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @clDropSql ELSE EXEC sp_executesql @clDropSql END;

        -- Drop view
        SET @sql = 'DROP VIEW ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName);
        IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
        INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END);
      END;

        FETCH NEXT FROM remove_cursor INTO @objectId, @ivSchema, @ivName;
    END;
    CLOSE remove_cursor;
    DEALLOCATE remove_cursor;

    -- The same product but for its spelling: it may be another product's view, so it is kept and named, as a table is.
    DECLARE respelled_cursor CURSOR LOCAL FAST_FORWARD FOR
        SELECT e.SchemaName, e.ViewName, CAST(ep.value AS NVARCHAR(200))
        FROM @ExistingViews e
        JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = e.ObjectId AND ep.minor_id = 0 AND ep.name = 'SchemaSmith_Product'
        WHERE @DropViewsRemovedFromProduct = 1
        AND e.TemplateName = @TemplateName
        AND CAST(CAST(ep.value AS NVARCHAR(200)) AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400))
        AND NOT EXISTS (SELECT 1 FROM @Views v WHERE v.ViewSchema = e.SchemaName AND v.ViewName = e.ViewName)
        AND NOT EXISTS (SELECT 1 FROM @DeclaredElsewhere d WHERE d.SchemaName = e.SchemaName AND d.ViewName = e.ViewName)
        ORDER BY e.SchemaName, e.ViewName;
    DECLARE @recordedProduct NVARCHAR(200);
    OPEN respelled_cursor;
    FETCH NEXT FROM respelled_cursor INTO @ivSchema, @ivName, @recordedProduct;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @msg = N'Kept indexed view ' + @ivSchema + N'.' + @ivName + N': it is recorded for product [' + @recordedProduct + N'], not [' + @ProductName
                 + N'], so leaving this package does not drop it. If it is this product''s, drop it by hand.';
        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
        FETCH NEXT FROM respelled_cursor INTO @ivSchema, @ivName, @recordedProduct;
    END;
    CLOSE respelled_cursor;
    DEALLOCATE respelled_cursor;

    -- A view with no template recorded may be another template's, which records itself when it deploys, so it is kept
    -- and named. Only the template that declares it can settle whose it is.
    DECLARE unrecorded_cursor CURSOR LOCAL FAST_FORWARD FOR
        SELECT e.SchemaName, e.ViewName
        FROM @ExistingViews e
        WHERE e.TemplateName IS NULL
        AND NOT EXISTS (SELECT 1 FROM @Views v WHERE v.ViewSchema = e.SchemaName AND v.ViewName = e.ViewName)
        ORDER BY e.SchemaName, e.ViewName;

    OPEN unrecorded_cursor;
    FETCH NEXT FROM unrecorded_cursor INTO @ivSchema, @ivName;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @msg = N'WARNING: Indexed view ' + @ivSchema + N'.' + @ivName + N' is not removed: an earlier release created it without recording its template, and template '
                 + @TemplateName + N' does not declare it. A template that does declare it takes it over when it deploys. If none does, remove it yourself: DROP VIEW '
                 + QUOTENAME(@ivSchema) + N'.' + QUOTENAME(@ivName) + N';';
        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
        FETCH NEXT FROM unrecorded_cursor INTO @ivSchema, @ivName;
    END;
    CLOSE unrecorded_cursor;
    DEALLOCATE unrecorded_cursor;

    -- Process new and changed views
    DECLARE @defn NVARCHAR(MAX), @indexXml XML, @variantName NVARCHAR(128), @description NVARCHAR(MAX);
    DECLARE @existingDef NVARCHAR(MAX), @existingObjectId INT;
    DECLARE @needsRecreate BIT, @needsIndexUpdate BIT, @ivIndexesChanged BIT;
    -- What DROP VIEW takes with it and the package does not carry: permissions and extended properties, put back
    -- once the view is created again.
    DECLARE @preserveSql NVARCHAR(MAX), @ivQualified NVARCHAR(300);
    DECLARE @recordedTemplate NVARCHAR(256);

    DECLARE view_cursor CURSOR LOCAL FAST_FORWARD FOR
        SELECT v.ViewSchema, v.ViewName, v.Definition, v.IndexXml, v.VariantName, v.Description FROM @Views v;

    -- The live indexes of the view in hand that the package does not declare. One this product made ([ProductName] on it) goes
    -- by DropIndexesRemovedFromProduct, one that names another product stays, any other goes by DropUnknownIndexes.
    IF OBJECT_ID('tempdb..#UndeclaredIndexes') IS NOT NULL DROP TABLE #UndeclaredIndexes;
    CREATE TABLE #UndeclaredIndexes ([IndexId] INT NOT NULL, [Name] SYSNAME COLLATE DATABASE_DEFAULT NOT NULL, [IsClustered] BIT NOT NULL, [Goes] BIT NOT NULL,
                                     [Lost] BIT NOT NULL DEFAULT 0, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL);
    IF OBJECT_ID('tempdb..#LiveIndexScripts') IS NOT NULL DROP TABLE #LiveIndexScripts;
    CREATE TABLE #LiveIndexScripts ([ObjectId] INT NOT NULL, [IndexId] INT NOT NULL, [TargetTable] NVARCHAR(600) COLLATE DATABASE_DEFAULT NULL, [Online] BIT NOT NULL,
                                    [BesideTable] BIT NOT NULL DEFAULT 0, [CreateSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL);
    DECLARE @keptName SYSNAME, @keptSql NVARCHAR(MAX), @attempt INT, @allIndexesGo BIT;

    OPEN view_cursor;
    FETCH NEXT FROM view_cursor INTO @ivSchema, @ivName, @defn, @indexXml, @variantName, @description;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @needsRecreate = 0;
        SET @needsIndexUpdate = 0;
        SET @ivIndexesChanged = 0;
        SET @allIndexesGo = 0;
        DELETE FROM #UndeclaredIndexes;
        DELETE FROM #LiveIndexScripts;
        SET @preserveSql = NULL;
        SET @ivQualified = QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName);
        SET @existingObjectId = NULL;

        -- Check if view exists
        SELECT @existingObjectId = e.ObjectId, @existingDef = e.CurrentDefinition
        FROM @ExistingViews e
        WHERE e.SchemaName = @ivSchema AND e.ViewName = @ivName;

        IF @existingObjectId IS NOT NULL
        BEGIN
            INSERT INTO #UndeclaredIndexes ([IndexId], [Name], [IsClustered], [Goes])
            SELECT i.index_id, i.name, CASE WHEN i.type = 1 THEN 1 ELSE 0 END,
                   CASE WHEN ep.name IS NULL THEN @DropUnknownIndexes
                        WHEN CAST(CAST(ep.value AS NVARCHAR(200)) AS VARBINARY(400)) = CAST(@ProductName AS VARBINARY(400)) THEN @DropIndexesRemovedFromProduct
                        ELSE 0 END
            FROM sys.indexes i
            LEFT JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id AND ep.name = 'ProductName'
            WHERE i.object_id = @existingObjectId AND i.type > 0
            AND NOT EXISTS (SELECT 1 FROM @indexXml.nodes('Indexes') AS Y(idx)
                                 WHERE [SchemaSmith].[fn_StripBracketWrapping](idx.value('(Name/text())[1]', 'NVARCHAR(500)')) = i.name COLLATE DATABASE_DEFAULT);
            -- Another clustered index takes its place.
            UPDATE #UndeclaredIndexes SET [Goes] = 1 WHERE [IsClustered] = 1;
            IF EXISTS (SELECT 1 FROM #UndeclaredIndexes WHERE [Goes] = 0)
            BEGIN
                INSERT INTO #LiveIndexScripts ([ObjectId], [IndexId], [Online]) SELECT @existingObjectId, [IndexId], 0 FROM #UndeclaredIndexes WHERE [Goes] = 0;
                EXEC SchemaSmith.ScriptLiveIndexes;
                UPDATE u SET [CreateSql] = s.[CreateSql] FROM #UndeclaredIndexes u JOIN #LiveIndexScripts s ON s.[IndexId] = u.[IndexId];
            END;

            -- Compare definitions (blanks and case count only inside a string, and case in names where the database tells it apart)
            DECLARE @normNew NVARCHAR(MAX) = SchemaSmith.fn_FoldOutsideStrings(@defn);
            -- Extract SELECT from existing full definition
            DECLARE @existingSelect NVARCHAR(MAX);
            DECLARE @bindPos INT = CHARINDEX('SCHEMABINDING', UPPER(@existingDef COLLATE Latin1_General_BIN2));
            IF @bindPos > 0
            BEGIN
                DECLARE @afterBind NVARCHAR(MAX) = SUBSTRING(@existingDef, @bindPos + 13, LEN(@existingDef));
                DECLARE @asP INT = PATINDEX('%[^A-Za-z_]AS[^A-Za-z_]%', @afterBind);
                IF @asP > 0
                    SET @existingSelect = LTRIM(RTRIM(SUBSTRING(@afterBind, @asP + 3, LEN(@afterBind))));
                ELSE
                    SET @existingSelect = @existingDef;
            END
            ELSE
                SET @existingSelect = @existingDef;

            DECLARE @normExisting NVARCHAR(MAX) = SchemaSmith.fn_FoldOutsideStrings(@existingSelect);

            IF @normNew COLLATE Latin1_General_BIN2 != @normExisting COLLATE Latin1_General_BIN2
            BEGIN
                SET @needsRecreate = 1;
                SET @allIndexesGo = 1;
                -- Drop existing: nonclustered → clustered → view
                SET @msg = N'Definition changed for indexed view ' + @ivSchema + N'.' + @ivName + N' — dropping for recreation';
                EXEC [SchemaSmith].[PrintWithNoWait] @msg;

                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                SELECT @@SPID, 'index', @ivSchema + '.' + @ivName + '.' + QUOTENAME([Name]), CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
                FROM #UndeclaredIndexes WHERE [Goes] = 1;

                -- A kept index on a column the new definition does not return cannot be made again. The deploy finds out by
                -- trying; a preview asks the engine for the columns (SQL Server 2012).
                IF @WhatIf = 1 AND SchemaSmith.fn_ServerMajorVersion() >= 11
                    EXEC sp_executesql N'SELECT [name] INTO #ViewColumns FROM sys.dm_exec_describe_first_result_set(@d, NULL, 0) WHERE [name] IS NOT NULL;
                        IF EXISTS (SELECT 1 FROM #ViewColumns)
                            UPDATE u SET [Lost] = 1 FROM #UndeclaredIndexes u
                             WHERE EXISTS (SELECT 1 FROM sys.index_columns ic
                                            WHERE ic.object_id = @o AND ic.index_id = u.[IndexId]
                                              AND NOT EXISTS (SELECT 1 FROM #ViewColumns c WHERE c.[name] COLLATE DATABASE_DEFAULT = COL_NAME(ic.object_id, ic.column_id) COLLATE DATABASE_DEFAULT))',
                        N'@d NVARCHAR(MAX), @o INT', @d = @defn, @o = @existingObjectId;

                SELECT @ncDropSql = STUFF((SELECT '; ' + 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                FROM sys.indexes i WHERE i.object_id = @existingObjectId AND i.type > 1
                FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
                IF @ncDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @ncDropSql ELSE EXEC sp_executesql @ncDropSql END;

                SELECT @clDropSql = 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                FROM sys.indexes i WHERE i.object_id = @existingObjectId AND i.type = 1;
                IF @clDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @clDropSql ELSE EXEC sp_executesql @clDropSql END;

                EXEC SchemaSmith.CapturePermissions @Schema = @ivSchema, @Name = @ivName, @Script = @preserveSql OUTPUT;
                SET @sql = 'DROP VIEW ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName);
                IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END);
            END
            ELSE
                SET @needsIndexUpdate = 1; -- Definition unchanged, check indexes
        END
        ELSE
            SET @needsRecreate = 1; -- New view

        -- Create view if needed
        IF @needsRecreate = 1
        BEGIN
            -- Only indexed views are read as existing, so an object already holding the name reaches CREATE VIEW. A
            -- view this product made that lost its index (a deploy failed between the two) is rebuilt; anything else
            -- is refused by name rather than left to fail as "There is already an object named ...".
            IF @existingObjectId IS NULL AND OBJECT_ID(@ivQualified) IS NOT NULL
            BEGIN
                IF OBJECTPROPERTY(OBJECT_ID(@ivQualified), 'IsView') = 1
                   AND EXISTS (SELECT 1 FROM sys.extended_properties ep
                                WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(@ivQualified) AND ep.minor_id = 0
                                  AND ep.name = 'SchemaSmith_Product' AND CAST(ep.value AS NVARCHAR(200)) = @ProductName)
                BEGIN
                    SET @msg = N'Indexed view ' + @ivSchema + N'.' + @ivName + N' has no clustered index — dropping for recreation';
                    EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                    EXEC SchemaSmith.CapturePermissions @Schema = @ivSchema, @Name = @ivName, @Script = @preserveSql OUTPUT;
                    SET @sql = 'DROP VIEW ' + @ivQualified;
                    IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
                    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END);
                END
                ELSE
                BEGIN
                    DECLARE @ivCollisionMsg NVARCHAR(2048) = N'Indexed view ' + @ivSchema + N'.' + @ivName + N' cannot be created: an object of that name already exists and is not owned by product ' + @ProductName + N'. Drop or rename it, or set its SchemaSmith_Product extended property to this product.';
                    RAISERROR('%s', 16, 1, @ivCollisionMsg); RETURN;
                END;
            END;

            SET @sql = 'CREATE VIEW ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName) + ' WITH SCHEMABINDING AS ' + @defn;
            SET @msg = N'Creating indexed view ' + @ivSchema + N'.' + @ivName + CASE WHEN ISNULL(@variantName, N'') <> N'' THEN N' (variant: ' + @variantName + N')' ELSE N'' END;
            EXEC [SchemaSmith].[PrintWithNoWait] @msg;
            IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
            INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldCreate' ELSE 'created' END);

            -- Tag ownership
            IF @WhatIf = 0
            BEGIN
                DECLARE @newObjectId INT = OBJECT_ID(QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName));
                IF @newObjectId IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM sys.extended_properties WHERE major_id = @newObjectId AND minor_id = 0 AND name = 'SchemaSmith_Product')
                    EXEC sp_addextendedproperty 'SchemaSmith_Product', @ProductName, 'SCHEMA', @ivSchema, 'VIEW', @ivName;
            END;
            EXEC SchemaSmith.ReapplyPermissions @Script = @preserveSql, @ObjectType = 'view', @ObjectName = @ivQualified, @WhatIf = @WhatIf;
        END;

        -- Record the declaring template, also on a view kept as it is: one from before views carried it, or one that
        -- moved here from another template, which would otherwise drop it.
        IF @WhatIf = 0
        BEGIN
            SET @recordedTemplate = (SELECT CAST(ep.value AS NVARCHAR(256)) FROM sys.extended_properties ep
                                      WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(@ivQualified) AND ep.minor_id = 0 AND ep.name = 'SchemaSmith_Template');
            IF @recordedTemplate IS NULL
                EXEC sp_addextendedproperty 'SchemaSmith_Template', @TemplateName, 'SCHEMA', @ivSchema, 'VIEW', @ivName;
            ELSE IF @recordedTemplate <> @TemplateName
                EXEC sp_updateextendedproperty 'SchemaSmith_Template', @TemplateName, 'SCHEMA', @ivSchema, 'VIEW', @ivName;
            IF EXISTS (SELECT 1 FROM sys.extended_properties ep
                        WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(@ivQualified) AND ep.minor_id = 0 AND ep.name = 'SchemaSmith_Product'
                          AND CAST(CAST(ep.value AS NVARCHAR(200)) AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400)))
                EXEC sp_updateextendedproperty 'SchemaSmith_Product', @ProductName, 'SCHEMA', @ivSchema, 'VIEW', @ivName;
        END;

        -- Create/update indexes
        IF @needsRecreate = 1 OR @needsIndexUpdate = 1
        BEGIN
            -- For index updates on existing views, diff individual indexes
            IF @needsIndexUpdate = 1 AND @existingObjectId IS NOT NULL
            BEGIN
                -- Build existing index metadata from sys catalog
                DECLARE @ExistingIdx TABLE (
                    Name NVARCHAR(200),
                    IsUnique BIT,
                    IsClustered BIT,
                    IndexColumns NVARCHAR(MAX),
                    IncludeColumns NVARCHAR(MAX),
                    CompressionType NVARCHAR(200),
                    [FillFactor] INT,
                    PadIndex BIT
                );

                DELETE FROM @ExistingIdx;
                INSERT INTO @ExistingIdx (Name, IsUnique, IsClustered, IndexColumns, IncludeColumns, CompressionType, [FillFactor], PadIndex)
                SELECT
                    i.name,
                    i.is_unique,
                    CAST(CASE WHEN i.type = 1 THEN 1 ELSE 0 END AS BIT),
                    STUFF((SELECT ',' + CASE WHEN ic.is_included_column = 0 AND (ic.key_ordinal > 0 OR i.[type] NOT IN (1, 2))
                            THEN QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                            ELSE NULL END
                       FROM sys.index_columns ic
                      INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
                      WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id
                      ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
                    STUFF((SELECT ',' + QUOTENAME(c2.name)
                       FROM sys.index_columns ic2
                      INNER JOIN sys.columns c2 ON ic2.object_id = c2.object_id AND ic2.column_id = c2.column_id
                      WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 1
                      ORDER BY ic2.index_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
                    ISNULL(p.data_compression_desc, 'NONE'),
                    i.fill_factor,
                    i.is_padded
                FROM sys.indexes i
                -- Every partition, not the first: MIXED when they differ.
                CROSS APPLY (SELECT [data_compression_desc] = SchemaSmith.fn_PartitionCompression(i.object_id, i.index_id)) p
                WHERE i.object_id = @existingObjectId AND i.type > 0;

                -- Parse desired indexes from JSON
                DECLARE @DesiredIdx TABLE (
                    Name NVARCHAR(200),
                    IsUnique BIT,
                    IsClustered BIT,
                    IndexColumns NVARCHAR(MAX),
                    IncludeColumns NVARCHAR(MAX),
                    CompressionType NVARCHAR(200),
                    [FillFactor] INT,
                    PadIndex BIT
                );

                DELETE FROM @DesiredIdx;
                INSERT INTO @DesiredIdx (Name, IsUnique, IsClustered, IndexColumns, IncludeColumns, CompressionType, [FillFactor], PadIndex)
                SELECT
                    [SchemaSmith].[fn_StripBracketWrapping](idx.value('(Name/text())[1]', 'NVARCHAR(500)')),
                    CAST(ISNULL(idx.value('(Unique/text())[1]', 'VARCHAR(8)'), 'false') AS BIT),
                    CAST(ISNULL(idx.value('(Clustered/text())[1]', 'VARCHAR(8)'), 'false') AS BIT),
                    -- Each name bracketed as the live side's QUOTENAME writes it (the JSON tier's twin).
                    STUFF((SELECT ',' + CASE WHEN UPPER(RTRIM(LTRIM(l.[value])) COLLATE Latin1_General_BIN2) LIKE '% DESC'
                                             THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM(LTRIM(l.[value])), 1, LEN(RTRIM(LTRIM(l.[value]))) - 5)) + ' DESC'
                                             WHEN UPPER(RTRIM(LTRIM(l.[value])) COLLATE Latin1_General_BIN2) LIKE '% ASC'
                                             THEN SchemaSmith.fn_SafeBracketWrap(SUBSTRING(RTRIM(LTRIM(l.[value])), 1, LEN(RTRIM(LTRIM(l.[value]))) - 4))
                                             ELSE SchemaSmith.fn_SafeBracketWrap(LTRIM(RTRIM(l.[value])))
                                             END
                             FROM SchemaSmith.fn_SplitList(idx.value('(IndexColumns/text())[1]', 'NVARCHAR(MAX)'), ',') l
                            WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM(l.[value]))) <> ''
                            ORDER BY l.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''),
                    ISNULL(STUFF((SELECT ',' + SchemaSmith.fn_SafeBracketWrap(LTRIM(RTRIM(l.[value])))
                                    FROM SchemaSmith.fn_SplitList(idx.value('(IncludeColumns/text())[1]', 'NVARCHAR(MAX)'), ',') l
                                   WHERE SchemaSmith.fn_StripBracketWrapping(RTRIM(LTRIM(l.[value]))) <> ''
                                   ORDER BY l.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, ''), ''),
                    ISNULL(idx.value('(CompressionType/text())[1]', 'NVARCHAR(200)'), 'NONE'),
                    CAST(ISNULL(idx.value('(FillFactor/text())[1]', 'NVARCHAR(20)'), '0') AS INT),
                    CAST(ISNULL(idx.value('(PadIndex/text())[1]', 'VARCHAR(8)'), 'false') AS BIT)
                FROM @indexXml.nodes('Indexes') AS Y(idx);

                -- Determine if the clustered index needs changing
                -- If so, ALL nonclustered indexes must be dropped first (SQL Server requirement)
                DECLARE @clusteredNeedsChange BIT = 0;

                -- Clustered changed or removed
                IF EXISTS (
                    SELECT 1 FROM @ExistingIdx e
                    WHERE e.IsClustered = 1
                    AND (NOT EXISTS (SELECT 1 FROM @DesiredIdx d WHERE d.Name = e.Name AND d.IsClustered = 1)
                         OR EXISTS (SELECT 1 FROM @DesiredIdx d WHERE d.Name = e.Name AND d.IsClustered = 1
                                    AND (d.IsUnique != e.IsUnique OR d.IndexColumns != e.IndexColumns
                                         OR ISNULL(d.IncludeColumns, '') != ISNULL(e.IncludeColumns, '')
                                         OR d.CompressionType != e.CompressionType
                                         OR (@UpdateFillFactor = 1 AND d.[FillFactor] != e.[FillFactor])
                                         OR ISNULL(d.PadIndex, 0) != ISNULL(e.PadIndex, 0))))
                )
                    SET @clusteredNeedsChange = 1;

                -- New clustered index where none existed
                IF NOT EXISTS (SELECT 1 FROM @ExistingIdx WHERE IsClustered = 1)
                   AND EXISTS (SELECT 1 FROM @DesiredIdx WHERE IsClustered = 1)
                    SET @clusteredNeedsChange = 1;

                IF @clusteredNeedsChange = 1
                BEGIN
                    -- Clustered index changing — must drop all indexes (nonclustered → clustered)
                    SET @msg = N'Clustered index changed on ' + @ivSchema + N'.' + @ivName + N' — dropping all indexes for recreation';
                    EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                    SET @ivIndexesChanged = 1;
                    SET @allIndexesGo = 1;

                    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    SELECT @@SPID, 'index', @ivSchema + '.' + @ivName + '.' + QUOTENAME([Name]), CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
                    FROM #UndeclaredIndexes WHERE [Goes] = 1;

                    SET @ncDropSql = NULL;
                    SELECT @ncDropSql = STUFF((SELECT '; ' + 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                    FROM sys.indexes i WHERE i.object_id = @existingObjectId AND i.type > 1
                    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
                    IF @ncDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @ncDropSql ELSE EXEC sp_executesql @ncDropSql END;

                    SET @clDropSql = NULL;
                    SELECT @clDropSql = 'DROP INDEX ' + QUOTENAME(i.name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                    FROM sys.indexes i WHERE i.object_id = @existingObjectId AND i.type = 1;
                    IF @clDropSql IS NOT NULL BEGIN IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @clDropSql ELSE EXEC sp_executesql @clDropSql END;
                END
                ELSE
                BEGIN
                    -- Clustered index unchanged — drop only changed and removed nonclustered indexes
                    DECLARE @dropSql NVARCHAR(MAX);

                    -- Drop changed nonclustered indexes (properties differ from spec)
                    SET @dropSql = NULL;
                    SELECT @dropSql = STUFF((SELECT '; ' + 'DROP INDEX ' + QUOTENAME(e.Name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                    FROM @ExistingIdx e
                    INNER JOIN @DesiredIdx d ON d.Name = e.Name
                    WHERE e.IsClustered = 0
                    AND (d.IsUnique != e.IsUnique OR d.IsClustered != e.IsClustered
                         OR d.IndexColumns != e.IndexColumns
                         OR ISNULL(d.IncludeColumns, '') != ISNULL(e.IncludeColumns, '')
                         OR d.CompressionType != e.CompressionType
                         OR (@UpdateFillFactor = 1 AND d.[FillFactor] != e.[FillFactor])
                                         OR ISNULL(d.PadIndex, 0) != ISNULL(e.PadIndex, 0))
                    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
                    IF @dropSql IS NOT NULL
                    BEGIN
                        SET @msg = N'Dropping changed nonclustered indexes on ' + @ivSchema + N'.' + @ivName;
                        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                        SET @ivIndexesChanged = 1;
                        IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @dropSql ELSE EXEC sp_executesql @dropSql;
                    END;

                    -- Drop the nonclustered indexes the package does not declare and the settings let go
                    SET @dropSql = NULL;
                    SELECT @dropSql = STUFF((SELECT '; ' + 'DROP INDEX ' + QUOTENAME(e.Name) + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                    FROM #UndeclaredIndexes e
                    WHERE e.[Goes] = 1
                    FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '');
                    IF @dropSql IS NOT NULL
                    BEGIN
                        SET @msg = N'Dropping removed nonclustered indexes on ' + @ivSchema + N'.' + @ivName;
                        EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                        INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        SELECT @@SPID, 'index', @ivSchema + '.' + @ivName + '.' + QUOTENAME([Name]), CASE WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
                        FROM #UndeclaredIndexes WHERE [Goes] = 1;
                        SET @ivIndexesChanged = 1;
                        IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @dropSql ELSE EXEC sp_executesql @dropSql;
                    END;
                END;
            END;

            -- Create missing indexes (clustered first, then nonclustered)
            -- For new views: all indexes are missing
            -- For index updates: only dropped/new indexes are missing (unchanged indexes still exist and are skipped)
            -- Create missing indexes (clustered first, then nonclustered) in one batch.
            -- Already-existing indexes are skipped via the NOT EXISTS filter (unchanged during an
            -- index-only update). FillFactor is emitted whenever > 0, matching the per-index form.
            DECLARE @createIdxSql NVARCHAR(MAX);
            SELECT @createIdxSql = STUFF((SELECT '; ' + CHAR(13) + CHAR(10)
                    + 'CREATE '
                    + CASE WHEN v.IsUnique = 1 THEN 'UNIQUE ' ELSE '' END
                    + CASE WHEN v.IsClustered = 1 THEN 'CLUSTERED ' ELSE '' END
                    + 'INDEX ' + QUOTENAME(v.IdxName)
                    + ' ON ' + QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName)
                    + ' (' + v.IdxColumns + ')'
                    + CASE WHEN v.IdxInclude IS NOT NULL THEN ' INCLUDE (' + v.IdxInclude + ')' ELSE '' END
                    + CASE WHEN w.WithOptions <> '' THEN ' WITH (' + STUFF(w.WithOptions, 1, 2, '') + ')' ELSE '' END
            FROM @indexXml.nodes('Indexes') AS Y(idx)
            CROSS APPLY (VALUES (
                [SchemaSmith].[fn_StripBracketWrapping](idx.value('(Name/text())[1]', 'NVARCHAR(500)')),
                CAST(ISNULL(idx.value('(Unique/text())[1]', 'VARCHAR(8)'), 'false') AS BIT),
                CAST(ISNULL(idx.value('(Clustered/text())[1]', 'VARCHAR(8)'), 'false') AS BIT),
                idx.value('(IndexColumns/text())[1]', 'NVARCHAR(MAX)'),
                idx.value('(IncludeColumns/text())[1]', 'NVARCHAR(MAX)'),
                ISNULL(idx.value('(CompressionType/text())[1]', 'NVARCHAR(200)'), 'NONE'),
                CAST(ISNULL(idx.value('(FillFactor/text())[1]', 'NVARCHAR(20)'), '0') AS INT),
                CAST(ISNULL(idx.value('(PadIndex/text())[1]', 'VARCHAR(8)'), 'false') AS BIT)
            )) AS v(IdxName, IsUnique, IsClustered, IdxColumns, IdxInclude, Compression, FillFactorV, PadIndexV)
            CROSS APPLY (VALUES (
                -- One WITH clause from an option list rather than a branch per combination:
                -- three options would need eight branches, and the next one sixteen.
                CASE WHEN v.Compression <> 'NONE' THEN ', DATA_COMPRESSION = ' + v.Compression ELSE '' END
              + CASE WHEN v.FillFactorV > 0 THEN ', FILLFACTOR = ' + CAST(v.FillFactorV AS NVARCHAR(10)) ELSE '' END
              + CASE WHEN v.PadIndexV = 1 THEN ', PAD_INDEX = ON' ELSE '' END
            )) AS w(WithOptions)
            WHERE NOT EXISTS (
                SELECT 1 FROM sys.indexes si
                WHERE si.object_id = OBJECT_ID(QUOTENAME(@ivSchema) + '.' + QUOTENAME(@ivName))
                AND si.name COLLATE DATABASE_DEFAULT = v.IdxName
            )
            ORDER BY CASE WHEN v.IsClustered = 1 THEN 0 ELSE 1 END FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 4, '');

            IF @createIdxSql IS NOT NULL
            BEGIN
                EXEC [SchemaSmith].[PrintWithNoWait] @createIdxSql;
                IF @WhatIf = 0 EXEC sp_executesql @createIdxSql;
                SET @ivIndexesChanged = 1;
            END;

            -- The kept indexes that went with the view or its clustered index come back as they were.
            DECLARE kept_cursor CURSOR LOCAL STATIC FOR
                SELECT [Name], [CreateSql] FROM #UndeclaredIndexes WHERE @allIndexesGo = 1 AND [Goes] = 0 AND [Lost] = 0 ORDER BY [IndexId];
            OPEN kept_cursor;
            FETCH NEXT FROM kept_cursor INTO @keptName, @keptSql;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @msg = N'Making index ' + @ivSchema + N'.' + @ivName + N'.' + @keptName + N', which the package does not declare, again:' + CHAR(13) + CHAR(10) + @keptSql;
                EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                SET @attempt = CASE WHEN @WhatIf = 1 THEN 0 ELSE 3 END;
                WHILE @attempt > 0
                BEGIN
                    BEGIN TRY
                        EXEC sp_executesql @keptSql;
                        SET @attempt = 0;
                    END TRY
                    BEGIN CATCH
                        -- A deadlock (1205) is tried again.
                        SET @attempt = CASE WHEN ERROR_NUMBER() = 1205 THEN @attempt - 1 ELSE 0 END;
                        IF @attempt = 0
                        BEGIN
                            SET @msg = N'  WARNING: Index ' + @ivSchema + N'.' + @ivName + N'.' + @keptName + N' could not be made again after its view changed, and is gone: ' + ERROR_MESSAGE();
                            EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                            UPDATE #UndeclaredIndexes SET [Lost] = 1 WHERE [Name] = @keptName;
                        END;
                    END CATCH;
                END;
                FETCH NEXT FROM kept_cursor INTO @keptName, @keptSql;
            END;
            CLOSE kept_cursor;
            DEALLOCATE kept_cursor;
            INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT @@SPID, 'index', @ivSchema + '.' + @ivName + '.' + QUOTENAME([Name]),
                   CASE WHEN [Lost] = 0 THEN 'dropSuppressed' WHEN @WhatIf = 1 THEN 'wouldDrop' ELSE 'dropped' END
            FROM #UndeclaredIndexes WHERE [Goes] = 0 AND ([Lost] = 1 OR @CaptureWouldDrop = 1);

            -- Record the declared ones as this product's.
            IF @WhatIf = 0
            BEGIN
                SET @sql = (SELECT 'EXEC ' + CASE WHEN ep.name IS NULL THEN 'sp_addextendedproperty' ELSE 'sp_updateextendedproperty' END + ' N''ProductName'', N''' + REPLACE(@ProductName, '''', '''''') +
                                   ''', N''SCHEMA'', N''' + REPLACE(@ivSchema, '''', '''''') + ''', N''VIEW'', N''' + REPLACE(@ivName, '''', '''''') + ''', N''INDEX'', N''' + REPLACE(i.name, '''', '''''') + ''';'
                              FROM sys.indexes i
                              LEFT JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id AND ep.name = 'ProductName'
                             WHERE i.object_id = OBJECT_ID(@ivQualified) AND i.type > 0
                               AND NOT EXISTS (SELECT 1 FROM #UndeclaredIndexes u WHERE u.[Name] = i.name COLLATE DATABASE_DEFAULT)
                               AND (ep.name IS NULL OR CAST(CAST(ep.value AS NVARCHAR(200)) AS VARBINARY(400)) <> CAST(@ProductName AS VARBINARY(400)))
                               FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)');
                IF @sql IS NOT NULL EXEC sp_executesql @sql;
            END;
            IF @needsIndexUpdate = 1 AND @ivIndexesChanged = 1
                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END);
        END;

        -- The declared description, once the view exists. '' removes it; an omitted one leaves whatever is there.
        IF @description IS NOT NULL
        BEGIN
            DECLARE @existingDescription NVARCHAR(MAX), @descriptionFound BIT;
            SET @existingDescription = NULL;
            SET @descriptionFound = 0;
            SELECT @existingDescription = CONVERT(NVARCHAR(MAX), ep.[value]), @descriptionFound = 1
              FROM sys.extended_properties ep
             WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.[name] = 'MS_Description' AND ep.major_id = OBJECT_ID(@ivQualified);
            IF (@description = '' AND @descriptionFound = 1)
               OR (@description <> '' AND (@descriptionFound = 0 OR @existingDescription <> @description COLLATE Latin1_General_BIN2))
            BEGIN
                SET @sql = CASE WHEN @description = '' THEN 'EXEC sp_dropextendedproperty @name = N''MS_Description'', '
                                WHEN @descriptionFound = 1 THEN 'EXEC sp_updateextendedproperty @name = N''MS_Description'', @value = N''' + REPLACE(@description, '''', '''''') + ''', '
                                ELSE 'EXEC sp_addextendedproperty @name = N''MS_Description'', @value = N''' + REPLACE(@description, '''', '''''') + ''', ' END +
                           '@level0type = N''SCHEMA'', @level0name = N''' + REPLACE(@ivSchema, '''', '''''') + ''', @level1type = N''VIEW'', @level1name = N''' + REPLACE(@ivName, '''', '''''') + '''';
                SET @msg = N'  ' + CASE WHEN @description = '' THEN N'Removing' ELSE N'Setting' END + N' the description of indexed view ' + @ivSchema + N'.' + @ivName;
                EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                  VALUES (@@SPID, 'indexedView', @ivSchema + '.' + @ivName, CASE WHEN @WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END);
            END;
        END;

        -- Each declared index's description, by the same rules as the JSON tier. An empty <Description/> has no text, so
        -- its presence is what says "remove". An index the view does not have yet (WhatIf) has none.
        DECLARE @ivIndexName NVARCHAR(500), @ivIndexDescription NVARCHAR(MAX), @ivIndexId INT;
        DECLARE index_description_cursor CURSOR LOCAL FAST_FORWARD FOR
            SELECT [SchemaSmith].[fn_StripBracketWrapping](idx.value('(Name/text())[1]', 'NVARCHAR(500)')),
                   ISNULL(idx.value('(Description/text())[1]', 'NVARCHAR(MAX)'), '')
              FROM @indexXml.nodes('Indexes') AS Y(idx)
             WHERE idx.exist('Description') = 1;
        OPEN index_description_cursor;
        FETCH NEXT FROM index_description_cursor INTO @ivIndexName, @ivIndexDescription;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            SET @ivIndexId = (SELECT index_id FROM sys.indexes WHERE [object_id] = OBJECT_ID(@ivQualified) AND [name] = @ivIndexName);
            SET @existingDescription = NULL;
            SET @descriptionFound = 0;
            SELECT @existingDescription = CONVERT(NVARCHAR(MAX), ep.[value]), @descriptionFound = 1
              FROM sys.extended_properties ep
             WHERE ep.class = 7 AND ep.[name] = 'MS_Description' AND ep.major_id = OBJECT_ID(@ivQualified) AND ep.minor_id = @ivIndexId;
            IF (@ivIndexDescription = '' AND @descriptionFound = 1)
               OR (@ivIndexDescription <> '' AND (@descriptionFound = 0 OR @existingDescription <> @ivIndexDescription COLLATE Latin1_General_BIN2))
            BEGIN
                SET @sql = CASE WHEN @ivIndexDescription = '' THEN 'EXEC sp_dropextendedproperty @name = N''MS_Description'', '
                                WHEN @descriptionFound = 1 THEN 'EXEC sp_updateextendedproperty @name = N''MS_Description'', @value = N''' + REPLACE(@ivIndexDescription, '''', '''''') + ''', '
                                ELSE 'EXEC sp_addextendedproperty @name = N''MS_Description'', @value = N''' + REPLACE(@ivIndexDescription, '''', '''''') + ''', ' END +
                           '@level0type = N''SCHEMA'', @level0name = N''' + REPLACE(@ivSchema, '''', '''''') + ''', @level1type = N''VIEW'', @level1name = N''' + REPLACE(@ivName, '''', '''''') +
                           ''', @level2type = N''INDEX'', @level2name = N''' + REPLACE(@ivIndexName, '''', '''''') + '''';
                SET @msg = N'  ' + CASE WHEN @ivIndexDescription = '' THEN N'Removing' ELSE N'Setting' END + N' the description of index ' + @ivSchema + N'.' + @ivName + N'.' + @ivIndexName;
                EXEC [SchemaSmith].[PrintWithNoWait] @msg;
                IF @WhatIf = 1 EXEC [SchemaSmith].[PrintWithNoWait] @sql ELSE EXEC sp_executesql @sql;
                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                  VALUES (@@SPID, 'index', @ivSchema + '.' + @ivName + '.' + @ivIndexName, CASE WHEN @WhatIf = 1 THEN 'wouldModify' ELSE 'modified' END);
            END;
            FETCH NEXT FROM index_description_cursor INTO @ivIndexName, @ivIndexDescription;
        END;
        CLOSE index_description_cursor;
        DEALLOCATE index_description_cursor;

        FETCH NEXT FROM view_cursor INTO @ivSchema, @ivName, @defn, @indexXml, @variantName, @description;
    END;
    CLOSE view_cursor;
    DEALLOCATE view_cursor;
END;
