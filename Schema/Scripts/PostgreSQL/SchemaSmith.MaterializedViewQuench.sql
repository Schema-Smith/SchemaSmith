-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- A view's text with letter case and blanks folded outside strings and quoted names, where they carry no meaning.
CREATE OR REPLACE FUNCTION "SchemaSmith"."FoldOutsideQuotes"(p_Text TEXT)
RETURNS TEXT
LANGUAGE sql
IMMUTABLE
AS $$
  SELECT STRING_AGG(CASE WHEN LEFT(m.part[1], 1) IN ('''', '"') THEN m.part[1]
                         ELSE UPPER(REGEXP_REPLACE(m.part[1], '\s+', ' ', 'g') COLLATE "C") END, '' ORDER BY m.ord)
    FROM REGEXP_MATCHES(p_Text, '(''[^'']*''|"[^"]*"|[^''"]+|[''"])', 'g') WITH ORDINALITY AS m(part, ord);
$$;

-- ProductOwnership reads and writes are scoped to p_TemplateName, including the inline
-- view-removed-from-product detection, so one template's prune pass never considers another
-- template's materialized views.
-- No parameter has a default: a call shaped for an older release must not match this signature (42725, see
-- PostgreSqlSignatureCompatibilityTests). Such a call, and one from a user's script, matches the shorter one at the end.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."MaterializedViewQuench"
  (p_ProductName VARCHAR(50),
   p_ViewDefinitions TEXT,
   p_WhatIf BOOLEAN,
   p_UpdateFillFactor BOOLEAN,
   p_TemplateName VARCHAR(256),
   p_SchemaName VARCHAR(256),
   p_DropViewsRemovedFromProduct BOOLEAN,
   p_DropIndexesRemovedFromProduct BOOLEAN,
   p_DropUnknownIndexes BOOLEAN,
   p_CaptureWouldDrop BOOLEAN,
   -- The views the product's other templates declare in this database, a JSON array of { "s": schema, "n": view }.
   p_ViewsDeclaredElsewhere TEXT)
  LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  view_json TEXT = CASE WHEN LEFT(p_ViewDefinitions, 1) = '[' THEN p_ViewDefinitions ELSE '[' || p_ViewDefinitions || ']' END;
  sql_script TEXT = '';
  preserved RECORD;
  kept RECORD;
  v_path TEXT = current_setting('search_path');
  v_tablespace TEXT = current_setting('default_tablespace');
  v_lost TEXT[];
  missing_tablespaces TEXT;
BEGIN
  -- Parse materialized view definitions into temp tables
  DROP TABLE IF EXISTS temp_materialized_views;
  CREATE TEMPORARY TABLE temp_materialized_views AS
  WITH my_views(arr) AS (VALUES(view_json::JSON))
  SELECT te.ord AS "_RowId",
         elem ->> 'Schema' AS "Schema",
         elem ->> 'Name' AS "Name",
         COALESCE(elem ->> 'Definition', '') AS "Definition",
         COALESCE((elem ->> 'WithData')::BOOLEAN, true) AS "WithData",
         COALESCE(elem ->> 'Tablespace', '') AS "Tablespace",
         LOWER(COALESCE(elem ->> 'AccessMethod', 'heap') COLLATE "C") AS "AccessMethod",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         COALESCE(elem ->> 'VariantName', '') AS "VariantName",
         elem ->> 'Description' AS "Description"
  FROM my_views, JSON_ARRAY_ELEMENTS(arr) WITH ORDINALITY AS te(elem, ord);

  -- Evaluate ShouldApplyExpression: remove views whose expression evaluates to false
  -- Scoped by "_RowId": deleting by name removed every variant of a name as soon as one of them did not apply.
  SELECT STRING_AGG('DELETE FROM temp_materialized_views WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_materialized_views
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Parse indexes into temp table
  DROP TABLE IF EXISTS temp_mv_indexes;
  CREATE TEMPORARY TABLE temp_mv_indexes AS
  WITH my_views(arr) AS (VALUES(view_json::JSON))
  SELECT ROW_NUMBER() OVER () AS "_RowId",
         elem ->> 'Schema' AS "ViewSchema",
         elem ->> 'Name' AS "ViewName",
         celem ->> 'Name' AS "Name",
         COALESCE((celem ->> 'Unique')::BOOLEAN, false) AS "Unique",
         COALESCE((celem ->> 'Clustered')::BOOLEAN, false) AS "Clustered",
         REGEXP_REPLACE(COALESCE(celem ->> 'IndexColumns', ''), '\s*,\s*', ',', 'g') AS "IndexColumns",
         COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
         LOWER(COALESCE(celem ->> 'AccessMethod', 'btree') COLLATE "C") AS "AccessMethod",
         COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
         -- Below PG15 NULLS NOT DISTINCT does not exist: the effective column drives compare + emit
         -- (coerced false so an old target neither churns nor emits an unsupported clause); the raw
         -- declared value drives the unsupported-feature policy in MissingMaterializedViewIndexesQuench.
         CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 15 THEN COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) ELSE false END AS "NullsNotDistinct",
         COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) AS "NullsNotDistinctDeclared",
         COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         CASE WHEN p_UpdateFillFactor THEN true ELSE false END AS "UpdateFillFactor",
         -- As a table's index: an undeclared fill factor is the access method's default, written only when declared.
         COALESCE(NULLIF((celem ->> 'FillFactor')::INT2, 0), "SchemaSmith"."IndexFillFactorDefault"(LOWER(COALESCE(celem ->> 'AccessMethod', 'btree') COLLATE "C"))) AS "FillFactor",
         NULLIF((celem ->> 'FillFactor')::INT2, 0) IS NOT NULL AS "FillFactorDeclared",
         -- Storage parameters canonicalised as sorted key=value pairs, fillfactor excluded (FillFactor owns it), and
         -- placement, both as a table's index declares them.
         COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                     FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)
                    WHERE sp.k <> 'fillfactor'), '') AS "StorageParameters",
         COALESCE(celem ->> 'Tablespace', '') AS "Tablespace",
         celem ->> 'Description' AS "Description"
    FROM my_views, JSON_ARRAY_ELEMENTS(arr) WITH ORDINALITY AS te(elem, ord)
    CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS(COALESCE((elem ->> 'Indexes')::JSON, '[]'::JSON)) AS celem(value)
   WHERE te.ord IN (SELECT "_RowId" FROM temp_materialized_views);

  -- Evaluate index ShouldApplyExpression
  SELECT STRING_AGG('DELETE FROM temp_mv_indexes WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_mv_indexes
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Validate ownership
  CALL "SchemaSmith"."ValidateMaterializedViewOwnership"(p_ProductName, p_WhatIf, p_TemplateName);
  -- A declared view that does not exist is created below, so any ownership row under its name, whichever product wrote it,
  -- describes one that is gone (dropped by hand). Left, it would claim the new view.
  IF NOT p_WhatIf THEN
    DELETE FROM "SchemaSmith"."ProductOwnership" po
      USING temp_materialized_views t
     WHERE po."Schema" = t."Schema" AND po."TableName" = t."Name"
       AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = t."Schema" AND c.relname = t."Name" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'));
  END IF;
  -- (ValidateMaterializedViewOwnership does not own temp_product_ownership; the inline
  -- drop-detection below is what enforces per-template/per-schema scope.)

  -- Drop/recreate changed and removed materialized views
  -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
  -- DDL, naming what declares it, as SQL Server refuses a missing partition scheme or filegroup.
  missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                            FROM (SELECT 'materialized view ' || v."Schema" || '.' || v."Name" AS what, v."Tablespace" AS ts FROM temp_materialized_views v
                                UNION ALL SELECT 'index ' || i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name", i."Tablespace"
                                  FROM temp_mv_indexes i JOIN temp_materialized_views v ON v."Schema" = i."ViewSchema" AND v."Name" = i."ViewName") d
                           WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname = d.ts));
  IF missing_tablespaces IS NOT NULL THEN
    RAISE EXCEPTION 'Tablespace not found: %. Create it, or remove Tablespace from the declaration.', missing_tablespaces;
  END IF;

  -- A view another template of the product declares here is still in the product: neither dropped nor listed as kept.
  DROP TABLE IF EXISTS temp_mv_declared_elsewhere;
  CREATE TEMPORARY TABLE temp_mv_declared_elsewhere AS
    SELECT e ->> 's' AS "Schema", e ->> 'n' AS "Name"
      FROM json_array_elements(COALESCE(NULLIF(p_ViewsDeclaredElsewhere, ''), '[]')::JSON) e;

  RAISE NOTICE 'Materialized View Diff - Drop Changed/Removed';

  -- Drop indexes on views that will be dropped (changed definition or removed from product)
  -- The views this pass drops: the product's that the package no longer declares, and the declared ones whose
  -- definition changed. Decided once here, used by the index drop, the view drop and the capture.
  DROP TABLE IF EXISTS temp_mv_to_drop;
  CREATE TEMPORARY TABLE temp_mv_to_drop AS
    SELECT mv.schemaname, mv.matviewname
      FROM (SELECT schemaname, matviewname, definition
              FROM pg_matviews
             WHERE p_SchemaName = '' OR schemaname = p_SchemaName
             OFFSET 0) mv
    WHERE (
      -- View removed from product, unless DropViewsRemovedFromProduct is off (listed below under PreventDrop). Strict on
      -- template_name (legacy '' rows excluded).
      p_DropViewsRemovedFromProduct AND
      -- p_SchemaName non-empty (schema-template iteration) further restricts to the
      -- iterations schema so other tenants views are never dropped.
      EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
               WHERE po."Schema" = mv.schemaname AND po."TableName" = mv.matviewname
                 AND po."IndexName" IS NULL AND po."ProductName" = p_ProductName
                 AND po.template_name = p_TemplateName
                 AND (p_SchemaName = '' OR po."Schema" = p_SchemaName))
      AND NOT EXISTS (SELECT 1 FROM temp_materialized_views t
                       WHERE t."Schema" = mv.schemaname AND t."Name" = mv.matviewname)
      AND NOT EXISTS (SELECT 1 FROM temp_mv_declared_elsewhere e
                       WHERE e."Schema" = mv.schemaname AND e."Name" = mv.matviewname)
    ) OR (
      -- View definition changed; case and blanks count only inside a string or a quoted name
      EXISTS (SELECT 1 FROM temp_materialized_views t
               WHERE t."Schema" = mv.schemaname AND t."Name" = mv.matviewname
                 AND "SchemaSmith"."FoldOutsideQuotes"(TRIM(RTRIM(RTRIM(t."Definition"), ';'))) != "SchemaSmith"."FoldOutsideQuotes"(TRIM(RTRIM(RTRIM(mv.definition), ';')))
                 -- #242: PostgreSQL rewrites a matview body when it stores it (schema-qualifying, re-aliasing),
                 -- so a hand-authored body never matches and the view was rebuilt on every deploy -- which
                 -- re-runs its query. Ask what was actually applied before calling it a change.
                 AND NOT "SchemaSmith"."ExpressionMapUnchanged"(t."Schema", t."Name", 'MATVIEW', t."Name",
                       'definition', t."Definition", mv.definition))
    );

  -- With DropViewsRemovedFromProduct off a view removed from the product is kept; under PreventDrop it is listed for the
  -- deployment summary.
  IF p_CaptureWouldDrop AND NOT p_DropViewsRemovedFromProduct THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
    SELECT pg_backend_pid(), 'materialized view', n.nspname || '.' || c.relname, 'dropSuppressed'
      FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
     WHERE c.relkind = 'm' AND (p_SchemaName = '' OR n.nspname = p_SchemaName)
       AND EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                    WHERE po."Schema" = n.nspname AND po."TableName" = c.relname
                      AND po."IndexName" IS NULL AND po."ProductName" = p_ProductName
                      AND po.template_name = p_TemplateName)
       AND NOT EXISTS (SELECT 1 FROM temp_materialized_views t WHERE t."Schema" = n.nspname AND t."Name" = c.relname)
       AND NOT EXISTS (SELECT 1 FROM temp_mv_declared_elsewhere e WHERE e."Schema" = n.nspname AND e."Name" = c.relname);
  END IF;

  -- What the drop takes with it and the package does not carry: the ACL, owner and comments of each view, put back
  -- after the create pass below.
  DROP TABLE IF EXISTS temp_mv_preserved;
  CREATE TEMPORARY TABLE temp_mv_preserved AS
    SELECT d.schemaname, d.matviewname, "SchemaSmith"."CapturePermissions"(d.schemaname, d.matviewname, 'MATERIALIZED VIEW') AS script
      FROM temp_mv_to_drop d;

  -- The live indexes of the declared views that the package does not declare. One this product made (ProductOwnership) goes by
  -- DropIndexesRemovedFromProduct, one recorded for another product stays, any other goes by DropUnknownIndexes. Read with search_path = pg_catalog, so that every name
  -- outside it is written with its schema.
  PERFORM set_config('search_path', 'pg_catalog', TRUE);
  DROP TABLE IF EXISTS pg_temp.temp_mv_undeclared;
  CREATE TEMPORARY TABLE temp_mv_undeclared AS
    SELECT t."Schema" AS "ViewSchema", t."Name" AS "ViewName", i.relname::TEXT AS "Name", i.oid AS "IndexOid", c.oid AS "ViewOid",
           EXISTS (SELECT 1 FROM pg_temp.temp_mv_to_drop d WHERE d.schemaname = t."Schema" AND d.matviewname = t."Name") AS "Rebuilt",
           CASE WHEN po."ProductName" IS NULL THEN p_DropUnknownIndexes
                WHEN po."ProductName" = p_ProductName THEN p_DropIndexesRemovedFromProduct ELSE FALSE END AS "Goes",
           COALESCE(ts.spcname, '')::TEXT AS "Tablespace",
           pg_get_indexdef(i.oid) || ';' ||
             COALESCE(CHR(10) || 'COMMENT ON INDEX ' || quote_ident(n.nspname) || '.' || quote_ident(i.relname) || ' IS ' || quote_literal(obj_description(i.oid, 'pg_class')) || ';', '') ||
             CASE WHEN idx.indisclustered THEN CHR(10) || 'ALTER MATERIALIZED VIEW ' || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || ' CLUSTER ON ' || quote_ident(i.relname) || ';' ELSE '' END AS "CreateSql"
      FROM pg_temp.temp_materialized_views t
      JOIN pg_namespace n ON n.nspname = t."Schema"
      JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = t."Name" AND c.relkind = 'm'
      JOIN pg_index idx ON idx.indrelid = c.oid
      JOIN pg_class i ON i.oid = idx.indexrelid
      LEFT JOIN pg_tablespace ts ON ts.oid = i.reltablespace
      LEFT JOIN "SchemaSmith"."ProductOwnership" po ON po."Schema" = t."Schema" AND po."TableName" = t."Name" AND po."IndexName" = i.relname
     WHERE NOT EXISTS (SELECT 1 FROM pg_temp.temp_mv_indexes x WHERE x."ViewSchema" = t."Schema" AND x."ViewName" = t."Name" AND x."Name" = i.relname);
  PERFORM set_config('search_path', v_path, TRUE);

  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
  SELECT pg_backend_pid(), 'index', "ViewSchema" || '.' || "ViewName" || '.' || "Name", CASE WHEN p_WhatIf THEN 'wouldDrop' ELSE 'dropped' END
    FROM temp_mv_undeclared WHERE "Rebuilt" AND "Goes";

  -- A kept index on a column the new definition does not return cannot be made again. The deploy finds out by trying; a
  -- preview looks at the columns of a scratch copy, always rolled back.
  IF p_WhatIf THEN
    FOR kept IN SELECT DISTINCT u."ViewSchema", u."ViewName", u."ViewOid", t."Definition"
                  FROM temp_mv_undeclared u JOIN temp_materialized_views t ON t."Schema" = u."ViewSchema" AND t."Name" = u."ViewName"
                 WHERE u."Rebuilt" AND NOT u."Goes" LOOP
      v_lost := NULL;
      BEGIN
        EXECUTE 'CREATE TEMPORARY TABLE schemasmith_probe AS ' || RTRIM(RTRIM(kept."Definition"), ';') || ' WITH NO DATA';
        v_lost := ARRAY(SELECT DISTINCT u."Name"
                          FROM temp_mv_undeclared u
                          JOIN pg_depend dep ON dep.classid = 'pg_class'::regclass AND dep.objid = u."IndexOid"
                                            AND dep.refclassid = 'pg_class'::regclass AND dep.refobjid = u."ViewOid" AND dep.refobjsubid > 0
                          JOIN pg_attribute a ON a.attrelid = dep.refobjid AND a.attnum = dep.refobjsubid
                         WHERE u."ViewOid" = kept."ViewOid" AND NOT u."Goes"
                           AND NOT EXISTS (SELECT 1 FROM pg_attribute x
                                            WHERE x.attrelid = 'pg_temp.schemasmith_probe'::regclass AND x.attnum > 0 AND x.attname = a.attname));
        RAISE EXCEPTION USING ERRCODE = 'SSPRB';
      EXCEPTION
        WHEN SQLSTATE 'SSPRB' THEN NULL;
        WHEN OTHERS THEN v_lost := NULL;
      END;
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'index', kept."ViewSchema" || '.' || kept."ViewName" || '.' || l.name, 'wouldDrop' FROM UNNEST(v_lost) AS l(name);
    END LOOP;
  END IF;

  sql_script = '';
  SELECT STRING_AGG('DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(n.nspname) || '.' || "SchemaSmith"."QuoteName"(i.relname) || ';', CHR(10))
    INTO sql_script
    -- Fence to this iteration's schema: pg_matviews.definition is pg_get_viewdef(oid), which OPENS
    -- the relation. Reading a *sibling* tenant's mat-view definition races with that sibling's
    -- concurrent DROP MATERIALIZED VIEW under parallel fan-out and errors XX000 "could not open
    -- relation with OID". The OFFSET 0 fence guarantees the schema filter runs before pg_get_viewdef.
    FROM (SELECT schemaname, matviewname, definition
            FROM pg_matviews
            WHERE p_SchemaName = '' OR schemaname = p_SchemaName
            OFFSET 0) mv
    JOIN pg_class c ON c.relname = mv.matviewname
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = mv.schemaname)
                   AND c.relkind = 'm'
    JOIN pg_index idx ON idx.indrelid = c.oid
    JOIN pg_class i ON i.oid = idx.indexrelid
    JOIN pg_namespace n ON n.oid = i.relnamespace
    WHERE EXISTS (SELECT 1 FROM temp_mv_to_drop d WHERE d.schemaname = mv.schemaname AND d.matviewname = mv.matviewname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Drop changed/removed views
  sql_script = '';
  SELECT STRING_AGG('RAISE NOTICE ''  Dropping materialized view %.%'', ''' || REPLACE((mv.schemaname)::TEXT, '''', '''''') || ''', ''' || REPLACE((mv.matviewname)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'DROP MATERIALIZED VIEW IF EXISTS ' || "SchemaSmith"."QuoteName"(mv.schemaname) || '.' || "SchemaSmith"."QuoteName"(mv.matviewname) || ';', CHR(10))
    INTO sql_script
    -- Fence to this iteration's schema (see the note on the index-drop query above): keeps
    -- pg_get_viewdef (mv.definition) off sibling tenants' mat-views, which race with their
    -- concurrent DROP MATERIALIZED VIEW under parallel fan-out (XX000 could not open relation).
    FROM (SELECT schemaname, matviewname, definition
            FROM pg_matviews
            WHERE p_SchemaName = '' OR schemaname = p_SchemaName
            OFFSET 0) mv
    WHERE EXISTS (SELECT 1 FROM temp_mv_to_drop d WHERE d.schemaname = mv.schemaname AND d.matviewname = mv.matviewname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Create missing materialized views (new or just dropped because definition changed)
  RAISE NOTICE 'Materialized View Diff - Create Missing';
  sql_script = '';
  SELECT STRING_AGG(
    'RAISE NOTICE ''  Creating materialized view %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name" || CASE WHEN COALESCE(t."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(t."VariantName", '''', '''''') || ')' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
    'CREATE MATERIALIZED VIEW ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name")
    || CASE WHEN NULLIF(t."AccessMethod", '') IS NOT NULL AND t."AccessMethod" != 'heap' THEN ' USING ' || t."AccessMethod" ELSE '' END
    || CASE WHEN NULLIF(t."Tablespace", '') IS NOT NULL THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(t."Tablespace") ELSE '' END
    || ' AS ' || RTRIM(RTRIM(t."Definition"), ';')
    || CASE WHEN t."WithData" THEN ' WITH DATA' ELSE ' WITH NO DATA' END
    || ';',
    CHR(10))
    INTO sql_script
    FROM temp_materialized_views t
    WHERE NOT EXISTS (SELECT 1 FROM pg_matviews mv
                       WHERE mv.schemaname = t."Schema" AND mv.matviewname = t."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Put back what the drop took, on each view the create pass brought back; a view the package no longer declares
  -- stays dropped and gets nothing.
  FOR preserved IN
    SELECT p.schemaname, p.matviewname, p.script
      FROM temp_mv_preserved p
     WHERE p.script IS NOT NULL
       AND EXISTS (SELECT 1 FROM temp_materialized_views t WHERE t."Schema" = p.schemaname AND t."Name" = p.matviewname)
     ORDER BY p.schemaname, p.matviewname
  LOOP
    CALL "SchemaSmith"."ReapplyPermissions"(preserved.script, 'matview', quote_ident(preserved.schemaname) || '.' || quote_ident(preserved.matviewname), p_WhatIf);
  END LOOP;
  DROP TABLE IF EXISTS temp_mv_preserved;
  DROP TABLE IF EXISTS temp_mv_to_drop;

  -- The kept indexes that went with their view come back as they were.
  FOR kept IN SELECT * FROM temp_mv_undeclared WHERE "Rebuilt" AND NOT "Goes" ORDER BY "ViewSchema", "ViewName", "IndexOid" LOOP
    CONTINUE WHEN p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                        WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'index'
                                          AND a."ObjectName" = kept."ViewSchema" || '.' || kept."ViewName" || '.' || kept."Name");
    RAISE NOTICE '  Making index %.%.%, which the package does not declare, again', kept."ViewSchema", kept."ViewName", kept."Name";
    IF p_WhatIf THEN
      CALL "SchemaSmith"."ExecuteOrDebug"(kept."CreateSql", TRUE);
      CONTINUE;
    END IF;
    BEGIN
      PERFORM set_config('default_tablespace', kept."Tablespace", TRUE);
      EXECUTE kept."CreateSql";
    EXCEPTION
      WHEN serialization_failure OR deadlock_detected THEN RAISE;
      WHEN OTHERS THEN
        RAISE WARNING '  WARNING: Index %.%.% could not be made again after its view changed, and is gone: %. It was: %',
          kept."ViewSchema", kept."ViewName", kept."Name", SQLERRM, kept."CreateSql";
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          VALUES (pg_backend_pid(), 'index', kept."ViewSchema" || '.' || kept."ViewName" || '.' || kept."Name", 'dropped');
    END;
    PERFORM set_config('default_tablespace', v_tablespace, TRUE);
  END LOOP;

  -- #242: record what each body was applied with, after the create pass, so a view created moments ago is
  -- recorded on this run rather than rebuilding once more on the next.
  IF NOT p_WhatIf THEN
    -- Re-baselines are reported, not silent: same rule as SchemaSmith.ExpressionMapRecord.
    IF EXISTS (SELECT 1
                 FROM temp_materialized_views t
                 JOIN "SchemaSmith"."ExpressionMap" m
                   ON m."ObjectSchema" = t."Schema" AND m."ObjectTable" = t."Name" AND m."ObjectKind" = 'MATVIEW'
                  AND m."ObjectName" = t."Name" AND m."Slot" = 'definition'
                WHERE m."AuthoredText" = t."Definition" AND m."EngineVersion" != current_setting('server_version')) THEN
      RAISE NOTICE '  Re-baselined % recorded materialized view definition(s) for PostgreSQL %. No view was rebuilt.',
        (SELECT COUNT(*)
           FROM temp_materialized_views t
           JOIN "SchemaSmith"."ExpressionMap" m
             ON m."ObjectSchema" = t."Schema" AND m."ObjectTable" = t."Name" AND m."ObjectKind" = 'MATVIEW'
            AND m."ObjectName" = t."Name" AND m."Slot" = 'definition'
          WHERE m."AuthoredText" = t."Definition" AND m."EngineVersion" != current_setting('server_version')),
        current_setting('server_version');
    END IF;
    INSERT INTO "SchemaSmith"."ExpressionMap" AS em
      ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
       "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
    SELECT t."Schema", t."Name", 'MATVIEW', t."Name", 'definition', t."Definition", mv.definition,
           'PostgreSQL', current_setting('server_version'), NULL, now()
      FROM temp_materialized_views t
      JOIN pg_matviews mv ON mv.schemaname = t."Schema" AND mv.matviewname = t."Name"
     WHERE COALESCE(t."Definition", '') != ''
    ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
    DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText",
                  "CanonicalText" = EXCLUDED."CanonicalText",
                  "EngineVersion" = EXCLUDED."EngineVersion",
                  "UpdatedUtc" = now()
     WHERE em."AuthoredText" != EXCLUDED."AuthoredText"
        OR em."CanonicalText" != EXCLUDED."CanonicalText"
        OR em."EngineVersion" != EXCLUDED."EngineVersion";
  END IF;


  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Materialized View Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  % the description of materialized view %'', ''' || REPLACE((CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'COMMENT ON MATERIALIZED VIEW ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''materialized view'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_materialized_views t
    JOIN pg_class c ON c.relname = t."Name" AND c.relkind = 'm'
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Handle indexes
  CALL "SchemaSmith"."MissingMaterializedViewIndexesQuench"(p_WhatIf, p_UpdateFillFactor, p_CaptureWouldDrop);
  DROP TABLE IF EXISTS temp_mv_undeclared;

  -- Each declared index's description, by the same rules, once the index exists.
  RAISE NOTICE 'Fixup Materialized View Index Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  % the description of index %'', ''' || REPLACE((CASE WHEN i."Description" = '' THEN 'Removing' ELSE 'Setting' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'COMMENT ON INDEX ' || "SchemaSmith"."QuoteName"(i."ViewSchema") || '.' || "SchemaSmith"."QuoteName"(i."Name") || ' IS ' ||
                    CASE WHEN i."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(i."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''index'', ''' || REPLACE(i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_mv_indexes i
    JOIN temp_materialized_views t ON t."Schema" = i."ViewSchema" AND t."Name" = i."ViewName"
    JOIN pg_class c ON c.relname = i."Name" AND c.relkind = 'i'
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = i."ViewSchema")
   WHERE i."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM i."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Fixup ownership
  CALL "SchemaSmith"."FixupMaterializedViewOwnership"(p_ProductName, p_WhatIf, p_TemplateName, p_SchemaName);
END $$;

-- The signature a script of the user's own calls, as documented: by-absence drops on.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."MaterializedViewQuench"
  (p_ProductName VARCHAR(50),
   p_ViewDefinitions TEXT,
   p_WhatIf BOOLEAN = FALSE,
   p_UpdateFillFactor BOOLEAN = TRUE,
   p_TemplateName VARCHAR(256) = '',
   p_SchemaName VARCHAR(256) = '')
  LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  CALL "SchemaSmith"."MaterializedViewQuench"(p_ProductName, p_ViewDefinitions, p_WhatIf, p_UpdateFillFactor, p_TemplateName, p_SchemaName, TRUE, TRUE, FALSE, FALSE, NULL);
END $$;
