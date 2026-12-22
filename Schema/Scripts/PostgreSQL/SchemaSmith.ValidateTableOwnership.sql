-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- temp_product_ownership is what ModifiedTableQuench's drop-by-absence passes read: the product's rows in the schemas
-- this template declares tables in (a schema-template iteration: its own schema), whichever template recorded them, as
-- SQL Server scopes by the schemas a template declares. ModifiedTableQuench leaves out the tables another template
-- declares in this database (#753), so a table that moved between templates, or whose template no longer declares
-- any table, is judged by the whole product rather than by the template that first recorded it.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ValidateTableOwnership"
(p_ProductName VARCHAR(50),
 p_WhatIf BOOLEAN = FALSE,
 p_TemplateName VARCHAR(256) = '',
 p_SchemaName VARCHAR(256) = '')
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  missing_tablespaces TEXT;
  gone RECORD;
BEGIN
    -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
    -- DDL and on every path that deploys tables, naming what declares it, as SQL Server refuses a missing filegroup.
    missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                              FROM (SELECT 'table ' || t."Schema" || '.' || t."Name" AS what, t."Tablespace" AS ts FROM temp_tables t
                                  UNION ALL SELECT 'index ' || i."TableSchema" || '.' || i."TableName" || '.' || i."Name", i."Tablespace"
                                    FROM temp_indexes i JOIN temp_tables t ON t."Schema" = i."TableSchema" AND t."Name" = i."TableName"
                                  UNION ALL SELECT 'exclude constraint ' || x."TableSchema" || '.' || x."TableName" || '.' || x."Name", x."Tablespace"
                                    FROM temp_excludes x JOIN temp_tables t ON t."Schema" = x."TableSchema" AND t."Name" = x."TableName") d
                             WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname IN (d.ts, LOWER(d.ts COLLATE "C"))));
    IF missing_tablespaces IS NOT NULL THEN
      RAISE EXCEPTION 'Tablespace not found: %. Create it, or remove Tablespace from the declaration.', missing_tablespaces;
    END IF;

    -- A row whose table is gone (dropped by hand) refuses nothing: MissingTableAndColumnQuench clears it ahead of the create.
    RAISE NOTICE 'Validate Table Ownership';
    SELECT STRING_AGG('RAISE NOTICE ''  Table %.% owned by different product. [%] <> [%]'', ''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."ProductName")::TEXT, '''', '''''') || ''', ''' || REPLACE((p_ProductName)::TEXT, '''', '''''') || ''';', CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema"
                                              AND (tp."TableName" = t."Name"
                                                   -- A table declared under a new name is still the old one until the rename, which runs
                                                   -- only when the old name exists and the new one does not.
                                                   OR (COALESCE(t."OldName", '') <> '' AND tp."TableName" = t."OldName"
                                                       AND NOT EXISTS (SELECT 1 FROM information_schema.tables it WHERE it.table_schema = t."Schema" AND it.table_name = t."Name")))
                                              AND tp."IndexName" IS NULL -- table level ownership
      WHERE tp."ProductName" <> p_ProductName
        AND EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                     WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'));
    FOR gone IN
      SELECT DISTINCT tp."Schema", tp."TableName", tp."ProductName"
        FROM temp_tables t
        JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema" AND tp."TableName" = t."Name" AND tp."IndexName" IS NULL
       WHERE tp."ProductName" <> p_ProductName
         AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                          WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'))
       ORDER BY 1, 2, 3
    LOOP
      RAISE NOTICE '  Table %.% no longer exists: creating it clears the ownership record of product [%]', gone."Schema", gone."TableName", gone."ProductName";
    END LOOP;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    IF EXISTS (SELECT 1
                 FROM temp_tables t
                 JOIN "SchemaSmith"."ProductOwnership" tp ON t."Schema" = tp."Schema" AND tp."IndexName" IS NULL -- table level ownership
                                                  AND (tp."TableName" = t."Name"
                                                   OR (COALESCE(t."OldName", '') <> '' AND tp."TableName" = t."OldName"
                                                       AND NOT EXISTS (SELECT 1 FROM information_schema.tables it WHERE it.table_schema = t."Schema" AND it.table_name = t."Name")))
                 WHERE tp."ProductName" <> p_ProductName
                   AND EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                                WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'))) THEN
        RAISE EXCEPTION 'One or more tables in this quench are already owned by another product';
    END IF;

    -- Per-iteration ownership scope. p_SchemaName non-empty => schema-template iteration:
    -- restrict to rows in THIS schema so a TenantBody iteration for tenant_acme cannot
    -- propose drops against tenant_beta tables. p_SchemaName empty => regular template: its own
    -- rows, and the product's in the schemas it declares tables in, so it never reaches a schema
    -- template's tenant schemas. Its own rows count even when it declares no table any more.
    RAISE NOTICE 'Collect Existing Column Definitions';
    DROP TABLE IF EXISTS temp_product_ownership;
    CREATE TEMPORARY TABLE temp_product_ownership AS
      SELECT "Schema", "TableName", "IndexName", "PreventDrop"
        FROM "SchemaSmith"."ProductOwnership" po
        WHERE "ProductName" = p_ProductName
          AND (p_SchemaName = '' OR "Schema" = p_SchemaName)
          AND (p_SchemaName <> '' OR po.template_name = p_TemplateName
               OR EXISTS (SELECT 1 FROM temp_tables t WHERE t."Schema" = po."Schema"));

    -- A table replaced by a same-named view (or dropped) out of band is no longer the product's table: leaving its row
    -- made drop-by-absence drop the view as a table. FixupTableOwnership prunes the persistent row by the same test.
    DELETE FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                         WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p'))
        AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");

    -- A table this package now declares as a partition is owned through its parent, not as a table of its own: left
    -- here it read as a table removed from the product, which the partition data-loss guard refuses on every deploy.
    DELETE FROM temp_product_ownership tp
      WHERE EXISTS (SELECT 1 FROM temp_partitions p WHERE p."TableSchema" = tp."Schema" AND p."Name" = tp."TableName");

END $$;
