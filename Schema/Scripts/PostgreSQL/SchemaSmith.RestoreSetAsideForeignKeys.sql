-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Puts back the foreign keys recorded in "SchemaSmith"."RebuildSetAsideForeignKeys". ForeignKeyQuench calls it for all of
-- them; SchemaQuench calls it with p_AfterFailure when a deploy fails after taking keys off. p_Decided and
-- p_OthersLive carry in whether the caller has already decided that another deploy which set keys aside is running.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."RestoreSetAsideForeignKeys"(p_WhatIf BOOLEAN, p_AfterFailure BOOLEAN, p_Decided BOOLEAN = FALSE, p_OthersLive BOOLEAN = FALSE)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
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
  v_Foreign BOOLEAN;
  v_Declared RECORD;
  v_From TEXT;
  v_Breaks BOOLEAN;
  v_OthersLive BOOLEAN = p_OthersLive;
  v_Decided BOOLEAN = p_Decided;
BEGIN
  -- Same definition as in "SchemaSmith"."RebuildTable". Made here too: a foreign-key pass that failed took its own back with it.
  CREATE TEMPORARY TABLE IF NOT EXISTS temp_setaside_this_run (
    "ChildSchema" TEXT NOT NULL, "ChildTable" TEXT NOT NULL, "KeyName" TEXT NOT NULL,
    "ParentSchema" TEXT NOT NULL, "ParentTable" TEXT NOT NULL, "Definition" TEXT NOT NULL, "WasTrusted" BOOLEAN NOT NULL,
    PRIMARY KEY ("ChildSchema", "ChildTable", "KeyName"));
  IF EXISTS (SELECT 1 FROM "SchemaSmith"."RebuildSetAsideForeignKeys") THEN
    RAISE NOTICE '%', CASE WHEN p_AfterFailure THEN 'Put Back Foreign Keys Taken Off Before The Deploy Failed' ELSE 'Restore Foreign Keys Set Aside By A Table Rebuild' END;
    -- A record this run did not write may be another deploy's that is still running: every deploy that sets keys aside
    -- holds a shared lock from before it records them until its own foreign-key pass ends (RebuildTable), and puts them
    -- back itself. Its records cannot be told from a stopped run's, so while any such deploy holds that lock, records this
    -- run did not write are left to it, named, and recorded as waiting. Decided at the first such record in hand (at the declared
    -- add above, or in this loop), not before it: a record another deploy commits after a look taken earlier was written under that deploy's lock, so
    -- trying the lock when the record is in hand is what tells a running deploy's records from a stopped run's. Taken
    -- exclusively and without waiting, so once held no deploy can take the shared lock and record more; either answer
    -- holds for the rest of the loop. A preview only reads pg_locks, and takes nothing.
    FOR v_Key IN SELECT * FROM "SchemaSmith"."RebuildSetAsideForeignKeys" ORDER BY "ChildSchema", "ChildTable", "KeyName" LOOP
      -- The deploy forgets these in ModifiedTableQuench; a preview has them listed there.
      IF p_WhatIf AND to_regclass('pg_temp.temp_setaside_given_up') IS NOT NULL THEN
        IF EXISTS (SELECT 1 FROM pg_temp.temp_setaside_given_up g
                    WHERE g."ChildSchema" = v_Key."ChildSchema" AND g."ChildTable" = v_Key."ChildTable" AND g."KeyName" = v_Key."KeyName") THEN
          RAISE NOTICE '  Not restoring foreign key %.%.%, which the package does not declare', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName";
          CONTINUE;
        END IF;
      END IF;
      v_ChildNames := NULL;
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
        RAISE NOTICE '  Foreign key %.%.% waits: the deploy that set it aside while % is still running, and puts it back itself; if that deploy stops first, the next deploy does',
          v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName", CASE WHEN v_Key."ForDelivery" THEN 'writing table data' ELSE 'rebuilding a table' END;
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
        -- The deploy adds the key with its rows checked, so the preview looks at them. Not for a key declared as not
        -- validated or not enforced, nor for one the package declares over other columns, which is not this one; and not for
        -- a PERIOD key, whose rows match by ranges.
        SELECT fk."Validated" AND fk."Enforced" AND fk."RelatedTableSchema" = v_Key."ParentSchema" AND fk."RelatedTable" = v_Key."ParentTable"
               AND REPLACE(REPLACE(fk."Columns", '"', ''), ' ', '') = REPLACE(REPLACE(ARRAY_TO_STRING(v_ChildNames, ','), '"', ''), ' ', '')
               AND REPLACE(REPLACE(fk."RelatedColumns", '"', ''), ' ', '') = REPLACE(REPLACE(ARRAY_TO_STRING(v_RefNames, ','), '"', ''), ' ', '') AS "Added"
          INTO v_Declared
          FROM temp_fks fk WHERE fk."TableSchema" = v_Key."ChildSchema" AND fk."TableName" = v_Key."ChildTable" AND fk."Name" = v_Key."KeyName";
        IF (NOT FOUND OR v_Declared."Added") AND NOT COALESCE(v_Key."IsPeriod", FALSE) AND v_ChildNames IS NOT NULL THEN
          -- MATCH SIMPLE lets a row with any NULL in the key pass, MATCH FULL only one with nothing else.
          SELECT ' FROM ' || v_Child || ' c WHERE ' ||
                 CASE WHEN upper(v_Key."MatchType") = 'FULL' THEN 'NOT (' || STRING_AGG('c.' || QUOTE_IDENT(x.child) || ' IS NULL', ' AND ' ORDER BY x.ord) || ')'
                      ELSE STRING_AGG('c.' || QUOTE_IDENT(x.child) || ' IS NOT NULL', ' AND ' ORDER BY x.ord) END ||
                 ' AND NOT EXISTS (SELECT 1 FROM ' || v_Parent || ' p WHERE ' || STRING_AGG('p.' || QUOTE_IDENT(x.ref) || ' = c.' || QUOTE_IDENT(x.child), ' AND ' ORDER BY x.ord) || ')'
            INTO v_From
            FROM UNNEST(v_ChildNames, v_RefNames) WITH ORDINALITY AS x(child, ref, ord);
          BEGIN
            EXECUTE 'SELECT EXISTS (SELECT 1' || v_From || ')' INTO v_Breaks;
          EXCEPTION WHEN insufficient_privilege THEN
            v_Breaks := NULL;
          END;
          IF v_Breaks IS NULL THEN
            RAISE NOTICE 'WARNING: The stored rows of foreign key %.% could not be read. To find rows it would refuse: SELECT c.*%;', v_Child, quote_ident(v_Key."KeyName"), v_From;
          ELSIF v_Breaks AND v_Declared."Added" IS NULL AND v_Key."ForDelivery" THEN
            RAISE NOTICE 'WARNING: The deploy would put back foreign key %.%, not validated, over stored rows that have no matching row in %. Correct them. To find them: SELECT c.*%;', v_Child, quote_ident(v_Key."KeyName"), v_Parent, v_From;
          ELSIF v_Breaks THEN
            RAISE NOTICE 'WARNING: The deploy would fail. Foreign key %.% cannot go back over stored rows that have no matching row in %. Correct them. To find them: SELECT c.*%;', v_Child, quote_ident(v_Key."KeyName"), v_Parent, v_From;
            INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
            VALUES (pg_backend_pid(), 'foreignKey', v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName", 'wouldFail', 'Stored rows have no matching row in ' || v_Parent);
          END IF;
        END IF;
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
            IF p_AfterFailure THEN
              RAISE NOTICE 'WARNING: Foreign key %.%.% is off until a later deploy reaches its foreign-key step, which puts it back: the deploy failed while %.% has no key for it to reference', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName", v_Key."ParentSchema", v_Key."ParentTable";
            ELSE
              RAISE NOTICE 'WARNING: Foreign key %.%.% is off, because %.% has no key for it to reference. The next deploy after it has one adds it; to give it up, delete its row from "SchemaSmith"."RebuildSetAsideForeignKeys"', v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName", v_Key."ParentSchema", v_Key."ParentTable";
            END IF;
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
            -- Rows written before the deploy failed break it: it comes back NOT VALID, as it still guards every row written
            -- from now on, and the run says so. Noted, so the next deploy validates it.
            ELSIF SQLSTATE = '23503' AND (v_Key."ForDelivery" OR p_AfterFailure) THEN
              DELETE FROM "SchemaSmith"."RebuildSetAsideForeignKeys"
               WHERE "ChildSchema" = v_Key."ChildSchema" AND "ChildTable" = v_Key."ChildTable" AND "KeyName" = v_Key."KeyName";
              EXECUTE rtrim(v_Sql, ';') || ' NOT VALID;';
              CALL "SchemaSmith"."NotePendingValidation"(v_Key."ChildSchema", v_Key."ChildTable", v_Key."KeyName");
              INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
                VALUES (pg_backend_pid(), 'foreignKey', v_Key."ChildSchema" || '.' || v_Key."ChildTable" || '.' || v_Key."KeyName", 'created', 'restoredNotValidated');
              RAISE NOTICE 'WARNING: Foreign key %.% is back as it was before this deploy, and not validated: stored rows break it, and every deploy that declares this key fails until they fit. Once they do, the next deploy validates it, or run: ALTER TABLE % VALIDATE CONSTRAINT %;',
                v_Child, quote_ident(v_Key."KeyName"), v_Child, quote_ident(v_Key."KeyName");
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
      RAISE EXCEPTION 'Foreign keys set aside by a table rebuild or for the table data could not be restored, and stay recorded for the next run: %. To give one up, delete its row from "SchemaSmith"."RebuildSetAsideForeignKeys".', v_Failed;
    END IF;
  END IF;
END
$$;
