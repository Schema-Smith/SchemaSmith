-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- No defaults: an older release's kindle leaves its own one-argument version beside this one, and with defaults here its
-- one-argument call matched both and failed as "not unique". Every caller passes both.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."MissingTableAndColumnQuench"(p_WhatIf BOOLEAN, p_OnlineApply TEXT)
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE 
  sql_script TEXT = '';
  restore_candidates TEXT[];
  restored_table TEXT;
  saved_time_zone TEXT;
  refused_partitions TEXT;
  renamed_table RECORD;
  renamed_column RECORD;
  -- The database's own default tablespace, which a partitioned table may not name.
  db_default_tablespace TEXT = (SELECT t.spcname FROM pg_catalog.pg_tablespace t JOIN pg_catalog.pg_database d ON d.dattablespace = t.oid
                              WHERE d.datname = current_database());
BEGIN
  CALL "SchemaSmith"."RefuseRenameCircles"();

  RAISE NOTICE 'Handle Table Renames';
  -- #781: the renames this step makes, recorded once it has made them (or, under WhatIf, would make them).
  CALL "SchemaSmith"."PlanTableRenames"();
  DROP TABLE IF EXISTS temp_renamed_tables;
  CREATE TEMPORARY TABLE temp_renamed_tables AS
    SELECT "Schema", "OldName", "Name", "Pass" FROM temp_rename_plan;
  -- A rename runs only onto a name no table has by then, so any ownership row under that name, whichever product wrote it,
  -- describes a table that is gone (one dropped by hand) or one renamed just before. Cleared first, it cannot claim an index
  -- on the renamed table, whose own rows follow it. The working set was read before this step, so it is changed there too.
  IF NOT p_WhatIf THEN
    FOR renamed_table IN SELECT * FROM temp_renamed_tables ORDER BY "Pass" LOOP
      DELETE FROM "SchemaSmith"."ProductOwnership" WHERE "Schema" = renamed_table."Schema" AND "TableName" = renamed_table."Name";
      UPDATE "SchemaSmith"."ProductOwnership" SET "TableName" = renamed_table."Name" WHERE "Schema" = renamed_table."Schema" AND "TableName" = renamed_table."OldName";
      IF to_regclass('pg_temp.temp_product_ownership') IS NOT NULL THEN
        DELETE FROM temp_product_ownership WHERE "Schema" = renamed_table."Schema" AND "TableName" = renamed_table."Name";
        UPDATE temp_product_ownership SET "TableName" = renamed_table."Name" WHERE "Schema" = renamed_table."Schema" AND "TableName" = renamed_table."OldName";
      END IF;
      -- What was recorded about its expressions follows too, or each would read as changed.
      DELETE FROM "SchemaSmith"."ExpressionMap" WHERE "ObjectSchema" = renamed_table."Schema" AND "ObjectTable" = renamed_table."Name";
      UPDATE "SchemaSmith"."ExpressionMap" SET "ObjectTable" = renamed_table."Name" WHERE "ObjectSchema" = renamed_table."Schema" AND "ObjectTable" = renamed_table."OldName";
    END LOOP;
  END IF;
  SELECT STRING_AGG('RAISE NOTICE ''  Rename Table %.% to %'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."OldName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(tt."Name") || ';', CHR(10)
                    ORDER BY tt."Pass", tt."Schema", tt."Name")
    INTO sql_script
    FROM temp_renamed_tables tt;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
    SELECT pg_backend_pid(), 'table', r."Schema" || '.' || r."Name", CASE WHEN p_WhatIf THEN 'wouldRename' ELSE 'renamed' END, r."Schema" || '.' || r."OldName"
      FROM temp_renamed_tables r;

  -- #781: a preview only prints a rename, so every later step would find the table under its old name and nothing under
  -- the new one, and plan a create and a drop. Under WhatIf the working set names it as the server still does, so the
  -- preview plans what the deploy does after the rename; its audit rows are respelled to the new name in SchemaQuench.
  IF p_WhatIf AND EXISTS (SELECT 1 FROM temp_renamed_tables) THEN
    -- A name declared again is previewed under a name no table has, which SchemaQuench takes back off the audit rows.
    DROP TABLE IF EXISTS temp_preview_names;
    CREATE TEMPORARY TABLE temp_preview_names AS
      SELECT r."Schema", r."Name", r."OldName" AS "PreviewName" FROM temp_renamed_tables r
      UNION ALL
      SELECT t."Schema", t."Name", 'new:' || t."Name" FROM temp_tables t
       WHERE EXISTS (SELECT 1 FROM temp_renamed_tables r WHERE r."Schema" = t."Schema" AND r."OldName" = t."Name")
         AND NOT EXISTS (SELECT 1 FROM temp_renamed_tables r WHERE r."Schema" = t."Schema" AND r."Name" = t."Name");
    UPDATE temp_tables x SET "Name" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."Schema" AND r."Name" = x."Name";
    UPDATE temp_columns x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_indexes x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_checks x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_fks x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_fks x SET "RelatedTable" = r."PreviewName" FROM temp_preview_names r
     WHERE r."Schema" = COALESCE(NULLIF(x."RelatedTableSchema", ''), x."TableSchema") AND r."Name" = x."RelatedTable";
    UPDATE temp_statistics x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_excludes x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_policies x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_partitions x SET "TableName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."TableName";
    UPDATE temp_partitions x SET "ParentName" = r."PreviewName" FROM temp_preview_names r WHERE r."Schema" = x."TableSchema" AND r."Name" = x."ParentName";
  END IF;

  RAISE NOTICE 'Handle Column Renames';
  DROP TABLE IF EXISTS temp_rename_plan;
  CREATE TEMPORARY TABLE temp_rename_plan AS
    SELECT tc."TableSchema"::TEXT AS "Schema", tc."TableName"::TEXT AS "TableName", tc."OldName"::TEXT AS "OldName", tc."Name"::TEXT AS "Name",
           EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
                    WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped) AS "NameLive",
           NULL::INT AS "Pass"
      FROM temp_columns tc
     WHERE COALESCE(tc."OldName", '') <> ''
       AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
                    WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."OldName" AND pa.attnum > 0 AND NOT pa.attisdropped);
  CALL "SchemaSmith"."OrderRenames"();
  DROP TABLE IF EXISTS temp_renamed_columns;
  CREATE TEMPORARY TABLE temp_renamed_columns AS
    SELECT "Schema" AS "TableSchema", "TableName", "OldName", "Name", "Pass" FROM temp_rename_plan;
  SELECT STRING_AGG('RAISE NOTICE ''  Rename Column %.%.% to %'', ''' || REPLACE((tc."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."OldName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' RENAME COLUMN ' || "SchemaSmith"."QuoteName"(tc."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(tc."Name") || ';', CHR(10)
                    ORDER BY tc."Pass", tc."TableSchema", tc."TableName", tc."Name")
    INTO sql_script
    FROM temp_renamed_columns tc;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
    SELECT pg_backend_pid(), 'column', r."TableSchema" || '.' || r."TableName" || '.' || r."Name", CASE WHEN p_WhatIf THEN 'wouldRename' ELSE 'renamed' END,
           r."TableSchema" || '.' || r."TableName" || '.' || r."OldName"
      FROM temp_renamed_columns r;
  IF NOT p_WhatIf THEN
    FOR renamed_column IN SELECT * FROM temp_renamed_columns ORDER BY "Pass" LOOP
      DELETE FROM "SchemaSmith"."ExpressionMap"
       WHERE "ObjectSchema" = renamed_column."TableSchema" AND "ObjectTable" = renamed_column."TableName" AND "ObjectKind" = 'COLUMN' AND "ObjectName" = renamed_column."Name";
      UPDATE "SchemaSmith"."ExpressionMap" SET "ObjectName" = renamed_column."Name"
       WHERE "ObjectSchema" = renamed_column."TableSchema" AND "ObjectTable" = renamed_column."TableName" AND "ObjectKind" = 'COLUMN' AND "ObjectName" = renamed_column."OldName";
    END LOOP;
  END IF;

  -- #781: as for tables above, under WhatIf the working set names a renamed column as the server still does, in its own
  -- row and in each column list where it is an entry's first word (bare or quoted). Expressions are left as written.
  IF p_WhatIf THEN
    -- A name declared again moves aside first; then the last rename of a chain, so no name is taken back twice.
    FOR renamed_column IN SELECT * FROM (SELECT tc."TableSchema"::TEXT, tc."TableName"::TEXT, 'new:' || tc."Name" AS "OldName", tc."Name"::TEXT, NULL::INT AS "Pass"
                                           FROM temp_columns tc
                                          WHERE EXISTS (SELECT 1 FROM temp_renamed_columns r WHERE r."TableSchema" = tc."TableSchema" AND r."TableName" = tc."TableName" AND r."OldName" = tc."Name")
                                            AND NOT EXISTS (SELECT 1 FROM temp_renamed_columns r WHERE r."TableSchema" = tc."TableSchema" AND r."TableName" = tc."TableName" AND r."Name" = tc."Name")
                                         UNION ALL
                                         SELECT "TableSchema", "TableName", "OldName", "Name", "Pass" FROM temp_renamed_columns) x
                          ORDER BY x."Pass" DESC NULLS FIRST LOOP
      UPDATE temp_columns SET "Name" = renamed_column."OldName"
       WHERE "TableSchema" = renamed_column."TableSchema" AND "TableName" = renamed_column."TableName" AND "Name" = renamed_column."Name";
      UPDATE temp_indexes
         SET "IndexColumns" = "SchemaSmith"."RenameInList"("IndexColumns", renamed_column."Name", renamed_column."OldName"),
             "IncludeColumns" = "SchemaSmith"."RenameInList"("IncludeColumns", renamed_column."Name", renamed_column."OldName")
       WHERE "TableSchema" = renamed_column."TableSchema" AND "TableName" = renamed_column."TableName";
      UPDATE temp_excludes SET "IncludeColumns" = "SchemaSmith"."RenameInList"("IncludeColumns", renamed_column."Name", renamed_column."OldName")
       WHERE "TableSchema" = renamed_column."TableSchema" AND "TableName" = renamed_column."TableName";
      UPDATE temp_statistics SET "StatisticsColumns" = "SchemaSmith"."RenameInList"("StatisticsColumns", renamed_column."Name", renamed_column."OldName")
       WHERE "TableSchema" = renamed_column."TableSchema" AND "TableName" = renamed_column."TableName";
      UPDATE temp_fks SET "Columns" = "SchemaSmith"."RenameInList"("Columns", renamed_column."Name", renamed_column."OldName")
       WHERE "TableSchema" = renamed_column."TableSchema" AND "TableName" = renamed_column."TableName";
      UPDATE temp_fks SET "RelatedColumns" = "SchemaSmith"."RenameInList"("RelatedColumns", renamed_column."Name", renamed_column."OldName")
       WHERE COALESCE(NULLIF("RelatedTableSchema", ''), "TableSchema") = renamed_column."TableSchema" AND "RelatedTable" = renamed_column."TableName";
    END LOOP;
  END IF;

  -- The parse took a generated column's nullability, where the package states none, from the live column of its new name.
  IF EXISTS (SELECT 1 FROM temp_renamed_tables) OR EXISTS (SELECT 1 FROM temp_renamed_columns) THEN
    UPDATE temp_columns tc
       SET "Nullable" = COALESCE((SELECT NOT a.attnotnull
                                    FROM pg_catalog.pg_attribute a
                                   WHERE a.attrelid = to_regclass("SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName"))
                                     AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped), TRUE)
     WHERE NOT tc."NullableDeclared"
       AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> '';
  END IF;

  IF EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_namespace n ON p.pronamespace = n.oid WHERE p.proname = 'CustomTableRestore' AND n.nspname = 'SchemaSmith' ) THEN
    RAISE NOTICE 'Handle Custom Table Restore';
    SELECT STRING_AGG('RAISE NOTICE ''  Attempt custom restore of %.%'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'CALL "SchemaSmith"."CustomTableRestore"(''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''');', CHR(10))
      INTO sql_script
      FROM temp_tables tt
      WHERE NOT EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'));
    -- Which of them the hook brought back, as SQL Server says: the create step below now leaves them alone.
    SELECT ARRAY_AGG(tt."Schema" || '.' || tt."Name")
      INTO restore_candidates
      FROM temp_tables tt
      WHERE NOT EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF NOT p_WhatIf THEN
      FOR restored_table IN SELECT tt."Schema" || '.' || tt."Name"
                              FROM temp_tables tt
                              WHERE tt."Schema" || '.' || tt."Name" = ANY(restore_candidates)
                                AND EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))
      LOOP
        RAISE NOTICE '  % Restored', restored_table;
      END LOOP;
    END IF;
  END IF;
  
  -- A declared table that does not exist is created below, so any ownership row under its name, whichever product wrote
  -- it, describes a table that is gone (one dropped by hand). Left, it kept the new table and its indexes the other
  -- product's. After the restore hook, so a table it brought back keeps its rows; the working set is cleared too.
  IF NOT p_WhatIf THEN
    DROP TABLE IF EXISTS temp_absent_tables;
    CREATE TEMPORARY TABLE temp_absent_tables AS
      SELECT t."Schema", t."Name"
        FROM temp_tables t
       WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                          WHERE n.nspname = t."Schema" AND c.relname = t."Name" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'));
    DELETE FROM "SchemaSmith"."ProductOwnership" po
      USING temp_absent_tables a
     WHERE po."Schema" = a."Schema" AND po."TableName" = a."Name";
    IF to_regclass('pg_temp.temp_product_ownership') IS NOT NULL THEN
      DELETE FROM temp_product_ownership tp
        USING temp_absent_tables a
       WHERE tp."Schema" = a."Schema" AND tp."TableName" = a."Name";
    END IF;
    DROP TABLE temp_absent_tables;
  END IF;

  -- The columns this run creates, with their tables. Each is created with its declared default, so
  -- ModifiedTableQuench need not compare that default with the text PostgreSQL stores for it on this run;
  -- ExpressionMapRecord records the pair at the end of it.
  DROP TABLE IF EXISTS temp_created_columns;
  CREATE TEMPORARY TABLE temp_created_columns AS
    SELECT c."TableSchema", c."TableName", c."Name"
      FROM temp_columns c
     WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                        WHERE a.attrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
                          AND a.attname = c."Name" AND a.attnum > 0 AND NOT a.attisdropped);

  -- Unsupported-feature policy: a partitioned table takes an access method from PostgreSQL 17 (the default for its new
  -- partitions). Below it the create leaves USING out; 'fail' aborts naming the table, 'warn' records a downgrade.
  IF "SchemaSmith"."ServerVersionNum"() < 17
     AND EXISTS (SELECT 1 FROM temp_tables tt
                  WHERE tt."PartitionMethod" <> '' AND COALESCE(tt."AccessMethod", '') <> ''
                    AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))) THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' THEN
      RAISE EXCEPTION 'A table access method on a partitioned table requires PostgreSQL 17 (detected major %); table(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG(tt."Schema" || '.' || tt."Name", ', ')
           FROM temp_tables tt
          WHERE tt."PartitionMethod" <> '' AND COALESCE(tt."AccessMethod", '') <> ''
            AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f')));
    END IF;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'table access method on a partitioned table (PG17)', tt."Schema" || '.' || tt."Name", 'downgraded'
        FROM temp_tables tt
       WHERE tt."PartitionMethod" <> '' AND COALESCE(tt."AccessMethod", '') <> ''
         AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'));
  END IF;

  RAISE NOTICE 'Add New Tables';
  SELECT STRING_AGG('RAISE NOTICE ''  Create new table %.%'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name" || CASE WHEN COALESCE(tt."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tt."VariantName", '''', '''''') || ')' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'CREATE TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' (' ||
                    (SELECT STRING_AGG("SchemaSmith"."QuoteName"(tc."Name") || ' ' || CASE WHEN tc."IsSerial" THEN tc."SerialKeyword" ELSE tc."DataType" END ||
                            "SchemaSmith"."CollateClause"(tc."Collation") ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                            CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND NOT tc."IsSerial" AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         -- Defer computed (GENERATED ALWAYS AS expression) columns to the "Add New Computed
                         -- Columns" step (parity with SQL Server / MySQL) - they may reference columns not yet
                         -- present at CREATE time, and inlining them here created a plain column then churned
                         -- it to generated via a drop-and-re-add. Identity columns are NOT deferred.
                         AND NOT (COALESCE(tc."Generated", 'NEVER') = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> '')) || ')' ||
                    CASE WHEN tt."PartitionMethod" <> '' THEN ' PARTITION BY ' || tt."PartitionMethod" || ' (' || tt."PartitionExpression" || ')' ELSE '' END ||
                    -- USING precedes WITH in the grammar and has existed since PostgreSQL 12, so a new table gets its
                    -- declared access method on every supported version. Only changing an existing table's method
                    -- needs 15 (SET ACCESS METHOD, in ModifiedTableQuench). A partitioned table takes one from 17.
                    CASE WHEN COALESCE(tt."AccessMethod", '') <> '' AND (tt."PartitionMethod" = '' OR "SchemaSmith"."ServerVersionNum"() >= 17)
                         THEN ' USING ' || "SchemaSmith"."QuoteName"(tt."AccessMethod") ELSE '' END ||
                    -- A partitioned table holds no rows and takes no storage parameters.
                    CASE WHEN tt."PartitionMethod" = '' THEN ' WITH (fillfactor = ' || tt."FillFactor" || ')' ELSE '' END ||
                    -- TABLESPACE follows WITH in the CREATE TABLE grammar. Emitted only when declared:
                    -- an unset Tablespace means placement is not managed, so the table lands wherever
                    -- default_tablespace puts it, exactly as it did before this shipped.
                    -- A partitioned table refuses the database's default tablespace by name ("cannot specify default
                    -- tablespace for partitioned relations"), and left out it lands there all the same.
                    CASE WHEN COALESCE(tt."Tablespace", '') <> ''
                          AND NOT (tt."PartitionMethod" <> '' AND tt."Tablespace" = db_default_tablespace)
                         THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(tt."Tablespace") ELSE '' END ||
                    ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || REPLACE((tt."Schema" || '.' || tt."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE NOT EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'table'/'created' audit above; same source.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'table', tt."Schema" || '.' || tt."Name", 'wouldCreate'
        FROM temp_tables tt
        WHERE NOT EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'));
  END IF;

  -- Each declared partition the database lacks, parents before children and DEFAULT last at each level (a partition
  -- added beside a DEFAULT scans it). Before every index and key pass, so the ones declared on the parent reach each
  -- partition through the engine. Under UTC, so a timestamp with time zone written without an offset means the same
  -- instant on every deploy, as extraction writes it.
  RAISE NOTICE 'Add Missing Partitions';
  -- Adding a partition to a table that already exists locks the partitioned table, and there is no lower-lock form, so
  -- OnlineApply Require refuses it by name before anything is created (a table this run created is OFF: it is empty).
  SELECT STRING_AGG(p."TableSchema" || '.' || p."Name" || ' (' || "SchemaSmith"."OnlineUnavailableReason"(p."TableSchema", p."TableName", 'partition') || ')', '; '
                    ORDER BY p."TableSchema", p."Name")
    INTO refused_partitions
    FROM temp_partitions p
   WHERE to_regclass("SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."Name")) IS NULL
     AND "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, p."TableSchema", p."TableName") = 'REQUIRE'
     AND "SchemaSmith"."OnlineUnavailableReason"(p."TableSchema", p."TableName", 'partition') IS NOT NULL;
  IF refused_partitions IS NOT NULL THEN
    RAISE EXCEPTION 'OnlineApply is Require, and these cannot be built online: %. Set the table''s OnlineApply to Prefer to build them with the plain statement.', refused_partitions;
  END IF;
  saved_time_zone := current_setting('TimeZone');
  PERFORM set_config('TimeZone', 'UTC', true);
  SELECT STRING_AGG('RAISE NOTICE ''  Create partition %.% of %'', ''' || REPLACE(p."TableSchema", '''', '''''') || ''', ''' || REPLACE(p."Name", '''', '''''') || ''', ''' || REPLACE(p."ParentName", '''', '''''') || ''';' || CHR(10) ||
                    'CREATE TABLE ' || "SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."Name") ||
                    ' PARTITION OF ' || "SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."ParentName") || ' ' || p."Bound" ||
                    CASE WHEN p."Method" <> '' THEN ' PARTITION BY ' || p."Method" || ' (' || p."Expression" || ')' ELSE '' END ||
                    CASE WHEN eff."Tablespace" IS NOT NULL AND NOT (p."Method" <> '' AND eff."Tablespace" = db_default_tablespace)
                         THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(eff."Tablespace") ELSE '' END || ';' || CHR(10) ||
                    -- Mode comes before ActionType so the row ends in a quoted value: a preview's printed script leaves out the
                    -- change rows by matching that ending (ExecuteOrDebug), and a trailing NULL would print the row.
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Mode", "ActionType") VALUES (pg_backend_pid(), ''partition'', ''' ||
                    REPLACE(p."TableSchema" || '.' || p."ParentName" || '.' || p."Name", '''', '''''') || ''', ' ||
                    COALESCE('''' || REPLACE("SchemaSmith"."OnlineApplyForm"(p_OnlineApply, p."TableSchema", p."TableName", 'partition'), '''', '''''') || '''', 'NULL') || ', ''created'');', CHR(10)
                    ORDER BY p."TableSchema", p."TableName", p."Depth", p."IsDefault", p."Position")
    INTO sql_script
    FROM temp_partitions p
    -- One with no tablespace of its own goes where its nearest ancestor declares: a parent's changed tablespace is set
    -- later in the run, after the partitions it would place are already created.
    CROSS JOIN LATERAL (
      SELECT COALESCE(p."Tablespace", (
        WITH RECURSIVE up(name, lvl) AS (
          SELECT p."ParentName", 1
          UNION ALL
          SELECT tp."ParentName", up.lvl + 1
            FROM up JOIN temp_partitions tp ON tp."TableSchema" = p."TableSchema" AND tp."Name" = up.name
           WHERE up.lvl < 64)
        SELECT COALESCE(tp."Tablespace", NULLIF(tt."Tablespace", ''))
          FROM up
          LEFT JOIN temp_partitions tp ON tp."TableSchema" = p."TableSchema" AND tp."Name" = up.name
          LEFT JOIN temp_tables tt ON tt."Schema" = p."TableSchema" AND tt."Name" = up.name
         WHERE COALESCE(tp."Tablespace", NULLIF(tt."Tablespace", '')) IS NOT NULL
         ORDER BY up.lvl
         LIMIT 1)) AS "Tablespace") eff
    WHERE to_regclass("SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."Name")) IS NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'partition', p."TableSchema" || '.' || p."ParentName" || '.' || p."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, p."TableSchema", p."TableName", 'partition')
        FROM temp_partitions p
        WHERE to_regclass("SchemaSmith"."QuoteName"(p."TableSchema") || '.' || "SchemaSmith"."QuoteName"(p."Name")) IS NULL;
  END IF;
  PERFORM set_config('TimeZone', saved_time_zone, true);

  RAISE NOTICE 'Add New Physical Columns';
  SELECT STRING_AGG('RAISE NOTICE ''  Add new physical columns to %.% (%)'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''', ''' || REPLACE(((SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                         AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped)))::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' ' ||
                    (SELECT STRING_AGG('ADD ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || CASE WHEN tc."IsSerial" THEN tc."SerialKeyword" ELSE tc."DataType" END ||
                            "SchemaSmith"."CollateClause"(tc."Collation") ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                            CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND NOT tc."IsSerial" AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                         AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped)) || ';' || CHR(10) ||
                    -- Object-change audit (#243 E5): one row per physical column added (folded ALTER above).
                    COALESCE((SELECT STRING_AGG('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || REPLACE((tt."Schema" || '.' || tt."Name" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
                                FROM temp_columns tc
                                WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                                  AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                                  AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped)), ''), CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))
      AND EXISTS (SELECT 1
                    FROM temp_columns tc
                    WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                      AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                      AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'column'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'column', tt."Schema" || '.' || tt."Name" || '.' || tc."Name", 'wouldCreate'
        FROM temp_tables tt
        JOIN temp_columns tc ON tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
        WHERE EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))
          AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
          AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute pa JOIN pg_catalog.pg_class pc ON pc.oid = pa.attrelid JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tc."TableSchema" AND pc.relname = tc."TableName" AND pa.attname = tc."Name" AND pa.attnum > 0 AND NOT pa.attisdropped);
  END IF;
END
$$;