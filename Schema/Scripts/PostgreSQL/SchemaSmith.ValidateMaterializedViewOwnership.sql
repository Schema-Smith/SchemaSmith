-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Same template_name scoping as ValidateTableOwnership. The conflict-detection JOIN
-- intentionally does NOT filter on template_name - a cross-product conflict is a cross-product
-- conflict regardless of which template was claiming the materialized view.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ValidateMaterializedViewOwnership"
(p_ProductName VARCHAR(50),
 p_WhatIf BOOLEAN = FALSE,
 p_TemplateName VARCHAR(256) = '')
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  gone RECORD;
BEGIN
    -- A row whose view is gone (dropped by hand) refuses nothing: MaterializedViewQuench clears it next.
    RAISE NOTICE 'Validate Materialized View Ownership';
    SELECT STRING_AGG('RAISE NOTICE ''  Materialized View %.% owned by different product. [%] <> [%]'', ''' || REPLACE((tp."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."ProductName")::TEXT, '''', '''''') || ''', ''' || REPLACE((p_ProductName)::TEXT, '''', '''''') || ''';', CHR(10))
      INTO sql_script
      FROM temp_materialized_views t
      JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema"
                                              AND tp."TableName" = t."Name"
                                              AND tp."IndexName" IS NULL
      WHERE tp."ProductName" <> p_ProductName
        AND EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                     WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'));
    FOR gone IN
      SELECT DISTINCT tp."Schema", tp."TableName", tp."ProductName"
        FROM temp_materialized_views t
        JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema" AND tp."TableName" = t."Name" AND tp."IndexName" IS NULL
       WHERE tp."ProductName" <> p_ProductName
         AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                          WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'))
       ORDER BY 1, 2, 3
    LOOP
      RAISE NOTICE '  Materialized View %.% no longer exists: creating it clears the ownership record of product [%]', gone."Schema", gone."TableName", gone."ProductName";
    END LOOP;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    IF EXISTS (SELECT 1
                 FROM temp_materialized_views t
                 JOIN "SchemaSmith"."ProductOwnership" tp ON t."Schema" = tp."Schema" AND t."Name" = tp."TableName" AND tp."IndexName" IS NULL
                 WHERE tp."ProductName" <> p_ProductName
                   AND EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                                WHERE n.nspname = tp."Schema" AND c.relname = tp."TableName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'))) THEN
        RAISE EXCEPTION 'One or more materialized views in this quench are already owned by another product';
    END IF;

END $$;
