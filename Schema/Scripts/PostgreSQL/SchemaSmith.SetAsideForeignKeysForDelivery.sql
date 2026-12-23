-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- A package's rows fit its foreign keys as declared, and a key whose definition changed can refuse them until ForeignKeyQuench
-- replaces it, after the table data. So such a key comes off here, recorded for a deploy that fails to put back
-- (RestoreSetAsideForeignKeys), and ForeignKeyQuench adds it as declared.
-- p_Delivered names the tables that take rows, as [["schema","table"], ...]: a key between two others keeps its place. NULL
-- when scripts write rows too, as nothing says which tables they touch.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."SetAsideForeignKeysForDelivery"(p_WhatIf BOOLEAN, p_OnlineApply TEXT, p_Delivered TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  v_Sql TEXT;
  v_SearchPath TEXT;
BEGIN
  CALL "SchemaSmith"."ChangedForeignKeys"(p_WhatIf, p_OnlineApply);
  -- pg_get_constraintdef leaves out the schema of a table the search path finds, so the path is emptied for the read.
  v_SearchPath := current_setting('search_path');
  PERFORM set_config('search_path', 'pg_catalog', TRUE);
  DROP TABLE IF EXISTS pg_temp.temp_delivery_keys;
  CREATE TEMPORARY TABLE temp_delivery_keys AS
    SELECT pn.nspname::TEXT AS "ChildSchema", pc.relname::TEXT AS "ChildTable", con.conname::TEXT AS "KeyName",
           fn.nspname::TEXT AS "ParentSchema", fc.relname::TEXT AS "ParentTable",
           REGEXP_REPLACE(pg_get_constraintdef(con.oid), '\s+NOT VALID$', '') AS "Definition", con.convalidated AS "WasTrusted",
           (SELECT json_agg(a.attname::TEXT ORDER BY k.ord)::TEXT
              FROM UNNEST(con.conkey) WITH ORDINALITY AS k(attnum, ord)
              JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum) AS "ChildColumnNames",
           (SELECT json_agg(a.attname::TEXT ORDER BY k.ord)::TEXT
              FROM UNNEST(con.confkey) WITH ORDINALITY AS k(attnum, ord)
              JOIN pg_catalog.pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum) AS "ReferencedColumnNames",
           CASE con.confdeltype WHEN 'r' THEN 'RESTRICT' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'd' THEN 'SET DEFAULT' ELSE 'NO ACTION' END AS "DeleteAction",
           CASE con.confupdtype WHEN 'r' THEN 'RESTRICT' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'd' THEN 'SET DEFAULT' ELSE 'NO ACTION' END AS "UpdateAction",
           CASE con.confmatchtype WHEN 'f' THEN 'FULL' ELSE 'SIMPLE' END AS "MatchType",
           (SELECT json_agg(a.attname::TEXT ORDER BY k.ord)::TEXT
              FROM jsonb_array_elements_text(CASE WHEN jsonb_typeof(to_jsonb(con) -> 'confdelsetcols') = 'array' THEN to_jsonb(con) -> 'confdelsetcols' ELSE '[]' END) WITH ORDINALITY AS k(attnum, ord)
              JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum::SMALLINT) AS "DeleteSetColumnNames",
           COALESCE((to_jsonb(con) ->> 'conperiod')::BOOLEAN, FALSE) AS "IsPeriod",
           con.condeferrable AS "IsDeferrable", con.condeferred AS "InitiallyDeferred"
      FROM pg_temp.temp_fk_to_replace r
      JOIN pg_catalog.pg_namespace pn ON pn.nspname = r."TableSchema"
      JOIN pg_catalog.pg_class pc ON pc.relnamespace = pn.oid AND pc.relname = r."TableName"
      JOIN pg_catalog.pg_constraint con ON con.conrelid = pc.oid AND con.contype = 'f' AND con.conname = r."Name" AND con.conparentid = 0
      JOIN pg_catalog.pg_class fc ON fc.oid = con.confrelid
      JOIN pg_catalog.pg_namespace fn ON fn.oid = fc.relnamespace
     WHERE p_Delivered IS NULL
        OR EXISTS (SELECT 1 FROM jsonb_array_elements(p_Delivered::jsonb) d
                    WHERE (d ->> 0 = pn.nspname AND d ->> 1 = pc.relname) OR (d ->> 0 = fn.nspname AND d ->> 1 = fc.relname));
  PERFORM set_config('search_path', v_SearchPath, TRUE);
  DROP TABLE IF EXISTS pg_temp.temp_fk_to_replace;
  IF NOT EXISTS (SELECT 1 FROM pg_temp.temp_delivery_keys) THEN
    RETURN;
  END IF;

  RAISE NOTICE 'Take Changed Foreign Keys Off For The Table Data';
  IF NOT p_WhatIf THEN
    -- Held until the foreign-key pass ends, as a table rebuild holds it: it tells another deploy that these records are a
    -- running deploy's.
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_locks l
                    WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ShareLock' AND l.objsubid = 2
                      AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) THEN
      PERFORM pg_advisory_lock_shared(hashtext('SchemaSmith:RebuildSetAside'), 0);
    END IF;
    -- In one transaction with the drops, so a key is never gone without its record.
    DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys" s
     USING pg_temp.temp_delivery_keys k
     WHERE s."ChildSchema" = k."ChildSchema" AND s."ChildTable" = k."ChildTable" AND s."KeyName" = k."KeyName";
    INSERT INTO "SchemaSmith"."RebuildSetAsideForeignKeys" ("ChildSchema", "ChildTable", "KeyName", "ParentSchema", "ParentTable", "ChildColumnNames",
                                                            "ReferencedColumnNames", "DeleteAction", "UpdateAction", "DeleteSetColumnNames", "IsPeriod", "MatchType", "IsDeferrable",
                                                            "InitiallyDeferred", "WasTrusted", "Declared", "ForDelivery")
      SELECT k."ChildSchema", k."ChildTable", k."KeyName", k."ParentSchema", k."ParentTable", k."ChildColumnNames",
             k."ReferencedColumnNames", k."DeleteAction", k."UpdateAction", k."DeleteSetColumnNames", k."IsPeriod", k."MatchType", k."IsDeferrable",
             k."InitiallyDeferred", k."WasTrusted", TRUE, TRUE
        FROM pg_temp.temp_delivery_keys k;
    -- Same definition as in "SchemaSmith"."RebuildTable" and "SchemaSmith"."ForeignKeyQuench".
    CREATE TEMPORARY TABLE IF NOT EXISTS temp_setaside_this_run (
      "ChildSchema" TEXT NOT NULL, "ChildTable" TEXT NOT NULL, "KeyName" TEXT NOT NULL,
      "ParentSchema" TEXT NOT NULL, "ParentTable" TEXT NOT NULL, "Definition" TEXT NOT NULL, "WasTrusted" BOOLEAN NOT NULL,
      PRIMARY KEY ("ChildSchema", "ChildTable", "KeyName"));
    DELETE FROM temp_setaside_this_run m
     USING pg_temp.temp_delivery_keys k
     WHERE m."ChildSchema" = k."ChildSchema" AND m."ChildTable" = k."ChildTable" AND m."KeyName" = k."KeyName";
    INSERT INTO temp_setaside_this_run ("ChildSchema", "ChildTable", "KeyName", "ParentSchema", "ParentTable", "Definition", "WasTrusted")
      SELECT k."ChildSchema", k."ChildTable", k."KeyName", k."ParentSchema", k."ParentTable", k."Definition", k."WasTrusted"
        FROM pg_temp.temp_delivery_keys k;
  END IF;
  SELECT STRING_AGG('RAISE NOTICE ''  Taking foreign key % off until the table data is in; it is then added as declared'', ' || quote_literal(k."ChildSchema" || '.' || k."ChildTable" || '.' || k."KeyName") || ';' || CHR(10) ||
                    'ALTER TABLE ' || quote_ident(k."ChildSchema") || '.' || quote_ident(k."ChildTable") || ' DROP CONSTRAINT ' || quote_ident(k."KeyName") || ';', CHR(10))
    INTO v_Sql
    FROM pg_temp.temp_delivery_keys k;
  CALL "SchemaSmith"."ExecuteOrDebug"(v_Sql, p_WhatIf);
  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
    SELECT pg_backend_pid(), 'foreignKey', k."ChildSchema" || '.' || k."ChildTable" || '.' || k."KeyName", CASE WHEN p_WhatIf THEN 'wouldDrop' ELSE 'dropped' END, 'forTableData'
      FROM pg_temp.temp_delivery_keys k;
  DROP TABLE IF EXISTS pg_temp.temp_delivery_keys;
END
$$;
