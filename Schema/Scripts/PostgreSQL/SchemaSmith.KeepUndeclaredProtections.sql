-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- What a package leaves out about row-level security stays as it is on the server: the working set takes the live value, so
-- every later step reads it as declared, and a warning names it. A declared value that lets more rows be read is warned of
-- too. The parse calls it last, so every step of a run, a resumed one included, starts from the answer; a table is read under
-- its declared name, or under OldName while its rename is still to come. With PreventDrop on (schemasmith.prevent_drop, which
-- the caller of the parse sets) a policy the package does not declare is taken from the server whole, so no step drops it for good.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."KeepUndeclaredProtections"()
LANGUAGE plpgsql
SET jit = 'off'
AS $$
DECLARE
  v_Line RECORD;
BEGIN
  CALL "SchemaSmith"."PlanTableRenames"();
  DROP TABLE IF EXISTS temp_live_protections;
  CREATE TEMPORARY TABLE temp_live_protections AS
    SELECT t."_RowId", t."Schema", t."Name", c.relname AS "LiveName", c.relrowsecurity, c.relforcerowsecurity
      FROM temp_tables t
      LEFT JOIN temp_rename_plan r ON r."Schema" = t."Schema" AND r."Name" = t."Name"
      JOIN pg_catalog.pg_class c ON c.oid = to_regclass(QUOTE_IDENT(t."Schema") || '.' || QUOTE_IDENT(COALESCE(r."OldName", t."Name")))
     WHERE c.relkind IN ('r', 'p')
       -- A name a rename frees is not this table's yet.
       AND (r."Name" IS NOT NULL OR NOT EXISTS (SELECT 1 FROM temp_rename_plan f WHERE f."Schema" = t."Schema" AND f."OldName" = t."Name"));

  FOR v_Line IN
    SELECT CASE WHEN s."Declared" IS NULL
                THEN '  WARNING: Kept ' || s."What" || ' on ' || s."Schema" || '.' || s."Name" || ': the package does not set it. "' || s."Property" || '": true declares it, "' || s."Property" || '": false switches it off'
                ELSE '  WARNING: Switching ' || s."What" || ' off on ' || s."Schema" || '.' || s."Name" || ', as the package declares: ' || s."Effect" END AS "Text"
      FROM (SELECT t."Schema", t."Name", v."What", v."Property", v."Effect", v."Declared", v."Position"
              FROM temp_tables t
              JOIN temp_live_protections c ON c."_RowId" = t."_RowId"
              CROSS JOIN LATERAL (VALUES (1, 'row-level security', 'RowLevelSecurity', 'every role that may read the table reads every row', t."RowLevelSecurity", c.relrowsecurity),
                                         (2, 'forced row-level security', 'ForceRowLevelSecurity', 'the policies no longer bind the table''s owner', t."ForceRowLevelSecurity", c.relforcerowsecurity))
                                 AS v("Position", "What", "Property", "Effect", "Declared", "Live")
             WHERE v."Live" AND v."Declared" IS DISTINCT FROM TRUE) s
     ORDER BY s."Schema", s."Name", s."Position"
  LOOP
    RAISE WARNING '%', v_Line."Text";
  END LOOP;

  UPDATE temp_tables t
     SET "RowLevelSecurity" = COALESCE(t."RowLevelSecurity", c.relrowsecurity),
         "ForceRowLevelSecurity" = COALESCE(t."ForceRowLevelSecurity", c.relforcerowsecurity)
    FROM temp_live_protections c
   WHERE c."_RowId" = t."_RowId";
  UPDATE temp_tables SET "RowLevelSecurity" = COALESCE("RowLevelSecurity", FALSE), "ForceRowLevelSecurity" = COALESCE("ForceRowLevelSecurity", FALSE)
   WHERE "RowLevelSecurity" IS NULL OR "ForceRowLevelSecurity" IS NULL;

  FOR v_Line IN
    SELECT '  WARNING: Kept policy ' || p."TableSchema" || '.' || p."TableName" || '.' || p."Name" || ' ' ||
           CONCAT_WS(' and ', CASE WHEN p."KeptKind" THEN 'RESTRICTIVE' END, CASE WHEN p."KeptCommand" THEN 'on ' || p."LiveCommand" END, CASE WHEN p."KeptRoles" THEN 'for ' || p."LiveRoles" END) ||
           ': the package does not set ' || CONCAT_WS(' and ', CASE WHEN p."KeptKind" THEN 'Permissive' END, CASE WHEN p."KeptCommand" THEN 'Command' END, CASE WHEN p."KeptRoles" THEN 'Roles' END) ||
           '. ' || CONCAT_WS(', ', CASE WHEN p."KeptKind" THEN '"Permissive": "PERMISSIVE" makes it permissive' END, CASE WHEN p."KeptCommand" THEN '"Command": "ALL" applies it to every command' END, CASE WHEN p."KeptRoles" THEN '"Roles": "PUBLIC" applies it to every role' END) AS "Text"
      FROM (SELECT tp."TableSchema", tp."TableName", tp."Name",
                   tp."Permissive" IS NULL AND UPPER(pol.permissive COLLATE "C") <> 'PERMISSIVE' AS "KeptKind",
                   tp."Command" IS NULL AND UPPER(pol.cmd COLLATE "C") <> 'ALL' AS "KeptCommand",
                   UPPER(pol.cmd COLLATE "C") AS "LiveCommand",
                   tp."Roles" IS NULL AND NOT 'public' = ANY(pol.roles) AS "KeptRoles",
                   (SELECT STRING_AGG(QUOTE_IDENT(r), ', ' ORDER BY o) FROM UNNEST(pol.roles) WITH ORDINALITY AS u(r, o)) AS "LiveRoles"
              FROM temp_policies tp
              JOIN temp_live_protections c ON c."Schema" = tp."TableSchema" AND c."Name" = tp."TableName"
              JOIN pg_policies pol ON pol.schemaname = c."Schema" AND pol.tablename = c."LiveName" AND pol.policyname = tp."Name") p
     WHERE p."KeptKind" OR p."KeptCommand" OR p."KeptRoles"
     ORDER BY p."TableSchema", p."TableName", p."Name"
  LOOP
    RAISE WARNING '%', v_Line."Text";
  END LOOP;

  FOR v_Line IN
    SELECT '  WARNING: Policy ' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" ||
           ' becomes PERMISSIVE, as the package declares: it adds rows a role may reach, where it took them away' AS "Text"
      FROM temp_policies tp
      JOIN temp_live_protections c ON c."Schema" = tp."TableSchema" AND c."Name" = tp."TableName"
              JOIN pg_policies pol ON pol.schemaname = c."Schema" AND pol.tablename = c."LiveName" AND pol.policyname = tp."Name"
     WHERE tp."Permissive" = 'PERMISSIVE' AND UPPER(pol.permissive COLLATE "C") = 'RESTRICTIVE'
     ORDER BY tp."TableSchema", tp."TableName", tp."Name"
  LOOP
    RAISE WARNING '%', v_Line."Text";
  END LOOP;

  UPDATE temp_policies tp
     SET "Permissive" = COALESCE(tp."Permissive", UPPER(pol.permissive COLLATE "C")),
         "Command" = COALESCE(tp."Command", UPPER(pol.cmd COLLATE "C")),
         "Roles" = COALESCE(tp."Roles", (SELECT STRING_AGG(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE QUOTE_IDENT(r) END, ', ' ORDER BY o) FROM UNNEST(pol.roles) WITH ORDINALITY AS u(r, o)))
    FROM temp_live_protections c
    JOIN pg_policies pol ON pol.schemaname = c."Schema" AND pol.tablename = c."LiveName"
   WHERE c."Schema" = tp."TableSchema" AND c."Name" = tp."TableName" AND pol.policyname = tp."Name"
     AND (tp."Permissive" IS NULL OR tp."Command" IS NULL OR tp."Roles" IS NULL);
  UPDATE temp_policies SET "Permissive" = COALESCE("Permissive", 'PERMISSIVE'), "Command" = COALESCE("Command", 'ALL'), "Roles" = COALESCE("Roles", 'PUBLIC')
   WHERE "Permissive" IS NULL OR "Command" IS NULL OR "Roles" IS NULL;

  IF current_setting('schemasmith.prevent_drop', true) = 'on' THEN
    INSERT INTO temp_policies ("TableSchema", "TableName", "Name", "Permissive", "Command", "Roles", "UsingExpression", "WithCheckExpression",
                               "ShouldApplyExpression", "VariantName", "Description", "Kept")
      SELECT c."Schema", c."Name", pol.policyname, UPPER(pol.permissive COLLATE "C"), UPPER(pol.cmd COLLATE "C"),
             (SELECT STRING_AGG(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE QUOTE_IDENT(r) END, ', ' ORDER BY o) FROM UNNEST(pol.roles) WITH ORDINALITY AS u(r, o)),
             COALESCE("SchemaSmith"."StripParenWrapping"(pol.qual), ''), COALESCE("SchemaSmith"."StripParenWrapping"(pol.with_check), ''), '', '',
             (SELECT OBJ_DESCRIPTION(o.oid, 'pg_policy') FROM pg_policy o
               WHERE o.polname = pol.policyname AND o.polrelid = to_regclass(QUOTE_IDENT(c."Schema") || '.' || QUOTE_IDENT(c."LiveName"))), TRUE
        FROM pg_policies pol
        JOIN temp_live_protections c ON c."Schema" = pol.schemaname AND c."LiveName" = pol.tablename
       WHERE NOT EXISTS (SELECT 1 FROM temp_policies tp
                          WHERE tp."TableSchema" = c."Schema" AND tp."TableName" = c."Name" AND tp."Name" = pol.policyname);
    FOR v_Line IN
      SELECT '  WARNING: Kept policy ' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ', which the package does not declare: ' ||
             'PreventDrop is on. Declare it, or drop it by hand' AS "Text"
        FROM temp_policies tp WHERE tp."Kept" ORDER BY tp."TableSchema", tp."TableName", tp."Name"
    LOOP
      RAISE WARNING '%', v_Line."Text";
    END LOOP;
  END IF;

  FOR v_Line IN
    SELECT '  WARNING: Dropping policy ' || pol.schemaname || '.' || pol.tablename || '.' || pol.policyname || ', which the package does not declare' AS "Text"
      FROM pg_policies pol
      JOIN temp_live_protections c ON c."Schema" = pol.schemaname AND c."LiveName" = pol.tablename
     WHERE NOT EXISTS (SELECT 1 FROM temp_policies tp
                        WHERE tp."TableSchema" = c."Schema" AND tp."TableName" = c."Name" AND tp."Name" = pol.policyname)
     ORDER BY pol.schemaname, pol.tablename, pol.policyname
  LOOP
    RAISE WARNING '%', v_Line."Text";
  END LOOP;
  DROP TABLE IF EXISTS temp_live_protections;
END $$;
