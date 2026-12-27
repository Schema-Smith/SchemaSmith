-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- OnlineApply: a CONCURRENTLY statement cannot run inside a transaction block, and every quench procedure is one, so
-- the procedure queues it here and SchemaQuench runs the queue on the same session once the procedure returns, each
-- statement on its own, then its FollowUp (the attach, the change row). CleanupIndex names the index a failed build
-- leaves behind, invalid, so the retry can drop it first. A statement already queued is not queued again.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."DeferOnlineWork"(p_Description TEXT, p_Statement TEXT, p_CleanupIndex TEXT, p_FollowUp TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  IF to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    CREATE TEMPORARY TABLE temp_deferred_online_work ("Seq" INT GENERATED ALWAYS AS IDENTITY, "Description" TEXT, "Statement" TEXT,
                                                      "CleanupIndex" TEXT, "FollowUp" TEXT, "OnFailure" TEXT);
  END IF;
  IF NOT EXISTS (SELECT 1 FROM temp_deferred_online_work WHERE "Statement" = p_Statement) THEN
    INSERT INTO temp_deferred_online_work ("Description", "Statement", "CleanupIndex", "FollowUp", "OnFailure")
      VALUES (p_Description, p_Statement, p_CleanupIndex, p_FollowUp, NULL);
  END IF;
END $$;

-- The same, for a statement that fails for good: OnFailure then takes away what the queued work added for it (the scratch
-- check or key a refused validation leaves), so a refused change leaves the table as it was. A name of its own, because an
-- added parameter on DeferOnlineWork would clash with the previous release's form when that release kindles again.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."DeferOnlineWorkWithUndo"(p_Description TEXT, p_Statement TEXT, p_FollowUp TEXT, p_OnFailure TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  CALL "SchemaSmith"."DeferOnlineWork"(p_Description, p_Statement, NULL, p_FollowUp);
  UPDATE temp_deferred_online_work SET "OnFailure" = p_OnFailure WHERE "Statement" = p_Statement;
END $$;

-- A check or foreign key the deploy adds NOT VALID is noted in ExpressionMap until it is validated, so a deploy that stops
-- in between is not taken for finished: ConstraintStateQuench validates what is noted, where the package does not say
-- Validated. One that is NOT VALID and not noted was left so by someone else, and stays as it is.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."NotePendingValidation"(p_Schema TEXT, p_Table TEXT, p_Name TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  INSERT INTO "SchemaSmith"."ExpressionMap"
    ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText", "PlatformName", "EngineVersion", "UpdatedUtc")
    VALUES (p_Schema, p_Table, 'CONSTRAINT', p_Name, 'validation', 'pending', '', 'PostgreSQL', current_setting('server_version'), now())
  ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot") DO NOTHING;
END $$;

CREATE OR REPLACE FUNCTION "SchemaSmith"."ForgetPendingValidation"(p_Schema TEXT, p_Table TEXT, p_Name TEXT) RETURNS TEXT
    LANGUAGE sql IMMUTABLE
AS $$
  SELECT 'DELETE FROM "SchemaSmith"."ExpressionMap" WHERE "ObjectSchema" = ' || quote_literal(p_Schema) || ' AND "ObjectTable" = ' || quote_literal(p_Table) ||
         ' AND "ObjectKind" = ''CONSTRAINT'' AND "ObjectName" = ' || quote_literal(p_Name) || ' AND "Slot" = ''validation'';'
$$;

-- Queues the validation of a constraint just added NOT VALID, and notes it as pending until that has run.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."DeferValidation"(p_Description TEXT, p_Statement TEXT, p_Schema TEXT, p_Table TEXT, p_Name TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  CALL "SchemaSmith"."NotePendingValidation"(p_Schema, p_Table, p_Name);
  CALL "SchemaSmith"."DeferOnlineWork"(p_Description, p_Statement, NULL, "SchemaSmith"."ForgetPendingValidation"(p_Schema, p_Table, p_Name));
END $$;

CREATE OR REPLACE FUNCTION "SchemaSmith"."OnlineWorkQueued"(p_Statement TEXT) RETURNS BOOLEAN
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  v_queued BOOLEAN;
BEGIN
  IF to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    RETURN FALSE;
  END IF;
  EXECUTE 'SELECT EXISTS (SELECT 1 FROM pg_temp.temp_deferred_online_work WHERE "Statement" = $1)' INTO v_queued USING p_Statement;
  RETURN v_queued;
END $$;

-- What was applied is recorded once it is applied: behind the queue where there is one, so a change the rows refuse there
-- is not paired with the old object that is still live, which would read as unchanged from then on.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ExpressionMapRecordWhenApplied"(p_WhatIf BOOLEAN)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  IF p_WhatIf OR to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    CALL "SchemaSmith"."ExpressionMapRecord"(p_WhatIf);
    RETURN;
  END IF;
  -- Behind everything queued so far, a queue an earlier call left included.
  DELETE FROM temp_deferred_online_work WHERE "Statement" = 'CALL "SchemaSmith"."ExpressionMapRecord"(FALSE);';
  CALL "SchemaSmith"."DeferOnlineWork"('Recording the applied expressions', 'CALL "SchemaSmith"."ExpressionMapRecord"(FALSE);', NULL, NULL);
END $$;

-- The temporary index, check or foreign key an online replace that was stopped left on a table in the package. Each one
-- refuses rows the object in force allows, so it is dropped, and a preview or a drift check reports it. Only a name made
-- for an object of that table (the hash of its name): another object that merely looks like one is not touched.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ClearStoppedSwaps"(p_Kind TEXT, p_WhatIf BOOLEAN, p_OnlineApply TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT;
BEGIN
  DROP TABLE IF EXISTS temp_stopped_swaps;
  CREATE TEMPORARY TABLE temp_stopped_swaps AS
    SELECT tt."Schema" AS "TableSchema", tt."Name" AS "TableName", i.relname::TEXT AS "Scratch", 'index' AS "ObjectType",
           "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tt."Schema", tt."Name", 'index') IS NOT DISTINCT FROM 'online' AS "Online"
      FROM temp_tables tt
      JOIN pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name"))
      JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname ~ '^ss_swap_[0-9a-f]{16}$'
     WHERE p_Kind = 'index'
       AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = idx.indexrelid AND con.conrelid = idx.indrelid)
    UNION ALL
    SELECT tt."Schema", tt."Name", con.conname::TEXT, CASE WHEN con.contype = 'f' THEN 'foreignKey' ELSE 'constraint' END, FALSE
      FROM temp_tables tt
      JOIN pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name"))
                            AND con.conparentid = 0
     WHERE (p_Kind = 'check' AND con.contype = 'c' AND con.conname ~ '^ss_swapc_[0-9a-f]{16}$')
        OR (p_Kind = 'foreignKey' AND con.contype = 'f' AND con.conname ~ '^ss_swapf_[0-9a-f]{16}$');
  IF NOT EXISTS (SELECT 1 FROM temp_stopped_swaps) THEN RETURN; END IF;

  CREATE TEMPORARY TABLE IF NOT EXISTS temp_swap_owners ("TableSchema" TEXT, "TableName" TEXT, "Name" TEXT);
  TRUNCATE temp_swap_owners;
  INSERT INTO temp_swap_owners
    SELECT s."TableSchema", s."TableName", c.relname
      FROM (SELECT DISTINCT "TableSchema", "TableName" FROM temp_stopped_swaps) s
      JOIN pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName"))
      JOIN pg_class c ON c.oid = idx.indexrelid
    UNION
    SELECT s."TableSchema", s."TableName", con.conname
      FROM (SELECT DISTINCT "TableSchema", "TableName" FROM temp_stopped_swaps) s
      JOIN pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName"))
    UNION
    SELECT "Schema", "TableName", "IndexName" FROM "SchemaSmith"."PendingIndexSwaps";
  IF p_Kind = 'index' THEN
    INSERT INTO temp_swap_owners SELECT "TableSchema", "TableName", "Name" FROM temp_indexes;
  ELSIF p_Kind = 'check' THEN
    INSERT INTO temp_swap_owners SELECT "TableSchema", "TableName", "Name" FROM temp_checks;
  ELSE
    INSERT INTO temp_swap_owners SELECT "TableSchema", "TableName", "Name" FROM temp_fks;
  END IF;
  DELETE FROM temp_stopped_swaps s
   WHERE NOT EXISTS (SELECT 1 FROM temp_swap_owners o
                      WHERE o."TableSchema" = s."TableSchema" AND o."TableName" = s."TableName"
                        AND RIGHT(s."Scratch", 16) = LEFT(md5(o."TableSchema" || '.' || o."TableName" || '.' || o."Name"), 16));

  SELECT STRING_AGG('RAISE NOTICE ''  Clearing % % that a stopped online change left'', ' || quote_literal(CASE s."ObjectType" WHEN 'foreignKey' THEN 'foreign key' WHEN 'constraint' THEN 'check' ELSE 'index' END) || ', ' ||
                    quote_literal(v."Label") || ';' || CHR(10) ||
                    CASE WHEN s."Online" AND NOT p_WhatIf
                         THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Clearing a scratch index ' || s."TableSchema" || '.' || s."Scratch") || ', ' ||
                              quote_literal(v."Statement") || ', NULL, ' || quote_literal(v."Audit") || ');'
                         ELSE v."Statement" || CHR(10) || v."Audit" END, CHR(10))
    INTO sql_script
    FROM temp_stopped_swaps s
    CROSS JOIN LATERAL (SELECT s."TableSchema" || '.' || s."TableName" || '.' || s."Scratch" AS "Label",
                               CASE WHEN s."ObjectType" = 'index'
                                    THEN 'DROP INDEX ' || CASE WHEN s."Online" THEN 'CONCURRENTLY ' ELSE '' END || 'IF EXISTS ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."Scratch") || ';'
                                    ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(s."Scratch") || ';'
                                    END AS "Statement",
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' ||
                               quote_literal(s."ObjectType") || ', ' || quote_literal(s."TableSchema" || '.' || s."TableName" || '.' || s."Scratch") || ', ''dropped'');' AS "Audit") v;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), s."ObjectType", s."TableSchema" || '.' || s."TableName" || '.' || s."Scratch", 'wouldDrop' FROM temp_stopped_swaps s;
  END IF;
END $$;

-- An index whose build is queued is not in the catalog until the queue runs, so a statement that names it (CLUSTER ON,
-- REPLICA IDENTITY USING INDEX) is queued behind the build rather than run now. Only a build names a CleanupIndex.
CREATE OR REPLACE FUNCTION "SchemaSmith"."OnlineBuildQueued"(p_Schema TEXT, p_Index TEXT) RETURNS BOOLEAN
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  v_queued BOOLEAN;
BEGIN
  IF to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    RETURN FALSE;
  END IF;
  EXECUTE 'SELECT EXISTS (SELECT 1 FROM pg_temp.temp_deferred_online_work WHERE "CleanupIndex" = $1)'
     INTO v_queued USING "SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Index);
  RETURN v_queued;
END $$;

-- The statement as it is run: now, or queued behind the build of the index it names.
CREATE OR REPLACE FUNCTION "SchemaSmith"."AfterOnlineBuild"(p_Schema TEXT, p_Index TEXT, p_Description TEXT, p_Statement TEXT) RETURNS TEXT
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  IF p_Index IS NULL OR NOT "SchemaSmith"."OnlineBuildQueued"(p_Schema, p_Index) THEN
    RETURN p_Statement;
  END IF;
  RETURN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal(p_Description) || ', ' || quote_literal(p_Statement) || ', NULL, NULL);';
END $$;
