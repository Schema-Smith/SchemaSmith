-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Same template_name scoping as FixupTableOwnership -- see that file for the rationale.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."FixupMaterializedViewOwnership"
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
BEGIN
  -- WhatIf is read-only: ownership bookkeeping is a real mutation, so skip it entirely (#303).
  IF p_WhatIf THEN RETURN; END IF;
  -- A view this template declares that the product recorded under another template has moved here: its row follows it, so
  -- the template it left no longer drops it. As FixupTableOwnership.
  UPDATE "SchemaSmith"."ProductOwnership" po
     SET template_name = p_TemplateName
    FROM temp_materialized_views t
   WHERE po."Schema" = t."Schema"
     AND po."TableName" = t."Name"
     AND po."ProductName" = p_ProductName
     AND po.template_name <> p_TemplateName;

  RAISE NOTICE 'Add missing Product ownership to materialized views';
  -- The unique key has no template, so any row for the view suppresses the insert.
  INSERT INTO "SchemaSmith"."ProductOwnership"
    ("Schema", "TableName", "IndexName", "ProductName", template_name)
    SELECT t."Schema", t."Name", NULL, p_ProductName, p_TemplateName
      FROM temp_materialized_views t
      WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                          WHERE po."Schema" = t."Schema"
                            AND po."TableName" = t."Name"
                            AND po."IndexName" IS NULL);

  -- The declared indexes too, so that one that leaves the package can be told from one made by hand.
  INSERT INTO "SchemaSmith"."ProductOwnership"
    ("Schema", "TableName", "IndexName", "ProductName", template_name)
    SELECT DISTINCT i."ViewSchema", i."ViewName", i."Name", p_ProductName, p_TemplateName
      FROM temp_mv_indexes i
      JOIN temp_materialized_views t ON t."Schema" = i."ViewSchema" AND t."Name" = i."ViewName"
      WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                          WHERE po."Schema" = i."ViewSchema"
                            AND po."TableName" = i."ViewName"
                            AND po."IndexName" = i."Name");
  -- An index's row goes with the index, so one a setting kept can still be dropped by a later run.
  DELETE FROM "SchemaSmith"."ProductOwnership" po
    WHERE po."ProductName" = p_ProductName
      AND po."IndexName" IS NOT NULL
      AND po.template_name = p_TemplateName
      AND (p_SchemaName = '' OR po."Schema" = p_SchemaName)
      AND (EXISTS (SELECT 1 FROM temp_materialized_views t WHERE t."Schema" = po."Schema" AND t."Name" = po."TableName")
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                           WHERE n.nspname = po."Schema" AND c.relname = po."TableName"))
      AND NOT EXISTS (SELECT 1
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_index x ON x.indrelid = c.oid
                        JOIN pg_catalog.pg_class i ON i.oid = x.indexrelid
                        WHERE n.nspname = po."Schema"
                          AND c.relname = po."TableName"
                          AND i.relname = po."IndexName");

  -- Per-iteration scope (see FixupTableOwnership for rationale).
  -- The product's table rows sit beside its view rows, and a run may not have read the table declarations or may have
  -- kept a table the package no longer has. So a table's row goes only with the table, as FixupTableOwnership decides.
  -- A view the run kept (DropViewsRemovedFromProduct off, or PreventDrop) keeps its row too, so a later run can drop it.
  RAISE NOTICE 'Remove Product Ownership for Obsolete Materialized Views';
  DELETE FROM "SchemaSmith"."ProductOwnership" po
    WHERE "ProductName" = p_ProductName
      AND "IndexName" IS NULL
      AND template_name = p_TemplateName
      AND (p_SchemaName = '' OR po."Schema" = p_SchemaName)
      AND NOT EXISTS (SELECT 1
                        FROM temp_materialized_views t
                        WHERE t."Schema" = po."Schema"
                          AND t."Name" = po."TableName")
      AND NOT EXISTS (SELECT 1
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = po."Schema"
                          AND c.relname = po."TableName"
                          AND c.relkind IN ('r', 'p', 'm'));
END $$;
