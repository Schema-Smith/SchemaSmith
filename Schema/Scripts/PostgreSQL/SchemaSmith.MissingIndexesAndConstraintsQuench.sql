-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- OnlineApply (OFF, PREFER, REQUIRE; a table's own value over it): on an existing table an index or key is built
-- CONCURRENTLY and a check is added NOT VALID and validated, both after this procedure (DeferOnlineWork).
CREATE OR REPLACE PROCEDURE "SchemaSmith"."MissingIndexesAndConstraintsQuench"(p_WhatIf BOOLEAN = FALSE, p_OnlineApply TEXT = 'OFF')
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
BEGIN
  -- Column existence / default checks below read pg_catalog directly rather than
  -- information_schema.columns. Under a correlated EXISTS over the per-iteration temp
  -- tables, the planner materialises the whole information_schema.columns view, which
  -- AccessShare-locks every table in the database and deadlocks parallel template
  -- iterations against siblings creating their own tables. pg_catalog scoped to the
  -- named schema+table locks nothing it doesn't need.

  -- #332: temp_existing_indexes is normally built by ModifiedTableQuench earlier in the
  -- same session. On a checkpoint-resumed run the ModifiedTables step is skipped, so the
  -- fresh session has no snapshot; rebuild it here when absent. Guarded so the normal path
  -- keeps the snapshot ModifiedTableQuench already built.
  IF to_regclass('pg_temp.temp_existing_indexes') IS NULL THEN
    CALL "SchemaSmith"."BuildExistingIndexesSnapshot"();
  END IF;

  -- Unsupported-feature policy: VIRTUAL generated columns require PostgreSQL 18. Below it the emit
  -- below skips the column entirely (STORED remains available and unaffected); 'fail' aborts naming
  -- the offending column(s), 'warn' (default) records a downgrade manifest row per declared-but-
  -- unsupported column. Same routing spine as the NULLS NOT DISTINCT / expression-statistics policies.
  IF "SchemaSmith"."ServerVersionNum"() < 18 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1
                     FROM temp_columns tc
                     WHERE tc."Virtual" AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                       AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)) THEN
      RAISE EXCEPTION 'VIRTUAL generated columns require PostgreSQL 18 (detected major %); column(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG(tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", ', ')
           FROM temp_columns tc
           WHERE tc."Virtual" AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
             AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped));
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'VIRTUAL generated column (PG18)',
               tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", 'downgraded'
          FROM temp_columns tc
          WHERE tc."Virtual" AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
            AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped);
    END IF;
  END IF;

  RAISE NOTICE 'Add New Computed Columns';
  SELECT STRING_AGG('RAISE NOTICE ''  Add new computed columns to %.% (%)'', ''' || REPLACE((tt."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tt."Name")::TEXT, '''', '''''') || ''', ''' || REPLACE(((SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ')
                     FROM temp_columns tc
                     WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                       AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                       AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                       AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)))::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' ' ||
                    -- Nullability belongs in the ADD: leaving it out built every generated column nullable, and a declared
                    -- NOT NULL then arrived one deploy late as a SET NOT NULL. PostgreSQL 18 accepts it on VIRTUAL too.
                    (SELECT STRING_AGG('ADD COLUMN ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || tc."DataType" || ' GENERATED ' || tc."Generated" || ' AS (' || tc."GenerationExpression" || ') ' || CASE WHEN tc."Virtual" THEN 'VIRTUAL' ELSE 'STORED' END
                                       || CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END, ', ')
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                         AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                         AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)) || ';' || CHR(10) ||
                    -- Object-change audit (#243 E5): one row per computed column added (folded ALTER above).
                    COALESCE((SELECT STRING_AGG('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || REPLACE((tt."Schema" || '.' || tt."Name" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
                                FROM temp_columns tc
                                WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                                  AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                                  AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                                  AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)), ''), CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))
      AND EXISTS (SELECT 1
                    FROM temp_columns tc
                    WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                      AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                      AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                      AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded computed-column 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'column', tt."Schema" || '.' || tt."Name" || '.' || tc."Name", 'wouldCreate'
        FROM temp_tables tt
        JOIN temp_columns tc ON tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
        WHERE EXISTS(SELECT 1 FROM pg_catalog.pg_class pc JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace WHERE pn.nspname = tt."Schema" AND pc.relname = tt."Name" AND pc.relkind IN ('r', 'p', 'v', 'm', 'f'))
          AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
          AND (NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
               -- Under WhatIf a column dropped to be re-added was not really dropped, but the real run adds it back.
               OR EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" ca
                           WHERE ca."SessionId" = pg_backend_pid() AND ca."ActionType" = 'wouldDrop' AND ca."ObjectType" = 'column'
                             AND ca."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name"))
          AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18);
  END IF;

  -- Unsupported-feature policy: NULLS NOT DISTINCT requires PostgreSQL 15. Below it the clause is
  -- omitted from the emit below (effective column coerced false in the parse); 'fail' aborts naming
  -- the offending index(es), 'warn' (default) records an unsupportedDowngrade manifest row per
  -- declared-but-unsupported index. Same routing as the --IndexOnly path (IndexOnlyQuench).
  IF "SchemaSmith"."ServerVersionNum"() < 15 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_indexes WHERE "NullsNotDistinctDeclared") THEN
      RAISE EXCEPTION 'NULLS NOT DISTINCT requires PostgreSQL 15 (detected major %); index(es): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_indexes WHERE "NullsNotDistinctDeclared");
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'NULLS NOT DISTINCT (PG15)',
               "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
          FROM temp_indexes
          WHERE "NullsNotDistinctDeclared";
    END IF;
  END IF;

  IF "SchemaSmith"."ServerVersionNum"() < 18 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_indexes WHERE "WithoutOverlapsDeclared") THEN
      RAISE EXCEPTION 'WITHOUT OVERLAPS requires PostgreSQL 18 (detected major %); key(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_indexes WHERE "WithoutOverlapsDeclared");
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'WITHOUT OVERLAPS (PG18)',
               "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
          FROM temp_indexes
          WHERE "WithoutOverlapsDeclared";
    END IF;
  END IF;

  -- A changed index declared unique that ModifiedTableQuench left in place (SchemaSmith.PendingIndexSwaps) is dropped
  -- here, in this step's transaction, and built by the pass below: rows the declared one refuses roll the drop back with
  -- the build, so the old one stays. CASCADE takes the foreign keys on it: each one whose columns the new key covers is
  -- put back as it was in the same transaction (online, in the follow-up), and ForeignKeyQuench adds the rest.
  -- OnlineApply: the declared one is built CONCURRENTLY under a scratch name after this pass, and swapped in for the old
  -- one in one statement batch; a build the rows refuse leaves the old one. A scratch index a stopped run left is
  -- dropped first.
  RAISE NOTICE 'Replace Changed Unique Indexes';
  DROP TABLE IF EXISTS temp_swap_indexes;
  CREATE TEMPORARY TABLE temp_swap_indexes AS
    SELECT DISTINCT ps."Schema" AS "TableSchema", ps."TableName", ps."IndexName",
           x."Name" IS NOT NULL OR COALESCE(ei."UniqueConstraint", FALSE) OR COALESCE(ei."PrimaryKey", FALSE) AS "IsConstraint",
           ti."Name" IS NOT NULL AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ps."Schema", ps."TableName",
             CASE WHEN ti."WithoutOverlaps" THEN 'withoutOverlaps' WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END) IS NOT DISTINCT FROM 'online' AS "Online",
           'ss_swap_' || LEFT(md5(ps."Schema" || '.' || ps."TableName" || '.' || ps."IndexName"), 16) AS "Scratch"
      FROM "SchemaSmith"."PendingIndexSwaps" ps
      LEFT JOIN temp_indexes ti ON ti."TableSchema" = ps."Schema" AND ti."TableName" = ps."TableName" AND ti."Name" = ps."IndexName"
      -- A changed exclusion constraint is recorded with them.
      LEFT JOIN temp_excludes x ON x."TableSchema" = ps."Schema" AND x."TableName" = ps."TableName" AND x."Name" = ps."IndexName"
      LEFT JOIN temp_existing_indexes ei ON ei."TableSchema" = ps."Schema" AND ei."TableName" = ps."TableName" AND ei."IndexName" = ps."IndexName"
     WHERE ps."SessionId" = CASE WHEN p_WhatIf THEN pg_backend_pid() ELSE 0 END
       AND (ti."Name" IS NOT NULL OR x."Name" IS NOT NULL)
       AND to_regclass("SchemaSmith"."QuoteName"(ps."Schema") || '.' || "SchemaSmith"."QuoteName"(ps."IndexName")) IS NOT NULL;
  -- A primary key the package declares under another name: the old one is dropped in the transaction that adds the
  -- declared one (online, in the follow-up that attaches it), so rows the declared one refuses leave the old one.
  DROP TABLE IF EXISTS temp_swap_primary_keys;
  CREATE TEMPORARY TABLE temp_swap_primary_keys AS
    SELECT DISTINCT ps."Schema" AS "TableSchema", ps."TableName", ps."IndexName" AS "OldName", ti."Name" AS "NewName",
           "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ps."Schema", ps."TableName",
             CASE WHEN COALESCE(ti."WithoutOverlaps", FALSE) THEN 'withoutOverlaps' ELSE 'constraint' END) IS NOT DISTINCT FROM 'online' AS "Online"
      FROM "SchemaSmith"."PendingIndexSwaps" ps
      JOIN pg_index li ON li.indexrelid = to_regclass("SchemaSmith"."QuoteName"(ps."Schema") || '.' || "SchemaSmith"."QuoteName"(ps."IndexName"))
                      AND li.indisprimary
      JOIN temp_indexes ti ON ti."TableSchema" = ps."Schema" AND ti."TableName" = ps."TableName" AND COALESCE(ti."PrimaryKey", FALSE) AND ti."Name" <> ps."IndexName"
     WHERE ps."SessionId" = CASE WHEN p_WhatIf THEN pg_backend_pid() ELSE 0 END
       AND NOT EXISTS (SELECT 1 FROM temp_indexes t2
                        WHERE t2."TableSchema" = ps."Schema" AND t2."TableName" = ps."TableName" AND t2."Name" = ps."IndexName")
       AND to_regclass("SchemaSmith"."QuoteName"(ps."Schema") || '.' || "SchemaSmith"."QuoteName"(ti."Name")) IS NULL;
  -- The foreign keys on each replaced key, put back after it (temp_swap_after) when a unique key on the same columns,
  -- not partial and not deferrable, is there to take them, so a failure before the foreign-key step leaves them in force.
  -- Online, a key comes back NOT VALID in the follow-up and is validated after this pass, under VALIDATE's weaker lock.
  DROP TABLE IF EXISTS temp_swap_put_back;
  CREATE TEMPORARY TABLE temp_swap_put_back AS
    SELECT s."TableSchema", s."TableName", s."OldName", s."Online", fk.conname::TEXT AS "Name", fk.convalidated AS "Validated",
           fk.conrelid::BIGINT AS "ChildOid", c."Child", cn.nspname || '.' || cc.relname || '.' || fk.conname AS "Label",
           format($f$DO $ss_put_back$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = %s AND conname = %L)
     AND EXISTS (SELECT 1 FROM pg_index i
                  WHERE i.indrelid = %s AND i.indisunique AND i.indimmediate AND i.indpred IS NULL AND i.indexprs IS NULL
                    AND (SELECT array_agg(a ORDER BY a) FROM unnest((i.indkey::int2[])[0:i.indnkeyatts - 1]) a) = %L::int2[]) THEN
    RAISE NOTICE '  Putting back foreign key %%', %L;
    EXECUTE %L;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), 'foreignKey', %L, 'created');
  END IF;
END $ss_put_back$;$f$,
                  fk.conrelid::BIGINT, fk.conname, fk.confrelid::BIGINT, (SELECT array_agg(k ORDER BY k) FROM unnest(fk.confkey) k)::TEXT,
                  cn.nspname || '.' || cc.relname || '.' || fk.conname,
                  'ALTER TABLE ' || c."Child" || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(fk.conname) || ' ' || pg_get_constraintdef(fk.oid) ||
                  CASE WHEN s."Online" AND fk.convalidated THEN ' NOT VALID' ELSE '' END || ';',
                  cn.nspname || '.' || cc.relname || '.' || fk.conname) AS "Script"
      FROM (SELECT sw."TableSchema", sw."TableName", sw."IndexName" AS "OldName", sw."Online" FROM temp_swap_indexes sw
            UNION ALL
            SELECT spk."TableSchema", spk."TableName", spk."OldName", spk."Online" FROM temp_swap_primary_keys spk) s
      JOIN pg_constraint fk ON fk.contype = 'f' AND fk.conparentid = 0
                           AND fk.conindid = to_regclass("SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."OldName"))
      JOIN pg_class cc ON cc.oid = fk.conrelid
      JOIN pg_namespace cn ON cn.oid = cc.relnamespace
      CROSS JOIN LATERAL (SELECT "SchemaSmith"."QuoteName"(cn.nspname) || '.' || "SchemaSmith"."QuoteName"(cc.relname) AS "Child") c;
  -- What the swap puts back after it, in its transaction. A column of the old primary key that the package makes nullable
  -- drops NOT NULL once that key is gone (ModifiedTableQuench leaves it). The replica identity and the clustering an old
  -- index carried go with it when it is dropped: they are set on the new one where the package declares them, or where it
  -- leaves the replica identity alone and the old index held it.
  DROP TABLE IF EXISTS temp_swap_after;
  CREATE TEMPORARY TABLE temp_swap_after AS
    SELECT s."TableSchema", s."TableName", s."OldName",
           COALESCE((SELECT STRING_AGG('ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                                       ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(a.attname) || ' DROP NOT NULL;', CHR(10) ORDER BY a.attnum) || CHR(10)
                       FROM pg_attribute a
                       JOIN temp_columns col ON col."TableSchema" = s."TableSchema" AND col."TableName" = s."TableName" AND col."Name" = a.attname AND col."Nullable"
                      WHERE li.indisprimary AND a.attrelid = li.indrelid AND a.attnum = ANY (li.indkey) AND a.attnotnull AND NOT a.attisdropped), '') ||
           CASE WHEN (tt."ReplicaIdentity" = 'INDEX' AND tt."ReplicaIdentityIndex" = s."NewName")
                     OR (COALESCE(tt."ReplicaIdentity", '') = '' AND li.indisreplident AND s."NewName" = s."OldName")
                THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                     ' REPLICA IDENTITY USING INDEX ' || "SchemaSmith"."QuoteName"(s."NewName") || ';' || CHR(10)
                ELSE '' END ||
           CASE WHEN COALESCE(ti."Clustered", FALSE)
                THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                     ' CLUSTER ON ' || "SchemaSmith"."QuoteName"(s."NewName") || ';' || CHR(10)
                ELSE '' END ||
           COALESCE((SELECT STRING_AGG(pb."Script", CHR(10) ORDER BY pb."Label") || CHR(10)
                       FROM temp_swap_put_back pb
                      WHERE pb."TableSchema" = s."TableSchema" AND pb."TableName" = s."TableName" AND pb."OldName" = s."OldName"), '') AS "Statements"
      FROM (SELECT sw."TableSchema", sw."TableName", sw."IndexName" AS "OldName", sw."IndexName" AS "NewName" FROM temp_swap_indexes sw
            UNION ALL
            SELECT spk."TableSchema", spk."TableName", spk."OldName", spk."NewName" FROM temp_swap_primary_keys spk) s
      JOIN pg_index li ON li.indexrelid = to_regclass("SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."OldName"))
      LEFT JOIN temp_tables tt ON tt."Schema" = s."TableSchema" AND tt."Name" = s."TableName"
      LEFT JOIN temp_indexes ti ON ti."TableSchema" = s."TableSchema" AND ti."TableName" = s."TableName" AND ti."Name" = s."NewName";
  SELECT STRING_AGG('RAISE NOTICE ''  Replacing % % in one transaction'', ''' || REPLACE((CASE WHEN sw."IsConstraint" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' ||
                    REPLACE((sw."TableSchema" || '.' || sw."TableName" || '.' || sw."IndexName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    CASE WHEN sw."IsConstraint"
                         THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(sw."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."TableName") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(sw."IndexName") || ' CASCADE;'
                         ELSE 'DROP INDEX ' || "SchemaSmith"."QuoteName"(sw."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."IndexName") || ' CASCADE;' END || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' ||
                    REPLACE((CASE WHEN sw."IsConstraint" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' ||
                    REPLACE((sw."TableSchema" || '.' || sw."TableName" || '.' || sw."IndexName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM (SELECT sw."TableSchema", sw."TableName", sw."IndexName", sw."IsConstraint" FROM temp_swap_indexes sw WHERE NOT sw."Online"
          UNION ALL
          SELECT spk."TableSchema", spk."TableName", spk."OldName", TRUE FROM temp_swap_primary_keys spk WHERE NOT spk."Online") sw;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF NOT p_WhatIf THEN
    SELECT STRING_AGG('CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Clearing a scratch index ' || sw."TableSchema" || '.' || sw."Scratch") || ', ' ||
                      quote_literal('DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(sw."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."Scratch") || ';') || ', NULL, NULL);', CHR(10))
      INTO sql_script
      FROM temp_swap_indexes sw
     WHERE sw."Online";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
  END IF;
  -- Under WhatIf the index is still there; the 'wouldDrop' row has the pass below print it as built, as the real run builds it.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), CASE WHEN sw."IsConstraint" THEN 'constraint' ELSE 'index' END,
             sw."TableSchema" || '.' || sw."TableName" || '.' || sw."IndexName", 'wouldDrop'
        FROM temp_swap_indexes sw
      UNION ALL
      SELECT pg_backend_pid(), 'constraint', spk."TableSchema" || '.' || spk."TableName" || '.' || spk."OldName", 'wouldDrop'
        FROM temp_swap_primary_keys spk;
  END IF;

  RAISE NOTICE 'Add Missing Indexes'; -- Includes Primary Keys and Unique Constraints
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing %.%.%'', ''' || REPLACE((CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'Constraint ' ELSE 'Index ' END || ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."Name" || CASE WHEN COALESCE(ti."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ti."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE f."Form" WHEN 'online' THEN ' (online, after this pass)'
                                  WHEN 'unavailable' THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(ti."TableSchema", ti."TableName", k."Kind") || ')'
                                  ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    CASE WHEN f."Form" = 'online' AND NOT p_WhatIf
                         THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Building ' || CASE WHEN k."Kind" = 'index' THEN 'Index ' ELSE 'Constraint ' END || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ' concurrently') || ', ' ||
                              quote_literal(sv."Statement") || ', ' || quote_literal(sv."Cleanup") || ', ' ||
                              quote_literal(sv."FollowUp") || ');'
                         WHEN f."Form" = 'online' THEN sv."Statement" || CHR(10) || sv."FollowUp"
                         ELSE x."Statement" || CHR(10) ||
                              CASE WHEN f."Form" IS NULL
                                   THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE((CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name")::TEXT, '''', '''''') || ''', ''created'');'
                                   ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' || REPLACE((CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name")::TEXT, '''', '''''') || ''', ''created'', ''' || REPLACE((f."Form")::TEXT, '''', '''''') || ''');' END
                    END, CHR(10))
    INTO sql_script
    FROM temp_indexes ti
    LEFT JOIN temp_swap_indexes sw ON sw."TableSchema" = ti."TableSchema" AND sw."TableName" = ti."TableName" AND sw."IndexName" = ti."Name" AND sw."Online"
    LEFT JOIN temp_swap_primary_keys spk ON spk."TableSchema" = ti."TableSchema" AND spk."TableName" = ti."TableName" AND spk."NewName" = ti."Name" AND spk."Online"
    LEFT JOIN temp_swap_after sa ON sa."TableSchema" = ti."TableSchema" AND sa."TableName" = ti."TableName" AND sa."OldName" = COALESCE(sw."IndexName", spk."OldName")
    CROSS JOIN LATERAL (SELECT CASE WHEN ti."WithoutOverlaps" THEN 'withoutOverlaps' WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END AS "Kind") k
    CROSS JOIN LATERAL (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName", k."Kind") AS "Form") f
    CROSS JOIN LATERAL (SELECT CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey"
                         THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(ti."Name") || ' ' ||
                              CASE WHEN ti."PrimaryKey" THEN 'PRIMARY KEY ' ELSE 'UNIQUE ' || CASE WHEN ti."NullsNotDistinct" THEN 'NULLS NOT DISTINCT ' ELSE '' END END ||
                              '(' || "SchemaSmith"."QuoteIndexColumnList"(ti."IndexColumns") || CASE WHEN ti."WithoutOverlaps" THEN ' WITHOUT OVERLAPS' ELSE '' END || ')' ||
                              -- INCLUDE and the storage parameters, as the CREATE INDEX branch below emits them.
                              -- Left out, the deployed constraint never matched its declaration, and every deploy
                              -- dropped it CASCADE, taking its inbound foreign keys, and added it back (PG-031).
                              CASE WHEN NULLIF(ti."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(ti."IncludeColumns") || ')' ELSE '' END ||
                              -- fillfactor only when declared, and only for the access methods that take it (IndexWithClause).
                              "SchemaSmith"."IndexWithClause"(ti."FillFactorDeclared", ti."FillFactor", ti."AccessMethod", ti."StorageParameters") ||
                              -- USING INDEX TABLESPACE precedes DEFERRABLE per the table-constraint grammar
                              -- (verified live on 16). Emitted only when declared: unset means placement is
                              -- not managed, so the backing index follows default_tablespace as before.
                              CASE WHEN COALESCE(ti."Tablespace", '') <> '' THEN ' USING INDEX TABLESPACE ' || "SchemaSmith"."QuoteName"(ti."Tablespace") ELSE '' END ||
                              CASE WHEN ti."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
                              CASE WHEN ti."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END || ';'
                         ELSE 'CREATE ' || CASE WHEN ti."Unique" THEN 'UNIQUE ' ELSE '' END || 'INDEX ' || "SchemaSmith"."QuoteName"(ti."Name") || ' ON ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' ' ||
                              'USING ' || COALESCE(ti."AccessMethod", 'btree') || ' ' ||
                              '(' || "SchemaSmith"."QuoteIndexColumnList"(ti."IndexColumns") || ')' ||
                              CASE WHEN NULLIF(ti."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(ti."IncludeColumns") || ')' ELSE '' END ||
                              -- NULLS NOT DISTINCT belongs after INCLUDE and before WITH per the CREATE INDEX grammar.
                              CASE WHEN ti."Unique" AND ti."NullsNotDistinct" THEN ' NULLS NOT DISTINCT' ELSE '' END ||
                              -- One WITH clause: fillfactor only when declared (and only for the access methods that
                              -- take it) plus StorageParameters, any access method (IndexWithClause).
                              "SchemaSmith"."IndexWithClause"(ti."FillFactorDeclared", ti."FillFactor", ti."AccessMethod", ti."StorageParameters") || ' ' ||
                              -- TABLESPACE follows WITH and precedes WHERE per the CREATE INDEX grammar
                              -- (verified live on 16).
                              CASE WHEN COALESCE(ti."Tablespace", '') <> '' THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(ti."Tablespace") ELSE '' END ||
                              CASE WHEN NULLIF(ti."FilterExpression", '') IS NOT NULL THEN ' WHERE ' || ti."FilterExpression" ELSE '' END || ';'
                         END AS "Statement") x
    -- The online forms. A key is built as its unique index and attached USING INDEX, which keeps the index's INCLUDE,
    -- storage parameters, tablespace and NULLS NOT DISTINCT, and takes DEFERRABLE on the attach.
    CROSS JOIN LATERAL (SELECT CASE WHEN k."Kind" = 'index'
                                    THEN 'CREATE ' || CASE WHEN ti."Unique" THEN 'UNIQUE ' ELSE '' END || 'INDEX CONCURRENTLY ' || SUBSTRING(x."Statement" FROM POSITION('INDEX ' IN x."Statement") + 6)
                                    ELSE 'CREATE UNIQUE INDEX CONCURRENTLY ' || "SchemaSmith"."QuoteName"(ti."Name") || ' ON ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") ||
                                         ' USING btree (' || "SchemaSmith"."QuoteIndexColumnList"(ti."IndexColumns") || ')' ||
                                         CASE WHEN NULLIF(ti."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(ti."IncludeColumns") || ')' ELSE '' END ||
                                         CASE WHEN NOT ti."PrimaryKey" AND ti."NullsNotDistinct" THEN ' NULLS NOT DISTINCT' ELSE '' END ||
                                         "SchemaSmith"."IndexWithClause"(ti."FillFactorDeclared", ti."FillFactor", ti."AccessMethod", ti."StorageParameters") ||
                                         CASE WHEN COALESCE(ti."Tablespace", '') <> '' THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(ti."Tablespace") ELSE '' END || ';'
                               END AS "Statement",
                               CASE WHEN k."Kind" = 'index' THEN ''
                                    ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(ti."Name") ||
                                         CASE WHEN ti."PrimaryKey" THEN ' PRIMARY KEY' ELSE ' UNIQUE' END || ' USING INDEX ' || "SchemaSmith"."QuoteName"(ti."Name") ||
                                         CASE WHEN ti."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
                                         CASE WHEN ti."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END || ';' || CHR(10) END ||
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' ||
                               REPLACE((CASE WHEN k."Kind" = 'index' THEN 'index' ELSE 'constraint' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name")::TEXT, '''', '''''') || ''', ''created'', ''online'');' AS "FollowUp") o
    -- An online replace (see the swap above): the build under the scratch name, and a follow-up that drops the old one and
    -- puts the new one under the declared name, the constraint attached USING INDEX, which renames it.
    CROSS JOIN LATERAL (SELECT CASE WHEN sw."IndexName" IS NULL THEN o."Statement"
                                    ELSE 'CREATE UNIQUE INDEX CONCURRENTLY ' || "SchemaSmith"."QuoteName"(sw."Scratch") ||
                                         SUBSTRING(o."Statement" FROM LENGTH('CREATE UNIQUE INDEX CONCURRENTLY ' || "SchemaSmith"."QuoteName"(ti."Name")) + 1) END AS "Statement",
                               "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(COALESCE(sw."Scratch", ti."Name")) AS "Cleanup",
                               -- A primary key declared under another name: the old one goes in the follow-up that attaches the new.
                               CASE WHEN spk."OldName" IS NULL THEN ''
                                    ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(spk."OldName") || ' CASCADE;' || CHR(10) ||
                                         'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Mode", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' ||
                                         REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || spk."OldName", '''', '''''') || ''', ''online'', ''dropped'');' || CHR(10) END ||
                               CASE WHEN sw."IndexName" IS NULL THEN o."FollowUp"
                                    ELSE CASE WHEN sw."IsConstraint"
                                              THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(ti."Name") || ' CASCADE;'
                                              ELSE 'DROP INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' CASCADE;' END || CHR(10) ||
                                         'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Mode", "ActionType") VALUES (pg_backend_pid(), ' ||
                                         CASE WHEN sw."IsConstraint" THEN '''constraint''' ELSE '''index''' END || ', ''' ||
                                         REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name", '''', '''''') || ''', ''online'', ''dropped'');' || CHR(10) ||
                                         CASE WHEN k."Kind" = 'index'
                                              THEN 'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."Scratch") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(ti."Name") || ';' || CHR(10) || o."FollowUp"
                                              ELSE REPLACE(o."FollowUp", ' USING INDEX ' || "SchemaSmith"."QuoteName"(ti."Name"), ' USING INDEX ' || "SchemaSmith"."QuoteName"(sw."Scratch")) END END ||
                               COALESCE(CHR(10) || NULLIF(sa."Statements", ''), '') ||
                               -- The swap's record goes with the swap: a build or follow-up that fails leaves it for the next run.
                               CASE WHEN COALESCE(sw."IndexName", spk."OldName") IS NOT NULL AND NOT p_WhatIf
                                    THEN CHR(10) || 'DELETE FROM "SchemaSmith"."PendingIndexSwaps" WHERE "SessionId" = 0 AND "Schema" = ' || quote_literal(ti."TableSchema") ||
                                         ' AND "TableName" = ' || quote_literal(ti."TableName") || ' AND "IndexName" = ' || quote_literal(COALESCE(sw."IndexName", spk."OldName")) || ';'
                                    ELSE '' END AS "FollowUp") sv
    WHERE sw."IndexName" IS NOT NULL
       OR NOT EXISTS (SELECT * 
                        FROM pg_index idx
                        JOIN pg_class tc ON tc.oid = idx.indrelid
                                        AND tc.relkind IN ('r', 'p')
                                        AND tc.relname = ti."TableName"
                                        AND tc.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
                        JOIN pg_class i ON i.oid = idx.indexrelid
                        WHERE i.relname = ti."Name")
       -- Under WhatIf a modified index was not really dropped, but the real run re-creates it.
       OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                 WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                   AND a."ObjectType" IN ('index', 'constraint')
                                   AND a."ObjectName" = ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name"));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- A foreign key an online replace puts back NOT VALID is validated after the build and its follow-up.
  IF NOT p_WhatIf THEN
    SELECT STRING_AGG('CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating foreign key ' || pb."Label") || ', ' ||
                      quote_literal(format($f$DO $ss_validate$
BEGIN
  IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = %s AND conname = %L AND NOT convalidated) THEN
    EXECUTE %L;
  END IF;
END $ss_validate$;$f$, pb."ChildOid", pb."Name", 'ALTER TABLE ' || pb."Child" || ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(pb."Name") || ';')) ||
                      ', NULL, NULL);', CHR(10) ORDER BY pb."Label")
      INTO sql_script
      FROM temp_swap_put_back pb
     WHERE pb."Online" AND pb."Validated";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
  END IF;

  -- #363: WhatIf twin of the embedded 'index'/'constraint' 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END,
             ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName",
                                             CASE WHEN ti."WithoutOverlaps" THEN 'withoutOverlaps' WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END)
        FROM temp_indexes ti
        WHERE NOT EXISTS (SELECT *
                            FROM pg_index idx
                            JOIN pg_class tc ON tc.oid = idx.indrelid
                                            AND tc.relkind IN ('r', 'p')
                                            AND tc.relname = ti."TableName"
                                            AND tc.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
                            JOIN pg_class i ON i.oid = idx.indexrelid
                            WHERE i.relname = ti."Name")
           -- Under WhatIf a modified index was not really dropped, but the real run re-creates it.
           OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                     WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                       AND a."ObjectType" IN ('index', 'constraint')
                                       AND a."ObjectName" = ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name"));
  END IF;

  -- The swaps above that ran in this transaction; an online one carries these in its follow-up.
  SELECT STRING_AGG(sa."Statements", CHR(10))
    INTO sql_script
    FROM temp_swap_after sa
   WHERE sa."Statements" <> ''
     AND (EXISTS (SELECT 1 FROM temp_swap_indexes sw
                   WHERE NOT sw."Online" AND sw."TableSchema" = sa."TableSchema" AND sw."TableName" = sa."TableName" AND sw."IndexName" = sa."OldName")
          OR EXISTS (SELECT 1 FROM temp_swap_primary_keys spk
                      WHERE NOT spk."Online" AND spk."TableSchema" = sa."TableSchema" AND spk."TableName" = sa."TableName" AND spk."OldName" = sa."OldName"));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  RAISE NOTICE 'Fixup Table Cluster';
  SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    "SchemaSmith"."AfterOnlineBuild"(t."Schema", new_clust."NewCluster", 'Clustering ' || t."Schema" || '.' || t."Name" || ' on ' || new_clust."NewCluster",
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                      CASE WHEN new_clust."NewCluster" IS NOT NULL
                           THEN 'CLUSTER ON ' || "SchemaSmith"."QuoteName"(new_clust."NewCluster")
                           ELSE 'SET WITHOUT CLUSTER' END || ';') ||
                    -- A table this run creates is recorded as created; clustering it is part of that, not a change of its own.
                    CASE WHEN EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" ca
                                       WHERE ca."SessionId" = pg_backend_pid() AND ca."ObjectType" = 'table' AND ca."ActionType" IN ('created', 'wouldCreate')
                                         AND ca."ObjectName" = t."Schema" || '.' || t."Name")
                         THEN ''
                         ELSE CHR(10) || 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''modified'');' END, CHR(10))
    INTO sql_script
    FROM temp_tables t
    LEFT JOIN (SELECT ti."TableSchema", ti."TableName", ti."Name" AS "NewCluster"
                 FROM temp_indexes ti
                 WHERE ti."Clustered") AS new_clust ON new_clust."TableSchema" = t."Schema"
                                                   AND new_clust."TableName" = t."Name"
    LEFT JOIN (SELECT ei."TableSchema", ei."TableName", ei."IndexName" AS "OldCluster"
                 FROM temp_existing_indexes ei
                 WHERE ei."Clustered") AS old_clust ON old_clust."TableSchema" = t."Schema"
                                                   AND old_clust."TableName" = t."Name"
    WHERE COALESCE("NewCluster", '') != COALESCE("OldCluster", '');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Unsupported-feature policy: expression statistics (CREATE STATISTICS on an expression, detected by a
  -- parenthesised StatisticsColumns) require PostgreSQL 14 - below it PG rejects them (0A000 "only simple
  -- column references are allowed in CREATE STATISTICS"). 'fail' aborts naming the offending statistic(s);
  -- 'warn' (default) records a downgrade manifest row and the emit below skips them. Same routing spine as
  -- the NULLS NOT DISTINCT policy above.
  IF "SchemaSmith"."ServerVersionNum"() < 14 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_statistics WHERE "StatisticsColumns" LIKE '%(%') THEN
      RAISE EXCEPTION 'Expression statistics require PostgreSQL 14 (detected major %); statistic(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_statistics WHERE "StatisticsColumns" LIKE '%(%');
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'expression statistics (PG14)',
               ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name", 'downgraded'
          FROM temp_statistics ts
          WHERE ts."StatisticsColumns" LIKE '%(%'
            AND NOT EXISTS (SELECT 1 FROM pg_statistic_ext ste JOIN pg_class rel ON rel.oid = ste.stxrelid
                              JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace AND nsp.nspname = ts."TableSchema" AND rel.relname = ts."TableName"
                              WHERE ste.stxname = ts."Name");
    END IF;
  END IF;

  RAISE NOTICE 'Add Missing Statistics';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing statistics %.%.%'', ''' || REPLACE((ts."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ts."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ts."Name" || CASE WHEN COALESCE(ts."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ts."VariantName", '''', '''''') || ')' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'CREATE STATISTICS ' || "SchemaSmith"."QuoteName"(COALESCE(ts."StatisticsSchema", ts."TableSchema")) || '.' || "SchemaSmith"."QuoteName"(ts."Name") ||
                    -- EXPRESSIONS is not a kind CREATE STATISTICS accepts; an extracted package carries it.
                    "SchemaSmith"."StatisticsKindClause"(ts."Kind") ||
                    ' ON ' || "SchemaSmith"."QuoteIndexColumnList"(ts."StatisticsColumns") ||
                    ' FROM ' || "SchemaSmith"."QuoteName"(ts."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ts."TableName") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''statistic'', ''' || REPLACE((ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_statistics ts
    WHERE (NOT EXISTS (SELECT 1
                        FROM pg_statistic_ext ste
                        JOIN pg_class rel ON rel.oid = ste.stxrelid
                        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                                             AND nsp.nspname = ts."TableSchema"
                                             AND rel.relname = ts."TableName"
                        WHERE ste.stxname = ts."Name")
           -- Under WhatIf a changed object was not really dropped, so it is printed as created too, as the real run re-creates it.
           OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                     WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'statistic'
                                       AND a."ObjectName" = ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name")))
      -- Skip expression statistics below PostgreSQL 14 (routed through the unsupported-feature policy above).
      AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  CALL "SchemaSmith"."StatisticsTargetQuench"(p_WhatIf);

  -- #363: WhatIf twin of the embedded 'statistic'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'statistic', ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name", 'wouldCreate'
        FROM temp_statistics ts
        WHERE (NOT EXISTS (SELECT 1
                             FROM pg_statistic_ext ste
                             JOIN pg_class rel ON rel.oid = ste.stxrelid
                             JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                                                  AND nsp.nspname = ts."TableSchema"
                                                  AND rel.relname = ts."TableName"
                             WHERE ste.stxname = ts."Name")
               -- Under WhatIf a modified statistic was not really dropped, but the real run re-creates it.
               OR EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                           WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'statistic'
                             AND a."ObjectName" = ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name"))
          AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  END IF;

  RAISE NOTICE 'Add Missing Exclude Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing exclude constraint %.%.%'', ''' || REPLACE((tc."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN f."Form" IS NOT NULL THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(tc."TableSchema", tc."TableName", 'exclusion') || ')' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(tc."Name") || ' EXCLUDE' || 
                    CASE WHEN NULLIF(TRIM(tc."AccessMethod"), '') IS NOT NULL THEN ' USING ' || tc."AccessMethod" ELSE '' END ||
                    ' (' || (SELECT STRING_AGG("SchemaSmith"."QuoteIndexColumnList"((celem ->> 'Column')::TEXT) || ' WITH ' || (celem ->> 'Operator')::TEXT, ',')
                               FROM JSON_ARRAY_ELEMENTS(tc."ExcludeColumns"::JSON) AS celem) || ')' ||
                    -- The backing index's extras, in the grammar's order: INCLUDE, WITH, USING INDEX TABLESPACE, WHERE.
                    CASE WHEN NULLIF(tc."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(tc."IncludeColumns") || ')' ELSE '' END ||
                    CASE WHEN NULLIF(tc."StorageParameters", '') IS NOT NULL THEN ' WITH (' || tc."StorageParameters" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(tc."Tablespace", '') IS NOT NULL THEN ' USING INDEX TABLESPACE ' || "SchemaSmith"."QuoteName"(tc."Tablespace") ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tc."FilterExpression"), '') IS NOT NULL THEN ' WHERE (' || tc."FilterExpression" || ')' ELSE '' END ||
                    CASE WHEN tc."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
                    CASE WHEN tc."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END || ';' || CHR(10) ||
                    CASE WHEN f."Form" IS NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'', ''unavailable'');' END, CHR(10))
    INTO sql_script
    FROM temp_excludes tc
    CROSS JOIN LATERAL (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'exclusion') AS "Form") f
    WHERE NOT EXISTS (SELECT 1
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                             AND nsp.nspname = tc."TableSchema"
                                             AND rel.relname = tc."TableName"
                        WHERE con.contype = 'x'
                          AND con.conname = tc."Name")
       -- Under WhatIf a changed object was not really dropped, so it is printed as created too, as the real run re-creates it.
       OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                 WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                                   AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name"));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded exclude-constraint 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'constraint', tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'exclusion')
        FROM temp_excludes tc
        WHERE NOT EXISTS (SELECT 1
                            FROM pg_constraint con
                            JOIN pg_class rel ON rel.oid = con.conrelid
                            JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                 AND nsp.nspname = tc."TableSchema"
                                                 AND rel.relname = tc."TableName"
                            WHERE con.contype = 'x'
                              AND con.conname = tc."Name")
           -- Under WhatIf a modified exclude constraint was not really dropped, but the real run re-creates it.
           OR EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                       WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                         AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name");
  END IF;

  -- Expression convergence (#242). A change to an existing policy's USING or WITH CHECK text is applied with
  -- ALTER POLICY: non-destructive, so there is never an instant where the table has RLS on and the rule missing
  -- -- which is exactly what DROP + CREATE would open. It runs BEFORE the add-missing pass so a policy created on
  -- this run (which has no mapping row yet) is not ALTERed on the same run. A policy whose Permissive, Command,
  -- Roles, or clause presence changed is left to the DROP + CREATE pass below: ALTER cannot change those, and
  -- cannot remove a clause.
  --
  -- First deploy after upgrade: an existing policy has no mapping row, so the comparison falls back to text,
  -- and one authored in a form PostgreSQL rewrites is ALTERed once and then recorded. That is a one-time
  -- re-application of the SAME rule, not a behaviour change to it.
  RAISE NOTICE 'Alter Row Level Security Policies Whose Expressions Changed';
  SELECT STRING_AGG('RAISE NOTICE ''  Altering policy %.%.%'', ''' || REPLACE((tp."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER POLICY ' || QUOTE_IDENT(tp."Name") ||
                    ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
                    CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
                         THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
                         THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || REPLACE((tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_policies tp
    JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
   WHERE UPPER(pol.permissive COLLATE "C") = tp."Permissive"
       AND UPPER(pol.cmd COLLATE "C") = tp."Command"
       AND (SELECT CASE WHEN 'public' = ANY(d.a) THEN ARRAY['public'] ELSE d.a END FROM (SELECT ARRAY(SELECT CASE WHEN TRIM(x) LIKE '"%"' THEN REPLACE(SUBSTRING(TRIM(x) FROM 2 FOR LENGTH(TRIM(x)) - 2), '""', '"') ELSE LOWER(TRIM(x) COLLATE "C") END FROM UNNEST("SchemaSmith"."SplitTopLevelList"(tp."Roles")) AS x ORDER BY 1) AS a) d)
           = (SELECT ARRAY(SELECT r::TEXT FROM UNNEST(pol.roles) AS r ORDER BY 1))
       AND (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) = (pol.qual IS NULL)
       AND (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) = (pol.with_check IS NULL)
     AND ((NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL AND pol.qual IS NOT NULL
             AND "SchemaSmith"."StripParenWrapping"(pol.qual) <> TRIM(tp."UsingExpression")
             AND NOT "SchemaSmith"."ExpressionMapUnchanged"(tp."TableSchema", tp."TableName", 'POLICY', tp."Name",
                   'using', tp."UsingExpression", pol.qual))
         OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL AND pol.with_check IS NOT NULL
             AND "SchemaSmith"."StripParenWrapping"(pol.with_check) <> TRIM(tp."WithCheckExpression")
             AND NOT "SchemaSmith"."ExpressionMapUnchanged"(tp."TableSchema", tp."TableName", 'POLICY', tp."Name",
                   'check', tp."WithCheckExpression", pol.with_check)));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'policy', tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name", 'wouldModify'
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
       WHERE UPPER(pol.permissive COLLATE "C") = tp."Permissive"
       AND UPPER(pol.cmd COLLATE "C") = tp."Command"
       AND (SELECT CASE WHEN 'public' = ANY(d.a) THEN ARRAY['public'] ELSE d.a END FROM (SELECT ARRAY(SELECT CASE WHEN TRIM(x) LIKE '"%"' THEN REPLACE(SUBSTRING(TRIM(x) FROM 2 FOR LENGTH(TRIM(x)) - 2), '""', '"') ELSE LOWER(TRIM(x) COLLATE "C") END FROM UNNEST("SchemaSmith"."SplitTopLevelList"(tp."Roles")) AS x ORDER BY 1) AS a) d)
           = (SELECT ARRAY(SELECT r::TEXT FROM UNNEST(pol.roles) AS r ORDER BY 1))
       AND (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) = (pol.qual IS NULL)
       AND (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) = (pol.with_check IS NULL)
         AND ((NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL AND pol.qual IS NOT NULL
             AND "SchemaSmith"."StripParenWrapping"(pol.qual) <> TRIM(tp."UsingExpression")
             AND NOT "SchemaSmith"."ExpressionMapUnchanged"(tp."TableSchema", tp."TableName", 'POLICY', tp."Name",
                   'using', tp."UsingExpression", pol.qual))
         OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL AND pol.with_check IS NOT NULL
             AND "SchemaSmith"."StripParenWrapping"(pol.with_check) <> TRIM(tp."WithCheckExpression")
             AND NOT "SchemaSmith"."ExpressionMapUnchanged"(tp."TableSchema", tp."TableName", 'POLICY', tp."Name",
                   'check', tp."WithCheckExpression", pol.with_check)));
  END IF;

  -- Row-level security policies (#rls, gap item D1). Created when absent.
  --
  -- A declared policy that does not exist is created; one no longer declared is dropped; a changed Permissive,
  -- Command, Roles or clause presence is a DROP + CREATE; and a changed USING / WITH CHECK expression is an
  -- ALTER POLICY (the pass immediately above), compared through the expression map so PostgreSQL's rewrite of
  -- the text is not mistaken for a change.
  RAISE NOTICE 'Add Missing Row Level Security Policies';
  SELECT STRING_AGG('RAISE NOTICE ''  Creating policy %.%.%'', ''' || REPLACE((tp."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'CREATE POLICY ' || QUOTE_IDENT(tp."Name") ||
                    ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
                    ' AS ' || tp."Permissive" ||
                    ' FOR ' || tp."Command" ||
                    ' TO ' || tp."Roles" ||
                    CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
                         THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
                         THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || REPLACE((tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name")::TEXT, '''', '''''') || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_policies tp
    WHERE NOT EXISTS (SELECT 1 FROM pg_policies pol
                       WHERE pol.schemaname = tp."TableSchema"
                         AND pol.tablename = tp."TableName"
                         AND pol.policyname = tp."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'policy', tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name", 'wouldCreate'
        FROM temp_policies tp
        WHERE NOT EXISTS (SELECT 1 FROM pg_policies pol
                           WHERE pol.schemaname = tp."TableSchema"
                             AND pol.tablename = tp."TableName"
                             AND pol.policyname = tp."Name");
  END IF;

  -- Re-converge an EXISTING policy whose exact-comparable attributes drifted from the declaration:
  -- Permissive (PERMISSIVE/RESTRICTIVE), Command (ALL/SELECT/...) and the Roles set. These are real,
  -- security-relevant changes that previously no-op'd silently. PostgreSQL has no ALTER for them, so it is
  -- DROP + CREATE -- which also reapplies the declared USING / WITH CHECK expressions -- and so is adding or
  -- removing a clause. An expression-only change is the ALTER POLICY pass above. Roles is compared as a
  -- normalised, order-insensitive set of identifiers (quoted keeps its case); a list holding PUBLIC is PUBLIC alone,
  -- as PostgreSQL stores it.
  RAISE NOTICE 'Re-converge Changed Row Level Security Policies';
  SELECT STRING_AGG('RAISE NOTICE ''  Re-creating policy %.%.%'', ''' || REPLACE((tp."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tp."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'DROP POLICY ' || QUOTE_IDENT(tp."Name") || ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") || ';' || CHR(10) ||
                    'CREATE POLICY ' || QUOTE_IDENT(tp."Name") ||
                    ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
                    ' AS ' || tp."Permissive" ||
                    ' FOR ' || tp."Command" ||
                    ' TO ' || tp."Roles" ||
                    CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
                         THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
                         THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || REPLACE((tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_policies tp
    JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
    WHERE UPPER(pol.permissive COLLATE "C") <> tp."Permissive"
       OR UPPER(pol.cmd COLLATE "C") <> tp."Command"
       OR (SELECT CASE WHEN 'public' = ANY(d.a) THEN ARRAY['public'] ELSE d.a END FROM (SELECT ARRAY(SELECT CASE WHEN TRIM(x) LIKE '"%"' THEN REPLACE(SUBSTRING(TRIM(x) FROM 2 FOR LENGTH(TRIM(x)) - 2), '""', '"') ELSE LOWER(TRIM(x) COLLATE "C") END FROM UNNEST("SchemaSmith"."SplitTopLevelList"(tp."Roles")) AS x ORDER BY 1) AS a) d)
          <> (SELECT ARRAY(SELECT r::TEXT FROM UNNEST(pol.roles) AS r ORDER BY 1))
       -- A clause added or removed: ALTER POLICY can set a clause but never remove one.
       OR (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) <> (pol.qual IS NULL)
       OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) <> (pol.with_check IS NULL);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'policy', tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name", 'wouldModify'
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
        WHERE UPPER(pol.permissive COLLATE "C") <> tp."Permissive"
           OR UPPER(pol.cmd COLLATE "C") <> tp."Command"
           OR (SELECT CASE WHEN 'public' = ANY(d.a) THEN ARRAY['public'] ELSE d.a END FROM (SELECT ARRAY(SELECT CASE WHEN TRIM(x) LIKE '"%"' THEN REPLACE(SUBSTRING(TRIM(x) FROM 2 FOR LENGTH(TRIM(x)) - 2), '""', '"') ELSE LOWER(TRIM(x) COLLATE "C") END FROM UNNEST("SchemaSmith"."SplitTopLevelList"(tp."Roles")) AS x ORDER BY 1) AS a) d)
              <> (SELECT ARRAY(SELECT r::TEXT FROM UNNEST(pol.roles) AS r ORDER BY 1))
           OR (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) <> (pol.qual IS NULL)
           OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) <> (pol.with_check IS NULL);
  END IF;

  -- A policy that is no longer declared is DROPPED, and deliberately without an opt-out flag: a stale
  -- policy is a live access-control rule, so leaving one behind is a security posture nobody declared.
  -- That is a stronger reason to drop than exists for an index or a statistic.
  RAISE NOTICE 'Drop Removed Row Level Security Policies';
  SELECT STRING_AGG('DROP POLICY ' || QUOTE_IDENT(pol.policyname) ||
                    ' ON ' || QUOTE_IDENT(pol.schemaname) || '.' || QUOTE_IDENT(pol.tablename) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || REPLACE((pol.schemaname || '.' || pol.tablename || '.' || pol.policyname)::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM pg_policies pol
    JOIN temp_tables tt ON tt."Schema" = pol.schemaname AND tt."Name" = pol.tablename
    WHERE NOT EXISTS (SELECT 1 FROM temp_policies tp
                       WHERE tp."TableSchema" = pol.schemaname
                         AND tp."TableName" = pol.tablename
                         AND tp."Name" = pol.policyname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'policy', pol.schemaname || '.' || pol.tablename || '.' || pol.policyname, 'wouldDrop'
        FROM pg_policies pol
        JOIN temp_tables tt ON tt."Schema" = pol.schemaname AND tt."Name" = pol.tablename
        WHERE NOT EXISTS (SELECT 1 FROM temp_policies tp
                           WHERE tp."TableSchema" = pol.schemaname
                             AND tp."TableName" = pol.tablename
                             AND tp."Name" = pol.policyname);
  END IF;

  RAISE NOTICE 'Add Missing Defaults';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing default for %.%.%'', ''' || REPLACE((tc."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(tc."Name") || ' SET DEFAULT ' || tc."Default" ||';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")::TEXT, '''', '''''') || ' (default)'', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_columns tc
    WHERE NULLIF(tc."Default", '') IS NOT NULL
      AND EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped AND NOT a.atthasdef);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded default-constraint 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'constraint', tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ' (default)', 'wouldCreate'
        FROM temp_columns tc
        WHERE NULLIF(tc."Default", '') IS NOT NULL
          AND EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped AND NOT a.atthasdef);
  END IF;

  -- Unsupported-feature policy: NOT ENFORCED requires PostgreSQL 18. Below it the clause is omitted here and in
  -- ForeignKeyQuench (the constraint deploys enforced); 'fail' aborts before anything is created, naming the
  -- constraints; 'warn' (default) is recorded by ConstraintStateQuench once the constraints exist, one downgraded
  -- manifest row each.
  IF "SchemaSmith"."ServerVersionNum"() < 18 AND "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
     AND (EXISTS (SELECT 1 FROM temp_checks WHERE NOT "Enforced") OR EXISTS (SELECT 1 FROM temp_fks WHERE NOT "Enforced")) THEN
    RAISE EXCEPTION 'NOT ENFORCED constraints require PostgreSQL 18 (detected major %); constraint(s): %',
      "SchemaSmith"."ServerVersionNum"(),
      (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
         FROM (SELECT "TableSchema", "TableName", "Name" FROM temp_checks WHERE NOT "Enforced"
               UNION ALL SELECT "TableSchema", "TableName", "Name" FROM temp_fks WHERE NOT "Enforced") x);
  END IF;

  -- A changed check is replaced by one ALTER TABLE that drops the old one and adds the declared one: PostgreSQL applies
  -- it whole or not at all, so stored rows the new check refuses leave the old one in force. ModifiedTableQuench drops a
  -- changed check only when a column it reads changes type. With OnlineApply it is swapped in after a validation (below).
  RAISE NOTICE 'Replace Changed Check Constraints';
  DROP TABLE IF EXISTS temp_check_replace;
  CREATE TEMPORARY TABLE temp_check_replace AS
    SELECT tc."TableSchema", tc."TableName", tc."Name" AS "LiveName", tc."Name" AS "AuditName",
           ' CHECK (' || tc."Expression" || ')' ||
           CASE WHEN tc."NoInherit" THEN ' NO INHERIT' ELSE '' END ||
           CASE WHEN NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' NOT ENFORCED' ELSE '' END ||
           CASE WHEN NOT tc."Validated" AND NOT (NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18) THEN ' NOT VALID'
                WHEN tc."Validated" AND tc."Enforced" AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check') = 'online' THEN ' NOT VALID'
                ELSE '' END AS "Definition",
           tc."Validated" AND tc."Enforced" AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check') = 'online' AS "Online"
      FROM temp_checks tc
      JOIN pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName"))
                            AND con.contype = 'c' AND con.conname = tc."Name"
     WHERE COALESCE(con.connoinherit, FALSE) <> tc."NoInherit"
        OR (tc."EnforcedDeclared" IS NOT NULL AND "SchemaSmith"."ConstraintEnforced"(con.oid) <> (tc."Enforced" OR "SchemaSmith"."ServerVersionNum"() < 18))
        OR ("SchemaSmith"."CheckPredicate"(con.oid) <> tc."Expression"
            AND NOT "SchemaSmith"."ExpressionMapUnchanged"(tc."TableSchema", tc."TableName", 'CHECK', tc."Name",
                      'expression', tc."Expression", "SchemaSmith"."CheckPredicate"(con.oid)));
  INSERT INTO temp_check_replace
    SELECT col."TableSchema", col."TableName", con.conname, col."TableSchema" || '.' || col."TableName" || '.' || con.conname,
           ' CHECK (' || col."CheckExpression" || ')' ||
           CASE WHEN "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, col."TableSchema", col."TableName", 'check') = 'online' THEN ' NOT VALID' ELSE '' END,
           "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, col."TableSchema", col."TableName", 'check') = 'online'
      FROM temp_columns col
      JOIN pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(col."TableSchema") || '.' || "SchemaSmith"."QuoteName"(col."TableName"))
                            AND con.contype = 'c' AND con.conname = 'CK_' || col."TableName" || '_' || col."Name"
     WHERE NULLIF(col."CheckExpression", '') IS NOT NULL
       AND "SchemaSmith"."CheckPredicate"(con.oid) <> col."CheckExpression"
       AND NOT "SchemaSmith"."ExpressionMapUnchanged"(col."TableSchema", col."TableName", 'CHECK', con.conname,
                 'expression', col."CheckExpression", "SchemaSmith"."CheckPredicate"(con.oid));
  UPDATE temp_check_replace SET "AuditName" = "TableSchema" || '.' || "TableName" || '.' || "LiveName";
  -- Under WhatIf, a check ModifiedTableQuench drops for a column's type change ('wouldDrop') is printed there.
  DELETE FROM temp_check_replace r
   WHERE p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                               WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                                 AND a."ObjectName" = r."AuditName");
  -- A scratch check a stopped online replace left behind, that no replace below reuses. Only a name this tool makes (the
  -- prefix and sixteen hex digits) and only while NOT VALID: a scratch that validates is renamed in the same batch.
  SELECT STRING_AGG('ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") ||
                    ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(con.conname) || ';', CHR(10))
    INTO sql_script
    FROM temp_tables tt
    JOIN pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name"))
                          AND con.contype = 'c' AND con.conname ~ '^ss_swapc_[0-9a-f]{16}$' AND NOT con.convalidated
   WHERE NOT EXISTS (SELECT 1 FROM temp_check_replace r
                      WHERE r."Online" AND r."TableSchema" = tt."Schema" AND r."TableName" = tt."Name"
                        AND con.conname = 'ss_swapc_' || LEFT(md5(r."TableSchema" || '.' || r."TableName" || '.' || r."LiveName"), 16));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  -- OnlineApply: the declared check is added NOT VALID under a scratch name beside the old one, validated after this pass,
  -- and swapped in by a follow-up that drops the old one and renames it, in one batch. Rows the declared check refuses
  -- stop the validation, and the old check stays in force.
  SELECT STRING_AGG('RAISE NOTICE ''  Replacing check constraint % in one statement'', ''' || REPLACE(r."AuditName", '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(r."TableSchema") || '.' || "SchemaSmith"."QuoteName"(r."TableName") ||
                    ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."LiveName") || ', ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."LiveName") || r."Definition" || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE(r."AuditName", '''', '''''') || ''', ''dropped'');' || CHR(10) ||
                    -- Mode comes before ActionType so the row ends in a quoted value, which a preview's printed script leaves out.
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "Mode", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE(r."AuditName", '''', '''''') || ''', ' ||
                    COALESCE(quote_literal("SchemaSmith"."OnlineApplyForm"(p_OnlineApply, r."TableSchema", r."TableName", 'check')), 'NULL') || ', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_check_replace r
   WHERE NOT COALESCE(r."Online", FALSE);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  SELECT STRING_AGG('RAISE NOTICE ''  Replacing check constraint % (online: added under a scratch name, validated after this pass, then swapped in)'', ''' || REPLACE(r."AuditName", '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE ' || v."Table" || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(v."Scratch") ||
                    ', ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(v."Scratch") || r."Definition" || ';' || CHR(10) ||
                    CASE WHEN p_WhatIf THEN v."Validate" || CHR(10) || v."FollowUp"
                         ELSE 'CALL "SchemaSmith"."DeferOnlineWorkWithUndo"(' || quote_literal('Validating constraint ' || r."AuditName") || ', ' || quote_literal(v."Validate") || ', ' ||
                              quote_literal(v."FollowUp") || ', ' ||
                              quote_literal('ALTER TABLE ' || v."Table" || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(v."Scratch") || ';') || ');' END, CHR(10))
    INTO sql_script
    FROM temp_check_replace r
    CROSS JOIN LATERAL (SELECT "SchemaSmith"."QuoteName"(r."TableSchema") || '.' || "SchemaSmith"."QuoteName"(r."TableName") AS "Table",
                               'ss_swapc_' || LEFT(md5(r."TableSchema" || '.' || r."TableName" || '.' || r."LiveName"), 16) AS "Scratch") n
    CROSS JOIN LATERAL (SELECT n."Table", n."Scratch",
                               'ALTER TABLE ' || n."Table" || ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(n."Scratch") || ';' AS "Validate",
                               'ALTER TABLE ' || n."Table" || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(r."LiveName") || ';' || CHR(10) ||
                               'ALTER TABLE ' || n."Table" || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(n."Scratch") || ' TO ' || "SchemaSmith"."QuoteName"(r."LiveName") || ';' || CHR(10) ||
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ' ||
                               quote_literal(r."AuditName") || ', ''dropped'', ''online'');' || CHR(10) ||
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ' ||
                               quote_literal(r."AuditName") || ', ''created'', ''online'');' AS "FollowUp") v
   WHERE COALESCE(r."Online", FALSE);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  RAISE NOTICE 'Add Missing Check Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing check constraint %.%.%'', ''' || REPLACE((tc."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    -- NO INHERIT and NOT ENFORCED are part of the definition; NOT VALID is the ADD option that leaves the
                    -- existing rows unchecked. A NOT ENFORCED constraint is not validated by definition, so NOT VALID is
                    -- left off it. PostgreSQL rejects DEFERRABLE on a CHECK, so the deprecated keys are never emitted.
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(tc."Name") || ' CHECK (' || tc."Expression" || ')' ||
                    CASE WHEN tc."NoInherit" THEN ' NO INHERIT' ELSE '' END ||
                    CASE WHEN NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18 THEN ' NOT ENFORCED' ELSE '' END ||
                    CASE WHEN NOT tc."Validated" AND NOT (NOT tc."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18) THEN ' NOT VALID'
                         WHEN v."Online" THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    -- OnlineApply: the check is added NOT VALID, which holds its lock for an instant, and validated after this
                    -- pass under the weaker lock VALIDATE takes.
                    CASE WHEN v."Online" AND p_WhatIf THEN v."Validate" || CHR(10)
                         WHEN v."Online" THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name") || ', ' || quote_literal(v."Validate") || ', NULL, NULL);' || CHR(10)
                         ELSE '' END ||
                    CASE WHEN v."Form" IS NOT NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'', ''' || REPLACE((v."Form")::TEXT, '''', '''''') || ''');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")::TEXT, '''', '''''') || ''', ''created'');' END, CHR(10))
    INTO sql_script
    FROM temp_checks tc
    CROSS JOIN LATERAL (SELECT f."Form", tc."Validated" AND tc."Enforced" AND f."Form" = 'online' AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(tc."Name") || ';' AS "Validate"
                          FROM (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check') AS "Form") f) v
    WHERE NOT EXISTS (SELECT 1 
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                             AND nsp.nspname = tc."TableSchema"
                                             AND rel.relname = tc."TableName"
                        WHERE con.contype = 'c'
                          AND con.conname = tc."Name")
       -- Under WhatIf a changed object was not really dropped, so it is printed as created too, as the real run re-creates it.
       OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                 WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                                   AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name"
                                   -- Printed already by ModifiedTableQuench, which puts back a check it drops for a column's type change.
                                   AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" w WHERE w."SessionId" = pg_backend_pid() AND w."ActionType" = 'wouldCreate' AND w."ObjectType" = 'constraint' AND w."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name")));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded check-constraint 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'constraint', tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check')
        FROM temp_checks tc
        WHERE NOT EXISTS (SELECT 1
                            FROM pg_constraint con
                            JOIN pg_class rel ON rel.oid = con.conrelid
                            JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                 AND nsp.nspname = tc."TableSchema"
                                                 AND rel.relname = tc."TableName"
                            WHERE con.contype = 'c'
                              AND con.conname = tc."Name")
           -- Under WhatIf a modified check was not really dropped, but the real run re-creates it.
           OR EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                       WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                         AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name"
                         -- Printed already by ModifiedTableQuench, which puts back a check it drops for a column's type change.
                         AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" w WHERE w."SessionId" = pg_backend_pid() AND w."ActionType" = 'wouldCreate' AND w."ObjectType" = 'constraint' AND w."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name"));
  END IF;

  -- Column-level checks get a deterministic name (CK_<table>_<column>) so create-idempotency
  -- and modify-detection (in ModifiedTableQuench) can both key on it.
  RAISE NOTICE 'Add Missing Column Check Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing column check constraint %.%.%'', ''' || REPLACE((tc."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"('CK_' || tc."TableName" || '_' || tc."Name") || ' CHECK (' || tc."CheckExpression" || ')' ||
                    CASE WHEN v."Online" THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    -- OnlineApply: the check is added NOT VALID, which holds its lock for an instant, and validated after this
                    -- pass under the weaker lock VALIDATE takes.
                    CASE WHEN v."Online" AND p_WhatIf THEN v."Validate" || CHR(10)
                         WHEN v."Online" THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name") || ', ' || quote_literal(v."Validate") || ', NULL, NULL);' || CHR(10)
                         ELSE '' END ||
                    CASE WHEN v."Form" IS NOT NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name")::TEXT, '''', '''''') || ''', ''created'', ''' || REPLACE((v."Form")::TEXT, '''', '''''') || ''');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || REPLACE((tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name")::TEXT, '''', '''''') || ''', ''created'');' END, CHR(10))
    INTO sql_script
    FROM temp_columns tc
    CROSS JOIN LATERAL (SELECT f."Form", f."Form" = 'online' AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"('CK_' || tc."TableName" || '_' || tc."Name") || ';' AS "Validate"
                          FROM (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check') AS "Form") f) v
    WHERE NULLIF(tc."CheckExpression", '') IS NOT NULL
      AND (NOT EXISTS (SELECT 1
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                             AND nsp.nspname = tc."TableSchema"
                                             AND rel.relname = tc."TableName"
                        WHERE con.contype = 'c'
                          AND con.conname = 'CK_' || tc."TableName" || '_' || tc."Name")
           -- Under WhatIf a changed object was not really dropped, so it is printed as created too, as the real run re-creates it.
           OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                     WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                                       AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name"
                                       -- Printed already by ModifiedTableQuench, which puts back a check it drops for a column's type change.
                                       AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" w WHERE w."SessionId" = pg_backend_pid() AND w."ActionType" = 'wouldCreate' AND w."ObjectType" = 'constraint' AND w."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name"))));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded column-check 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'constraint', tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check')
        FROM temp_columns tc
        WHERE NULLIF(tc."CheckExpression", '') IS NOT NULL
          AND (NOT EXISTS (SELECT 1
                             FROM pg_constraint con
                             JOIN pg_class rel ON rel.oid = con.conrelid
                             JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                  AND nsp.nspname = tc."TableSchema"
                                                  AND rel.relname = tc."TableName"
                             WHERE con.contype = 'c'
                               AND con.conname = 'CK_' || tc."TableName" || '_' || tc."Name")
               -- Under WhatIf a modified column check was not really dropped, but the real run re-creates it.
               OR EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                           WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'constraint'
                             AND a."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name"
                             -- Printed already by ModifiedTableQuench, which puts back a check it drops for a column's type change.
                             AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" w WHERE w."SessionId" = pg_backend_pid() AND w."ActionType" = 'wouldCreate' AND w."ObjectType" = 'constraint' AND w."ObjectName" = tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name")));
  END IF;

  -- WhatIf twins of the check replaces, written after the add passes, which read 'wouldDrop' as missing.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'constraint', r."AuditName", 'wouldDrop' FROM temp_check_replace r;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'constraint', r."AuditName", 'wouldCreate', "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, r."TableSchema", r."TableName", 'check')
        FROM temp_check_replace r;
  END IF;

  -- The replaces this deploy left for this step are done, or previewed. An online one is queued, and its follow-up clears
  -- its own record, so a deploy resumed after a build or follow-up that failed still replaces it.
  DELETE FROM "SchemaSmith"."PendingIndexSwaps" ps
   USING temp_tables tt
   WHERE ps."SessionId" = CASE WHEN p_WhatIf THEN pg_backend_pid() ELSE 0 END
     AND ps."Schema" = tt."Schema" AND ps."TableName" = tt."Name"
     AND (p_WhatIf
          OR (NOT EXISTS (SELECT 1 FROM temp_swap_indexes sw
                           WHERE sw."Online" AND sw."TableSchema" = ps."Schema" AND sw."TableName" = ps."TableName" AND sw."IndexName" = ps."IndexName")
              AND NOT EXISTS (SELECT 1 FROM temp_swap_primary_keys spk
                               WHERE spk."Online" AND spk."TableSchema" = ps."Schema" AND spk."TableName" = ps."TableName" AND spk."OldName" = ps."IndexName")));

END
$$;