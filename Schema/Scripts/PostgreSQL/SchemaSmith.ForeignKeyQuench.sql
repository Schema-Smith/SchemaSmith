-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- OnlineApply (OFF, PREFER, REQUIRE; a table's own value over it): on an existing table a key is added NOT VALID, which
-- holds its locks for an instant, and validated after this procedure (DeferOnlineWork) under the weaker lock VALIDATE takes.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ForeignKeyQuench"(p_WhatIf BOOLEAN = FALSE, p_OnlineApply TEXT = 'OFF')
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  v_Key RECORD;
  v_Sql TEXT;
  v_Failed TEXT;
  v_Claimed INT;
  v_ThisRun RECORD;
  v_Child TEXT;
  v_Parent TEXT;
  v_Problem TEXT;
  v_ChildNames TEXT[];
  v_RefNames TEXT[];
  v_SetNames TEXT[];
  v_Definition TEXT;
  v_Recovered TEXT;
  v_RecordedNotValid BOOLEAN;
  v_Stronger TEXT;
  v_OthersLive BOOLEAN := FALSE;
  v_Decided BOOLEAN := FALSE;
  v_Foreign BOOLEAN;
BEGIN
  -- Unsupported-feature policy: ON DELETE SET NULL (columns) is PostgreSQL 15. Below it the key is created with a plain
  -- SET NULL, which sets every key column; 'fail' aborts before anything is created, 'warn' (default) records one
  -- downgraded manifest row per key.
  IF "SchemaSmith"."ServerVersionNum"() < 15 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_fks WHERE "SetNullColumnsDeclared" <> '') THEN
      RAISE EXCEPTION 'ON DELETE SET NULL (columns) requires PostgreSQL 15 (detected major %); key(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_fks WHERE "SetNullColumnsDeclared" <> '');
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'ON DELETE SET NULL (columns) (PG15)',
               "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
          FROM temp_fks
          WHERE "SetNullColumnsDeclared" <> '';
    END IF;
  END IF;

  -- Same definition as in "SchemaSmith"."RebuildTable", which fills it; empty when no rebuild ran in this session.
  CREATE TEMPORARY TABLE IF NOT EXISTS temp_setaside_this_run (
    "ChildSchema" TEXT NOT NULL, "ChildTable" TEXT NOT NULL, "KeyName" TEXT NOT NULL,
    "ParentSchema" TEXT NOT NULL, "ParentTable" TEXT NOT NULL, "Definition" TEXT NOT NULL, "WasTrusted" BOOLEAN NOT NULL,
    PRIMARY KEY ("ChildSchema", "ChildTable", "KeyName"));

  -- A changed key is dropped here, in this step's transaction, and added again by the pass below: rows the declared key
  -- refuses roll the drop back with the add, so the old key stays. ModifiedTableQuench drops it earlier only when a
  -- column it reads changes type.
  RAISE NOTICE 'Replace Changed Foreign Keys';
  DROP TABLE IF EXISTS pg_temp.temp_fk_to_replace;
  CREATE TEMPORARY TABLE temp_fk_to_replace AS
    SELECT fk."TableSchema", fk."TableName", fk."Name",
           -- Online needs a validation to defer, as the add below does: a key declared not validated or not enforced is not.
           "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey') IS NOT DISTINCT FROM 'online'
             AND COALESCE(fk."ValidatedDeclared", TRUE) AND COALESCE(fk."Enforced", TRUE) AS "Online",
           'ss_swapf_' || LEFT(md5(fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name"), 16) AS "Scratch",
           obj_description(con.oid, 'pg_constraint') AS "Comment",
           fk."Columns", fk."RelatedTableSchema", fk."RelatedTable", fk."RelatedColumns", fk."MatchType", fk."DeleteAction",
           fk."SetNullColumns", fk."UpdateAction", fk."Deferrable", fk."InitiallyDeferred"
      FROM temp_fks fk
      JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName"))
                                       AND con.contype = 'f' AND con.conname = fk."Name" AND con.conparentid = 0
      JOIN pg_catalog.pg_class frel ON frel.oid = con.confrelid
      JOIN pg_catalog.pg_namespace fnsp ON fnsp.oid = frel.relnamespace
      CROSS JOIN LATERAL (SELECT (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                                    FROM pg_attribute a
                                    CROSS JOIN LATERAL UNNEST(con.conkey) WITH ORDINALITY AS u(element, idx)
                                   WHERE a.attrelid = con.conrelid AND a.attnum = element) AS "Columns",
                                 (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                                    FROM pg_attribute a
                                    CROSS JOIN LATERAL UNNEST(con.confkey) WITH ORDINALITY AS u(element, idx)
                                   WHERE a.attrelid = frel.oid AND a.attnum = element) AS "RelatedColumns",
                                 CASE con.confdeltype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "DeleteAction",
                                 CASE con.confupdtype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "UpdateAction",
                                 "SchemaSmith"."ForeignKeySetNullColumns"(con.oid) AS "SetNullColumns",
                                 CASE con.confmatchtype WHEN 'f' THEN 'FULL' WHEN 'p' THEN 'PARTIAL' ELSE 'SIMPLE' END AS "MatchType") ek
     -- The comparison ModifiedTableQuench's foreign key passes make.
     WHERE NOT (ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                AND fnsp.nspname = fk."RelatedTableSchema"
                AND frel.relname = fk."RelatedTable"
                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                AND ek."DeleteAction" = fk."DeleteAction"
                AND ek."UpdateAction" = fk."UpdateAction"
                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE'));
  SELECT STRING_AGG('RAISE NOTICE ''  Replacing foreign key % in one transaction'', ''' || REPLACE((r."TableSchema" || '.' || r."TableName" || '.' || r."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(r."TableSchema") || '.' || "SchemaSmith"."QuoteName"(r."TableName") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Name") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' ||
                    REPLACE((r."TableSchema" || '.' || r."TableName" || '.' || r."Name")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM temp_fk_to_replace r
   WHERE NOT r."Online";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  -- Under WhatIf the key is still there; the 'wouldDrop' row has the pass below print it as added, as the real run adds it.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'foreignKey', r."TableSchema" || '.' || r."TableName" || '.' || r."Name", 'wouldDrop'
        FROM temp_fk_to_replace r
       WHERE NOT r."Online"
         AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                          WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop'
                            AND a."ObjectName" = r."TableSchema" || '.' || r."TableName" || '.' || r."Name");
  END IF;

  -- A scratch key a stopped online replace left behind, that no replace below reuses.
  -- Only a name this tool makes (the prefix and sixteen hex digits) and only while NOT VALID: a scratch that validates is
  -- renamed in the same batch.
  SELECT STRING_AGG('ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") ||
                    ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(con.conname) || ';', CHR(10))
    INTO sql_script
    FROM temp_tables tt
    JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name"))
                                     AND con.contype = 'f' AND con.conname ~ '^ss_swapf_[0-9a-f]{16}$' AND NOT con.convalidated AND con.conparentid = 0
   WHERE NOT EXISTS (SELECT 1 FROM temp_fk_to_replace r
                      WHERE r."Online" AND r."TableSchema" = tt."Schema" AND r."TableName" = tt."Name" AND r."Scratch" = con.conname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  -- OnlineApply: the declared key is added NOT VALID under a scratch name beside the old one, validated after this pass, and
  -- swapped in by a follow-up that drops the old one and renames it, in one batch. Rows the declared key refuses stop the
  -- validation, and the old key stays in force. The old key's comment is carried to the new one.
  SELECT STRING_AGG('RAISE NOTICE ''  Replacing foreign key % (online: added under a scratch name, validated after this pass, then swapped in)'', ''' ||
                    REPLACE((r."TableSchema" || '.' || r."TableName" || '.' || r."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || v."Table" || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(r."Scratch") || ';' || CHR(10) ||
                    'ALTER TABLE ' || v."Table" || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Scratch") || ' FOREIGN KEY (' || "SchemaSmith"."QuoteColumnList"(r."Columns") || ')' ||
                    ' REFERENCES ' || "SchemaSmith"."QuoteName"(r."RelatedTableSchema") || '.' || "SchemaSmith"."QuoteName"(r."RelatedTable") || ' (' || "SchemaSmith"."QuoteColumnList"(r."RelatedColumns") || ')' ||
                    CASE WHEN NULLIF(r."MatchType", '') IS NOT NULL THEN ' MATCH ' || r."MatchType" ELSE '' END ||
                    CASE WHEN NULLIF(r."DeleteAction", '') IS NOT NULL THEN ' ON DELETE ' || r."DeleteAction" ELSE '' END ||
                    CASE WHEN r."DeleteAction" IN ('SET NULL', 'SET DEFAULT') AND NULLIF(r."SetNullColumns", '') IS NOT NULL THEN ' (' || "SchemaSmith"."QuoteColumnList"(r."SetNullColumns") || ')' ELSE '' END ||
                    CASE WHEN NULLIF(r."UpdateAction", '') IS NOT NULL THEN ' ON UPDATE ' || r."UpdateAction" ELSE '' END ||
                    CASE WHEN r."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
                    CASE WHEN r."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END || ' NOT VALID;' || CHR(10) ||
                    CASE WHEN r."Comment" IS NOT NULL
                         THEN 'COMMENT ON CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Scratch") || ' ON ' || v."Table" || ' IS ' || quote_literal(r."Comment") || ';' || CHR(10)
                         ELSE '' END ||
                    CASE WHEN p_WhatIf THEN v."Validate" || CHR(10) || v."FollowUp"
                         ELSE 'CALL "SchemaSmith"."DeferOnlineWorkWithUndo"(' || quote_literal('Validating foreign key ' || r."TableSchema" || '.' || r."TableName" || '.' || r."Name") || ', ' ||
                              quote_literal(v."Validate") || ', ' || quote_literal(v."FollowUp") || ', ' ||
                              quote_literal('ALTER TABLE ' || v."Table" || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(r."Scratch") || ';') || ');' END, CHR(10))
    INTO sql_script
    FROM temp_fk_to_replace r
    CROSS JOIN LATERAL (SELECT "SchemaSmith"."QuoteName"(r."TableSchema") || '.' || "SchemaSmith"."QuoteName"(r."TableName") AS "Table") n
    CROSS JOIN LATERAL (SELECT n."Table",
                               'ALTER TABLE ' || n."Table" || ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Scratch") || ';' AS "Validate",
                               'ALTER TABLE ' || n."Table" || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Name") || ';' || CHR(10) ||
                               'ALTER TABLE ' || n."Table" || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."Scratch") || ' TO ' || "SchemaSmith"."QuoteName"(r."Name") || ';' || CHR(10) ||
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''foreignKey'', ' ||
                               quote_literal(r."TableSchema" || '.' || r."TableName" || '.' || r."Name") || ', ''dropped'', ''online'');' || CHR(10) ||
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''foreignKey'', ' ||
                               quote_literal(r."TableSchema" || '.' || r."TableName" || '.' || r."Name") || ', ''created'', ''online'');' AS "FollowUp") v
   WHERE r."Online";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  RAISE NOTICE 'Add Missing Foreign Keys';
  -- A declared key that is missing because another deploy's rebuild set it aside, while that deploy is still running, is
  -- that deploy's to put back, as it was: it is not added here, and the restore below names it as waiting. The keys to add
  -- are read once, in one statement, with what the set-aside records say of each: whether a key is missing, whether a
  -- record this run did not write stands for it, and how it was recorded. Whether a deploy that set keys aside is still
  -- running is decided from that read, the same way the restore decides it (see there), and the ADD and the preview's rows
  -- are built from it, without reading the records again. A record committed after the read belongs to a key that was
  -- still on its table at the read, so that key is not among those to add.
  DROP TABLE IF EXISTS pg_temp.temp_fk_to_add;
  CREATE TEMPORARY TABLE temp_fk_to_add AS
    SELECT fk.*, sa."KeyName" AS "SaKeyName", sa."WasTrusted" AS "SaWasTrusted", m."KeyName" AS "MKeyName", m."WasTrusted" AS "MWasTrusted",
           (sa."KeyName" IS NOT NULL AND m."KeyName" IS NULL) AS "OthersRecord", c."Missing",
           -- Recorded NOT VALID (or NOT ENFORCED, which is not validated either) by a run that stopped before putting it back,
           -- where the package does not declare Validated: the key comes back validated and enforced, and the run says so.
           CASE WHEN sa."KeyName" IS NOT NULL AND m."KeyName" IS NULL AND NOT sa."WasTrusted" AND fk."ValidatedDeclared" IS NULL AND COALESCE(fk."Enforced", TRUE)
                THEN 'WARNING: Foreign key ' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" || ' was NOT VALID' ||
                     CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' or NOT ENFORCED' ELSE '' END ||
                     ' when a run that stopped before putting it back set it aside; it is ' || CASE WHEN p_WhatIf THEN 'to be ' ELSE '' END ||
                     'restored validated and enforced. To have it NOT VALID again, declare it with Validated false' ||
                     CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 THEN '; to have it NOT ENFORCED, with Enforced false' ELSE '' END || '.' END AS "StrongerWarning"
      FROM temp_fks fk
      LEFT JOIN "SchemaSmith"."RebuildSetAsideForeignKeys" sa ON sa."ChildSchema" = fk."TableSchema" AND sa."ChildTable" = fk."TableName" AND sa."KeyName" = fk."Name"
      LEFT JOIN pg_temp.temp_setaside_this_run m ON m."ChildSchema" = sa."ChildSchema" AND m."ChildTable" = sa."ChildTable" AND m."KeyName" = sa."KeyName"
                                                AND m."ParentSchema" = sa."ParentSchema" AND m."ParentTable" = sa."ParentTable"
      CROSS JOIN LATERAL (SELECT NOT EXISTS (SELECT 1
                                               FROM pg_constraint con
                                               JOIN pg_class rel ON rel.oid = con.conrelid
                                               JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                                    AND nsp.nspname = fk."TableSchema"
                                                                    AND rel.relname = fk."TableName"
                                               WHERE con.contype = 'f'
                                                 AND con.conname = fk."Name") AS "Missing") c
      WHERE c."Missing"
         -- Under WhatIf a modified key was not really dropped, but the real run re-creates it.
         OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                   WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'foreignKey'
                                     AND a."ObjectName" = fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name"));
  IF EXISTS (SELECT 1 FROM pg_temp.temp_fk_to_add WHERE "OthersRecord") THEN
    v_Decided := TRUE;
    IF p_WhatIf THEN
      v_OthersLive := EXISTS (SELECT 1 FROM pg_catalog.pg_locks l
                               WHERE l.locktype = 'advisory' AND l.granted AND l.pid <> pg_backend_pid() AND l.objsubid = 2
                                 AND l.database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
                                 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0);
    ELSE
      v_OthersLive := NOT pg_try_advisory_lock(hashtext('SchemaSmith:RebuildSetAside'), 0);
    END IF;
  END IF;
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing foreign key %.%.%'', ''' || REPLACE((fk."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((fk."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((fk."Name" || CASE WHEN COALESCE(fk."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(fk."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)'
                         WHEN v."Form" = 'unavailable' THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(fk."TableSchema", fk."TableName", 'foreignKey') || ')'
                         ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    -- A key a rebuild set aside can be restored by another deploy between this look and the ADD; that key
                    -- is the declared one, so an ADD that finds it already there skips the rest of its statements.
                    CASE WHEN fk."SaKeyName" IS NOT NULL AND NOT p_WhatIf THEN 'BEGIN' || CHR(10) ELSE '' END ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(fk."Name") || ' FOREIGN KEY (' || "SchemaSmith"."QuoteColumnList"(fk."Columns") || ')' ||
                    ' REFERENCES ' || "SchemaSmith"."QuoteName"(fk."RelatedTableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."RelatedTable") || ' (' || "SchemaSmith"."QuoteColumnList"(fk."RelatedColumns") || ')' ||
                    CASE WHEN NULLIF(fk."MatchType", '') IS NOT NULL THEN ' MATCH ' || fk."MatchType" ELSE '' END ||
                    -- The referential actions precede DEFERRABLE in the grammar; after it they are a syntax error.
                    CASE WHEN NULLIF(fk."DeleteAction", '') IS NOT NULL THEN ' ON DELETE ' || fk."DeleteAction" ELSE '' END ||
                    -- The subset SET NULL or SET DEFAULT applies to (15+); without it every key column is set.
                    CASE WHEN fk."DeleteAction" IN ('SET NULL', 'SET DEFAULT') AND NULLIF(fk."SetNullColumns", '') IS NOT NULL THEN ' (' || "SchemaSmith"."QuoteColumnList"(fk."SetNullColumns") || ')' ELSE '' END ||
                    CASE WHEN NULLIF(fk."UpdateAction", '') IS NOT NULL THEN ' ON UPDATE ' || fk."UpdateAction" ELSE '' END ||
                    CASE WHEN fk."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
                    CASE WHEN fk."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END ||
                    -- NOT ENFORCED is PostgreSQL 18 (below it the key deploys enforced, see MissingIndexesAndConstraintsQuench);
                    -- NOT VALID leaves the existing rows unchecked, and a NOT ENFORCED key is not validated by definition.
                    CASE WHEN NOT fk."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' NOT ENFORCED' ELSE '' END ||
                    CASE WHEN NOT COALESCE(fk."ValidatedDeclared", fk."MWasTrusted", TRUE) AND NOT (NOT fk."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18) THEN ' NOT VALID'
                         WHEN v."Online" THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    CASE WHEN fk."StrongerWarning" IS NOT NULL AND NOT p_WhatIf THEN 'RAISE NOTICE ''%'', ' || quote_literal(fk."StrongerWarning") || ';' || CHR(10) ELSE '' END ||
                    CASE WHEN v."Online" AND p_WhatIf THEN v."Validate" || CHR(10)
                         WHEN v."Online" THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating foreign key ' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name") || ', ' || quote_literal(v."Validate") || ', NULL, NULL);' || CHR(10)
                         ELSE '' END ||
                    -- Detail comes before ActionType so the row ends in a quoted value: a preview's printed script leaves out
                    -- the change rows by matching that ending (ExecuteOrDebug), and a trailing NULL would print the row.
                    CASE WHEN v."Form" IS NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Detail", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE((fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name")::TEXT, '''', '''''') || ''', ' ||
                              CASE WHEN fk."StrongerWarning" IS NOT NULL THEN '''restoredStrongerThanRecorded''' ELSE 'NULL' END || ', ''created'');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Detail", "ActionType", "Mode") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE((fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name")::TEXT, '''', '''''') || ''', ' ||
                              CASE WHEN fk."StrongerWarning" IS NOT NULL THEN '''restoredStrongerThanRecorded''' ELSE 'NULL' END || ', ''created'', ''' || REPLACE((v."Form")::TEXT, '''', '''''') || ''');' END ||
                    CASE WHEN fk."SaKeyName" IS NOT NULL AND NOT p_WhatIf
                         THEN CHR(10) || 'EXCEPTION WHEN duplicate_object THEN RAISE NOTICE ''    Already in place: another deploy restored it first'';' ||
                              -- Recorded as not valid by a row this run did not write: added validated, and rows it once
                              -- tolerated stop it. Say so, with the statement that adds it NOT VALID.
                              CASE WHEN fk."MKeyName" IS NULL AND NOT fk."SaWasTrusted" AND fk."ValidatedDeclared" IS NULL
                                   THEN CHR(10) || 'WHEN foreign_key_violation THEN RAISE EXCEPTION ''%'', ' || quote_literal(
                                        'Foreign key ' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" ||
                                        ' was NOT VALID when a run that stopped before putting it back set it aside. It was added validated, and existing rows violate it. It must be dealt with before any deploy to this database can continue. ' ||
                                        'To add it NOT VALID, review and run: ALTER TABLE ' || "SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName") ||
                                        ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(fk."Name") || ' FOREIGN KEY (' || "SchemaSmith"."QuoteColumnList"(fk."Columns") || ') REFERENCES ' ||
                                        "SchemaSmith"."QuoteName"(fk."RelatedTableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."RelatedTable") || ' (' || "SchemaSmith"."QuoteColumnList"(fk."RelatedColumns") || ')' ||
                                        CASE WHEN NULLIF(fk."DeleteAction", '') IS NOT NULL THEN ' ON DELETE ' || fk."DeleteAction" ELSE '' END ||
                                        CASE WHEN NULLIF(fk."UpdateAction", '') IS NOT NULL THEN ' ON UPDATE ' || fk."UpdateAction" ELSE '' END ||
                                        ' NOT VALID; then delete its row. The engine said: ') || ' || SQLERRM;'
                                   ELSE '' END || CHR(10) || 'END;'
                         ELSE '' END, CHR(10))
    INTO sql_script
    FROM pg_temp.temp_fk_to_add fk
    -- A key a table rebuild in this run set aside keeps the trust it had, where the package does not declare Validated; a key
    -- from a row this run did not write comes back validated.
    -- Online needs a validation to defer: a key declared not validated, or not enforced, is already the light form.
    CROSS JOIN LATERAL (SELECT f."Form", f."Form" = 'online' AND COALESCE(fk."ValidatedDeclared", fk."MWasTrusted", TRUE) AND fk."Enforced" AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(fk."Name") || ';' AS "Validate"
                          FROM (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey') AS "Form") f) v
    -- A preview also prints a changed key, which is still there ('wouldDrop'), as the real run adds it again.
    WHERE NOT (v_OthersLive AND fk."OthersRecord");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'foreignKey'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    SELECT string_agg(fk."StrongerWarning", CHR(10)) INTO v_Stronger FROM pg_temp.temp_fk_to_add fk
     WHERE fk."StrongerWarning" IS NOT NULL AND NOT (v_OthersLive AND fk."OthersRecord");
    IF v_Stronger IS NOT NULL THEN
      RAISE NOTICE '%', v_Stronger;
    END IF;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode", "Detail")
      SELECT pg_backend_pid(), 'foreignKey', fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey'),
             CASE WHEN fk."StrongerWarning" IS NOT NULL THEN 'restoredStrongerThanRecorded' END
        FROM pg_temp.temp_fk_to_add fk
        WHERE NOT (v_OthersLive AND fk."OthersRecord");
    -- The online replaces, written after the add pass, which reads 'wouldDrop' as a key to add.
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'foreignKey', r."TableSchema" || '.' || r."TableName" || '.' || r."Name", a."Action", 'online'
        FROM pg_temp.temp_fk_to_replace r
        CROSS JOIN (VALUES ('wouldDrop'), ('wouldCreate')) a("Action")
       WHERE r."Online";
  END IF;
  DROP TABLE IF EXISTS pg_temp.temp_fk_to_replace;

  -- The inbound keys a table rebuild set aside (RebuildTable). A key back on its table -- declared and added above, or
  -- re-created by hand -- is done with; one whose table is gone cannot come back. Every other one is added again, NOT
  -- VALID if it was. A key this run set aside comes back as the catalog defined it, from this session's own copy; any
  -- other row, left by a run that stopped or written by someone else, is rebuilt only from checked parts -- every name
  -- quoted, each action from a closed list, every column a column of its table -- and one that does not check out is
  -- named and left in place. Nothing stored in the table is run as text. One that fails stays recorded, named in the
  -- error, for the next run.
  IF EXISTS (SELECT 1 FROM "SchemaSmith"."RebuildSetAsideForeignKeys") THEN
    RAISE NOTICE 'Restore Foreign Keys Set Aside By A Table Rebuild';
    -- A record this run did not write may be another deploy's that is still running: every deploy that sets keys aside
    -- holds a shared lock from before it records them until its own foreign-key pass ends (RebuildTable), and puts them
    -- back itself. Its records cannot be told from a stopped run's, so while any such deploy holds that lock, records this
    -- run did not write are left to it, named, and recorded as waiting. Decided at the first such record in hand (at the declared
    -- add above, or in this loop), not before it: a record another deploy commits after a look taken earlier was written under that deploy's lock, so
    -- trying the lock when the record is in hand is what tells a running deploy's records from a stopped run's. Taken
    -- exclusively and without waiting, so once held no deploy can take the shared lock and record more; either answer
    -- holds for the rest of the loop. A preview only reads pg_locks, and takes nothing.
    FOR v_Key IN SELECT * FROM "SchemaSmith"."RebuildSetAsideForeignKeys" ORDER BY "ChildSchema", "ChildTable", "KeyName" LOOP
      v_Foreign := NOT EXISTS (SELECT 1 FROM pg_temp.temp_setaside_this_run m
                                WHERE m."ChildSchema" = v_Key."ChildSchema" AND m."ChildTable" = v_Key."ChildTable" AND m."KeyName" = v_Key."KeyName");
      IF v_Foreign AND NOT v_Decided THEN
        v_Decided := TRUE;
        IF p_WhatIf THEN
          v_OthersLive := EXISTS (SELECT 1 FROM pg_catalog.pg_locks l
                                   WHERE l.locktype = 'advisory' AND l.granted AND l.pid <> pg_backend_pid() AND l.objsubid = 2
                                     AND l.database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
                                     AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0);
        ELSE
          v_OthersLive := NOT pg_try_advisory_lock(hashtext('SchemaSmith:RebuildSetAside'), 0);
        END IF;
      END IF;
      IF v_Foreign AND v_OthersLive THEN
        RAISE NOTICE '  Foreign key %.%.% waits: the deploy that set it aside while rebuilding a table is still running, and puts it back itself; if that deploy stops first, the next deploy does',
          v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName";
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          VALUES (pg_backend_pid(), 'foreignKey', v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName", 'waiting');
        CONTINUE;
      END IF;
      IF to_regclass(quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable")) IS NULL
         OR EXISTS (SELECT 1 FROM pg_constraint con
                     WHERE con.contype = 'f' AND con.conname = v_Key."KeyName"
                       AND con.conrelid = to_regclass(quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable"))) THEN
        IF to_regclass(quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable")) IS NULL THEN
          RAISE NOTICE '  Not restoring foreign key % on %.%: the table no longer exists', v_Key."KeyName", v_Key."ChildSchema", v_Key."ChildTable";
        END IF;
        IF NOT p_WhatIf THEN
          DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys"
           WHERE "ChildSchema" = v_Key."ChildSchema" AND "ChildTable" = v_Key."ChildTable" AND "KeyName" = v_Key."KeyName";
        END IF;
        CONTINUE;
      END IF;
      v_Child := quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable");
      v_Parent := quote_ident(v_Key."ParentSchema") || '.' || quote_ident(v_Key."ParentTable");
      SELECT * INTO v_ThisRun FROM pg_temp.temp_setaside_this_run m
       WHERE m."ChildSchema" = v_Key."ChildSchema" AND m."ChildTable" = v_Key."ChildTable" AND m."KeyName" = v_Key."KeyName"
         AND m."ParentSchema" = v_Key."ParentSchema" AND m."ParentTable" = v_Key."ParentTable";
      v_Problem := NULL;
      IF FOUND THEN
        v_RecordedNotValid := FALSE;
        v_Definition := v_ThisRun."Definition";
        v_Recovered := '';
        v_Sql := 'ALTER TABLE ' || v_Child || ' ADD CONSTRAINT ' || quote_ident(v_Key."KeyName") || ' ' || v_Definition ||
                 CASE WHEN v_ThisRun."WasTrusted" THEN '' ELSE ' NOT VALID' END || ';';
      ELSE
        v_Recovered := ' (recorded by an earlier run)';
        -- A key from a row this run did not write comes back validated, whatever the row says.
        v_RecordedNotValid := NOT v_Key."WasTrusted";
        BEGIN
          v_ChildNames := ARRAY(SELECT jsonb_array_elements_text(v_Key."ChildColumnNames"::jsonb));
          v_RefNames := ARRAY(SELECT jsonb_array_elements_text(v_Key."ReferencedColumnNames"::jsonb));
          v_SetNames := ARRAY(SELECT jsonb_array_elements_text(COALESCE(v_Key."DeleteSetColumnNames", '[]')::jsonb));
        EXCEPTION WHEN OTHERS THEN
          v_Problem := 'its column lists are not lists of column names';
        END;
        IF v_Problem IS NULL AND to_regclass(v_Parent) IS NULL THEN
          v_Problem := 'the table it references, ' || v_Parent || ', is not a table in this database';
        ELSIF v_Problem IS NULL AND (upper(v_Key."DeleteAction") NOT IN ('NO ACTION', 'RESTRICT', 'CASCADE', 'SET NULL', 'SET DEFAULT')
                                     OR upper(v_Key."UpdateAction") NOT IN ('NO ACTION', 'RESTRICT', 'CASCADE', 'SET NULL', 'SET DEFAULT')
                                     OR upper(v_Key."MatchType") NOT IN ('SIMPLE', 'FULL')) THEN
          v_Problem := 'its actions or match type are not ones a foreign key can have';
        ELSIF v_Problem IS NULL AND (COALESCE(cardinality(v_ChildNames), 0) = 0 OR cardinality(v_ChildNames) <> cardinality(v_RefNames)) THEN
          v_Problem := 'its column lists are not matching lists of column names';
        ELSIF v_Problem IS NULL AND EXISTS (SELECT 1 FROM unnest(v_ChildNames) n
                                             WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                                                                WHERE a.attrelid = to_regclass(v_Child) AND a.attname = n AND a.attnum > 0 AND NOT a.attisdropped)) THEN
          v_Problem := 'its columns are not columns of ' || v_Child;
        ELSIF v_Problem IS NULL AND EXISTS (SELECT 1 FROM unnest(v_RefNames) n
                                             WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                                                                WHERE a.attrelid = to_regclass(v_Parent) AND a.attname = n AND a.attnum > 0 AND NOT a.attisdropped)) THEN
          v_Problem := 'its referenced columns are not columns of ' || v_Parent;
        ELSIF v_Problem IS NULL AND cardinality(v_SetNames) > 0
              AND (upper(v_Key."DeleteAction") NOT IN ('SET NULL', 'SET DEFAULT') OR NOT v_SetNames <@ v_ChildNames) THEN
          v_Problem := 'the columns its delete action sets are not some of its own columns';
        END IF;
        IF v_Problem IS NULL THEN
          v_Sql := 'ALTER TABLE ' || v_Child || ' ADD CONSTRAINT ' || quote_ident(v_Key."KeyName") ||
                   -- A PERIOD key names its last column on each side with PERIOD.
                   ' FOREIGN KEY (' || (SELECT string_agg(CASE WHEN COALESCE(v_Key."IsPeriod", FALSE) AND o = cardinality(v_ChildNames) THEN 'PERIOD ' ELSE '' END || quote_ident(n), ', ' ORDER BY o)
                                          FROM unnest(v_ChildNames) WITH ORDINALITY AS c(n, o)) ||
                   ') REFERENCES ' || v_Parent ||
                   ' (' || (SELECT string_agg(CASE WHEN COALESCE(v_Key."IsPeriod", FALSE) AND o = cardinality(v_RefNames) THEN 'PERIOD ' ELSE '' END || quote_ident(n), ', ' ORDER BY o)
                              FROM unnest(v_RefNames) WITH ORDINALITY AS c(n, o)) || ')' ||
                   ' MATCH ' || upper(v_Key."MatchType") || ' ON DELETE ' || upper(v_Key."DeleteAction") ||
                   CASE WHEN cardinality(v_SetNames) > 0
                        THEN ' (' || (SELECT string_agg(quote_ident(n), ', ' ORDER BY o) FROM unnest(v_SetNames) WITH ORDINALITY AS c(n, o)) || ')' ELSE '' END ||
                   ' ON UPDATE ' || upper(v_Key."UpdateAction") ||
                   CASE WHEN v_Key."IsDeferrable" THEN ' DEFERRABLE' || CASE WHEN v_Key."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END ELSE '' END || ';';
        END IF;
      END IF;
      -- Recorded NOT VALID (or NOT ENFORCED, which is not validated either) by a run that stopped before putting it back: it
      -- comes back validated and enforced. Say so, with the state it had, the state it has now, and how to have it again.
      v_Stronger := CASE WHEN v_Problem IS NULL AND v_RecordedNotValid
                         THEN 'WARNING: Foreign key ' || v_Child || '.' || quote_ident(v_Key."KeyName") || ' was NOT VALID' ||
                              CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' or NOT ENFORCED' ELSE '' END ||
                              ' when a run that stopped before putting it back set it aside; it is ' || CASE WHEN p_WhatIf THEN 'to be ' ELSE '' END ||
                              'restored validated and enforced. To have it NOT VALID again: ALTER TABLE ' || v_Child || ' DROP CONSTRAINT ' ||
                              quote_ident(v_Key."KeyName") || '; ' || rtrim(v_Sql, ';') || ' NOT VALID;' ||
                              CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18
                                   THEN ' To have it NOT ENFORCED: ALTER TABLE ' || v_Child || ' ALTER CONSTRAINT ' || quote_ident(v_Key."KeyName") || ' NOT ENFORCED;'
                                   ELSE '' END END;
      IF v_Problem IS NOT NULL THEN
        RAISE NOTICE 'WARNING: Not restoring foreign key %.% recorded in "SchemaSmith"."RebuildSetAsideForeignKeys": %. Its row is left in place; delete it once reviewed.',
          v_Child, quote_ident(v_Key."KeyName"), v_Problem;
      ELSIF p_WhatIf THEN
        IF v_Stronger IS NULL THEN
          RAISE NOTICE '  Restoring foreign key %.%.%', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName" || v_Recovered;
        END IF;
        CALL "SchemaSmith"."ExecuteOrDebug"(v_Sql, TRUE);
        IF v_Stronger IS NOT NULL THEN
          RAISE NOTICE '%', v_Stronger;
        END IF;
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
          VALUES (pg_backend_pid(), 'foreignKey', v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName", 'wouldCreate',
                  CASE WHEN v_Stronger IS NOT NULL THEN 'restoredStrongerThanRecorded' END);
      ELSE
        BEGIN
          -- Claimed before the ADD: the records were read once, and another deploy may have cleared this one since -- a key
          -- its product removed among them. A failed ADD rolls the claim back, so the record stays for the next run.
          DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys"
           WHERE "ChildSchema" = v_Key."ChildSchema" AND "ChildTable" = v_Key."ChildTable" AND "KeyName" = v_Key."KeyName";
          GET DIAGNOSTICS v_Claimed = ROW_COUNT;
          IF v_Claimed > 0 THEN
            IF v_Stronger IS NULL THEN
              RAISE NOTICE '  Restoring foreign key %.%.%', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName" || v_Recovered;
            END IF;
            EXECUTE v_Sql;
            IF v_Stronger IS NOT NULL THEN
              RAISE NOTICE '%', v_Stronger;
            END IF;
            INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
              VALUES (pg_backend_pid(), 'foreignKey', v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName", 'created',
                      CASE WHEN v_Stronger IS NOT NULL THEN 'restoredStrongerThanRecorded' END);
            DELETE FROM pg_temp.temp_setaside_this_run m
             WHERE m."ChildSchema" = v_Key."ChildSchema" AND m."ChildTable" = v_Key."ChildTable" AND m."KeyName" = v_Key."KeyName";
          END IF;
        EXCEPTION
          -- The rebuilt table does not have the key this one references yet: the run that set it aside stopped before
          -- its index pass, and this may be another product's deploy. Its record waits for the run that puts that key back.
          WHEN invalid_foreign_key THEN
            RAISE NOTICE '  Foreign key %.%.% waits: %.% has no key for it to reference yet', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName", v_Key."ParentSchema", v_Key."ParentTable";
          WHEN OTHERS THEN
            -- Another deploy in this database can restore the same key, or drop its table, between the look above and
            -- the ADD. Either way there is nothing left to restore, and this deploy does not fail for it.
            IF to_regclass(quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable")) IS NULL
               OR EXISTS (SELECT 1 FROM pg_constraint con
                           WHERE con.contype = 'f' AND con.conname = v_Key."KeyName"
                             AND con.conrelid = to_regclass(quote_ident(v_Key."ChildSchema") || '.' || quote_ident(v_Key."ChildTable"))) THEN
              DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys"
               WHERE "ChildSchema" = v_Key."ChildSchema" AND "ChildTable" = v_Key."ChildTable" AND "KeyName" = v_Key."KeyName";
            -- A table rebuild in another deploy waits for the lock this pass holds while it already holds the table this
            -- key is added to, and the engine stopped this pass. The lock goes first, so that rebuild goes on; the pass
            -- is rolled back and SchemaQuench runs it again, when that deploy holds the lock and these records wait for it.
            ELSIF SQLSTATE = '40P01' THEN
              WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ExclusiveLock'
                             AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP
                PERFORM pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0);
              END LOOP;
              RAISE;
            ELSIF SQLSTATE = '23503' AND v_RecordedNotValid THEN
              v_Failed := COALESCE(v_Failed || '; ', '') || v_Child || '.' || quote_ident(v_Key."KeyName")
                          || ' was NOT VALID when a run that stopped before putting it back set it aside. It was added validated, and existing rows violate it. It must be dealt with before any deploy to this database can continue. '
                          || 'To add it NOT VALID, review and run: ' || rtrim(v_Sql, ';') || ' NOT VALID; then delete its row (' || SQLERRM || ')';
            ELSE
              v_Failed := COALESCE(v_Failed || '; ', '') || v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName" || ' (' || SQLERRM || ')';
            END IF;
        END;
      END IF;
    END LOOP;
    IF v_Failed IS NOT NULL THEN
      -- This session's foreign-key pass is over: what it set aside is back, or stays recorded for the next run, so the lock
      -- RebuildTable took for it goes, with any this pass took. Each acquisition counts, so each is released.
      IF NOT p_WhatIf THEN
        WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ExclusiveLock'
                       AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP
          PERFORM pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0);
        END LOOP;
        WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ShareLock'
                       AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP
          PERFORM pg_advisory_unlock_shared(hashtext('SchemaSmith:RebuildSetAside'), 0);
        END LOOP;
      END IF;
      RAISE EXCEPTION 'Foreign keys set aside by a table rebuild could not be restored, and stay recorded for the next run: %. To give one up, delete its row from "SchemaSmith"."RebuildSetAsideForeignKeys".', v_Failed;
    END IF;
  END IF;
  -- This session's foreign-key pass is over: what it set aside is back, or stays recorded for the next run, so the lock
  -- RebuildTable took for it goes, with any this pass took. Each acquisition counts, so each is released.
  IF NOT p_WhatIf THEN
    WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ExclusiveLock'
                   AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP
      PERFORM pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0);
    END LOOP;
    WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ShareLock'
                   AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP
      PERFORM pg_advisory_unlock_shared(hashtext('SchemaSmith:RebuildSetAside'), 0);
    END LOOP;
  END IF;
END
$$;
