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
  v_Stronger TEXT;
  v_OthersLive BOOLEAN := FALSE;
  v_Decided BOOLEAN := FALSE;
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
  CALL "SchemaSmith"."ChangedForeignKeys"(p_WhatIf, p_OnlineApply);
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
      LEFT JOIN "SchemaSmith"."RebuildSetAsideForeignKeys" sa ON NOT sa."ForDelivery" AND sa."ChildSchema" = fk."TableSchema" AND sa."ChildTable" = fk."TableName" AND sa."KeyName" = fk."Name"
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
  -- A key taken off for the table data is back as declared by now, so its record is done with.
  IF NOT p_WhatIf THEN
    DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys" sa
     WHERE sa."ForDelivery"
       AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con
                    WHERE con.contype = 'f' AND con.conname = sa."KeyName"
                      AND con.conrelid = to_regclass(quote_ident(sa."ChildSchema") || '.' || quote_ident(sa."ChildTable")));
  END IF;
  CALL "SchemaSmith"."RestoreSetAsideForeignKeys"(p_WhatIf, FALSE, v_Decided, v_OthersLive);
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
