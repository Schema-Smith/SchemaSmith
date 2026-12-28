-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- No parameter has a default: a call shaped for an older release must not match this signature (42725, see
-- PostgreSqlSignatureCompatibilityTests).
CREATE OR REPLACE PROCEDURE "SchemaSmith"."DomainTypeQuench"(
    p_ProductName VARCHAR(50),
    p_DomainTypes TEXT,
    p_WhatIf BOOLEAN,
    p_PreventDrop BOOLEAN)
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT;
  bad RECORD;
  declared_canonical TEXT;
  dom RECORD;
  v_rendered TEXT;
BEGIN
  -- Converges declared domain types.
  --
  -- WHY THIS EXISTS. A domain has STORAGE in the sense that matters: real columns are typed by it. That is
  -- the test for promoting a scripted object -- a scripted object re-runs unconditionally on every deploy,
  -- which is cheap for a procedure and is not cheap for something columns depend on.
  --
  -- AND THE SCRIPTED FORM HERE CANNOT BE MADE IDEMPOTENT. There is no CREATE OR REPLACE DOMAIN, so a
  -- scripted domain is a guarded CREATE DOMAIN, and once the domain exists that guard skips. Verified live:
  -- re-running a guarded create carrying CHECK (VALUE > 100) left the domain with its original
  -- CHECK (VALUE > 0), silently, reporting success. Same trap the enum promotion closed.
  --
  -- WHAT CONVERGES, AND WHAT IS REFUSED. Unlike an enum, almost everything here is alterable in place
  -- WITHOUT dropping the domain or touching a dependent column -- constraints, default, NOT NULL. The base
  -- type is the exception: there is no ALTER DOMAIN ... TYPE at all (a syntax error, verified), so changing
  -- it would mean dropping the domain and every column using it. That is refused by name.
  --
  -- Dropping a CHECK is safe in a way dropping an enum value is not: it removes a validation rule,
  -- destroys no data, and cascades to nothing. That asymmetry is the entire reason this type converges
  -- where the enum reports.
  DROP TABLE IF EXISTS temp_domain_types;
  CREATE TEMPORARY TABLE temp_domain_types AS
  WITH src(arr) AS (VALUES(p_DomainTypes::JSON))
  SELECT ROW_NUMBER() OVER () AS "_RowId",
         COALESCE(elem ->> 'Schema', 'public') AS "Schema",
         elem ->> 'Name' AS "Name",
         elem ->> 'DataType' AS "DataType",
         COALESCE((elem ->> 'NotNull')::BOOLEAN, false) AS "NotNull",
         elem ->> 'Default' AS "Default",
         NULLIF(TRIM(elem ->> 'Collation'), '') AS "Collation",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         elem -> 'CheckConstraints' AS "CheckConstraints",
         elem ->> 'Description' AS "Description"
    FROM src, JSON_ARRAY_ELEMENTS(arr) AS elem;

  -- Evaluate ShouldApplyExpression BEFORE the constraints are flattened below: drop domain types whose
  -- condition is false so a conditional variant is SKIPPED rather than silently always applied. Always
  -- executes, even under --WhatIf -- this filters the internal working set, it is not user-visible DDL.
  -- Scoped by "_RowId": deleting by name removed every variant of a name as soon as one of them did not apply.
  SELECT STRING_AGG('DELETE FROM temp_domain_types WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_domain_types
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- The declared constraints, flattened once so every pass below reads the same working set.
  DROP TABLE IF EXISTS temp_domain_checks;
  CREATE TEMPORARY TABLE temp_domain_checks AS
  SELECT t."Schema", t."Name",
         c ->> 'Name' AS "ConstraintName",
         c ->> 'Expression' AS "Expression",
         -- NULL when omitted: an existing constraint created NOT VALID is validated only when the package declares it.
         (c ->> 'Validated')::BOOLEAN AS "Validated"
    FROM temp_domain_types t,
         JSON_ARRAY_ELEMENTS(COALESCE(t."CheckConstraints", '[]'::JSON)) AS c;

  -- Create the ones that do not exist yet, with their constraints inline: a domain created with its checks
  -- in one statement never exists in a half-declared state, which a follow-up ALTER pass would allow.
  RAISE NOTICE 'Add Missing Domain Types';
  SELECT STRING_AGG('RAISE NOTICE ''  Create domain type %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'CREATE DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' AS ' || t."DataType" ||
                    "SchemaSmith"."CollateClause"(t."Collation") ||
                    CASE WHEN t."Default" IS NOT NULL THEN ' DEFAULT ' || t."Default" ELSE '' END ||
                    CASE WHEN t."NotNull" THEN ' NOT NULL' ELSE '' END ||
                    COALESCE((SELECT STRING_AGG(' CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") || ' CHECK (' || ck."Expression" || ')', '')
                                FROM temp_domain_checks ck
                               WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name"), '') || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain type'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
   WHERE NOT EXISTS (SELECT 1 FROM pg_type ty
                       JOIN pg_namespace n ON n.oid = ty.typnamespace
                      WHERE ty.typtype = 'd' AND ty.typname = t."Name" AND n.nspname = t."Schema");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- REFUSE a base-type change before anything else is altered. There is no ALTER DOMAIN ... TYPE, so the
  -- only way to deliver this is to drop the domain -- which drops every column that uses it. Refusing by
  -- name is the same posture placement takes: never do the destructive thing because a string changed in
  -- a file. Checked AFTER the create pass so a brand-new domain never trips it.
  --
  -- format_type() renders the modifier too (character varying(20)), which is exactly what extraction
  -- emits, so a round-tripped package compares equal rather than looking like a type change.
  --
  -- THE STRING COMPARISON BELOW IS A FAST PATH, NOT THE ANSWER. It settles the round-tripped case at no
  -- cost, and every disagreement it reports is then re-checked against the engine. On its own it was
  -- wrong: PostgreSQL canonicalises type ALIASES on storage, so a domain declared VARCHAR(256) is stored
  -- and reported as character varying(256) and could NEVER compare equal. The refusal fired on a domain
  -- the same run had just created moments earlier -- creating it, then refusing its own creation, and
  -- telling the user to "migrate it with a script" for an object that had not existed. INT, INT8, BOOL,
  -- DECIMAL and TIMESTAMPTZ were all undeployable; TEXT worked, which is what proved it was aliasing
  -- rather than case.
  FOR bad IN
    SELECT t."Schema", t."Name", t."DataType" AS declared,
           FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS deployed
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE "SchemaSmith"."DataTypeKey"(TRIM(t."DataType")) <> "SchemaSmith"."DataTypeKey"(FORMAT_TYPE(ty.typbasetype, ty.typtypmod))
  LOOP
    -- to_regtype FIRST, and it is doing two jobs. It reports whether this server knows the declared type
    -- at all -- returning NULL for a well-formed but unknown name, so an unrecognised type is refused by
    -- name instead of surfacing as a bogus base-type change. And it is the INJECTION GATE for the EXECUTE
    -- below: it parses its argument as a type name and RAISES on anything that is not one, so nothing
    -- malformed ever reaches format().
    IF to_regtype(bad.declared) IS NULL THEN
      RAISE EXCEPTION 'Domain type %.% declares base type "%", which this server does not recognise as a type. Check the spelling against the PostgreSQL type list.',
        bad."Schema", bad."Name", bad.declared;
    END IF;

    -- Canonicalise the DECLARED spelling by asking the engine, rather than carrying an alias table.
    -- PostgreSQL owns that mapping and it moves between versions, so a hand-maintained copy would be a
    -- fourth place for the same knowledge to drift.
    --
    -- A throwaway relation rather than to_regtype alone, because to_regtype resolves the base type and
    -- DISCARDS the modifier -- it renders varchar(256) as "character varying", which would compare equal
    -- to a domain deployed as character varying(512) and wave a real narrowing straight through. Nor is
    -- the modifier something to split off the string by hand: format_type renders timestamptz(3) as
    -- "timestamp(3) with time zone", with the modifier in the MIDDLE, so trailing-paren surgery reads it
    -- as having none. This is the same class of mistake the type-argument CASE has already been
    -- duplicated into three times.
    --
    -- The cost is one temp relation per DISAGREEING domain, which is zero on a steady-state deploy: the
    -- fast path above has already excluded every domain whose declaration matches what is deployed.
    DROP TABLE IF EXISTS _ss_domain_type_probe;
    EXECUTE FORMAT('CREATE TEMP TABLE _ss_domain_type_probe (c %s)', bad.declared);
    SELECT FORMAT_TYPE(a.atttypid, a.atttypmod) INTO declared_canonical
      FROM pg_attribute a
     WHERE a.attrelid = '_ss_domain_type_probe'::regclass AND a.attname = 'c';
    DROP TABLE _ss_domain_type_probe;

    -- Both sides are now the engine's own rendering, so this compares like with like. A genuine base-type
    -- change still lands here and is still refused -- resolving aliases must not weaken that.
    IF declared_canonical IS DISTINCT FROM bad.deployed THEN
      RAISE EXCEPTION 'Domain type %.% declares base type "%", but is currently deployed as "%". PostgreSQL has no ALTER DOMAIN ... TYPE -- changing it means dropping the domain and every column that uses it. Migrate it with a script, or correct the declared type to match.',
        bad."Schema", bad."Name", bad.declared, bad.deployed;
    END IF;
  END LOOP;

  -- A collation declared by its bare name, as earlier releases extracted it, names the one the domain already has.
  UPDATE temp_domain_types t
     SET "Collation" = x.deployed
    FROM pg_type ty
    JOIN pg_namespace n ON n.oid = ty.typnamespace
    JOIN pg_collation co ON co.oid = ty.typcollation
    JOIN pg_namespace cn ON cn.oid = co.collnamespace
   CROSS JOIN LATERAL (SELECT "SchemaSmith"."ColumnCollation"(cn.nspname, co.collname) AS deployed) x
   WHERE ty.typname = t."Name" AND ty.typtype = 'd' AND n.nspname = t."Schema"
     AND COALESCE(t."Collation", '') <> '' AND POSITION('"."' IN t."Collation") = 0
     AND co.collname = BTRIM(t."Collation", '"') AND x.deployed <> t."Collation";

  -- REFUSE a collation change for the same reason: there is no ALTER DOMAIN ... COLLATE. Only a declared
  -- collation is checked, so a package that leaves it out keeps deploying whatever the domain has.
  FOR bad IN
    SELECT t."Schema", t."Name", t."Collation" AS declared, x.deployed
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     CROSS JOIN LATERAL (SELECT CASE WHEN ty.typcollation IN (0, (SELECT bt.typcollation FROM pg_type bt WHERE bt.oid = ty.typbasetype)) THEN NULL
                                             ELSE (SELECT "SchemaSmith"."ColumnCollation"(cn.nspname, co.collname)
                                                     FROM pg_collation co JOIN pg_namespace cn ON cn.oid = co.collnamespace
                                                    WHERE co.oid = ty.typcollation) END AS deployed) x
     WHERE t."Collation" IS NOT NULL
       AND t."Collation" IS DISTINCT FROM x.deployed
  LOOP
    RAISE EXCEPTION 'Domain type %.% declares collation "%", but is deployed with "%". PostgreSQL cannot alter a domain''s collation -- changing it means dropping the domain and every column that uses it. Migrate it with a script, or correct the declared collation to match.',
      bad."Schema", bad."Name", bad.declared, COALESCE(bad.deployed, 'the base type''s');
  END LOOP;

  -- A domain default through the expression map, compare and verify both here: domains run before tables, whatever
  -- UpdateTables says. PostgreSQL stores 'N' on a varchar domain as 'N'::character varying, so a declared default that
  -- reads differently is left alone when the map vouches for the pair, or when the declared text set on a scratch
  -- domain (in pg_temp, always rolled back) is stored as exactly the live text. Anything else is set.
  DROP TABLE IF EXISTS temp_domain_default_vouched;
  CREATE TEMPORARY TABLE temp_domain_default_vouched ("Schema" TEXT, "Name" TEXT);
  FOR dom IN SELECT t."Schema", t."Name", t."Default", PG_GET_EXPR(ty.typdefaultbin, 0) AS "Live",
                    FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS "Base"
               FROM temp_domain_types t
               JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
               JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
              WHERE COALESCE(t."Default", '') <> '' AND ty.typdefaultbin IS NOT NULL
                AND t."Default" <> PG_GET_EXPR(ty.typdefaultbin, 0) LOOP
    IF "SchemaSmith"."ExpressionMapUnchanged"(dom."Schema", dom."Name", 'DOMAIN', dom."Name", 'default', dom."Default", dom."Live") THEN
      INSERT INTO temp_domain_default_vouched VALUES (dom."Schema", dom."Name");
      CONTINUE;
    END IF;
    v_rendered := NULL;
    BEGIN
      EXECUTE 'CREATE DOMAIN pg_temp.schemasmith_probe_domain AS ' || dom."Base" || ' DEFAULT ' || dom."Default";
      SELECT PG_GET_EXPR(typdefaultbin, 0) INTO v_rendered
        FROM pg_type WHERE typname = 'schemasmith_probe_domain' AND typnamespace = pg_my_temp_schema();
      RAISE EXCEPTION USING ERRCODE = 'SSPRB';
    EXCEPTION
      WHEN SQLSTATE 'SSPRB' THEN NULL;
      WHEN OTHERS THEN v_rendered := NULL;
    END;
    IF v_rendered COLLATE "C" = dom."Live" COLLATE "C" THEN
      INSERT INTO temp_domain_default_vouched VALUES (dom."Schema", dom."Name");
      RAISE NOTICE '  Verified the default of domain %.% on a scratch copy: the declared text renders to exactly what the database holds.', dom."Schema", dom."Name";
    END IF;
  END LOOP;

  -- NOT NULL and DEFAULT, each emitted only when it actually differs so an unchanged domain produces no
  -- statement at all. Both are in-place and touch no dependent column.
  RAISE NOTICE 'Fixup Modified Domain Types';
  SELECT STRING_AGG(stmt, CHR(10))
    INTO sql_script
    FROM (SELECT 'RAISE NOTICE ''  Altering domain type %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                 'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                 CASE WHEN t."NotNull" THEN 'SET NOT NULL' ELSE 'DROP NOT NULL' END || ';' || CHR(10) ||
                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                 'VALUES (pg_backend_pid(), ''domain type'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''modified'');' AS stmt
            FROM temp_domain_types t
            JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
            JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
           WHERE ty.typnotnull <> t."NotNull"
           UNION ALL
          -- A declared default replaces whatever is there; a cleared one drops it. Compared against
          -- pg_get_expr of the stored default, which is how the catalog renders it back.
          SELECT 'RAISE NOTICE ''  Altering domain type %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                 'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                 CASE WHEN t."Default" IS NOT NULL THEN 'SET DEFAULT ' || t."Default" ELSE 'DROP DEFAULT' END || ';' || CHR(10) ||
                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                 'VALUES (pg_backend_pid(), ''domain type'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''modified'');'
            FROM temp_domain_types t
            JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
            JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
           WHERE COALESCE(t."Default", '') <> COALESCE(PG_GET_EXPR(ty.typdefaultbin, 0), '')
             AND NOT EXISTS (SELECT 1 FROM temp_domain_default_vouched v WHERE v."Schema" = t."Schema" AND v."Name" = t."Name")) s;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Constraints, converged as a set.
  --
  -- contype = 'c' IS LOAD-BEARING, NOT TIDINESS. PostgreSQL 17 reports a domain's NOT NULL as a
  -- pg_constraint row of its own (contype = 'n', named <domain>_not_null); PostgreSQL 12 -- the supported
  -- floor -- does not. Without this filter a domain read on 17 would see a phantom "check constraint" the
  -- package never declared, drop it on every deploy, and a package extracted there would carry a
  -- constraint that cannot be created anywhere. NOT NULL is read from pg_type.typnotnull above instead,
  -- which both versions report identically.
  RAISE NOTICE 'Add Missing Domain Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add constraint % on domain type %.%'', ''' || REPLACE((ck."ConstraintName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ck."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ck."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(ck."Schema") || '.' || "SchemaSmith"."QuoteName"(ck."Name") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") ||
                    ' CHECK (' || ck."Expression" || ')' || CASE WHEN NOT COALESCE(ck."Validated", true) THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || REPLACE((ck."Schema" || '.' || ck."Name" || '.' || ck."ConstraintName")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_domain_checks ck
    JOIN pg_type ty ON ty.typname = ck."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = ck."Schema"
   WHERE NOT EXISTS (SELECT 1 FROM pg_constraint c
                      WHERE c.contypid = ty.oid AND c.contype = 'c' AND c.conname = ck."ConstraintName");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- A constraint added NOT VALID and now declared validated: VALIDATE CONSTRAINT checks the stored values, and fails
  -- when one violates it -- the engine reporting the truth. The other direction changes nothing: a validated
  -- constraint cannot be un-validated.
  RAISE NOTICE 'Validate Domain Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Validate constraint % on domain type %.%'', ''' || REPLACE((ck."ConstraintName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ck."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ck."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(ck."Schema") || '.' || "SchemaSmith"."QuoteName"(ck."Name") || ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || REPLACE((ck."Schema" || '.' || ck."Name" || '.' || ck."ConstraintName")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_domain_checks ck
    JOIN pg_type ty ON ty.typname = ck."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = ck."Schema"
    JOIN pg_constraint c ON c.contypid = ty.oid AND c.contype = 'c' AND c.conname = ck."ConstraintName"
   WHERE ck."Validated" AND NOT c.convalidated;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- A constraint whose NAME is unchanged but whose EXPRESSION was edited. Both passes around this one key
  -- on the name alone -- "Add Missing" skips a name that exists, "Drop Removed" skips a name that is still
  -- declared -- so an edited expression fell between them and was silently ignored at exit 0. That is the
  -- exact failure mode the declarative form exists to replace: a user who moved a guarded CREATE DOMAIN
  -- script into a package to escape the silent no-op got the silent no-op back, now with a success report
  -- and no script to blame. The reference promises CHECK, default and nullability all converge; the other
  -- two did.
  --
  -- THE COMPARISON CANNOT BE TEXTUAL, and that is the whole difficulty. pg_get_constraintdef returns the
  -- engine's rendering, not what was authored: VALUE LIKE '%@%.%' comes back as
  -- CHECK ((VALUE ~~ '%@%.%'::text)) -- operator rewritten, cast added, parens added. Comparing that
  -- against the authored text would never be equal, so every deploy would drop and recreate every
  -- constraint forever. That is a worse defect than the one being fixed, and it is the same false-change
  -- class already tracked separately for expression indexes and check constraints on tables.
  --
  -- So the DECLARED side is canonicalised by the engine too, and then like is compared with like. A domain
  -- in pg_temp, carrying this domain's declared constraints against its own base type, renders each one
  -- exactly as the real domain would -- verified identical before relying on it. pg_temp makes it
  -- session-local, so concurrent deploys to the same database cannot collide on the name.
  --
  -- The base type comes from the DEPLOYED domain rather than the declaration: a genuine base-type change
  -- has already been refused above, so at this point they agree, and rendering against what is actually
  -- deployed is what makes the comparison meaningful.
  --
  -- PostgreSQL has no ALTER DOMAIN ... ALTER CONSTRAINT for an expression, so converging means DROP then
  -- ADD. Safe for a check: it removes and restores a rule, touches no data, and no column depends on the
  -- constraint the way one depends on the domain itself.
  --
  -- THE PROBE IS FOUND BY CATALOG LOOKUP, NOT BY 'pg_temp._ss_domain_check_probe'::regtype. That cast is a
  -- constant, resolved when plpgsql PLANS the statement and cached with the plan for the life of the
  -- session -- so the second call on a session holds the OID of a probe the first call already dropped,
  -- matches nothing, and silently converges nothing. It is invisible in isolation and appears the moment
  -- connections are pooled and reused, which is every real deployment. pg_my_temp_schema() resolves at
  -- execution instead. Both DROPs go through EXECUTE for the same reason.
  RAISE NOTICE 'Fixup Modified Domain Constraints';
  sql_script := '';
  FOR dom IN
    SELECT t."Schema", t."Name", FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS basetype
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE EXISTS (SELECT 1 FROM temp_domain_checks ck
                    WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name")
  LOOP
    EXECUTE 'DROP DOMAIN IF EXISTS pg_temp._ss_domain_check_probe CASCADE';
    EXECUTE FORMAT('CREATE DOMAIN pg_temp._ss_domain_check_probe AS %s %s',
                   dom.basetype,
                   (SELECT STRING_AGG(FORMAT('CONSTRAINT %I CHECK (%s)', ck."ConstraintName", ck."Expression"), ' ')
                      FROM temp_domain_checks ck
                     WHERE ck."Schema" = dom."Schema" AND ck."Name" = dom."Name"));

    sql_script := sql_script || COALESCE((
      SELECT STRING_AGG(
               'RAISE NOTICE ''  Altering constraint % on domain type %.%'', ''' || REPLACE((probe.conname)::TEXT, '''', '''''') || ''', ''' || REPLACE((dom."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((dom."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
               'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(dom."Schema") || '.' || "SchemaSmith"."QuoteName"(dom."Name") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(probe.conname) || ';' || CHR(10) ||
               'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(dom."Schema") || '.' || "SchemaSmith"."QuoteName"(dom."Name") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(probe.conname) || ' ' || probe.def || ';' || CHR(10) ||
               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
               'VALUES (pg_backend_pid(), ''domain constraint'', ''' || REPLACE((dom."Schema" || '.' || dom."Name" || '.' || probe.conname)::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
        FROM (SELECT pc.conname, PG_GET_CONSTRAINTDEF(pc.oid) AS def
                FROM pg_constraint pc
                JOIN pg_type pt ON pt.oid = pc.contypid
                               AND pt.typname = '_ss_domain_check_probe'
                               AND pt.typnamespace = PG_MY_TEMP_SCHEMA()
               WHERE pc.contype = 'c') probe
        -- The live definition may carry NOT VALID (an attribute, converged above); the probe is always valid.
        JOIN (SELECT c.conname, REGEXP_REPLACE(PG_GET_CONSTRAINTDEF(c.oid), '\s+NOT VALID\s*$', '', 'i') AS def
                FROM pg_constraint c
                JOIN pg_type ty2 ON ty2.oid = c.contypid AND ty2.typname = dom."Name" AND ty2.typtype = 'd'
                JOIN pg_namespace n2 ON n2.oid = ty2.typnamespace AND n2.nspname = dom."Schema"
               WHERE c.contype = 'c') live
          ON live.conname = probe.conname
       WHERE live.def IS DISTINCT FROM probe.def), '');

    EXECUTE 'DROP DOMAIN IF EXISTS pg_temp._ss_domain_check_probe CASCADE';
  END LOOP;
  CALL "SchemaSmith"."ExecuteOrDebug"(NULLIF(sql_script, ''), p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(NULLIF(sql_script, '')); END IF;

  -- A constraint the package no longer declares is DROPPED, which is the one place this type differs from
  -- the enum -- and safely so: it removes a rule, not data, and nothing depends on it.
  -- Under PreventDrop it is kept, and listed for the deployment summary.
  RAISE NOTICE 'Drop Domain Constraints Removed From Product';
  IF p_PreventDrop THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
    SELECT pg_backend_pid(), 'domain constraint', t."Schema" || '.' || t."Name" || '.' || c.conname, 'dropSuppressed'
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
      JOIN pg_constraint c ON c.contypid = ty.oid AND c.contype = 'c'
     WHERE NOT EXISTS (SELECT 1 FROM temp_domain_checks ck
                        WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name" AND ck."ConstraintName" = c.conname);
  END IF;
  SELECT STRING_AGG('RAISE NOTICE ''  Drop constraint % from domain type %.%'', ''' || REPLACE((c.conname)::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(c.conname) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || REPLACE((t."Schema" || '.' || t."Name" || '.' || c.conname)::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
    JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
    JOIN pg_constraint c ON c.contypid = ty.oid AND c.contype = 'c'
   WHERE NOT p_PreventDrop
     AND NOT EXISTS (SELECT 1 FROM temp_domain_checks ck
                      WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name" AND ck."ConstraintName" = c.conname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Domain Type Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  % the description of domain type %'', ''' || REPLACE((CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'COMMENT ON DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain type'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
    JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(ty.oid, 'pg_type'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Record each declared default against what the domain now stores, as ExpressionMapRecord does for tables. Not in
  -- a preview: it changed nothing, so there is nothing new to vouch for.
  IF NOT p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ExpressionMap" AS em
      ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
       "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
    SELECT t."Schema", t."Name", 'DOMAIN', t."Name", 'default', t."Default", PG_GET_EXPR(ty.typdefaultbin, 0),
           'PostgreSQL', current_setting('server_version'), NULL, now()
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE COALESCE(t."Default", '') <> '' AND ty.typdefaultbin IS NOT NULL
    ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
    DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText", "CanonicalText" = EXCLUDED."CanonicalText",
                  "EngineVersion" = EXCLUDED."EngineVersion", "UpdatedUtc" = now()
      WHERE em."AuthoredText" IS DISTINCT FROM EXCLUDED."AuthoredText" OR em."CanonicalText" IS DISTINCT FROM EXCLUDED."CanonicalText"
         OR em."EngineVersion" IS DISTINCT FROM EXCLUDED."EngineVersion";
  END IF;
END $$;
