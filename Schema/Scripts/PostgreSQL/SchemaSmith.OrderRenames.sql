-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Which declared renames run, and in which order. The caller's temp_rename_plan holds the renames whose old name is in use
-- now, with whether the new one is (TableName is '' for a table). A rename onto a free name runs first; each pass after it
-- takes the renames onto a name the pass before freed. What is left (both names in use, or names that exchange) is removed.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."OrderRenames"()
LANGUAGE plpgsql
SET jit = 'off'
AS $$
DECLARE
  v_Pass INT = 1;
  v_Found INT;
BEGIN
  UPDATE temp_rename_plan SET "Pass" = 1 WHERE NOT "NameLive";
  GET DIAGNOSTICS v_Found = ROW_COUNT;
  WHILE v_Found > 0 LOOP
    UPDATE temp_rename_plan p
       SET "Pass" = v_Pass + 1
     WHERE p."Pass" IS NULL
       AND EXISTS (SELECT 1 FROM temp_rename_plan f WHERE f."Schema" = p."Schema" AND f."TableName" = p."TableName" AND f."OldName" = p."Name" AND f."Pass" = v_Pass)
       AND NOT EXISTS (SELECT 1 FROM temp_rename_plan o WHERE o."Schema" = p."Schema" AND o."TableName" = p."TableName" AND o."OldName" = p."OldName" AND o."Pass" IS NOT NULL);
    GET DIAGNOSTICS v_Found = ROW_COUNT;
    v_Pass = v_Pass + 1;
  END LOOP;
  DELETE FROM temp_rename_plan WHERE "Pass" IS NULL;
END $$;

-- The table renames still to come, in temp_rename_plan.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."PlanTableRenames"()
LANGUAGE plpgsql
SET jit = 'off'
AS $$
BEGIN
  DROP TABLE IF EXISTS temp_rename_plan;
  CREATE TEMPORARY TABLE temp_rename_plan AS
    SELECT t."Schema"::TEXT AS "Schema", ''::TEXT AS "TableName", t."OldName"::TEXT AS "OldName", t."Name"::TEXT AS "Name",
           EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = t."Schema" AND c.relname = t."Name" AND c.relkind IN ('r', 'p', 'v', 'm', 'f')) AS "NameLive",
           NULL::INT AS "Pass"
      FROM temp_tables t
     WHERE COALESCE(t."OldName", '') <> ''
       AND EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = t."Schema" AND c.relname = t."OldName" AND c.relkind IN ('r', 'p', 'v', 'm', 'f'));
  CALL "SchemaSmith"."OrderRenames"();
END $$;
