-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

CREATE OR REPLACE PROCEDURE "SchemaSmith"."IndexOnlyQuench"
(p_ProductName VARCHAR(50),
 p_TableDefinitions TEXT,
 p_WhatIf BOOLEAN = FALSE,
 p_DropUnknownIndexes BOOLEAN = FALSE,
 p_DropIndexesRemovedFromProduct BOOLEAN = TRUE,
 p_UpdateFillFactor BOOLEAN = TRUE,
 p_CaptureWouldDrop BOOLEAN = FALSE,
 -- OnlineApply (OFF, PREFER, REQUIRE), a table's own value over it: as in MissingIndexesAndConstraintsQuench and
 -- ModifiedTableQuench, builds and by-absence drops go CONCURRENTLY after this procedure (DeferOnlineWork).
 p_OnlineApply TEXT = 'OFF')
    LANGUAGE plpgsql
  -- JIT off: see the measurement in SchemaSmith.TableQuench.sql. Every procedure carries this, not just
  -- the ones that look like entry points -- the product CALLs ModifiedTableQuench and its siblings
  -- directly (SchemaQuench/DatabaseQuench.cs), so "nested" is not a safe assumption to plan around.
  SET jit = 'off'
AS $$
DECLARE
  table_json TEXT = CASE WHEN LEFT(p_TableDefinitions, 1) = '[' THEN p_TableDefinitions ELSE '[' || p_TableDefinitions || ']' END;
  sql_script TEXT = '';
  missing_tablespaces TEXT;
  attached_changed TEXT;
BEGIN
    -- Dropped first like every other temp table in this procedure. A PostgreSQL TEMPORARY table lives for
    -- the SESSION, not the call, so without this a second IndexOnlyQuench on the same connection dies with
    -- 42P07, "relation temp_tables already exists" -- the first call works and every later one fails.
    -- temp_indexes, temp_statistics and temp_indexes_to_drop below have always had their DROP; this one
    -- was the odd one out, and the omission was unreachable while the emitted CALL was missing
    -- p_ProductName and the procedure could never run at all on PostgreSQL.
    DROP TABLE IF EXISTS temp_tables;
    CREATE TEMPORARY TABLE temp_tables AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT te.ord AS "_RowId",
           elem ->> 'Schema' AS "Schema",
           elem ->> 'Name' AS "Name",
           COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(elem ->> 'OldName', '') AS "OldName",
           COALESCE((elem ->> 'RowLevelSecurity')::BOOLEAN, false) AS "RowLevelSecurity",
           COALESCE((elem ->> 'ForceRowLevelSecurity')::BOOLEAN, false) AS "ForceRowLevelSecurity",
           COALESCE(elem ->> 'AccessMethod', '') AS "AccessMethod",
           COALESCE(elem ->> 'PersistenceType', '') AS "PersistenceType",
           -- ReplicaIdentityQuench runs immediately after this procedure in the SAME emitted batch
           -- (DatabaseQuench's PostgreSQL index-only branch) and reads both of these off temp_tables --
           -- its very first statement does, so a missing column is not a quiet degrade but
           -- 42703 at exit 2 AFTER the indexes have been created. This procedure builds its OWN
           -- temp_tables rather than reusing ParseTableJsonIntoTempTables', so every column a
           -- batch-mate reads has to be declared in both. Same rule the temp_indexes comment below
           -- states for index columns. Empty string means "not declared, leave the server alone".
           COALESCE(UPPER((elem ->> 'ReplicaIdentity') COLLATE "C"), '') AS "ReplicaIdentity",
           COALESCE(elem ->> 'ReplicaIdentityIndex', '') AS "ReplicaIdentityIndex",
           CASE WHEN p_UpdateFillFactor THEN true ELSE COALESCE((elem ->> 'UpdateFillFactor')::BOOLEAN, false) END AS "UpdateFillFactor",
           (elem ->> 'DropIndexesRemovedFromProduct')::BOOLEAN AS "DropIndexesRemovedFromProduct",
           UPPER(NULLIF(TRIM(elem ->> 'OnlineApply'), '') COLLATE "C") AS "OnlineApply"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) WITH ORDINALITY AS te(elem, ord);

    SELECT STRING_AGG('DELETE FROM temp_tables WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_tables
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_indexes;
    CREATE TEMPORARY TABLE temp_indexes AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT COALESCE(elem ->> 'Schema', '') AS "TableSchema",
           COALESCE(elem ->> 'Name', '') AS "TableName",
           COALESCE(celem ->> 'Name', '') AS "Name",
           COALESCE((celem ->> 'PrimaryKey')::BOOLEAN, false) AS "PrimaryKey",
           COALESCE((celem ->> 'Unique')::BOOLEAN, false) AS "Unique",
           COALESCE((celem ->> 'UniqueConstraint')::BOOLEAN, false) AS "UniqueConstraint",
           COALESCE((celem ->> 'Clustered')::BOOLEAN, false) AS "Clustered",
           REGEXP_REPLACE(COALESCE(celem ->> 'IndexColumns', ''), '\s*,\s*', ',', 'g') AS "IndexColumns",
           COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
           -- A temporal key's backing index is GiST, implied by the flag rather than declared.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 AND COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) THEN 'gist'
                ELSE COALESCE(celem ->> 'AccessMethod', 'btree') END AS "AccessMethod",
           -- IndexOnlyQuench builds its OWN temp_indexes rather than reusing the one
           -- ParseTableJsonIntoTempTables makes, so every index column has to be declared in both.
           COALESCE(celem ->> 'Tablespace', '') AS "Tablespace",
           COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
           celem ->> 'Description' AS "Description",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           -- Below PG15 NULLS NOT DISTINCT does not exist: the effective column drives compare + emit
           -- (coerced false so an old target neither churns nor emits an unsupported clause), while the
           -- raw declared value drives the unsupported-feature policy (fail | warn-with-downgrade) below.
           -- On a primary key the clause decides nothing (the columns cannot be NULL) and the engine never records it,
           -- so it is neither emitted nor compared there; --Validate reports it (SS-IDX-004).
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 15 AND NOT COALESCE((celem ->> 'PrimaryKey')::BOOLEAN, false) THEN COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) ELSE false END AS "NullsNotDistinct",
           CASE WHEN NOT COALESCE((celem ->> 'PrimaryKey')::BOOLEAN, false) THEN COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) ELSE false END AS "NullsNotDistinctDeclared",
           -- WITHOUT OVERLAPS is PostgreSQL 18: the effective value drives compare + emit (false below 18, so an old
           -- target neither churns nor emits the clause), the declared value drives the unsupported-feature policy.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 THEN COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) ELSE false END AS "WithoutOverlaps",
           COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) AS "WithoutOverlapsDeclared",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           CASE WHEN p_UpdateFillFactor THEN true ELSE COALESCE((celem ->> 'UpdateFillFactor')::BOOLEAN, false) END AS "UpdateFillFactor",
           -- Undeclared (absent or 0) is the engine's default for the access method, which is what the live index has
           -- when nobody set one; only a declared value is written into the CREATE (IndexWithClause).
           COALESCE(NULLIF((celem ->> 'FillFactor')::INT2, 0),
                    "SchemaSmith"."IndexFillFactorDefault"(CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 AND COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) THEN 'gist'
                                                                ELSE COALESCE(celem ->> 'AccessMethod', 'btree') END)) AS "FillFactor",
           NULLIF((celem ->> 'FillFactor')::INT2, 0) IS NOT NULL AS "FillFactorDeclared",
           -- Index storage parameters (the WITH clause) canonicalised for comparison: key=value pairs
           -- sorted by key, because reloptions reorders itself and the declared map has no order. fillfactor
           -- is excluded here -- FillFactor above owns it -- so a package declaring only fillfactor produces
           -- an empty StorageParameters and compares equal to a live index that has only fillfactor.
           COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                       FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)
                      WHERE sp.k <> 'fillfactor'), '') AS "StorageParameters"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) WITH ORDINALITY AS te(elem, ord)
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Indexes')::JSON) AS celem(value)
     WHERE te.ord IN (SELECT "_RowId" FROM temp_tables);

    UPDATE temp_indexes -- Table-level setting overrides index-level setting when true
       SET "UpdateFillFactor" = true
       WHERE NOT "UpdateFillFactor"
         AND EXISTS (SELECT * 
                       FROM temp_tables t 
                       WHERE t."Schema" = "TableSchema"
                         AND t."Name" = "TableName"
                         AND t."UpdateFillFactor" = true);

    SELECT STRING_AGG('DELETE FROM temp_indexes WHERE "TableSchema" = ''' || REPLACE(("TableSchema")::TEXT, '''', '''''') || ''' AND "TableName" = ''' || REPLACE(("TableName")::TEXT, '''', '''''') || ''' AND "Name" = ''' || REPLACE(("Name")::TEXT, '''', '''''') || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_indexes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
    -- DDL, naming what declares it, as SQL Server refuses a missing partition scheme or filegroup.
    missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                              FROM (SELECT 'index ' || i."TableSchema" || '.' || i."TableName" || '.' || i."Name" AS what, i."Tablespace" AS ts
                                  FROM temp_indexes i JOIN temp_tables t ON t."Schema" = i."TableSchema" AND t."Name" = i."TableName") d
                             WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname IN (d.ts, LOWER(d.ts COLLATE "C"))));
    IF missing_tablespaces IS NOT NULL THEN
      RAISE EXCEPTION 'Tablespace not found: %. Create it, or remove Tablespace from the declaration.', missing_tablespaces;
    END IF;

    -- Unsupported-feature policy: NULLS NOT DISTINCT requires PostgreSQL 15. On an older target the
    -- effective column above already omits the clause; here the policy decides how to surface that.
    -- 'fail' aborts pre-emptively naming the offending index(es); 'warn' (default) records an
    -- unsupportedDowngrade manifest row per declared-but-unsupported index and lets the deploy proceed.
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

    DROP TABLE IF EXISTS temp_statistics;
    CREATE TEMPORARY TABLE temp_statistics AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT celem ->> 'Description' AS "Description",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           NULLIF(celem ->> 'Schema', '') AS "StatisticsSchema",
           -- NULL when the package says nothing: the target is then unmanaged (13+; policy-gated below).
           (celem ->> 'StatisticsTarget')::INT AS "StatisticsTarget",
           COALESCE(celem ->> 'Kind', '') AS "Kind",
           COALESCE(celem ->> 'StatisticsColumns', '') AS "StatisticsColumns",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) WITH ORDINALITY AS te(elem, ord)
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Statistics')::JSON) AS celem(value)
     WHERE te.ord IN (SELECT "_RowId" FROM temp_tables);

    SELECT STRING_AGG('DELETE FROM temp_statistics WHERE "TableSchema" = ''' || REPLACE(("TableSchema")::TEXT, '''', '''''') || ''' AND "TableName" = ''' || REPLACE(("TableName")::TEXT, '''', '''''') || ''' AND "Name" = ''' || REPLACE(("Name")::TEXT, '''', '''''') || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_statistics
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    RAISE NOTICE 'Collect Existing Indexes';
    -- #508: a filter the engine already holds in its own words is recorded, not rebuilt.
    CALL "SchemaSmith"."ExpressionMapAdopt"(p_WhatIf);
    CALL "SchemaSmith"."BuildExistingIndexesSnapshot"();

    -- #242. A partial index's predicate is compared in more than one place (the drop/modify election and the
    -- rename join), and PostgreSQL never renders it the way it was authored. Neutralise the difference ONCE, in
    -- the live snapshot: where the mapping vouches that the declared predicate produced the live one, the
    -- snapshot adopts the declared text and every later comparison compares equal. The snapshot only -- the
    -- CREATE path emits the declared text, and the recorder reads the catalog directly.
    UPDATE temp_existing_indexes ei
       SET "FilterExpression" = i."FilterExpression"
      FROM temp_indexes i
     WHERE i."TableSchema" = ei."TableSchema"
       AND i."TableName" = ei."TableName"
       AND i."Name" = ei."IndexName"
       AND COALESCE(i."FilterExpression", '') != ''
       AND COALESCE(i."FilterExpression", '') != COALESCE(ei."FilterExpression", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter',
             i."FilterExpression", COALESCE(ei."FilterExpression", ''));

    -- Expression index keys, the same way: PostgreSQL stores lower(email) on a varchar column as lower((email)::text),
    -- so the declared list (as NormalizeIndexColumnList gives it) is taken where the map vouches for the pair.
    UPDATE temp_existing_indexes ei
       SET "IndexColumns" = "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns")
      FROM temp_indexes i
     WHERE i."TableSchema" = ei."TableSchema"
       AND i."TableName" = ei."TableName"
       AND i."Name" = ei."IndexName"
       AND i."IndexColumns" LIKE '%(%'
       AND "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") != COALESCE(ei."IndexColumns", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(i."TableSchema", i."TableName", 'INDEX', i."Name", 'keys',
             "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns"), COALESCE(ei."IndexColumns", ''));

    RAISE NOTICE 'Handle Renamed Indexes And Unique Constraints';
    -- The rename pairs are materialised, not just rendered to SQL: the drop election below starts from the
    -- PRE-rename snapshot, where a renamed index still carries its old name and is absent from the package --
    -- so without excluding these it was elected as unknown (or removed) and the deploy logged dropping it
    -- right after renaming it.
    DROP TABLE IF EXISTS temp_index_renames;
    CREATE TEMPORARY TABLE temp_index_renames AS
      SELECT ei."TableSchema", ei."TableName", ei."IndexName" AS "OldName", i."Name" AS "NewName",
             ei."PrimaryKey", ei."UniqueConstraint"
      FROM temp_existing_indexes ei
      JOIN temp_indexes i ON i."TableSchema" = ei."TableSchema"
                         AND i."TableName" = ei."TableName"
                         AND i."Name" != ei."IndexName"
                         -- The declared lists are compared through NormalizeIndexColumnList: the snapshot reads
                         -- columns back unquoted with only non-default sort options, so "status" or status ASC
                         -- never matched and the index was rebuilt on every deploy.
                         AND ("SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") = ei."IndexColumns"
                              -- Keyed on the OLD name, as the predicate is below: the snapshot substitution matches by name.
                              OR "SchemaSmith"."ExpressionMapUnchanged"(ei."TableSchema", ei."TableName", 'INDEX', ei."IndexName", 'keys',
                                   "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns"), ei."IndexColumns"))
                         AND "SchemaSmith"."NormalizeIndexColumnList"(i."IncludeColumns") = COALESCE(ei."IncludeColumns", '')
                         -- #285: a PRIMARY KEY is unique in the catalog whether or not the package
                         -- says so, so a naturally-authored PK (PrimaryKey: true, no Unique) failed
                         -- this join and a RENAME fell through to drop+recreate. Same disjunction the
                         -- modified-index detection already uses.
                         AND (COALESCE(i."Unique", FALSE) OR COALESCE(i."PrimaryKey", FALSE)
                              OR COALESCE(i."UniqueConstraint", FALSE)) = ei."Unique"
                         AND COALESCE(i."UniqueConstraint", FALSE) = ei."UniqueConstraint"
                         AND COALESCE(i."PrimaryKey", FALSE) = ei."PrimaryKey"
                         -- #242: a rename pairs the declared index with a live one under its OLD name, so the
                         -- snapshot substitution above (which matches by name) cannot reach it. Ask the mapping,
                         -- keyed on the old name, whether the declared predicate produced the live one.
                         AND (COALESCE(i."FilterExpression", '') = COALESCE(ei."FilterExpression", '')
                              OR "SchemaSmith"."ExpressionMapUnchanged"(ei."TableSchema", ei."TableName", 'INDEX',
                                   ei."IndexName", 'filter', i."FilterExpression", COALESCE(ei."FilterExpression", '')))
                         AND COALESCE(i."AccessMethod", 'btree') = COALESCE(ei."AccessMethod", 'btree')
                         AND COALESCE(i."NullsNotDistinct", false) = COALESCE(ei."NullsNotDistinct", false)
                         AND COALESCE(i."WithoutOverlaps", false) = COALESCE(ei."WithoutOverlaps", false)
                         AND COALESCE(i."Deferrable", false) = COALESCE(ei."Deferrable", false)
                         AND COALESCE(i."InitiallyDeferred", false) = COALESCE(ei."InitiallyDeferred", false)
                         AND COALESCE(i."StorageParameters", '') = COALESCE(ei."StorageParameters", '')
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_indexes i
                          WHERE i."TableSchema" = ei."TableSchema"
                            AND i."TableName" = ei."TableName"
                            AND i."Name" = ei."IndexName")
        -- The declared index exists already, so the one like it is a removed index, not its old name.
        AND NOT EXISTS (SELECT 1
                          FROM temp_existing_indexes live
                          WHERE live."TableSchema" = ei."TableSchema"
                            AND live."TableName" = ei."TableName"
                            AND live."IndexName" = i."Name");
    -- Indexes alike in all but name pair every old name with every new one. The first old name takes the first new one,
    -- and so on; what is left over is dropped or created. The last two leave one pair for a name whatever matched it.
    DELETE FROM temp_index_renames rn
      USING (SELECT r.ctid AS id,
                    ROW_NUMBER() OVER (PARTITION BY r."TableSchema", r."TableName", r."NewName" ORDER BY r."OldName") AS nth_old,
                    ROW_NUMBER() OVER (PARTITION BY r."TableSchema", r."TableName", r."OldName" ORDER BY r."NewName") AS nth_new
               FROM temp_index_renames r) p
     WHERE rn.ctid = p.id AND p.nth_old <> p.nth_new;
    DELETE FROM temp_index_renames rn
      USING temp_index_renames o
     WHERE o."TableSchema" = rn."TableSchema" AND o."TableName" = rn."TableName" AND o."NewName" = rn."NewName" AND o."OldName" < rn."OldName";
    DELETE FROM temp_index_renames rn
      USING temp_index_renames o
     WHERE o."TableSchema" = rn."TableSchema" AND o."TableName" = rn."TableName" AND o."OldName" = rn."OldName" AND o."NewName" < rn."NewName";
    SELECT STRING_AGG('RAISE NOTICE ''  Renaming % %.%.% to %'', ''' || REPLACE((CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'Constraint' ELSE 'Index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."OldName")::TEXT, '''', '''''') || ''', ''' || REPLACE((rn."NewName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      CASE WHEN NOT (rn."PrimaryKey" OR rn."UniqueConstraint")
                           THEN 'ALTER INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';'
                           ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."TableName") || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(rn."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';' END, CHR(10))
      INTO sql_script
      FROM temp_index_renames rn;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    -- Recorded as the table quench records it: under the new name, the old in Detail.
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
      SELECT pg_backend_pid(), CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'constraint' ELSE 'index' END,
             rn."TableSchema" || '.' || rn."TableName" || '.' || rn."NewName", CASE WHEN p_WhatIf THEN 'wouldRename' ELSE 'renamed' END,
             rn."TableSchema" || '.' || rn."TableName" || '.' || rn."OldName"
        FROM temp_index_renames rn;
    -- #781: a preview only prints the renames, so the later passes would find the index under its old name and plan an
    -- add. Under WhatIf the declaration takes the name the index has, as it has the declared one after a deploy.
    IF p_WhatIf THEN
      UPDATE temp_indexes i SET "Name" = rn."OldName"
        FROM temp_index_renames rn
       WHERE rn."TableSchema" = i."TableSchema" AND rn."TableName" = i."TableName" AND rn."NewName" = i."Name";
    END IF;

    RAISE NOTICE 'Identify Unknown, Removed, and Modified Indexes to Drop';
    DROP TABLE IF EXISTS temp_indexes_to_drop;
    CREATE TEMPORARY TABLE temp_indexes_to_drop AS
      SELECT ei."TableSchema",
             ei."TableName",
             ei."IndexName",
             ei."PrimaryKey" OR ei."UniqueConstraint" AS "IsConstraint",
             FALSE AS "Online"
        FROM temp_existing_indexes ei
        WHERE NOT EXISTS (SELECT 1 FROM temp_index_renames rn
                          WHERE rn."TableSchema" = ei."TableSchema" AND rn."TableName" = ei."TableName"
                            AND rn."OldName" = ei."IndexName")
          AND ((p_DropUnknownIndexes 
           AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" tp WHERE tp."ProductName" = p_ProductName AND tp."IndexName" = ei."IndexName" AND tp."Schema" = ei."TableSchema" AND tp."TableName" = ei."TableName") -- An index this product owns is DropIndexesRemovedFromProduct's, under the table's own setting
           AND NOT EXISTS (SELECT 1 -- Unknown Index
                             FROM temp_indexes i
                             WHERE i."TableSchema" = ei."TableSchema"
                               AND i."TableName" = ei."TableName"
                               AND i."Name" = ei."IndexName"))
           OR EXISTS (SELECT 1 -- Modified Index
                        FROM temp_indexes i
                        WHERE i."TableSchema" = ei."TableSchema"
                          AND i."TableName" = ei."TableName"
                          AND i."Name" = ei."IndexName"
                          AND ("SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") != ei."IndexColumns"
                            OR "SchemaSmith"."NormalizeIndexColumnList"(i."IncludeColumns") != COALESCE(ei."IncludeColumns", '')
                            OR (COALESCE(i."Unique", FALSE) OR COALESCE(i."PrimaryKey", FALSE) OR COALESCE(i."UniqueConstraint", FALSE)) != ei."Unique"
                            OR COALESCE(i."UniqueConstraint", FALSE) != ei."UniqueConstraint"
                            OR COALESCE(i."PrimaryKey", FALSE) != ei."PrimaryKey"
                            OR COALESCE(i."FilterExpression", '') != COALESCE(ei."FilterExpression", '')
                            OR COALESCE(i."AccessMethod", 'btree') != COALESCE(ei."AccessMethod", 'btree')
                            OR COALESCE(i."NullsNotDistinct", false) != COALESCE(ei."NullsNotDistinct", false)
                            OR COALESCE(i."WithoutOverlaps", false) != COALESCE(ei."WithoutOverlaps", false)
                            OR COALESCE(i."Deferrable", false) != COALESCE(ei."Deferrable", false)
                            OR COALESCE(i."InitiallyDeferred", false) != COALESCE(ei."InitiallyDeferred", false)
                            -- A storage-parameter change (hnsw m, ivfflat lists, brin pages_per_range, ...)
                            -- rebuilds: several cannot be ALTERed in place, so the whole index drops and is
                            -- recreated by the missing-index pass, which always works.
                            OR COALESCE(i."StorageParameters", '') != COALESCE(ei."StorageParameters", '')
                            -- An invalid index (a failed CONCURRENTLY build) is present by name and used by nothing:
                            -- not the declared index, so it is dropped and the declared one created.
                            OR NOT ei."Valid"))
           OR (p_DropIndexesRemovedFromProduct -- Index Removed from Product Definition (gated)
               AND COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE)
               AND EXISTS (SELECT 1
                        FROM "SchemaSmith"."ProductOwnership" tp
                        WHERE tp."ProductName" = p_ProductName
                          AND tp."IndexName" = ei."IndexName"
                          AND tp."Schema" = ei."TableSchema"
                          AND tp."TableName" = ei."TableName"
                          AND NOT EXISTS (SELECT 1
                                            FROM temp_indexes i
                                            WHERE i."TableSchema" = ei."TableSchema"
                                              AND i."TableName" = ei."TableName"
                                              AND i."Name" = ei."IndexName"))));

    -- A partition's index attached to its parent's index belongs to that one ("cannot drop index ... because index ...
    -- requires it"), so it is never a drop candidate here, whatever the package says about the partition. One the package
    -- declares differently cannot be changed on the partition alone, so it is refused by name rather than left as it was.
    SELECT STRING_AGG(d."TableSchema" || '.' || d."IndexName" || ' (attached to ' || pn.nspname || '.' || pc.relname || ')', ', '
                      ORDER BY d."TableSchema", d."IndexName")
      INTO attached_changed
      FROM temp_indexes_to_drop d
      JOIN pg_catalog.pg_namespace n ON n.nspname = d."TableSchema"
      JOIN pg_catalog.pg_class ic ON ic.relnamespace = n.oid AND ic.relname = d."IndexName" AND ic.relkind = 'i'
      JOIN pg_catalog.pg_inherits ih ON ih.inhrelid = ic.oid
      JOIN pg_catalog.pg_class pc ON pc.oid = ih.inhparent
      JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
     WHERE EXISTS (SELECT 1 FROM temp_indexes i
                    WHERE i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND i."Name" = d."IndexName");
    IF attached_changed IS NOT NULL THEN
      RAISE EXCEPTION 'A partition''s index that belongs to its parent''s index is declared differently: %. It can change only through the parent''s index: change the parent''s declaration, or declare the partition''s as it is.',
        attached_changed;
    END IF;

    DELETE FROM temp_indexes_to_drop d
      WHERE EXISTS (SELECT 1 FROM pg_catalog.pg_inherits ih
                      JOIN pg_catalog.pg_class ic ON ic.oid = ih.inhrelid
                      JOIN pg_catalog.pg_namespace n ON n.oid = ic.relnamespace
                     WHERE n.nspname = d."TableSchema" AND ic.relname = d."IndexName" AND ic.relkind = 'i');

    -- No-drop protection tier (#270): under protected mode the caller forces p_DropUnknownIndexes and
    -- p_DropIndexesRemovedFromProduct to FALSE, so the by-absence branches of temp_indexes_to_drop above
    -- stay empty and the drop pass below skips them. Record the indexes that WOULD be dropped by absence
    -- -- unknown/out-of-band, and product-owned indexes removed from the definition with the per-table
    -- cascade tightening still honored -- as 'dropSuppressed'. Same by-absence predicates as those branches
    -- minus the env gates; the modified branch is not by-absence and is never suppressed, so it is
    -- excluded. ObjectName/ObjectType mirror the drop pass's 'dropped' index audit form.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture indexes suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(),
               CASE WHEN ei."PrimaryKey" OR ei."UniqueConstraint" THEN 'constraint' ELSE 'index' END,
               ei."TableSchema" || '.' || ei."TableName" || '.' || ei."IndexName",
               'dropSuppressed'
          FROM temp_existing_indexes ei
          WHERE NOT EXISTS (SELECT 1 FROM temp_index_renames rn
                          WHERE rn."TableSchema" = ei."TableSchema" AND rn."TableName" = ei."TableName"
                            AND rn."OldName" = ei."IndexName")
            AND ((NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" tp WHERE tp."ProductName" = p_ProductName AND tp."IndexName" = ei."IndexName" AND tp."Schema" = ei."TableSchema" AND tp."TableName" = ei."TableName") -- An index this product owns is DropIndexesRemovedFromProduct's, under the table's own setting
                  AND NOT EXISTS (SELECT 1 -- Unknown Index (minus the p_DropUnknownIndexes gate)
                              FROM temp_indexes i
                              WHERE i."TableSchema" = ei."TableSchema"
                                AND i."TableName" = ei."TableName"
                                AND i."Name" = ei."IndexName"))
             OR (COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE) -- Index Removed from Product (minus the p_DropIndexesRemovedFromProduct gate; per-table opt-out kept)
                 AND EXISTS (SELECT 1
                               FROM "SchemaSmith"."ProductOwnership" tp
                               WHERE tp."ProductName" = p_ProductName
                                 AND tp."IndexName" = ei."IndexName"
                                 AND tp."Schema" = ei."TableSchema"
                                 AND tp."TableName" = ei."TableName")
                 AND NOT EXISTS (SELECT 1
                                   FROM temp_indexes i
                                   WHERE i."TableSchema" = ei."TableSchema"
                                     AND i."TableName" = ei."TableName"
                                     AND i."Name" = ei."IndexName")));
    END IF;

    -- An index-only deploy never touches a foreign key. Dropping a constraint CASCADE took every key referencing it for
    -- good -- nothing here re-creates keys -- and a plain unique index a key references cannot be dropped at all, so the
    -- index is kept as it is.
    DROP TABLE IF EXISTS temp_indexes_kept_for_fks;
    CREATE TEMPORARY TABLE temp_indexes_kept_for_fks AS
      SELECT DISTINCT ti."TableSchema", ti."TableName", ti."IndexName",
             fkn.nspname || '.' || fkr.relname || '.' || fkc.conname AS "KeyName"
        FROM temp_indexes_to_drop ti
        JOIN pg_namespace icn ON icn.nspname = ti."TableSchema"
        JOIN pg_class ic ON ic.relnamespace = icn.oid AND ic.relname = ti."IndexName" AND ic.relkind IN ('i', 'I')
        JOIN pg_constraint fkc ON fkc.contype = 'f' AND fkc.conindid = ic.oid
        JOIN pg_class fkr ON fkr.oid = fkc.conrelid
        JOIN pg_namespace fkn ON fkn.oid = fkr.relnamespace
        WHERE TRUE;
    SELECT STRING_AGG('RAISE WARNING ''  WARNING: Kept ' || REPLACE(k."TableSchema" || '.' || k."TableName" || '.' || k."IndexName", '''', '''''') ||
                      ' as it is: foreign key ' || REPLACE(k."KeyName", '''', '''''') || ' references it'';', CHR(10))
      INTO sql_script
      FROM temp_indexes_kept_for_fks k;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    DELETE FROM temp_indexes_to_drop ti
      USING temp_indexes_kept_for_fks k
      WHERE k."TableSchema" = ti."TableSchema" AND k."TableName" = ti."TableName" AND k."IndexName" = ti."IndexName";
    DROP TABLE IF EXISTS temp_indexes_kept_for_fks;

    -- Name the invalid ones: the drop below reads like any other, and the reason is the engine's, not the package's.
    SELECT STRING_AGG('RAISE WARNING ''  WARNING: ' || REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName", '''', '''''') ||
                      ' is marked invalid by the engine (a CREATE INDEX CONCURRENTLY that did not finish); it is dropped and the declared index created'';', CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      JOIN temp_existing_indexes ei ON ei."TableSchema" = ti."TableSchema" AND ei."TableName" = ti."TableName" AND ei."IndexName" = ti."IndexName"
      WHERE NOT ei."Valid";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);

    -- OnlineApply: a changed index or key declared unique is not dropped here. The declared one is built CONCURRENTLY under
    -- a scratch name after this procedure and swapped in for the old one in one statement batch, as the full quench does,
    -- so a build the rows refuse leaves the old one. The replica identity and clustering it carried are set on the new one.
    DROP TABLE IF EXISTS temp_swap_indexes;
    CREATE TEMPORARY TABLE temp_swap_indexes AS
      SELECT d."TableSchema", d."TableName", d."IndexName", d."IsConstraint",
             'ss_swap_' || LEFT(md5(d."TableSchema" || '.' || d."TableName" || '.' || d."IndexName"), 16) AS "Scratch",
             CASE WHEN (tt."ReplicaIdentity" = 'INDEX' AND tt."ReplicaIdentityIndex" = d."IndexName")
                       OR (COALESCE(tt."ReplicaIdentity", '') = '' AND li.indisreplident)
                  THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."TableName") ||
                       ' REPLICA IDENTITY USING INDEX ' || "SchemaSmith"."QuoteName"(d."IndexName") || ';' || CHR(10)
                  ELSE '' END ||
             CASE WHEN i."Clustered"
                  THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."TableName") ||
                       ' CLUSTER ON ' || "SchemaSmith"."QuoteName"(d."IndexName") || ';' || CHR(10)
                  ELSE '' END AS "After"
        FROM temp_indexes_to_drop d
        JOIN temp_existing_indexes ei ON ei."TableSchema" = d."TableSchema" AND ei."TableName" = d."TableName" AND ei."IndexName" = d."IndexName" AND ei."Valid"
        JOIN temp_indexes i ON i."TableSchema" = d."TableSchema" AND i."TableName" = d."TableName" AND i."Name" = d."IndexName"
        JOIN pg_index li ON li.indexrelid = to_regclass("SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."IndexName"))
        LEFT JOIN temp_tables tt ON tt."Schema" = d."TableSchema" AND tt."Name" = d."TableName"
       WHERE (i."Unique" OR i."UniqueConstraint" OR i."PrimaryKey")
         AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, d."TableSchema", d."TableName",
               CASE WHEN i."WithoutOverlaps" THEN 'withoutOverlaps' WHEN i."UniqueConstraint" OR i."PrimaryKey" THEN 'constraint' ELSE 'index' END) IS NOT DISTINCT FROM 'online';
    DELETE FROM temp_indexes_to_drop d
     USING temp_swap_indexes sw
     WHERE sw."TableSchema" = d."TableSchema" AND sw."TableName" = d."TableName" AND sw."IndexName" = d."IndexName";
    -- A scratch index a stopped run left is dropped first.
    IF NOT p_WhatIf THEN
      SELECT STRING_AGG('CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Clearing a scratch index ' || sw."TableSchema" || '.' || sw."Scratch") || ', ' ||
                        quote_literal('DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(sw."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."Scratch") || ';') || ', NULL, NULL);', CHR(10))
        INTO sql_script
        FROM temp_swap_indexes sw;
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, FALSE);
    END IF;

    RAISE NOTICE 'Drop Unknown, Removed, and Modified Indexes';
    -- OnlineApply: an index the package no longer declares is dropped CONCURRENTLY after this procedure. A changed one
    -- is dropped here, because the add pass below builds it again only once it is gone -- and so is one whose name the
    -- package now gives an index on another table: names are per schema, so that build would find the name taken.
    UPDATE temp_indexes_to_drop ti
       SET "Online" = TRUE
     WHERE NOT ti."IsConstraint"
       AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                        WHERE i."TableSchema" = ti."TableSchema" AND i."Name" = ti."IndexName")
       AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName", 'index') = 'online';
    SELECT STRING_AGG(CASE WHEN ti."Online"
                           THEN 'RAISE NOTICE ''  Dropping Index %.%.% (online, after this pass)'', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."IndexName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                CASE WHEN p_WhatIf THEN d."Statement" || CHR(10) || d."Audit"
                                     ELSE 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' concurrently') || ', ' ||
                                          quote_literal(d."Statement") || ', NULL, ' || quote_literal(d."Audit") || ');' END
                           ELSE 'RAISE NOTICE ''  Dropping % %.%.%'', ''' || REPLACE((CASE WHEN "IsConstraint" THEN 'Constraint' ELSE 'Index' END)::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."IndexName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                                CASE WHEN "IsConstraint"
                                     THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."IndexName") || ' CASCADE;'
                                     ELSE 'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' END || CHR(10) ||
                                'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE((CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END)::TEXT, '''', '''''') || ''', ''' ||
                                REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName")::TEXT, '''', '''''') || ''', ''dropped'');'
                      END, CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      CROSS JOIN LATERAL (SELECT 'DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' AS "Statement",
                                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''index'', ''' ||
                                 REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName")::TEXT, '''', '''''') || ''', ''dropped'', ''online'');' AS "Audit") d;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    -- Every drop has run, so a declared index or key missing now is one this deploy builds.
    CALL "SchemaSmith"."RefuseUnmetOnlineRequire"(p_OnlineApply, p_WhatIf, TRUE);

    RAISE NOTICE 'Fixup Any Modified Index Fill Factors';
    SELECT STRING_AGG('RAISE NOTICE ''  Modify Fillfactor for %.%'', ''' || REPLACE((ti."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((ti."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' SET (fillfactor = ' || ti."FillFactor" || ');' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE(CASE WHEN ei."PrimaryKey" OR ei."UniqueConstraint" THEN 'constraint' ELSE 'index' END, '''', '''''') || ''', ''' || REPLACE((ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
      INTO sql_script
      FROM temp_indexes ti
      JOIN temp_existing_indexes ei ON ei."TableSchema" = ti."TableSchema"
                                   AND ei."TableName" = ti."TableName"
                                   AND ei."IndexName" = ti."Name"
      JOIN pg_index idx ON idx.indrelid = ("SchemaSmith"."QuoteName"(ti."TableSchema") ||  '.' || "SchemaSmith"."QuoteName"(ti."TableName"))::regclass
      JOIN pg_class i ON i.oid = idx.indexrelid
                     AND i.relname = ti."Name"
      WHERE ti."UpdateFillFactor"
        AND ei."FillFactor" != ti."FillFactor"
        -- Positive gate on AMs verified to accept fillfactor (see the CREATE-path comment below) -
        -- an extension AM that rejects the option never reaches an ALTER INDEX SET here either.
        AND COALESCE(ti."AccessMethod", 'btree') IN ('btree', 'gist', 'hash', 'spgist')
        -- A preview leaves a modified index in place; the deploy has dropped it by now and the add pass builds it new.
        AND NOT (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                       WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                         AND a."ObjectType" IN ('index', 'constraint')
                                         AND a."ObjectName" = ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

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
    LEFT JOIN temp_swap_indexes sw ON sw."TableSchema" = ti."TableSchema" AND sw."TableName" = ti."TableName" AND sw."IndexName" = ti."Name"
    CROSS JOIN LATERAL (SELECT CASE WHEN ti."WithoutOverlaps" THEN 'withoutOverlaps' WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END AS "Kind") k
    CROSS JOIN LATERAL (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName", k."Kind") AS "Form") f
    CROSS JOIN LATERAL (SELECT CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey"
                           THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(ti."Name") || ' ' ||
                                CASE WHEN ti."PrimaryKey" 
                                     THEN 'PRIMARY KEY ' 
                                     ELSE 'UNIQUE ' || CASE WHEN ti."NullsNotDistinct" THEN 'NULLS NOT DISTINCT ' ELSE '' END
                                     END ||
                                '(' || "SchemaSmith"."QuoteIndexColumnList"(ti."IndexColumns") || CASE WHEN ti."WithoutOverlaps" THEN ' WITHOUT OVERLAPS' ELSE '' END || ')' ||
                                -- INCLUDE and the storage parameters, as MissingIndexesAndConstraintsQuench (PG-031).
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
                                -- CREATE INDEX grammar order: (cols) INCLUDE [NULLS NOT DISTINCT] [WITH] [WHERE].
                                CASE WHEN ti."Unique" AND ti."NullsNotDistinct" THEN ' NULLS NOT DISTINCT' ELSE '' END ||
                                -- One WITH clause: fillfactor only when declared (and only for the access methods that
                                -- take it) plus StorageParameters, any access method (IndexWithClause).
                                "SchemaSmith"."IndexWithClause"(ti."FillFactorDeclared", ti."FillFactor", ti."AccessMethod", ti."StorageParameters") ||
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
    -- An online replace: the build under the scratch name, and a follow-up that drops the old one and puts the new one under
    -- the declared name (the constraint attached USING INDEX, which renames it), then what the old one carried.
    CROSS JOIN LATERAL (SELECT CASE WHEN sw."IndexName" IS NULL THEN o."Statement"
                                    ELSE 'CREATE UNIQUE INDEX CONCURRENTLY ' || "SchemaSmith"."QuoteName"(sw."Scratch") ||
                                         SUBSTRING(o."Statement" FROM LENGTH('CREATE UNIQUE INDEX CONCURRENTLY ' || "SchemaSmith"."QuoteName"(ti."Name")) + 1) END AS "Statement",
                               "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(COALESCE(sw."Scratch", ti."Name")) AS "Cleanup",
                               CASE WHEN sw."IndexName" IS NULL THEN o."FollowUp"
                                    ELSE CASE WHEN sw."IsConstraint"
                                              THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(ti."Name") || ';'
                                              ELSE 'DROP INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ';' END || CHR(10) ||
                                         'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ' ||
                                         CASE WHEN sw."IsConstraint" THEN '''constraint''' ELSE '''index''' END || ', ' ||
                                         quote_literal(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name") || ', ''dropped'', ''online'');' || CHR(10) ||
                                         CASE WHEN k."Kind" = 'index'
                                              THEN 'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(sw."Scratch") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(ti."Name") || ';' || CHR(10) || o."FollowUp"
                                              ELSE REPLACE(o."FollowUp", ' USING INDEX ' || "SchemaSmith"."QuoteName"(ti."Name"), ' USING INDEX ' || "SchemaSmith"."QuoteName"(sw."Scratch")) END ||
                                         COALESCE(CHR(10) || NULLIF(sw."After", ''), '') END AS "FollowUp") sv
      WHERE sw."IndexName" IS NOT NULL
         OR NOT EXISTS (SELECT *
                          FROM pg_index idx
                          JOIN pg_class tc ON tc.oid = idx.indrelid
                                          AND tc.relkind IN ('r', 'p')
                                          AND tc.relname = ti."TableName"
                                          AND tc.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
                          JOIN pg_class i ON i.oid = idx.indexrelid
                          WHERE i.relname = ti."Name")
         -- Under WhatIf a modified index was not really dropped above, but the real run re-creates it.
         OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                   WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                     AND a."ObjectType" IN ('index', 'constraint')
                                     AND a."ObjectName" = ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;


    RAISE NOTICE 'Fixup Table Cluster';
    SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for %.%'', ''' || REPLACE((t."Schema")::TEXT, '''', '''''') || ''', ''' || REPLACE((t."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      "SchemaSmith"."AfterOnlineBuild"(t."Schema", new_clust."NewCluster", 'Clustering ' || t."Schema" || '.' || t."Name" || ' on ' || new_clust."NewCluster",
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                        CASE WHEN new_clust."NewCluster" IS NOT NULL
                             THEN 'CLUSTER ON ' || "SchemaSmith"."QuoteName"("NewCluster")
                             ELSE 'SET WITHOUT CLUSTER' END || ';') || CHR(10) ||
                      -- Recorded as the table quench records it: a change to the table.
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || REPLACE((t."Schema" || '.' || t."Name")::TEXT, '''', '''''') || ''', ''modified'');', CHR(10))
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
      WHERE COALESCE("NewCluster", '') != COALESCE("OldCluster", '')
        -- The snapshot predates the renames: a clustered index renamed above is still the one the table clusters on.
        AND NOT EXISTS (SELECT 1 FROM temp_index_renames rn
                         WHERE rn."TableSchema" = t."Schema" AND rn."TableName" = t."Name"
                           AND rn."OldName" = old_clust."OldCluster" AND rn."NewName" = new_clust."NewCluster");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    -- A statistics object whose definition changed was never detected in index-only mode -- only a missing one was
    -- created -- so an edited statistic silently kept its old definition. Same-named and changed is dropped here
    -- and re-created by the add-missing pass below, exactly as the full quench does. By-absence removal stays with
    -- the full quench, as it does for statistics on SQL Server's index-only path.
    RAISE NOTICE 'Collect Existing Statistics Definitions';
    DROP TABLE IF EXISTS temp_existing_statistics;
    CREATE TEMPORARY TABLE temp_existing_statistics AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             se.stxname AS "StatisticsName",
             (SELECT sn.nspname FROM pg_namespace sn WHERE sn.oid = se.stxnamespace) AS "StatisticsSchema",
             -- Both definitions in the normalised forms of SchemaSmith.StatisticsDefinitionForms; the declared side
             -- is put through the same functions wherever it is compared.
             "SchemaSmith"."NormalizeStatisticsKind"((SELECT STRING_AGG(CASE k WHEN 'd' THEN 'NDISTINCT' WHEN 'f' THEN 'DEPENDENCIES' WHEN 'm' THEN 'MCV' ELSE NULL END, ',' ORDER BY ord)
                                                       FROM UNNEST(se.stxkind) WITH ORDINALITY AS u(k, ord))) AS "Kind",
             "SchemaSmith"."StatisticsLiveColumns"(se.oid) AS "StatisticsColumns"
      FROM temp_tables t
      JOIN  pg_statistic_ext se ON se.stxrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name"));

    -- #242, the same move as index predicates: where the mapping vouches that the declared column list produced
    -- the live one (an expression PostgreSQL rewrote), the snapshot adopts the declared list's normalised form,
    -- so every comparison below compares equal.
    UPDATE temp_existing_statistics es
       SET "StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns")
      FROM temp_statistics ts
     WHERE ts."TableSchema" = es."TableSchema"
       AND ts."TableName" = es."TableName"
       AND ts."Name" = es."StatisticsName"
       AND ts."StatisticsColumns" LIKE '%(%'
       AND "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns") != es."StatisticsColumns"
       AND "SchemaSmith"."ExpressionMapUnchanged"(ts."TableSchema", ts."TableName", 'STATISTIC', ts."Name", 'columns',
             ts."StatisticsColumns", es."StatisticsColumns");

    RAISE NOTICE 'Drop Modified Statistics';
    SELECT STRING_AGG('RAISE NOTICE ''  Statistics %.% modified'', ''' || REPLACE((es."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((es."StatisticsName")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                      'DROP STATISTICS IF EXISTS ' || "SchemaSmith"."QuoteName"(es."StatisticsSchema") || '.' || "SchemaSmith"."QuoteName"(es."StatisticsName") || ' CASCADE;' || CHR(10) ||
                      -- Named as the create pass names it, so a changed statistic previews as a drop and a create of one object.
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''statistic'', ''' || REPLACE((es."TableSchema" || '.' || es."TableName" || '.' || es."StatisticsName")::TEXT, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_statistics es
      JOIN temp_statistics ts ON ts."TableSchema" = es."TableSchema"
                             AND ts."TableName" = es."TableName"
                             AND ts."Name" = es."StatisticsName"
     WHERE es."Kind" != "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
        OR es."StatisticsColumns" != "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Unsupported-feature policy: expression statistics require PostgreSQL 14 (see MissingIndexesAndConstraintsQuench).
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
           -- Under WhatIf a modified statistic was not really dropped, but the real run re-creates it.
           OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                     WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'statistic'
                                       AND a."ObjectName" = ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name")))
      AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  CALL "SchemaSmith"."StatisticsTargetQuench"(p_WhatIf);

  -- Index descriptions, once every index exists.
  CALL "SchemaSmith"."DescriptionQuench"(p_WhatIf, true);

  -- #242: record what the index-only pass applied.
  CALL "SchemaSmith"."ExpressionMapRecord"(p_WhatIf);

END $$;