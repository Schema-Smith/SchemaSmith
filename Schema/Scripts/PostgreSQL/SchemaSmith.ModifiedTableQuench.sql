-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- INDEX REMOVAL LIVES HERE on PostgreSQL (p_DropIndexesRemovedFromProduct, ANDed with the table's own
-- value). Placement differs by engine: SQL Server also removes here; MySQL/MariaDB remove in
-- MissingIndexesAndConstraintsQuench instead. Do not infer capability from a missing parameter.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ModifiedTableQuench"
  -- H3: allow, warn or fail (see DestructiveChangeGate). Required, and first because a parameter without a default must
  -- come before those with one: an older release's kindle leaves its own version beside this one, and a call shaped for
  -- that version must not match this one too, or it fails as "not unique".
  (p_DestructiveChangePolicy TEXT,
   p_WhatIf BOOLEAN = FALSE,
   p_DropUnknownIndexes BOOLEAN = FALSE,
   p_DropTablesRemovedFromProduct BOOLEAN = TRUE,
   p_DropColumnsRemovedFromProduct BOOLEAN = TRUE,
   p_DropForeignKeysRemovedFromProduct BOOLEAN = TRUE,
   p_DropCheckConstraintsRemovedFromProduct BOOLEAN = TRUE,
   p_DropExcludeConstraintsRemovedFromProduct BOOLEAN = TRUE,
   p_DropStatisticsRemovedFromProduct BOOLEAN = TRUE,
   p_DropIndexesRemovedFromProduct BOOLEAN = TRUE,
   p_CaptureWouldDrop BOOLEAN = FALSE,
   -- The RESOLVED upper-tier RebuildPolicy (environment -> product -> template), already collapsed to a
   -- single whole policy by ProductQuench.ResolveCascadedPolicy. It applies to a table ONLY when that
   -- table declared no policy of its own; a table that declared one takes ITS policy entire (see the
   -- decision point below). Defaults are the NEVER default of the domain object, so a caller that passes
   -- nothing -- every pre-existing caller, and every package with no RebuildPolicy anywhere -- can never
   -- elect a rebuild.
   p_RebuildPolicyMode TEXT = 'NEVER',
   p_RebuildPolicyThreshold INT = NULL,
   p_RebuildPolicyOnOrderMismatch BOOLEAN = FALSE,
   -- OnlineApply (OFF, PREFER, REQUIRE), a table's own value over it: an index dropped because the package no longer
   -- declares it goes CONCURRENTLY after this procedure (DeferOnlineWork), and REQUIRE refuses a build that cannot.
   p_OnlineApply TEXT = 'OFF',
   -- The changes named as intended under the policy (see DestructiveChangeGate).
   p_AcceptDestructive TEXT = NULL,
   -- The tables the product's other templates declare in this database, a JSON array of { "s": schema, "n": table } (#753).
   p_TablesDeclaredElsewhere TEXT = '[]')
  LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  protect_notice TEXT;
  partitioned_tables TEXT;
  attached_changed TEXT;
  kept_undeclared TEXT;
  rebuild_target RECORD;
  fk_check RECORD;
  made_generated RECORD;
  fk_rows BIGINT;
  fk_refused INT = 0;
BEGIN
  -- What the keys step replaces, for the passes below; a deploy also records it in SchemaSmith.PendingIndexSwaps.
  DROP TABLE IF EXISTS temp_pending_index_swaps;
  CREATE TEMPORARY TABLE temp_pending_index_swaps ("Schema" TEXT NOT NULL, "TableName" TEXT NOT NULL, "IndexName" TEXT NOT NULL);
    -- A table another template of the product declares here is still in the product (#753). Every pass below that drops,
    -- reports or audits a table for leaving the product reads temp_product_ownership, so it is left out here.
    DELETE FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND EXISTS (SELECT 1 FROM json_array_elements(COALESCE(NULLIF(p_TablesDeclaredElsewhere, ''), '[]')::json) e
                     WHERE e->>'s' = tp."Schema" AND e->>'n' = tp."TableName");

    -- OldName rename parity: a table renamed via OldName still has its PRE-rename name in
    -- temp_product_ownership (owned on the prior deploy). It is NOT removed from the product - the
    -- physical table now lives under the new name (MissingTableAndColumnQuench already did the
    -- ALTER ... RENAME) - so drop the stale old-name row from the ownership working set before ANY
    -- removed-table pass below. Otherwise the drop pass routes the already-renamed old name through
    -- CustomTableDrop (recyclebin targets) or DROP TABLE and errors / emits false drop audits.
    -- The persistent ProductOwnership row is reconciled old->new later by FixupTableOwnership
    -- (its catalog-existence prune drops the old name; the new name is inserted).
    DELETE FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND EXISTS (SELECT 1
                      FROM temp_tables t2
                      WHERE t2."Schema" = tp."Schema"
                        AND NULLIF(t2."OldName", '') = tp."TableName")
        -- Declared again, the name is a table of the product's own, with its own rows.
        AND NOT EXISTS (SELECT 1 FROM temp_tables t3 WHERE t3."Schema" = tp."Schema" AND t3."Name" = tp."TableName");

    -- OldName constraint-rename parity: index/constraint ownership rows (IndexName NOT NULL) still
    -- carry the PRE-rename table name after MissingTableAndColumnQuench renamed the table. Unlike SQL
    -- Server (object_id-keyed extended properties that survive a rename), these rows are table-name
    -- scoped, so the removed-from-product index/constraint drop pass below -- keyed on the NEW table
    -- name -- never matches a carried-over old-named PK/unique/index and never drops it. When the
    -- package also renames the constraint (new PK name on the renamed table) the add pass then issues
    -- a second ADD PRIMARY KEY -> 42P16. Migrate the index/constraint ownership rows old->new so the
    -- drop pass recognises the old-named object as removed and drops it before the add pass. Must be
    -- UPDATE not DELETE: SchemaSmith only drops indexes it owns, so the row must survive pointing at
    -- the renamed table. FKs are unaffected (their drop pass is structural/by-absence, not ownership).
    UPDATE temp_product_ownership tp
       SET "TableName" = t2."Name"
      FROM temp_tables t2
     WHERE tp."IndexName" IS NOT NULL
       AND t2."Schema" = tp."Schema"
       AND NULLIF(t2."OldName", '') = tp."TableName"
       AND NOT EXISTS (SELECT 1 FROM temp_tables t3 WHERE t3."Schema" = tp."Schema" AND t3."Name" = tp."TableName");

    -- #613: ValidateTableOwnership pruned the rows whose name is no longer a table, but before the Before slot ran. A
    -- Before script that turns an owned table into a same-named view (a table split) leaves a row that would drop the
    -- view as a table, so the same test is applied again here, where drop-by-absence reads the set.
    DELETE FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                         WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p'))
        AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");

    -- No-drop protection tier (#270): when protected mode is active the caller forces
    -- p_DropTablesRemovedFromProduct to FALSE so the table-drop pass below is skipped. Record the
    -- tables that WOULD have been dropped by absence (owned, absent from the package, not sticky
    -- PreventDrop) to the ChangeAudit seam as 'dropSuppressed' so the run can surface a manifest. Same
    -- by-absence predicate as the drop pass; audit rows only, so this runs regardless of p_WhatIf.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture tables suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'table', tp."Schema" || '.' || tp."TableName", 'dropSuppressed'
          FROM temp_product_ownership tp
          WHERE tp."IndexName" IS NULL
            AND NOT COALESCE(tp."PreventDrop", FALSE)
            AND NOT EXISTS (SELECT 1
                              FROM temp_tables t
                              WHERE tp."Schema" = t."Schema"
                                AND tp."TableName" = t."Name")
            AND NOT EXISTS (SELECT 1
                              FROM pg_matviews mv
                              WHERE mv.schemaname = tp."Schema"
                                AND mv.matviewname = tp."TableName");
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'policy', tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name", 'dropSuppressed' FROM temp_policies tp WHERE tp."Kept";
    END IF;
    -- The policies on declared tables that the package does not declare, for DestructiveChangeGate. They are dropped later, by
    -- MissingIndexesAndConstraintsQuench, or here with a table that is rebuilt: so they are read before any rebuild.
    DROP TABLE IF EXISTS temp_undeclared_policies;
    CREATE TEMP TABLE temp_undeclared_policies AS
      SELECT pol.schemaname || '.' || pol.tablename AS "TableName", pol.schemaname || '.' || pol.tablename || '.' || pol.policyname AS "ObjectName"
        FROM pg_policies pol
        JOIN temp_tables tt ON tt."Schema" = pol.schemaname AND tt."Name" = pol.tablename
        WHERE NOT EXISTS (SELECT 1 FROM temp_policies tp
                           WHERE tp."TableSchema" = pol.schemaname AND tp."TableName" = pol.tablename AND tp."Name" = pol.policyname);

    -- The rows each table removed from the product holds, for DestructiveChangeGate, which runs after the drops below.
    DROP TABLE IF EXISTS temp_table_drop_rows;
    CREATE TEMP TABLE temp_table_drop_rows ("TableName" TEXT, "EstimatedRows" BIGINT);
    IF p_DropTablesRemovedFromProduct THEN
      INSERT INTO temp_table_drop_rows ("TableName", "EstimatedRows")
        SELECT tp."Schema" || '.' || tp."TableName", "SchemaSmith"."EstimatedTableRows"(tp."Schema", tp."TableName")
          FROM temp_product_ownership tp
          WHERE tp."IndexName" IS NULL
            AND NOT COALESCE(tp."PreventDrop", FALSE)
            AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name");
    END IF;
    IF p_DropTablesRemovedFromProduct THEN
      -- Data-loss guard: a partitioned table spreads data across multiple physical partitions
      -- that DROP TABLE destroys outright. Whether the package declared the partitioning or a DBA
      -- added it once the table had grown, a product-owned table removed from the package can
      -- look like an ordinary drop-by-absence candidate (a partition the package declares is owned
      -- through its parent and never is one). Fail closed before any DDL below, in both live and WhatIf mode, mirroring the
      -- version-gated 'fail' branches elsewhere in this proc. relispartition also catches a table
      -- ATTACHed as a child partition of another parent -- the realistic "converted in place" path,
      -- since PostgreSQL cannot ALTER an existing plain table into a partitioned parent; relkind =
      -- 'p' catches the table itself being a partitioned parent.
      SELECT STRING_AGG(tp."Schema" || '.' || tp."TableName", ', ')
        INTO partitioned_tables
        FROM temp_product_ownership tp
        JOIN pg_class c     ON c.relname = tp."TableName"
        JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = tp."Schema"
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)
          AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName")
          AND (c.relkind = 'p' OR c.relispartition);
      IF partitioned_tables IS NOT NULL THEN
        RAISE EXCEPTION 'Partitioned table(s) removed from the product but not dropped (data-loss guard): %. SchemaSmith cannot verify that data spread across partitions can be safely destroyed by DROP TABLE. Drop the table manually after confirming the data is no longer needed, or mark it PreventDrop to keep it in the product permanently.',
          partitioned_tables;
      END IF;

      RAISE NOTICE 'Drop inbound foreign keys referencing tables removed from the product';
      -- Drop any foreign key that REFERENCES a table about to be removed (from any table), so the
      -- table drop below does not fail on a still-present inbound dependency. Same removed-table
      -- predicate as the drop pass; catalog-driven so it is not limited to product-declared parents.
      SELECT STRING_AGG('RAISE NOTICE ''  Foreign Key % references a table no longer in product'', ''' || REPLACE((pn.nspname || '.' || pc.relname || '.' || con.conname)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(pn.nspname) || '.' || "SchemaSmith"."QuoteName"(pc.relname) || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(con.conname) || ';' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE(pn.nspname || '.' || pc.relname || '.' || con.conname, '''', '''''') || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_product_ownership tp
        JOIN pg_class fc       ON fc.relname = tp."TableName"
        JOIN pg_namespace fn   ON fn.oid = fc.relnamespace AND fn.nspname = tp."Schema"
        JOIN pg_constraint con ON con.contype = 'f' AND con.confrelid = fc.oid AND con.conparentid = 0
        JOIN pg_class pc       ON pc.oid = con.conrelid
        JOIN pg_namespace pn   ON pn.oid = pc.relnamespace
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)  -- a protected table survives, so keep its inbound FKs (#270)
          AND NOT EXISTS (SELECT 1
                            FROM temp_tables t
                            WHERE tp."Schema" = t."Schema"
                              AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1
                            FROM pg_matviews mv
                            WHERE mv.schemaname = tp."Schema"
                              AND mv.matviewname = tp."TableName");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

      -- #363: WhatIf twin of the embedded inbound-FK 'dropped' audit above; same source/predicate.
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'foreignKey', pn.nspname || '.' || pc.relname || '.' || con.conname, 'wouldDrop'
            FROM temp_product_ownership tp
            JOIN pg_class fc       ON fc.relname = tp."TableName"
            JOIN pg_namespace fn   ON fn.oid = fc.relnamespace AND fn.nspname = tp."Schema"
            JOIN pg_constraint con ON con.contype = 'f' AND con.confrelid = fc.oid AND con.conparentid = 0
            JOIN pg_class pc       ON pc.oid = con.conrelid
            JOIN pg_namespace pn   ON pn.oid = pc.relnamespace
            WHERE tp."IndexName" IS NULL
              AND NOT COALESCE(tp."PreventDrop", FALSE)
              AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
              AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");
      END IF;

      RAISE NOTICE 'Drop tables removed from the product';
      -- temp_product_ownership is template-and-schema-scoped (see ValidateTableOwnership),
      -- so this pass only considers tables owned by the current (template, schema)
      -- iteration. No additional restriction needed here; the predicate already excludes
      -- other templates' tables AND other tenants' tables of the same template.
      -- A plain drop says so, and a hooked one names the hook that has the table, as on SQL Server and MySQL.
      SELECT STRING_AGG(CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_namespace n ON p.pronamespace = n.oid WHERE p.proname = 'CustomTableDrop' AND n.nspname = 'SchemaSmith' )
                             THEN 'RAISE NOTICE ''  Handing table %.% to SchemaSmith.CustomTableDrop (no longer in product)'', ''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                  'CALL "SchemaSmith"."CustomTableDrop"(''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''');'
                             ELSE 'RAISE NOTICE ''  Dropping table %.% (no longer in product)'', ''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                  'DROP TABLE IF EXISTS ' || "SchemaSmith"."QuoteName"(tp."Schema") || '.' || "SchemaSmith"."QuoteName"(tp."TableName") || ';'
                             END || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || REPLACE((tp."Schema" || '.' || tp."TableName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_product_ownership tp
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)
          AND NOT EXISTS (SELECT 1
                            FROM temp_tables t
                            WHERE tp."Schema" = t."Schema"
                              AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1
                            FROM pg_matviews mv
                            WHERE mv.schemaname = tp."Schema"
                              AND mv.matviewname = tp."TableName");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

      -- #363: WhatIf twin of the embedded table 'dropped' audit above; same source/predicate.
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'table', tp."Schema" || '.' || tp."TableName", 'wouldDrop'
            FROM temp_product_ownership tp
            WHERE tp."IndexName" IS NULL
              AND NOT COALESCE(tp."PreventDrop", FALSE)
              AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
              AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");
      END IF;
    END IF;

    -- Report protected-but-absent tables as skipped regardless of the global drop toggle (#270).
    RAISE NOTICE 'Report tables removed from product but protected by PreventDrop';
    SELECT STRING_AGG('RAISE NOTICE ''  Table %.% removed from product but PreventDrop is set - skipping drop (protected)'', ''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''';', CHR(10))
      INTO protect_notice
      FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND COALESCE(tp."PreventDrop", FALSE)
        AND NOT EXISTS (SELECT 1 FROM temp_tables t
                          WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name");
    CALL "SchemaSmith"."ExecuteOrDebug"(protect_notice, p_WhatIf);

    -- A serial column's default names its sequence as the catalog renders it (search_path-aware), which the parse
    -- could only guess for a table this run created after it ran; read it again now that the column owns one.
    UPDATE temp_columns c
       SET "Default" = 'nextval(''' || REPLACE("SchemaSmith"."ColumnSequence"(c."TableSchema", c."TableName", c."Name", 'a')::TEXT, '''', '''''') || '''::regclass)'
     WHERE c."IsSerial"
       AND "SchemaSmith"."ColumnSequence"(c."TableSchema", c."TableName", c."Name", 'a') IS NOT NULL;

    RAISE NOTICE 'Collect Existing Column Definitions';
    DROP TABLE IF EXISTS temp_existing_columns;
    CREATE TEMPORARY TABLE temp_existing_columns AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             c.column_name AS "ColumnName",
             -- The same function renders the type extraction writes, so the two cannot disagree. In the database's
             -- collation: built from catalog names the rendering carries theirs ("C"), and UPPER under "C" leaves a
             -- non-ASCII letter as it is, so a type named with one never compared equal and was re-altered every deploy.
             "SchemaSmith"."ColumnDataType"(c.data_type, c.udt_schema, c.udt_name, c.domain_schema, c.domain_name, c.character_maximum_length, c.numeric_precision, c.numeric_scale, c.datetime_precision, a.atttypid, a.atttypmod) COLLATE "default" AS "DataType",
             CAST(CASE WHEN c.is_nullable = 'YES' THEN TRUE ELSE FALSE END AS BOOLEAN) AS "Nullable",
             c.column_default AS "Default",
             "SchemaSmith"."ColumnCollation"(c.collation_schema, c.collation_name) AS "Collation",
             CASE WHEN a.attidentity = 'd'
                  THEN 'GENERATED BY DEFAULT AS IDENTITY'
                  WHEN a.attidentity = 'a'
                  -- Identity KIND only. SchemaSmith does not manage the identity sequence's
                  -- START/INCREMENT declaratively (the package format can't express them), so
                  -- capturing them here only produced spurious "modified" diffs - an identity
                  -- column then built an empty ALTER clause that stranded a sibling clause's
                  -- trailing comma, failing the Alter phase with 42601 on PG < 17.
                  THEN 'GENERATED ALWAYS AS IDENTITY'
                  ELSE c.is_generated END AS "Generated",
             c.generation_expression AS "GenerationExpression",
             CASE WHEN a.attgenerated = '' OR a.attgenerated = 's' THEN FALSE ELSE TRUE END AS "Virtual",
             CASE a.attstorage
                  WHEN 'p' THEN 'PLAIN'
                  WHEN 'm' THEN 'MAIN'
                  WHEN 'e' THEN 'EXTERNAL'
                  WHEN 'x' THEN 'EXTENDED'
                  ELSE 'DEFAULT' END AS "Storage",
             "SchemaSmith"."ColumnCompression"(a.attrelid, a.attnum) AS "Compression",
             '' AS "OldName"
        FROM temp_tables t
        JOIN information_schema.columns c ON c.table_schema = t."Schema"
                                         AND c.table_name = t."Name"
        JOIN pg_attribute a ON a.attrelid = ("SchemaSmith"."QuoteName"(c.table_schema) ||  '.' || "SchemaSmith"."QuoteName"(c.table_name))::regclass
                           AND a.attname = c.column_name
                           AND NOT a.attisdropped
        WHERE t."Schema" = c.table_schema
          AND t."Name" = c.table_name;

    -- Below PostgreSQL 18 there is no VIRTUAL column to put in an ordinary one's place, and dropping it would lose its
    -- values (#937). It takes its live definition here, so nothing below sees a change, and is reported as not deployed.
    IF "SchemaSmith"."ServerVersionNum"() < 18 THEN
      DROP TABLE IF EXISTS temp_columns_kept_ordinary;
      CREATE TEMPORARY TABLE temp_columns_kept_ordinary AS
        SELECT ec.*
          FROM temp_columns c
          JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
         WHERE c."Virtual" AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
           AND COALESCE(ec."GenerationExpression", '') = '';
      IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' AND EXISTS (SELECT 1 FROM temp_columns_kept_ordinary) THEN
        RAISE EXCEPTION 'VIRTUAL generated columns require PostgreSQL 18 (detected major %); column(s): %',
          "SchemaSmith"."ServerVersionNum"(),
          (SELECT STRING_AGG(k."TableSchema" || '.' || k."TableName" || '.' || k."ColumnName", ', ') FROM temp_columns_kept_ordinary k);
      END IF;
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'VIRTUAL generated column (PG18)', k."TableSchema" || '.' || k."TableName" || '.' || k."ColumnName", 'downgraded'
          FROM temp_columns_kept_ordinary k;
      UPDATE temp_columns c
         SET "DataType" = k."DataType", "Nullable" = k."Nullable", "Default" = COALESCE(k."Default", ''), "Collation" = COALESCE(k."Collation", ''),
             "Generated" = k."Generated", "GenerationExpression" = '', "Virtual" = FALSE, "Storage" = '', "Compression" = ''
        FROM temp_columns_kept_ordinary k
       WHERE c."TableSchema" = k."TableSchema" AND c."TableName" = k."TableName" AND c."Name" = k."ColumnName";
      DROP TABLE temp_columns_kept_ordinary;
    END IF;

    -- Storage DEFAULT is the column type's own strategy, which the catalog reads back by name: compared as written it
    -- never matched, and SET STORAGE DEFAULT is 16+. The declared type's strategy, or the live column's type's.
    UPDATE temp_columns tc
       SET "Storage" = CASE ty.typstorage WHEN 'p' THEN 'PLAIN' WHEN 'm' THEN 'MAIN' WHEN 'e' THEN 'EXTERNAL' ELSE 'EXTENDED' END
      FROM pg_type ty
     WHERE UPPER(COALESCE(tc."Storage", '') COLLATE "C") = 'DEFAULT'
       AND ty.oid = COALESCE(to_regtype(tc."DataType"),
                             (SELECT a.atttypid FROM pg_attribute a
                               WHERE a.attrelid = to_regclass(QUOTE_IDENT(tc."TableSchema") || '.' || QUOTE_IDENT(tc."TableName"))
                                 AND a.attname = tc."Name" AND NOT a.attisdropped));

    -- A package from an earlier release can spell a column's type or collation the way extraction used to: an
    -- extension type without its modifier (public.geometry), an array of a public type unqualified (e[]), a collation
    -- by its bare name. Each names what the live column already has, so it takes the live spelling instead of reading
    -- as a change that would strip the modifier. Built-in types are left alone: varchar over a live varchar(20) is a
    -- real change.
    UPDATE temp_columns tc
       SET "DataType" = ec."DataType"
      FROM temp_existing_columns ec
      JOIN pg_attribute a ON a.attrelid = TO_REGCLASS(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
                         AND a.attname = ec."ColumnName" AND NOT a.attisdropped
      JOIN pg_type lt ON lt.oid = a.atttypid
     WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."Name" = ec."ColumnName"
       AND tc."DataType" IS DISTINCT FROM ec."DataType"
       AND lt.typnamespace <> 'pg_catalog'::REGNAMESPACE
       AND TO_REGTYPE(tc."DataType") = a.atttypid
       -- With no modifier it names what the column has (the legacy spelling); with one, only when it is the same
       -- modifier as the engine renders it -- geometry(Point,3857) over a 4326 column is a real change.
       AND (POSITION('(' IN tc."DataType") = 0
            OR "SchemaSmith"."DeclaredTypeCanonical"(tc."DataType") = FORMAT_TYPE(a.atttypid, a.atttypmod));

    UPDATE temp_columns tc
       SET "Collation" = ec."Collation"
      FROM temp_existing_columns ec
     WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."Name" = ec."ColumnName"
       AND COALESCE(tc."Collation", '') <> '' AND tc."Collation" IS DISTINCT FROM ec."Collation"
       AND POSITION('"."' IN tc."Collation") = 0
       AND ec."Collation" LIKE '%.' || "SchemaSmith"."QuoteName"(BTRIM(tc."Collation", '"'));

    ------------------------------------------------------------------------------------------------
    -- THE REBUILD DECISION POINT.
    --
    -- WHY HERE. temp_existing_columns -- the only live-column snapshot this procedure takes, and the
    -- thing every column pass below compares against -- was just built one statement above, so column
    -- detection is complete. And nothing has yet touched a table that is STILL DECLARED: the three
    -- ExecuteOrDebug calls above this line drop tables that left the product entirely (and their
    -- inbound keys). The first one that dismantles a dependent object OF a declared table is the
    -- foreign-key drop further down, and a rebuild drops all of those wholesale anyway; a rebuild
    -- inheriting a half-dismantled table would have RebuildTable's pre-rebuild refusals reasoning
    -- about a live state that no longer matches the declared file. Renames land earlier still, in
    -- MissingTableAndColumnQuench, which matters: RebuildTable refuses outright while a table or
    -- column rename is pending, because the copy matches columns by their CURRENT name.
    --
    -- Placing the decision even earlier than the remaining "Collect Existing ..." snapshots is
    -- deliberate on this engine: those snapshots are taken from the live catalog, so taking them AFTER
    -- the rebuild means the drop passes see the post-rebuild reality (indexes, constraints and keys
    -- already gone with the old table) instead of emitting drops for objects that no longer exist.
    --
    -- OPT-IN BY CONSTRUCTION. The election below is built by a WHERE that only an explicit
    -- ALWAYS/THRESHOLD, or an explicit OnOrderMismatch, can satisfy. A package with no RebuildPolicy
    -- anywhere resolves to the domain object's NEVER default with OnOrderMismatch false at every level,
    -- matches nothing, and the loop body never runs: no rebuild,
    -- no statement, nothing added to the run. A rebuild moves user data, so a table that did not ask
    -- for one must never get one, and that has to be structurally true rather than true because the
    -- conditions happen not to match.
    --
    -- WHOLE-OBJECT RESOLUTION. "RebuildPolicySpecified" picks WHICH policy applies -- the table's own,
    -- or the resolved upper-tier one passed in -- and then every field comes from that ONE policy.
    -- Never a per-field COALESCE: a table declaring only { "Mode": "ALWAYS" } must not inherit a
    -- product's Threshold. Mirrors ProductQuench.ResolveCascadedPolicy.
    ------------------------------------------------------------------------------------------------

    ------------------------------------------------------------------------------------------------
    -- COLUMN-ORDER DRIFT, the input to the OnOrderMismatch trigger.
    --
    -- PostgreSQL cannot reorder existing columns in place (MySQL and MariaDB can, under OnlineApply), so a
    -- rebuild is the only mechanism that can converge a table whose columns are in the wrong order.
    -- This pass names the tables where that is true.
    --
    -- DECLARED ORDER IS "_RowId", because that is what RebuildTable orders the shadow's CREATE by.
    -- Detection and repair MUST read the declared order off the same column: if this pass elected on
    -- one definition of "declared order" and the rebuild produced another, the table would be
    -- re-elected on every subsequent deploy and rebuilt forever -- which on this feature means copying
    -- every row of the table, every deploy.
    --
    -- THE COMPARISON IS RELATIVE, NEVER ABSOLUTE. temp_declared_column_order pairs each column's
    -- declared position with its live ordinal_position, and the mismatch test below looks only for an
    -- INVERSION -- two columns whose declared order disagrees with their live order. Comparing the two
    -- positions for EQUALITY instead would be wrong: PostgreSQL derives ordinal_position from attnum,
    -- which keeps the gap left by every column ever dropped, so a table that is correctly ordered but
    -- has ever lost a column would show declared 2 against live 3 and be rebuilt on every deploy --
    -- the infinite-rebuild trap. An inversion test never reads a position's value, only two positions'
    -- order, so a uniform shift by any number of gaps is invisible to it.
    --
    -- THE COMPARED SET IS THE INTERSECTION, which the join produces by construction.
    --   * Declared AND live -- compared. This is the real question.
    --   * Live but NOT declared -- excluded, having no declared position to compare. These are the
    --     columns this run drops by absence (a table RETAINING one cannot reach the election at all:
    --     the suppressed-drop guard in the election's WHERE excludes it), so they will not exist after
    --     the run and must not drag a correctly-ordered table into a rebuild. Including them would
    --     re-elect any table with a retained column forever -- the same loop from the other direction.
    --   * Declared but NOT live -- cannot occur here: MissingTableAndColumnQuench added it earlier in
    --     the same run, so by this line it is live and the join finds it. It needs no special case.
    --     Note this makes a NEW column in a mid-file position a genuine mismatch, correctly: the ADD
    --     appended it to the end, and only a rebuild can move it.
    ------------------------------------------------------------------------------------------------
    -- #242. A generated column's expression is compared in a dozen places downstream (rebuild election, alter
    -- detection, SET EXPRESSION emit, drop/re-add). Patching each one is how a fix looks done and still emits
    -- DDL -- so this neutralises the difference ONCE, at the source: where the mapping says the declared
    -- expression is what produced the live one, the live snapshot adopts the authored text and every later
    -- comparison compares equal. Only the SNAPSHOT is touched; the authored value the ALTER/CREATE paths emit
    -- is untouched, and the recorder reads the catalog directly, so the mapping still stores the real pair.
    UPDATE temp_existing_columns ec
       SET "GenerationExpression" = c."GenerationExpression"
      FROM temp_columns c
     WHERE c."TableSchema" = ec."TableSchema"
       AND c."TableName" = ec."TableName"
       AND c."Name" = ec."ColumnName"
       AND COALESCE(c."GenerationExpression", '') != ''
       AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'COLUMN', c."Name",
             'generated', c."GenerationExpression", COALESCE(ec."GenerationExpression", ''));

    -- Column defaults, the same way: compared raw from here on, so PostgreSQL's own rendering ('N'::character varying,
    -- upper('n'::text)) reads as the declared text only where the map says the declared text produced it -- or where
    -- this run created the column with it. A serial column's default is built from the catalog, never authored, and an
    -- identity or generated column has none to compare.
    UPDATE temp_existing_columns ec
       SET "Default" = c."Default"
      FROM temp_columns c
     WHERE c."TableSchema" = ec."TableSchema"
       AND c."TableName" = ec."TableName"
       AND c."Name" = ec."ColumnName"
       AND COALESCE(c."Default", '') != ''
       AND COALESCE(ec."Default", '') != ''
       AND c."Default" != ec."Default"
       AND NOT c."IsSerial"
       AND COALESCE(c."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%'
       AND COALESCE(c."GenerationExpression", '') = ''
       AND ((to_regclass('pg_temp.temp_created_columns') IS NOT NULL
             AND EXISTS (SELECT 1 FROM pg_temp.temp_created_columns cc
                          WHERE cc."TableSchema" = c."TableSchema" AND cc."TableName" = c."TableName" AND cc."Name" = c."Name"))
            OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'COLUMN', c."Name",
                 'default', c."Default", ec."Default"));
    -- Used once: a later call in this session that did not create these columns must not read them as created.
    IF to_regclass('pg_temp.temp_created_columns') IS NOT NULL THEN
      TRUNCATE pg_temp.temp_created_columns;
    END IF;

    RAISE NOTICE 'Detect declared-vs-deployed column order drift';
    DROP TABLE IF EXISTS temp_declared_column_order;
    CREATE TEMPORARY TABLE temp_declared_column_order AS
      SELECT c."TableSchema", c."TableName", c."_RowId" AS "DeclaredPos", ic.ordinal_position AS "LivePos"
        FROM temp_columns c
        JOIN information_schema.columns ic ON ic.table_schema = c."TableSchema"
                                          AND ic.table_name = c."TableName"
                                          AND ic.column_name = c."Name";

    DROP TABLE IF EXISTS temp_rebuild_order_mismatch;
    CREATE TEMPORARY TABLE temp_rebuild_order_mismatch AS
      SELECT DISTINCT a."TableSchema", a."TableName"
        FROM temp_declared_column_order a
        JOIN temp_declared_column_order b ON b."TableSchema" = a."TableSchema"
                                         AND b."TableName" = a."TableName"
       WHERE a."DeclaredPos" < b."DeclaredPos"
         AND a."LivePos" > b."LivePos";

    RAISE NOTICE 'Elect tables for rebuild';
    -- Materialized rather than iterated straight out of the SELECT, because the loop body DELETEs from
    -- temp_existing_columns and that table is read by the election query itself.
    DROP TABLE IF EXISTS temp_rebuild_election;
    CREATE TEMPORARY TABLE temp_rebuild_election AS
      SELECT p."Schema", p."Name"
        FROM (SELECT t."Schema", t."Name",
                     -- The winning policy, taken WHOLE from one level.
                     UPPER(TRIM(COALESCE(CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyMode" ELSE p_RebuildPolicyMode END, 'NEVER')) COLLATE "C") AS "Mode",
                     CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyThreshold" ELSE p_RebuildPolicyThreshold END AS "Threshold",
                     -- OnOrderMismatch COMPOSES with Mode rather than replacing it -- it is one more OR
                     -- arm on the WHERE below, not a fourth Mode value. { "Mode": "THRESHOLD",
                     -- "Threshold": 3, "OnOrderMismatch": true } therefore reads "rebuild once three
                     -- modifications pile up OR once the column order has drifted", and pairing it with
                     -- the NEVER default asks for a rebuild on order drift and nothing else -- the case
                     -- the trigger mainly exists for.
                     COALESCE(CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyOnOrderMismatch" ELSE p_RebuildPolicyOnOrderMismatch END, FALSE) AS "OnOrderMismatch",
                     EXISTS (SELECT 1 FROM temp_rebuild_order_mismatch m
                               WHERE m."TableSchema" = t."Schema" AND m."TableName" = t."Name") AS "OrderMismatch",
                     -- THE THRESHOLD COUNT: column-MODIFICATION passes only, which is what a rebuild
                     -- actually eliminates. The predicate is the one the "Alter Modified Columns" pass
                     -- uses to decide a column needs an ALTER -- MUST stay in lockstep with it (and with
                     -- the two version-gated drop-and-re-add passes, whose columns this deliberately
                     -- counts too: the version tail that carves them OUT of the ALTER pass is omitted
                     -- here, so the count is the same on every server version). Columns that exist only
                     -- in the package (adds) and columns that exist only live (by-absence drops) are not
                     -- counted -- an add is cheap and already applied by MissingTableAndColumnQuench, a
                     -- drop is metadata-only, and index/constraint/statistics churn is not something a
                     -- rebuild saves either. Counting work a rebuild does not save would fire rebuilds
                     -- that cost data movement and buy nothing.
                     (SELECT COUNT(*)
                        FROM temp_columns c
                        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                                     AND ec."TableName" = c."TableName"
                                                     AND ec."ColumnName" = c."Name"
                        WHERE c."TableSchema" = t."Schema" AND c."TableName" = t."Name"
                          AND ("SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
                            OR c."Nullable" != ec."Nullable"
                            OR COALESCE(c."Default", '') != COALESCE(ec."Default", '')
                            OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
                            OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
                            OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
                            OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
                            OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> ''))) AS "ModificationPasses",
                     -- ALWAYS fires on ANY detected column change, which includes a column present live
                     -- but absent from the package -- a rebuild delivers that removal as part of building
                     -- the replacement from the declared definition.
                     (EXISTS (SELECT 1
                                FROM temp_existing_columns ec
                                WHERE ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name"
                                  AND NOT EXISTS (SELECT 1 FROM temp_columns c
                                                    WHERE c."TableSchema" = ec."TableSchema"
                                                      AND c."TableName" = ec."TableName"
                                                      AND c."Name" = ec."ColumnName"))) AS "AnyColumnDrop"
                FROM temp_tables t
                -- A rebuild is a by-absence destroyer: the old table goes whole and only the DECLARED
                -- definition comes back, so anything this run deliberately declined to drop by absence
                -- would go anyway. p_CaptureWouldDrop is set exactly when the environment is in protected
                -- mode (ProductQuench sets CaptureWouldDrop = _protectedMode), which promises to destroy
                -- nothing by absence at all. The second arm is the same promise scoped to one table's
                -- columns: a live column the package no longer declares, whose drop THIS run is
                -- suppressing. Either one outranks the policy -- declining to rebuild costs an in-place
                -- ALTER, rebuilding anyway costs the user the data that protection existed to keep.
                WHERE NOT p_CaptureWouldDrop
                  AND NOT (NOT (p_DropColumnsRemovedFromProduct AND COALESCE(t."DropColumnsRemovedFromProduct", TRUE))
                           AND EXISTS (SELECT 1
                                         FROM temp_existing_columns ec
                                         WHERE ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name"
                                           AND NOT EXISTS (SELECT 1 FROM temp_columns c
                                                             WHERE c."TableSchema" = ec."TableSchema"
                                                               AND c."TableName" = ec."TableName"
                                                               AND c."Name" = ec."ColumnName")))
                  AND EXISTS (SELECT 1 FROM information_schema.tables it
                                WHERE it.table_schema = t."Schema" AND it.table_name = t."Name"
                                  AND it.table_type = 'BASE TABLE')) p
       WHERE (p."Mode" = 'ALWAYS' AND (p."ModificationPasses" > 0 OR p."AnyColumnDrop"))
          OR (p."Mode" = 'THRESHOLD' AND p."Threshold" IS NOT NULL AND p."ModificationPasses" >= p."Threshold")
          -- Deliberately NOT conjoined with any Mode or with a detected column change: drifted column
          -- order is a standing reason to rebuild on its own, and on a table whose columns are merely in
          -- the wrong order there is no column CHANGE to detect -- requiring one would make the trigger
          -- unreachable in exactly the case it was added for.
          OR (p."OnOrderMismatch" AND p."OrderMismatch");

    FOR rebuild_target IN SELECT "Schema", "Name" FROM temp_rebuild_election LOOP
      -- p_WhatIf goes straight through: RebuildTable prints its whole sequence and records 'wouldRebuild'
      -- without executing anything, and it applies its refusals in BOTH modes. So a policy that elects a
      -- rebuild on a BLOCKED table surfaces RebuildTable's refusal as an exception and the quench fails --
      -- deliberately. It does NOT quietly fall back to altering in place: that would let a package ask for
      -- a rebuild and silently get something else, and the states that block a rebuild are exactly the
      -- ones where that difference matters.
      -- An index the package does not declare (Paul, 2026-11-10). The shadow gets the declared indexes only, so one the
      -- deploy keeps -- an unknown index with DropUnknownIndexes off, or one the product no longer declares with
      -- DropIndexesRemovedFromProduct off -- would be lost. Re-creating it could put it over a column the rebuild changes
      -- or drops, so the rebuild is refused by name.
      SELECT quote_ident(ic.relname) INTO kept_undeclared
        FROM pg_catalog.pg_index ix
        JOIN pg_catalog.pg_class ic ON ic.oid = ix.indexrelid
       WHERE ix.indrelid = to_regclass(quote_ident(rebuild_target."Schema") || '.' || quote_ident(rebuild_target."Name")) AND ix.indisprimary
         AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                          WHERE i."TableSchema" = rebuild_target."Schema" AND i."TableName" = rebuild_target."Name"
                            AND (COALESCE(i."PrimaryKey", FALSE) OR i."Name" = ic.relname));
      IF kept_undeclared IS NOT NULL THEN
        RAISE EXCEPTION 'Table rebuild refused for %.%: the package does not declare its primary key %, which the deploy keeps, and a rebuild would lose. Declare it, or change this table with Before/After migration scripts.',
          rebuild_target."Schema", rebuild_target."Name", kept_undeclared;
      END IF;
      SELECT STRING_AGG(ic.relname, ', ' ORDER BY ic.relname) INTO kept_undeclared
        FROM pg_catalog.pg_index ix
        JOIN pg_catalog.pg_class ic ON ic.oid = ix.indexrelid
        JOIN pg_catalog.pg_class tc ON tc.oid = ix.indrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = tc.relnamespace
       WHERE n.nspname = rebuild_target."Schema" AND tc.relname = rebuild_target."Name"
         AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                          WHERE i."TableSchema" = rebuild_target."Schema" AND i."TableName" = rebuild_target."Name" AND i."Name" = ic.relname)
         AND NOT EXISTS (SELECT 1 FROM temp_excludes x
                          WHERE x."TableSchema" = rebuild_target."Schema" AND x."TableName" = rebuild_target."Name" AND x."Name" = ic.relname)
         AND NOT CASE WHEN EXISTS (SELECT 1 FROM temp_product_ownership tp
                                    WHERE tp."Schema" = rebuild_target."Schema" AND tp."TableName" = rebuild_target."Name" AND tp."IndexName" = ic.relname)
                      THEN p_DropIndexesRemovedFromProduct
                           AND COALESCE((SELECT t."DropIndexesRemovedFromProduct" FROM temp_tables t
                                          WHERE t."Schema" = rebuild_target."Schema" AND t."Name" = rebuild_target."Name"), TRUE)
                      ELSE p_DropUnknownIndexes END;
      IF kept_undeclared IS NOT NULL THEN
        RAISE EXCEPTION 'Table rebuild refused for %.%: the package does not declare %, which the deploy keeps, and a rebuild would lose. Declare them, turn on DropUnknownIndexes (DropIndexesRemovedFromProduct for one the product no longer declares), or change this table with Before/After migration scripts.',
          rebuild_target."Schema", rebuild_target."Name", kept_undeclared;
      END IF;
      -- A trigger or rule nothing in this deploy creates again. The old table takes them with it, and only SchemaQuench knows
      -- which ones a later script creates. Without that list none is known to come back.
      CREATE TEMPORARY TABLE IF NOT EXISTS temp_triggers_created_later ("Kind" TEXT, "Schema" TEXT, "OnTable" TEXT, "Name" TEXT);
      SELECT STRING_AGG(k.kind || ' ' || quote_ident(k.name), ', ' ORDER BY k.kind DESC, k.name) INTO kept_undeclared
        FROM (SELECT 'trigger' AS kind, tg.tgname::TEXT AS name FROM pg_catalog.pg_trigger tg
               WHERE tg.tgrelid = to_regclass(quote_ident(rebuild_target."Schema") || '.' || quote_ident(rebuild_target."Name")) AND NOT tg.tgisinternal
              UNION ALL
              SELECT 'rule', rw.rulename::TEXT FROM pg_catalog.pg_rewrite rw
               WHERE rw.ev_class = to_regclass(quote_ident(rebuild_target."Schema") || '.' || quote_ident(rebuild_target."Name"))) k
       WHERE NOT EXISTS (SELECT 1 FROM temp_triggers_created_later b
                          WHERE b."Kind" = k.kind AND b."Schema" = rebuild_target."Schema" AND b."OnTable" = rebuild_target."Name" AND b."Name" = k.name);
      IF kept_undeclared IS NOT NULL THEN
        RAISE EXCEPTION 'Table rebuild refused for %.%: a rebuild would lose %, because no script of this deploy creates it again afterwards. Put its script in the Triggers folder of the template that declares the table, or of one later in TemplateOrder, or set RebuildPolicy to NEVER on this table.',
          rebuild_target."Schema", rebuild_target."Name", kept_undeclared;
      END IF;
      -- A temporal foreign key (PERIOD, 18+) is kept whatever the settings, and no package can declare it.
      SELECT STRING_AGG(quote_ident(con.conname), ', ' ORDER BY con.conname) INTO kept_undeclared
        FROM pg_catalog.pg_constraint con
       WHERE con.conrelid = to_regclass(quote_ident(rebuild_target."Schema") || '.' || quote_ident(rebuild_target."Name")) AND con.contype = 'f'
         AND "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid)
         AND NOT EXISTS (SELECT 1 FROM temp_fks f
                          WHERE f."TableSchema" = rebuild_target."Schema" AND f."TableName" = rebuild_target."Name" AND f."Name" = con.conname::TEXT);
      IF kept_undeclared IS NOT NULL THEN
        RAISE EXCEPTION 'Table rebuild refused for %.%: foreign key % uses PERIOD, which a package cannot declare, and a rebuild would lose it. Drop it in a Before script and create it again in an After script, or turn the rebuild off for this table.',
          rebuild_target."Schema", rebuild_target."Name", kept_undeclared;
      END IF;
      -- A check, foreign key, exclude constraint or statistics object the package does not declare and its drop setting
      -- keeps, for the same reason.
      SELECT STRING_AGG(k.kind || ' ' || quote_ident(k.name), ', ' ORDER BY k.kind, k.name) INTO kept_undeclared
        FROM temp_tables t
        CROSS JOIN LATERAL (
          SELECT 'check constraint' AS kind, con.conname::TEXT AS name
            FROM pg_catalog.pg_constraint con
           WHERE con.conrelid = to_regclass(quote_ident(t."Schema") || '.' || quote_ident(t."Name")) AND con.contype = 'c'
             AND NOT (p_DropCheckConstraintsRemovedFromProduct AND COALESCE(t."DropCheckConstraintsRemovedFromProduct", TRUE))
             AND NOT EXISTS (SELECT 1 FROM temp_checks c WHERE c."TableSchema" = t."Schema" AND c."TableName" = t."Name" AND c."Name" = con.conname::TEXT)
             AND NOT EXISTS (SELECT 1 FROM temp_columns col
                              WHERE col."TableSchema" = t."Schema" AND col."TableName" = t."Name" AND NULLIF(col."CheckExpression", '') IS NOT NULL
                                AND con.conname::TEXT = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT)
          UNION ALL
          SELECT 'foreign key', con.conname::TEXT
            FROM pg_catalog.pg_constraint con
           WHERE con.conrelid = to_regclass(quote_ident(t."Schema") || '.' || quote_ident(t."Name")) AND con.contype = 'f'
             AND NOT (p_DropForeignKeysRemovedFromProduct AND COALESCE(t."DropForeignKeysRemovedFromProduct", TRUE))
             AND NOT EXISTS (SELECT 1 FROM temp_fks f WHERE f."TableSchema" = t."Schema" AND f."TableName" = t."Name" AND f."Name" = con.conname::TEXT)
          UNION ALL
          SELECT 'exclude constraint', con.conname::TEXT
            FROM pg_catalog.pg_constraint con
           WHERE con.conrelid = to_regclass(quote_ident(t."Schema") || '.' || quote_ident(t."Name")) AND con.contype = 'x'
             AND NOT (p_DropExcludeConstraintsRemovedFromProduct AND COALESCE(t."DropExcludeConstraintsRemovedFromProduct", TRUE))
             AND NOT EXISTS (SELECT 1 FROM temp_excludes x WHERE x."TableSchema" = t."Schema" AND x."TableName" = t."Name" AND x."Name" = con.conname::TEXT)
          UNION ALL
          SELECT 'statistics', se.stxname::TEXT
            FROM pg_catalog.pg_statistic_ext se
           WHERE se.stxrelid = to_regclass(quote_ident(t."Schema") || '.' || quote_ident(t."Name"))
             AND NOT (p_DropStatisticsRemovedFromProduct AND COALESCE(t."DropStatisticsRemovedFromProduct", TRUE))
             AND NOT EXISTS (SELECT 1 FROM temp_statistics s WHERE s."TableSchema" = t."Schema" AND s."TableName" = t."Name" AND s."Name" = se.stxname::TEXT)) k
       WHERE t."Schema" = rebuild_target."Schema" AND t."Name" = rebuild_target."Name";
      IF kept_undeclared IS NOT NULL THEN
        RAISE EXCEPTION 'Table rebuild refused for %.%: the package does not declare %, which the deploy keeps, and a rebuild would lose. Declare them, turn on the setting that drops them (DropCheckConstraintsRemovedFromProduct, DropForeignKeysRemovedFromProduct, DropExcludeConstraintsRemovedFromProduct, DropStatisticsRemovedFromProduct), or change this table with Before/After migration scripts.',
          rebuild_target."Schema", rebuild_target."Name", kept_undeclared;
      END IF;
      CALL "SchemaSmith"."RebuildTable"(rebuild_target."Schema", rebuild_target."Name", p_WhatIf);
    END LOOP;

    -- H3: the last check before the first in-place change. The table drops and rebuilds above ran in this procedure's
    -- transaction, so a refusal here rolls them back too; it reads temp_existing_columns before a rebuilt table's rows
    -- leave it, so a column a rebuild leaves out is listed as dropped.
    RAISE NOTICE 'Check destructive changes';
    CALL "SchemaSmith"."DestructiveChangeGate"(p_DestructiveChangePolicy, p_AcceptDestructive, p_WhatIf,
                                               p_DropTablesRemovedFromProduct, p_DropColumnsRemovedFromProduct);

    -- BYPASS THE IN-PLACE COLUMN PHASES. Every column pass below joins temp_existing_columns, so removing
    -- a rebuilt table's rows from it is the WHOLE bypass, in one place, instead of a "was it rebuilt?"
    -- test threaded through eight queries where one missed site leaves the table both rebuilt AND altered.
    -- It is also simply true: the replacement was built to the declared definition, so there is no longer
    -- any live column state that differs from it. The one column pass that does not read this snapshot --
    -- "Add New Physical Columns Switched From Generated" -- tests information_schema directly and finds
    -- every declared column already present, so it falls out for the same reason rather than needing its
    -- own guard.
    DELETE FROM temp_existing_columns ec
      WHERE EXISTS (SELECT 1 FROM temp_rebuild_election r
                      WHERE r."Schema" = ec."TableSchema" AND r."Name" = ec."TableName");
    DROP TABLE IF EXISTS temp_rebuild_election;

    RAISE NOTICE 'Collect Existing Index Definitions';
    CALL "SchemaSmith"."BuildExistingIndexesSnapshot"();
    CALL "SchemaSmith"."KeepUndeclaredPrimaryKeys"(p_DropUnknownIndexes);

    -- #242. A partial index's predicate is compared in more than one place (the drop/modify election and the
    -- rename join), and PostgreSQL never renders it the way it was authored. Neutralise the difference ONCE, in
    -- the live snapshot: where the mapping vouches that the declared predicate produced the live one, the
    -- snapshot adopts the declared text and every later comparison compares equal. The snapshot only -- the
    -- CREATE path emits the declared text, and the recorder reads the catalog directly.
    UPDATE temp_existing_indexes ei
       SET "FilterExpression" = i."FilterExpression"
      FROM temp_indexes i
     WHERE i."TableSchema" = ei."TableSchema"
       AND i."TableName" = ei."TableName"
       AND i."Name" = ei."IndexName"
       AND COALESCE(i."FilterExpression", '') != ''
       AND COALESCE(i."FilterExpression", '') != COALESCE(ei."FilterExpression", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter',
             i."FilterExpression", COALESCE(ei."FilterExpression", ''));

    -- Expression index keys, the same way: PostgreSQL stores lower(email) on a varchar column as lower((email)::text),
    -- so the declared list (as NormalizeIndexColumnList gives it) is taken where the map vouches for the pair.
    UPDATE temp_existing_indexes ei
       SET "IndexColumns" = "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns")
      FROM temp_indexes i
     WHERE i."TableSchema" = ei."TableSchema"
       AND i."TableName" = ei."TableName"
       AND i."Name" = ei."IndexName"
       AND i."IndexColumns" LIKE '%(%'
       AND "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") != COALESCE(ei."IndexColumns", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(i."TableSchema", i."TableName", 'INDEX', i."Name", 'keys',
             "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns"), COALESCE(ei."IndexColumns", ''));

    RAISE NOTICE 'Collect Existing Foreign Key Definitions';
    DROP TABLE IF EXISTS temp_existing_foreignkeys;
    CREATE TEMPORARY TABLE temp_existing_foreignkeys AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             con.conname AS "KeyName",
             (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                FROM pg_attribute a
                CROSS JOIN LATERAL UNNEST(con.conkey) WITH ORDINALITY AS u(element, idx)
                WHERE a.attrelid = con.conrelid
                  AND a.attnum = element) AS "Columns",
             fnsp.nspname AS "RelatedTableSchema",
             frel.relname AS "RelatedTable",
             (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                FROM pg_attribute a
                CROSS JOIN LATERAL UNNEST(con.confkey) WITH ORDINALITY AS u(element, idx)
                WHERE a.attrelid = frel.oid
                  AND a.attnum = element) AS "RelatedColumns",
             CASE con.confdeltype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "DeleteAction",
             -- The subset a SET NULL applies to (15+; empty below, where the declared value is folded to empty too).
             "SchemaSmith"."ForeignKeySetNullColumns"(con.oid) AS "SetNullColumns",
             CASE con.confupdtype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "UpdateAction",
             con.condeferrable AS "Deferrable",
             con.condeferred AS "InitiallyDeferred",
             CASE con.confmatchtype WHEN 'f' THEN 'FULL' WHEN 'p' THEN 'PARTIAL' ELSE 'SIMPLE' END AS "MatchType",
             -- A temporal key (PERIOD, 18+). No package can declare one, so its absence is not a removal.
             "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid) AS "IsPeriod"
        FROM temp_tables t
        JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") ||  '.' || "SchemaSmith"."QuoteName"(t."Name"))
        JOIN pg_catalog.pg_class frel ON frel.oid = con.confrelid
        JOIN pg_catalog.pg_namespace fnsp ON fnsp.oid = frel.relnamespace
        WHERE con.contype = 'f'
          -- A key into a partitioned table is cloned onto this table once per partition (conparentid <> 0); the clones
          -- are the engine's, not keys of their own, and cannot be dropped.
          AND con.conparentid = 0;

    RAISE NOTICE 'Collect Existing Check Constraint Definitions';
    DROP TABLE IF EXISTS temp_existing_checks;
    CREATE TEMPORARY TABLE temp_existing_checks AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             con.conname AS "CheckName",
             -- SAME RULE EXTRACTION USES (GenerateTableJson's check-constraint read), and it has to be:
             -- when the two disagree, a constraint round-trips into a package that the comparison then
             -- reports as changed on every deploy. This was a regex requiring DOUBLE parens, but
             -- pg_get_constraintdef renders SINGLE parens for a bare boolean column or a top-level
             -- function call -- so CHECK (flag) and CHECK (starts_with(tag, 'a')) never had the prefix
             -- stripped and could never compare equal, while CHECK ((length(tag) > 0)) did.
             -- StripParenWrapping counts balanced parens instead of pattern-matching a fixed depth,
             -- so it is right for both shapes. SUBSTRING(... FROM 6) drops the leading "CHECK ".
             "SchemaSmith"."CheckPredicate"(con.oid) AS "Expression",
             COALESCE(con.connoinherit, FALSE) AS "NoInherit",
             "SchemaSmith"."ConstraintEnforced"(con.oid) AS "Enforced"
        FROM temp_tables t
        JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") ||  '.' || "SchemaSmith"."QuoteName"(t."Name"))
        WHERE con.contype = 'c';

    RAISE NOTICE 'Collect Existing Exclude Constraint Definitions';
    DROP TABLE IF EXISTS temp_existing_excludes;
    CREATE TEMPORARY TABLE temp_existing_excludes AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             i.relname AS "ExcludeName",
             (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid AND i.relkind IN ('i', 'I')) AS "AccessMethod",
             -- Each key in the engine's canonical form, paired with its exclusion operator (ExcludeKeyForms); the
             -- declared side is read to the same form by ExcludeKeysDeclared.
             "SchemaSmith"."ExcludeKeyList"(con.oid) AS "ExcludeColumns",
             COALESCE("SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)), '') AS "FilterExpression",
             COALESCE(con.condeferrable, FALSE) AS "Deferrable",
             COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred",
             -- The backing index's extras: covering columns and every storage parameter (fillfactor included).
             COALESCE((SELECT STRING_AGG(a.attname, ',' ORDER BY u.idx)
                         FROM pg_attribute a
                         CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
                        WHERE a.attrelid = idx.indrelid AND u.idx > idx.indnkeyatts AND a.attnum = u.element), '') AS "IncludeColumns",
             COALESCE((SELECT STRING_AGG(opt, ',' ORDER BY opt) FROM UNNEST(i.reloptions) AS o(opt)), '') AS "StorageParameters"
        FROM temp_tables t
        JOIN pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name"))
        JOIN pg_class i ON i.oid = idx.indexrelid
        JOIN pg_catalog.pg_constraint con ON con.conrelid = idx.indrelid AND con.conname = i.relname AND con.contype = 'x';

    -- An exclusion's keys and predicate, the way partial-index predicates are: PostgreSQL stores status = 'open' on a
    -- varchar column as (status)::text = 'open'::text, so the snapshot takes the declared text where the map vouches.
    UPDATE temp_existing_excludes ec
       SET "ExcludeColumns" = "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns")
      FROM temp_excludes c
     WHERE c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ExcludeName"
       AND "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns") != COALESCE(ec."ExcludeColumns", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'EXCLUDE', c."Name", 'keys',
             "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns"), COALESCE(ec."ExcludeColumns", ''));
    UPDATE temp_existing_excludes ec
       SET "FilterExpression" = c."FilterExpression"
      FROM temp_excludes c
     WHERE c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ExcludeName"
       AND COALESCE(c."FilterExpression", '') != ''
       AND c."FilterExpression" != ec."FilterExpression"
       AND "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'EXCLUDE', c."Name", 'filter',
             c."FilterExpression", ec."FilterExpression");

    RAISE NOTICE 'Collect Existing Statistics Definitions';
    DROP TABLE IF EXISTS temp_existing_statistics;
    CREATE TEMPORARY TABLE temp_existing_statistics AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             se.stxname AS "StatisticsName",
             (SELECT sn.nspname FROM pg_namespace sn WHERE sn.oid = se.stxnamespace) AS "StatisticsSchema",
             -- Both definitions in the normalised forms of SchemaSmith.StatisticsDefinitionForms; the declared side
             -- is put through the same functions wherever it is compared.
             "SchemaSmith"."NormalizeStatisticsKind"((SELECT STRING_AGG(CASE k WHEN 'd' THEN 'NDISTINCT' WHEN 'f' THEN 'DEPENDENCIES' WHEN 'm' THEN 'MCV' ELSE NULL END, ',' ORDER BY ord)
                                                       FROM UNNEST(se.stxkind) WITH ORDINALITY AS u(k, ord))) AS "Kind",
             "SchemaSmith"."StatisticsLiveColumns"(se.oid) AS "StatisticsColumns"
      FROM temp_tables t
      JOIN  pg_statistic_ext se ON se.stxrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name"));

    -- #242, the same move as index predicates: where the mapping vouches that the declared column list produced
    -- the live one (an expression PostgreSQL rewrote), the snapshot adopts the declared list's normalised form,
    -- so every comparison below compares equal.
    UPDATE temp_existing_statistics es
       SET "StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns")
      FROM temp_statistics ts
     WHERE ts."TableSchema" = es."TableSchema"
       AND ts."TableName" = es."TableName"
       AND ts."Name" = es."StatisticsName"
       AND ts."StatisticsColumns" LIKE '%(%'
       AND "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns") != es."StatisticsColumns"
       AND "SchemaSmith"."ExpressionMapUnchanged"(ts."TableSchema", ts."TableName", 'STATISTIC', ts."Name", 'columns',
             ts."StatisticsColumns", es."StatisticsColumns");

    -- No-drop protection tier (#270): the FK drop pass below still runs in protected mode but its
    -- by-absence branch is gated by p_DropForeignKeysRemovedFromProduct (forced FALSE), so only
    -- modified (same-name) FKs are dropped. Record the FKs that WOULD be dropped by absence - name
    -- gone from the product, per-table flag still honored - to the ChangeAudit seam as 'dropSuppressed'.
    -- Mirrors the drop pass's removed-from-package branch (NOT EXISTS same-name + per-table flag).
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture foreign keys suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'dropSuppressed'
          FROM temp_existing_foreignkeys ek
          JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                             AND tt."Name" = ek."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_fks fk
                              WHERE ek."TableSchema" = fk."TableSchema"
                                AND ek."TableName" = fk."TableName"
                                AND ek."KeyName" = fk."Name"
                                AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                                AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                                AND ek."RelatedTable" = fk."RelatedTable"
                                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                                AND ek."DeleteAction" = fk."DeleteAction"
                                AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE'))
            AND NOT EXISTS (SELECT 1
                              FROM temp_fks fk2
                              WHERE ek."TableSchema" = fk2."TableSchema"
                                AND ek."TableName" = fk2."TableName"
                                AND ek."KeyName" = fk2."Name")
            AND NOT ek."IsPeriod"
            AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE);
    END IF;
    -- A changed key is replaced by ForeignKeyQuench in its own transaction, so rows the declared key refuses leave the old
    -- one in force. It is dropped here only when one of its columns changes type, which the old key may not allow.
    DROP TABLE IF EXISTS temp_type_changing_fks;
    CREATE TEMPORARY TABLE temp_type_changing_fks AS
      SELECT DISTINCT ec."TableSchema", ec."TableName", con.conname AS "KeyName"
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_attribute att ON att.attrelid = to_regclass("SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName"))
                             AND att.attname = ec."ColumnName"
        JOIN pg_constraint con ON con.conrelid = att.attrelid AND con.contype = 'f' AND att.attnum = ANY (con.conkey)
       WHERE "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
         -- One the package does not declare has nothing to come back as: the engine carries it over, or refuses the change.
         AND EXISTS (SELECT 1 FROM temp_fks d WHERE d."TableSchema" = ec."TableSchema" AND d."TableName" = ec."TableName" AND d."Name" = con.conname);

    -- Such a key is added again by ForeignKeyQuench in a later transaction, so rows the declared key refuses would leave
    -- the table with neither. They are counted first, both sides cast to the column's declared type, and refuse the run
    -- before anything in this step changes; a preview warns. Rows written after this read can still refuse the key.
    FOR fk_check IN
      SELECT fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" AS "AuditName",
             'SELECT COUNT(*) FROM ' || "SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName") || ' c WHERE ' ||
             STRING_AGG('c.' || "SchemaSmith"."QuoteName"(k.col) || ' IS NOT NULL', ' AND ' ORDER BY k.ord) ||
             ' AND NOT EXISTS (SELECT 1 FROM ' || "SchemaSmith"."QuoteName"(fk."RelatedTableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."RelatedTable") || ' p WHERE ' ||
             STRING_AGG('CAST(c.' || "SchemaSmith"."QuoteName"(k.col) || ' AS ' || col."DataType" || ') = CAST(p.' || "SchemaSmith"."QuoteName"(k.rel) || ' AS ' || col."DataType" || ')',
                        ' AND ' ORDER BY k.ord) || ')' AS "Sql"
        FROM temp_fks fk
        JOIN temp_type_changing_fks tc ON tc."TableSchema" = fk."TableSchema" AND tc."TableName" = fk."TableName" AND tc."KeyName" = fk."Name"
        CROSS JOIN LATERAL (SELECT TRIM(a.col) AS col, TRIM(r.rel) AS rel, a.ord
                              FROM UNNEST(string_to_array("SchemaSmith"."BareColumnList"(fk."Columns"), ',')) WITH ORDINALITY a(col, ord)
                              JOIN UNNEST(string_to_array("SchemaSmith"."BareColumnList"(fk."RelatedColumns"), ',')) WITH ORDINALITY r(rel, ord) ON r.ord = a.ord) k
        JOIN temp_columns col ON col."TableSchema" = fk."TableSchema" AND col."TableName" = fk."TableName" AND col."Name" = k.col
       GROUP BY fk."TableSchema", fk."TableName", fk."Name", fk."RelatedTableSchema", fk."RelatedTable"
    LOOP
      -- A type the server does not change the column to, or a stored value that does not convert, ends a deploy here. A
      -- preview goes on, so that it lists the rest; it names the column itself once all is listed.
      BEGIN
        EXECUTE fk_check."Sql" INTO fk_rows;
      EXCEPTION WHEN datatype_mismatch OR cannot_coerce OR data_exception THEN
        IF NOT p_WhatIf THEN RAISE; END IF;
        fk_rows = 0;
      END;
      IF fk_rows > 0 THEN
        fk_refused = fk_refused + 1;
        RAISE NOTICE '%', CASE WHEN p_WhatIf THEN '  WARNING: Would refuse foreign key ' ELSE '  Refused: foreign key ' END || fk_check."AuditName" ||
                          ' as declared: ' || fk_rows || ' row(s) would have no matching row in the referenced table once its columns change type' ||
                          CASE WHEN p_WhatIf THEN '' ELSE '; nothing was changed' END;
        IF p_WhatIf THEN
          INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
          VALUES (pg_backend_pid(), 'foreignKey', fk_check."AuditName", 'wouldFail', fk_rows || ' row(s) would have no matching row in the referenced table once its columns change type');
        END IF;
      END IF;
    END LOOP;
    IF fk_refused > 0 AND NOT p_WhatIf THEN
      RAISE EXCEPTION 'Stored rows break a changed foreign key on a column changing type; nothing in this step was changed. See the deploy log for the keys and counts.';
    END IF;

    SELECT STRING_AGG('RAISE NOTICE ''  Keeping foreign key %.%.%, which is not in the package: it uses PERIOD, and a package cannot declare such a key'', ''' || REPLACE((ek."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ek."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ek."KeyName")::TEXT, '''', '''''') || ''';', CHR(10))
      INTO sql_script
      FROM temp_existing_foreignkeys ek
      WHERE ek."IsPeriod"
        AND NOT EXISTS (SELECT 1 FROM temp_fks fk2
                         WHERE fk2."TableSchema" = ek."TableSchema" AND fk2."TableName" = ek."TableName" AND fk2."Name" = ek."KeyName")
        AND NOT EXISTS (SELECT 1 FROM temp_type_changing_fks tc
                         WHERE tc."TableSchema" = ek."TableSchema" AND tc."TableName" = ek."TableName" AND tc."KeyName" = ek."KeyName");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);

    RAISE NOTICE 'Drop Modified or Removed Foreign Keys';
    SELECT STRING_AGG('RAISE NOTICE ''  Foreign Key %.%.% no longer in product'', ''' || REPLACE((ek."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ek."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ek."KeyName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ek."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ek."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ek."KeyName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE((ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_foreignkeys ek
      JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                         AND tt."Name" = ek."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_fks fk
                          WHERE ek."TableSchema" = fk."TableSchema"
                            AND ek."TableName" = fk."TableName"
                            AND ek."KeyName" = fk."Name"
                            AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                            AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                            AND ek."RelatedTable" = fk."RelatedTable"
                            AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                            AND ek."DeleteAction" = fk."DeleteAction"
                            AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE'))
        -- Split modified vs removed: a same-named FK whose definition changed is dropped
        -- unconditionally (the create-missing pass recreates it); a FK whose name is gone
        -- from the product is a by-absence removal, gated by the cascade flag.
        AND (EXISTS (SELECT 1 FROM temp_type_changing_fks tc
                       WHERE tc."TableSchema" = ek."TableSchema" AND tc."TableName" = ek."TableName" AND tc."KeyName" = ek."KeyName")
             OR (NOT EXISTS (SELECT 1
                               FROM temp_fks fk2
                               WHERE ek."TableSchema" = fk2."TableSchema"
                                 AND ek."TableName" = fk2."TableName"
                                 AND ek."KeyName" = fk2."Name")
                 AND NOT ek."IsPeriod"
                 AND p_DropForeignKeysRemovedFromProduct AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)))
        -- WhatIf drops nothing, so a key the inbound pass would drop is still here; preview it once.
        AND (NOT p_WhatIf OR NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                          WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop'
                                            AND a."ObjectName" = ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- A table rebuild above set aside the keys that reference it (RebuildTable). One on this product's own table that the
    -- package does not declare would be dropped here had the rebuild not taken it first, so it is not put back.
    DROP TABLE IF EXISTS pg_temp.temp_setaside_given_up;
    IF p_WhatIf AND p_DropForeignKeysRemovedFromProduct THEN
      CREATE TEMPORARY TABLE temp_setaside_given_up AS
        SELECT sa."ChildSchema", sa."ChildTable", sa."KeyName"
          FROM "SchemaSmith"."RebuildSetAsideForeignKeys" sa
          JOIN temp_tables tt ON tt."Schema" = sa."ChildSchema" AND tt."Name" = sa."ChildTable"
         WHERE COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)
           AND NOT COALESCE(sa."IsPeriod", FALSE)
           AND NOT EXISTS (SELECT 1 FROM temp_fks fk2
                            WHERE fk2."TableSchema" = tt."Schema" AND fk2."TableName" = tt."Name" AND fk2."Name" = sa."KeyName");
    ELSIF p_DropForeignKeysRemovedFromProduct THEN
      DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys" sa
       USING temp_tables tt
       WHERE tt."Schema" = sa."ChildSchema" AND tt."Name" = sa."ChildTable"
         AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)
         AND NOT COALESCE(sa."IsPeriod", FALSE)
         AND NOT EXISTS (SELECT 1 FROM temp_fks fk2
                          WHERE fk2."TableSchema" = tt."Schema" AND fk2."TableName" = tt."Name" AND fk2."Name" = sa."KeyName");
    END IF;

    -- #363: WhatIf twin of the embedded 'foreignKey'/'dropped' audit above; same source/predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'wouldDrop'
          FROM temp_existing_foreignkeys ek
          JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                             AND tt."Name" = ek."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_fks fk
                              WHERE ek."TableSchema" = fk."TableSchema"
                                AND ek."TableName" = fk."TableName"
                                AND ek."KeyName" = fk."Name"
                                AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                                AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                                AND ek."RelatedTable" = fk."RelatedTable"
                                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                                AND ek."DeleteAction" = fk."DeleteAction"
                                AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE'))
            AND (EXISTS (SELECT 1 FROM temp_type_changing_fks tc
                           WHERE tc."TableSchema" = ek."TableSchema" AND tc."TableName" = ek."TableName" AND tc."KeyName" = ek."KeyName")
                 OR (NOT EXISTS (SELECT 1
                                   FROM temp_fks fk2
                                   WHERE ek."TableSchema" = fk2."TableSchema"
                                     AND ek."TableName" = fk2."TableName"
                                     AND ek."KeyName" = fk2."Name")
                     AND NOT ek."IsPeriod"
                     AND p_DropForeignKeysRemovedFromProduct AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)))
        -- WhatIf drops nothing, so a key the inbound pass would drop is still here; preview it once.
        AND (NOT p_WhatIf OR NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                          WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop'
                                            AND a."ObjectName" = ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName"));
    END IF;

    -- A changed DEFERRABLE / INITIALLY DEFERRED is applied in place: ALTER CONSTRAINT changes it without re-validating
    -- the rows, which a drop and re-create would. Only keys the pass above left standing, so every other attribute agrees.
    RAISE NOTICE 'Alter Foreign Key Deferral';
    SELECT STRING_AGG('ALTER TABLE ' || "SchemaSmith"."QuoteName"(ek."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ek."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(ek."KeyName") ||
                      CASE WHEN fk."Deferrable" THEN ' DEFERRABLE' || CASE WHEN fk."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE ' INITIALLY IMMEDIATE' END
                           ELSE ' NOT DEFERRABLE' END || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE((ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
      INTO sql_script
      FROM temp_existing_foreignkeys ek
      JOIN temp_fks fk ON ek."TableSchema" = fk."TableSchema"
                      AND ek."TableName" = fk."TableName"
                      AND ek."KeyName" = fk."Name"
                      AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                      AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                      AND ek."RelatedTable" = fk."RelatedTable"
                      AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                      AND ek."DeleteAction" = fk."DeleteAction"
                      AND ek."UpdateAction" = fk."UpdateAction"
                      AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                      AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE')
     WHERE ek."Deferrable" <> fk."Deferrable"
        OR (fk."Deferrable" AND ek."InitiallyDeferred" <> fk."InitiallyDeferred");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'wouldModify'
          FROM temp_existing_foreignkeys ek
          JOIN temp_fks fk ON ek."TableSchema" = fk."TableSchema"
                          AND ek."TableName" = fk."TableName"
                          AND ek."KeyName" = fk."Name"
                          AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                          AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                          AND ek."RelatedTable" = fk."RelatedTable"
                          AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                          AND ek."DeleteAction" = fk."DeleteAction"
                          AND ek."UpdateAction" = fk."UpdateAction"
                          AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                          AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE')
         WHERE ek."Deferrable" <> fk."Deferrable"
            OR (fk."Deferrable" AND ek."InitiallyDeferred" <> fk."InitiallyDeferred");
    END IF;

    -- No-drop protection tier (#270): record check constraints that WOULD be dropped by absence -
    -- name gone from the product, per-table flag still honored - as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch, keeping the column-level-check (CK_<table>_<column>)
    -- exclusion so a column-owned check is never mis-attributed to the table-level pass.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture check constraints suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName", 'dropSuppressed'
          FROM temp_existing_checks ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_checks c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."CheckName" = c."Name"
                                AND (ec."Expression" = c."Expression"
                                     -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                     OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                          'expression', c."Expression", ec."Expression")))
            AND NOT EXISTS (SELECT 1
                              FROM temp_columns col
                              WHERE col."TableSchema" = ec."TableSchema"
                                AND col."TableName" = ec."TableName"
                                AND NULLIF(col."CheckExpression", '') IS NOT NULL
                                AND ec."CheckName" = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT)
            AND NOT EXISTS (SELECT 1
                              FROM temp_checks c2
                              WHERE ec."TableSchema" = c2."TableSchema"
                                AND ec."TableName" = c2."TableName"
                                AND ec."CheckName" = c2."Name")
            AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE);
    END IF;
    -- A changed check is replaced by MissingIndexesAndConstraintsQuench in one statement, so stored rows the new one
    -- refuses leave the old one in force. It is dropped here only when a column it reads changes type: ALTER COLUMN TYPE
    -- would check the old expression against the new type.
    DROP TABLE IF EXISTS temp_type_changing_checks;
    CREATE TEMPORARY TABLE temp_type_changing_checks AS
      SELECT DISTINCT ec."TableSchema", ec."TableName", con.conname AS "CheckName"
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_attribute att ON att.attrelid = to_regclass("SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName"))
                             AND att.attname = ec."ColumnName"
        JOIN pg_constraint con ON con.conrelid = att.attrelid AND con.contype = 'c' AND att.attnum = ANY (con.conkey)
       WHERE "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
         -- One the package does not declare has nothing to come back as: the engine carries it over, or refuses the change.
         AND (EXISTS (SELECT 1 FROM temp_checks d WHERE d."TableSchema" = ec."TableSchema" AND d."TableName" = ec."TableName" AND d."Name" = con.conname)
              OR EXISTS (SELECT 1 FROM temp_columns d WHERE d."TableSchema" = ec."TableSchema" AND d."TableName" = ec."TableName" AND NULLIF(d."CheckExpression", '') IS NOT NULL
                                                        AND con.conname = ('CK_' || d."TableName" || '_' || d."Name")::NAME));

    RAISE NOTICE 'Drop Modified or Removed Check Constraints';
    SELECT STRING_AGG('RAISE NOTICE ''  Check Constraint %.%.% modified or no longer in product'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."CheckName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."CheckName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_checks ec
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                         AND tt."Name" = ec."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_checks c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."CheckName" = c."Name"
                            -- NO INHERIT and, on a check, NOT ENFORCED are create-time state (PostgreSQL cannot alter a check's
                            -- enforceability): a change is a drop and re-create. Below 18 a check is always enforced, so a
                            -- declared false is the degrade, not a difference.
                            AND ec."NoInherit" = c."NoInherit"
                            AND (c."EnforcedDeclared" IS NULL OR ec."Enforced" = (c."Enforced" OR "SchemaSmith"."ServerVersionNum"() < 18))
                            AND (ec."Expression" = c."Expression"
                                 -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                 OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                      'expression', c."Expression", ec."Expression")))
        -- Column-level checks (CK_<table>_<column>) are owned by the column pass below, not the
        -- table-level CheckConstraints array; excluding them here prevents a phantom drop on every run.
        AND NOT EXISTS (SELECT 1
                          FROM temp_columns col
                          WHERE col."TableSchema" = ec."TableSchema"
                            AND col."TableName" = ec."TableName"
                            AND NULLIF(col."CheckExpression", '') IS NOT NULL
                            AND ec."CheckName" = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT)
        -- Split modified vs removed: a same-named check whose expression changed is dropped
        -- unconditionally (the create pass re-adds it); a check whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag.
        AND (EXISTS (SELECT 1 FROM temp_type_changing_checks tc
                       WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."CheckName" = ec."CheckName")
             OR (NOT EXISTS (SELECT 1
                               FROM temp_checks c2
                               WHERE ec."TableSchema" = c2."TableSchema"
                                 AND ec."TableName" = c2."TableName"
                                 AND ec."CheckName" = c2."Name")
                 AND p_DropCheckConstraintsRemovedFromProduct AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'constraint'/'dropped' (check) audit above; same predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName", 'wouldDrop'
          FROM temp_existing_checks ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_checks c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."CheckName" = c."Name"
                                AND (ec."Expression" = c."Expression"
                                     -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                     OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                          'expression', c."Expression", ec."Expression")))
            AND NOT EXISTS (SELECT 1
                              FROM temp_columns col
                              WHERE col."TableSchema" = ec."TableSchema"
                                AND col."TableName" = ec."TableName"
                                AND NULLIF(col."CheckExpression", '') IS NOT NULL
                                AND ec."CheckName" = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT)
            AND (EXISTS (SELECT 1 FROM temp_type_changing_checks tc
                           WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."CheckName" = ec."CheckName")
                 OR (NOT EXISTS (SELECT 1
                                   FROM temp_checks c2
                                   WHERE ec."TableSchema" = c2."TableSchema"
                                     AND ec."TableName" = c2."TableName"
                                     AND ec."CheckName" = c2."Name")
                     AND p_DropCheckConstraintsRemovedFromProduct AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE)));
    END IF;

    RAISE NOTICE 'Drop Modified Column Check Constraints';
    -- A column-check (CK_<table>_<column>) whose live, normalized definition differs from the desired
    -- CheckExpression is dropped here so the create pass re-adds it with the new expression. Reuses the
    -- SAME pg_get_constraintdef normalization (temp_existing_checks."Expression") as the table-level
    -- compare above, so an unchanged expression compares equal and is left untouched (idempotent).
    SELECT STRING_AGG('RAISE NOTICE ''  Column Check Constraint %.%.% modified'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."CheckName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."CheckName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_checks ec
      JOIN temp_columns col ON col."TableSchema" = ec."TableSchema"
                           AND col."TableName" = ec."TableName"
                           AND NULLIF(col."CheckExpression", '') IS NOT NULL
                           AND ec."CheckName" = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT
      WHERE ec."Expression" != col."CheckExpression"
        -- #242: the texts differ, but they always differ once the engine has rewritten the expression
        -- (starts_with(tag, 'a') comes back as starts_with(tag, 'a'::text)). Ask what was actually applied
        -- before calling it a change.
        AND NOT "SchemaSmith"."ExpressionMapUnchanged"(ec."TableSchema", ec."TableName", 'CHECK', ec."CheckName",
              'expression', col."CheckExpression", ec."Expression")
        -- Otherwise MissingIndexesAndConstraintsQuench replaces it in one statement.
        AND EXISTS (SELECT 1 FROM temp_type_changing_checks tc
                     WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."CheckName" = ec."CheckName");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    -- No-drop protection tier (#270): record statistics objects that WOULD be dropped by absence -
    -- name gone from the product, per-table flag still honored - as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch. Statistics are schema-scoped, so the object name follows the
    -- pass's own notice form (schema.statisticsName).
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture statistics suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'statistic', es."TableSchema" || '.' || es."StatisticsName", 'dropSuppressed'
          FROM temp_existing_statistics es
          JOIN temp_tables tt ON tt."Schema" = es."TableSchema"
                             AND tt."Name" = es."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_statistics ts
                              WHERE es."TableSchema" = ts."TableSchema"
                                AND es."TableName" = ts."TableName"
                                AND es."StatisticsName" = ts."Name"
                                AND es."Kind" = "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
                                AND es."StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns"))
            AND NOT EXISTS (SELECT 1
                              FROM temp_statistics ts2
                              WHERE es."TableSchema" = ts2."TableSchema"
                                AND es."TableName" = ts2."TableName"
                                AND es."StatisticsName" = ts2."Name")
            AND COALESCE(tt."DropStatisticsRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Modified or Removed Statistics';
    SELECT STRING_AGG('RAISE NOTICE ''  Statistics %.% modified or no longer in product'', ''' || REPLACE((es."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((es."StatisticsName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'DROP STATISTICS IF EXISTS ' || "SchemaSmith"."QuoteName"(es."StatisticsSchema") || '.' || "SchemaSmith"."QuoteName"(es."StatisticsName") || ' CASCADE;' || CHR(10) ||
                      -- Named as the create pass names it, so a changed statistic previews as a drop and a create of one object.
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''statistic'', ''' || REPLACE((es."TableSchema" || '.' || es."TableName" || '.' || es."StatisticsName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_statistics es
      JOIN temp_tables tt ON tt."Schema" = es."TableSchema"
                         AND tt."Name" = es."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_statistics ts
                          WHERE es."TableSchema" = ts."TableSchema"
                            AND es."TableName" = ts."TableName"
                            AND es."StatisticsName" = ts."Name"
                            AND es."Kind" = "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
                            AND es."StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns"))
        -- Split modified vs removed: a same-named statistics object whose definition changed is
        -- dropped unconditionally (the create pass re-adds it); one whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag + per-table tightening.
        AND (EXISTS (SELECT 1
                       FROM temp_statistics ts2
                       WHERE es."TableSchema" = ts2."TableSchema"
                         AND es."TableName" = ts2."TableName"
                         AND es."StatisticsName" = ts2."Name")
             OR (p_DropStatisticsRemovedFromProduct AND COALESCE(tt."DropStatisticsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    -- No-drop protection tier (#270): record exclude constraints that WOULD be dropped by absence -
    -- name gone from the product, per-table flag still honored - as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch. Object name follows the pass's own notice form
    -- (schema.table.excludeName), ObjectType 'constraint'.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture exclude constraints suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ExcludeName", 'dropSuppressed'
          FROM temp_existing_excludes ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_excludes c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."ExcludeName" = c."Name"
                                AND (ec."AccessMethod" = c."AccessMethod" OR c."AccessMethod" = '')
                                AND ec."ExcludeColumns" = "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns")
                                AND ec."IncludeColumns" = "SchemaSmith"."NormalizeIndexColumnList"(c."IncludeColumns")
                                AND ec."StorageParameters" = c."StorageParameters"
                                AND ec."FilterExpression" = c."FilterExpression"
                                AND ec."Deferrable" = c."Deferrable"
                                AND ec."InitiallyDeferred" = c."InitiallyDeferred")
            AND NOT EXISTS (SELECT 1
                              FROM temp_excludes c2
                              WHERE ec."TableSchema" = c2."TableSchema"
                                AND ec."TableName" = c2."TableName"
                                AND ec."ExcludeName" = c2."Name")
            AND COALESCE(tt."DropExcludeConstraintsRemovedFromProduct", TRUE);
    END IF;
    -- A changed exclusion constraint is replaced by MissingIndexesAndConstraintsQuench, dropped and added in that step's
    -- transaction, so rows the declared one refuses leave the old one in force; it is recorded with the unique indexes
    -- that step replaces (SchemaSmith.PendingIndexSwaps) below. It is dropped here only when a column it reads changes type.
    DROP TABLE IF EXISTS temp_type_changing_excludes;
    CREATE TEMPORARY TABLE temp_type_changing_excludes AS
      SELECT DISTINCT ec."TableSchema", ec."TableName", con.conname AS "ExcludeName"
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_attribute att ON att.attrelid = to_regclass("SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName"))
                             AND att.attname = ec."ColumnName"
        JOIN pg_constraint con ON con.conrelid = att.attrelid AND con.contype = 'x' AND att.attnum = ANY (con.conkey)
       WHERE "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
         -- One the package does not declare has nothing to come back as: the engine carries it over, or refuses the change.
         AND EXISTS (SELECT 1 FROM temp_excludes d WHERE d."TableSchema" = ec."TableSchema" AND d."TableName" = ec."TableName" AND d."Name" = con.conname);
    DROP TABLE IF EXISTS temp_changed_excludes;
    CREATE TEMPORARY TABLE temp_changed_excludes AS
      SELECT ec."TableSchema", ec."TableName", ec."ExcludeName"
        FROM temp_existing_excludes ec
       WHERE EXISTS (SELECT 1 FROM temp_excludes c2
                      WHERE c2."TableSchema" = ec."TableSchema" AND c2."TableName" = ec."TableName" AND c2."Name" = ec."ExcludeName")
         AND NOT EXISTS (SELECT 1 FROM temp_type_changing_excludes tc
                          WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."ExcludeName" = ec."ExcludeName")
         AND NOT EXISTS (SELECT 1
                          FROM temp_excludes c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."ExcludeName" = c."Name"
                            AND (ec."AccessMethod" = c."AccessMethod" OR c."AccessMethod" = '')
                            AND ec."ExcludeColumns" = "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns")
                            AND ec."IncludeColumns" = "SchemaSmith"."NormalizeIndexColumnList"(c."IncludeColumns")
                            AND ec."StorageParameters" = c."StorageParameters"
                            AND ec."FilterExpression" = c."FilterExpression"
                            AND ec."Deferrable" = c."Deferrable"
                            AND ec."InitiallyDeferred" = c."InitiallyDeferred");

    RAISE NOTICE 'Drop Modified or Removed Exclude Constraints';
    SELECT STRING_AGG('RAISE NOTICE ''  Exclude Constraint %.%.% modified or no longer in product'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."ExcludeName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ExcludeName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ExcludeName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_excludes ec
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                         AND tt."Name" = ec."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_excludes c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."ExcludeName" = c."Name"
                            AND (ec."AccessMethod" = c."AccessMethod" OR c."AccessMethod" = '')
                            AND ec."ExcludeColumns" = "SchemaSmith"."ExcludeKeysDeclared"(c."TableSchema", c."TableName", c."AccessMethod", c."ExcludeColumns")
                            AND ec."IncludeColumns" = "SchemaSmith"."NormalizeIndexColumnList"(c."IncludeColumns")
                            AND ec."StorageParameters" = c."StorageParameters"
                            AND ec."FilterExpression" = c."FilterExpression"
                            AND ec."Deferrable" = c."Deferrable"
                            AND ec."InitiallyDeferred" = c."InitiallyDeferred")
        -- Split modified vs removed: a same-named exclude constraint whose definition changed is
        -- dropped unconditionally (the create pass re-adds it); one whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag + per-table tightening.
        AND (EXISTS (SELECT 1 FROM temp_type_changing_excludes tc
                      WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."ExcludeName" = ec."ExcludeName")
             OR (NOT EXISTS (SELECT 1
                               FROM temp_excludes c2
                               WHERE ec."TableSchema" = c2."TableSchema"
                                 AND ec."TableName" = c2."TableName"
                                 AND ec."ExcludeName" = c2."Name")
                 AND p_DropExcludeConstraintsRemovedFromProduct AND COALESCE(tt."DropExcludeConstraintsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    RAISE NOTICE 'Handle Renamed Indexes And Unique Constraints';
    -- The rename pairs are materialised, not just rendered to SQL: the drop election below starts from the
    -- PRE-rename snapshot, where a renamed index still carries its old name and is absent from the package --
    -- so without excluding these it was elected as unknown (or removed) and the deploy logged dropping it
    -- right after renaming it.
    DROP TABLE IF EXISTS temp_index_renames;
    CREATE TEMPORARY TABLE temp_index_renames AS
      SELECT ei."TableSchema", ei."TableName", ei."IndexName" AS "OldName", i."Name" AS "NewName",
             ei."PrimaryKey", ei."UniqueConstraint"
      FROM temp_existing_indexes ei
      JOIN temp_indexes i ON i."TableSchema" = ei."TableSchema"
                         AND i."TableName" = ei."TableName"
                         AND i."Name" != ei."IndexName"
                         -- The declared lists are compared through NormalizeIndexColumnList: the snapshot reads
                         -- columns back unquoted with only non-default sort options, so "status" or status ASC
                         -- never matched and the index was rebuilt on every deploy.
                         AND ("SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") = ei."IndexColumns"
                              -- Keyed on the OLD name, as the predicate is below: the snapshot substitution matches by name.
                              OR "SchemaSmith"."ExpressionMapUnchanged"(ei."TableSchema", ei."TableName", 'INDEX', ei."IndexName", 'keys',
                                   "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns"), ei."IndexColumns"))
                         AND "SchemaSmith"."NormalizeIndexColumnList"(i."IncludeColumns") = COALESCE(ei."IncludeColumns", '')
                         -- #285: a PRIMARY KEY is unique in the catalog whether or not the package
                         -- says so, so a naturally-authored PK (PrimaryKey: true, no Unique) failed
                         -- this join and a RENAME fell through to drop+recreate. Same disjunction the
                         -- modified-index detection already uses.
                         AND (COALESCE(i."Unique", FALSE) OR COALESCE(i."PrimaryKey", FALSE)
                              OR COALESCE(i."UniqueConstraint", FALSE)) = ei."Unique"
                         AND COALESCE(i."UniqueConstraint", FALSE) = ei."UniqueConstraint"
                         AND COALESCE(i."PrimaryKey", FALSE) = ei."PrimaryKey"
                         -- #242: a rename pairs the declared index with a live one under its OLD name, so the
                         -- snapshot substitution above (which matches by name) cannot reach it. Ask the mapping,
                         -- keyed on the old name, whether the declared predicate produced the live one.
                         AND (COALESCE(i."FilterExpression", '') = COALESCE(ei."FilterExpression", '')
                              OR "SchemaSmith"."ExpressionMapUnchanged"(ei."TableSchema", ei."TableName", 'INDEX',
                                   ei."IndexName", 'filter', i."FilterExpression", COALESCE(ei."FilterExpression", '')))
                         AND COALESCE(i."AccessMethod", 'btree') = COALESCE(ei."AccessMethod", 'btree')
                         AND COALESCE(i."NullsNotDistinct", false) = COALESCE(ei."NullsNotDistinct", false)
                         AND COALESCE(i."WithoutOverlaps", false) = COALESCE(ei."WithoutOverlaps", false)
                         AND COALESCE(i."Deferrable", false) = COALESCE(ei."Deferrable", false)
                         AND COALESCE(i."InitiallyDeferred", false) = COALESCE(ei."InitiallyDeferred", false)
                         AND COALESCE(i."StorageParameters", '') = COALESCE(ei."StorageParameters", '')
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_indexes i
                          WHERE i."TableSchema" = ei."TableSchema"
                            AND i."TableName" = ei."TableName"
                            AND i."Name" = ei."IndexName")
        -- The declared index exists already, so the one like it is a removed index, not its old name.
        AND NOT EXISTS (SELECT 1
                          FROM temp_existing_indexes live
                          WHERE live."TableSchema" = ei."TableSchema"
                            AND live."TableName" = ei."TableName"
                            AND live."IndexName" = i."Name");
    -- Indexes alike in all but name pair every old name with every new one. The first old name takes the first new one,
    -- and so on; what is left over is dropped or created. The last two leave one pair for a name whatever matched it.
    DELETE FROM temp_index_renames rn
      USING (SELECT r.ctid AS id,
                    ROW_NUMBER() OVER (PARTITION BY r."TableSchema", r."TableName", r."NewName" ORDER BY r."OldName") AS nth_old,
                    ROW_NUMBER() OVER (PARTITION BY r."TableSchema", r."TableName", r."OldName" ORDER BY r."NewName") AS nth_new
               FROM temp_index_renames r) p
     WHERE rn.ctid = p.id AND p.nth_old <> p.nth_new;
    DELETE FROM temp_index_renames rn
      USING temp_index_renames o
     WHERE o."TableSchema" = rn."TableSchema" AND o."TableName" = rn."TableName" AND o."NewName" = rn."NewName" AND o."OldName" < rn."OldName";
    DELETE FROM temp_index_renames rn
      USING temp_index_renames o
     WHERE o."TableSchema" = rn."TableSchema" AND o."TableName" = rn."TableName" AND o."OldName" = rn."OldName" AND o."NewName" < rn."NewName";
    -- Index names are one to a schema, so a renamed table's index can take the name its neighbour's index gives up.
    DROP TABLE IF EXISTS temp_rename_plan;
    CREATE TEMPORARY TABLE temp_rename_plan AS
      SELECT rn."TableSchema"::TEXT AS "Schema", ''::TEXT AS "TableName", rn."OldName"::TEXT AS "OldName", rn."NewName"::TEXT AS "Name",
             to_regclass("SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."NewName")) IS NOT NULL AS "NameLive", NULL::INT AS "Pass"
        FROM temp_index_renames rn;
    CALL "SchemaSmith"."OrderRenames"();
    SELECT STRING_AGG('RAISE NOTICE ''  Renaming % %.%.% to %'', ''' || REPLACE((CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'Constraint' ELSE 'Index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."OldName")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."NewName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      CASE WHEN NOT (rn."PrimaryKey" OR rn."UniqueConstraint")
                           THEN 'ALTER INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';'
                           ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."TableName") || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(rn."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';' END, CHR(10)
                      ORDER BY (SELECT r."Pass" FROM temp_rename_plan r WHERE r."Schema" = rn."TableSchema" AND r."OldName" = rn."OldName"), rn."TableSchema", rn."TableName", rn."OldName")
      INTO sql_script
      FROM temp_index_renames rn;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
      SELECT pg_backend_pid(), CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'constraint' ELSE 'index' END,
             rn."TableSchema" || '.' || rn."TableName" || '.' || rn."NewName", CASE WHEN p_WhatIf THEN 'wouldRename' ELSE 'renamed' END,
             rn."TableSchema" || '.' || rn."TableName" || '.' || rn."OldName"
        FROM temp_index_renames rn;
    -- #781: a preview only prints the renames, so the later passes would find the index under its old name and plan an
    -- add. Under WhatIf the declaration takes the name the index has, as it has the declared one after a deploy.
    IF p_WhatIf THEN
      UPDATE temp_indexes i SET "Name" = rn."OldName"
        FROM temp_index_renames rn
       WHERE rn."TableSchema" = i."TableSchema" AND rn."TableName" = i."TableName" AND rn."NewName" = i."Name";
    END IF;

    RAISE NOTICE 'Identify Unknown, Removed, and Modified Indexes to Drop';
    DROP TABLE IF EXISTS temp_indexes_to_drop;
    CREATE TEMPORARY TABLE temp_indexes_to_drop AS
      SELECT ei."TableSchema",
             ei."TableName",
             ei."IndexName",
             ei."PrimaryKey" OR ei."UniqueConstraint" AS "IsConstraint",
             FALSE AS "Online"
        FROM temp_existing_indexes ei
        WHERE NOT EXISTS (SELECT 1 FROM temp_index_renames rn
                          WHERE rn."TableSchema" = ei."TableSchema" AND rn."TableName" = ei."TableName"
                            AND rn."OldName" = ei."IndexName")
          AND ((p_DropUnknownIndexes 
           AND NOT EXISTS (SELECT 1 FROM temp_product_ownership tp WHERE tp."IndexName" = ei."IndexName" AND tp."Schema" = ei."TableSchema" AND tp."TableName" = ei."TableName") -- An index this product owns is DropIndexesRemovedFromProduct's, under the table's own setting
           AND NOT EXISTS (SELECT 1 -- Unknown Index
                            FROM temp_indexes i
                            WHERE i."TableSchema" = ei."TableSchema"
                              AND i."TableName" = ei."TableName"
                              AND i."Name" = ei."IndexName"))
           OR EXISTS (SELECT 1 -- Modified Index
                        FROM temp_indexes i
                        WHERE i."TableSchema" = ei."TableSchema"
                          AND i."TableName" = ei."TableName"
                          AND i."Name" = ei."IndexName"
                          AND ("SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") != ei."IndexColumns"
                            OR "SchemaSmith"."NormalizeIndexColumnList"(i."IncludeColumns") != COALESCE(ei."IncludeColumns", '')
                            OR (COALESCE(i."Unique", FALSE) OR COALESCE(i."PrimaryKey", FALSE) OR COALESCE(i."UniqueConstraint", FALSE)) != ei."Unique"
                            OR COALESCE(i."UniqueConstraint", FALSE) != ei."UniqueConstraint"
                            OR COALESCE(i."PrimaryKey", FALSE) != ei."PrimaryKey"
                            OR COALESCE(i."FilterExpression", '') != COALESCE(ei."FilterExpression", '')
                            OR COALESCE(i."AccessMethod", 'btree') != COALESCE(ei."AccessMethod", 'btree')
                            OR COALESCE(i."NullsNotDistinct", false) != COALESCE(ei."NullsNotDistinct", false)
                            OR COALESCE(i."WithoutOverlaps", false) != COALESCE(ei."WithoutOverlaps", false)
                            OR COALESCE(i."Deferrable", false) != COALESCE(ei."Deferrable", false)
                            OR COALESCE(i."InitiallyDeferred", false) != COALESCE(ei."InitiallyDeferred", false)
                            -- A storage-parameter change rebuilds the index (hnsw m and ivfflat lists cannot
                            -- be ALTERed in place), so it drops here and the missing-index pass recreates it.
                            OR COALESCE(i."StorageParameters", '') != COALESCE(ei."StorageParameters", '')
                            -- An invalid index (a failed CONCURRENTLY build) is present by name and used by nothing:
                            -- not the declared index, so it is dropped and the declared one created.
                            OR NOT ei."Valid"))
           OR (p_DropIndexesRemovedFromProduct -- Index Removed from Product Definition (gated)
               AND COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE)
               AND EXISTS (SELECT 1
                        FROM temp_product_ownership tp
                        WHERE tp."IndexName" = ei."IndexName"
                          AND tp."Schema" = ei."TableSchema"
                          AND tp."TableName" = ei."TableName"
                          AND NOT EXISTS (SELECT 1
                                            FROM temp_indexes i
                                            WHERE i."TableSchema" = ei."TableSchema"
                                              AND i."TableName" = ei."TableName"
                                              AND i."Name" = ei."IndexName"))));

    -- A partition's index attached to its parent's index belongs to that one ("cannot drop index ... because index ...
    -- requires it"), so it is never a drop candidate here, whatever the package says about the partition. One the package
    -- declares differently cannot be changed on the partition alone, so it is refused by name rather than left as it was.
    SELECT STRING_AGG(d."TableSchema" || '.' || d."IndexName" || ' (attached to ' || pn.nspname || '.' || pc.relname || ')', ', '
                      ORDER BY d."TableSchema", d."IndexName")
      INTO attached_changed
      FROM temp_indexes_to_drop d
      JOIN pg_catalog.pg_namespace n ON n.nspname = d."TableSchema"
      JOIN pg_catalog.pg_class ic ON ic.relnamespace = n.oid AND ic.relname = d."IndexName" AND ic.relkind = 'i'
      JOIN pg_catalog.pg_inherits ih ON ih.inhrelid = ic.oid
      JOIN pg_catalog.pg_class pc ON pc.oid = ih.inhparent
      JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
     WHERE EXISTS (SELECT 1 FROM temp_indexes i
                    WHERE i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND i."Name" = d."IndexName");
    IF attached_changed IS NOT NULL THEN
      RAISE EXCEPTION 'A partition''s index that belongs to its parent''s index is declared differently: %. It can change only through the parent''s index: change the parent''s declaration, or declare the partition''s as it is.',
        attached_changed;
    END IF;

    DELETE FROM temp_indexes_to_drop d
      WHERE EXISTS (SELECT 1 FROM pg_catalog.pg_inherits ih
                      JOIN pg_catalog.pg_class ic ON ic.oid = ih.inhrelid
                      JOIN pg_catalog.pg_namespace n ON n.oid = ic.relnamespace
                     WHERE n.nspname = d."TableSchema" AND ic.relname = d."IndexName" AND ic.relkind = 'i');

    -- No-drop protection tier (#270): under protected mode the caller forces p_DropUnknownIndexes and
    -- p_DropIndexesRemovedFromProduct to FALSE, so the by-absence branches of temp_indexes_to_drop above
    -- stay empty and the drop pass below skips them. Record the indexes that WOULD be dropped by absence
    -- -- unknown/out-of-band, and product-owned indexes removed from the definition with the per-table
    -- cascade tightening still honored -- as 'dropSuppressed'. Same by-absence predicates as those branches
    -- minus the env gates; the modified branch is not by-absence and is never suppressed, so it is
    -- excluded. ObjectName/ObjectType mirror the drop pass's 'dropped' index audit form.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture indexes suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(),
               CASE WHEN ei."PrimaryKey" OR ei."UniqueConstraint" THEN 'constraint' ELSE 'index' END,
               ei."TableSchema" || '.' || ei."TableName" || '.' || ei."IndexName",
               'dropSuppressed'
          FROM temp_existing_indexes ei
          WHERE NOT EXISTS (SELECT 1 FROM temp_index_renames rn
                          WHERE rn."TableSchema" = ei."TableSchema" AND rn."TableName" = ei."TableName"
                            AND rn."OldName" = ei."IndexName")
            AND ((NOT EXISTS (SELECT 1 FROM temp_product_ownership tp WHERE tp."IndexName" = ei."IndexName" AND tp."Schema" = ei."TableSchema" AND tp."TableName" = ei."TableName") -- An index this product owns is DropIndexesRemovedFromProduct's, under the table's own setting
                  AND NOT EXISTS (SELECT 1 -- Unknown Index (minus the p_DropUnknownIndexes gate)
                              FROM temp_indexes i
                              WHERE i."TableSchema" = ei."TableSchema"
                                AND i."TableName" = ei."TableName"
                                AND i."Name" = ei."IndexName"))
             OR (COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE) -- Index Removed from Product (minus the p_DropIndexesRemovedFromProduct gate; per-table opt-out kept)
                 AND EXISTS (SELECT 1
                               FROM temp_product_ownership tp
                               WHERE tp."IndexName" = ei."IndexName"
                                 AND tp."Schema" = ei."TableSchema"
                                 AND tp."TableName" = ei."TableName")
                 AND NOT EXISTS (SELECT 1
                                   FROM temp_indexes i
                                   WHERE i."TableSchema" = ei."TableSchema"
                                     AND i."TableName" = ei."TableName"
                                     AND i."Name" = ei."IndexName")));
    END IF;

    -- A foreign key this deploy will not re-create references an index it would drop or change. Dropping a constraint
    -- CASCADE took the key with it for good, and a plain unique index a key references cannot be dropped at all, so the
    -- index is kept as it is.
    DROP TABLE IF EXISTS temp_indexes_kept_for_fks;
    CREATE TEMPORARY TABLE temp_indexes_kept_for_fks AS
      SELECT DISTINCT ti."TableSchema", ti."TableName", ti."IndexName",
             fkn.nspname || '.' || fkr.relname || '.' || fkc.conname AS "KeyName"
        FROM temp_indexes_to_drop ti
        JOIN pg_namespace icn ON icn.nspname = ti."TableSchema"
        JOIN pg_class ic ON ic.relnamespace = icn.oid AND ic.relname = ti."IndexName" AND ic.relkind IN ('i', 'I')
        JOIN pg_constraint fkc ON fkc.contype = 'f' AND fkc.conindid = ic.oid
        JOIN pg_class fkr ON fkr.oid = fkc.conrelid
        JOIN pg_namespace fkn ON fkn.oid = fkr.relnamespace
        WHERE TRUE
          -- A key the package declares is dropped with the constraint and put back by ForeignKeyQuench.
          AND NOT EXISTS (SELECT 1 FROM temp_fks f
                          WHERE f."TableSchema" = fkn.nspname AND f."TableName" = fkr.relname AND f."Name" = fkc.conname)
          -- In a preview, one an earlier pass has listed as dropped.
          AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" ca
                           WHERE p_WhatIf AND ca."SessionId" = pg_backend_pid() AND ca."ActionType" = 'wouldDrop'
                             AND ca."ObjectType" = 'foreignKey' AND ca."ObjectName" = fkn.nspname || '.' || fkr.relname || '.' || fkc.conname);
    SELECT STRING_AGG('RAISE WARNING ''  WARNING: Kept ' || REPLACE(k."TableSchema" || '.' || k."TableName" || '.' || k."IndexName", '''', '''''') ||
                      ' as it is: foreign key ' || REPLACE(k."KeyName", '''', '''''') || ' references it'';', CHR(10))
      INTO sql_script
      FROM temp_indexes_kept_for_fks k
      -- One over a column the package removes is not kept: it goes with the column, further down, and is named there.
     WHERE NOT EXISTS (SELECT 1
                         FROM temp_tables tt
                         JOIN pg_index i ON i.indexrelid = to_regclass(QUOTE_IDENT(k."TableSchema") || '.' || QUOTE_IDENT(k."IndexName"))
                         JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey::INT2[])
                        WHERE tt."Schema" = k."TableSchema" AND tt."Name" = k."TableName"
                          AND p_DropColumnsRemovedFromProduct AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE)
                          AND NOT EXISTS (SELECT 1 FROM temp_columns c
                                           WHERE c."TableSchema" = k."TableSchema" AND c."TableName" = k."TableName" AND c."Name" = a.attname));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    DELETE FROM temp_indexes_to_drop ti
      USING temp_indexes_kept_for_fks k
      WHERE k."TableSchema" = ti."TableSchema" AND k."TableName" = ti."TableName" AND k."IndexName" = ti."IndexName";
    DROP TABLE IF EXISTS temp_indexes_kept_for_fks;

    -- A changed index declared unique is replaced by MissingIndexesAndConstraintsQuench, dropped and built in that step's
    -- transaction, so rows the declared one refuses leave the old one in force. It is recorded in a table, not the session,
    -- because a resumed deploy starts at that step; an online one is built there under a scratch name and swapped in. A
    -- primary key is replaced the same way: the table never has two, and never none.
    INSERT INTO temp_pending_index_swaps ("Schema", "TableName", "IndexName")
      SELECT DISTINCT d."TableSchema", d."TableName", d."IndexName"
        FROM temp_indexes_to_drop d
        JOIN temp_existing_indexes ei ON ei."TableSchema" = d."TableSchema" AND ei."TableName" = d."TableName" AND ei."IndexName" = d."IndexName"
        JOIN temp_indexes i ON i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND i."Name" = d."IndexName"
       WHERE ei."Valid"
         AND (COALESCE(i."Unique", FALSE) OR COALESCE(i."UniqueConstraint", FALSE) OR COALESCE(i."PrimaryKey", FALSE))
         -- One that reads a column whose type or collation changes is dropped here, as a changed foreign key or exclusion
         -- constraint is: the column's change rebuilds the old index, and its operator class or predicate may not fit the
         -- new type.
         AND NOT EXISTS (SELECT 1
                           FROM temp_existing_columns tec
                           JOIN temp_columns tcol ON tcol."TableSchema" = tec."TableSchema" AND tcol."TableName" = tec."TableName" AND tcol."Name" = tec."ColumnName"
                           JOIN pg_index xi ON xi.indexrelid = to_regclass("SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."IndexName"))
                           JOIN pg_attribute xa ON xa.attrelid = xi.indrelid AND xa.attname = tec."ColumnName"
                          WHERE tec."TableSchema" = d."TableSchema" AND tec."TableName" = d."TableName"
                            AND (xa.attnum = ANY (xi.indkey)
                                 OR EXISTS (SELECT 1 FROM pg_depend dp
                                             WHERE dp.classid = 'pg_class'::regclass AND dp.objid = xi.indexrelid
                                               AND dp.refclassid = 'pg_class'::regclass AND dp.refobjid = xi.indrelid AND dp.refobjsubid = xa.attnum))
                            AND ("SchemaSmith"."DataTypeKey"(tcol."DataType") != "SchemaSmith"."DataTypeKey"(tec."DataType")
                                 OR COALESCE(tcol."Collation", '') != COALESCE(tec."Collation", '')));
    -- A primary key the package declares under another name (a different key, not a rename) is replaced the same way: the
    -- keys step drops it in the transaction that adds the declared one, rather than this step dropping it first.
    INSERT INTO temp_pending_index_swaps ("Schema", "TableName", "IndexName")
      SELECT DISTINCT d."TableSchema", d."TableName", d."IndexName"
        FROM temp_indexes_to_drop d
        JOIN temp_existing_indexes ei ON ei."TableSchema" = d."TableSchema" AND ei."TableName" = d."TableName" AND ei."IndexName" = d."IndexName"
       WHERE ei."Valid" AND ei."PrimaryKey"
         AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                          WHERE i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND i."Name" = d."IndexName")
         AND EXISTS (SELECT 1 FROM temp_indexes i
                      WHERE i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND COALESCE(i."PrimaryKey", FALSE));
    INSERT INTO temp_pending_index_swaps ("Schema", "TableName", "IndexName")
      SELECT DISTINCT x."TableSchema", x."TableName", x."ExcludeName"
        FROM temp_changed_excludes x;
    DELETE FROM temp_indexes_to_drop d
     USING temp_pending_index_swaps ps
     WHERE ps."Schema" = d."TableSchema" AND ps."TableName" = d."TableName" AND ps."IndexName" = d."IndexName";
    -- A preview keeps its list in the session: it needs no right to write the table a deploy records it in.
    IF NOT p_WhatIf THEN
      DELETE FROM "SchemaSmith"."PendingIndexSwaps" ps
       USING temp_tables tt
       WHERE ps."Schema" = tt."Schema" AND ps."TableName" = tt."Name";
      INSERT INTO "SchemaSmith"."PendingIndexSwaps" ("Schema", "TableName", "IndexName")
        SELECT "Schema", "TableName", "IndexName" FROM temp_pending_index_swaps;
    END IF;

    -- Name the invalid ones: the drop below reads like any other, and the reason is the engine's, not the package's.
    SELECT STRING_AGG('RAISE WARNING ''  WARNING: ' || REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName", '''', '''''') ||
                      ' is marked invalid by the engine (a CREATE INDEX CONCURRENTLY that did not finish); it is dropped and the declared index created'';', CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      JOIN temp_existing_indexes ei ON ei."TableSchema" = ti."TableSchema" AND ei."TableName" = ti."TableName" AND ei."IndexName" = ti."IndexName"
      WHERE NOT ei."Valid";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);

    -- The columns and foreign keys as they stand, for what is put back at the end of this step. temp_existing_columns loses
    -- its row for a column dropped below, and a key's or a column's drop takes foreign keys along (CASCADE).
    DROP TABLE IF EXISTS temp_columns_before;
    CREATE TEMPORARY TABLE temp_columns_before AS
      SELECT "TableSchema", "TableName", "ColumnName" FROM temp_existing_columns;
    DROP TABLE IF EXISTS temp_foreign_keys_before;
    CREATE TEMPORARY TABLE temp_foreign_keys_before AS
      SELECT DISTINCT cn.nspname::TEXT AS "ChildSchema", cc.relname::TEXT AS "ChildTable", fk.conname::TEXT AS "Name", pg_get_constraintdef(fk.oid) AS "Definition",
             fk.conrelid::BIGINT AS "ChildOid", fk.confrelid::BIGINT AS "ParentOid",
             (SELECT ARRAY_AGG(a.attname::TEXT) FROM pg_attribute a WHERE a.attrelid = fk.conrelid AND a.attnum = ANY (fk.conkey)) AS "ChildColumns",
             (SELECT ARRAY_AGG(a.attname::TEXT ORDER BY a.attname::TEXT COLLATE "C") FROM pg_attribute a WHERE a.attrelid = fk.confrelid AND a.attnum = ANY (fk.confkey)) AS "ParentColumns"
        FROM temp_tables t
        JOIN pg_constraint fk ON to_regclass("SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name")) IN (fk.conrelid, fk.confrelid)
        JOIN pg_class cc ON cc.oid = fk.conrelid
        JOIN pg_namespace cn ON cn.oid = cc.relnamespace
       WHERE fk.contype = 'f' AND fk.conparentid = 0;

    RAISE NOTICE 'Drop Unknown, Removed, and Modified Indexes';
    -- OnlineApply: an index the package no longer declares is dropped CONCURRENTLY after this procedure. A changed one
    -- is dropped here, because the missing-index pass builds it again only once it is gone.
    UPDATE temp_indexes_to_drop ti
       SET "Online" = TRUE
     WHERE NOT ti."IsConstraint"
       AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                        WHERE i."TableSchema" = ti."TableSchema" AND i."TableName" = ti."TableName" AND i."Name" = ti."IndexName")
       AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName", 'index') = 'online';
    SELECT STRING_AGG(CASE WHEN ti."Online"
                           THEN 'RAISE NOTICE ''  Dropping Index %.%.% (online, after this pass)'', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."IndexName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                CASE WHEN p_WhatIf THEN d."Statement"
                                     ELSE 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' concurrently') || ', ' ||
                                          quote_literal(d."Statement") || ', NULL, ' ||
                                          quote_literal('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''index'', ''' ||
                                                        REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName")::TEXT, '''', '''''') || ''', ''dropped'', ''online'');') || ');' END
                           ELSE 'RAISE NOTICE ''  Dropping % %.%.%'', ''' || REPLACE((CASE WHEN "IsConstraint" THEN 'Constraint' ELSE 'Index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."IndexName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                CASE WHEN "IsConstraint"
                                     THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."IndexName") || ' CASCADE;'
                                     ELSE 'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' END || CHR(10) ||
                                'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE((CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName")::TEXT, '''', '''''') || ''', ''dropped'');'
                      END, CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      CROSS JOIN LATERAL (SELECT 'DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' AS "Statement") d;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'index'/'constraint' 'dropped' audit above; same source.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
        SELECT pg_backend_pid(), CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END,
               ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName", 'wouldDrop',
               CASE WHEN ti."Online" THEN 'online' END
          FROM temp_indexes_to_drop ti;
    END IF;

    -- Every drop has run, so a declared index or constraint missing now is one this deploy builds.
    CALL "SchemaSmith"."RefuseUnmetOnlineRequire"(p_OnlineApply, p_WhatIf, FALSE);

    -- No-drop protection tier (#270): the column drop pass below is gated inline by
    -- p_DropColumnsRemovedFromProduct (forced FALSE in protected mode), so it drops nothing. Record
    -- the columns that WOULD be dropped by absence - gone from the product, per-table flag still
    -- honored - as 'dropSuppressed'. This is a straight by-absence pass (no modified branch).
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture columns suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'dropSuppressed'
          FROM temp_existing_columns ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_columns c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."ColumnName" = c."Name")
            AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
    END IF;
    -- The put-back below adds the generated column in this transaction. An expression the server does not accept yet, which
    -- may call a function a later script creates, is tried on an empty copy first; the column then stays until
    -- MissingIndexesAndConstraintsQuench replaces it, so a refusal there leaves it with its values (#929).
    DROP TABLE IF EXISTS temp_columns_to_replace_later;
    CREATE TEMPORARY TABLE temp_columns_to_replace_later ("TableSchema" TEXT, "TableName" TEXT, "ColumnName" TEXT);
    IF NOT p_WhatIf THEN
      FOR made_generated IN
        SELECT c."TableSchema", c."TableName", c."Name", "SchemaSmith"."DeclaredGeneratedColumnClause"(TO_JSONB(c)) AS "Clause"
          FROM temp_existing_columns ec
          JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
         WHERE ec."Generated" = 'NEVER' AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
           AND to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName")) IS NOT NULL
      LOOP
        BEGIN
          EXECUTE 'CREATE TEMPORARY TABLE temp_generated_trial (LIKE ' || "SchemaSmith"."QuoteName"(made_generated."TableSchema") || '.' || "SchemaSmith"."QuoteName"(made_generated."TableName") || ')';
          EXECUTE 'ALTER TABLE pg_temp.temp_generated_trial DROP COLUMN ' || "SchemaSmith"."QuoteName"(made_generated."Name");
          EXECUTE 'ALTER TABLE pg_temp.temp_generated_trial ' || made_generated."Clause";
          DROP TABLE pg_temp.temp_generated_trial;
        EXCEPTION WHEN OTHERS THEN
          RAISE NOTICE '  Column %.%.% stays as it is until the indexes and constraints step, because its expression is not accepted yet: %',
            made_generated."TableSchema", made_generated."TableName", made_generated."Name", SQLERRM;
          INSERT INTO temp_columns_to_replace_later VALUES (made_generated."TableSchema", made_generated."TableName", made_generated."Name");
        END;
      END LOOP;
    END IF;

    -- A generated column that reads a column changing type, or changes type itself, is dropped and put back.
    DROP TABLE IF EXISTS temp_generated_to_recreate;
    CREATE TEMPORARY TABLE temp_generated_to_recreate AS
      SELECT ec."TableSchema", ec."TableName", ec."ColumnName"
      FROM temp_existing_columns ec
      WHERE ec."Generated" = 'ALWAYS'
        AND EXISTS (SELECT 1
                      FROM temp_columns c
                      JOIN temp_existing_columns ec2 ON ec2."TableSchema" = c."TableSchema"
                                                    AND ec2."TableName" = c."TableName"
                                                    AND ec2."ColumnName" = c."Name"                                                    
                      WHERE c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND ((c."Name" = ec."ColumnName" AND "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType"))
                          OR (c."Name" = ec."ColumnName" AND ec."Virtual" AND c."GenerationExpression" = '')
                          OR (c."Name" != ec."ColumnName" AND ("SchemaSmith"."DataTypeKey"(ec2."DataType") != "SchemaSmith"."DataTypeKey"(c."DataType") OR COALESCE(ec2."Collation", '') != COALESCE(c."Collation", '')) AND EXISTS (SELECT 1  -- the generated column reads c, by the catalog's own record; a substring matched any name inside another
                                         FROM pg_attrdef ad
                                         JOIN pg_attribute ga ON ga.attrelid = ad.adrelid AND ga.attnum = ad.adnum
                                         -- PostgreSQL 15 records the expression's dependency against the default; 12 to 14 against the generated column itself.
                                         JOIN pg_depend dp ON ((dp.classid = 'pg_attrdef'::regclass AND dp.objid = ad.oid)
                                                               OR (dp.classid = 'pg_class'::regclass AND dp.objid = ad.adrelid AND dp.objsubid = ad.adnum))
                                                          AND dp.refclassid = 'pg_class'::regclass AND dp.refobjid = ad.adrelid
                                         JOIN pg_attribute ra ON ra.attrelid = dp.refobjid AND ra.attnum = dp.refobjsubid
                                        WHERE ad.adrelid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
                                          AND ga.attname = ec."ColumnName"
                                          AND ra.attname = c."Name"))))
         AND EXISTS (SELECT 1
                       FROM information_schema.columns ic
                       WHERE ic.table_schema = ec."TableSchema"
                         AND ic.table_name = ec."TableName"
                         AND ic.column_name = ec."ColumnName")
         AND EXISTS (SELECT 1 FROM temp_columns c
                      WHERE c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName");

    -- What reads a column that is about to change type, or to be dropped, for good or to be added again, comes down here by
    -- name: a type change is refused while it is there, and a drop would take it along without a word. Refused first for every such
    -- column, the ones left for the indexes and constraints step included; those keep their readers until that step.
    DROP TABLE IF EXISTS temp_columns_removed;
    CREATE TEMPORARY TABLE temp_columns_removed AS
      SELECT ec."TableSchema", ec."TableName", ec."ColumnName"
        FROM temp_existing_columns ec
        JOIN temp_tables tt ON tt."Schema" = ec."TableSchema" AND tt."Name" = ec."TableName"
       WHERE NOT EXISTS (SELECT 1 FROM temp_columns c
                          WHERE ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name")
         AND p_DropColumnsRemovedFromProduct
         AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
    DROP TABLE IF EXISTS temp_columns_coming_off;
    CREATE TEMPORARY TABLE temp_columns_coming_off AS
      SELECT ec."TableSchema", ec."TableName", ec."ColumnName", FALSE AS "Removed"
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
       WHERE "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
          OR (ec."Generated" = 'NEVER' AND c."Generated" = 'ALWAYS')
          -- STORED <-> VIRTUAL, a changed expression below 17, and a column that stops being generated below 13: the passes below.
          OR ("SchemaSmith"."ServerVersionNum"() >= 18 AND ec."Generated" = 'ALWAYS' AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '' AND c."Virtual" <> ec."Virtual")
          OR ("SchemaSmith"."ServerVersionNum"() < 17 AND ec."Generated" = 'ALWAYS' AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '' AND c."GenerationExpression" <> COALESCE(ec."GenerationExpression", ''))
          OR ("SchemaSmith"."ServerVersionNum"() < 13 AND COALESCE(ec."GenerationExpression", '') <> '' AND (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = ''))
      UNION
      SELECT g."TableSchema", g."TableName", g."ColumnName", FALSE FROM temp_generated_to_recreate g
      UNION
      SELECT x."TableSchema", x."TableName", x."ColumnName", TRUE FROM temp_columns_removed x
      UNION
      -- A generated column that reads a removed one goes with it, and the add pass brings it back.
      SELECT ec."TableSchema", ec."TableName", ec."ColumnName", FALSE
        FROM temp_columns_removed x
        JOIN temp_existing_columns ec ON ec."TableSchema" = x."TableSchema" AND ec."TableName" = x."TableName" AND ec."Generated" = 'ALWAYS'
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_attribute ga ON ga.attrelid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName")) AND ga.attname = ec."ColumnName"
        JOIN pg_attrdef ad ON ad.adrelid = ga.attrelid AND ad.adnum = ga.attnum
        JOIN pg_attribute ra ON ra.attrelid = ga.attrelid AND ra.attname = x."ColumnName"
       WHERE EXISTS (SELECT 1 FROM pg_depend dp
                      WHERE dp.refclassid = 'pg_class'::regclass AND dp.refobjid = ga.attrelid AND dp.refobjsubid = ra.attnum
                        AND ((dp.classid = 'pg_attrdef'::regclass AND dp.objid = ad.oid) OR (dp.classid = 'pg_class'::regclass AND dp.objid = ga.attrelid AND dp.objsubid = ga.attnum)));
    CALL "SchemaSmith"."TakeDownColumnReaders"(TRUE, p_WhatIf);
    DELETE FROM temp_columns_coming_off o
     USING temp_columns_to_replace_later l
     WHERE l."TableSchema" = o."TableSchema" AND l."TableName" = o."TableName" AND l."ColumnName" = o."ColumnName";
    CALL "SchemaSmith"."TakeDownColumnReaders"(FALSE, p_WhatIf);

    RAISE NOTICE 'Drop Columns No Longer Part of The Product Definition';
    -- An index or another table's key over the column goes with it, declared or not, and is named here. A key of another
    -- table that the package does not declare is a protection this change is not about, so it gets a warning.
    DROP TABLE IF EXISTS temp_goes_with_a_column;
    CREATE TEMPORARY TABLE temp_goes_with_a_column AS
      SELECT g."Label", g."Kind", g."Schema", g."Table", g."Name", MIN(x."TableSchema" || '.' || x."TableName" || '.' || x."ColumnName") AS "Column",
             g."Kind" = 'foreignKey' AND NOT BOOL_OR(g."Schema" = x."TableSchema" AND g."Table" = x."TableName")
               AND NOT EXISTS (SELECT 1 FROM temp_fks f WHERE f."TableSchema" = g."Schema" AND f."TableName" = g."Table" AND f."Name" = g."Name") AS "Warn"
        FROM temp_columns_removed x
        JOIN pg_attribute a ON a.attrelid = to_regclass(QUOTE_IDENT(x."TableSchema") || '.' || QUOTE_IDENT(x."TableName")) AND a.attname = x."ColumnName" AND a.attnum > 0
        CROSS JOIN LATERAL (SELECT 'Index' AS "Label", 'index' AS "Kind", x."TableSchema" AS "Schema", x."TableName" AS "Table", ic.relname::TEXT AS "Name"
                              FROM pg_depend d JOIN pg_index i ON i.indexrelid = d.objid JOIN pg_class ic ON ic.oid = i.indexrelid
                             WHERE d.classid = 'pg_class'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid = a.attrelid AND d.refobjsubid = a.attnum
                            UNION
                            SELECT 'Foreign Key', 'foreignKey', cn.nspname::TEXT, cc.relname::TEXT, fk.conname::TEXT
                              FROM pg_constraint fk JOIN pg_class cc ON cc.oid = fk.conrelid JOIN pg_namespace cn ON cn.oid = cc.relnamespace
                             WHERE fk.contype = 'f' AND ((fk.conrelid = a.attrelid AND a.attnum = ANY (fk.conkey)) OR (fk.confrelid = a.attrelid AND a.attnum = ANY (fk.confkey)))) g
        -- A preview has listed the ones an earlier pass drops.
       WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" ca
                          WHERE p_WhatIf AND ca."SessionId" = pg_backend_pid() AND ca."ActionType" = 'wouldDrop'
                            AND ca."ObjectType" IN ('index', 'constraint', 'foreignKey') AND ca."ObjectName" = g."Schema" || '.' || g."Table" || '.' || g."Name")
       GROUP BY g."Label", g."Kind", g."Schema", g."Table", g."Name";
    SELECT STRING_AGG('RAISE WARNING ''  WARNING: Foreign key %.%.% goes with column %, which the package removes. The package does not declare the key, so nothing puts it back'', ' ||
                      QUOTE_LITERAL(w."Schema") || ', ' || QUOTE_LITERAL(w."Table") || ', ' || QUOTE_LITERAL(w."Name") || ', ' || QUOTE_LITERAL(w."Column") || ';', CHR(10))
      INTO sql_script
      FROM temp_goes_with_a_column w WHERE w."Warn";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    SELECT STRING_AGG(CASE WHEN g."Warn" THEN '' ELSE 'RAISE NOTICE ''  % %.%.% goes with a column no longer in product'', ' || QUOTE_LITERAL(g."Label") || ', ' || QUOTE_LITERAL(g."Schema") || ', ' || QUOTE_LITERAL(g."Table") || ', ' || QUOTE_LITERAL(g."Name") || ';' || CHR(10) END ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' || QUOTE_LITERAL(g."Kind") || ', ' ||
                      QUOTE_LITERAL(g."Schema" || '.' || g."Table" || '.' || g."Name") || ', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_goes_with_a_column g;
    DROP TABLE temp_goes_with_a_column;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    SELECT STRING_AGG('RAISE NOTICE ''  Column %.%.% no longer in product'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."ColumnName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_columns_removed ec;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'column'/'dropped' audit above; same source/predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'wouldDrop'
          FROM temp_columns_removed ec;
    END IF;

    RAISE NOTICE 'Fixup Any Modified Index Fill Factors';
    SELECT STRING_AGG('RAISE NOTICE ''  Modify Fillfactor for %.%'', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' SET (fillfactor = ' || ti."FillFactor" || ');' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE(CASE WHEN ei."PrimaryKey" OR ei."UniqueConstraint" THEN 'constraint' ELSE 'index' END, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
      INTO sql_script
      FROM temp_indexes ti
      JOIN temp_existing_indexes ei ON ei."TableSchema" = ti."TableSchema"
                                   AND ei."TableName" = ti."TableName"
                                   AND ei."IndexName" = ti."Name"
      JOIN pg_index idx ON idx.indrelid = ("SchemaSmith"."QuoteName"(ti."TableSchema") ||  '.' || "SchemaSmith"."QuoteName"(ti."TableName"))::regclass
      JOIN pg_class i ON i.oid = idx.indexrelid
                     AND i.relname = ti."Name"
      WHERE ti."UpdateFillFactor"
        AND ei."FillFactor" != ti."FillFactor"
        -- Positive gate, not a deny-list: an extension AM (e.g. pgvector's hnsw/ivfflat) can't be
        -- enumerated in advance, so allow-listing the AMs verified to accept fillfactor fails safe
        -- (skip the ALTER) instead of failing loud (PostgreSQL's "unrecognized parameter" error).
        AND COALESCE(ti."AccessMethod", 'btree') IN ('btree', 'gist', 'hash', 'spgist')
        -- An index left for the keys step to replace is built there with the declared fill factor.
        AND NOT EXISTS (SELECT 1 FROM temp_pending_index_swaps ps
                         WHERE ps."Schema" = ti."TableSchema" AND ps."TableName" = ti."TableName" AND ps."IndexName" = ti."Name")
        -- A preview leaves a modified index in place; the deploy has dropped it by now and the add pass builds it new.
        AND NOT (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                       WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                         AND a."ObjectType" IN ('index', 'constraint')
                                         AND a."ObjectName" = ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    RAISE NOTICE 'Drop Generated Columns Referencing Columns That Are Changing Data Type';
    SELECT STRING_AGG('RAISE NOTICE ''  Column %.%.% affected by type change'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."ColumnName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;' || CHR(10) ||
                      -- The create pass adds it back and records that, so the drop is recorded to pair with it.
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_generated_to_recreate ec;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    RAISE NOTICE 'Drop Columns Changing to Generated';
    SELECT STRING_AGG('RAISE NOTICE ''  Column %.%.% now generated'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."ColumnName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;', CHR(10))
    INTO sql_script
    FROM temp_existing_columns ec
    JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND c."Name" = ec."ColumnName"
                        AND c."Generated" = 'ALWAYS'
    WHERE ec."Generated" = 'NEVER'
      AND NOT EXISTS (SELECT 1 FROM temp_columns_to_replace_later l
                       WHERE l."TableSchema" = ec."TableSchema" AND l."TableName" = ec."TableName" AND l."ColumnName" = ec."ColumnName")
      AND EXISTS (SELECT 1
                  FROM information_schema.columns ic
                  WHERE ic.table_schema = ec."TableSchema"
                    AND ic.table_name = ec."TableName"
                    AND ic.column_name = ec."ColumnName");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- STORED <-> VIRTUAL has no ALTER, so the column is dropped here and the create pass adds it back as declared. A
    -- generated column holds nothing of its own, so nothing is lost. Only from 18: below it there is no VIRTUAL to keep,
    -- and the create pass skips a declared VIRTUAL there, so a drop would lose the column.
    IF "SchemaSmith"."ServerVersionNum"() >= 18 THEN
      RAISE NOTICE 'Drop Generated Columns Changing Between STORED and VIRTUAL';
      SELECT STRING_AGG('RAISE NOTICE ''  Column %.%.% becomes %'', ''' || REPLACE((ec."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ec."ColumnName")::TEXT, '''', '''''') || ''', ''' || REPLACE((CASE WHEN c."Virtual" THEN 'VIRTUAL' ELSE 'STORED' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || REPLACE((ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                           AND c."TableName" = ec."TableName"
                           AND c."Name" = ec."ColumnName"
                           AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
       WHERE ec."Generated" = 'ALWAYS'
         AND c."Virtual" <> ec."Virtual";
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'wouldDrop'
            FROM temp_existing_columns ec
            JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                               AND c."TableName" = ec."TableName"
                               AND c."Name" = ec."ColumnName"
                               AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
           WHERE ec."Generated" = 'ALWAYS'
             AND c."Virtual" <> ec."Virtual";
      END IF;
    END IF;

    DELETE FROM temp_existing_columns ec
      WHERE NOT EXISTS (SELECT 1
                          FROM information_schema.columns ic
                          WHERE ic.table_schema = ec."TableSchema"
                            AND ic.table_name = ec."TableName"
                            AND ic.column_name = ec."ColumnName")
         OR EXISTS (SELECT 1 FROM temp_columns_to_replace_later l
                     WHERE l."TableSchema" = ec."TableSchema" AND l."TableName" = ec."TableName" AND l."ColumnName" = ec."ColumnName");


    RAISE NOTICE 'Add New Physical Columns Switched From Generated';
    -- Adds back a declared plain column an earlier step here dropped, found as missing from the catalog. A preview drops
    -- nothing, so a column missing then is one the package adds new, which "Add New Physical Columns" already previewed.
    IF NOT p_WhatIf THEN
    SELECT STRING_AGG('RAISE NOTICE ''  Add new physical columns to %.% (%)'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''', ''' || REPLACE(((SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ')
                         FROM temp_columns tc
                         WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                           AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                           AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")))::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' ' ||
                      (SELECT STRING_AGG('ADD ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || tc."DataType" ||
                              "SchemaSmith"."CollateClause"(tc."Collation") ||
                              CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                              CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                              CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ')
                         FROM temp_columns tc
                         WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                           AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                           AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")) || ';', CHR(10))
      INTO sql_script
      FROM temp_tables tt
      WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
        AND EXISTS (SELECT 1
                      FROM temp_columns tc
                      WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                        AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                        AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    END IF;

    RAISE NOTICE 'Recreate Generated Columns With Changed Expression (PG < 17)';
    -- Sole handler for a generated-expression change on a generated column (status unchanged) on PG < 17.
    -- The re-add carries the FULL target definition (DataType, Collation, GENERATED ALWAYS AS (...) STORED,
    -- nullability) and applies non-default Storage/Compression on the freshly re-added column, so the column
    -- is fully converged after this pass - type/collation/nullability/storage/compression changes ride along
    -- here even when they changed alongside the expression. The "Alter Modified Columns" pass below excludes
    -- EXACTLY this column set via a matching NOT (...) guard.
    -- MUST match the "Alter Modified Columns" NOT (...) predicate below (Task A1 #296) - keep in lockstep.
    IF "SchemaSmith"."ServerVersionNum"() < 17 THEN
      SELECT STRING_AGG('RAISE NOTICE ''  Recreating generated column %.%.% (expression changed)'', ''' || REPLACE((c."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((c."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((c."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(c."Name") || ' CASCADE;' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ADD ' || "SchemaSmith"."QuoteName"(c."Name") || ' ' || c."DataType" ||
                        "SchemaSmith"."CollateClause"(c."Collation") ||
                        ' GENERATED ALWAYS AS (' || c."GenerationExpression" || ') STORED' ||
                        -- NOT NULL only when the package asked for it. An undeclared column's Nullable is the live
                        -- value, and re-emitting a NOT NULL an older version applied would fail the re-add -- after
                        -- the DROP -- whenever the new expression can yield NULL.
                        CASE WHEN c."Nullable" OR NOT c."NullableDeclared" THEN '' ELSE ' NOT NULL' END || ';' ||
                        -- Re-added column is at default storage/compression; carry over any non-default target so
                        -- a combined expression+storage/compression change fully converges in this single pass.
                        CASE WHEN COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != 'DEFAULT'
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || c."Storage" || ';'
                             ELSE '' END ||
                        CASE WHEN COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != 'DEFAULT' AND "SchemaSmith"."ServerVersionNum"() >= 14
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET COMPRESSION ' || c."Compression" || ';'
                             ELSE '' END, CHR(10))
        INTO sql_script
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                     AND ec."TableName" = c."TableName"
                                     AND ec."ColumnName" = c."Name"
        WHERE COALESCE(c."Generated", 'NEVER') != 'NEVER'
          AND COALESCE(c."GenerationExpression", '') != ''
          AND COALESCE(c."Generated", 'NEVER') = COALESCE(ec."Generated", 'NEVER')  -- generated status NOT changing - pure expression edit
          AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
          AND EXISTS (SELECT 1
                        FROM information_schema.columns ic
                        WHERE ic.table_schema = c."TableSchema"
                          AND ic.table_name = c."TableName"
                          AND ic.column_name = c."Name");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    END IF;

    -- Un-generate a column (target is no longer GENERATED) on PostgreSQL < 13, which lacks
    -- ALTER COLUMN ... DROP EXPRESSION. Drop and re-add the column as a plain column (decision: Paul,
    -- 2026-07-30 - achieve the un-generation on old PG; the previously-computed values are NOT preserved,
    -- unlike PG13+ in-place DROP EXPRESSION). Runs before the "Alter Modified Columns" pass, which excludes
    -- these columns (the re-add carries the full target definition - type/collation/nullability/default).
    IF "SchemaSmith"."ServerVersionNum"() < 13 THEN
      -- The lost values go on the record: 'fail' refuses before anything is dropped, 'warn' records a
      -- downgrade row per column, and the drop-and-re-add below runs.
      IF EXISTS (SELECT 1 FROM temp_columns c
                   JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
                  WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                    AND COALESCE(ec."GenerationExpression", '') != '') THEN
        IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' THEN
          RAISE EXCEPTION 'Turning a generated column into a plain one keeps its values from PostgreSQL 13 (DROP EXPRESSION); below that the column is dropped and re-added empty (detected major %); column(s): %',
            "SchemaSmith"."ServerVersionNum"(),
            (SELECT STRING_AGG(c."TableSchema" || '.' || c."TableName" || '.' || c."Name", ', ')
               FROM temp_columns c
               JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
              WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                AND COALESCE(ec."GenerationExpression", '') != '');
        END IF;
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'un-generated column, values not kept (PG13)',
                 c."TableSchema" || '.' || c."TableName" || '.' || c."Name", 'downgraded'
            FROM temp_columns c
            JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
           WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
             AND COALESCE(ec."GenerationExpression", '') != '';
      END IF;

      SELECT STRING_AGG('RAISE NOTICE ''  Un-generating column %.%.% (drop+re-add as plain; PG < 13 has no DROP EXPRESSION)'', ''' || REPLACE((c."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((c."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((c."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(c."Name") || ' CASCADE;' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ADD ' || "SchemaSmith"."QuoteName"(c."Name") || ' ' || c."DataType" ||
                        "SchemaSmith"."CollateClause"(c."Collation") ||
                        CASE WHEN c."Nullable" THEN '' ELSE ' NOT NULL' END ||
                        CASE WHEN COALESCE(c."Default", '') != '' THEN ' DEFAULT ' || c."Default" ELSE '' END || ';' ||
                        CASE WHEN COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != 'DEFAULT'
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || c."Storage" || ';'
                             ELSE '' END, CHR(10))
        INTO sql_script
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                     AND ec."TableName" = c."TableName"
                                     AND ec."ColumnName" = c."Name"
        WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')  -- target no longer generated
          AND COALESCE(ec."GenerationExpression", '') != ''                                                -- but it currently is a generated column
          AND EXISTS (SELECT 1
                        FROM information_schema.columns ic
                        WHERE ic.table_schema = c."TableSchema"
                          AND ic.table_name = c."TableName"
                          AND ic.column_name = c."Name");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    END IF;

    -- Unsupported-feature policy: per-column compression (SET COMPRESSION) requires PostgreSQL 14. The emit
    -- below is gated off under 14; 'fail' aborts, 'warn' (default) records a downgrade manifest per column
    -- that declared a non-default compression. Same routing spine as NULLS NOT DISTINCT / expression stats.
    IF "SchemaSmith"."ServerVersionNum"() < 14 THEN
      IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
         AND EXISTS (SELECT 1 FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT')) THEN
        RAISE EXCEPTION 'Per-column compression requires PostgreSQL 14 (detected major %); column(s): %',
          "SchemaSmith"."ServerVersionNum"(),
          (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
             FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT'));
      ELSE
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'per-column compression (PG14)',
                 "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
            FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT');
      END IF;
    END IF;

    -- Which identity columns' declared sequence options differ, decided before the ALTER below changes the sequence: the
    -- audit after it reads this, because by then the live sequence already matches.
    DROP TABLE IF EXISTS temp_identity_option_changes;
    CREATE TEMPORARY TABLE temp_identity_option_changes AS
      SELECT c."TableSchema", c."TableName", c."Name"
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
       WHERE (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> '');

    -- PG-095. A column cannot become nullable while it is in the index the table uses as its replica identity, and the
    -- declared identity is applied later (ReplicaIdentityQuench), so a package that moves the identity off that index and
    -- relaxes the column failed: "column ... is in index used as replica identity". The identity steps aside to DEFAULT
    -- first; ReplicaIdentityQuench then sets the declared one. A package that keeps the index gets the engine's refusal.
    RAISE NOTICE 'Release Replica Identity Index Ahead of a Nullability Change';
    SELECT STRING_AGG(DISTINCT 'ALTER TABLE ' || QUOTE_IDENT(t."Schema") || '.' || QUOTE_IDENT(t."Name") || ' REPLICA IDENTITY DEFAULT;', CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN pg_class c ON c.oid = to_regclass(QUOTE_IDENT(t."Schema") || '.' || QUOTE_IDENT(t."Name")) AND c.relreplident = 'i'
      JOIN pg_index ri ON ri.indrelid = c.oid AND ri.indisreplident
      JOIN pg_class ric ON ric.oid = ri.indexrelid
      JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = ANY (ri.indkey)
      JOIN temp_columns col ON col."TableSchema" = t."Schema" AND col."TableName" = t."Name" AND col."Name" = a.attname AND col."Nullable"
      JOIN temp_existing_columns ec ON ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name" AND ec."ColumnName" = a.attname AND NOT ec."Nullable"
     WHERE COALESCE(t."ReplicaIdentity", '') != ''
       AND NOT (t."ReplicaIdentity" = 'INDEX' AND t."ReplicaIdentityIndex" = ric.relname);
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Alter Modified Columns';
    SELECT STRING_AGG("code", CHR(10))
      INTO sql_script
      FROM (
    SELECT 'RAISE NOTICE ''Modified columns found in %.%(%)%'', ''' || REPLACE((c."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((c."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE(((SELECT STRING_AGG(ic."Name", ', ')
              FROM temp_columns ic
              JOIN temp_existing_columns iec ON iec."TableSchema" = ic."TableSchema"
                                            AND iec."TableName" = ic."TableName"
                                            AND iec."ColumnName" = ic."Name"
              WHERE EXISTS (SELECT 1
                              FROM information_schema.columns ic2
                              WHERE ic2.table_schema = c."TableSchema"
                                AND ic2.table_name = c."TableName"
                                AND ic2.column_name = ic."Name")
                AND ic."TableSchema" = c."TableSchema"
                AND ic."TableName" = c."TableName"
                AND ("SchemaSmith"."DataTypeKey"(ic."DataType") != "SchemaSmith"."DataTypeKey"(iec."DataType")
                  OR ic."Nullable" != iec."Nullable"
                  OR COALESCE(ic."Default", '') != COALESCE(iec."Default", '')
                  OR COALESCE(ic."Collation", '') != COALESCE(iec."Collation", '')
                  OR COALESCE(REGEXP_REPLACE(ic."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(iec."Generated", '\s*\(.*$', ''), 'NEVER')
                  OR COALESCE(ic."GenerationExpression", '') != COALESCE(iec."GenerationExpression", '')
                  OR (COALESCE(ic."Storage", '') != '' AND COALESCE(ic."Storage", '') != COALESCE(iec."Storage", ''))
                  OR (COALESCE(ic."Compression", '') != '' AND COALESCE(ic."Compression", '') != COALESCE(iec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(ic."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(iec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(ic."Generated", ic."TableSchema", ic."TableName", ic."Name") <> ''))))::TEXT, '''', '''''') || ''', ''' || REPLACE((-- OnlineApply has no lower-lock form for a column change here (a type change rewrites the table), so under
           -- Prefer or Require it runs as written and says so.
           CASE WHEN "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, c."TableSchema", c."TableName") <> 'OFF'
                THEN ' (not covered by OnlineApply)' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
           -- A column converging to serial needs its sequence first: created and owned by the column here, made the
           -- default by the ALTER below. IF NOT EXISTS keeps an earlier half-applied run harmless.
           COALESCE((SELECT STRING_AGG('CREATE SEQUENCE IF NOT EXISTS ' || QUOTE_IDENT(sc."TableSchema") || '.' || QUOTE_IDENT("SchemaSmith"."SerialSequenceName"(sc."TableSchema", sc."TableName", sc."Name")) ||
                                       ' OWNED BY ' || QUOTE_IDENT(sc."TableSchema") || '.' || QUOTE_IDENT(sc."TableName") || '.' || QUOTE_IDENT(sc."Name") || ';' ||
                                       -- An identity's own sequence goes with it in the ALTER below, so its position is read first.
                                       CASE WHEN COALESCE(sec."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%'
                                            THEN CHR(10) || 'PERFORM "SchemaSmith"."StartSequenceAfterRows"(' || QUOTE_LITERAL(sc."TableSchema") || ', ' || QUOTE_LITERAL(sc."TableName") || ', ' || QUOTE_LITERAL(sc."Name") || ', ''a'');'
                                            ELSE '' END, CHR(10))
                       FROM temp_columns sc
                       JOIN temp_existing_columns sec ON sec."TableSchema" = sc."TableSchema" AND sec."TableName" = sc."TableName" AND sec."ColumnName" = sc."Name"
                      WHERE sc."TableSchema" = c."TableSchema" AND sc."TableName" = c."TableName" AND sc."IsSerial"
                        AND COALESCE(sc."Default", '') != COALESCE(sec."Default", '')) || CHR(10), '') ||
           'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || CHR(10) ||
           STRING_AGG(NULLIF(RTRIM(TRIM(TRAILING ',' FROM
                      CASE WHEN "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType") OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
                           -- The stored default is converted by an automatic cast or not at all, so under a USING it goes
                           -- first (the engine runs the drop ahead of the type) and the declared one is set below.
                           THEN CASE WHEN tc."Cast" IS NOT NULL AND COALESCE(c."Default", '') != '' AND COALESCE(ec."Default", '') != ''
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP DEFAULT,' ELSE '' END ||
                                ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET DATA TYPE ' || c."DataType" ||
                                                    "SchemaSmith"."CollateClause"(c."Collation") || COALESCE(' USING ' || tc."Cast", '') || ','
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
                           THEN CASE WHEN (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                                     THEN CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 13
                                               THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP EXPRESSION,'
                                               ELSE '' END  -- PG < 13: handled by the un-generate drop-and-re-add pass above
                                     WHEN "SchemaSmith"."ServerVersionNum"() >= 17
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET EXPRESSION AS (' || COALESCE(c."GenerationExpression", '') || '),'
                                     ELSE '' END  -- PG < 17: expression change is handled by the drop-and-re-add pass below
                           ELSE '' END ||
                      CASE WHEN COALESCE(ec."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%'
                                AND COALESCE(c."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%'
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP IDENTITY IF EXISTS,'
                           ELSE '' END ||
                      CASE WHEN c."Nullable" != ec."Nullable"
                           THEN CASE WHEN c."Nullable"
                                          -- A column of a primary key the keys step replaces cannot drop NOT NULL while that key
                                          -- stands; the keys step drops it after the swap, in the same transaction.
                                          AND EXISTS (SELECT 1 FROM temp_pending_index_swaps ps
                                                        JOIN pg_index pk ON pk.indexrelid = to_regclass("SchemaSmith"."QuoteName"(ps."Schema") || '.' || "SchemaSmith"."QuoteName"(ps."IndexName"))
                                                                        AND pk.indisprimary
                                                        JOIN pg_attribute pa ON pa.attrelid = pk.indrelid AND pa.attnum = ANY (pk.indkey)
                                                       WHERE ps."Schema" = c."TableSchema" AND ps."TableName" = c."TableName" AND pa.attname = c."Name")
                                     THEN ''
                                     WHEN c."Nullable"
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP NOT NULL,'
                                     ELSE ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET NOT NULL,' END
                           ELSE '' END ||
                      -- A type change leaves the stored default rendered for the old type, so a declared one is set again.
                      CASE WHEN COALESCE(c."Default", '') != COALESCE(ec."Default", '')
                                OR (COALESCE(c."Default", '') != ''
                                    AND "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType"))
                           THEN CASE WHEN COALESCE(c."Default", '') = ''
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP DEFAULT,'
                                     ELSE ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET DEFAULT ' || c."Default" || ',' END
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."Storage", '') != COALESCE(ec."Storage", '') AND COALESCE(c."Storage", '') != ''
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || COALESCE(c."Storage", '') || ','
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."Compression", '') != COALESCE(ec."Compression", '') AND COALESCE(c."Compression", '') != '' AND "SchemaSmith"."ServerVersionNum"() >= 14
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET COMPRESSION ' || COALESCE(c."Compression", '') || ','
                           ELSE '' END ||
                      -- Identity kind, in place: a switch between ALWAYS and BY DEFAULT, or a plain column becoming identity
                      -- with the declared sequence options. Last, after the NOT NULL and the dropped default identity needs.
                      CASE WHEN COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%'
                                AND REGEXP_REPLACE(c."Generated", '\s*\(.*$', '') != ec."Generated"
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET GENERATED ' || CASE WHEN UPPER(c."Generated" COLLATE "C") LIKE 'GENERATED ALWAYS%' THEN 'ALWAYS' ELSE 'BY DEFAULT' END || ','
                           -- PostgreSQL 12 checks an identity column's type before it runs the statement that changes it, so
                           -- there the identity comes in a statement of its own, below.
                           WHEN COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') = 'NEVER'
                                AND NOT ("SchemaSmith"."ServerVersionNum"() < 13 AND "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType"))
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' ADD ' || c."Generated" || ','
                           ELSE '' END ||
                      -- The declared sequence options, in place (only those declared, and only where they differ).
                      CASE WHEN (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> '')
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") || ','
                           ELSE '' END)), ''), ',' || CHR(10)) || ';' ||
           COALESCE(CHR(10) || STRING_AGG(CASE WHEN COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') = 'NEVER'
                                                    AND "SchemaSmith"."ServerVersionNum"() < 13 AND "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
                                               THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") ||
                                                    ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' ADD ' || c."Generated" || ';' END, CHR(10)), '') ||
           -- The new sequence of a column with rows goes on after them, not from its first number.
           COALESCE(CHR(10) || STRING_AGG(CASE WHEN (COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') = 'NEVER')
                                                 OR (c."IsSerial" AND COALESCE(c."Default", '') != COALESCE(ec."Default", '') AND COALESCE(ec."Generated", 'NEVER') = 'NEVER')
                                               THEN 'PERFORM "SchemaSmith"."StartSequenceAfterRows"(' || QUOTE_LITERAL(c."TableSchema") || ', ' || QUOTE_LITERAL(c."TableName") || ', ' || QUOTE_LITERAL(c."Name") || CASE WHEN c."IsSerial" THEN ', ''a'');' ELSE ', ''i'');' END END, CHR(10)), '') AS "code"
      FROM temp_columns c
      JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                   AND ec."TableName" = c."TableName"
                                   AND ec."ColumnName" = c."Name"
      CROSS JOIN LATERAL (SELECT CASE WHEN "SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
                                      THEN "SchemaSmith"."ColumnTypeCast"(c."TableSchema", c."TableName", c."Name", c."DataType") END AS "Cast") tc
      WHERE EXISTS (SELECT 1
                      FROM information_schema.columns ic
                      WHERE ic.table_schema = c."TableSchema"
                        AND ic.table_name = c."TableName"
                        AND ic.column_name = c."Name")
        AND ("SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
          OR c."Nullable" != ec."Nullable"
          OR COALESCE(c."Default", '') != COALESCE(ec."Default", '')
          OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
          -- Identity KIND only, both sides. The catalog records the kind and nothing else (see the live
          -- rendering above), while a package may legitimately declare
          -- GENERATED ALWAYS AS IDENTITY(START WITH 1 INCREMENT BY 1) -- and the create path still emits
          -- those options. Comparing the declared string verbatim re-modified every identity column on
          -- every deploy. SchemaSmith does not manage the sequence options declaratively, so they must not
          -- take part in the comparison either.
          OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
          OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
          OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
          OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> ''))
        AND NOT (-- PG < 17 generated-expression change on a generated column (status unchanged): handled SOLELY by the
                 -- drop-and-re-add pass above, which re-adds the FULL target definition. Exclude such columns from the
                 -- ALTER pass entirely - regardless of whether type/collation/nullability ALSO changed (the re-add carries
                 -- them). This guard must partition the column set IDENTICALLY to that pass: same predicate, no extra
                 -- "all other attributes equal" tail (a mixed change still belongs solely to drop-and-re-add).
                 -- MUST match the "Recreate Generated Columns With Changed Expression (PG < 17)" predicate above (Task A1 #296) - keep in lockstep.
                 "SchemaSmith"."ServerVersionNum"() < 17
                 AND COALESCE(c."Generated", 'NEVER') != 'NEVER'
                 AND COALESCE(c."GenerationExpression", '') != ''
                 AND COALESCE(c."Generated", 'NEVER') = COALESCE(ec."Generated", 'NEVER')
                 AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", ''))
        AND NOT (-- PG < 13 un-generate (target no longer GENERATED, currently generated): handled SOLELY by the
                 -- "Un-generating column" drop-and-re-add pass above (which re-adds the full plain-column
                 -- definition). MUST match that pass's predicate - keep in lockstep.
                 "SchemaSmith"."ServerVersionNum"() < 13
                 AND (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                 AND COALESCE(ec."GenerationExpression", '') != '')
       GROUP BY c."TableSchema", c."TableName") x;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- Object-change audit (#243 E5): one row per column altered above. Reuses the identical
    -- modified-column predicate; temp_existing_columns is a stable snapshot, so it stays valid
    -- after the ALTER ran (per-column, not folded per-table like the ALTER).
    -- #363: runs regardless of p_WhatIf; the action carries the mode (wouldModify under WhatIf).
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
        SELECT pg_backend_pid(), 'column', c."TableSchema" || '.' || c."TableName" || '.' || c."Name", CASE WHEN p_WhatIf THEN 'wouldModify' ELSE 'modified' END,
               CASE WHEN "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, c."TableSchema", c."TableName") <> 'OFF' THEN 'notCovered' END
          FROM temp_columns c
          JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                       AND ec."TableName" = c."TableName"
                                       AND ec."ColumnName" = c."Name"
          WHERE EXISTS (SELECT 1
                          FROM information_schema.columns ic
                          WHERE ic.table_schema = c."TableSchema"
                            AND ic.table_name = c."TableName"
                            AND ic.column_name = c."Name")
            AND ("SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
              OR c."Nullable" != ec."Nullable"
              OR COALESCE(c."Default", '') != COALESCE(ec."Default", '')
              OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
              OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
              OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
              OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
              OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR EXISTS (SELECT 1 FROM temp_identity_option_changes io
                         WHERE io."TableSchema" = c."TableSchema" AND io."TableName" = c."TableName" AND io."Name" = c."Name"));
    -- Without the ALTER pass's PG < 17 exclusion: a generated column whose expression changed there is altered by the
    -- drop-and-re-add pass above instead, and it is a column change all the same.

    -- Unsupported-feature policy: CHANGING an existing table's access method (ALTER TABLE ... SET ACCESS METHOD)
    -- requires PostgreSQL 15. The emit above is gated off under 15 (and the fixup WHERE ignores the AccessMethod
    -- difference there so it doesn't churn); 'fail' aborts, 'warn' (default) records a downgrade manifest per table
    -- whose live access method differs from the declared one. A new table already got its method from CREATE TABLE
    -- ... USING (PostgreSQL 12+), so it never reaches this. Same routing spine as per-column compression.
    IF "SchemaSmith"."ServerVersionNum"() < 15 THEN
      IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
         AND EXISTS (SELECT 1 FROM temp_tables t
                       JOIN pg_class c ON c.relname = t."Name"
                       JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
                       JOIN pg_am am ON am.oid = c.relam
                      WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname) THEN
        RAISE EXCEPTION 'Table access method (SET ACCESS METHOD) requires PostgreSQL 15 (detected major %); table(s): %',
          "SchemaSmith"."ServerVersionNum"(),
          (SELECT STRING_AGG(t."Schema" || '.' || t."Name", ', ')
             FROM temp_tables t
             JOIN pg_class c ON c.relname = t."Name"
             JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
             JOIN pg_am am ON am.oid = c.relam
            WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname);
      ELSE
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'table access method (PG15)',
                 t."Schema" || '.' || t."Name", 'downgraded'
            FROM temp_tables t
            JOIN pg_class c ON c.relname = t."Name"
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
            JOIN pg_am am ON am.oid = c.relam
           WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname;
      END IF;
    END IF;

    -- Placement drift. Same posture as SQL Server's FileGroup, and for the same reasons:
    --   * An UNSET Tablespace means "SchemaSmith does not manage placement here", NOT a declaration of
    --     the database default. Reading unset as "the default" would fail every object a DBA placed
    --     elsewhere on its SECOND deploy, in packages that never mentioned placement at all.
    --   * A DECLARED tablespace that differs from where the object already lives is a MOVE.
    --     ALTER TABLE ... SET TABLESPACE rewrites the whole table under an ACCESS EXCLUSIVE lock, and
    --     ALTER INDEX ... SET TABLESPACE rebuilds the index, so this errors naming both rather than
    --     silently moving data. Clearing a declared value back to unset is a no-op, which is the right
    --     side to err on: SchemaSmith never moves objects between tablespaces either way.
    --   * An object on the database default records tablespace 0 whatever it was created with, so the default's
    --     own name (pg_default, or the database's TABLESPACE) is where it lives, not a move (#545).
    DECLARE
      v_move RECORD;
      v_default_tablespace TEXT := (SELECT ts.spcname FROM pg_database d JOIN pg_tablespace ts ON ts.oid = d.dattablespace
                                     WHERE d.datname = current_database());
    BEGIN
      FOR v_move IN
        SELECT t."Schema" AS sch, t."Name" AS obj, 'table' AS kind,
               t."Tablespace" AS declared, COALESCE(ts.spcname, v_default_tablespace) AS live
          FROM temp_tables t
          JOIN pg_class c ON c.relname = t."Name"
                         AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
                         AND c.relkind = 'r'
          LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
         WHERE COALESCE(t."Tablespace", '') <> ''
           AND t."Tablespace" IS DISTINCT FROM COALESCE(ts.spcname, v_default_tablespace)
        UNION ALL
        SELECT ti."TableSchema", ti."Name", 'index',
               ti."Tablespace", COALESCE(ts.spcname, v_default_tablespace)
          FROM temp_indexes ti
          JOIN pg_class c ON c.relname = ti."Name"
                         AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
                         AND c.relkind = 'i'
          LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
         WHERE COALESCE(ti."Tablespace", '') <> ''
           AND ti."Tablespace" IS DISTINCT FROM COALESCE(ts.spcname, v_default_tablespace)
      LOOP
        RAISE EXCEPTION '% %.% declares tablespace %, but is currently deployed on %. SchemaSmith does not move an existing object to a different tablespace (that is a rewrite) -- migrate it manually, or correct the declared tablespace to match.',
          v_move.kind, v_move.sch, v_move.obj, v_move.declared, v_move.live;
      END LOOP;

      -- A partitioned table or index holds no rows: its tablespace is only where new partitions go, so a declared one
      -- is set, never refused, and the partitions already there stay where they are. A declared partition that is
      -- partitioned again is one too.
      SELECT STRING_AGG('RAISE NOTICE ''  Setting the tablespace of partitioned % %.% to % (existing partitions are not moved)'', ''' ||
                        REPLACE(p.kind, '''', '''''') || ''', ''' || REPLACE(p.sch, '''', '''''') || ''', ''' || REPLACE(p.obj, '''', '''''') || ''', ''' || REPLACE(p.declared, '''', '''''') || ''';' || CHR(10) ||
                        'ALTER ' || UPPER(p.kind COLLATE "C") || ' ' || "SchemaSmith"."QuoteName"(p.sch) || '.' || "SchemaSmith"."QuoteName"(p.obj) || ' SET TABLESPACE ' || "SchemaSmith"."QuoteName"(p.declared) || ';' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE(p.kind, '''', '''''') || ''', ''' ||
                        REPLACE(p.sch || '.' || CASE WHEN p.kind = 'index' THEN p.tbl || '.' ELSE '' END || p.obj, '''', '''''') || ''', ''modified'');', CHR(10))
        INTO sql_script
        FROM (SELECT t."Schema" AS sch, t."Name" AS tbl, t."Name" AS obj, 'table' AS kind, t."Tablespace" AS declared, COALESCE(ts.spcname, v_default_tablespace) AS live
                FROM temp_tables t
                JOIN pg_class c ON c.relname = t."Name" AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema") AND c.relkind = 'p'
                LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
              UNION ALL
              SELECT tp."TableSchema", tp."Name", tp."Name", 'table', tp."Tablespace", COALESCE(ts.spcname, v_default_tablespace)
                FROM temp_partitions tp
                JOIN pg_class c ON c.relname = tp."Name" AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = tp."TableSchema") AND c.relkind = 'p'
                LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
              UNION ALL
              SELECT ti."TableSchema", ti."TableName", ti."Name", 'index', ti."Tablespace", COALESCE(ts.spcname, v_default_tablespace)
                FROM temp_indexes ti
                JOIN pg_class c ON c.relname = ti."Name" AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema") AND c.relkind = 'I'
                LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace) p
       WHERE COALESCE(p.declared, '') <> '' AND p.declared IS DISTINCT FROM p.live;
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
      IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
    END;

    -- What the changes above took away and the package still declares goes back here, in this step's transaction: left to a
    -- later step, rows that refuse it left the table without it and the column already changed. A generated column that
    -- was there before goes first, because the keys and checks below can read it. A preview prints these in that step.
    IF NOT p_WhatIf THEN
      RAISE NOTICE 'Put Back Generated Columns';
      SELECT STRING_AGG('RAISE NOTICE ''  Put back column %'', ' || quote_literal(tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name") || ';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ' ||
                        "SchemaSmith"."DeclaredGeneratedColumnClause"(TO_JSONB(tc)) || ';' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ' ||
                        quote_literal(tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name") || ', ''created'');', CHR(10))
        INTO sql_script
        FROM temp_columns tc
        JOIN temp_columns_before cb ON cb."TableSchema" = tc."TableSchema" AND cb."TableName" = tc."TableName" AND cb."ColumnName" = tc."Name"
       WHERE tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
         AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)
         AND NOT EXISTS (SELECT 1 FROM pg_attribute a
                          WHERE a.attrelid = to_regclass("SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName"))
                            AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped);
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    END IF;

    CALL "SchemaSmith"."PutBackColumnReaders"(p_WhatIf);

    -- A changed check on a column whose type changed was dropped before the change; the declared one goes back on here,
    -- validated in this step's transaction, so stored rows it refuses roll back the column's change with it and leave the
    -- old check. OnlineApply too: the type change already holds the table for its rewrite, and a NOT VALID add validated
    -- after the pass would leave the column with neither check when the rows refuse it.
    RAISE NOTICE 'Put Back Check Constraints On Columns That Changed Type';
    DROP TABLE IF EXISTS temp_checks_put_back;
    CREATE TEMPORARY TABLE temp_checks_put_back AS
      SELECT tc."TableSchema", tc."TableName", tc."Name",
             ' CHECK (' || tc."Expression" || ')' ||
             CASE WHEN tc."NoInherit" THEN ' NO INHERIT' ELSE '' END ||
             CASE WHEN NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' NOT ENFORCED' ELSE '' END ||
             CASE WHEN NOT tc."Validated" AND NOT (NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18) THEN ' NOT VALID' ELSE '' END AS "Definition"
        FROM temp_checks tc
        JOIN temp_existing_checks x ON x."TableSchema" = tc."TableSchema" AND x."TableName" = tc."TableName" AND x."CheckName" = tc."Name"
      UNION ALL
      SELECT col."TableSchema", col."TableName", ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT, ' CHECK (' || col."CheckExpression" || ')'
        FROM temp_columns col
        JOIN temp_existing_checks x ON x."TableSchema" = col."TableSchema" AND x."TableName" = col."TableName" AND x."CheckName" = ('CK_' || col."TableName" || '_' || col."Name")::NAME::TEXT
       WHERE NULLIF(col."CheckExpression", '') IS NOT NULL;
    -- Dropped above: gone now, or under WhatIf recorded as 'wouldDrop'.
    DELETE FROM temp_checks_put_back pb
     WHERE EXISTS (SELECT 1 FROM pg_constraint con
                    WHERE con.conrelid = to_regclass("SchemaSmith"."QuoteName"(pb."TableSchema") || '.' || "SchemaSmith"."QuoteName"(pb."TableName"))
                      AND con.contype = 'c' AND con.conname = pb."Name")
       AND NOT (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                      WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                                        AND a."ObjectName" = pb."TableSchema" || '.' || pb."TableName" || '.' || pb."Name"));
    SELECT STRING_AGG('RAISE NOTICE ''  Put back check constraint %'', ''' || REPLACE((pb."TableSchema" || '.' || pb."TableName" || '.' || pb."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(pb."TableSchema") || '.' || "SchemaSmith"."QuoteName"(pb."TableName") ||
                      ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(pb."Name") || pb."Definition" || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' ||
                      REPLACE((pb."TableSchema" || '.' || pb."TableName" || '.' || pb."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
      INTO sql_script
      FROM temp_checks_put_back pb;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    -- Under WhatIf the 'wouldCreate' row also tells MissingIndexesAndConstraintsQuench the check is printed already.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Mode", "ActionType")
        SELECT pg_backend_pid(), 'constraint', pb."TableSchema" || '.' || pb."TableName" || '.' || pb."Name", NULL, 'wouldCreate'
          FROM temp_checks_put_back pb;
    END IF;

    -- The keys, then the foreign keys that went with them. OnlineApply does not apply: the column's change already holds the
    -- table for its rewrite. A key left in place for the keys step to replace (temp_pending_index_swaps) is still here.
    IF NOT p_WhatIf THEN
      RAISE NOTICE 'Put Back Keys On Columns That Changed Type';
      DROP TABLE IF EXISTS temp_keys_put_back;
      CREATE TEMPORARY TABLE temp_keys_put_back AS
        SELECT i."TableSchema", i."TableName", i."Name", COALESCE(i."UniqueConstraint", FALSE) OR COALESCE(i."PrimaryKey", FALSE) AS "IsConstraint",
               "SchemaSmith"."DeclaredIndexStatement"(TO_JSONB(i)) AS "Statement"
          FROM temp_indexes i
         WHERE (COALESCE(i."Unique", FALSE) OR COALESCE(i."UniqueConstraint", FALSE) OR COALESCE(i."PrimaryKey", FALSE))
           AND EXISTS (SELECT 1 FROM temp_existing_indexes ei
                         LEFT JOIN temp_index_renames rn ON rn."TableSchema" = ei."TableSchema" AND rn."TableName" = ei."TableName" AND rn."OldName" = ei."IndexName"
                        WHERE ei."TableSchema" = i."TableSchema" AND ei."TableName" = i."TableName" AND ei."Valid"
                          AND COALESCE(rn."NewName", ei."IndexName") = i."Name")
        UNION ALL
        SELECT x."TableSchema", x."TableName", x."Name", TRUE, "SchemaSmith"."DeclaredExcludeStatement"(TO_JSONB(x))
          FROM temp_excludes x
          JOIN temp_existing_excludes ex ON ex."TableSchema" = x."TableSchema" AND ex."TableName" = x."TableName" AND ex."ExcludeName" = x."Name";
      DELETE FROM temp_keys_put_back pb
       WHERE to_regclass("SchemaSmith"."QuoteName"(pb."TableSchema") || '.' || "SchemaSmith"."QuoteName"(pb."Name")) IS NOT NULL;
      SELECT STRING_AGG('RAISE NOTICE ''  Put back % % as declared'', ' || quote_literal(k."Kind") || ', ' || quote_literal(k."AuditName") || ';' || CHR(10) ||
                        pb."Statement" || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' ||
                        quote_literal(k."Kind") || ', ' || quote_literal(k."AuditName") || ', ''created'');', CHR(10))
        INTO sql_script
        FROM temp_keys_put_back pb
        CROSS JOIN LATERAL (SELECT CASE WHEN pb."IsConstraint" THEN 'constraint' ELSE 'index' END AS "Kind",
                                   pb."TableSchema" || '.' || pb."TableName" || '.' || pb."Name" AS "AuditName") k;
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);

      SELECT STRING_AGG('RAISE NOTICE ''  Put back foreign key %'', ' || quote_literal(k."AuditName") || ';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(f."ChildSchema") || '.' || "SchemaSmith"."QuoteName"(f."ChildTable") ||
                        ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(f."Name") || ' ' || f."Definition" || ';' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ' ||
                        quote_literal(k."AuditName") || ', ''created'');', CHR(10))
        INTO sql_script
        FROM temp_foreign_keys_before f
        CROSS JOIN LATERAL (SELECT f."ChildSchema" || '.' || f."ChildTable" || '.' || f."Name" AS "AuditName") k
       WHERE to_regclass("SchemaSmith"."QuoteName"(f."ChildSchema") || '.' || "SchemaSmith"."QuoteName"(f."ChildTable")) IS NOT NULL
         AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conrelid = f."ChildOid" AND con.conname = f."Name")
         -- By name: a generated column put back above has a new number.
         AND NOT EXISTS (SELECT 1 FROM UNNEST(f."ChildColumns") cc
                          WHERE NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = f."ChildOid" AND a.attname = cc AND NOT a.attisdropped))
         AND EXISTS (SELECT 1 FROM pg_index i
                      WHERE i.indrelid = f."ParentOid" AND i.indisunique AND i.indimmediate AND i.indpred IS NULL AND i.indexprs IS NULL
                        AND (SELECT ARRAY_AGG(a.attname::TEXT ORDER BY a.attname::TEXT COLLATE "C") FROM pg_attribute a
                              WHERE a.attrelid = i.indrelid AND a.attnum = ANY ((i.indkey::INT2[])[0:i.indnkeyatts - 1])) = f."ParentColumns");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    END IF;

    RAISE NOTICE 'Fixup Table Attributes';
    SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                      TRIM(TRAILING ',' FROM
                           CASE WHEN rls.relkind = 'r' AND t."PersistenceType" != '' AND LOWER(t."PersistenceType" COLLATE "C") != CASE rls.relpersistence WHEN 'p' THEN 'logged' WHEN 'u' THEN 'unlogged' END
                                THEN 'SET ' || UPPER(t."PersistenceType" COLLATE "C") || ','
                                ELSE '' END ||
                           CASE WHEN t."AccessMethod" != '' AND t."AccessMethod" IS DISTINCT FROM am.amname AND "SchemaSmith"."ServerVersionNum"() >= CASE rls.relkind WHEN 'p' THEN 17 ELSE 15 END
                                THEN ' SET ACCESS METHOD ' || t."AccessMethod" || ','
                                ELSE '' END ||
                           CASE WHEN t."RowLevelSecurity" != rls.relrowsecurity
                                THEN ' ' || CASE WHEN t."RowLevelSecurity" THEN 'ENABLE' ELSE 'DISABLE' END || ' ROW LEVEL SECURITY,'
                                ELSE '' END ||
                           CASE WHEN t."ForceRowLevelSecurity" != rls.relforcerowsecurity
                                THEN ' ' || CASE WHEN t."ForceRowLevelSecurity" THEN '' ELSE 'NO ' END || 'FORCE ROW LEVEL SECURITY,'
                                ELSE '' END ||
                           CASE WHEN rls.relkind = 'r' AND t."UpdateFillFactor" AND t."FillFactor" != COALESCE((SELECT SPLIT_PART(opt, '=', 2) FROM UNNEST(rls.reloptions) AS opts(opt) WHERE opt LIKE 'fillfactor=%'), '100')::INT2
                                THEN ' SET (FILLFACTOR = ' || t."FillFactor" || '),'
                                ELSE '' END) || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN pg_class rls ON rls.relname = t."Name"
                       AND rls.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
                       AND rls.relkind IN ('r', 'p')
      LEFT JOIN pg_am am ON rls.relam = am.oid
      WHERE (rls.relkind = 'r' AND t."PersistenceType" != '' AND LOWER(t."PersistenceType" COLLATE "C") != CASE rls.relpersistence WHEN 'p' THEN 'logged' WHEN 'u' THEN 'unlogged' END)
         OR (t."AccessMethod" != '' AND t."AccessMethod" IS DISTINCT FROM am.amname AND "SchemaSmith"."ServerVersionNum"() >= CASE rls.relkind WHEN 'p' THEN 17 ELSE 15 END)
         OR t."RowLevelSecurity" != rls.relrowsecurity
         OR t."ForceRowLevelSecurity" != rls.relforcerowsecurity
         OR (rls.relkind = 'r' AND t."UpdateFillFactor" AND t."FillFactor" != COALESCE((SELECT SPLIT_PART(opt, '=', 2) FROM UNNEST(rls.reloptions) AS opts(opt) WHERE opt LIKE 'fillfactor=%'), '100')::INT2);
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $$;