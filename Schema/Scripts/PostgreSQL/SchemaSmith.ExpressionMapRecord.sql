-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- #242, PostgreSQL. Records what was applied for every expression-bearing object this run declared: the
-- authored text, the canonical text the engine reports NOW, and the engine version that decides
-- canonicalisation. "SchemaSmith"."ExpressionMapUnchanged" reads it on the next deploy.
--
-- Runs after the apply passes, so an object created moments ago is recorded on the same run rather than
-- churning once more on the next. Re-baselining is the same statement: a row whose engine version no longer
-- matches is overwritten with the current reading, without touching the object.
--
-- The live text is read through exactly the normalisation the comparison uses (StripParenWrapping over
-- pg_get_constraintdef minus its "CHECK " prefix). If the two ever diverge, every constraint would look
-- changed forever -- which is the defect this whole item exists to remove.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ExpressionMapRecord"(p_WhatIf BOOLEAN DEFAULT FALSE)
LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  v_version TEXT := current_setting('server_version');
  v_rebaselined INTEGER := 0;
  v_zone TEXT;
BEGIN
  IF p_WhatIf THEN
    -- #508: a preview leaves the map as it found it, including what ExpressionMapAdopt verified for the preview.
    IF to_regclass('pg_temp.temp_expression_map_adopt_undo') IS NOT NULL THEN
      DELETE FROM "SchemaSmith"."ExpressionMap" m
       USING temp_expression_map_adopt_undo u
       WHERE u."ObjectSchema" = m."ObjectSchema" AND u."ObjectTable" = m."ObjectTable" AND u."ObjectKind" = m."ObjectKind"
         AND u."ObjectName" = m."ObjectName" AND u."Slot" = m."Slot" AND NOT u."WasPresent";
      UPDATE "SchemaSmith"."ExpressionMap" m
         SET "AuthoredText" = u."AuthoredText", "CanonicalText" = u."CanonicalText", "EngineVersion" = u."EngineVersion", "UpdatedUtc" = u."UpdatedUtc"
        FROM temp_expression_map_adopt_undo u
       WHERE u."ObjectSchema" = m."ObjectSchema" AND u."ObjectTable" = m."ObjectTable" AND u."ObjectKind" = m."ObjectKind"
         AND u."ObjectName" = m."ObjectName" AND u."Slot" = m."Slot" AND u."WasPresent";
      TRUNCATE temp_expression_map_adopt_undo;
    END IF;
    RETURN;
  END IF;
  -- Each source is guarded on its own: an index-only quench builds temp_indexes but no temp_columns or
  -- temp_checks, and a full quench may run with no indexes declared.
  IF to_regclass('pg_temp.temp_columns') IS NULL AND to_regclass('pg_temp.temp_indexes') IS NULL THEN RETURN; END IF;

  CREATE TEMPORARY TABLE IF NOT EXISTS temp_expression_map_declared (
    "ObjectSchema" VARCHAR(256) NOT NULL, "ObjectTable" VARCHAR(256) NOT NULL, "ObjectKind" VARCHAR(32) NOT NULL,
    "ObjectName" VARCHAR(256) NOT NULL, "Slot" VARCHAR(32) NOT NULL,
    "AuthoredText" TEXT NOT NULL, "CanonicalText" TEXT NOT NULL);
  TRUNCATE temp_expression_map_declared;

  IF to_regclass('pg_temp.temp_columns') IS NOT NULL AND to_regclass('pg_temp.temp_checks') IS NOT NULL THEN
  -- Check constraints, table- and column-level. PostgreSQL stores both identically; the column form is
  -- recognised by the CK_<table>_<column> name the create pass gives it.
  INSERT INTO temp_expression_map_declared
    SELECT c."TableSchema", c."TableName", 'CHECK', c."Name", 'expression', c."Expression",
           "SchemaSmith"."CheckPredicate"(con.oid)
      FROM temp_checks c
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
       AND con.conname = c."Name"
       AND con.contype = 'c'
     WHERE COALESCE(c."Expression", '') != '';

  INSERT INTO temp_expression_map_declared
    SELECT col."TableSchema", col."TableName", 'CHECK', con.conname, 'expression', col."CheckExpression",
           "SchemaSmith"."CheckPredicate"(con.oid)
      FROM temp_columns col
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(col."TableSchema") || '.' || "SchemaSmith"."QuoteName"(col."TableName"))
       AND con.conname = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT
       AND con.contype = 'c'
     WHERE COALESCE(col."CheckExpression", '') != ''
       AND NOT EXISTS (SELECT 1 FROM temp_expression_map_declared d
                        WHERE d."ObjectSchema" = col."TableSchema" AND d."ObjectTable" = col."TableName"
                          AND d."ObjectName" = con.conname);

  -- Generated columns: compared raw today, so any non-trivial expression churned on every deploy.
  INSERT INTO temp_expression_map_declared
    SELECT col."TableSchema", col."TableName", 'COLUMN', col."Name", 'generated', col."GenerationExpression",
           COALESCE(a.generation_expression, '')
      FROM temp_columns col
      JOIN information_schema.columns a
        ON a.table_schema = col."TableSchema" AND a.table_name = col."TableName" AND a.column_name = col."Name"
     WHERE COALESCE(col."GenerationExpression", '') != '';

  -- Column defaults, read as ModifiedTableQuench reads them (information_schema). A serial column's default is built
  -- from the catalog and never authored; an identity or generated column has no default to record.
  INSERT INTO temp_expression_map_declared
    SELECT col."TableSchema", col."TableName", 'COLUMN', col."Name", 'default', col."Default", a.column_default::TEXT
      FROM temp_columns col
      JOIN information_schema.columns a
        ON a.table_schema = col."TableSchema" AND a.table_name = col."TableName" AND a.column_name = col."Name"
     WHERE COALESCE(col."Default", '') != '' AND a.column_default IS NOT NULL
       AND NOT col."IsSerial"
       AND COALESCE(col."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%'
       AND COALESCE(col."GenerationExpression", '') = '';
  END IF;

  IF to_regclass('pg_temp.temp_indexes') IS NOT NULL THEN
  -- Partial-index filter expressions.
  INSERT INTO temp_expression_map_declared
    -- Read EXACTLY as BuildExistingIndexesSnapshot reads it -- raw PG_GET_EXPR, no paren stripping. Recording
    -- a differently-normalised form than the comparison uses would make every partial index look changed
    -- forever, which is the defect this whole item exists to remove.
    SELECT i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter', i."FilterExpression",
           COALESCE(PG_GET_EXPR(idx.indpred, idx.indrelid), '')
      FROM temp_indexes i
      -- Bound to the index's OWN table, like every other join here. Matching on relname alone matched a
      -- same-named index in any other schema -- legal in PostgreSQL, ordinary in schema-per-tenant -- which put
      -- two rows on one key and killed the deploy at this INSERT with "ON CONFLICT DO UPDATE command cannot
      -- affect row a second time", after all the DDL had run; and where the declared index did not exist yet it
      -- recorded the FOREIGN index's predicate as this one's baseline. 'I' is a partitioned index.
      JOIN pg_catalog.pg_index idx
        ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(i."TableSchema") || '.' || "SchemaSmith"."QuoteName"(i."TableName"))
      JOIN pg_catalog.pg_class ic
        ON ic.oid = idx.indexrelid AND ic.relname = i."Name" AND ic.relkind IN ('i', 'I')
     WHERE COALESCE(i."FilterExpression", '') != '';

  -- Expression index keys: the declared list as the compare consumes it, against IndexKeyList, as the snapshot reads it.
  -- A list of plain columns already compares equal and needs no row.
  INSERT INTO temp_expression_map_declared
    SELECT i."TableSchema", i."TableName", 'INDEX', i."Name", 'keys',
           "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns"),
           "SchemaSmith"."IndexKeyList"(idx.indexrelid)
      FROM temp_indexes i
      JOIN pg_catalog.pg_index idx
        ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(i."TableSchema") || '.' || "SchemaSmith"."QuoteName"(i."TableName"))
      JOIN pg_catalog.pg_class ic
        ON ic.oid = idx.indexrelid AND ic.relname = i."Name" AND ic.relkind IN ('i', 'I')
     WHERE i."IndexColumns" LIKE '%(%';
  END IF;

  -- Exclusion constraints, keys and predicate, read as ModifiedTableQuench's snapshot reads them.
  IF to_regclass('pg_temp.temp_excludes') IS NOT NULL THEN
    INSERT INTO temp_expression_map_declared
      SELECT c."TableSchema", c."TableName", 'EXCLUDE', c."Name", 'keys',
             "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns"),
             "SchemaSmith"."ExcludeKeyList"(con.oid)
        FROM temp_excludes c
        JOIN pg_catalog.pg_constraint con
          ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
         AND con.conname = c."Name" AND con.contype = 'x';
    INSERT INTO temp_expression_map_declared
      SELECT c."TableSchema", c."TableName", 'EXCLUDE', c."Name", 'filter', c."FilterExpression",
             COALESCE("SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)), '')
        FROM temp_excludes c
        JOIN pg_catalog.pg_constraint con
          ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
         AND con.conname = c."Name" AND con.contype = 'x'
        JOIN pg_catalog.pg_index idx ON idx.indexrelid = con.conindid
       WHERE COALESCE(c."FilterExpression", '') != '';
  END IF;

  -- Extended statistics carrying an expression: the whole column list, in the normalised live form the
  -- comparison reads (SchemaSmith.StatisticsLiveColumns).
  IF to_regclass('pg_temp.temp_statistics') IS NOT NULL THEN
    INSERT INTO temp_expression_map_declared
      SELECT ts."TableSchema", ts."TableName", 'STATISTIC', ts."Name", 'columns', ts."StatisticsColumns",
             "SchemaSmith"."StatisticsLiveColumns"(se.oid)
        FROM temp_statistics ts
        JOIN pg_namespace n ON n.nspname = ts."TableSchema"
        JOIN pg_class rel ON rel.relnamespace = n.oid AND rel.relname = ts."TableName"
        JOIN pg_statistic_ext se ON se.stxrelid = rel.oid AND se.stxname = ts."Name"
       WHERE ts."StatisticsColumns" LIKE '%(%';
  END IF;

  -- Row-level security policy expressions, one slot per clause. Raw pg_policies text, as the comparison reads it.
  IF to_regclass('pg_temp.temp_policies') IS NOT NULL THEN
    INSERT INTO temp_expression_map_declared
      SELECT tp."TableSchema", tp."TableName", 'POLICY', tp."Name", 'using', tp."UsingExpression", pol.qual
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
       WHERE NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL AND pol.qual IS NOT NULL;
    INSERT INTO temp_expression_map_declared
      SELECT tp."TableSchema", tp."TableName", 'POLICY', tp."Name", 'check', tp."WithCheckExpression", pol.with_check
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
       WHERE NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL AND pol.with_check IS NOT NULL;
  END IF;

  -- Partition keys and bounds, which PartitionVerify probes on a scratch copy when the declared text differs from the
  -- engine's. A run that reaches here passed that check (it raises otherwise), so the live text is the declared one's.
  -- Read in UTC, as PartitionVerify reads them: a timestamptz bound renders in the session's time zone.
  -- An index-only quench builds a temp_tables with no partitioning (and a session's earlier run can leave temp_partitions).
  IF to_regclass('pg_temp.temp_partitions') IS NOT NULL
     AND EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass('pg_temp.temp_tables') AND attname = 'PartitionMethod' AND NOT attisdropped) THEN
    v_zone := current_setting('TimeZone');
    PERFORM set_config('TimeZone', 'UTC', true);
    INSERT INTO temp_expression_map_declared
      SELECT k.sch, k.obj, 'PARTITION', k.obj, 'key', k.declared, pg_get_partkeydef(c.oid)
        FROM (SELECT t."Schema" AS sch, t."Name" AS obj, t."PartitionMethod" || ' (' || t."PartitionExpression" || ')' AS declared
                FROM temp_tables t WHERE t."PartitionMethod" <> ''
              UNION ALL
              SELECT p."TableSchema", p."Name", p."Method" || ' (' || p."Expression" || ')'
                FROM temp_partitions p WHERE p."Method" <> '') k
        JOIN pg_class c ON c.oid = to_regclass("SchemaSmith"."QuoteName"(k.sch) || '.' || "SchemaSmith"."QuoteName"(k.obj))
       WHERE c.relkind = 'p' AND pg_get_partkeydef(c.oid) <> k.declared;
    INSERT INTO temp_expression_map_declared
      SELECT p."TableSchema", p."ParentName", 'PARTITION', p."Name", 'bound', p."Bound", pg_get_expr(c.relpartbound, c.oid)
        FROM temp_partitions p
        JOIN pg_class c ON c.oid = to_regclass("SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."Name"))
       WHERE c.relispartition AND NULLIF(TRIM(p."Bound"), '') IS NOT NULL
         AND pg_get_expr(c.relpartbound, c.oid) <> p."Bound";
    PERFORM set_config('TimeZone', v_zone, true);
  END IF;

  -- Say so when a re-baseline happens (Paul, 2026-09-08: "re-baseline, and say so in the log -- log the count so
  -- it is visible rather than silent"). A re-baseline is a row whose DECLARATION is unchanged but whose engine
  -- context moved -- an engine upgrade or a compatibility-level change. A row whose declaration also changed was
  -- APPLIED, not re-baselined, and is not counted.
  SELECT COUNT(*) INTO v_rebaselined
    FROM temp_expression_map_declared d
    JOIN "SchemaSmith"."ExpressionMap" m
      ON m."ObjectSchema" = d."ObjectSchema" AND m."ObjectTable" = d."ObjectTable" AND m."ObjectKind" = d."ObjectKind"
     AND m."ObjectName" = d."ObjectName" AND m."Slot" = d."Slot"
   WHERE m."AuthoredText" = d."AuthoredText"
     AND m."EngineVersion" != v_version
     -- A row left by a table dropped outside the deploy and created again in this one recorded nothing the run kept.
     AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                      WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'table' AND a."ActionType" = 'created'
                        AND a."ObjectName" = d."ObjectSchema" || '.' || d."ObjectTable");
  IF v_rebaselined > 0 THEN
    RAISE NOTICE '  Re-baselined % recorded expression(s): they were recorded under a different PostgreSQL version, and their stored canonical text is now refreshed for %. No object was changed.', v_rebaselined, v_version;
  END IF;

  INSERT INTO "SchemaSmith"."ExpressionMap" AS em
    ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
     "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
  SELECT d."ObjectSchema", d."ObjectTable", d."ObjectKind", d."ObjectName", d."Slot", d."AuthoredText",
         d."CanonicalText", 'PostgreSQL', v_version, NULL, now()
    FROM temp_expression_map_declared d
  ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
  DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText",
                "CanonicalText" = EXCLUDED."CanonicalText",
                "EngineVersion" = EXCLUDED."EngineVersion",
                "UpdatedUtc" = now()
   WHERE em."AuthoredText" != EXCLUDED."AuthoredText"
      OR em."CanonicalText" != EXCLUDED."CanonicalText"
      OR em."EngineVersion" != EXCLUDED."EngineVersion";

  DROP TABLE IF EXISTS temp_expression_map_declared;
END;
$$;
