-- What SchemaSmith 2.8.0's kindle leaves in a database: its tables (no rows but the kindle stamp) and routines,
-- captured from the released 2.8.0 SchemaQuench. Recreates an earlier release's helpers for the tests that run this
-- version over them.
--
-- PostgreSQL database dump
--


SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET transaction_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

--
-- Name: SchemaSmith; Type: SCHEMA; Schema: -; Owner: -
--

CREATE SCHEMA "SchemaSmith";


--
-- Name: AfterOnlineBuild(text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."AfterOnlineBuild"(p_schema text, p_index text, p_description text, p_statement text) RETURNS text
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  IF p_Index IS NULL OR NOT "SchemaSmith"."OnlineBuildQueued"(p_Schema, p_Index) THEN
    RETURN p_Statement;
  END IF;
  RETURN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal(p_Description) || ', ' || quote_literal(p_Statement) || ', NULL, NULL);';
END $$;


--
-- Name: BareColumnList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."BareColumnList"(p_list text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT STRING_AGG("SchemaSmith"."BareName"(item), ',' ORDER BY ord)
    FROM UNNEST(STRING_TO_ARRAY(p_List, ',')) WITH ORDINALITY AS u(item, ord)
$$;


--
-- Name: BareName(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."BareName"(p_name text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE WHEN LENGTH(TRIM(p_Name)) >= 2 AND LEFT(TRIM(p_Name), 1) = '"' AND RIGHT(TRIM(p_Name), 1) = '"'
              THEN REPLACE(SUBSTR(TRIM(p_Name), 2, LENGTH(TRIM(p_Name)) - 2), '""', '"')
              ELSE TRIM(p_Name) END
$$;


--
-- Name: BootstrapTableQuench(text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."BootstrapTableQuench"(IN p_tabledefinitions text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
    v_def JSONB := p_TableDefinitions::jsonb;
    v_pg15 BOOLEAN := (current_setting('server_version_num')::int / 10000) >= 15;
    v_schema TEXT;
    v_name TEXT;
    v_column_list TEXT := '';
    v_pk_clause TEXT := '';
    v_sql TEXT;
    v_col JSONB;
    v_idx JSONB;
    v_col_name TEXT;
    v_col_type TEXT;
    v_col_nullable BOOLEAN;
    v_col_default TEXT;
    v_idx_name TEXT;
    v_idx_cols TEXT;
    v_old_name TEXT;
    v_col_old_name TEXT;
    v_oid OID;
    v_actual_unique BOOLEAN;
    v_actual_nnd BOOLEAN;
    v_actual_sig TEXT;
    v_expected_sig TEXT;
    v_expected_nnd BOOLEAN;
    v_conname TEXT;
    v_actual_extra BOOLEAN;
    v_pk_name TEXT;
    v_has_dupes BOOLEAN;
    v_group_cols TEXT;
BEGIN
    v_schema := TRIM(BOTH FROM (v_def->>'Schema'));
    v_name := TRIM(BOTH FROM (v_def->>'Name'));

    IF v_schema IS NULL OR v_schema = '' OR v_name IS NULL OR v_name = '' THEN
        RAISE EXCEPTION 'BootstrapTableQuench: JSON must contain non-blank Schema and Name.';
    END IF;

    -- Step 1: TABLE-level declarative rename (OldName), run BEFORE CREATE TABLE IF NOT EXISTS below --
    -- a freshly-created empty table under the new name would otherwise orphan the old table and every
    -- row of its history. #375's blank/whitespace-OldName trap (SchemaSmith_ParseTableJson.sql) applies
    -- here too: NULLIF(TRIM(...), '') normalizes a blank OldName to "no rename", not a bogus empty name.
    v_old_name := NULLIF(TRIM(v_def->>'OldName'), '');
    IF v_old_name IS NOT NULL THEN
        IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = v_schema AND table_name = v_old_name)
           AND EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = v_schema AND table_name = v_name) THEN
            RAISE EXCEPTION 'BootstrapTableQuench: both "%"."%" (OldName) and "%"."%" already exist; resolve manually before bootstrap can rename.',
                v_schema, v_old_name, v_schema, v_name;
        ELSIF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = v_schema AND table_name = v_old_name)
          AND NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = v_schema AND table_name = v_name) THEN
            EXECUTE 'ALTER TABLE "' || v_schema || '"."' || v_old_name || '" RENAME TO "' || v_name || '"';
        END IF;
    END IF;

    -- Step 2: CREATE TABLE IF NOT EXISTS, built from Columns + optional inline PK.
    -- We always emit CREATE TABLE IF NOT EXISTS — it is a no-op against existing tables.
    FOR v_col IN SELECT * FROM jsonb_array_elements(v_def->'Columns')
    LOOP
        v_col_name := v_col->>'Name';
        v_col_type := v_col->>'DataType';
        v_col_nullable := COALESCE((v_col->>'Nullable')::boolean, false);
        v_col_default := v_col->>'Default';

        IF v_column_list <> '' THEN
            v_column_list := v_column_list || ', ';
        END IF;
        v_column_list := v_column_list || '"' || v_col_name || '" ' || v_col_type ||
                         CASE WHEN v_col_nullable THEN ' NULL' ELSE ' NOT NULL' END ||
                         CASE WHEN COALESCE(TRIM(v_col_default), '') <> '' THEN ' DEFAULT ' || v_col_default ELSE '' END;
    END LOOP;

    -- First PrimaryKey index goes inline at CREATE TABLE time as a PRIMARY KEY constraint.
    SELECT idx INTO v_idx
      FROM jsonb_array_elements(v_def->'Indexes') idx
      WHERE COALESCE((idx->>'PrimaryKey')::boolean, false) = true
      LIMIT 1;

    IF v_idx IS NOT NULL THEN
        v_idx_name := v_idx->>'Name';
        v_idx_cols := v_idx->>'IndexColumns';
        v_pk_clause := ', CONSTRAINT "' || v_idx_name || '" PRIMARY KEY (' || v_idx_cols || ')';
    END IF;

    v_sql := 'CREATE TABLE IF NOT EXISTS "' || v_schema || '"."' || v_name || '" (' || v_column_list || v_pk_clause || ')';
    EXECUTE v_sql;

    -- Step 3: COLUMN-level declarative rename (OldName), run BEFORE Step 4's add-missing-columns so
    -- a renamed column's data is not left behind under an empty freshly-added new column. Works
    -- across the whole PostgreSQL support range -- no version gate needed (unlike MySQL/MariaDB).
    FOR v_col IN SELECT * FROM jsonb_array_elements(v_def->'Columns')
    LOOP
        v_col_name := v_col->>'Name';
        v_col_old_name := NULLIF(TRIM(v_col->>'OldName'), '');
        IF v_col_old_name IS NOT NULL THEN
            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = v_schema AND table_name = v_name AND column_name = v_col_old_name)
               AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = v_schema AND table_name = v_name AND column_name = v_col_name) THEN
                RAISE EXCEPTION 'BootstrapTableQuench: both "%"."%"."%" (OldName) and "%" already exist; resolve manually before bootstrap can rename.',
                    v_schema, v_name, v_col_old_name, v_col_name;
            ELSIF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = v_schema AND table_name = v_name AND column_name = v_col_old_name)
              AND NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = v_schema AND table_name = v_name AND column_name = v_col_name) THEN
                EXECUTE 'ALTER TABLE "' || v_schema || '"."' || v_name || '" RENAME COLUMN "' || v_col_old_name || '" TO "' || v_col_name || '"';
            END IF;
        END IF;
    END LOOP;

    -- Step 4: ADD each genuinely-missing column, folded into one multi-clause ALTER, declared order
    -- preserved. Missing-ness is checked explicitly against information_schema rather than relying on
    -- ADD COLUMN IF NOT EXISTS: on PostgreSQL 12, ADD COLUMN IF NOT EXISTS "<col>" ... GENERATED AS IDENTITY
    -- leaks an orphan owned sequence even when it skips an already-present column, leaving the column
    -- owning two sequences and failing every later INSERT with "more than one owned sequence found". Since
    -- Step 2 already created every column inline, on a fresh table this ADD set is empty (no leak); on an
    -- existing table it adds only the columns that are truly absent.
    SELECT string_agg(
             'ADD COLUMN "' || (col->>'Name') || '" ' || (col->>'DataType') ||
             CASE WHEN COALESCE((col->>'Nullable')::boolean, false) THEN ' NULL' ELSE ' NOT NULL' END ||
             CASE WHEN COALESCE(TRIM(col->>'Default'), '') <> '' THEN ' DEFAULT ' || (col->>'Default') ELSE '' END,
             ', ' ORDER BY ord)
      INTO v_sql
      FROM jsonb_array_elements(v_def->'Columns') WITH ORDINALITY AS t(col, ord)
      WHERE NOT EXISTS (SELECT 1 FROM information_schema.columns c
                          WHERE c.table_schema = v_schema AND c.table_name = v_name
                            AND c.column_name = (col->>'Name'));
    IF v_sql IS NOT NULL THEN
        EXECUTE 'ALTER TABLE "' || v_schema || '"."' || v_name || '" ' || v_sql;
    END IF;

    -- Step 4.4: a declared PRIMARY KEY whose deployed shape differs is swapped IN PLACE -- dropped and re-added
    -- in one ALTER TABLE, which PostgreSQL applies atomically and which never touches the table's rows. Leaving
    -- the PK alone was a real gap: a PK is exactly the kind of key whose drift matters, and "rebuild the table"
    -- is not an acceptable answer for SchemaSmith's own tables.
    FOR v_idx IN SELECT value FROM jsonb_array_elements(v_def->'Indexes')
                  WHERE COALESCE((value->>'PrimaryKey')::boolean, false) = true
    LOOP
        v_idx_name := v_idx->>'Name';

        SELECT con.conname,
               (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                  FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                  JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum)
          INTO v_pk_name, v_actual_sig
          FROM pg_constraint con
         WHERE con.conrelid = to_regclass('"' || v_schema || '"."' || v_name || '"')
           AND con.contype = 'p';
        CONTINUE WHEN v_pk_name IS NULL;   -- no PK deployed: Step 2's CREATE TABLE owns that case

        SELECT string_agg(REPLACE(btrim(k.col), '"', ''), ',' ORDER BY k.ord)
          INTO v_expected_sig
          FROM unnest(string_to_array(v_idx->>'IndexColumns', ',')) WITH ORDINALITY AS k(col, ord);

        IF v_pk_name IS DISTINCT FROM v_idx_name OR v_actual_sig IS DISTINCT FROM v_expected_sig THEN
            -- Refuse rather than half-apply when the data cannot satisfy the new key: the ALTER would fail on
            -- its own, but its message names a system-generated index, not the declaration that asked for it.
            -- The DECLARED column list, which carries its own quoting: an unquoted name would be folded to
            -- lower case here and the pre-check would fail with "column does not exist" on a correct table.
            -- The DECLARED column list, which carries its own quoting -- an unquoted name would be folded
            -- to lower case and the pre-check would fail with "column does not exist" on a correct table -- but
            -- with any sort direction removed, which GROUP BY does not accept.
            SELECT string_agg(CASE WHEN lower(right(btrim(x), 5)) = ' desc'
                                        THEN btrim(left(btrim(x), length(btrim(x)) - 5))
                                   WHEN lower(right(btrim(x), 4)) = ' asc'
                                        THEN btrim(left(btrim(x), length(btrim(x)) - 4))
                                   ELSE btrim(x) END, ',')
              INTO v_group_cols
              FROM unnest(string_to_array(v_idx->>'IndexColumns', ',')) AS x;
            EXECUTE 'SELECT EXISTS (SELECT 1 FROM "' || v_schema || '"."' || v_name || '" GROUP BY ' ||
                    v_group_cols || ' HAVING COUNT(*) > 1)' INTO v_has_dupes;
            IF v_has_dupes THEN
                RAISE EXCEPTION 'SchemaSmith bootstrap: cannot rebuild PRIMARY KEY %.% as (%) -- the table holds duplicate rows for that key. The existing key is unchanged; resolve the duplicates and re-run.',
                    v_schema, v_name, v_expected_sig;
            END IF;
            RAISE NOTICE '  Rebuilding PRIMARY KEY %.%: the deployed key does not match its declaration', v_schema, v_name;
            EXECUTE 'ALTER TABLE "' || v_schema || '"."' || v_name || '" DROP CONSTRAINT "' || v_pk_name ||
                    '", ADD CONSTRAINT "' || v_idx_name || '" PRIMARY KEY (' || (v_idx->>'IndexColumns') || ')';
        END IF;
    END LOOP;


    -- Step 4.5: a declared index that EXISTS UNDER THE RIGHT NAME BUT THE WRONG SHAPE is dropped here, so the
    -- create below rebuilds it. Existence-by-name alone was the hole: an index created by an older SchemaSmith
    -- (or by hand) kept whatever shape it had, CREATE INDEX IF NOT EXISTS said "already there", and the
    -- declaration in the JSON quietly did not hold -- which is how ProductOwnership's one-owner invariant could
    -- go missing on a database that had simply never run a since-deleted migration script. Shape is read from
    -- the catalog, not from text, and compared only against what this JSON actually declares: uniqueness, the
    -- NULLS NOT DISTINCT form, and the key signature.
    FOR v_idx IN SELECT value FROM jsonb_array_elements(v_def->'Indexes')
                  WHERE COALESCE((value->>'PrimaryKey')::boolean, false) = false
    LOOP
        v_idx_name := v_idx->>'Name';
        -- Scoped to THIS table: an index name is unique per schema, not per table, so matching on name
        -- alone could compare (and then drop) an index belonging to another table in the same schema.
        SELECT c.oid INTO v_oid
          FROM pg_class c
          JOIN pg_namespace n ON n.oid = c.relnamespace
          JOIN pg_index i ON i.indexrelid = c.oid
         WHERE n.nspname = v_schema AND c.relname = v_idx_name AND c.relkind IN ('i', 'I')
           AND i.indrelid = to_regclass('"' || v_schema || '"."' || v_name || '"');
        CONTINUE WHEN v_oid IS NULL;   -- missing entirely: the create below handles it

        SELECT i.indisunique INTO v_actual_unique FROM pg_index i WHERE i.indexrelid = v_oid;

        -- indnullsnotdistinct is PG15+; naming it statically is a parse error below 15, even unreached.
        IF v_pg15 THEN
            EXECUTE 'SELECT indnullsnotdistinct FROM pg_index WHERE indexrelid = $1' INTO v_actual_nnd USING v_oid;
        ELSE
            v_actual_nnd := false;
        END IF;

        -- One normaliser on both sides: strip spaces, quotes, parentheses and ::text casts, so the engine's
        -- rendering of a key -- COALESCE(("IndexName")::text, ''::text) -- compares equal to the form emitted
        -- below without either side having to guess the other's punctuation.
        -- pg_get_indexdef(oid, colno, true) returns the key EXPRESSION only -- it suppresses the sort
        -- direction -- so DESC is read from indoption's low bit and appended, matching how the declared side
        -- spells it. Without this a declared "col DESC" rebuilt forever, and a deployed DESC where the
        -- declaration says ascending compared equal and was never corrected.
        SELECT string_agg(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                            pg_get_indexdef(v_oid, k.ord::int, true), ' ', ''), '"', ''), '::text', ''), '(', ''), ')', '')
                          || CASE WHEN (SELECT i.indoption[k.ord - 1] & 1 FROM pg_index i WHERE i.indexrelid = v_oid) = 1
                                  THEN ' DESC' ELSE '' END,
                          ',' ORDER BY k.ord)
          INTO v_actual_sig
          FROM generate_series(1, (SELECT i.indnkeyatts FROM pg_index i WHERE i.indexrelid = v_oid)) AS k(ord);

        -- A partial index (or one carrying INCLUDE columns) is a shape no bootstrap declaration can express, so
        -- it cannot be what the declaration asks for.
        SELECT i.indpred IS NOT NULL OR i.indnatts > i.indnkeyatts INTO v_actual_extra
          FROM pg_index i WHERE i.indexrelid = v_oid;

        v_expected_nnd := COALESCE((v_idx->>'NullsNotDistinct')::boolean, false) AND v_pg15;
        -- Declared side, normalised the same way, with an explicit ASC meaning what the catalog shows for it.

        SELECT string_agg(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                   CASE WHEN COALESCE((v_idx->>'NullsNotDistinct')::boolean, false) AND NOT v_pg15
                             AND EXISTS (SELECT 1 FROM jsonb_array_elements(v_def->'Columns') c
                                          WHERE '"' || (c.value->>'Name') || '"' = btrim(k.col)
                                            AND COALESCE((c.value->>'Nullable')::boolean, true))
                        THEN 'COALESCE(' || btrim(k.col) || '::text, '''')'
                        -- An explicit ASC is what the catalog renders as nothing, so it is dropped rather than
                        -- compared. Plain string functions, not a regex, so nothing rests on the regex dialect.
                        WHEN lower(right(btrim(k.col), 4)) = ' asc'
                             THEN btrim(left(btrim(k.col), length(btrim(k.col)) - 4))
                        ELSE btrim(k.col) END,
                   ' ', ''), '"', ''), '::text', ''), '(', ''), ')', ''),
                 ',' ORDER BY k.ord)
          INTO v_expected_sig
          FROM unnest(string_to_array(v_idx->>'IndexColumns', ',')) WITH ORDINALITY AS k(col, ord);

        IF v_actual_unique IS DISTINCT FROM COALESCE((v_idx->>'Unique')::boolean, false)
           OR v_actual_nnd IS DISTINCT FROM v_expected_nnd
           OR COALESCE(v_actual_extra, false)
           OR v_actual_sig IS DISTINCT FROM v_expected_sig THEN
            RAISE NOTICE '  Rebuilding %.%: the deployed index does not match its declaration', v_schema, v_idx_name;
            -- An index that BACKS a constraint cannot be dropped as an index -- PostgreSQL refuses with
            -- "cannot drop index ... because constraint ... requires it". A hand-added UNIQUE constraint is
            -- exactly the by-hand case this step exists for, so drop it as the constraint it is and let the
            -- create below rebuild the declared index. (The SQL Server twin has always done this.)
            SELECT con.conname INTO v_conname
              FROM pg_constraint con
             WHERE con.conindid = v_oid AND con.contype IN ('p', 'u', 'x');
            IF v_conname IS NOT NULL THEN
                EXECUTE 'ALTER TABLE "' || v_schema || '"."' || v_name || '" DROP CONSTRAINT "' || v_conname || '"';
            ELSE
                EXECUTE 'DROP INDEX "' || v_schema || '"."' || v_idx_name || '"';
            END IF;
        END IF;
    END LOOP;


    -- Step 5: CREATE INDEX IF NOT EXISTS for non-PK indexes, folded into one batch
    -- (PG supports IF NOT EXISTS natively and runs a multi-statement EXECUTE string). Order preserved.
    --
    -- NullsNotDistinct (#270): a unique index that treats NULLs as EQUAL, so a key with a nullable column can
    -- hold one row per distinct key INCLUDING the NULL one -- which is what makes "one owner per object, ever"
    -- structural for ProductOwnership, where a table is the NULL IndexName row. Two forms, same meaning:
    --   PG15+  NULLS NOT DISTINCT, the engine's own clause.
    --   PG12-14  a functional index over COALESCE(<nullable col>::text, ''), so a table folds to '' and
    --            collides with itself. Non-nullable key columns are indexed as themselves.
    -- The clause is built at runtime, never as static text: NULLS NOT DISTINCT is a syntax error at parse time
    -- on an older server even inside a branch that server never takes.
    SELECT string_agg(
             'CREATE ' ||
             CASE WHEN COALESCE((idx->>'Unique')::boolean, false) THEN 'UNIQUE ' ELSE '' END ||
             'INDEX IF NOT EXISTS "' || (idx->>'Name') || '" ON "' ||
             v_schema || '"."' || v_name || '" (' ||
             CASE WHEN COALESCE((idx->>'NullsNotDistinct')::boolean, false) AND NOT v_pg15
                  THEN (SELECT string_agg(
                               CASE WHEN EXISTS (SELECT 1
                                                   FROM jsonb_array_elements(v_def->'Columns') c
                                                  WHERE '"' || (c.value->>'Name') || '"' = btrim(k.col)
                                                    AND COALESCE((c.value->>'Nullable')::boolean, true))
                                    THEN 'COALESCE(' || btrim(k.col) || '::text, '''')'
                                    ELSE btrim(k.col) END, ', ' ORDER BY k.ord)
                          FROM unnest(string_to_array(idx->>'IndexColumns', ',')) WITH ORDINALITY AS k(col, ord))
                  ELSE (idx->>'IndexColumns') END || ')' ||
             CASE WHEN COALESCE((idx->>'NullsNotDistinct')::boolean, false) AND v_pg15
                  THEN ' NULLS NOT DISTINCT' ELSE '' END,
             '; ' ORDER BY ord)
      INTO v_sql
      FROM jsonb_array_elements(v_def->'Indexes') WITH ORDINALITY AS t(idx, ord)
      WHERE COALESCE((idx->>'PrimaryKey')::boolean, false) = false;
    IF v_sql IS NOT NULL THEN
        EXECUTE v_sql;
    END IF;
END $_$;


--
-- Name: BuildExistingIndexesSnapshot(); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."BuildExistingIndexesSnapshot"()
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  -- Version-adaptive catalog read: pg_index.indnullsnotdistinct is PostgreSQL 15+. Referencing it
  -- on an older server errors at PLAN time (42703) even inside a never-taken branch, so the whole
  -- snapshot SELECT is built dynamically and the column is swapped for a literal FALSE below 15. This
  -- keys on the REAL server version (server_version_num), NOT the override-aware ServerVersionNum():
  -- whether the physical column EXISTS is a property of the actual binary, so a test that forces a
  -- higher version on a genuinely older server must still read the fallback. The declared-side
  -- NullsNotDistinct is neutralised to false below 15 (override-aware) in the emit procs; the emitted
  -- index therefore physically lacks the clause, so FALSE-vs-FALSE produces no phantom churn.
  v_nnd_expr TEXT := CASE WHEN (current_setting('server_version_num')::int / 10000) >= 15 THEN 'idx.indnullsnotdistinct' ELSE 'FALSE' END;
  -- pg_constraint.conperiod (WITHOUT OVERLAPS) is 18+, read the same way for the same reason.
  v_wo_expr TEXT := CASE WHEN (current_setting('server_version_num')::int / 10000) >= 18 THEN 'COALESCE(con.conperiod, FALSE)' ELSE 'FALSE' END;
BEGIN
  -- Session-scoped snapshot of existing indexes, consumed by ModifiedTableQuench,
  -- IndexOnlyQuench, and MissingIndexesAndConstraintsQuench. Extracted to one proc so the
  -- three sites can never drift and so a checkpoint-resumed run (which skips the step that
  -- normally builds it) can rebuild it on demand (#332). Depends only on temp_tables.
  DROP TABLE IF EXISTS temp_existing_indexes;
  EXECUTE format($snapshot$
  CREATE TEMPORARY TABLE temp_existing_indexes AS
    SELECT t."Schema" AS "TableSchema",
           t."Name" AS "TableName",
           i.relname AS "IndexName",
           -- indoption is a 0-based int2vector while WITH ORDINALITY counts from 1, so this must be
           -- indoption[idx-1]. Read 1-based it returned the NEXT key's flags (and nothing for the last),
           -- so a DESC key never reported DESC here and the index was re-created on every deploy. Every
           -- other site in this codebase already uses the 0-based form -- this was the only one that did not.
           -- SAME RULE EXTRACTION USES (GenerateTableJson's index read), and it has to be: when the
           -- snapshot and extraction disagree, an index round-trips into a package that the compare
           -- then reports as changed on every deploy.
           --
           -- This joined pg_attribute on attnum = element. An EXPRESSION key has indkey element 0,
           -- which matches no attribute, so the key was dropped from the snapshot entirely while the
           -- authored side carried lower(name) -- never equal, so every expression index churned.
           -- PG_GET_INDEXDEF(indexrelid, n, true) renders both shapes uniformly (lower(name) for an
           -- expression, tag for a column) and needs no join at all. Verified against a real
           -- extraction: SchemaTongs writes "lower(name)" and "tag,lower(name)" -- bare, no wrapping
           -- parens -- so that spelling IS the canonical authored form, not a choice made here.
           --
           -- It also carries extraction's NULLS FIRST/LAST handling, which this side lacked: the
           -- snapshot omitted the modifier while extraction emitted it, so a DESC key with non-default
           -- null ordering was a second way to churn. TRIM(BOTH '"') because PG_GET_INDEXDEF quotes
           -- identifiers it considers to need it and the authored side does not.
           -- Now one rendering (IndexKeyForms) carrying each key's operator class, COLLATE and parameters as the
           -- engine writes them, which the declared side is normalised to; the shape described above is preserved.
           "SchemaSmith"."IndexKeyList"(idx.indexrelid) AS "IndexColumns",
           (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
              FROM pg_attribute a
              CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
              WHERE a.attrelid = idx.indrelid
                AND idx > idx.indnkeyatts
                AND a.attnum = element) AS "IncludeColumns",
           idx.indisunique AS "Unique",
           CASE WHEN con.contype = 'u' THEN TRUE ELSE FALSE END AS "UniqueConstraint",
           idx.indisprimary AS "PrimaryKey",
           idx.indisclustered AS "Clustered",
           COALESCE(PG_GET_EXPR(idx.indpred, idx.indrelid), '') AS "FilterExpression",
           (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid AND i.relkind = 'i') AS "AccessMethod",
           -- The option when set, else the engine's default for the access method (NULL where it has none), which
           -- is what the declared side resolves an undeclared FillFactor to.
           COALESCE((regexp_match(array_to_string(i.reloptions, ','), 'fillfactor=(\d+)'))[1]::int2,
                    "SchemaSmith"."IndexFillFactorDefault"((SELECT am.amname FROM pg_am am WHERE i.relam = am.oid))) AS "FillFactor",
           -- A failed CREATE INDEX CONCURRENTLY leaves the index behind marked invalid: present by name, used by nothing.
           idx.indisvalid AS "Valid",
           %s AS "NullsNotDistinct",
           %s AS "WithoutOverlaps",
           -- Storage parameters (the WITH clause), canonicalised to match the declared side: reloptions is
           -- already key=value strings, sorted so order does not matter, with fillfactor removed because
           -- FillFactor above owns it. An index with only fillfactor yields '' here and compares equal to a
           -- package that declares no StorageParameters.
           COALESCE((SELECT STRING_AGG(opt, ',' ORDER BY opt)
                       FROM UNNEST(i.reloptions) AS o(opt)
                      WHERE opt NOT LIKE 'fillfactor=%%'), '') AS "StorageParameters",
           COALESCE(con.condeferrable, FALSE) AS "Deferrable",
           COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred"
      FROM temp_tables t
      JOIN pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") ||  '.' || "SchemaSmith"."QuoteName"(t."Name"))
      JOIN pg_class i ON i.oid = idx.indexrelid
      LEFT JOIN pg_catalog.pg_constraint con ON con.contype IN ('p','u') AND con.conrelid = idx.indrelid AND con.conname = i.relname
  $snapshot$, v_nnd_expr, v_wo_expr);
END $_$;


--
-- Name: CapturePermissions(text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."CapturePermissions"(p_schema text, p_name text, p_kind text) RETURNS text
    LANGUAGE plpgsql
    AS $$
DECLARE
  v_Script TEXT := '';
  v_Qualified TEXT := quote_ident(p_Schema) || '.' || quote_ident(p_Name);
  v_Target TEXT;
  v_Comment TEXT;
  obj RECORD;
  acl RECORD;
BEGIN
  IF p_Kind IN ('TABLE', 'VIEW', 'MATERIALIZED VIEW') THEN
    FOR obj IN
      SELECT c.oid, c.relacl, pg_get_userbyid(c.relowner) AS owner
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
       WHERE n.nspname = p_Schema AND c.relname = p_Name
    LOOP
      IF obj.relacl IS NOT NULL THEN
        v_Script := v_Script || 'REVOKE ALL ON TABLE ' || v_Qualified || ' FROM PUBLIC;' || CHR(10);
        FOR acl IN SELECT * FROM aclexplode(obj.relacl) ORDER BY grantee, privilege_type LOOP
          v_Script := v_Script || 'GRANT ' || acl.privilege_type || ' ON TABLE ' || v_Qualified || ' TO '
                   || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                   || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
        END LOOP;
      END IF;
      FOR acl IN
        SELECT a.attname, (aclexplode(a.attacl)).*
          FROM pg_attribute a
         WHERE a.attrelid = obj.oid AND a.attnum > 0 AND NOT a.attisdropped AND a.attacl IS NOT NULL
         ORDER BY a.attnum, 3, 4
      LOOP
        v_Script := v_Script || 'GRANT ' || acl.privilege_type || ' (' || quote_ident(acl.attname) || ') ON TABLE ' || v_Qualified || ' TO '
                 || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                 || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
      END LOOP;
      IF obj.owner <> current_user THEN
        v_Script := v_Script || 'ALTER ' || p_Kind || ' ' || v_Qualified || ' OWNER TO ' || quote_ident(obj.owner) || ';' || CHR(10);
      END IF;
      v_Comment := obj_description(obj.oid, 'pg_class');
      IF v_Comment IS NOT NULL THEN
        v_Script := v_Script || 'COMMENT ON ' || p_Kind || ' ' || v_Qualified || ' IS ' || quote_literal(v_Comment) || ';' || CHR(10);
      END IF;
      FOR acl IN
        SELECT a.attname, col_description(obj.oid, a.attnum) AS comment
          FROM pg_attribute a
         WHERE a.attrelid = obj.oid AND a.attnum > 0 AND NOT a.attisdropped AND col_description(obj.oid, a.attnum) IS NOT NULL
         ORDER BY a.attnum
      LOOP
        v_Script := v_Script || 'COMMENT ON COLUMN ' || v_Qualified || '.' || quote_ident(acl.attname) || ' IS ' || quote_literal(acl.comment) || ';' || CHR(10);
      END LOOP;
    END LOOP;
  ELSIF p_Kind IN ('FUNCTION', 'PROCEDURE') THEN
    FOR obj IN
      SELECT p.oid, p.proacl, pg_get_userbyid(p.proowner) AS owner,
             CASE WHEN p.prokind = 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END AS kind,
             pg_get_function_identity_arguments(p.oid) AS args
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
       WHERE n.nspname = p_Schema AND p.proname = p_Name
       ORDER BY p.oid
    LOOP
      v_Target := obj.kind || ' ' || v_Qualified || '(' || obj.args || ')';
      IF obj.proacl IS NOT NULL THEN
        v_Script := v_Script || 'REVOKE ALL ON ' || v_Target || ' FROM PUBLIC;' || CHR(10);
        FOR acl IN SELECT * FROM aclexplode(obj.proacl) ORDER BY grantee, privilege_type LOOP
          v_Script := v_Script || 'GRANT ' || acl.privilege_type || ' ON ' || v_Target || ' TO '
                   || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                   || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
        END LOOP;
      END IF;
      IF obj.owner <> current_user THEN
        v_Script := v_Script || 'ALTER ' || v_Target || ' OWNER TO ' || quote_ident(obj.owner) || ';' || CHR(10);
      END IF;
      v_Comment := obj_description(obj.oid, 'pg_proc');
      IF v_Comment IS NOT NULL THEN
        v_Script := v_Script || 'COMMENT ON ' || v_Target || ' IS ' || quote_literal(v_Comment) || ';' || CHR(10);
      END IF;
    END LOOP;
  END IF;
  RETURN NULLIF(v_Script, '');
END $$;


--
-- Name: CheckPredicate(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."CheckPredicate"(p_conoid oid) RETURNS text
    LANGUAGE sql STABLE
    AS $_$
  SELECT "SchemaSmith"."StripParenWrapping"(
           REGEXP_REPLACE(SUBSTRING(pg_catalog.PG_GET_CONSTRAINTDEF(p_conoid) FROM 6), '(\s+(NOT VALID|NO INHERIT|NOT ENFORCED))+\s*$', '', 'i'));
$_$;


--
-- Name: CollateClause(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."CollateClause"(p_collation text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE WHEN COALESCE(p_Collation, '') = '' THEN ''
              WHEN LEFT(p_Collation, 1) = '"' THEN ' COLLATE ' || p_Collation
              ELSE ' COLLATE ' || "SchemaSmith"."QuoteName"(p_Collation) END
$$;


--
-- Name: ColumnCollation(text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ColumnCollation"(p_collationschema text, p_collationname text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE WHEN p_CollationSchema IS NULL OR p_CollationSchema = 'pg_catalog' THEN p_CollationName
              ELSE "SchemaSmith"."QuoteName"(p_CollationSchema) || '.' || "SchemaSmith"."QuoteName"(p_CollationName) END
$$;


--
-- Name: ColumnCompression(oid, smallint); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ColumnCompression"(p_attrelid oid, p_attnum smallint) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_compression "char";
BEGIN
  -- pg_attribute.attcompression is a PostgreSQL 14 column (per-column TOAST compression); below 14 the
  -- property does not exist and there is no per-column compression, so the serialized form is 'DEFAULT'
  -- (matching how a PG14+ column with no explicit compression serializes). It is read via EXECUTE so the
  -- column is referenced only at runtime on a server that actually has it — a static reference is a
  -- plan-time 42703 on an older server, including from SchemaTongs extraction. Keyed on the REAL server
  -- version (a physical column-existence question), not the override-aware ServerVersionNum().
  IF (current_setting('server_version_num')::int / 10000) >= 14 THEN
    EXECUTE 'SELECT attcompression FROM pg_attribute WHERE attrelid = $1 AND attnum = $2'
      INTO v_compression USING p_attrelid, p_attnum;
    RETURN CASE v_compression WHEN 'p' THEN 'pglz' WHEN 'l' THEN 'lz4' ELSE 'DEFAULT' END;
  END IF;
  RETURN 'DEFAULT';
END $_$;


--
-- Name: ColumnDataType(text, text, text, text, text, integer, integer, integer, integer, oid, integer); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ColumnDataType"(p_datatype text, p_udtschema text, p_udtname text, p_domainschema text, p_domainname text, p_charactermaxlength integer, p_numericprecision integer, p_numericscale integer, p_datetimeprecision integer, p_typeid oid, p_typemod integer) RETURNS text
    LANGUAGE sql STABLE
    AS $$
  SELECT CASE
           WHEN p_DataType = 'ARRAY'
           THEN CASE WHEN p_UdtSchema != 'pg_catalog'
                     THEN QUOTE_IDENT(p_UdtSchema) || '.' || QUOTE_IDENT(REGEXP_REPLACE(p_UdtName, '^_', ''))
                     ELSE REGEXP_REPLACE(p_UdtName, '^_', '') END
                || COALESCE(SUBSTRING(format_type(p_TypeId, p_TypeMod) FROM '\(.*\)'), '') || '[]'
           WHEN p_DomainName IS NOT NULL
           THEN CASE WHEN p_DomainSchema != 'pg_catalog' THEN "SchemaSmith"."QuoteName"(p_DomainSchema) || '.' ELSE '' END || "SchemaSmith"."QuoteName"(p_DomainName)
           WHEN p_UdtSchema != 'pg_catalog'
           THEN QUOTE_IDENT(p_UdtSchema) || '.' || QUOTE_IDENT(p_UdtName)
                || COALESCE(SUBSTRING(format_type(p_TypeId, p_TypeMod) FROM '\(.*\)'), '')
           WHEN p_UdtName = 'interval' THEN format_type(p_TypeId, p_TypeMod)
           WHEN p_UdtName = 'char' THEN '"char"'
           ELSE REGEXP_REPLACE(p_UdtName, 'bpchar', 'CHAR', 'i')
                || "SchemaSmith"."ColumnTypeArguments"(NULL, p_UdtName, p_CharacterMaxLength, p_NumericPrecision,
                     CASE WHEN p_NumericScale > 1000 THEN p_NumericScale - 2048 ELSE p_NumericScale END,
                     p_DatetimePrecision)
         END
$$;


--
-- Name: ColumnTypeArguments(text, text, integer, integer, integer, integer); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ColumnTypeArguments"(p_domainname text, p_udtname text, p_charactermaxlength integer, p_numericprecision integer, p_numericscale integer, p_datetimeprecision integer) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  -- A domain-typed column carries no positional argument of its own -- any precision/scale is implied
  -- by the domain definition, not the column, so every arm below is guarded to skip domain types.
  SELECT CASE WHEN p_DomainName IS NOT NULL THEN ''
              WHEN UPPER(p_UdtName) LIKE '%CHAR'
              THEN CASE WHEN COALESCE(p_CharacterMaxLength, -1) = -1 THEN '' ELSE '(' || p_CharacterMaxLength || ')' END
              WHEN UPPER(p_UdtName) IN ('NUMERIC', 'DECIMAL') AND p_NumericPrecision IS NOT NULL
              THEN '(' || p_NumericPrecision || CASE WHEN COALESCE(p_NumericScale, 0) != 0 THEN ', ' || p_NumericScale ELSE '' END || ')'
              WHEN UPPER(p_UdtName) IN ('TIMESTAMP', 'TIMESTAMPTZ', 'TIME', 'TIMETZ') AND COALESCE(p_DatetimePrecision, 6) != 6
              THEN '(' || p_DatetimePrecision || ')'
              -- BIT and BIT VARYING carry a LENGTH, in character_maximum_length like the char family, and
              -- this function dropped it on the floor: not one of the arms above matches ('BIT' does not
              -- end in CHAR). Two consequences, and the second is the serious one. (1) A column declared
              -- bit(8) compared against a catalog rendering of bare 'bit' and re-altered on every deploy.
              -- (2) EXTRACTION reads this same function, so a bit(8) column extracted as 'bit' and
              -- redeploying that package built bit(1) -- a silent truncation to one bit, not a diff.
              --
              -- The two types need different rules because their defaults differ. Bare 'bit varying' is
              -- UNLIMITED and 'bit varying(1)' holds at most one bit -- genuinely different types -- so any
              -- reported length is emitted. Bare 'bit' IS 'bit(1)' -- the same type spelled two ways, and
              -- the catalog reports 1 for both -- so a length of 1 is emitted as nothing, matching the
              -- convention the datetime arm above already uses for its family default. The authored side
              -- folds 'BIT(1)' to 'BIT' to meet it (ParseTableJsonIntoTempTables), so both spellings
              -- converge on the same rendering from either direction.
              WHEN UPPER(p_UdtName) = 'VARBIT' AND p_CharacterMaxLength IS NOT NULL
              THEN '(' || p_CharacterMaxLength || ')'
              WHEN UPPER(p_UdtName) = 'BIT' AND COALESCE(p_CharacterMaxLength, 1) != 1
              THEN '(' || p_CharacterMaxLength || ')'
              ELSE '' END
$$;


--
-- Name: ConstraintEnforced(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ConstraintEnforced"(p_conoid oid) RETURNS boolean
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_result BOOLEAN;
BEGIN
  -- pg_constraint.conenforced is a PostgreSQL 18 column; below 18 every constraint is enforced. It is read via
  -- EXECUTE so the column is referenced only at runtime on a server that has it -- a static reference is a
  -- plan-time 42703 on an older server. Keyed on the REAL server version (a physical column-existence question),
  -- not the override-aware ServerVersionNum(), like IndexNullsNotDistinct.
  IF (current_setting('server_version_num')::int / 10000) >= 18 THEN
    EXECUTE 'SELECT conenforced FROM pg_constraint WHERE oid = $1' INTO v_result USING p_conoid;
    RETURN COALESCE(v_result, TRUE);
  END IF;
  RETURN TRUE;
END $_$;


--
-- Name: ConstraintStateQuench(boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ConstraintStateQuench"(IN p_whatif boolean, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT;
  v_pg18 BOOLEAN := "SchemaSmith"."ServerVersionNum"() >= 18;
BEGIN
  RAISE NOTICE 'Converge constraint enforcement and validation';
  DROP TABLE IF EXISTS temp_constraint_states;
  CREATE TEMPORARY TABLE temp_constraint_states AS
    SELECT d."ObjectType", d."TableSchema", d."TableName", d."Name",
           COALESCE(d."EnforcedDeclared", "SchemaSmith"."ConstraintEnforced"(con.oid)) AS "Enforced",
           COALESCE(d."ValidatedDeclared", con.convalidated) AS "Validated",
           "SchemaSmith"."ConstraintEnforced"(con.oid) AS "LiveEnforced",
           con.convalidated AS "LiveValidated"
      FROM (SELECT 'constraint' AS "ObjectType", "TableSchema", "TableName", "Name", "EnforcedDeclared", "ValidatedDeclared" FROM temp_checks
            UNION ALL
            SELECT 'foreignKey', "TableSchema", "TableName", "Name", "EnforcedDeclared", "ValidatedDeclared" FROM temp_fks) d
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."TableName"))
       AND con.conname = d."Name"
       AND con.contype IN ('c', 'f');

  IF NOT v_pg18 AND EXISTS (SELECT 1 FROM temp_constraint_states WHERE NOT "Enforced") THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' THEN
      RAISE EXCEPTION 'NOT ENFORCED constraints require PostgreSQL 18 (detected major %); constraint(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_constraint_states WHERE NOT "Enforced");
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'NOT ENFORCED constraint (PG18)',
               "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
          FROM temp_constraint_states
          WHERE NOT "Enforced";
    END IF;
  END IF;

  SELECT STRING_AGG(
           CASE WHEN s."ObjectType" = 'foreignKey' AND NOT s."Enforced" AND s."LiveEnforced" AND v_pg18 THEN
                  'RAISE NOTICE ''  Not enforcing ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || ''';' || CHR(10) ||
                  'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ' NOT ENFORCED;'
                WHEN s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced" THEN
                  'RAISE NOTICE ''  Enforcing ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || ''';' || CHR(10) ||
                  'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ' ENFORCED;'
                WHEN v."Online" AND NOT p_WhatIf THEN
                  'RAISE NOTICE ''  Validating ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || ' (online, after this pass)'';' || CHR(10) ||
                  'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating constraint ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name") || ', ' ||
                  quote_literal(v."Validate") || ', NULL, ' || quote_literal(v."Audit") || ');'
                ELSE
                  'RAISE NOTICE ''  Validating ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || CASE WHEN v."Online" THEN ' (online, after this pass)' ELSE '' END || ''';' || CHR(10) ||
                  v."Validate"
           END ||
           CASE WHEN v."Online" AND NOT p_WhatIf THEN ''
                WHEN v."Online" THEN CHR(10) || v."Audit"
                ELSE CHR(10) || 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || s."ObjectType" || ''', ''' ||
                     s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || ''', ''modified'');' END, CHR(10))
    INTO sql_script
    FROM temp_constraint_states s
    -- Only the validation arm is deferred; enforcing or not enforcing a key changes no rows' lock.
    CROSS JOIN LATERAL (SELECT NOT ((s."ObjectType" = 'foreignKey' AND NOT s."Enforced" AND s."LiveEnforced" AND v_pg18)
                                    OR (s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced"))
                               AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, s."TableSchema", s."TableName", 'check') = 'online' AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ';' AS "Validate",
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' || s."ObjectType" || ''', ''' ||
                               s."TableSchema" || '.' || s."TableName" || '.' || s."Name" || ''', ''modified'', ''online'');' AS "Audit") v
    WHERE (s."ObjectType" = 'foreignKey' AND NOT s."Enforced" AND s."LiveEnforced" AND v_pg18)
       OR (s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced")
       OR (s."Enforced" AND s."Validated" AND s."LiveEnforced" AND NOT s."LiveValidated");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  DROP TABLE IF EXISTS temp_constraint_states;
END $$;


--
-- Name: ConstraintWithoutOverlaps(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ConstraintWithoutOverlaps"(p_conoid oid) RETURNS boolean
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_result BOOLEAN;
BEGIN
  -- pg_constraint.conperiod is a PostgreSQL 18 column: a primary key or unique constraint declared WITHOUT
  -- OVERLAPS. Read via EXECUTE so the column is referenced only on a server that has it -- a static reference is
  -- a plan-time 42703 on an older one, even from SchemaTongs extraction. Keyed on the REAL server version, as
  -- IndexNullsNotDistinct is: a physical column-existence question, not the override-aware ServerVersionNum().
  -- NULL (an index with no constraint) is FALSE.
  IF p_conoid IS NULL THEN
    RETURN FALSE;
  END IF;
  IF (current_setting('server_version_num')::int / 10000) >= 18 THEN
    EXECUTE 'SELECT conperiod FROM pg_constraint WHERE oid = $1' INTO v_result USING p_conoid;
    RETURN COALESCE(v_result, FALSE);
  END IF;
  RETURN FALSE;
END $_$;


--
-- Name: DeferOnlineWork(text, text, text, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."DeferOnlineWork"(IN p_description text, IN p_statement text, IN p_cleanupindex text, IN p_followup text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  IF to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    CREATE TEMPORARY TABLE temp_deferred_online_work ("Seq" INT GENERATED ALWAYS AS IDENTITY, "Description" TEXT, "Statement" TEXT,
                                                      "CleanupIndex" TEXT, "FollowUp" TEXT);
  END IF;
  IF NOT EXISTS (SELECT 1 FROM temp_deferred_online_work WHERE "Statement" = p_Statement) THEN
    INSERT INTO temp_deferred_online_work ("Description", "Statement", "CleanupIndex", "FollowUp")
      VALUES (p_Description, p_Statement, p_CleanupIndex, p_FollowUp);
  END IF;
END $$;


--
-- Name: DescriptionQuench(boolean, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."DescriptionQuench"(IN p_whatif boolean, IN p_indexesonly boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT = '';
BEGIN
  RAISE NOTICE 'Fixup Descriptions';
  IF NOT p_IndexesOnly THEN
    SELECT STRING_AGG(stmt, CHR(10))
      INTO sql_script
      FROM (SELECT 'RAISE NOTICE ''  ' || CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of table ' ||
                   REPLACE(REPLACE(t."Schema" || '.' || t."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                   'COMMENT ON TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                   CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                   'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                   'VALUES (pg_backend_pid(), ''table'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');' AS stmt
              FROM temp_tables t
              JOIN pg_class c ON c.relname = t."Name" AND c.relkind IN ('r', 'p')
                             AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
             WHERE t."Description" IS NOT NULL
               AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM t."Description"
            UNION ALL
            SELECT 'RAISE NOTICE ''  ' || CASE WHEN tc."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of column ' ||
                   REPLACE(REPLACE(tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                   'COMMENT ON COLUMN ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || '.' || "SchemaSmith"."QuoteName"(tc."Name") || ' IS ' ||
                   CASE WHEN tc."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(tc."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                   'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                   'VALUES (pg_backend_pid(), ''column'', ''' || REPLACE(tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name", '''', '''''') || ''', ''modified'');'
              FROM temp_columns tc
              JOIN pg_class c ON c.relname = tc."TableName" AND c.relkind IN ('r', 'p')
                             AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = tc."TableSchema")
              JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped
             WHERE tc."Description" IS NOT NULL
               AND COALESCE(COL_DESCRIPTION(c.oid, a.attnum), '') IS DISTINCT FROM tc."Description") s;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
  END IF;

  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN ti."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of index ' ||
                    REPLACE(REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' IS ' ||
                    CASE WHEN ti."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(ti."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''index'', ''' || REPLACE(ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_indexes ti
    JOIN pg_class tc ON tc.relname = ti."TableName" AND tc.relkind IN ('r', 'p')
                    AND tc.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
    JOIN pg_index idx ON idx.indrelid = tc.oid
    JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname = ti."Name"
   WHERE ti."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(i.oid, 'pg_class'), '') IS DISTINCT FROM ti."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $$;


--
-- Name: DomainTypeQuench(character varying, text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."DomainTypeQuench"(IN p_productname character varying, IN p_domaintypes text, IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  sql_script TEXT;
  bad RECORD;
  declared_canonical TEXT;
  dom RECORD;
BEGIN
  -- Converges declared domain types.
  --
  -- WHY THIS EXISTS. A domain has STORAGE in the sense that matters: real columns are typed by it. That is
  -- the test for promoting a scripted object -- a scripted object re-runs unconditionally on every deploy,
  -- which is cheap for a procedure and is not cheap for something columns depend on.
  --
  -- AND THE SCRIPTED FORM HERE CANNOT BE MADE IDEMPOTENT. There is no CREATE OR REPLACE DOMAIN, so a
  -- scripted domain is a guarded CREATE DOMAIN, and once the domain exists that guard skips. Verified live:
  -- re-running a guarded create carrying CHECK (VALUE > 100) left the domain with its original
  -- CHECK (VALUE > 0), silently, reporting success. Same trap the enum promotion closed.
  --
  -- WHAT CONVERGES, AND WHAT IS REFUSED. Unlike an enum, almost everything here is alterable in place
  -- WITHOUT dropping the domain or touching a dependent column -- constraints, default, NOT NULL. The base
  -- type is the exception: there is no ALTER DOMAIN ... TYPE at all (a syntax error, verified), so changing
  -- it would mean dropping the domain and every column using it. That is refused by name.
  --
  -- Dropping a CHECK is safe in a way dropping an enum value is not: it removes a validation rule,
  -- destroys no data, and cascades to nothing. That asymmetry is the entire reason this type converges
  -- where the enum reports.
  DROP TABLE IF EXISTS temp_domain_types;
  CREATE TEMPORARY TABLE temp_domain_types AS
  WITH src(arr) AS (VALUES(p_DomainTypes::JSON))
  SELECT COALESCE(elem ->> 'Schema', 'public') AS "Schema",
         elem ->> 'Name' AS "Name",
         elem ->> 'DataType' AS "DataType",
         COALESCE((elem ->> 'NotNull')::BOOLEAN, false) AS "NotNull",
         elem ->> 'Default' AS "Default",
         NULLIF(TRIM(elem ->> 'Collation'), '') AS "Collation",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         elem -> 'CheckConstraints' AS "CheckConstraints",
         elem ->> 'Description' AS "Description"
    FROM src, JSON_ARRAY_ELEMENTS(arr) AS elem;

  -- Evaluate ShouldApplyExpression BEFORE the constraints are flattened below: drop domain types whose
  -- condition is false so a conditional variant is SKIPPED rather than silently always applied. Always
  -- executes, even under --WhatIf -- this filters the internal working set, it is not user-visible DDL.
  SELECT STRING_AGG('DELETE FROM temp_domain_types WHERE "Schema" = ''' || "Schema" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_domain_types
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- The declared constraints, flattened once so every pass below reads the same working set.
  DROP TABLE IF EXISTS temp_domain_checks;
  CREATE TEMPORARY TABLE temp_domain_checks AS
  SELECT t."Schema", t."Name",
         c ->> 'Name' AS "ConstraintName",
         c ->> 'Expression' AS "Expression",
         -- NULL when omitted: an existing constraint created NOT VALID is validated only when the package declares it.
         (c ->> 'Validated')::BOOLEAN AS "Validated"
    FROM temp_domain_types t,
         JSON_ARRAY_ELEMENTS(COALESCE(t."CheckConstraints", '[]'::JSON)) AS c;

  -- Create the ones that do not exist yet, with their constraints inline: a domain created with its checks
  -- in one statement never exists in a half-declared state, which a follow-up ALTER pass would allow.
  RAISE NOTICE 'Add Missing Domain Types';
  SELECT STRING_AGG('RAISE NOTICE ''  Create domain type ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                    'CREATE DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' AS ' || t."DataType" ||
                    "SchemaSmith"."CollateClause"(t."Collation") ||
                    CASE WHEN t."Default" IS NOT NULL THEN ' DEFAULT ' || t."Default" ELSE '' END ||
                    CASE WHEN t."NotNull" THEN ' NOT NULL' ELSE '' END ||
                    COALESCE((SELECT STRING_AGG(' CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") || ' CHECK (' || ck."Expression" || ')', '')
                                FROM temp_domain_checks ck
                               WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name"), '') || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain type'', ''' || t."Schema" || '.' || t."Name" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
   WHERE NOT EXISTS (SELECT 1 FROM pg_type ty
                       JOIN pg_namespace n ON n.oid = ty.typnamespace
                      WHERE ty.typtype = 'd' AND ty.typname = t."Name" AND n.nspname = t."Schema");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- REFUSE a base-type change before anything else is altered. There is no ALTER DOMAIN ... TYPE, so the
  -- only way to deliver this is to drop the domain -- which drops every column that uses it. Refusing by
  -- name is the same posture placement takes: never do the destructive thing because a string changed in
  -- a file. Checked AFTER the create pass so a brand-new domain never trips it.
  --
  -- format_type() renders the modifier too (character varying(20)), which is exactly what extraction
  -- emits, so a round-tripped package compares equal rather than looking like a type change.
  --
  -- THE STRING COMPARISON BELOW IS A FAST PATH, NOT THE ANSWER. It settles the round-tripped case at no
  -- cost, and every disagreement it reports is then re-checked against the engine. On its own it was
  -- wrong: PostgreSQL canonicalises type ALIASES on storage, so a domain declared VARCHAR(256) is stored
  -- and reported as character varying(256) and could NEVER compare equal. The refusal fired on a domain
  -- the same run had just created moments earlier -- creating it, then refusing its own creation, and
  -- telling the user to "migrate it with a script" for an object that had not existed. INT, INT8, BOOL,
  -- DECIMAL and TIMESTAMPTZ were all undeployable; TEXT worked, which is what proved it was aliasing
  -- rather than case.
  FOR bad IN
    SELECT t."Schema", t."Name", t."DataType" AS declared,
           FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS deployed
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE LOWER(TRIM(t."DataType")) <> LOWER(FORMAT_TYPE(ty.typbasetype, ty.typtypmod))
  LOOP
    -- to_regtype FIRST, and it is doing two jobs. It reports whether this server knows the declared type
    -- at all -- returning NULL for a well-formed but unknown name, so an unrecognised type is refused by
    -- name instead of surfacing as a bogus base-type change. And it is the INJECTION GATE for the EXECUTE
    -- below: it parses its argument as a type name and RAISES on anything that is not one, so nothing
    -- malformed ever reaches format().
    IF to_regtype(bad.declared) IS NULL THEN
      RAISE EXCEPTION 'Domain type %.% declares base type "%", which this server does not recognise as a type. Check the spelling against the PostgreSQL type list.',
        bad."Schema", bad."Name", bad.declared;
    END IF;

    -- Canonicalise the DECLARED spelling by asking the engine, rather than carrying an alias table.
    -- PostgreSQL owns that mapping and it moves between versions, so a hand-maintained copy would be a
    -- fourth place for the same knowledge to drift.
    --
    -- A throwaway relation rather than to_regtype alone, because to_regtype resolves the base type and
    -- DISCARDS the modifier -- it renders varchar(256) as "character varying", which would compare equal
    -- to a domain deployed as character varying(512) and wave a real narrowing straight through. Nor is
    -- the modifier something to split off the string by hand: format_type renders timestamptz(3) as
    -- "timestamp(3) with time zone", with the modifier in the MIDDLE, so trailing-paren surgery reads it
    -- as having none. This is the same class of mistake the type-argument CASE has already been
    -- duplicated into three times.
    --
    -- The cost is one temp relation per DISAGREEING domain, which is zero on a steady-state deploy: the
    -- fast path above has already excluded every domain whose declaration matches what is deployed.
    DROP TABLE IF EXISTS _ss_domain_type_probe;
    EXECUTE FORMAT('CREATE TEMP TABLE _ss_domain_type_probe (c %s)', bad.declared);
    SELECT FORMAT_TYPE(a.atttypid, a.atttypmod) INTO declared_canonical
      FROM pg_attribute a
     WHERE a.attrelid = '_ss_domain_type_probe'::regclass AND a.attname = 'c';
    DROP TABLE _ss_domain_type_probe;

    -- Both sides are now the engine's own rendering, so this compares like with like. A genuine base-type
    -- change still lands here and is still refused -- resolving aliases must not weaken that.
    IF declared_canonical IS DISTINCT FROM bad.deployed THEN
      RAISE EXCEPTION 'Domain type %.% declares base type "%", but is currently deployed as "%". PostgreSQL has no ALTER DOMAIN ... TYPE -- changing it means dropping the domain and every column that uses it. Migrate it with a script, or correct the declared type to match.',
        bad."Schema", bad."Name", bad.declared, bad.deployed;
    END IF;
  END LOOP;

  -- A collation declared by its bare name, as earlier releases extracted it, names the one the domain already has.
  UPDATE temp_domain_types t
     SET "Collation" = x.deployed
    FROM pg_type ty
    JOIN pg_namespace n ON n.oid = ty.typnamespace
    JOIN pg_collation co ON co.oid = ty.typcollation
    JOIN pg_namespace cn ON cn.oid = co.collnamespace
   CROSS JOIN LATERAL (SELECT "SchemaSmith"."ColumnCollation"(cn.nspname, co.collname) AS deployed) x
   WHERE ty.typname = t."Name" AND ty.typtype = 'd' AND n.nspname = t."Schema"
     AND COALESCE(t."Collation", '') <> '' AND POSITION('"."' IN t."Collation") = 0
     AND co.collname = BTRIM(t."Collation", '"') AND x.deployed <> t."Collation";

  -- REFUSE a collation change for the same reason: there is no ALTER DOMAIN ... COLLATE. Only a declared
  -- collation is checked, so a package that leaves it out keeps deploying whatever the domain has.
  FOR bad IN
    SELECT t."Schema", t."Name", t."Collation" AS declared, x.deployed
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     CROSS JOIN LATERAL (SELECT CASE WHEN ty.typcollation IN (0, (SELECT bt.typcollation FROM pg_type bt WHERE bt.oid = ty.typbasetype)) THEN NULL
                                             ELSE (SELECT "SchemaSmith"."ColumnCollation"(cn.nspname, co.collname)
                                                     FROM pg_collation co JOIN pg_namespace cn ON cn.oid = co.collnamespace
                                                    WHERE co.oid = ty.typcollation) END AS deployed) x
     WHERE t."Collation" IS NOT NULL
       AND t."Collation" IS DISTINCT FROM x.deployed
  LOOP
    RAISE EXCEPTION 'Domain type %.% declares collation "%", but is deployed with "%". PostgreSQL cannot alter a domain''s collation -- changing it means dropping the domain and every column that uses it. Migrate it with a script, or correct the declared collation to match.',
      bad."Schema", bad."Name", bad.declared, COALESCE(bad.deployed, 'the base type''s');
  END LOOP;

  -- NOT NULL and DEFAULT, each emitted only when it actually differs so an unchanged domain produces no
  -- statement at all. Both are in-place and touch no dependent column.
  RAISE NOTICE 'Fixup Modified Domain Types';
  SELECT STRING_AGG(stmt, CHR(10))
    INTO sql_script
    FROM (SELECT 'RAISE NOTICE ''  Altering domain type ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                 'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                 CASE WHEN t."NotNull" THEN 'SET NOT NULL' ELSE 'DROP NOT NULL' END || ';' || CHR(10) ||
                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                 'VALUES (pg_backend_pid(), ''domain type'', ''' || t."Schema" || '.' || t."Name" || ''', ''modified'');' AS stmt
            FROM temp_domain_types t
            JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
            JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
           WHERE ty.typnotnull <> t."NotNull"
           UNION ALL
          -- A declared default replaces whatever is there; a cleared one drops it. Compared against
          -- pg_get_expr of the stored default, which is how the catalog renders it back.
          SELECT 'RAISE NOTICE ''  Altering domain type ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                 'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                 CASE WHEN t."Default" IS NOT NULL THEN 'SET DEFAULT ' || t."Default" ELSE 'DROP DEFAULT' END || ';' || CHR(10) ||
                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                 'VALUES (pg_backend_pid(), ''domain type'', ''' || t."Schema" || '.' || t."Name" || ''', ''modified'');'
            FROM temp_domain_types t
            JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
            JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
           WHERE COALESCE(t."Default", '') <> COALESCE(PG_GET_EXPR(ty.typdefaultbin, 0), '')) s;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Constraints, converged as a set.
  --
  -- contype = 'c' IS LOAD-BEARING, NOT TIDINESS. PostgreSQL 17 reports a domain's NOT NULL as a
  -- pg_constraint row of its own (contype = 'n', named <domain>_not_null); PostgreSQL 12 -- the supported
  -- floor -- does not. Without this filter a domain read on 17 would see a phantom "check constraint" the
  -- package never declared, drop it on every deploy, and a package extracted there would carry a
  -- constraint that cannot be created anywhere. NOT NULL is read from pg_type.typnotnull above instead,
  -- which both versions report identically.
  RAISE NOTICE 'Add Missing Domain Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add constraint ' || ck."ConstraintName" || ' on domain type ' || ck."Schema" || '.' || ck."Name" || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(ck."Schema") || '.' || "SchemaSmith"."QuoteName"(ck."Name") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") ||
                    ' CHECK (' || ck."Expression" || ')' || CASE WHEN NOT COALESCE(ck."Validated", true) THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || ck."Schema" || '.' || ck."Name" || '.' || ck."ConstraintName" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_domain_checks ck
    JOIN pg_type ty ON ty.typname = ck."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = ck."Schema"
   WHERE NOT EXISTS (SELECT 1 FROM pg_constraint c
                      WHERE c.contypid = ty.oid AND c.contype = 'c' AND c.conname = ck."ConstraintName");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- A constraint added NOT VALID and now declared validated: VALIDATE CONSTRAINT checks the stored values, and fails
  -- when one violates it -- the engine reporting the truth. The other direction changes nothing: a validated
  -- constraint cannot be un-validated.
  RAISE NOTICE 'Validate Domain Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Validate constraint ' || ck."ConstraintName" || ' on domain type ' || ck."Schema" || '.' || ck."Name" || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(ck."Schema") || '.' || "SchemaSmith"."QuoteName"(ck."Name") || ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(ck."ConstraintName") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || ck."Schema" || '.' || ck."Name" || '.' || ck."ConstraintName" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_domain_checks ck
    JOIN pg_type ty ON ty.typname = ck."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = ck."Schema"
    JOIN pg_constraint c ON c.contypid = ty.oid AND c.contype = 'c' AND c.conname = ck."ConstraintName"
   WHERE ck."Validated" AND NOT c.convalidated;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- A constraint whose NAME is unchanged but whose EXPRESSION was edited. Both passes around this one key
  -- on the name alone -- "Add Missing" skips a name that exists, "Drop Removed" skips a name that is still
  -- declared -- so an edited expression fell between them and was silently ignored at exit 0. That is the
  -- exact failure mode the declarative form exists to replace: a user who moved a guarded CREATE DOMAIN
  -- script into a package to escape the silent no-op got the silent no-op back, now with a success report
  -- and no script to blame. The reference promises CHECK, default and nullability all converge; the other
  -- two did.
  --
  -- THE COMPARISON CANNOT BE TEXTUAL, and that is the whole difficulty. pg_get_constraintdef returns the
  -- engine's rendering, not what was authored: VALUE LIKE '%@%.%' comes back as
  -- CHECK ((VALUE ~~ '%@%.%'::text)) -- operator rewritten, cast added, parens added. Comparing that
  -- against the authored text would never be equal, so every deploy would drop and recreate every
  -- constraint forever. That is a worse defect than the one being fixed, and it is the same false-change
  -- class already tracked separately for expression indexes and check constraints on tables.
  --
  -- So the DECLARED side is canonicalised by the engine too, and then like is compared with like. A domain
  -- in pg_temp, carrying this domain's declared constraints against its own base type, renders each one
  -- exactly as the real domain would -- verified identical before relying on it. pg_temp makes it
  -- session-local, so concurrent deploys to the same database cannot collide on the name.
  --
  -- The base type comes from the DEPLOYED domain rather than the declaration: a genuine base-type change
  -- has already been refused above, so at this point they agree, and rendering against what is actually
  -- deployed is what makes the comparison meaningful.
  --
  -- PostgreSQL has no ALTER DOMAIN ... ALTER CONSTRAINT for an expression, so converging means DROP then
  -- ADD. Safe for a check: it removes and restores a rule, touches no data, and no column depends on the
  -- constraint the way one depends on the domain itself.
  --
  -- THE PROBE IS FOUND BY CATALOG LOOKUP, NOT BY 'pg_temp._ss_domain_check_probe'::regtype. That cast is a
  -- constant, resolved when plpgsql PLANS the statement and cached with the plan for the life of the
  -- session -- so the second call on a session holds the OID of a probe the first call already dropped,
  -- matches nothing, and silently converges nothing. It is invisible in isolation and appears the moment
  -- connections are pooled and reused, which is every real deployment. pg_my_temp_schema() resolves at
  -- execution instead. Both DROPs go through EXECUTE for the same reason.
  RAISE NOTICE 'Fixup Modified Domain Constraints';
  sql_script := '';
  FOR dom IN
    SELECT t."Schema", t."Name", FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS basetype
      FROM temp_domain_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE EXISTS (SELECT 1 FROM temp_domain_checks ck
                    WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name")
  LOOP
    EXECUTE 'DROP DOMAIN IF EXISTS pg_temp._ss_domain_check_probe CASCADE';
    EXECUTE FORMAT('CREATE DOMAIN pg_temp._ss_domain_check_probe AS %s %s',
                   dom.basetype,
                   (SELECT STRING_AGG(FORMAT('CONSTRAINT %I CHECK (%s)', ck."ConstraintName", ck."Expression"), ' ')
                      FROM temp_domain_checks ck
                     WHERE ck."Schema" = dom."Schema" AND ck."Name" = dom."Name"));

    sql_script := sql_script || COALESCE((
      SELECT STRING_AGG(
               'RAISE NOTICE ''  Altering constraint ' || probe.conname || ' on domain type ' || dom."Schema" || '.' || dom."Name" || ''';' || CHR(10) ||
               'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(dom."Schema") || '.' || "SchemaSmith"."QuoteName"(dom."Name") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(probe.conname) || ';' || CHR(10) ||
               'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(dom."Schema") || '.' || "SchemaSmith"."QuoteName"(dom."Name") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(probe.conname) || ' ' || probe.def || ';' || CHR(10) ||
               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
               'VALUES (pg_backend_pid(), ''domain constraint'', ''' || dom."Schema" || '.' || dom."Name" || '.' || probe.conname || ''', ''modified'');', CHR(10))
        FROM (SELECT pc.conname, PG_GET_CONSTRAINTDEF(pc.oid) AS def
                FROM pg_constraint pc
                JOIN pg_type pt ON pt.oid = pc.contypid
                               AND pt.typname = '_ss_domain_check_probe'
                               AND pt.typnamespace = PG_MY_TEMP_SCHEMA()
               WHERE pc.contype = 'c') probe
        -- The live definition may carry NOT VALID (an attribute, converged above); the probe is always valid.
        JOIN (SELECT c.conname, REGEXP_REPLACE(PG_GET_CONSTRAINTDEF(c.oid), '\s+NOT VALID\s*$', '', 'i') AS def
                FROM pg_constraint c
                JOIN pg_type ty2 ON ty2.oid = c.contypid AND ty2.typname = dom."Name" AND ty2.typtype = 'd'
                JOIN pg_namespace n2 ON n2.oid = ty2.typnamespace AND n2.nspname = dom."Schema"
               WHERE c.contype = 'c') live
          ON live.conname = probe.conname
       WHERE live.def IS DISTINCT FROM probe.def), '');

    EXECUTE 'DROP DOMAIN IF EXISTS pg_temp._ss_domain_check_probe CASCADE';
  END LOOP;
  CALL "SchemaSmith"."ExecuteOrDebug"(NULLIF(sql_script, ''), p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(NULLIF(sql_script, '')); END IF;

  -- A constraint the package no longer declares is DROPPED, which is the one place this type differs from
  -- the enum -- and safely so: it removes a rule, not data, and nothing depends on it.
  RAISE NOTICE 'Drop Domain Constraints Removed From Product';
  SELECT STRING_AGG('RAISE NOTICE ''  Drop constraint ' || c.conname || ' from domain type ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                    'ALTER DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' DROP CONSTRAINT ' || "SchemaSmith"."QuoteName"(c.conname) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain constraint'', ''' || t."Schema" || '.' || t."Name" || '.' || c.conname || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
    JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
    JOIN pg_constraint c ON c.contypid = ty.oid AND c.contype = 'c'
   WHERE NOT EXISTS (SELECT 1 FROM temp_domain_checks ck
                      WHERE ck."Schema" = t."Schema" AND ck."Name" = t."Name" AND ck."ConstraintName" = c.conname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Domain Type Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of domain type ' ||
                    REPLACE(REPLACE(t."Schema" || '.' || t."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON DOMAIN ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''domain type'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_domain_types t
    JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'd'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(ty.oid, 'pg_type'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $_$;


--
-- Name: EnumTypeQuench(character varying, text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."EnumTypeQuench"(IN p_productname character varying, IN p_enumtypes text, IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT;
  bad RECORD;
BEGIN
  -- Converges declared enum types.
  --
  -- WHY THIS EXISTS AT ALL. As a scripted object an enum is created by a guarded CREATE TYPE. Once the
  -- type exists the guard skips, so EDITING THE VALUE LIST IN THE .sql FILE DOES NOTHING -- forever, and
  -- silently. Verified: re-running a guarded create carrying a third value left the type with its
  -- original two and reported success. That is the failure this replaces, and it is a no-op rather than
  -- an error, which is the worst kind.
  --
  -- WHAT CAN CONVERGE IS THE ENGINE'S LIMIT, NOT A CHOICE. PostgreSQL can ADD a value and place it
  -- (BEFORE/AFTER), but it cannot REMOVE or REORDER one without dropping and recreating the type -- which
  -- means dropping every column that uses it. So:
  --   * a value the package adds is added, in the right position
  --   * a value the package no longer lists is REPORTED, never dropped
  -- Reporting rather than attempting is the same posture placement takes: refuse the destructive thing by
  -- name instead of doing it because a string changed in a file.
  --
  -- ALTER TYPE ... ADD VALUE inside a transaction needs PostgreSQL 12, which is the supported floor
  -- (verified there), so no version gate is needed.
  DROP TABLE IF EXISTS temp_enum_types;
  CREATE TEMPORARY TABLE temp_enum_types AS
  WITH src(arr) AS (VALUES(p_EnumTypes::JSON))
  SELECT COALESCE(elem ->> 'Schema', 'public') AS "Schema",
         elem ->> 'Name' AS "Name",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         ARRAY(SELECT JSON_ARRAY_ELEMENTS_TEXT(elem -> 'Values')) AS "Values",
         elem ->> 'Description' AS "Description"
    FROM src, JSON_ARRAY_ELEMENTS(arr) AS elem;

  -- Evaluate ShouldApplyExpression: drop enum types whose condition is false so a conditional variant is
  -- SKIPPED rather than always applied (the value was parsed but never acted on). Always executes, even
  -- under --WhatIf -- this filters the internal working set, it is not user-visible DDL.
  SELECT STRING_AGG('DELETE FROM temp_enum_types WHERE "Schema" = ''' || "Schema" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_enum_types
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Create the ones that do not exist yet, values and order intact.
  RAISE NOTICE 'Add Missing Enum Types';
  SELECT STRING_AGG('RAISE NOTICE ''  Create enum type ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                    'CREATE TYPE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' AS ENUM (' ||
                    (SELECT STRING_AGG('''' || REPLACE(v, '''', '''''') || '''', ', ')
                       FROM UNNEST(t."Values") WITH ORDINALITY AS u(v, ord)) || ');' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''enum type'', ''' || t."Schema" || '.' || t."Name" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_enum_types t
   WHERE NOT EXISTS (SELECT 1 FROM pg_type ty
                       JOIN pg_namespace n ON n.oid = ty.typnamespace
                      WHERE ty.typname = t."Name" AND n.nspname = t."Schema" AND ty.typtype = 'e');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Add values the package has and the type does not, positioned so the declared ORDER is honoured.
  -- Order is not cosmetic: PostgreSQL sorts and compares enum values by declared position, so appending
  -- a value the package puts in the middle would give the type a different meaning from the one declared.
  RAISE NOTICE 'Add Missing Enum Values';
  SELECT STRING_AGG('RAISE NOTICE ''  Add enum value ' || REPLACE(m.val, '''', '''''') || ' to ' || m."Schema" || '.' || m."Name" || ''';' || CHR(10) ||
                    'ALTER TYPE ' || "SchemaSmith"."QuoteName"(m."Schema") || '.' || "SchemaSmith"."QuoteName"(m."Name") || ' ADD VALUE IF NOT EXISTS ''' ||
                    REPLACE(m.val, '''', '''''') || '''' ||
                    CASE WHEN m.next_existing IS NOT NULL
                         THEN ' BEFORE ''' || REPLACE(m.next_existing, '''', '''''') || ''''
                         ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''enum type'', ''' || m."Schema" || '.' || m."Name" || ''', ''modified'');', CHR(10) ORDER BY m."Schema", m."Name", m.ord)
    INTO sql_script
    FROM (SELECT t."Schema", t."Name", u.val, u.ord,
                 -- The first DECLARED value after this one that ALREADY exists on the server. Inserting
                 -- BEFORE that lands the new value in its declared position. NULL means nothing declared
                 -- after it exists yet, so appending is correct.
                 (SELECT u2.val
                    FROM UNNEST(t."Values") WITH ORDINALITY AS u2(val, ord)
                   WHERE u2.ord > u.ord
                     AND EXISTS (SELECT 1 FROM pg_enum e2
                                   JOIN pg_type ty2 ON ty2.oid = e2.enumtypid
                                   JOIN pg_namespace n2 ON n2.oid = ty2.typnamespace
                                  WHERE ty2.typname = t."Name" AND n2.nspname = t."Schema"
                                    AND e2.enumlabel = u2.val)
                   ORDER BY u2.ord LIMIT 1) AS next_existing
            FROM temp_enum_types t
            CROSS JOIN LATERAL UNNEST(t."Values") WITH ORDINALITY AS u(val, ord)
           WHERE EXISTS (SELECT 1 FROM pg_type ty
                           JOIN pg_namespace n ON n.oid = ty.typnamespace
                          WHERE ty.typname = t."Name" AND n.nspname = t."Schema" AND ty.typtype = 'e')
             AND NOT EXISTS (SELECT 1 FROM pg_enum e
                               JOIN pg_type ty ON ty.oid = e.enumtypid
                               JOIN pg_namespace n ON n.oid = ty.typnamespace
                              WHERE ty.typname = t."Name" AND n.nspname = t."Schema"
                                AND e.enumlabel = u.val)) m;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- A value the server has and the package no longer lists. PostgreSQL cannot remove one without
  -- recreating the type, which would mean dropping every column using it -- so this is REPORTED, loudly
  -- and by name, and never attempted. A 'wouldDrop' row makes it visible in the manifest either way.
  FOR bad IN
    SELECT t."Schema", t."Name", e.enumlabel AS val
      FROM temp_enum_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'e'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
      JOIN pg_enum e ON e.enumtypid = ty.oid
     WHERE NOT (e.enumlabel = ANY(t."Values"))
     ORDER BY t."Schema", t."Name", e.enumsortorder
  LOOP
    RAISE WARNING 'Enum type %.% has value ''%'' which the package no longer declares. PostgreSQL cannot remove an enum value without recreating the type (and dropping every column that uses it), so it is left in place — remove it by hand, or restore it to the package.',
      bad."Schema", bad."Name", bad.val;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      VALUES (pg_backend_pid(), 'enum value', bad."Schema" || '.' || bad."Name" || '.' || bad.val, 'wouldDrop');
  END LOOP;

  -- A pure REORDER of existing values: the values present on BOTH sides appear in a different relative order
  -- than the package declares. PostgreSQL sorts and compares enum values by declared position
  -- (enumsortorder), so order is behavioural (ORDER BY / < > / MIN/MAX on an enum column all depend on it) --
  -- but it cannot be changed without recreating the type (dropping every dependent column), exactly like a
  -- value removal. So it is REPORTED by name, never performed. Compares only the COMMON values' relative
  -- order, so a value legitimately added mid-list (handled above) is not mistaken for a reorder.
  FOR bad IN
    SELECT t."Schema", t."Name"
      FROM temp_enum_types t
      JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'e'
      JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
     WHERE (SELECT ARRAY_AGG(d.v ORDER BY d.ord)
              FROM UNNEST(t."Values") WITH ORDINALITY AS d(v, ord)
             WHERE EXISTS (SELECT 1 FROM pg_enum e WHERE e.enumtypid = ty.oid AND e.enumlabel = d.v))
           IS DISTINCT FROM
           (SELECT ARRAY_AGG(e.enumlabel::TEXT ORDER BY e.enumsortorder)
              FROM pg_enum e
             WHERE e.enumtypid = ty.oid AND e.enumlabel = ANY(t."Values"))
     ORDER BY t."Schema", t."Name"
  LOOP
    RAISE WARNING 'Enum type %.% declares its values in a different order than the server has. PostgreSQL sorts and compares enum values by declared position, so the order is behavioural — but it cannot be changed without recreating the type (and dropping every column that uses it), so it is left as-is. Recreate the type by hand to reorder.',
      bad."Schema", bad."Name";
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      VALUES (pg_backend_pid(), 'enum type', bad."Schema" || '.' || bad."Name", 'wouldModify');
  END LOOP;

  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Enum Type Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of enum type ' ||
                    REPLACE(REPLACE(t."Schema" || '.' || t."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON TYPE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''enum type'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_enum_types t
    JOIN pg_type ty ON ty.typname = t."Name" AND ty.typtype = 'e'
    JOIN pg_namespace n ON n.oid = ty.typnamespace AND n.nspname = t."Schema"
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(ty.oid, 'pg_type'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $$;


--
-- Name: ExecuteOrDebug(text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ExecuteOrDebug"(IN p_script text, IN p_whatif boolean)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
    code_block TEXT;
    -- The block's dollar-quote tag, chosen so the script cannot end it early: a description, a default or a check
    -- carrying the empty dollar-quote tag (a dollar-quoted literal) would otherwise close the block mid-statement.
    tag TEXT := '$ss$';
    n INT := 0;
BEGIN
    IF NULLIF(p_Script, '') IS NOT NULL THEN
        IF p_WhatIf THEN
            -- The script's own change rows are not written under WhatIf, so they are not shown either.
            RAISE NOTICE '%', regexp_replace(p_Script, 'INSERT INTO "SchemaSmith"\."ChangeAudit".*?''\);', '', 'g');
        ELSE
            WHILE POSITION(tag IN p_Script) > 0 LOOP
                n := n + 1;
                tag := '$ss' || n || '$';
            END LOOP;
            code_block := CHR(10) || 'DO ' || tag || CHR(10) || 'BEGIN' || CHR(10) || p_Script || CHR(10) || 'END ' || tag || CHR(10);
            EXECUTE code_block;
        END IF;
    END IF;
END $_$;


--
-- Name: ExpressionMapAdopt(boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ExpressionMapAdopt"(IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  v_version TEXT := current_setting('server_version');
  v_rendered TEXT;
  v_adopted INTEGER := 0;
  r RECORD;
BEGIN
  IF to_regclass('pg_temp.temp_columns') IS NULL AND to_regclass('pg_temp.temp_indexes') IS NULL THEN RETURN; END IF;

  CREATE TEMPORARY TABLE IF NOT EXISTS temp_expression_map_adopt_undo (
    "ObjectSchema" VARCHAR(256) NOT NULL, "ObjectTable" VARCHAR(256) NOT NULL, "ObjectKind" VARCHAR(32) NOT NULL,
    "ObjectName" VARCHAR(256) NOT NULL, "Slot" VARCHAR(32) NOT NULL, "WasPresent" BOOLEAN NOT NULL,
    "AuthoredText" TEXT, "CanonicalText" TEXT, "EngineVersion" TEXT, "UpdatedUtc" TIMESTAMP);
  CREATE TEMPORARY TABLE IF NOT EXISTS temp_expression_map_candidates (
    "ObjectSchema" VARCHAR(256) NOT NULL, "ObjectTable" VARCHAR(256) NOT NULL, "ObjectKind" VARCHAR(32) NOT NULL,
    "ObjectName" VARCHAR(256) NOT NULL, "Slot" VARCHAR(32) NOT NULL,
    "AuthoredText" TEXT NOT NULL, "LiveText" TEXT NOT NULL,
    -- The DDL the engine would run against the copy ({probe}), and the read that returns what it stored.
    "Render" TEXT NOT NULL, "ReadBack" TEXT NOT NULL);
  TRUNCATE temp_expression_map_candidates;

  -- Each block takes the live text exactly as ExpressionMapRecord reads it, and only where the compare that follows
  -- would apply: no row vouches for it, and the texts differ.
  IF to_regclass('pg_temp.temp_columns') IS NOT NULL AND to_regclass('pg_temp.temp_checks') IS NOT NULL THEN
    INSERT INTO temp_expression_map_candidates
      SELECT c."TableSchema", c."TableName", 'CHECK', c."Name", 'expression', c."Expression", "SchemaSmith"."CheckPredicate"(con.oid),
             'ALTER TABLE {probe} ADD CHECK (' || c."Expression" || ')',
             'SELECT "SchemaSmith"."CheckPredicate"(oid) FROM pg_catalog.pg_constraint WHERE conrelid = ''pg_temp.schemasmith_probe''::regclass AND contype = ''c'''
        FROM temp_checks c
        JOIN pg_catalog.pg_constraint con
          ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName")) AND con.conname = c."Name" AND con.contype = 'c'
       WHERE COALESCE(c."Expression", '') != ''
         AND c."Expression" != "SchemaSmith"."CheckPredicate"(con.oid)
         AND NOT "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name", 'expression', c."Expression", "SchemaSmith"."CheckPredicate"(con.oid));

    INSERT INTO temp_expression_map_candidates
      SELECT col."TableSchema", col."TableName", 'CHECK', con.conname, 'expression', col."CheckExpression", "SchemaSmith"."CheckPredicate"(con.oid),
             'ALTER TABLE {probe} ADD CHECK (' || col."CheckExpression" || ')',
             'SELECT "SchemaSmith"."CheckPredicate"(oid) FROM pg_catalog.pg_constraint WHERE conrelid = ''pg_temp.schemasmith_probe''::regclass AND contype = ''c'''
        FROM temp_columns col
        JOIN pg_catalog.pg_constraint con
          ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(col."TableSchema") || '.' || "SchemaSmith"."QuoteName"(col."TableName"))
         AND con.conname = 'CK_' || col."TableName" || '_' || col."Name" AND con.contype = 'c'
       WHERE COALESCE(col."CheckExpression", '') != ''
         AND col."CheckExpression" != "SchemaSmith"."CheckPredicate"(con.oid)
         AND NOT "SchemaSmith"."ExpressionMapUnchanged"(col."TableSchema", col."TableName", 'CHECK', con.conname, 'expression', col."CheckExpression", "SchemaSmith"."CheckPredicate"(con.oid))
         AND NOT EXISTS (SELECT 1 FROM temp_expression_map_candidates d
                          WHERE d."ObjectSchema" = col."TableSchema" AND d."ObjectTable" = col."TableName" AND d."ObjectName" = con.conname);

    -- Generated columns, added to the copy under another name: the copy already has the column, as a plain one.
    INSERT INTO temp_expression_map_candidates
      SELECT col."TableSchema", col."TableName", 'COLUMN', col."Name", 'generated', col."GenerationExpression", a.generation_expression,
             'ALTER TABLE {probe} ADD COLUMN schemasmith_probe_column ' || col."DataType" || ' GENERATED ALWAYS AS (' || col."GenerationExpression" || ') STORED',
             'SELECT pg_catalog.pg_get_expr(d.adbin, d.adrelid) FROM pg_catalog.pg_attrdef d JOIN pg_catalog.pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum WHERE d.adrelid = ''pg_temp.schemasmith_probe''::regclass AND a.attname = ''schemasmith_probe_column'''
        FROM temp_columns col
        JOIN information_schema.columns a
          ON a.table_schema = col."TableSchema" AND a.table_name = col."TableName" AND a.column_name = col."Name"
       WHERE COALESCE(col."GenerationExpression", '') != '' AND a.generation_expression IS NOT NULL
         AND col."GenerationExpression" != a.generation_expression
         AND NOT "SchemaSmith"."ExpressionMapUnchanged"(col."TableSchema", col."TableName", 'COLUMN', col."Name", 'generated', col."GenerationExpression", a.generation_expression);
  END IF;

  -- Partial-index filters. The key does not shape the predicate, so the copy's index is keyed on a constant.
  IF to_regclass('pg_temp.temp_indexes') IS NOT NULL THEN
    INSERT INTO temp_expression_map_candidates
      SELECT i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter', i."FilterExpression", PG_GET_EXPR(idx.indpred, idx.indrelid),
             'CREATE INDEX ON {probe} ((1)) WHERE ' || i."FilterExpression",
             'SELECT pg_catalog.pg_get_expr(indpred, indrelid) FROM pg_catalog.pg_index WHERE indrelid = ''pg_temp.schemasmith_probe''::regclass AND indpred IS NOT NULL'
        FROM temp_indexes i
        JOIN pg_catalog.pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(i."TableSchema") || '.' || "SchemaSmith"."QuoteName"(i."TableName"))
        JOIN pg_catalog.pg_class ic ON ic.oid = idx.indexrelid AND ic.relname = i."Name" AND ic.relkind IN ('i', 'I')
       WHERE COALESCE(i."FilterExpression", '') != '' AND idx.indpred IS NOT NULL
         AND i."FilterExpression" != PG_GET_EXPR(idx.indpred, idx.indrelid)
         AND NOT "SchemaSmith"."ExpressionMapUnchanged"(i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter', i."FilterExpression", PG_GET_EXPR(idx.indpred, idx.indrelid));
  END IF;

  FOR r IN SELECT * FROM temp_expression_map_candidates LOOP
    v_rendered := NULL;
    BEGIN
      EXECUTE format('CREATE TEMPORARY TABLE schemasmith_probe (LIKE %I.%I)', r."ObjectSchema", r."ObjectTable");
      EXECUTE replace(r."Render", '{probe}', 'pg_temp.schemasmith_probe');
      EXECUTE r."ReadBack" INTO v_rendered;
      -- Always roll the copy back; the rendering survives in the variable.
      RAISE EXCEPTION USING ERRCODE = 'SSPRB';
    EXCEPTION
      WHEN SQLSTATE 'SSPRB' THEN NULL;
      WHEN OTHERS THEN v_rendered := NULL;
    END;

    -- Byte for byte: the C collation compares bytes whatever the database's collation is.
    CONTINUE WHEN v_rendered IS NULL OR v_rendered COLLATE "C" != r."LiveText" COLLATE "C";

    IF p_WhatIf THEN
      INSERT INTO temp_expression_map_adopt_undo
        SELECT r."ObjectSchema", r."ObjectTable", r."ObjectKind", r."ObjectName", r."Slot", m."Slot" IS NOT NULL,
               m."AuthoredText", m."CanonicalText", m."EngineVersion", m."UpdatedUtc"
          FROM (SELECT 1) one
          LEFT JOIN "SchemaSmith"."ExpressionMap" m
            ON m."ObjectSchema" = r."ObjectSchema" AND m."ObjectTable" = r."ObjectTable" AND m."ObjectKind" = r."ObjectKind"
           AND m."ObjectName" = r."ObjectName" AND m."Slot" = r."Slot"
         WHERE NOT EXISTS (SELECT 1 FROM temp_expression_map_adopt_undo u
                            WHERE u."ObjectSchema" = r."ObjectSchema" AND u."ObjectTable" = r."ObjectTable" AND u."ObjectKind" = r."ObjectKind"
                              AND u."ObjectName" = r."ObjectName" AND u."Slot" = r."Slot");
    END IF;

    INSERT INTO "SchemaSmith"."ExpressionMap" AS em
      ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
       "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
    VALUES (r."ObjectSchema", r."ObjectTable", r."ObjectKind", r."ObjectName", r."Slot", r."AuthoredText", r."LiveText",
            'PostgreSQL', v_version, NULL, now())
    ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
    DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText", "CanonicalText" = EXCLUDED."CanonicalText",
                  "EngineVersion" = EXCLUDED."EngineVersion", "UpdatedUtc" = now();
    v_adopted := v_adopted + 1;
  END LOOP;

  IF v_adopted > 0 THEN
    RAISE NOTICE '  Verified % expression(s) on a scratch copy of their table: the declared text renders to exactly what the database holds, so they are recorded rather than re-applied.', v_adopted;
  END IF;
  TRUNCATE temp_expression_map_candidates;
END;
$$;


--
-- Name: ExpressionMapRecord(boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ExpressionMapRecord"(IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  v_version TEXT := current_setting('server_version');
  v_rebaselined INTEGER := 0;
BEGIN
  IF p_WhatIf THEN
    -- #508: a preview leaves the map as it found it, including what ExpressionMapAdopt verified for the preview.
    IF to_regclass('pg_temp.temp_expression_map_adopt_undo') IS NOT NULL THEN
      DELETE FROM "SchemaSmith"."ExpressionMap" m
       USING temp_expression_map_adopt_undo u
       WHERE u."ObjectSchema" = m."ObjectSchema" AND u."ObjectTable" = m."ObjectTable" AND u."ObjectKind" = m."ObjectKind"
         AND u."ObjectName" = m."ObjectName" AND u."Slot" = m."Slot" AND NOT u."WasPresent";
      UPDATE "SchemaSmith"."ExpressionMap" m
         SET "AuthoredText" = u."AuthoredText", "CanonicalText" = u."CanonicalText", "EngineVersion" = u."EngineVersion", "UpdatedUtc" = u."UpdatedUtc"
        FROM temp_expression_map_adopt_undo u
       WHERE u."ObjectSchema" = m."ObjectSchema" AND u."ObjectTable" = m."ObjectTable" AND u."ObjectKind" = m."ObjectKind"
         AND u."ObjectName" = m."ObjectName" AND u."Slot" = m."Slot" AND u."WasPresent";
      TRUNCATE temp_expression_map_adopt_undo;
    END IF;
    RETURN;
  END IF;
  -- Each source is guarded on its own: an index-only quench builds temp_indexes but no temp_columns or
  -- temp_checks, and a full quench may run with no indexes declared.
  IF to_regclass('pg_temp.temp_columns') IS NULL AND to_regclass('pg_temp.temp_indexes') IS NULL THEN RETURN; END IF;

  CREATE TEMPORARY TABLE IF NOT EXISTS temp_expression_map_declared (
    "ObjectSchema" VARCHAR(256) NOT NULL, "ObjectTable" VARCHAR(256) NOT NULL, "ObjectKind" VARCHAR(32) NOT NULL,
    "ObjectName" VARCHAR(256) NOT NULL, "Slot" VARCHAR(32) NOT NULL,
    "AuthoredText" TEXT NOT NULL, "CanonicalText" TEXT NOT NULL);
  TRUNCATE temp_expression_map_declared;

  IF to_regclass('pg_temp.temp_columns') IS NOT NULL AND to_regclass('pg_temp.temp_checks') IS NOT NULL THEN
  -- Check constraints, table- and column-level. PostgreSQL stores both identically; the column form is
  -- recognised by the CK_<table>_<column> name the create pass gives it.
  INSERT INTO temp_expression_map_declared
    SELECT c."TableSchema", c."TableName", 'CHECK', c."Name", 'expression', c."Expression",
           "SchemaSmith"."CheckPredicate"(con.oid)
      FROM temp_checks c
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName"))
       AND con.conname = c."Name"
       AND con.contype = 'c'
     WHERE COALESCE(c."Expression", '') != '';

  INSERT INTO temp_expression_map_declared
    SELECT col."TableSchema", col."TableName", 'CHECK', con.conname, 'expression', col."CheckExpression",
           "SchemaSmith"."CheckPredicate"(con.oid)
      FROM temp_columns col
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(col."TableSchema") || '.' || "SchemaSmith"."QuoteName"(col."TableName"))
       AND con.conname = 'CK_' || col."TableName" || '_' || col."Name"
       AND con.contype = 'c'
     WHERE COALESCE(col."CheckExpression", '') != ''
       AND NOT EXISTS (SELECT 1 FROM temp_expression_map_declared d
                        WHERE d."ObjectSchema" = col."TableSchema" AND d."ObjectTable" = col."TableName"
                          AND d."ObjectName" = con.conname);

  -- Generated columns: compared raw today, so any non-trivial expression churned on every deploy.
  INSERT INTO temp_expression_map_declared
    SELECT col."TableSchema", col."TableName", 'COLUMN', col."Name", 'generated', col."GenerationExpression",
           COALESCE(a.generation_expression, '')
      FROM temp_columns col
      JOIN information_schema.columns a
        ON a.table_schema = col."TableSchema" AND a.table_name = col."TableName" AND a.column_name = col."Name"
     WHERE COALESCE(col."GenerationExpression", '') != '';
  END IF;

  IF to_regclass('pg_temp.temp_indexes') IS NOT NULL THEN
  -- Partial-index filter expressions.
  INSERT INTO temp_expression_map_declared
    -- Read EXACTLY as BuildExistingIndexesSnapshot reads it -- raw PG_GET_EXPR, no paren stripping. Recording
    -- a differently-normalised form than the comparison uses would make every partial index look changed
    -- forever, which is the defect this whole item exists to remove.
    SELECT i."TableSchema", i."TableName", 'INDEX', i."Name", 'filter', i."FilterExpression",
           COALESCE(PG_GET_EXPR(idx.indpred, idx.indrelid), '')
      FROM temp_indexes i
      -- Bound to the index's OWN table, like every other join here. Matching on relname alone matched a
      -- same-named index in any other schema -- legal in PostgreSQL, ordinary in schema-per-tenant -- which put
      -- two rows on one key and killed the deploy at this INSERT with "ON CONFLICT DO UPDATE command cannot
      -- affect row a second time", after all the DDL had run; and where the declared index did not exist yet it
      -- recorded the FOREIGN index's predicate as this one's baseline. 'I' is a partitioned index.
      JOIN pg_catalog.pg_index idx
        ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(i."TableSchema") || '.' || "SchemaSmith"."QuoteName"(i."TableName"))
      JOIN pg_catalog.pg_class ic
        ON ic.oid = idx.indexrelid AND ic.relname = i."Name" AND ic.relkind IN ('i', 'I')
     WHERE COALESCE(i."FilterExpression", '') != '';
  END IF;

  -- Extended statistics carrying an expression: the whole column list, in the normalised live form the
  -- comparison reads (SchemaSmith.StatisticsLiveColumns).
  IF to_regclass('pg_temp.temp_statistics') IS NOT NULL THEN
    INSERT INTO temp_expression_map_declared
      SELECT ts."TableSchema", ts."TableName", 'STATISTIC', ts."Name", 'columns', ts."StatisticsColumns",
             "SchemaSmith"."StatisticsLiveColumns"(se.oid)
        FROM temp_statistics ts
        JOIN pg_namespace n ON n.nspname = ts."TableSchema"
        JOIN pg_class rel ON rel.relnamespace = n.oid AND rel.relname = ts."TableName"
        JOIN pg_statistic_ext se ON se.stxrelid = rel.oid AND se.stxname = ts."Name"
       WHERE ts."StatisticsColumns" LIKE '%(%';
  END IF;

  -- Row-level security policy expressions, one slot per clause. Raw pg_policies text, as the comparison reads it.
  IF to_regclass('pg_temp.temp_policies') IS NOT NULL THEN
    INSERT INTO temp_expression_map_declared
      SELECT tp."TableSchema", tp."TableName", 'POLICY', tp."Name", 'using', tp."UsingExpression", pol.qual
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
       WHERE NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL AND pol.qual IS NOT NULL;
    INSERT INTO temp_expression_map_declared
      SELECT tp."TableSchema", tp."TableName", 'POLICY', tp."Name", 'check', tp."WithCheckExpression", pol.with_check
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
       WHERE NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL AND pol.with_check IS NOT NULL;
  END IF;

  -- Say so when a re-baseline happens (Paul, 2026-09-08: "re-baseline, and say so in the log -- log the count so
  -- it is visible rather than silent"). A re-baseline is a row whose DECLARATION is unchanged but whose engine
  -- context moved -- an engine upgrade or a compatibility-level change. A row whose declaration also changed was
  -- APPLIED, not re-baselined, and is not counted.
  SELECT COUNT(*) INTO v_rebaselined
    FROM temp_expression_map_declared d
    JOIN "SchemaSmith"."ExpressionMap" m
      ON m."ObjectSchema" = d."ObjectSchema" AND m."ObjectTable" = d."ObjectTable" AND m."ObjectKind" = d."ObjectKind"
     AND m."ObjectName" = d."ObjectName" AND m."Slot" = d."Slot"
   WHERE m."AuthoredText" = d."AuthoredText"
     AND m."EngineVersion" != v_version
     -- A row left by a table dropped outside the deploy and created again in this one recorded nothing the run kept.
     AND NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                      WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'table' AND a."ActionType" = 'created'
                        AND a."ObjectName" = d."ObjectSchema" || '.' || d."ObjectTable");
  IF v_rebaselined > 0 THEN
    RAISE NOTICE '  Re-baselined % recorded expression(s): they were recorded under a different PostgreSQL version, and their stored canonical text is now refreshed for %. No object was changed.', v_rebaselined, v_version;
  END IF;

  INSERT INTO "SchemaSmith"."ExpressionMap" AS em
    ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
     "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
  SELECT d."ObjectSchema", d."ObjectTable", d."ObjectKind", d."ObjectName", d."Slot", d."AuthoredText",
         d."CanonicalText", 'PostgreSQL', v_version, NULL, now()
    FROM temp_expression_map_declared d
  ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
  DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText",
                "CanonicalText" = EXCLUDED."CanonicalText",
                "EngineVersion" = EXCLUDED."EngineVersion",
                "UpdatedUtc" = now()
   WHERE em."AuthoredText" != EXCLUDED."AuthoredText"
      OR em."CanonicalText" != EXCLUDED."CanonicalText"
      OR em."EngineVersion" != EXCLUDED."EngineVersion";

  DROP TABLE IF EXISTS temp_expression_map_declared;
END;
$$;


--
-- Name: ExpressionMapUnchanged(text, text, text, text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ExpressionMapUnchanged"(p_objectschema text, p_objecttable text, p_objectkind text, p_objectname text, p_slot text, p_authored text, p_livecanonical text) RETURNS boolean
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
  v_version TEXT := current_setting('server_version');
  v_authored TEXT;
  v_canonical TEXT;
  v_rowversion TEXT;
BEGIN
  SELECT em."AuthoredText", em."CanonicalText", em."EngineVersion"
    INTO v_authored, v_canonical, v_rowversion
    FROM "SchemaSmith"."ExpressionMap" em
   WHERE em."ObjectSchema" = p_ObjectSchema
     AND em."ObjectTable" = p_ObjectTable
     AND em."ObjectKind" = p_ObjectKind
     AND em."ObjectName" = p_ObjectName
     AND em."Slot" = p_Slot;

  IF v_authored IS NULL THEN RETURN FALSE; END IF;               -- no row: no opinion
  IF v_authored != COALESCE(p_Authored, '') THEN RETURN FALSE; END IF;   -- the declaration changed
  -- ORDER MATTERS. The live object is checked BEFORE the context, because a stale context must never be an
  -- excuse to stop looking at the server. With the two the other way round, an engine version that moved since
  -- the last deploy -- a cumulative update, or on other engines a packaging rebuild -- made this function answer
  -- "unchanged" without reading the live text at all: a hand-edited constraint was left in place, and the
  -- recorder then wrote the DRIFTED text as the new baseline, so the drift became permanent and silent. Checking
  -- the live text first costs one re-apply in the rare case where an engine genuinely re-renders an existing
  -- object's stored text (SQL Server freezes it, so in practice this is PostgreSQL major upgrades), and that
  -- re-apply restores the declared text -- which is the right answer anyway.
  IF v_canonical != COALESCE(p_LiveCanonical, '') THEN RETURN FALSE; END IF;  -- edited out of band
  IF v_rowversion != v_version THEN RETURN TRUE; END IF;         -- stale context: re-baseline, do not re-apply

  RETURN TRUE;
END;
$$;


--
-- Name: FixupIndexOwnership(character varying, boolean, character varying, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."FixupIndexOwnership"(IN p_productname character varying, IN p_whatif boolean DEFAULT false, IN p_templatename character varying DEFAULT ''::character varying, IN p_schemaname character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  -- WhatIf is read-only: ownership bookkeeping is a real mutation, so skip it entirely (#303).
  IF p_WhatIf THEN RETURN; END IF;
  RAISE NOTICE 'Add Missing Index Product Ownership';
  INSERT INTO "SchemaSmith"."ProductOwnership"
    ("Schema", "TableName", "IndexName", "ProductName", template_name)
    SELECT ti."TableSchema", ti."TableName", ti."Name", p_ProductName, p_TemplateName
      FROM temp_indexes ti
      WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                          WHERE po."Schema" = ti."TableSchema"
                            AND po."TableName" = ti."TableName"
                            AND po."IndexName" = ti."Name"
                            AND po.template_name = p_TemplateName);

  -- Per-iteration scope (see FixupTableOwnership for rationale).
  RAISE NOTICE 'Remove Product Ownership for Obsolete Indexes';
  DELETE FROM "SchemaSmith"."ProductOwnership" po
    WHERE "ProductName" = p_ProductName
      AND "IndexName" IS NOT NULL
      AND template_name = p_TemplateName
      AND (p_SchemaName = '' OR po."Schema" = p_SchemaName)
      AND EXISTS (SELECT 1
                    FROM temp_tables t
                    WHERE t."Schema" = po."Schema"
                      AND t."Name" = po."TableName")
      AND NOT EXISTS (SELECT 1
                        FROM temp_indexes i
                        WHERE i."TableSchema" = po."Schema"
                          AND i."TableName" = po."TableName"
                          AND i."Name" = po."IndexName");
END $$;


--
-- Name: FixupMaterializedViewOwnership(character varying, boolean, character varying, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."FixupMaterializedViewOwnership"(IN p_productname character varying, IN p_whatif boolean DEFAULT false, IN p_templatename character varying DEFAULT ''::character varying, IN p_schemaname character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  -- WhatIf is read-only: ownership bookkeeping is a real mutation, so skip it entirely (#303).
  IF p_WhatIf THEN RETURN; END IF;
  RAISE NOTICE 'Add missing Product ownership to materialized views';
  INSERT INTO "SchemaSmith"."ProductOwnership"
    ("Schema", "TableName", "IndexName", "ProductName", template_name)
    SELECT t."Schema", t."Name", NULL, p_ProductName, p_TemplateName
      FROM temp_materialized_views t
      WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                          WHERE po."Schema" = t."Schema"
                            AND po."TableName" = t."Name"
                            AND po."IndexName" IS NULL
                            AND po.template_name = p_TemplateName);

  -- Per-iteration scope (see FixupTableOwnership for rationale).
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
                        FROM temp_tables t
                        WHERE t."Schema" = po."Schema"
                          AND t."Name" = po."TableName");
END $$;


--
-- Name: FixupTableOwnership(character varying, boolean, character varying, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."FixupTableOwnership"(IN p_productname character varying, IN p_whatif boolean DEFAULT false, IN p_templatename character varying DEFAULT ''::character varying, IN p_schemaname character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  -- WhatIf is read-only: ownership bookkeeping is a real mutation, so skip it entirely (#303).
  IF p_WhatIf THEN RETURN; END IF;
  RAISE NOTICE 'Add missing Product ownership to tables';
  -- One-owner-per-object (#270): the unique key is (Schema, TableName, IndexName) NULLS NOT DISTINCT,
  -- so ANY existing owner row for this physical table suppresses the insert regardless of template.
  -- A second template declaring the same table in one database silently coalesces onto the existing
  -- owner row (parity with MySQL INSERT IGNORE on uk_object and SQL Server's single ProductName EP)
  -- rather than hitting a raw unique violation.
  INSERT INTO "SchemaSmith"."ProductOwnership"
    ("Schema", "TableName", "IndexName", "ProductName", template_name, "PreventDrop")
    SELECT t."Schema", t."Name", NULL, p_ProductName, p_TemplateName, COALESCE(t."PreventDrop", FALSE)
      FROM temp_tables t
      WHERE NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
                          WHERE po."Schema" = t."Schema"
                            AND po."TableName" = t."Name"
                            AND po."IndexName" IS NULL);

  RAISE NOTICE 'Refresh PreventDrop marker for tables present in the product';
  UPDATE "SchemaSmith"."ProductOwnership" po
     SET "PreventDrop" = COALESCE(t."PreventDrop", FALSE)
    FROM temp_tables t
   WHERE po."Schema" = t."Schema"
     AND po."TableName" = t."Name"
     AND po."IndexName" IS NULL
     AND po."ProductName" = p_ProductName
     AND po.template_name = p_TemplateName
     AND po."PreventDrop" <> COALESCE(t."PreventDrop", FALSE);

  -- Per-iteration scope: p_SchemaName non-empty restricts the prune to rows in the
  -- iteration's schema so a schema-template iteration cannot delete ownership rows
  -- for other tenants of the same template.
  -- D5: prune ownership by catalog existence, not package presence, so sticky PreventDrop survives absence (#270).
  RAISE NOTICE 'Remove Product Ownership for tables no longer present in the catalog';
  DELETE FROM "SchemaSmith"."ProductOwnership" po
    WHERE "ProductName" = p_ProductName
      AND "IndexName" IS NULL
      AND template_name = p_TemplateName
      AND (p_SchemaName = '' OR po."Schema" = p_SchemaName)
      AND NOT EXISTS (SELECT 1
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = po."Schema"
                          AND c.relname = po."TableName"
                          AND c.relkind IN ('r', 'p'))
      AND NOT EXISTS (SELECT 1
                        FROM pg_matviews mv
                        WHERE mv.schemaname = po."Schema"
                          AND mv.matviewname = po."TableName");
END $$;


--
-- Name: ForeignKeyQuench(boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ForeignKeyQuench"(IN p_whatif boolean DEFAULT false, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT = '';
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

  RAISE NOTICE 'Add Missing Foreign Keys';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing foreign key ' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" || CASE WHEN COALESCE(fk."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(fk."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)'
                         WHEN v."Form" = 'unavailable' THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(fk."TableSchema", fk."TableName", 'foreignKey') || ')'
                         ELSE '' END || ''';' || CHR(10) ||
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
                    CASE WHEN NOT fk."Validated" AND NOT (NOT fk."Enforced" AND "SchemaSmith"."ServerVersionNum"() >= 18) THEN ' NOT VALID'
                         WHEN v."Online" THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    CASE WHEN v."Online" AND p_WhatIf THEN v."Validate" || CHR(10)
                         WHEN v."Online" THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating foreign key ' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name") || ', ' || quote_literal(v."Validate") || ', NULL, NULL);' || CHR(10)
                         ELSE '' END ||
                    CASE WHEN v."Form" IS NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" || ''', ''created'');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''foreignKey'', ''' || fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name" || ''', ''created'', ''' || v."Form" || ''');' END, CHR(10))
    INTO sql_script
    FROM temp_fks fk
    -- Online needs a validation to defer: a key declared not validated, or not enforced, is already the light form.
    CROSS JOIN LATERAL (SELECT f."Form", f."Form" = 'online' AND fk."Validated" AND fk."Enforced" AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(fk."Name") || ';' AS "Validate"
                          FROM (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey') AS "Form") f) v
    WHERE NOT EXISTS (SELECT 1
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                             AND nsp.nspname = fk."TableSchema"
                                             AND rel.relname = fk."TableName"
                        WHERE con.contype = 'f'
                          AND con.conname = fk."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'foreignKey'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'foreignKey', fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey')
        FROM temp_fks fk
        WHERE NOT EXISTS (SELECT 1
                            FROM pg_constraint con
                            JOIN pg_class rel ON rel.oid = con.conrelid
                            JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                 AND nsp.nspname = fk."TableSchema"
                                                 AND rel.relname = fk."TableName"
                            WHERE con.contype = 'f'
                              AND con.conname = fk."Name");
  END IF;
END
$$;


--
-- Name: ForeignKeySetNullColumns(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ForeignKeySetNullColumns"(p_conoid oid) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_result TEXT;
BEGIN
  -- pg_constraint.confdelsetcols is a PostgreSQL 15 column: the subset of a foreign key's columns an
  -- ON DELETE SET NULL (col, ...) sets, in the order declared, or empty for a plain SET NULL. Read via EXECUTE so
  -- the column is referenced only on a server that has it -- a static reference is a plan-time 42703 on an older
  -- one. Keyed on the REAL server version, as IndexNullsNotDistinct is: a physical column-existence question.
  -- Returned as the package writes it: the column names, comma-separated, no spaces; '' when there is none.
  IF p_conoid IS NULL THEN
    RETURN '';
  END IF;
  IF (current_setting('server_version_num')::int / 10000) >= 15 THEN
    EXECUTE 'SELECT STRING_AGG(a.attname, '','' ORDER BY u.idx)
               FROM pg_constraint c
               CROSS JOIN LATERAL UNNEST(c.confdelsetcols) WITH ORDINALITY AS u(element, idx)
               JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = u.element
              WHERE c.oid = $1' INTO v_result USING p_conoid;
    RETURN COALESCE(v_result, '');
  END IF;
  RETURN '';
END $_$;


--
-- Name: FormatJson(json, integer, integer); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."FormatJson"(p_json json, p_indent_size integer DEFAULT 2, p_step integer DEFAULT 0) RETURNS json
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_type TEXT;
    v_text TEXT := '';
    v_indent INTEGER;
    v_key TEXT;
    v_object JSON;
    v_count INTEGER;
BEGIN
    v_indent := COALESCE(p_indent_size, 4);
    p_step := COALESCE(p_step, 0);
    -- Object or array?
    v_type := JSON_TYPEOF(p_json);

    IF v_type = 'object' THEN
        v_text := E'{\n';
        -- Count only the keys that will actually be EMITTED. Counting every key and decrementing before
        -- the null-skip below emits a separator after the last surviving key whenever the keys after it
        -- are all null, producing `{ "a": 1, }` -- not JSON, and the cast at the end of this function
        -- rejects it. Unreachable until a nullable property was added last; correct regardless.
        SELECT COUNT(*) INTO v_count
          FROM (SELECT JSON_OBJECT_KEYS(p_json) AS k) keys
         WHERE (p_json->keys.k)::TEXT != 'null';
        FOR v_key IN (SELECT JSON_OBJECT_KEYS(p_json)) LOOP
                CONTINUE WHEN ((p_json->v_key)::TEXT = 'null');
                v_count := v_count - 1;
                v_text := v_text || REPEAT(' ', v_indent * (p_step + 1))  || TO_JSON(v_key)::TEXT || ': ' || "SchemaSmith"."FormatJson"(p_json->v_key, p_indent_size, p_step + 1);
                IF v_count > 0 THEN
                    v_text := v_text || ',';
                END IF;
                v_text := v_text || E'\n';
            END LOOP;
        v_text := v_text || REPEAT(' ', (v_indent * p_step)) || '}';
    ELSIF v_type = 'array' THEN
        v_text := E'[\n';
        v_count := JSON_ARRAY_LENGTH(p_json) - 1;
        FOR v_object IN (SELECT JSON_ARRAY_ELEMENTS(p_json)) LOOP
                v_text := v_text || REPEAT(' ', v_indent * (p_step + 1))  || "SchemaSmith"."FormatJson"(v_object, p_indent_size, p_step + 1);
                IF v_count > 0 THEN
                    v_text := v_text || ',';
                    v_count := v_count - 1;
                END IF;
                v_text := v_text || E'\n';
            END LOOP;
        v_text := v_text || REPEAT(' ', (v_indent * p_step)) || ']';
    ELSE -- A simple value
        v_text := v_text || p_json::TEXT;
    END IF;

    IF p_step > 0 THEN
        RETURN v_text;
    ELSE
        RETURN v_text::JSON;
    END IF;
END;
$$;


--
-- Name: GenerateDomainTypeJSON(character varying, character varying); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."GenerateDomainTypeJSON"(p_schema character varying, p_name character varying) RETURNS text
    LANGUAGE plpgsql
    AS $_$
DECLARE result_string TEXT;
BEGIN
  -- Extracts one domain type as the declarative package form.
  --
  -- format_type() RATHER THAN typname FOR THE BASE TYPE, because it renders the modifier too --
  -- "character varying(20)", "numeric(10,2)" -- and the modifier is part of the type. The quench compares
  -- the declared DataType against this same expression, so a round-tripped package compares equal instead
  -- of looking like a base-type change on every deploy.
  --
  -- contype = 'c' IS LOAD-BEARING, NOT TIDINESS, and it is a genuine version divergence rather than a
  -- theoretical one. PostgreSQL 17 reports a domain's NOT NULL as a pg_constraint row of its own
  -- (contype = 'n', named <domain>_not_null); PostgreSQL 12 -- the supported floor -- does not. Both were
  -- probed. Without the filter, a domain extracted on 17 would carry a phantom CHECK constraint holding
  -- the text "NOT NULL", which is not a valid predicate anywhere and which PostgreSQL 12 would have no
  -- way to produce. NOT NULL is read from pg_type.typnotnull instead, which both versions report the same.
  --
  -- Constraints are ordered BY NAME rather than by OID: OID order is creation order, which differs between
  -- two servers holding the same logical domain and would make an extraction diff noisy for no reason.
  SELECT "SchemaSmith"."FormatJson"(ROW_TO_JSON(t))
    INTO result_string
    FROM (SELECT n.nspname AS "Schema",
                 ty.typname AS "Name",
                 FORMAT_TYPE(ty.typbasetype, ty.typtypmod) AS "DataType",
                 ty.typnotnull AS "NotNull",
                 PG_GET_EXPR(ty.typdefaultbin, 0) AS "Default",
                 -- Only a collation the domain chose: one inherited from its base type is not part of the declaration.
                 CASE WHEN ty.typcollation IN (0, (SELECT bt.typcollation FROM pg_type bt WHERE bt.oid = ty.typbasetype)) THEN NULL
                                 ELSE (SELECT "SchemaSmith"."ColumnCollation"(cn.nspname, co.collname)
                                         FROM pg_collation co JOIN pg_namespace cn ON cn.oid = co.collnamespace
                                        WHERE co.oid = ty.typcollation) END AS "Collation",
                 COALESCE((SELECT JSON_AGG(JSON_BUILD_OBJECT('Name', c.conname,
                                                             -- pg_get_constraintdef renders "CHECK (expr)";
                                                             -- the package carries the predicate alone, so the
                                                             -- wrapper is stripped back off here.
                                                             'Expression', "SchemaSmith"."StripParenWrapping"(
                                                                 REGEXP_REPLACE(REGEXP_REPLACE(PG_GET_CONSTRAINTDEF(c.oid), '^CHECK\s*', ''), '\s+NOT VALID\s*$', '', 'i')),
                                                             'Validated', CASE WHEN NOT c.convalidated THEN FALSE END)
                                           ORDER BY c.conname)
                             FROM pg_constraint c
                            WHERE c.contypid = ty.oid
                              AND c.contype = 'c'), '[]'::JSON) AS "CheckConstraints",
                 OBJ_DESCRIPTION(ty.oid, 'pg_type') AS "Description"
            FROM pg_type ty
            JOIN pg_namespace n ON n.oid = ty.typnamespace
           WHERE ty.typtype = 'd'
             AND n.nspname = p_Schema
             AND ty.typname = p_Name) t;

  RETURN result_string;
END $_$;


--
-- Name: GenerateEnumTypeJSON(character varying, character varying); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."GenerateEnumTypeJSON"(p_schema character varying, p_name character varying) RETURNS text
    LANGUAGE plpgsql
    AS $$
DECLARE result_string TEXT;
BEGIN
  -- Extracts one enum type as the declarative package form.
  --
  -- ORDER IS THE WHOLE POINT. PostgreSQL sorts and compares enum values by enumsortorder, not
  -- alphabetically, so the ordering below is not presentation -- an extraction that emitted the values in
  -- any other order would produce a package that redeploys a DIFFERENT type from the one it read, and
  -- nothing would report it.
  SELECT "SchemaSmith"."FormatJson"(ROW_TO_JSON(t))
    INTO result_string
    FROM (SELECT n.nspname AS "Schema",
                 ty.typname AS "Name",
                 (SELECT JSON_AGG(e.enumlabel ORDER BY e.enumsortorder)
                    FROM pg_enum e
                   WHERE e.enumtypid = ty.oid) AS "Values",
                 OBJ_DESCRIPTION(ty.oid, 'pg_type') AS "Description"
            FROM pg_type ty
            JOIN pg_namespace n ON n.oid = ty.typnamespace
           WHERE ty.typtype = 'e'
             AND n.nspname = p_Schema
             AND ty.typname = p_Name) t;

  RETURN result_string;
END $$;


--
-- Name: GenerateSequenceJSON(character varying, character varying); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."GenerateSequenceJSON"(p_schema character varying, p_name character varying) RETURNS text
    LANGUAGE plpgsql
    AS $$
DECLARE result_string TEXT;
BEGIN
  -- Extracts one sequence as the declarative package form.
  --
  -- THE CURRENT VALUE IS NOT READ. A sequence's position is data -- which numbers have already been
  -- handed out -- so putting it in the package would mean a later deploy resetting a live sequence and
  -- re-issuing keys that are in use. seqstart is the DECLARED start, which is schema; last_value is not,
  -- and is deliberately absent from this query.
  SELECT "SchemaSmith"."FormatJson"(ROW_TO_JSON(t))
    INTO result_string
    FROM (SELECT n.nspname AS "Schema",
                 c.relname AS "Name",
                 FORMAT_TYPE(q.seqtypid, NULL) AS "DataType",
                 q.seqstart AS "Start",
                 q.seqincrement AS "Increment",
                 q.seqmin AS "MinValue",
                 q.seqmax AS "MaxValue",
                 q.seqcache AS "Cache",
                 q.seqcycle AS "Cycle",
                 -- Only an unlogged sequence says so; a logged one extracts exactly as it always did.
                 CASE WHEN c.relpersistence = 'u' THEN 'Unlogged' END AS "PersistenceType",
                 OBJ_DESCRIPTION(c.oid, 'pg_class') AS "Description"
            FROM pg_sequence q
            JOIN pg_class c ON c.oid = q.seqrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
           WHERE n.nspname = p_Schema
             AND c.relname = p_Name) t;

  RETURN result_string;
END $$;


--
-- Name: GenerateTableJSON(character varying, character varying, character varying); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."GenerateTableJSON"(p_schema character varying, p_table character varying, p_objectorder character varying DEFAULT 'Name'::character varying) RETURNS text
    LANGUAGE plpgsql
    AS $$
DECLARE result_string TEXT;
        skipped_fk RECORD;
        invalid_not_null RECORD;
BEGIN
-- PostgreSQL 18 records a NOT NULL constraint in pg_constraint (contype 'n'), and it can be NOT VALID: the rows are not
-- yet checked. The package carries only the column's Nullable, which deploys SET NOT NULL and fails while a row holds
-- NULL -- the engine telling the truth about data the constraint has not vouched for. Said at extraction, where the
-- package is made. On every earlier version no row has that contype and the loop is empty.
FOR invalid_not_null IN SELECT con.conname, a.attname
                          FROM pg_catalog.pg_constraint con
                          JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = con.conkey[1]
                         WHERE con.conrelid = ("SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Table))::regclass
                           AND con.contype = 'n'
                           AND NOT con.convalidated
                         ORDER BY con.conname LOOP
  RAISE WARNING 'NOT NULL constraint %.%.% on column % is NOT VALID: the package declares the column NOT NULL and the deploy sets it so, which fails while any row holds NULL. Validate the constraint or fix the rows before deploying.',
    p_Schema, p_Table, invalid_not_null.conname, invalid_not_null.attname;
END LOOP;
-- A temporal foreign key (PostgreSQL 18, FOREIGN KEY (..., PERIOD p) REFERENCES ... (..., PERIOD q)) is not modelled:
-- written as a plain key it would deploy as one, which is a different constraint, so it is left out and said so.
-- The warning reaches the SchemaTongs log through the connection's notice channel.
FOR skipped_fk IN SELECT con.conname
                    FROM pg_catalog.pg_constraint con
                   WHERE con.conrelid = ("SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Table))::regclass
                     AND con.contype = 'f'
                     AND "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid)
                   ORDER BY con.conname LOOP
  RAISE WARNING 'Foreign key %.%.% uses PERIOD (a temporal foreign key), which is not modelled: left out of the package rather than written as a plain key.',
    p_Schema, p_Table, skipped_fk.conname;
END LOOP;
SELECT "SchemaSmith"."FormatJson"(ROW_TO_JSON(tbl))
  INTO result_string
  FROM (SELECT t.table_schema AS "Schema",
               t.table_name AS "Name",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT c.column_name AS "Name",
                               -- The same function renders the live type for the drift compare, so the two cannot disagree.
                               -- A column whose default is the nextval of a sequence it owns (pg_depend deptype a) is a serial column; it is
                               -- written as the keyword, which recreates and owns the sequence on deploy, and without the default.
                               CASE WHEN ser.objid IS NOT NULL AND a.attidentity = '' AND c.column_default LIKE 'nextval(%'
                                    THEN CASE c.udt_name WHEN 'int2' THEN 'smallserial' WHEN 'int8' THEN 'bigserial' ELSE 'serial' END
                                    ELSE "SchemaSmith"."ColumnDataType"(c.data_type, c.udt_schema, c.udt_name, c.domain_schema, c.domain_name, c.character_maximum_length, c.numeric_precision, c.numeric_scale, c.datetime_precision, a.atttypid, a.atttypmod) END AS "DataType",
                               CASE WHEN c.is_nullable = 'YES' THEN TRUE ELSE FALSE END AS "Nullable",
                               CASE WHEN ser.objid IS NOT NULL AND a.attidentity = '' AND c.column_default LIKE 'nextval(%' THEN NULL
                                    ELSE "SchemaSmith"."StripParenWrapping"(c.column_default) END AS "Default",
                               "SchemaSmith"."ColumnCollation"(c.collation_schema, c.collation_name) AS "Collation",
                               -- ALWAYS has always carried its START WITH and INCREMENT BY; BY DEFAULT writes options only when
                               -- one differs from the default, so a plain one stays as it was. The rest of a sequence's options
                               -- are written when they are not the default, or a re-deploy would build the default sequence.
                               CASE WHEN a.attidentity = 'd'
                                    THEN 'GENERATED BY DEFAULT AS IDENTITY' ||
                                         CASE WHEN s.seqstart IS NOT NULL
                                                   AND (s.seqincrement <> 1 OR s.seqstart <> CASE WHEN s.seqincrement > 0 THEN s.seqmin ELSE s.seqmax END OR io."Extra" <> '')
                                              THEN '(START WITH ' || s.seqstart || ' INCREMENT BY ' || s.seqincrement || CASE WHEN io."Extra" <> '' THEN ' ' || io."Extra" ELSE '' END || ')'
                                              ELSE ''
                                              END
                                    WHEN a.attidentity = 'a'
                                    THEN 'GENERATED ALWAYS AS IDENTITY' ||
                                         CASE WHEN s.seqstart IS NOT NULL
                                              THEN '(START WITH ' || s.seqstart || ' INCREMENT BY ' || s.seqincrement || CASE WHEN io."Extra" <> '' THEN ' ' || io."Extra" ELSE '' END || ')'
                                              ELSE ''
                                              END
                                    ELSE c.is_generated END AS "Generated",
                               c.generation_expression AS "GenerationExpression",
                               CASE WHEN a.attgenerated = '' OR a.attgenerated = 's' THEN FALSE ELSE TRUE END AS "Virtual",
                               CASE a.attstorage
                                   WHEN 'p' THEN 'PLAIN'
                                   WHEN 'm' THEN 'MAIN'
                                   WHEN 'e' THEN 'EXTERNAL'
                                   WHEN 'x' THEN 'EXTENDED'
                                   ELSE 'DEFAULT' END AS "Storage",
                               "SchemaSmith"."ColumnCompression"(a.attrelid, a.attnum) AS "Compression",
                               COL_DESCRIPTION(a.attrelid, a.attnum) AS "Description"
                          FROM information_schema.columns c
                          JOIN pg_attribute a ON a.attrelid = ("SchemaSmith"."QuoteName"(c.table_schema) || '.' || "SchemaSmith"."QuoteName"(c.table_name))::regclass
                                             AND a.attname = c.column_name
                                             AND NOT a.attisdropped
                          LEFT JOIN pg_depend d ON d.refclassid = 'pg_class'::regclass
                                               AND d.refobjid = a.attrelid
                                               AND d.refobjsubid = a.attnum
                                               AND d.classid = 'pg_class'::regclass
                                               AND d.deptype = 'i' -- Internal dependency, specifically for identity columns
                          LEFT JOIN pg_sequence s ON s.seqrelid = d.objid
                          -- The options that are not the default for the sequence's type and direction.
                          LEFT JOIN LATERAL (SELECT CONCAT_WS(' ',
                                                      CASE WHEN s.seqmin <> CASE WHEN s.seqincrement > 0 THEN 1 ELSE bounds.lo END THEN 'MINVALUE ' || s.seqmin END,
                                                      CASE WHEN s.seqmax <> CASE WHEN s.seqincrement > 0 THEN bounds.hi ELSE -1 END THEN 'MAXVALUE ' || s.seqmax END,
                                                      CASE WHEN s.seqcache <> 1 THEN 'CACHE ' || s.seqcache END,
                                                      CASE WHEN s.seqcycle THEN 'CYCLE' END) AS "Extra"
                                               FROM (SELECT CASE s.seqtypid WHEN 'int2'::regtype THEN -32768 WHEN 'int4'::regtype THEN -2147483648 ELSE -9223372036854775808 END AS lo,
                                                            CASE s.seqtypid WHEN 'int2'::regtype THEN 32767 WHEN 'int4'::regtype THEN 2147483647 ELSE 9223372036854775807 END AS hi) bounds) io ON TRUE
                          -- The sequence a serial column owns: an auto dependency from a sequence to the column. An index
                          -- on the column records the same kind of dependency, so the relkind test is what keeps one row
                          -- per column.
                          LEFT JOIN LATERAL (SELECT sd.objid
                                               FROM pg_depend sd
                                               JOIN pg_class sq ON sq.oid = sd.objid AND sq.relkind = 'S'
                                              WHERE sd.refclassid = 'pg_class'::regclass
                                                AND sd.refobjid = a.attrelid
                                                AND sd.refobjsubid = a.attnum
                                                AND sd.classid = 'pg_class'::regclass
                                                AND sd.deptype = 'a'
                                              LIMIT 1) ser ON TRUE
                          WHERE t.table_schema = c.table_schema
                            AND t.table_name = c.table_name
                          -- Column sequence is a caller choice: 'Name' (default, and what the tool
                          -- writes) or 'Physical', the table's own order. Only the column list honours it --
                          -- indexes and constraints have no ordinal anyone authors toward.
                          ORDER BY CASE WHEN LOWER(p_ObjectOrder) = 'physical' THEN c.ordinal_position END,
                                   CASE WHEN LOWER(p_ObjectOrder) = 'physical' THEN NULL ELSE c.column_name END
                         ) sub) AS "Columns",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT i.relname AS "Name",
                               idx.indisprimary AS "PrimaryKey",
                               idx.indisunique AS "Unique",
                               CASE WHEN con.contype = 'u' THEN TRUE ELSE FALSE END AS "UniqueConstraint",
                               idx.indisclustered AS "Clustered",
                               -- The key list as the engine writes it: a non-default operator class, a differing
                               -- COLLATE and the operator-class parameters stay in the key (IndexKeyForms).
                               "SchemaSmith"."IndexKeyList"(idx.indexrelid) AS "IndexColumns",
                               (SELECT STRING_AGG("SchemaSmith"."ListName"(a.attname), ',' ORDER BY idx)
                                  FROM pg_attribute a
                                  CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
                                  WHERE a.attrelid = idx.indrelid
                                    AND idx > idx.indnkeyatts
                                    AND a.attnum = element) AS "IncludeColumns",
                               CASE WHEN "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid) THEN NULL
                                    ELSE (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid AND i.relkind = 'i') END AS "AccessMethod",
                               "SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)) AS "FilterExpression",
                               -- Only a fill factor someone set is declared; an index without the option is on the
                               -- engine's default for its access method, which is not an authored value and would
                               -- give a hash or SP-GiST index the btree 90 if written.
                               (REGEXP_MATCH(ARRAY_TO_STRING(i.reloptions, ','), 'fillfactor=(\d+)'))[1]::int AS "FillFactor",
                               "SchemaSmith"."IndexNullsNotDistinct"(idx.indexrelid) AS "NullsNotDistinct",
                               "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid) AS "WithoutOverlaps",
                               COALESCE(con.condeferrable, FALSE) AS "Deferrable",
                               COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred",
                               -- reltablespace 0 means "the database default", which is NOT a declared
                               -- placement -- it yields NULL so FormatJson strips the key and an ordinary
                               -- index extracts exactly as it did before this shipped. An index does not
                               -- inherit its table's tablespace, so this is read per index.
                               (SELECT ts.spcname FROM pg_tablespace ts WHERE ts.oid = i.reltablespace) AS "Tablespace",
                               -- Storage parameters (the WITH clause) as an object, minus fillfactor which
                               -- FillFactor above owns. This is what carries a vector index's m /
                               -- ef_construction / lists. JSON_OBJECT_AGG returns NULL for an index with no
                               -- non-fillfactor options, so FormatJson strips the key and an ordinary index
                               -- extracts byte-identically to before this shipped.
                               (SELECT JSON_OBJECT_AGG(SPLIT_PART(opt, '=', 1), SPLIT_PART(opt, '=', 2))
                                  FROM UNNEST(i.reloptions) AS o(opt)
                                 WHERE opt NOT LIKE 'fillfactor=%') AS "StorageParameters",
                               OBJ_DESCRIPTION(i.oid, 'pg_class') AS "Description"
                          FROM pg_index idx
                          JOIN pg_class i ON i.oid = idx.indexrelid
                          LEFT JOIN pg_catalog.pg_constraint con ON con.conrelid = idx.indrelid AND con.conname = i.relname AND con.contype IN ('p', 'u', 'x')
                          WHERE idx.indrelid = ("SchemaSmith"."QuoteName"(t.table_schema) || '.' || "SchemaSmith"."QuoteName"(t.table_name))::regclass
                            AND (con.contype IS NULL OR con.contype IN ('p', 'u'))
                          ORDER BY i.relname) sub) AS "Indexes",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT con.conname AS "Name",
                               (SELECT STRING_AGG("SchemaSmith"."ListName"(a.attname), ',' ORDER BY idx)
                                  FROM pg_attribute a
                                  CROSS JOIN LATERAL UNNEST(con.conkey) WITH ORDINALITY AS u(element, idx)
                                  WHERE a.attrelid = con.conrelid
                                    AND a.attnum = element) AS "Columns",
                               fnsp.nspname AS "RelatedTableSchema",
                               frel.relname AS "RelatedTable",
                               (SELECT STRING_AGG("SchemaSmith"."ListName"(a.attname), ',' ORDER BY idx)
                                  FROM pg_attribute a
                                  CROSS JOIN LATERAL UNNEST(con.confkey) WITH ORDINALITY AS u(element, idx)
                                  WHERE a.attrelid = frel.oid
                                    AND a.attnum = element) AS "RelatedColumns",
                               CASE con.confdeltype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "DeleteAction",
                               NULLIF("SchemaSmith"."ForeignKeySetNullColumns"(con.oid), '') AS "SetNullColumns",
                               CASE con.confupdtype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "UpdateAction",
                               COALESCE(con.condeferrable, FALSE) AS "Deferrable",
                               COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred",
                               -- The state attributes only where they are not the default: an omitted one leaves the constraint as it is.
                               CASE WHEN NOT COALESCE(con.convalidated, TRUE) THEN FALSE END AS "Validated",
                               CASE WHEN NOT "SchemaSmith"."ConstraintEnforced"(con.oid) THEN FALSE END AS "Enforced",
                               CASE con.confmatchtype
                                    WHEN 'f' THEN 'FULL'
                                    WHEN 'p' THEN 'PARTIAL'
                                    WHEN 's' THEN 'SIMPLE'
                                    ELSE 'UNKNOWN'
                                    END AS "MatchType"
                          FROM pg_catalog.pg_constraint con
                          JOIN pg_catalog.pg_class frel ON frel.oid = con.confrelid
                          JOIN pg_catalog.pg_namespace fnsp ON fnsp.oid = frel.relnamespace
                          WHERE con.conrelid = ("SchemaSmith"."QuoteName"(t.table_schema) || '.' || "SchemaSmith"."QuoteName"(t.table_name))::regclass
                            AND con.contype = 'f'
                            AND NOT "SchemaSmith"."ConstraintWithoutOverlaps"(con.oid)
                          ORDER BY con.conname) sub) AS "ForeignKeys",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT con.conname AS "Name",
                               -- pg_get_constraintdef renders the state suffixes after the predicate; they are attributes,
                               -- not expression text, so they are stripped here and read from the catalog flags below.
                               "SchemaSmith"."CheckPredicate"(con.oid) AS "Expression",
                               CASE WHEN NOT COALESCE(con.convalidated, TRUE) THEN FALSE END AS "Validated",
                               CASE WHEN con.connoinherit THEN TRUE END AS "NoInherit",
                               CASE WHEN NOT "SchemaSmith"."ConstraintEnforced"(con.oid) THEN FALSE END AS "Enforced"
                        FROM pg_catalog.pg_constraint con
                          WHERE con.conrelid = ("SchemaSmith"."QuoteName"(t.table_schema) || '.' || "SchemaSmith"."QuoteName"(t.table_name))::regclass
                            AND con.contype = 'c'
                          ORDER BY con.conname) sub) AS "CheckConstraints",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT se.stxname AS "Name",
                               -- Written only when the statistics object lives outside its table's schema.
                               NULLIF(sn.nspname, t.table_schema) AS "Schema",
                               -- The target (13+), only when someone set one: -1 (before 17) and NULL (17+) both mean
                               -- the default. Read through to_jsonb so the column's absence below 13 is a NULL, not a
                               -- plan-time error.
                               NULLIF((to_jsonb(se) ->> 'stxstattarget')::int, -1) AS "StatisticsTarget",
                               -- 'e' is left out: EXPRESSIONS is implied by an expression and CREATE STATISTICS rejects it as a
                               -- kind, so extracting it produced a package that could not be deployed.
                               COALESCE((SELECT STRING_AGG(CASE k WHEN 'd' THEN 'NDISTINCT' WHEN 'f' THEN 'DEPENDENCIES' WHEN 'm' THEN 'MCV' ELSE k::text END, ',')
                                           FROM UNNEST(se.stxkind) AS k WHERE k <> 'e'), '') AS "Kind",
                               COALESCE(ARRAY_TO_STRING(ARRAY_CAT(COALESCE((SELECT ARRAY_AGG("SchemaSmith"."ListName"(a.attname::text))
                                                                              FROM UNNEST(se.stxkeys) WITH ORDINALITY AS t(attnum, ord)
                                                                              JOIN pg_attribute a ON a.attrelid = se.stxrelid AND a.attnum = t.attnum
                                                                              WHERE a.attnum > 0),
                                                                           ARRAY[]::text[]),
                                                                  "SchemaSmith"."StatisticsExpressionColumns"(sn.nspname, se.stxname)), ','), '') AS "StatisticsColumns"
                          FROM pg_statistic_ext se
                          JOIN pg_namespace sn ON sn.oid = se.stxnamespace
                          WHERE se.stxrelid = ("SchemaSmith"."QuoteName"(t.table_schema) || '.' || "SchemaSmith"."QuoteName"(t.table_name))::regclass
                          ORDER BY se.stxname) sub) AS "Statistics",
               (SELECT JSON_AGG(ROW_TO_JSON(sub))
                  FROM (SELECT i.relname AS "Name",
                               (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid AND i.relkind = 'i') AS "AccessMethod",
                               -- Each key as the engine writes it (operator class, COLLATE, parameters; IndexKeyForms)
                               -- paired with its exclusion operator by position.
                               (SELECT JSON_AGG(ROW_TO_JSON(cols))
                                  FROM (SELECT k.item AS "Column", COALESCE(nsp.nspname || '.' || o.oprname, o.oprname) AS "Operator"
                                          FROM UNNEST("SchemaSmith"."IndexKeyItems"(idx.indexrelid)) WITH ORDINALITY AS k(item, idx)
                                          LEFT JOIN LATERAL (SELECT (con.conexclop::oid[])[k.idx] AS opr_oid) co ON TRUE
                                          LEFT JOIN pg_operator o ON o.oid = co.opr_oid
                                          LEFT JOIN pg_namespace nsp ON nsp.oid = o.oprnamespace AND nsp.nspname != 'pg_catalog'
                                          ORDER BY k.idx) cols) AS "ExcludeColumns",
                               "SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)) AS "FilterExpression",
                               COALESCE(con.condeferrable, FALSE) AS "Deferrable",
                               COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred",
                               -- The backing index's extras, as an index's: covering columns, every storage parameter
                               -- (fillfactor included, there being no FillFactor property here), and a placement only
                               -- when it is not the database default.
                               (SELECT STRING_AGG("SchemaSmith"."ListName"(a.attname), ',' ORDER BY u.idx)
                                  FROM pg_attribute a
                                  CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
                                  WHERE a.attrelid = idx.indrelid
                                    AND u.idx > idx.indnkeyatts
                                    AND a.attnum = u.element) AS "IncludeColumns",
                               (SELECT JSON_OBJECT_AGG(SPLIT_PART(opt, '=', 1), SPLIT_PART(opt, '=', 2))
                                  FROM UNNEST(i.reloptions) AS o(opt)) AS "StorageParameters",
                               (SELECT its.spcname FROM pg_tablespace its WHERE its.oid = i.reltablespace AND i.reltablespace <> 0) AS "Tablespace"
                          FROM pg_index idx
                          JOIN pg_class i ON i.oid = idx.indexrelid
                          JOIN pg_catalog.pg_constraint con ON con.conrelid = idx.indrelid AND con.conname = i.relname AND con.contype = 'x'
                          WHERE idx.indrelid = ("SchemaSmith"."QuoteName"(t.table_schema) || '.' || "SchemaSmith"."QuoteName"(t.table_name))::regclass
                          ORDER BY i.relname) sub) AS "ExcludeConstraints",
               -- Row-level security policies (#rls). Emitted only when the table has any, so no existing
               -- package gains an empty "Policies": [] on every table. pg_policies exposes the normalised
               -- USING / WITH CHECK text, which is what a re-deploy compares against.
               (SELECT JSON_AGG(sub ORDER BY sub."Name")
                  FROM (SELECT pol.policyname AS "Name",
                               pol.permissive AS "Permissive",
                               pol.cmd AS "Command",
                               ARRAY_TO_STRING(pol.roles, ',') AS "Roles",
                               COALESCE(pol.qual, '') AS "UsingExpression",
                               COALESCE(pol.with_check, '') AS "WithCheckExpression"
                          FROM pg_policies pol
                          WHERE pol.schemaname = t.table_schema
                            AND pol.tablename = t.table_name) sub) AS "Policies",
               rls.relrowsecurity AS "RowLevelSecurity",
               rls.relforcerowsecurity AS "ForceRowLevelSecurity",
               -- Emit the sticky drop-protection marker first-class (only when set true; FormatJson strips the null key
               -- for unprotected tables). Read from the ProductOwnership table-level row by schema+table. #270
               CASE WHEN COALESCE((SELECT po."PreventDrop"
                                     FROM "SchemaSmith"."ProductOwnership" po
                                     WHERE po."Schema" = t.table_schema
                                       AND po."TableName" = t.table_name
                                       AND po."IndexName" IS NULL), FALSE)
                    THEN TRUE END AS "PreventDrop",
               am.amname AS "AccessMethod",
               CASE rls.relpersistence WHEN 'p' THEN 'Logged' WHEN 'u' THEN 'Unlogged' WHEN 't' THEN 'Temporary' END AS "PersistenceType",
               COALESCE((SELECT SPLIT_PART(opt, '=', 2)
                           FROM UNNEST(rls.reloptions) AS opts(opt)
                           WHERE opt LIKE 'fillfactor=%'), '100')::INT2 AS "FillFactor",
               -- 'd' (the default) deliberately yields NULL so FormatJson strips the key: a table that
               -- never touched replica identity extracts exactly as it did before this shipped. #407
               CASE rls.relreplident WHEN 'f' THEN 'FULL' WHEN 'n' THEN 'NOTHING' WHEN 'i' THEN 'INDEX' END AS "ReplicaIdentity",
               CASE WHEN rls.relreplident = 'i'
                    THEN (SELECT ic.relname
                            FROM pg_index ix
                            JOIN pg_class ic ON ic.oid = ix.indexrelid
                           WHERE ix.indrelid = rls.oid
                             AND ix.indisreplident)
                    END AS "ReplicaIdentityIndex",
               -- Same 0-means-default rule as the index block above. Closes the asymmetry with
               -- materialized views, which have carried Tablespace since they shipped.
               (SELECT ts.spcname FROM pg_tablespace ts WHERE ts.oid = rls.reltablespace) AS "Tablespace",
               OBJ_DESCRIPTION(rls.oid, 'pg_class') AS "Description"
          FROM information_schema.tables t
          JOIN pg_class rls ON rls.relname = t.table_name
                           AND rls.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t.table_schema)
                           AND rls.relkind = 'r'
          JOIN pg_am am ON rls.relam = am.oid
          WHERE t.table_type = 'BASE TABLE'
            AND t.table_schema NOT IN ('pg_catalog', 'information_schema', 'pg_toast', 'SchemaSmith')
            AND p_Schema = t.table_schema
            AND p_Table = t.table_name) tbl;

RETURN result_string;
END $$;


--
-- Name: IdentityOptionChanges(text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IdentityOptionChanges"(p_generated text, p_schema text, p_table text, p_column text) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_opts TEXT := UPPER(COALESCE(SUBSTRING(p_Generated FROM '\((.*)\)\s*$'), ''));
  v_rel REGCLASS;
  v_seq pg_catalog.pg_sequence%ROWTYPE;
  v_val TEXT;
  v_out TEXT := '';
BEGIN
  IF v_opts = '' THEN RETURN ''; END IF;
  v_rel := to_regclass(QUOTE_IDENT(p_Schema) || '.' || QUOTE_IDENT(p_Table));
  IF v_rel IS NULL OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                                   WHERE attrelid = v_rel AND attname = p_Column AND attnum > 0 AND NOT attisdropped) THEN
    RETURN '';
  END IF;
  SELECT * INTO v_seq FROM pg_catalog.pg_sequence WHERE seqrelid = pg_get_serial_sequence(v_rel::TEXT, p_Column)::REGCLASS;
  IF NOT FOUND THEN RETURN ''; END IF;

  v_val := SUBSTRING(v_opts FROM 'START\s+(?:WITH\s+)?(-?\d+)');
  IF v_val IS NOT NULL AND v_val::BIGINT <> v_seq.seqstart THEN v_out := v_out || ' SET START WITH ' || v_val; END IF;
  v_val := SUBSTRING(v_opts FROM 'INCREMENT\s+(?:BY\s+)?(-?\d+)');
  IF v_val IS NOT NULL AND v_val::BIGINT <> v_seq.seqincrement THEN v_out := v_out || ' SET INCREMENT BY ' || v_val; END IF;
  v_val := SUBSTRING(v_opts FROM '(?<!NO\s)MINVALUE\s+(-?\d+)');
  IF v_val IS NOT NULL AND v_val::BIGINT <> v_seq.seqmin THEN v_out := v_out || ' SET MINVALUE ' || v_val; END IF;
  v_val := SUBSTRING(v_opts FROM '(?<!NO\s)MAXVALUE\s+(-?\d+)');
  IF v_val IS NOT NULL AND v_val::BIGINT <> v_seq.seqmax THEN v_out := v_out || ' SET MAXVALUE ' || v_val; END IF;
  v_val := SUBSTRING(v_opts FROM 'CACHE\s+(\d+)');
  IF v_val IS NOT NULL AND v_val::BIGINT <> v_seq.seqcache THEN v_out := v_out || ' SET CACHE ' || v_val; END IF;
  IF v_opts ~ '(^|\s)NO\s+CYCLE(\s|$)' THEN
    IF v_seq.seqcycle THEN v_out := v_out || ' SET NO CYCLE'; END IF;
  ELSIF v_opts ~ '(^|\s)CYCLE(\s|$)' AND NOT v_seq.seqcycle THEN
    v_out := v_out || ' SET CYCLE';
  END IF;
  RETURN v_out;
END;
$_$;


--
-- Name: IndexFillFactorDefault(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexFillFactorDefault"(p_access_method text) RETURNS smallint
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE p_access_method
           WHEN 'btree' THEN 90
           WHEN 'hash' THEN 75
           WHEN 'gist' THEN 90
           WHEN 'spgist' THEN 80
         END::INT2
$$;


--
-- Name: IndexKeyCanonical(text, boolean); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexKeyCanonical"(p_item text, p_quote boolean) RETURNS text
    LANGUAGE plpgsql IMMUTABLE
    AS $$
DECLARE
  parts TEXT[] := "SchemaSmith"."IndexKeyParts"(p_item);
  expr TEXT := parts[1];
  coll TEXT := parts[2];
  opclass TEXT := parts[3];
  params TEXT := parts[4];
  mods TEXT := parts[5];
  rendered TEXT;
BEGIN
  IF expr = '' THEN RETURN ''; END IF;
  IF expr NOT LIKE '%(%' THEN
    -- A plain identifier, bare or quoted: both sides unwrap it the same way, so a quote inside the name compares equal.
    expr := "SchemaSmith"."BareName"(expr);
    IF p_quote THEN expr := "SchemaSmith"."QuoteName"(expr); END IF;
  END IF;
  rendered := expr;
  IF coll <> '' THEN
    rendered := rendered || ' COLLATE ' || CASE WHEN coll LIKE '%.%' THEN coll ELSE "SchemaSmith"."QuoteName"("SchemaSmith"."BareName"(coll)) END;
  END IF;
  IF opclass <> '' THEN
    rendered := rendered || ' ' || opclass;
    IF params <> '' THEN
      -- (name = 'value', ...) in any spelling becomes (name=value,...), the one form both sides agree on.
      rendered := rendered || ' (' || (SELECT STRING_AGG(TRIM(SPLIT_PART(kv, '=', 1)) || '=' || TRIM(BOTH '''' FROM TRIM(SPLIT_PART(kv, '=', 2))), ',' ORDER BY ord)
                                         FROM UNNEST(STRING_TO_ARRAY(SUBSTR(params, 2, CHAR_LENGTH(params) - 2), ',')) WITH ORDINALITY AS u(kv, ord)) || ')';
    END IF;
  END IF;
  -- Defaults the catalog does not record, so the live side never shows them.
  mods := CASE mods
            WHEN 'ASC' THEN ''
            WHEN 'NULLS LAST' THEN ''
            WHEN 'ASC NULLS LAST' THEN ''
            WHEN 'ASC NULLS FIRST' THEN 'NULLS FIRST'
            WHEN 'DESC NULLS FIRST' THEN 'DESC'
            ELSE mods END;
  IF mods <> '' THEN rendered := rendered || ' ' || mods; END IF;
  RETURN rendered;
END $$;


--
-- Name: IndexKeyDeclared(text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexKeyDeclared"(p_schema text, p_table text, p_access_method text, p_item text) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
  parts TEXT[] := "SchemaSmith"."IndexKeyParts"(p_item);
  rel REGCLASS := to_regclass("SchemaSmith"."QuoteName"(p_schema) || '.' || "SchemaSmith"."QuoteName"(p_table));
  col_type OID;
  col_coll TEXT;
  item TEXT := p_item;
  is_default BOOLEAN;
BEGIN
  IF parts[1] = '' OR parts[1] LIKE '%(%' OR rel IS NULL THEN
    RETURN "SchemaSmith"."IndexKeyCanonical"(item, FALSE);
  END IF;
  SELECT a.atttypid, c.collname INTO col_type, col_coll
    FROM pg_attribute a
    LEFT JOIN pg_collation c ON c.oid = a.attcollation
   WHERE a.attrelid = rel AND a.attname = "SchemaSmith"."BareName"(parts[1]);
  IF col_type IS NULL THEN
    RETURN "SchemaSmith"."IndexKeyCanonical"(item, FALSE);
  END IF;
  IF parts[3] <> '' AND parts[4] = '' THEN
    SELECT oc.opcdefault INTO is_default
      FROM pg_opclass oc
      JOIN pg_am am ON am.oid = oc.opcmethod
     WHERE am.amname = COALESCE(NULLIF(p_access_method, ''), 'btree')
       AND oc.opcname = TRIM(BOTH '"' FROM SPLIT_PART(parts[3], '.', CASE WHEN parts[3] LIKE '%.%' THEN 2 ELSE 1 END))
       AND oc.opcintype = col_type;
    IF COALESCE(is_default, FALSE) THEN parts[3] := ''; END IF;
  END IF;
  IF parts[2] <> '' AND "SchemaSmith"."BareName"(parts[2]) = COALESCE(col_coll, '') THEN
    parts[2] := '';
  END IF;
  item := parts[1] || CASE WHEN parts[2] <> '' THEN ' COLLATE ' || parts[2] ELSE '' END
                   || CASE WHEN parts[3] <> '' THEN ' ' || parts[3] ELSE '' END
                   || CASE WHEN parts[4] <> '' THEN ' ' || parts[4] ELSE '' END
                   || CASE WHEN parts[5] <> '' THEN ' ' || parts[5] ELSE '' END;
  RETURN "SchemaSmith"."IndexKeyCanonical"(item, FALSE);
END $$;


--
-- Name: IndexKeyItems(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexKeyItems"(p_indexrelid oid) RETURNS text[]
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
  def TEXT := pg_get_indexdef(p_indexrelid);
  start_at INT;
  i INT;
  len INT;
  ch TEXT;
  depth INT := 0;
  in_double BOOLEAN := FALSE;
  in_single BOOLEAN := FALSE;
  keys TEXT;
  nkeys INT := (SELECT indnkeyatts FROM pg_index WHERE indexrelid = p_indexrelid);
BEGIN
  IF def IS NULL THEN RETURN ARRAY[]::TEXT[]; END IF;
  -- The key list is the parenthesised group after USING <method>; INCLUDE, WITH, WHERE and TABLESPACE follow it.
  start_at := POSITION(' USING ' IN def);
  IF start_at = 0 THEN RETURN ARRAY[]::TEXT[]; END IF;
  i := start_at + 7;
  len := CHAR_LENGTH(def);
  WHILE i <= len AND SUBSTR(def, i, 1) <> '(' LOOP i := i + 1; END LOOP;
  start_at := i + 1;
  i := start_at;
  depth := 1;
  WHILE i <= len LOOP
    ch := SUBSTR(def, i, 1);
    IF in_double THEN
      IF ch = '"' THEN in_double := FALSE; END IF;
    ELSIF in_single THEN
      IF ch = '''' THEN in_single := FALSE; END IF;
    ELSIF ch = '"' THEN in_double := TRUE;
    ELSIF ch = '''' THEN in_single := TRUE;
    ELSIF ch = '(' THEN depth := depth + 1;
    ELSIF ch = ')' THEN
      depth := depth - 1;
      EXIT WHEN depth = 0;
    END IF;
    i := i + 1;
  END LOOP;
  keys := SUBSTR(def, start_at, i - start_at);
  -- Only the key columns: an INCLUDE list is rendered separately by the engine, so the group holds keys alone.
  RETURN (SELECT COALESCE(ARRAY_AGG("SchemaSmith"."IndexKeyCanonical"(item, FALSE) ORDER BY ord), ARRAY[]::TEXT[])
            FROM UNNEST("SchemaSmith"."SplitTopLevelList"(keys)) WITH ORDINALITY AS u(item, ord)
           WHERE ord <= nkeys);
END $$;


--
-- Name: IndexKeyList(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexKeyList"(p_indexrelid oid) RETURNS text
    LANGUAGE sql STABLE
    AS $$
  SELECT ARRAY_TO_STRING("SchemaSmith"."IndexKeyItems"(p_indexrelid), ',')
$$;


--
-- Name: IndexKeyParts(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexKeyParts"(p_item text) RETURNS text[]
    LANGUAGE plpgsql IMMUTABLE
    AS $_$
DECLARE
  s TEXT := TRIM(COALESCE(p_item, ''));
  len INT;
  i INT := 1;
  ch TEXT;
  depth INT := 0;
  in_double BOOLEAN := FALSE;
  in_single BOOLEAN := FALSE;
  expr TEXT;
  rest TEXT;
  token TEXT;
  mods TEXT := '';
  coll TEXT := '';
  opclass TEXT := '';
  params TEXT := '';
  m TEXT[];
BEGIN
  IF s = '' THEN RETURN ARRAY['', '', '', '', '']; END IF;

  -- The expression runs to the first space outside quotes and parentheses: a quoted identifier, a bare one, or an
  -- expression such as lower(name) or (a + b).
  len := CHAR_LENGTH(s);
  WHILE i <= len LOOP
    ch := SUBSTR(s, i, 1);
    IF in_double THEN
      IF ch = '"' THEN in_double := FALSE; END IF;
    ELSIF in_single THEN
      IF ch = '''' THEN in_single := FALSE; END IF;
    ELSIF ch = '"' THEN in_double := TRUE;
    ELSIF ch = '''' THEN in_single := TRUE;
    ELSIF ch = '(' THEN depth := depth + 1;
    ELSIF ch = ')' THEN depth := depth - 1;
    ELSIF ch = ' ' AND depth = 0 THEN EXIT;
    END IF;
    i := i + 1;
  END LOOP;
  expr := SUBSTR(s, 1, i - 1);
  rest := TRIM(SUBSTR(s, i));

  -- Order modifiers come last; peel them off the end in either spelling.
  LOOP
    EXIT WHEN rest = '' OR NOT (rest ~* '(^|\s)(NULLS\s+FIRST|NULLS\s+LAST|ASC|DESC|WITHOUT\s+OVERLAPS)\s*$');
    token := UPPER(REGEXP_REPLACE(TRIM(SUBSTRING(rest FROM '(?i)(NULLS\s+FIRST|NULLS\s+LAST|ASC|DESC|WITHOUT\s+OVERLAPS)\s*$')), '\s+', ' ', 'g'));
    rest := RTRIM(REGEXP_REPLACE(rest, '(?i)\s*(NULLS\s+FIRST|NULLS\s+LAST|ASC|DESC|WITHOUT\s+OVERLAPS)\s*$', ''));
    mods := CASE WHEN mods = '' THEN token ELSE token || ' ' || mods END;
  END LOOP;

  -- Then an optional COLLATE, then an optional operator class with optional parameters.
  m := REGEXP_MATCH(rest, '^COLLATE\s+("(?:[^"]|"")+"|[A-Za-z_][A-Za-z0-9_$]*(?:\."?[A-Za-z_][A-Za-z0-9_$]*"?)?)\s*(.*)$', 'i');
  IF m IS NOT NULL THEN
    coll := m[1];
    rest := TRIM(m[2]);
  END IF;
  m := REGEXP_MATCH(rest, '^([A-Za-z_][A-Za-z0-9_$]*(?:\."?[A-Za-z_][A-Za-z0-9_$]*"?)?)\s*(\(.*\))?\s*$');
  IF m IS NOT NULL THEN
    opclass := m[1];
    params := COALESCE(m[2], '');
    rest := '';
  END IF;
  -- Anything still unread is kept with the expression rather than lost.
  IF rest <> '' THEN expr := expr || ' ' || rest; END IF;

  RETURN ARRAY[expr, coll, opclass, params, mods];
END $_$;


--
-- Name: IndexNullsNotDistinct(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexNullsNotDistinct"(p_indexrelid oid) RETURNS boolean
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_result BOOLEAN;
BEGIN
  -- pg_index.indnullsnotdistinct is a PostgreSQL 15 column; below 15 the property does not exist and
  -- is always false. It is read via EXECUTE so the column is referenced only at runtime on a server
  -- that actually has it — a static reference is a plan-time 42703 on an older server, even from
  -- SchemaTongs extraction. Keyed on the REAL server version (a physical column-existence question),
  -- not the override-aware ServerVersionNum().
  IF (current_setting('server_version_num')::int / 10000) >= 15 THEN
    EXECUTE 'SELECT indnullsnotdistinct FROM pg_index WHERE indexrelid = $1' INTO v_result USING p_indexrelid;
    RETURN COALESCE(v_result, FALSE);
  END IF;
  RETURN FALSE;
END $_$;


--
-- Name: IndexOnlyQuench(character varying, text, boolean, boolean, boolean, boolean, boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."IndexOnlyQuench"(IN p_productname character varying, IN p_tabledefinitions text, IN p_whatif boolean DEFAULT false, IN p_dropunknownindexes boolean DEFAULT false, IN p_dropindexesremovedfromproduct boolean DEFAULT true, IN p_updatefillfactor boolean DEFAULT true, IN p_capturewoulddrop boolean DEFAULT false, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  table_json TEXT = CASE WHEN LEFT(p_TableDefinitions, 1) = '[' THEN p_TableDefinitions ELSE '[' || p_TableDefinitions || ']' END;
  sql_script TEXT = '';
  missing_tablespaces TEXT;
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
    SELECT elem ->> 'Schema' AS "Schema",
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
           COALESCE(UPPER(elem ->> 'ReplicaIdentity'), '') AS "ReplicaIdentity",
           COALESCE(elem ->> 'ReplicaIdentityIndex', '') AS "ReplicaIdentityIndex",
           CASE WHEN p_UpdateFillFactor THEN true ELSE COALESCE((elem ->> 'UpdateFillFactor')::BOOLEAN, false) END AS "UpdateFillFactor",
           (elem ->> 'DropIndexesRemovedFromProduct')::BOOLEAN AS "DropIndexesRemovedFromProduct",
           UPPER(NULLIF(TRIM(elem ->> 'OnlineApply'), '')) AS "OnlineApply"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem;

    SELECT STRING_AGG('DELETE FROM temp_tables WHERE "Schema" = ''' || "Schema" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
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
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Indexes')::JSON) AS celem(value);

    UPDATE temp_indexes -- Table-level setting overrides index-level setting when true
       SET "UpdateFillFactor" = true
       WHERE NOT "UpdateFillFactor"
         AND EXISTS (SELECT * 
                       FROM temp_tables t 
                       WHERE t."Schema" = "TableSchema"
                         AND t."Name" = "TableName"
                         AND t."UpdateFillFactor" = true);

    SELECT STRING_AGG('DELETE FROM temp_indexes WHERE "TableSchema" = ''' || "TableSchema" || ''' AND "TableName" = ''' || "TableName" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_indexes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
    -- DDL, naming what declares it, as SQL Server refuses a missing partition scheme or filegroup.
    missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                              FROM (SELECT 'index ' || i."TableSchema" || '.' || i."TableName" || '.' || i."Name" AS what, i."Tablespace" AS ts
                                  FROM temp_indexes i JOIN temp_tables t ON t."Schema" = i."TableSchema" AND t."Name" = i."TableName") d
                             WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname IN (d.ts, LOWER(d.ts))));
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
    SELECT elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           NULLIF(celem ->> 'Schema', '') AS "StatisticsSchema",
           -- NULL when the package says nothing: the target is then unmanaged (13+; policy-gated below).
           (celem ->> 'StatisticsTarget')::INT AS "StatisticsTarget",
           COALESCE(celem ->> 'Kind', '') AS "Kind",
           COALESCE(celem ->> 'StatisticsColumns', '') AS "StatisticsColumns",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Statistics')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_statistics WHERE "TableSchema" = ''' || "TableSchema" || ''' AND "TableName" = ''' || "TableName" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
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
                         AND "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") = ei."IndexColumns"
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
                            AND i."Name" = ei."IndexName");
    SELECT STRING_AGG('RAISE NOTICE ''  Renaming ' || CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'Constraint' ELSE 'Index' END || ' ' || rn."TableSchema" || '.' || rn."TableName" || '.' || rn."OldName" || ' to ' || rn."NewName" || ''';' || CHR(10) ||
                      CASE WHEN NOT (rn."PrimaryKey" OR rn."UniqueConstraint")
                           THEN 'ALTER INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';'
                           ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."TableName") || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(rn."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';' END, CHR(10))
      INTO sql_script
      FROM temp_index_renames rn;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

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
            AND (NOT EXISTS (SELECT 1 -- Unknown Index (minus the p_DropUnknownIndexes gate)
                              FROM temp_indexes i
                              WHERE i."TableSchema" = ei."TableSchema"
                                AND i."TableName" = ei."TableName"
                                AND i."Name" = ei."IndexName")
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
        JOIN pg_class ic ON ic.relnamespace = icn.oid AND ic.relname = ti."IndexName" AND ic.relkind = 'i'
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
                           THEN 'RAISE NOTICE ''  Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' (online, after this pass)'';' || CHR(10) ||
                                CASE WHEN p_WhatIf THEN d."Statement" || CHR(10) || d."Audit"
                                     ELSE 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' concurrently') || ', ' ||
                                          quote_literal(d."Statement") || ', NULL, ' || quote_literal(d."Audit") || ');' END
                           ELSE 'RAISE NOTICE ''  Dropping ' || CASE WHEN "IsConstraint" THEN 'Constraint' ELSE 'Index' END || ' ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''';' || CHR(10) ||
                                CASE WHEN "IsConstraint"
                                     THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."IndexName") || ' CASCADE;'
                                     ELSE 'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' END || CHR(10) ||
                                'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END || ''', ''' ||
                                ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''', ''dropped'');'
                      END, CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      CROSS JOIN LATERAL (SELECT 'DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' AS "Statement",
                                 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''index'', ''' ||
                                 ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''', ''dropped'', ''online'');' AS "Audit") d;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

    -- Every drop has run, so a declared index or key missing now is one this deploy builds.
    CALL "SchemaSmith"."RefuseUnmetOnlineRequire"(p_OnlineApply, p_WhatIf, TRUE);

    RAISE NOTICE 'Fixup Any Modified Index Fill Factors';
    SELECT STRING_AGG('RAISE NOTICE ''  Modify Fillfactor for ' || ti."TableSchema" || '.' || ti."Name" || ''';' || CHR(10) ||
                      'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' SET (fillfactor = ' || ti."FillFactor" || ');', CHR(10))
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
        -- Positive gate on AMs verified to accept fillfactor (see the CREATE-path comment below) —
        -- an extension AM that rejects the option never reaches an ALTER INDEX SET here either.
        AND COALESCE(ti."AccessMethod", 'btree') IN ('btree', 'gist', 'hash', 'spgist');
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Add Missing Indexes'; -- Includes Primary Keys and Unique Constraints
    SELECT STRING_AGG('RAISE NOTICE ''  Add missing ' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'Constraint ' ELSE 'Index ' END || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || CASE WHEN COALESCE(ti."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ti."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE f."Form" WHEN 'online' THEN ' (online, after this pass)'
                                  WHEN 'unavailable' THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(ti."TableSchema", ti."TableName", k."Kind") || ')'
                                  ELSE '' END || ''';' || CHR(10) ||
                    CASE WHEN f."Form" = 'online' AND NOT p_WhatIf
                         THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Building ' || CASE WHEN k."Kind" = 'index' THEN 'Index ' ELSE 'Constraint ' END || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ' concurrently') || ', ' ||
                              quote_literal(o."Statement") || ', ' || quote_literal("SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name")) || ', ' ||
                              quote_literal(o."FollowUp") || ');'
                         WHEN f."Form" = 'online' THEN o."Statement" || CHR(10) || o."FollowUp"
                         ELSE x."Statement" || CHR(10) ||
                              CASE WHEN f."Form" IS NULL
                                   THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'');'
                                   ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'', ''' || f."Form" || ''');' END
                    END, CHR(10))
      INTO sql_script
      FROM temp_indexes ti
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
                               CASE WHEN k."Kind" = 'index' THEN 'index' ELSE 'constraint' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'', ''online'');' AS "FollowUp") o
      WHERE NOT EXISTS (SELECT *
                          FROM pg_index idx
                          JOIN pg_class tc ON tc.oid = idx.indrelid
                                          AND tc.relkind = 'r'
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
    SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                      "SchemaSmith"."AfterOnlineBuild"(t."Schema", new_clust."NewCluster", 'Clustering ' || t."Schema" || '.' || t."Name" || ' on ' || new_clust."NewCluster",
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                        CASE WHEN new_clust."NewCluster" IS NOT NULL
                             THEN 'CLUSTER ON ' || "SchemaSmith"."QuoteName"("NewCluster")
                             ELSE 'SET WITHOUT CLUSTER' END || ';'), CHR(10))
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
             "SchemaSmith"."NormalizeStatisticsKind"((SELECT STRING_AGG(CASE k WHEN 'd' THEN 'NDISTINCT' WHEN 'f' THEN 'DEPENDENCIES' WHEN 'm' THEN 'MCV' ELSE NULL END, ',')
                                                       FROM UNNEST(se.stxkind) AS k)) AS "Kind",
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
    SELECT STRING_AGG('RAISE NOTICE ''  Statistics ' || es."TableSchema" || '.' || es."StatisticsName" || ' modified'';' || CHR(10) ||
                      'DROP STATISTICS IF EXISTS ' || "SchemaSmith"."QuoteName"(es."StatisticsSchema") || '.' || "SchemaSmith"."QuoteName"(es."StatisticsName") || ' CASCADE;', CHR(10))
      INTO sql_script
      FROM temp_existing_statistics es
      JOIN temp_statistics ts ON ts."TableSchema" = es."TableSchema"
                             AND ts."TableName" = es."TableName"
                             AND ts."Name" = es."StatisticsName"
     WHERE es."Kind" != "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
        OR es."StatisticsColumns" != "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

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
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing statistics ' || ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name" || CASE WHEN COALESCE(ts."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ts."VariantName", '''', '''''') || ')' ELSE '' END || ''';' || CHR(10) ||
                    'CREATE STATISTICS ' || "SchemaSmith"."QuoteName"(COALESCE(ts."StatisticsSchema", ts."TableSchema")) || '.' || "SchemaSmith"."QuoteName"(ts."Name") ||
                    -- EXPRESSIONS is not a kind CREATE STATISTICS accepts; an extracted package carries it.
                    "SchemaSmith"."StatisticsKindClause"(ts."Kind") ||
                    ' ON ' || "SchemaSmith"."QuoteIndexColumnList"(ts."StatisticsColumns") ||
                    ' FROM ' || "SchemaSmith"."QuoteName"(ts."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ts."TableName") || ';', CHR(10))
    INTO sql_script
    FROM temp_statistics ts
    WHERE NOT EXISTS (SELECT 1
                        FROM pg_statistic_ext ste
                        JOIN pg_class rel ON rel.oid = ste.stxrelid
                        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                                             AND nsp.nspname = ts."TableSchema"
                                             AND rel.relname = ts."TableName"
                        WHERE ste.stxname = ts."Name")
      AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  CALL "SchemaSmith"."StatisticsTargetQuench"(p_WhatIf);

  -- Index descriptions, once every index exists.
  CALL "SchemaSmith"."DescriptionQuench"(p_WhatIf, true);

  -- #242: record what the index-only pass applied.
  CALL "SchemaSmith"."ExpressionMapRecord"(p_WhatIf);

END $$;


--
-- Name: IndexWithClause(boolean, smallint, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."IndexWithClause"(p_fill_factor_declared boolean, p_fill_factor smallint, p_access_method text, p_storage_parameters text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE WHEN opts <> '' THEN ' WITH (' || opts || ')' ELSE '' END
    FROM (SELECT CONCAT_WS(', ',
                   CASE WHEN p_fill_factor_declared AND COALESCE(p_access_method, 'btree') IN ('btree', 'gist', 'hash', 'spgist')
                        THEN 'fillfactor = ' || p_fill_factor END,
                   NULLIF(p_storage_parameters, '')) AS opts) o
$$;


--
-- Name: ListName(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ListName"(p_name text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT
    AS $$
  SELECT CASE WHEN p_Name LIKE '%"%' OR p_Name LIKE '%,%' THEN '"' || REPLACE(p_Name, '"', '""') || '"' ELSE p_Name END
$$;


--
-- Name: MaterializedViewQuench(character varying, text, boolean, boolean, character varying, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."MaterializedViewQuench"(IN p_productname character varying, IN p_viewdefinitions text, IN p_whatif boolean DEFAULT false, IN p_updatefillfactor boolean DEFAULT true, IN p_templatename character varying DEFAULT ''::character varying, IN p_schemaname character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  view_json TEXT = CASE WHEN LEFT(p_ViewDefinitions, 1) = '[' THEN p_ViewDefinitions ELSE '[' || p_ViewDefinitions || ']' END;
  sql_script TEXT = '';
  preserved RECORD;
  missing_tablespaces TEXT;
BEGIN
  -- Ensure temp_tables exists for FixupMaterializedViewOwnership
  -- (may not exist if product has no tables, IndexOnlyTableQuenches=true, or UpdateTables=false)
  CREATE TEMPORARY TABLE IF NOT EXISTS temp_tables ("Schema" TEXT, "Name" TEXT);

  -- Parse materialized view definitions into temp tables
  DROP TABLE IF EXISTS temp_materialized_views;
  CREATE TEMPORARY TABLE temp_materialized_views AS
  WITH my_views(arr) AS (VALUES(view_json::JSON))
  SELECT elem ->> 'Schema' AS "Schema",
         elem ->> 'Name' AS "Name",
         COALESCE(elem ->> 'Definition', '') AS "Definition",
         COALESCE((elem ->> 'WithData')::BOOLEAN, true) AS "WithData",
         COALESCE(elem ->> 'Tablespace', '') AS "Tablespace",
         COALESCE(elem ->> 'AccessMethod', 'heap') AS "AccessMethod",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         COALESCE(elem ->> 'VariantName', '') AS "VariantName",
         elem ->> 'Description' AS "Description"
  FROM my_views, JSON_ARRAY_ELEMENTS(arr) AS elem;

  -- Evaluate ShouldApplyExpression: remove views whose expression evaluates to false
  SELECT STRING_AGG('DELETE FROM temp_materialized_views WHERE "Schema" = ''' || "Schema" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_materialized_views
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Parse indexes into temp table
  DROP TABLE IF EXISTS temp_mv_indexes;
  CREATE TEMPORARY TABLE temp_mv_indexes AS
  WITH my_views(arr) AS (VALUES(view_json::JSON))
  SELECT elem ->> 'Schema' AS "ViewSchema",
         elem ->> 'Name' AS "ViewName",
         celem ->> 'Name' AS "Name",
         COALESCE((celem ->> 'Unique')::BOOLEAN, false) AS "Unique",
         COALESCE((celem ->> 'Clustered')::BOOLEAN, false) AS "Clustered",
         REGEXP_REPLACE(COALESCE(celem ->> 'IndexColumns', ''), '\s*,\s*', ',', 'g') AS "IndexColumns",
         COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
         COALESCE(celem ->> 'AccessMethod', 'btree') AS "AccessMethod",
         COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
         -- Below PG15 NULLS NOT DISTINCT does not exist: the effective column drives compare + emit
         -- (coerced false so an old target neither churns nor emits an unsupported clause); the raw
         -- declared value drives the unsupported-feature policy in MissingMaterializedViewIndexesQuench.
         CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 15 THEN COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) ELSE false END AS "NullsNotDistinct",
         COALESCE((celem ->> 'NullsNotDistinct')::BOOLEAN, false) AS "NullsNotDistinctDeclared",
         COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         CASE WHEN p_UpdateFillFactor THEN true ELSE false END AS "UpdateFillFactor",
         -- As a table's index: an undeclared fill factor is the access method's default, written only when declared.
         COALESCE(NULLIF((celem ->> 'FillFactor')::INT2, 0), "SchemaSmith"."IndexFillFactorDefault"(COALESCE(celem ->> 'AccessMethod', 'btree'))) AS "FillFactor",
         NULLIF((celem ->> 'FillFactor')::INT2, 0) IS NOT NULL AS "FillFactorDeclared",
         -- Storage parameters canonicalised as sorted key=value pairs, fillfactor excluded (FillFactor owns it), and
         -- placement, both as a table's index declares them.
         COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                     FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)
                    WHERE sp.k <> 'fillfactor'), '') AS "StorageParameters",
         COALESCE(celem ->> 'Tablespace', '') AS "Tablespace",
         celem ->> 'Description' AS "Description"
    FROM my_views, JSON_ARRAY_ELEMENTS(arr) AS elem
    CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS(COALESCE((elem ->> 'Indexes')::JSON, '[]'::JSON)) AS celem(value);

  -- Evaluate index ShouldApplyExpression
  SELECT STRING_AGG('DELETE FROM temp_mv_indexes WHERE "ViewSchema" = ''' || "ViewSchema" || ''' AND "ViewName" = ''' || "ViewName" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_mv_indexes
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Validate ownership
  CALL "SchemaSmith"."ValidateMaterializedViewOwnership"(p_ProductName, p_WhatIf, p_TemplateName);
  -- (ValidateMaterializedViewOwnership does not own temp_product_ownership; the inline
  -- drop-detection below is what enforces per-template/per-schema scope.)

  -- Drop/recreate changed and removed materialized views
  -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
  -- DDL, naming what declares it, as SQL Server refuses a missing partition scheme or filegroup.
  missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                            FROM (SELECT 'materialized view ' || v."Schema" || '.' || v."Name" AS what, v."Tablespace" AS ts FROM temp_materialized_views v
                                UNION ALL SELECT 'index ' || i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name", i."Tablespace"
                                  FROM temp_mv_indexes i JOIN temp_materialized_views v ON v."Schema" = i."ViewSchema" AND v."Name" = i."ViewName") d
                           WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname IN (d.ts, LOWER(d.ts))));
  IF missing_tablespaces IS NOT NULL THEN
    RAISE EXCEPTION 'Tablespace not found: %. Create it, or remove Tablespace from the declaration.', missing_tablespaces;
  END IF;

  RAISE NOTICE 'Materialized View Diff — Drop Changed/Removed';

  -- Drop indexes on views that will be dropped (changed definition or removed from product)
  -- The views this pass drops: the product's that the package no longer declares, and the declared ones whose
  -- definition changed. Decided once here, used by the index drop, the view drop and the capture.
  DROP TABLE IF EXISTS temp_mv_to_drop;
  CREATE TEMPORARY TABLE temp_mv_to_drop AS
    SELECT mv.schemaname, mv.matviewname
      FROM (SELECT schemaname, matviewname, definition
              FROM pg_matviews
             WHERE p_SchemaName = '' OR schemaname = p_SchemaName
             OFFSET 0) mv
    WHERE (
      -- View removed from product. Strict on template_name (legacy '' rows excluded).
      -- p_SchemaName non-empty (schema-template iteration) further restricts to the
      -- iterations schema so other tenants views are never dropped.
      EXISTS (SELECT 1 FROM "SchemaSmith"."ProductOwnership" po
               WHERE po."Schema" = mv.schemaname AND po."TableName" = mv.matviewname
                 AND po."IndexName" IS NULL AND po."ProductName" = p_ProductName
                 AND po.template_name = p_TemplateName
                 AND (p_SchemaName = '' OR po."Schema" = p_SchemaName))
      AND NOT EXISTS (SELECT 1 FROM temp_materialized_views t
                       WHERE t."Schema" = mv.schemaname AND t."Name" = mv.matviewname)
    ) OR (
      -- View definition changed (whitespace-collapsed, case-insensitive comparison)
      EXISTS (SELECT 1 FROM temp_materialized_views t
               WHERE t."Schema" = mv.schemaname AND t."Name" = mv.matviewname
                 AND UPPER(REGEXP_REPLACE(TRIM(RTRIM(RTRIM(t."Definition"), ';')), '\s+', ' ', 'g')) != UPPER(REGEXP_REPLACE(TRIM(RTRIM(RTRIM(mv.definition), ';')), '\s+', ' ', 'g'))
                 -- #242: PostgreSQL rewrites a matview body when it stores it (schema-qualifying, re-aliasing),
                 -- so a hand-authored body never matches and the view was rebuilt on every deploy -- which
                 -- re-runs its query. Ask what was actually applied before calling it a change.
                 AND NOT "SchemaSmith"."ExpressionMapUnchanged"(t."Schema", t."Name", 'MATVIEW', t."Name",
                       'definition', t."Definition", mv.definition))
    );

  -- What the drop takes with it and the package does not carry: the ACL, owner and comments of each view, put back
  -- after the create pass below.
  DROP TABLE IF EXISTS temp_mv_preserved;
  CREATE TEMPORARY TABLE temp_mv_preserved AS
    SELECT d.schemaname, d.matviewname, "SchemaSmith"."CapturePermissions"(d.schemaname, d.matviewname, 'MATERIALIZED VIEW') AS script
      FROM temp_mv_to_drop d;

  sql_script = '';
  SELECT STRING_AGG('DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(n.nspname) || '.' || "SchemaSmith"."QuoteName"(i.relname) || ';', CHR(10))
    INTO sql_script
    -- Fence to this iteration's schema: pg_matviews.definition is pg_get_viewdef(oid), which OPENS
    -- the relation. Reading a *sibling* tenant's mat-view definition races with that sibling's
    -- concurrent DROP MATERIALIZED VIEW under parallel fan-out and errors XX000 "could not open
    -- relation with OID". The OFFSET 0 fence guarantees the schema filter runs before pg_get_viewdef.
    FROM (SELECT schemaname, matviewname, definition
            FROM pg_matviews
            WHERE p_SchemaName = '' OR schemaname = p_SchemaName
            OFFSET 0) mv
    JOIN pg_class c ON c.relname = mv.matviewname
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = mv.schemaname)
                   AND c.relkind = 'm'
    JOIN pg_index idx ON idx.indrelid = c.oid
    JOIN pg_class i ON i.oid = idx.indexrelid
    JOIN pg_namespace n ON n.oid = i.relnamespace
    WHERE EXISTS (SELECT 1 FROM temp_mv_to_drop d WHERE d.schemaname = mv.schemaname AND d.matviewname = mv.matviewname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Drop changed/removed views
  sql_script = '';
  SELECT STRING_AGG('RAISE NOTICE ''  Dropping materialized view ' || mv.schemaname || '.' || mv.matviewname || ''';' || CHR(10) ||
                    'DROP MATERIALIZED VIEW IF EXISTS ' || "SchemaSmith"."QuoteName"(mv.schemaname) || '.' || "SchemaSmith"."QuoteName"(mv.matviewname) || ';', CHR(10))
    INTO sql_script
    -- Fence to this iteration's schema (see the note on the index-drop query above): keeps
    -- pg_get_viewdef (mv.definition) off sibling tenants' mat-views, which race with their
    -- concurrent DROP MATERIALIZED VIEW under parallel fan-out (XX000 could not open relation).
    FROM (SELECT schemaname, matviewname, definition
            FROM pg_matviews
            WHERE p_SchemaName = '' OR schemaname = p_SchemaName
            OFFSET 0) mv
    WHERE EXISTS (SELECT 1 FROM temp_mv_to_drop d WHERE d.schemaname = mv.schemaname AND d.matviewname = mv.matviewname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Create missing materialized views (new or just dropped because definition changed)
  RAISE NOTICE 'Materialized View Diff — Create Missing';
  sql_script = '';
  SELECT STRING_AGG(
    'RAISE NOTICE ''  Creating materialized view ' || t."Schema" || '.' || t."Name" || CASE WHEN COALESCE(t."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(t."VariantName", '''', '''''') || ')' ELSE '' END || ''';' || CHR(10) ||
    'CREATE MATERIALIZED VIEW ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name")
    || CASE WHEN NULLIF(t."AccessMethod", '') IS NOT NULL AND t."AccessMethod" != 'heap' THEN ' USING ' || t."AccessMethod" ELSE '' END
    || CASE WHEN NULLIF(t."Tablespace", '') IS NOT NULL THEN ' TABLESPACE ' || t."Tablespace" ELSE '' END
    || ' AS ' || RTRIM(RTRIM(t."Definition"), ';')
    || CASE WHEN t."WithData" THEN ' WITH DATA' ELSE ' WITH NO DATA' END
    || ';',
    CHR(10))
    INTO sql_script
    FROM temp_materialized_views t
    WHERE NOT EXISTS (SELECT 1 FROM pg_matviews mv
                       WHERE mv.schemaname = t."Schema" AND mv.matviewname = t."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- Put back what the drop took, on each view the create pass brought back; a view the package no longer declares
  -- stays dropped and gets nothing.
  FOR preserved IN
    SELECT p.schemaname, p.matviewname, p.script
      FROM temp_mv_preserved p
     WHERE p.script IS NOT NULL
       AND EXISTS (SELECT 1 FROM temp_materialized_views t WHERE t."Schema" = p.schemaname AND t."Name" = p.matviewname)
     ORDER BY p.schemaname, p.matviewname
  LOOP
    CALL "SchemaSmith"."ReapplyPermissions"(preserved.script, 'matview', quote_ident(preserved.schemaname) || '.' || quote_ident(preserved.matviewname), p_WhatIf);
  END LOOP;
  DROP TABLE IF EXISTS temp_mv_preserved;
  DROP TABLE IF EXISTS temp_mv_to_drop;

  -- #242: record what each body was applied with, after the create pass, so a view created moments ago is
  -- recorded on this run rather than rebuilding once more on the next.
  IF NOT p_WhatIf THEN
    -- Re-baselines are reported, not silent: same rule as SchemaSmith.ExpressionMapRecord.
    IF EXISTS (SELECT 1
                 FROM temp_materialized_views t
                 JOIN "SchemaSmith"."ExpressionMap" m
                   ON m."ObjectSchema" = t."Schema" AND m."ObjectTable" = t."Name" AND m."ObjectKind" = 'MATVIEW'
                  AND m."ObjectName" = t."Name" AND m."Slot" = 'definition'
                WHERE m."AuthoredText" = t."Definition" AND m."EngineVersion" != current_setting('server_version')) THEN
      RAISE NOTICE '  Re-baselined % recorded materialized view definition(s) for PostgreSQL %. No view was rebuilt.',
        (SELECT COUNT(*)
           FROM temp_materialized_views t
           JOIN "SchemaSmith"."ExpressionMap" m
             ON m."ObjectSchema" = t."Schema" AND m."ObjectTable" = t."Name" AND m."ObjectKind" = 'MATVIEW'
            AND m."ObjectName" = t."Name" AND m."Slot" = 'definition'
          WHERE m."AuthoredText" = t."Definition" AND m."EngineVersion" != current_setting('server_version')),
        current_setting('server_version');
    END IF;
    INSERT INTO "SchemaSmith"."ExpressionMap" AS em
      ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot", "AuthoredText", "CanonicalText",
       "PlatformName", "EngineVersion", "CompatLevel", "UpdatedUtc")
    SELECT t."Schema", t."Name", 'MATVIEW', t."Name", 'definition', t."Definition", mv.definition,
           'PostgreSQL', current_setting('server_version'), NULL, now()
      FROM temp_materialized_views t
      JOIN pg_matviews mv ON mv.schemaname = t."Schema" AND mv.matviewname = t."Name"
     WHERE COALESCE(t."Definition", '') != ''
    ON CONFLICT ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot")
    DO UPDATE SET "AuthoredText" = EXCLUDED."AuthoredText",
                  "CanonicalText" = EXCLUDED."CanonicalText",
                  "EngineVersion" = EXCLUDED."EngineVersion",
                  "UpdatedUtc" = now()
     WHERE em."AuthoredText" != EXCLUDED."AuthoredText"
        OR em."CanonicalText" != EXCLUDED."CanonicalText"
        OR em."EngineVersion" != EXCLUDED."EngineVersion";
  END IF;


  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Materialized View Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of materialized view ' ||
                    REPLACE(REPLACE(t."Schema" || '.' || t."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON MATERIALIZED VIEW ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''materialized view'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_materialized_views t
    JOIN pg_class c ON c.relname = t."Name" AND c.relkind = 'm'
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Handle indexes
  CALL "SchemaSmith"."MissingMaterializedViewIndexesQuench"(p_WhatIf, p_UpdateFillFactor);

  -- Each declared index's description, by the same rules, once the index exists.
  RAISE NOTICE 'Fixup Materialized View Index Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN i."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of index ' ||
                    REPLACE(REPLACE(i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON INDEX ' || "SchemaSmith"."QuoteName"(i."ViewSchema") || '.' || "SchemaSmith"."QuoteName"(i."Name") || ' IS ' ||
                    CASE WHEN i."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(i."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''index'', ''' || REPLACE(i."ViewSchema" || '.' || i."ViewName" || '.' || i."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_mv_indexes i
    JOIN temp_materialized_views t ON t."Schema" = i."ViewSchema" AND t."Name" = i."ViewName"
    JOIN pg_class c ON c.relname = i."Name" AND c.relkind = 'i'
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = i."ViewSchema")
   WHERE i."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM i."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Fixup ownership
  CALL "SchemaSmith"."FixupMaterializedViewOwnership"(p_ProductName, p_WhatIf, p_TemplateName, p_SchemaName);
END $$;


--
-- Name: MissingIndexesAndConstraintsQuench(boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."MissingIndexesAndConstraintsQuench"(IN p_whatif boolean DEFAULT false, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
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
  SELECT STRING_AGG('RAISE NOTICE ''  Add new computed columns to ' || tt."Schema" || '.' || tt."Name" || ' (' ||
                    (SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ')
                     FROM temp_columns tc
                     WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                       AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                       AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                       AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)) ||
                    ')'';' || CHR(10) ||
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
                    COALESCE((SELECT STRING_AGG('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || tt."Schema" || '.' || tt."Name" || '.' || tc."Name" || ''', ''created'');', CHR(10))
                                FROM temp_columns tc
                                WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                                  AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
                                  AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
                                  AND NOT (tc."Virtual" AND "SchemaSmith"."ServerVersionNum"() < 18)), ''), CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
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
        WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
          AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> ''
          AND NOT EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class rc ON rc.oid = a.attrelid JOIN pg_namespace nn ON nn.oid = rc.relnamespace WHERE nn.nspname = tc."TableSchema" AND rc.relname = tc."TableName" AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped)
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

  RAISE NOTICE 'Add Missing Indexes'; -- Includes Primary Keys and Unique Constraints
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing ' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'Constraint ' ELSE 'Index ' END || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || CASE WHEN COALESCE(ti."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ti."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE f."Form" WHEN 'online' THEN ' (online, after this pass)'
                                  WHEN 'unavailable' THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(ti."TableSchema", ti."TableName", k."Kind") || ')'
                                  ELSE '' END || ''';' || CHR(10) ||
                    CASE WHEN f."Form" = 'online' AND NOT p_WhatIf
                         THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Building ' || CASE WHEN k."Kind" = 'index' THEN 'Index ' ELSE 'Constraint ' END || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ' concurrently') || ', ' ||
                              quote_literal(o."Statement") || ', ' || quote_literal("SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name")) || ', ' ||
                              quote_literal(o."FollowUp") || ');'
                         WHEN f."Form" = 'online' THEN o."Statement" || CHR(10) || o."FollowUp"
                         ELSE x."Statement" || CHR(10) ||
                              CASE WHEN f."Form" IS NULL
                                   THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'');'
                                   ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' || CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey" THEN 'constraint' ELSE 'index' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'', ''' || f."Form" || ''');' END
                    END, CHR(10))
    INTO sql_script
    FROM temp_indexes ti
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
                               CASE WHEN k."Kind" = 'index' THEN 'index' ELSE 'constraint' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."Name" || ''', ''created'', ''online'');' AS "FollowUp") o
    WHERE NOT EXISTS (SELECT * 
                        FROM pg_index idx
                        JOIN pg_class tc ON tc.oid = idx.indrelid
                                        AND tc.relkind = 'r'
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
                                            AND tc.relkind = 'r'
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

  RAISE NOTICE 'Fixup Table Cluster';
  SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                    "SchemaSmith"."AfterOnlineBuild"(t."Schema", new_clust."NewCluster", 'Clustering ' || t."Schema" || '.' || t."Name" || ' on ' || new_clust."NewCluster",
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                      CASE WHEN new_clust."NewCluster" IS NOT NULL
                           THEN 'CLUSTER ON ' || "SchemaSmith"."QuoteName"(new_clust."NewCluster")
                           ELSE 'SET WITHOUT CLUSTER' END || ';'), CHR(10))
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

  -- Unsupported-feature policy: expression statistics (CREATE STATISTICS on an expression, detected by a
  -- parenthesised StatisticsColumns) require PostgreSQL 14 — below it PG rejects them (0A000 "only simple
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
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing statistics ' || ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name" || CASE WHEN COALESCE(ts."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(ts."VariantName", '''', '''''') || ')' ELSE '' END || ''';' || CHR(10) ||
                    'CREATE STATISTICS ' || "SchemaSmith"."QuoteName"(COALESCE(ts."StatisticsSchema", ts."TableSchema")) || '.' || "SchemaSmith"."QuoteName"(ts."Name") ||
                    -- EXPRESSIONS is not a kind CREATE STATISTICS accepts; an extracted package carries it.
                    "SchemaSmith"."StatisticsKindClause"(ts."Kind") ||
                    ' ON ' || "SchemaSmith"."QuoteIndexColumnList"(ts."StatisticsColumns") ||
                    ' FROM ' || "SchemaSmith"."QuoteName"(ts."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ts."TableName") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''statistic'', ''' || ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_statistics ts
    WHERE NOT EXISTS (SELECT 1
                        FROM pg_statistic_ext ste
                        JOIN pg_class rel ON rel.oid = ste.stxrelid
                        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                                             AND nsp.nspname = ts."TableSchema"
                                             AND rel.relname = ts."TableName"
                        WHERE ste.stxname = ts."Name")
      -- Skip expression statistics below PostgreSQL 14 (routed through the unsupported-feature policy above).
      AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  CALL "SchemaSmith"."StatisticsTargetQuench"(p_WhatIf);

  -- #363: WhatIf twin of the embedded 'statistic'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'statistic', ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name", 'wouldCreate'
        FROM temp_statistics ts
        WHERE NOT EXISTS (SELECT 1
                            FROM pg_statistic_ext ste
                            JOIN pg_class rel ON rel.oid = ste.stxrelid
                            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                                                 AND nsp.nspname = ts."TableSchema"
                                                 AND rel.relname = ts."TableName"
                            WHERE ste.stxname = ts."Name")
          AND NOT ("SchemaSmith"."ServerVersionNum"() < 14 AND ts."StatisticsColumns" LIKE '%(%');
  END IF;

  RAISE NOTICE 'Add Missing Exclude Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing exclude constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN f."Form" IS NOT NULL THEN ' (online unavailable: ' || "SchemaSmith"."OnlineUnavailableReason"(tc."TableSchema", tc."TableName", 'exclusion') || ')' ELSE '' END || ''';' || CHR(10) ||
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
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ''', ''created'');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ''', ''created'', ''unavailable'');' END, CHR(10))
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
                          AND con.conname = tc."Name");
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
                              AND con.conname = tc."Name");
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
  SELECT STRING_AGG('RAISE NOTICE ''  Altering policy ' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''';' || CHR(10) ||
                    'ALTER POLICY ' || QUOTE_IDENT(tp."Name") ||
                    ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
                    CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
                         THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
                         THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_policies tp
    JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
   WHERE UPPER(pol.permissive) = tp."Permissive"
       AND UPPER(pol.cmd) = tp."Command"
       AND (SELECT ARRAY(SELECT LOWER(TRIM(x)) FROM UNNEST(string_to_array(tp."Roles", ',')) AS x ORDER BY 1))
           = (SELECT ARRAY(SELECT LOWER(r::TEXT) FROM UNNEST(pol.roles) AS r ORDER BY 1))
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
       WHERE UPPER(pol.permissive) = tp."Permissive"
       AND UPPER(pol.cmd) = tp."Command"
       AND (SELECT ARRAY(SELECT LOWER(TRIM(x)) FROM UNNEST(string_to_array(tp."Roles", ',')) AS x ORDER BY 1))
           = (SELECT ARRAY(SELECT LOWER(r::TEXT) FROM UNNEST(pol.roles) AS r ORDER BY 1))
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
  SELECT STRING_AGG('RAISE NOTICE ''  Creating policy ' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''';' || CHR(10) ||
                    'CREATE POLICY ' || QUOTE_IDENT(tp."Name") ||
                    ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
                    ' AS ' || tp."Permissive" ||
                    ' FOR ' || tp."Command" ||
                    ' TO ' || tp."Roles" ||
                    CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
                         THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
                    CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
                         THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''', ''created'');', CHR(10))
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
  -- normalised, order-insensitive, lower-cased set.
  RAISE NOTICE 'Re-converge Changed Row Level Security Policies';
  SELECT STRING_AGG('RAISE NOTICE ''  Re-creating policy ' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''';' || CHR(10) ||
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
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_policies tp
    JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
    WHERE UPPER(pol.permissive) <> tp."Permissive"
       OR UPPER(pol.cmd) <> tp."Command"
       OR (SELECT ARRAY(SELECT LOWER(TRIM(x)) FROM UNNEST(string_to_array(tp."Roles", ',')) AS x ORDER BY 1))
          <> (SELECT ARRAY(SELECT LOWER(r::TEXT) FROM UNNEST(pol.roles) AS r ORDER BY 1))
       -- A clause added or removed: ALTER POLICY can set a clause but never remove one.
       OR (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) <> (pol.qual IS NULL)
       OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) <> (pol.with_check IS NULL);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'policy', tp."TableSchema" || '.' || tp."TableName" || '.' || tp."Name", 'wouldModify'
        FROM temp_policies tp
        JOIN pg_policies pol ON pol.schemaname = tp."TableSchema" AND pol.tablename = tp."TableName" AND pol.policyname = tp."Name"
        WHERE UPPER(pol.permissive) <> tp."Permissive"
           OR UPPER(pol.cmd) <> tp."Command"
           OR (SELECT ARRAY(SELECT LOWER(TRIM(x)) FROM UNNEST(string_to_array(tp."Roles", ',')) AS x ORDER BY 1))
              <> (SELECT ARRAY(SELECT LOWER(r::TEXT) FROM UNNEST(pol.roles) AS r ORDER BY 1))
           OR (NULLIF(TRIM(tp."UsingExpression"), '') IS NULL) <> (pol.qual IS NULL)
           OR (NULLIF(TRIM(tp."WithCheckExpression"), '') IS NULL) <> (pol.with_check IS NULL);
  END IF;

  -- A policy that is no longer declared is DROPPED, and deliberately without an opt-out flag: a stale
  -- policy is a live access-control rule, so leaving one behind is a security posture nobody declared.
  -- That is a stronger reason to drop than exists for an index or a statistic.
  RAISE NOTICE 'Drop Removed Row Level Security Policies';
  SELECT STRING_AGG('DROP POLICY ' || QUOTE_IDENT(pol.policyname) ||
                    ' ON ' || QUOTE_IDENT(pol.schemaname) || '.' || QUOTE_IDENT(pol.tablename) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' || pol.schemaname || '.' || pol.tablename || '.' || pol.policyname || ''', ''dropped'');', CHR(10))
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
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing default for ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END || ''';' || CHR(10) ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(tc."Name") || ' SET DEFAULT ' || tc."Default" ||';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ' (default)'', ''created'');', CHR(10))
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

  RAISE NOTICE 'Add Missing Check Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing check constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)' ELSE '' END || ''';' || CHR(10) ||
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
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ''', ''created'', ''' || v."Form" || ''');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || ''', ''created'');' END, CHR(10))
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
                          AND con.conname = tc."Name");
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
                              AND con.conname = tc."Name");
  END IF;

  -- Column-level checks get a deterministic name (CK_<table>_<column>) so create-idempotency
  -- and modify-detection (in ModifiedTableQuench) can both key on it.
  RAISE NOTICE 'Add Missing Column Check Constraints';
  SELECT STRING_AGG('RAISE NOTICE ''  Add missing column check constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END ||
                    CASE WHEN v."Online" THEN ' (online, validated after this pass)' ELSE '' END || ''';' || CHR(10) ||
                    'ALTER TABLE  ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"('CK_' || tc."TableName" || '_' || tc."Name") || ' CHECK (' || tc."CheckExpression" || ')' ||
                    CASE WHEN v."Online" THEN ' NOT VALID' ELSE '' END || ';' || CHR(10) ||
                    -- OnlineApply: the check is added NOT VALID, which holds its lock for an instant, and validated after this
                    -- pass under the weaker lock VALIDATE takes.
                    CASE WHEN v."Online" AND p_WhatIf THEN v."Validate" || CHR(10)
                         WHEN v."Online" THEN 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating constraint ' || tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name") || ', ' || quote_literal(v."Validate") || ', NULL, NULL);' || CHR(10)
                         ELSE '' END ||
                    CASE WHEN v."Form" IS NOT NULL
                         THEN 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name" || ''', ''created'', ''' || v."Form" || ''');'
                         ELSE 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name" || ''', ''created'');' END, CHR(10))
    INTO sql_script
    FROM temp_columns tc
    CROSS JOIN LATERAL (SELECT f."Form", f."Form" = 'online' AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"('CK_' || tc."TableName" || '_' || tc."Name") || ';' AS "Validate"
                          FROM (SELECT "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check') AS "Form") f) v
    WHERE NULLIF(tc."CheckExpression", '') IS NOT NULL
      AND NOT EXISTS (SELECT 1
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                             AND nsp.nspname = tc."TableSchema"
                                             AND rel.relname = tc."TableName"
                        WHERE con.contype = 'c'
                          AND con.conname = 'CK_' || tc."TableName" || '_' || tc."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded column-check 'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
      SELECT pg_backend_pid(), 'constraint', tc."TableSchema" || '.' || tc."TableName" || '.CK_' || tc."TableName" || '_' || tc."Name", 'wouldCreate',
             "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, tc."TableSchema", tc."TableName", 'check')
        FROM temp_columns tc
        WHERE NULLIF(tc."CheckExpression", '') IS NOT NULL
          AND NOT EXISTS (SELECT 1
                            FROM pg_constraint con
                            JOIN pg_class rel ON rel.oid = con.conrelid
                            JOIN pg_namespace nsp ON nsp.oid = con.connamespace
                                                 AND nsp.nspname = tc."TableSchema"
                                                 AND rel.relname = tc."TableName"
                            WHERE con.contype = 'c'
                              AND con.conname = 'CK_' || tc."TableName" || '_' || tc."Name");
  END IF;

END
$$;


--
-- Name: MissingMaterializedViewIndexesQuench(boolean, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."MissingMaterializedViewIndexesQuench"(IN p_whatif boolean DEFAULT false, IN p_updatefillfactor boolean DEFAULT true)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  sql_script TEXT = '';
BEGIN
  -- Unsupported-feature policy: NULLS NOT DISTINCT requires PostgreSQL 15. Below it the effective
  -- column (coerced in MaterializedViewQuench) already omits the clause; the policy decides how to
  -- surface that — 'fail' aborts naming the offending materialized-view index(es), 'warn' (default)
  -- records an unsupportedDowngrade manifest row per declared-but-unsupported index.
  IF "SchemaSmith"."ServerVersionNum"() < 15 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_mv_indexes WHERE "NullsNotDistinctDeclared") THEN
      RAISE EXCEPTION 'NULLS NOT DISTINCT requires PostgreSQL 15 (detected major %); materialized view index(es): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("ViewSchema" || '.' || "ViewName" || '.' || "Name", ', ')
           FROM temp_mv_indexes WHERE "NullsNotDistinctDeclared");
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'NULLS NOT DISTINCT (PG15)',
               "ViewSchema" || '.' || "ViewName" || '.' || "Name", 'downgraded'
          FROM temp_mv_indexes
          WHERE "NullsNotDistinctDeclared";
    END IF;
  END IF;

  RAISE NOTICE 'Materialized View Indexes — Drop Changed';

  -- Drop indexes that have changed properties (will be recreated below). Built dynamically so the
  -- PG15-only pg_index.indnullsnotdistinct comparison is present only on servers that have the column
  -- — referencing it on an older server is a plan-time error even inside a never-taken branch. Below
  -- 15 the NND term is a constant FALSE, matching the declared value neutralised to false in
  -- MaterializedViewQuench (so an old target neither churns nor emits an unsupported clause).
  EXECUTE format($mv$
  SELECT STRING_AGG('RAISE NOTICE ''  Dropping changed materialized view index ' || n.nspname || '.' || i.relname || ''';' || CHR(10) ||
                    'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(n.nspname) || '.' || "SchemaSmith"."QuoteName"(i.relname) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''index'', ''' || n.nspname || '.' || c.relname || '.' || i.relname || ''', ''dropped'');', CHR(10))
    FROM temp_mv_indexes t
    JOIN pg_class c ON c.relname = t."ViewName"
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."ViewSchema")
                   AND c.relkind = 'm'
    JOIN pg_index idx ON idx.indrelid = c.oid
    JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname = t."Name"
    JOIN pg_namespace n ON n.oid = i.relnamespace
    WHERE (
      -- Unique changed
      idx.indisunique != t."Unique"
      -- Clustered changed
      OR idx.indisclustered != t."Clustered"
      -- Access method changed
      OR (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid) != t."AccessMethod"
      -- NullsNotDistinct changed (PG15+ column; constant FALSE below 15)
      OR %s
      -- Filter expression changed
      OR COALESCE("SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)), '') != t."FilterExpression"
      -- FillFactor changed (when UpdateFillFactor is true): the live side is the option when set, else the engine's
      -- default for the access method, which is what an undeclared FillFactor resolves to.
      OR (t."UpdateFillFactor" AND
          COALESCE((REGEXP_MATCH(ARRAY_TO_STRING(i.reloptions, ','), 'fillfactor=(\d+)'))[1]::int2,
                   "SchemaSmith"."IndexFillFactorDefault"((SELECT am.amname FROM pg_am am WHERE i.relam = am.oid))) IS DISTINCT FROM t."FillFactor")
      -- IndexColumns changed: both sides in the engine's canonical form (IndexKeyForms), operator class, COLLATE and
      -- parameters included, with the view in hand so a declared default operator class drops away.
      OR "SchemaSmith"."IndexKeyList"(idx.indexrelid) != "SchemaSmith"."NormalizeIndexColumnList"(t."ViewSchema", t."ViewName", t."AccessMethod", t."IndexColumns")
      -- Storage parameters changed: several cannot be ALTERed in place, so a differing set rebuilds, as on a table.
      OR COALESCE((SELECT STRING_AGG(opt, ',' ORDER BY opt) FROM UNNEST(i.reloptions) AS o(opt) WHERE opt NOT LIKE 'fillfactor=%%'), '') != t."StorageParameters"
      -- IncludeColumns changed
      OR COALESCE((SELECT STRING_AGG(a.attname, ',' ORDER BY u.idx)
                     FROM pg_attribute a
                     CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
                     WHERE a.attrelid = idx.indrelid AND u.idx > idx.indnkeyatts AND a.attnum = u.element), '') != "SchemaSmith"."NormalizeIndexColumnList"(t."IncludeColumns")
    )
  $mv$, CASE WHEN (current_setting('server_version_num')::int / 10000) >= 15
             THEN 'idx.indnullsnotdistinct != t."NullsNotDistinct"'
             ELSE 'FALSE' END)
  INTO sql_script;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  RAISE NOTICE 'Materialized View Indexes — Drop Removed';

  -- Drop indexes that exist in DB but not in definitions (for views that still exist)
  SELECT STRING_AGG('RAISE NOTICE ''  Dropping removed materialized view index ' || n.nspname || '.' || i.relname || ''';' || CHR(10) ||
                    'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(n.nspname) || '.' || "SchemaSmith"."QuoteName"(i.relname) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''index'', ''' || n.nspname || '.' || c.relname || '.' || i.relname || ''', ''dropped'');', CHR(10))
    INTO sql_script
    FROM temp_materialized_views tv
    JOIN pg_class c ON c.relname = tv."Name"
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = tv."Schema")
                   AND c.relkind = 'm'
    JOIN pg_index idx ON idx.indrelid = c.oid
    JOIN pg_class i ON i.oid = idx.indexrelid
    JOIN pg_namespace n ON n.oid = i.relnamespace
    WHERE NOT EXISTS (SELECT 1 FROM temp_mv_indexes t
                       WHERE t."ViewSchema" = tv."Schema" AND t."ViewName" = tv."Name" AND t."Name" = i.relname);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  RAISE NOTICE 'Materialized View Indexes — Create Missing';

  -- Create indexes that are defined but don't exist in DB
  SELECT STRING_AGG(
    'RAISE NOTICE ''  Creating materialized view index ' || t."ViewSchema" || '.' || t."ViewName" || '.' || t."Name" || ''';' || CHR(10) ||
    'CREATE' || CASE WHEN t."Unique" THEN ' UNIQUE' ELSE '' END
    || ' INDEX ' || "SchemaSmith"."QuoteName"(t."Name") || ' ON ' || "SchemaSmith"."QuoteName"(t."ViewSchema") || '.' || "SchemaSmith"."QuoteName"(t."ViewName")
    || CASE WHEN t."AccessMethod" != 'btree' THEN ' USING ' || t."AccessMethod" ELSE '' END
    || ' (' || "SchemaSmith"."QuoteIndexColumnList"(t."IndexColumns") || ')'
    || CASE WHEN NULLIF(t."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(t."IncludeColumns") || ')' ELSE '' END
    || CASE WHEN t."NullsNotDistinct" THEN ' NULLS NOT DISTINCT' ELSE '' END
    -- CREATE INDEX grammar order: WITH, then TABLESPACE, then WHERE. One WITH clause: fillfactor only when declared
    -- (and only for the access methods that take it) plus the storage parameters (IndexWithClause).
    || "SchemaSmith"."IndexWithClause"(t."FillFactorDeclared", t."FillFactor", t."AccessMethod", t."StorageParameters")
    || CASE WHEN COALESCE(t."Tablespace", '') <> '' THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(t."Tablespace") ELSE '' END
    || CASE WHEN NULLIF(t."FilterExpression", '') IS NOT NULL THEN ' WHERE ' || t."FilterExpression" ELSE '' END
    || ';' || CHR(10)
    || 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''index'', ''' || t."ViewSchema" || '.' || t."ViewName" || '.' || t."Name" || ''', ''created'');',
    CHR(10))
    INTO sql_script
    FROM temp_mv_indexes t
    JOIN pg_class c ON c.relname = t."ViewName"
                   AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."ViewSchema")
                   AND c.relkind = 'm'
    WHERE NOT EXISTS (SELECT 1 FROM pg_index idx
                       JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname = t."Name"
                       WHERE idx.indrelid = c.oid)
       -- Under WhatIf a changed index was not really dropped above, but the real run re-creates it.
       OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                 WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop' AND a."ObjectType" = 'index'
                                   AND a."ObjectName" = t."ViewSchema" || '.' || t."ViewName" || '.' || t."Name"));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Cluster if specified
  SELECT STRING_AGG('ALTER INDEX ' || "SchemaSmith"."QuoteName"(t."ViewSchema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' SET (fillfactor = ' || t."FillFactor" || ');'
    || CASE WHEN t."Clustered" THEN CHR(10) || 'CLUSTER ' || "SchemaSmith"."QuoteName"(t."ViewSchema") || '.' || "SchemaSmith"."QuoteName"(t."ViewName") || ' USING ' || "SchemaSmith"."QuoteName"(t."Name") || ';' ELSE '' END,
    CHR(10))
    INTO sql_script
    FROM temp_mv_indexes t
    WHERE t."Clustered"
      -- Positive gate on the access methods that accept fillfactor, as IndexWithClause.
      AND COALESCE(t."AccessMethod", 'btree') IN ('btree', 'gist', 'hash', 'spgist')
      AND EXISTS (SELECT 1 FROM pg_class c
                   JOIN pg_index idx ON idx.indrelid = c.oid
                   JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname = t."Name"
                   WHERE c.relname = t."ViewName"
                     AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = t."ViewSchema")
                     AND NOT idx.indisclustered);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
END $_$;


--
-- Name: MissingTableAndColumnQuench(boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."MissingTableAndColumnQuench"(IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE 
  sql_script TEXT = '';
  restore_candidates TEXT[];
  restored_table TEXT;
BEGIN
  RAISE NOTICE 'Handle Table Renames';
  SELECT STRING_AGG('RAISE NOTICE ''  Rename Table ' || tt."Schema" || '.' || tt."OldName" || ' to ' || tt."Name" || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(tt."Name") || ';', CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE NOT EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
      AND tt."OldName" IS NOT NULL
      AND EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."OldName");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  RAISE NOTICE 'Handle Column Renames';
  SELECT STRING_AGG('RAISE NOTICE ''  Rename Column ' || tc."TableSchema" || '.' || tc."TableName" || '.' || tc."OldName" || ' to ' || tc."Name" || ''';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' RENAME COLUMN ' || "SchemaSmith"."QuoteName"(tc."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(tc."Name") || ';', CHR(10))
    INTO sql_script
    FROM temp_columns tc
    WHERE NOT EXISTS(SELECT * FROM information_schema.columns c WHERE c.table_schema = tc."TableSchema" AND c.table_name = tc."TableName" AND c.column_name = tc."Name")
      AND tc."OldName" IS NOT NULL
      AND EXISTS(SELECT * FROM information_schema.columns c WHERE c.table_schema = tc."TableSchema" AND c.table_name = tc."TableName" AND c.column_name = tc."OldName");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_namespace n ON p.pronamespace = n.oid WHERE p.proname = 'CustomTableRestore' AND n.nspname = 'SchemaSmith' ) THEN
    RAISE NOTICE 'Handle Custom Table Restore';
    SELECT STRING_AGG('RAISE NOTICE ''  Attempt custom restore of ' || tt."Schema" || '.' || tt."Name" || ''';' || CHR(10) ||
                      'CALL "SchemaSmith"."CustomTableRestore"(''' || tt."Schema" || ''', ''' || tt."Name" || ''');', CHR(10))
      INTO sql_script
      FROM temp_tables tt
      WHERE NOT EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name");
    -- Which of them the hook brought back, as SQL Server says: the create step below now leaves them alone.
    SELECT ARRAY_AGG(tt."Schema" || '.' || tt."Name")
      INTO restore_candidates
      FROM temp_tables tt
      WHERE NOT EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF NOT p_WhatIf THEN
      FOR restored_table IN SELECT tt."Schema" || '.' || tt."Name"
                              FROM temp_tables tt
                              WHERE tt."Schema" || '.' || tt."Name" = ANY(restore_candidates)
                                AND EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
      LOOP
        RAISE NOTICE '  % Restored', restored_table;
      END LOOP;
    END IF;
  END IF;
  
  RAISE NOTICE 'Add New Tables';
  SELECT STRING_AGG('RAISE NOTICE ''  Create new table ' || tt."Schema" || '.' || tt."Name" || CASE WHEN COALESCE(tt."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tt."VariantName", '''', '''''') || ')' ELSE '' END || ''';' || CHR(10) ||
                    'CREATE TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' (' ||
                    (SELECT STRING_AGG("SchemaSmith"."QuoteName"(tc."Name") || ' ' || CASE WHEN tc."IsSerial" THEN tc."SerialKeyword" ELSE tc."DataType" END ||
                            "SchemaSmith"."CollateClause"(tc."Collation") ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                            CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND NOT tc."IsSerial" AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         -- Defer computed (GENERATED ALWAYS AS expression) columns to the "Add New Computed
                         -- Columns" step (parity with SQL Server / MySQL) — they may reference columns not yet
                         -- present at CREATE time, and inlining them here created a plain column then churned
                         -- it to generated via a drop-and-re-add. Identity columns are NOT deferred.
                         AND NOT (COALESCE(tc."Generated", 'NEVER') = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> '')) || ')' ||
                    -- USING precedes WITH in the grammar and has existed since PostgreSQL 12, so a new table gets its
                    -- declared access method on every supported version. Only changing an existing table's method
                    -- needs 15 (SET ACCESS METHOD, in ModifiedTableQuench).
                    CASE WHEN COALESCE(tt."AccessMethod", '') <> '' THEN ' USING ' || "SchemaSmith"."QuoteName"(tt."AccessMethod") ELSE '' END ||
                    ' WITH (fillfactor = ' || tt."FillFactor" || ')' ||
                    -- TABLESPACE follows WITH in the CREATE TABLE grammar. Emitted only when declared:
                    -- an unset Tablespace means placement is not managed, so the table lands wherever
                    -- default_tablespace puts it, exactly as it did before this shipped.
                    CASE WHEN COALESCE(tt."Tablespace", '') <> '' THEN ' TABLESPACE ' || "SchemaSmith"."QuoteName"(tt."Tablespace") ELSE '' END ||
                    ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || tt."Schema" || '.' || tt."Name" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE NOT EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'table'/'created' audit above; same source.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'table', tt."Schema" || '.' || tt."Name", 'wouldCreate'
        FROM temp_tables tt
        WHERE NOT EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name");
  END IF;

  RAISE NOTICE 'Add New Physical Columns';
  SELECT STRING_AGG('RAISE NOTICE ''  Add new physical columns to ' || tt."Schema" || '.' || tt."Name" || ' (' ||
                    (SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                         AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")) ||
                    ')'';' || CHR(10) ||
                    'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' ' ||
                    (SELECT STRING_AGG('ADD ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || CASE WHEN tc."IsSerial" THEN tc."SerialKeyword" ELSE tc."DataType" END ||
                            "SchemaSmith"."CollateClause"(tc."Collation") ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                            CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                            CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND NOT tc."IsSerial" AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ' ORDER BY tc."_RowId")
                       FROM temp_columns tc
                       WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                         AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                         AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")) || ';' || CHR(10) ||
                    -- Object-change audit (#243 E5): one row per physical column added (folded ALTER above).
                    COALESCE((SELECT STRING_AGG('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || tt."Schema" || '.' || tt."Name" || '.' || tc."Name" || ''', ''created'');', CHR(10))
                                FROM temp_columns tc
                                WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                                  AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                                  AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")), ''), CHR(10))
    INTO sql_script
    FROM temp_tables tt
    WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
      AND EXISTS (SELECT 1
                    FROM temp_columns tc
                    WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                      AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                      AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name"));
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- #363: WhatIf twin of the embedded 'column'/'created' audit above; same predicate.
  IF p_WhatIf THEN
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'column', tt."Schema" || '.' || tt."Name" || '.' || tc."Name", 'wouldCreate'
        FROM temp_tables tt
        JOIN temp_columns tc ON tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
        WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
          AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
          AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name");
  END IF;
END
$$;


--
-- Name: ModifiedTableQuench(boolean, boolean, boolean, boolean, boolean, boolean, boolean, boolean, boolean, boolean, text, integer, boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ModifiedTableQuench"(IN p_whatif boolean DEFAULT false, IN p_dropunknownindexes boolean DEFAULT false, IN p_droptablesremovedfromproduct boolean DEFAULT true, IN p_dropcolumnsremovedfromproduct boolean DEFAULT true, IN p_dropforeignkeysremovedfromproduct boolean DEFAULT true, IN p_dropcheckconstraintsremovedfromproduct boolean DEFAULT true, IN p_dropexcludeconstraintsremovedfromproduct boolean DEFAULT true, IN p_dropstatisticsremovedfromproduct boolean DEFAULT true, IN p_dropindexesremovedfromproduct boolean DEFAULT true, IN p_capturewoulddrop boolean DEFAULT false, IN p_rebuildpolicymode text DEFAULT 'NEVER'::text, IN p_rebuildpolicythreshold integer DEFAULT NULL::integer, IN p_rebuildpolicyonordermismatch boolean DEFAULT false, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  sql_script TEXT = '';
  protect_notice TEXT;
  partitioned_tables TEXT;
  rebuild_target RECORD;
  undeclared_dependents TEXT;
BEGIN
    -- OldName rename parity: a table renamed via OldName still has its PRE-rename name in
    -- temp_product_ownership (owned on the prior deploy). It is NOT removed from the product — the
    -- physical table now lives under the new name (MissingTableAndColumnQuench already did the
    -- ALTER ... RENAME) — so drop the stale old-name row from the ownership working set before ANY
    -- removed-table pass below. Otherwise the drop pass routes the already-renamed old name through
    -- CustomTableDrop (recyclebin targets) or DROP TABLE and errors / emits false drop audits.
    -- The persistent ProductOwnership row is reconciled old->new later by FixupTableOwnership
    -- (its catalog-existence prune drops the old name; the new name is inserted).
    DELETE FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND EXISTS (SELECT 1
                      FROM temp_tables t2
                      WHERE t2."Schema" = tp."Schema"
                        AND NULLIF(t2."OldName", '') = tp."TableName");

    -- OldName constraint-rename parity: index/constraint ownership rows (IndexName NOT NULL) still
    -- carry the PRE-rename table name after MissingTableAndColumnQuench renamed the table. Unlike SQL
    -- Server (object_id-keyed extended properties that survive a rename), these rows are table-name
    -- scoped, so the removed-from-product index/constraint drop pass below -- keyed on the NEW table
    -- name -- never matches a carried-over old-named PK/unique/index and never drops it. When the
    -- package also renames the constraint (new PK name on the renamed table) the add pass then issues
    -- a second ADD PRIMARY KEY -> 42P16. Migrate the index/constraint ownership rows old->new so the
    -- drop pass recognises the old-named object as removed and drops it before the add pass. Must be
    -- UPDATE not DELETE: SchemaSmith only drops indexes it owns, so the row must survive pointing at
    -- the renamed table. FKs are unaffected (their drop pass is structural/by-absence, not ownership).
    UPDATE temp_product_ownership tp
       SET "TableName" = t2."Name"
      FROM temp_tables t2
     WHERE tp."IndexName" IS NOT NULL
       AND t2."Schema" = tp."Schema"
       AND NULLIF(t2."OldName", '') = tp."TableName";

    -- No-drop protection tier (#270): when protected mode is active the caller forces
    -- p_DropTablesRemovedFromProduct to FALSE so the table-drop pass below is skipped. Record the
    -- tables that WOULD have been dropped by absence (owned, absent from the package, not sticky
    -- PreventDrop) to the ChangeAudit seam as 'dropSuppressed' so the run can surface a manifest. Same
    -- by-absence predicate as the drop pass; audit rows only, so this runs regardless of p_WhatIf.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture tables suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'table', tp."Schema" || '.' || tp."TableName", 'dropSuppressed'
          FROM temp_product_ownership tp
          WHERE tp."IndexName" IS NULL
            AND NOT COALESCE(tp."PreventDrop", FALSE)
            AND NOT EXISTS (SELECT 1
                              FROM temp_tables t
                              WHERE tp."Schema" = t."Schema"
                                AND tp."TableName" = t."Name")
            AND NOT EXISTS (SELECT 1
                              FROM pg_matviews mv
                              WHERE mv.schemaname = tp."Schema"
                                AND mv.matviewname = tp."TableName");
    END IF;
    IF p_DropTablesRemovedFromProduct THEN
      -- Data-loss guard: a partitioned table spreads data across multiple physical partitions
      -- that DROP TABLE destroys outright. SchemaSmith has no partitioning support -- partitioning
      -- only happens by hand, typically once a table has grown -- so an ordinary product-owned
      -- table can be partitioned after deployment and later look like an ordinary drop-by-absence
      -- candidate. Fail closed before any DDL below, in both live and WhatIf mode, mirroring the
      -- version-gated 'fail' branches elsewhere in this proc. relispartition also catches a table
      -- ATTACHed as a child partition of another parent -- the realistic "converted in place" path,
      -- since PostgreSQL cannot ALTER an existing plain table into a partitioned parent; relkind =
      -- 'p' catches the table itself being a partitioned parent.
      SELECT STRING_AGG(tp."Schema" || '.' || tp."TableName", ', ')
        INTO partitioned_tables
        FROM temp_product_ownership tp
        JOIN pg_class c     ON c.relname = tp."TableName"
        JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = tp."Schema"
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)
          AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName")
          AND (c.relkind = 'p' OR c.relispartition);
      IF partitioned_tables IS NOT NULL THEN
        RAISE EXCEPTION 'Partitioned table(s) removed from the product but not dropped (data-loss guard): %. SchemaSmith cannot verify that data spread across partitions can be safely destroyed by DROP TABLE. Drop the table manually after confirming the data is no longer needed, or mark it PreventDrop to keep it in the product permanently.',
          partitioned_tables;
      END IF;

      RAISE NOTICE 'Drop inbound foreign keys referencing tables removed from the product';
      -- Drop any foreign key that REFERENCES a table about to be removed (from any table), so the
      -- table drop below does not fail on a still-present inbound dependency. Same removed-table
      -- predicate as the drop pass; catalog-driven so it is not limited to product-declared parents.
      SELECT STRING_AGG('RAISE NOTICE ''  Foreign Key ' || REPLACE(REPLACE(pn.nspname || '.' || pc.relname || '.' || con.conname, '''', ''''''), '%', '%%') || ' references a table no longer in product'';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(pn.nspname) || '.' || "SchemaSmith"."QuoteName"(pc.relname) || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(con.conname) || ';' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || REPLACE(pn.nspname || '.' || pc.relname || '.' || con.conname, '''', '''''') || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_product_ownership tp
        JOIN pg_class fc       ON fc.relname = tp."TableName"
        JOIN pg_namespace fn   ON fn.oid = fc.relnamespace AND fn.nspname = tp."Schema"
        JOIN pg_constraint con ON con.contype = 'f' AND con.confrelid = fc.oid
        JOIN pg_class pc       ON pc.oid = con.conrelid
        JOIN pg_namespace pn   ON pn.oid = pc.relnamespace
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)  -- a protected table survives, so keep its inbound FKs (#270)
          AND NOT EXISTS (SELECT 1
                            FROM temp_tables t
                            WHERE tp."Schema" = t."Schema"
                              AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1
                            FROM pg_matviews mv
                            WHERE mv.schemaname = tp."Schema"
                              AND mv.matviewname = tp."TableName");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

      -- #363: WhatIf twin of the embedded inbound-FK 'dropped' audit above; same source/predicate.
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'foreignKey', pn.nspname || '.' || pc.relname || '.' || con.conname, 'wouldDrop'
            FROM temp_product_ownership tp
            JOIN pg_class fc       ON fc.relname = tp."TableName"
            JOIN pg_namespace fn   ON fn.oid = fc.relnamespace AND fn.nspname = tp."Schema"
            JOIN pg_constraint con ON con.contype = 'f' AND con.confrelid = fc.oid
            JOIN pg_class pc       ON pc.oid = con.conrelid
            JOIN pg_namespace pn   ON pn.oid = pc.relnamespace
            WHERE tp."IndexName" IS NULL
              AND NOT COALESCE(tp."PreventDrop", FALSE)
              AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
              AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");
      END IF;

      RAISE NOTICE 'Drop tables removed from the product';
      -- temp_product_ownership is template-and-schema-scoped (see ValidateTableOwnership),
      -- so this pass only considers tables owned by the current (template, schema)
      -- iteration. No additional restriction needed here; the predicate already excludes
      -- other templates' tables AND other tenants' tables of the same template.
      -- A plain drop says so, and a hooked one names the hook that has the table, as on SQL Server and MySQL.
      SELECT STRING_AGG(CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_namespace n ON p.pronamespace = n.oid WHERE p.proname = 'CustomTableDrop' AND n.nspname = 'SchemaSmith' )
                             THEN 'RAISE NOTICE ''  Handing table ' || tp."Schema" || '.' || tp."TableName" || ' to SchemaSmith.CustomTableDrop (no longer in product)'';' || CHR(10) ||
                                  'CALL "SchemaSmith"."CustomTableDrop"(''' || tp."Schema" || ''', ''' || tp."TableName" || ''');'
                             ELSE 'RAISE NOTICE ''  Dropping table ' || tp."Schema" || '.' || tp."TableName" || ' (no longer in product)'';' || CHR(10) ||
                                  'DROP TABLE IF EXISTS ' || "SchemaSmith"."QuoteName"(tp."Schema") || '.' || "SchemaSmith"."QuoteName"(tp."TableName") || ';'
                             END || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''table'', ''' || tp."Schema" || '.' || tp."TableName" || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_product_ownership tp
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)
          AND NOT EXISTS (SELECT 1
                            FROM temp_tables t
                            WHERE tp."Schema" = t."Schema"
                              AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1
                            FROM pg_matviews mv
                            WHERE mv.schemaname = tp."Schema"
                              AND mv.matviewname = tp."TableName");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

      -- #363: WhatIf twin of the embedded table 'dropped' audit above; same source/predicate.
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'table', tp."Schema" || '.' || tp."TableName", 'wouldDrop'
            FROM temp_product_ownership tp
            WHERE tp."IndexName" IS NULL
              AND NOT COALESCE(tp."PreventDrop", FALSE)
              AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
              AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");
      END IF;
    END IF;

    -- Report protected-but-absent tables as skipped regardless of the global drop toggle (#270).
    RAISE NOTICE 'Report tables removed from product but protected by PreventDrop';
    SELECT STRING_AGG('RAISE NOTICE ''  Table ' || tp."Schema" || '.' || tp."TableName" ||
                      ' removed from product but PreventDrop is set — skipping drop (protected)'';', CHR(10))
      INTO protect_notice
      FROM temp_product_ownership tp
      WHERE tp."IndexName" IS NULL
        AND COALESCE(tp."PreventDrop", FALSE)
        AND NOT EXISTS (SELECT 1 FROM temp_tables t
                          WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name");
    CALL "SchemaSmith"."ExecuteOrDebug"(protect_notice, p_WhatIf);

    RAISE NOTICE 'Collect Existing Column Definitions';
    DROP TABLE IF EXISTS temp_existing_columns;
    CREATE TEMPORARY TABLE temp_existing_columns AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             c.column_name AS "ColumnName",
             -- The same function renders the type extraction writes, so the two cannot disagree.
             "SchemaSmith"."ColumnDataType"(c.data_type, c.udt_schema, c.udt_name, c.domain_schema, c.domain_name, c.character_maximum_length, c.numeric_precision, c.numeric_scale, c.datetime_precision, a.atttypid, a.atttypmod) AS "DataType",
             CAST(CASE WHEN c.is_nullable = 'YES' THEN TRUE ELSE FALSE END AS BOOLEAN) AS "Nullable",
             c.column_default AS "Default",
             "SchemaSmith"."ColumnCollation"(c.collation_schema, c.collation_name) AS "Collation",
             CASE WHEN a.attidentity = 'd'
                  THEN 'GENERATED BY DEFAULT AS IDENTITY'
                  WHEN a.attidentity = 'a'
                  -- Identity KIND only. SchemaSmith does not manage the identity sequence's
                  -- START/INCREMENT declaratively (the package format can't express them), so
                  -- capturing them here only produced spurious "modified" diffs — an identity
                  -- column then built an empty ALTER clause that stranded a sibling clause's
                  -- trailing comma, failing the Alter phase with 42601 on PG < 17.
                  THEN 'GENERATED ALWAYS AS IDENTITY'
                  ELSE c.is_generated END AS "Generated",
             c.generation_expression AS "GenerationExpression",
             CASE WHEN a.attgenerated = '' OR a.attgenerated = 's' THEN FALSE ELSE TRUE END AS "Virtual",
             CASE a.attstorage
                  WHEN 'p' THEN 'PLAIN'
                  WHEN 'm' THEN 'MAIN'
                  WHEN 'e' THEN 'EXTERNAL'
                  WHEN 'x' THEN 'EXTENDED'
                  ELSE 'DEFAULT' END AS "Storage",
             "SchemaSmith"."ColumnCompression"(a.attrelid, a.attnum) AS "Compression",
             '' AS "OldName"
        FROM temp_tables t
        JOIN information_schema.columns c ON c.table_schema = t."Schema"
                                         AND c.table_name = t."Name"
        JOIN pg_attribute a ON a.attrelid = ("SchemaSmith"."QuoteName"(c.table_schema) ||  '.' || "SchemaSmith"."QuoteName"(c.table_name))::regclass
                           AND a.attname = c.column_name
                           AND NOT a.attisdropped
        WHERE t."Schema" = c.table_schema
          AND t."Name" = c.table_name;

    -- A package from an earlier release can spell a column's type or collation the way extraction used to: an
    -- extension type without its modifier (public.geometry), an array of a public type unqualified (e[]), a collation
    -- by its bare name. Each names what the live column already has, so it takes the live spelling instead of reading
    -- as a change that would strip the modifier. Built-in types are left alone: varchar over a live varchar(20) is a
    -- real change.
    UPDATE temp_columns tc
       SET "DataType" = ec."DataType"
      FROM temp_existing_columns ec
      JOIN pg_attribute a ON a.attrelid = TO_REGCLASS(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
                         AND a.attname = ec."ColumnName" AND NOT a.attisdropped
      JOIN pg_type lt ON lt.oid = a.atttypid
     WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."Name" = ec."ColumnName"
       AND tc."DataType" IS DISTINCT FROM ec."DataType"
       AND POSITION('(' IN tc."DataType") = 0
       AND lt.typnamespace <> 'pg_catalog'::REGNAMESPACE
       AND TO_REGTYPE(tc."DataType") = a.atttypid;

    UPDATE temp_columns tc
       SET "Collation" = ec."Collation"
      FROM temp_existing_columns ec
     WHERE tc."TableSchema" = ec."TableSchema" AND tc."TableName" = ec."TableName" AND tc."Name" = ec."ColumnName"
       AND COALESCE(tc."Collation", '') <> '' AND tc."Collation" IS DISTINCT FROM ec."Collation"
       AND POSITION('"."' IN tc."Collation") = 0
       AND ec."Collation" LIKE '%.' || "SchemaSmith"."QuoteName"(BTRIM(tc."Collation", '"'));

    ------------------------------------------------------------------------------------------------
    -- THE REBUILD DECISION POINT.
    --
    -- WHY HERE. temp_existing_columns -- the only live-column snapshot this procedure takes, and the
    -- thing every column pass below compares against -- was just built one statement above, so column
    -- detection is complete. And nothing has yet touched a table that is STILL DECLARED: the three
    -- ExecuteOrDebug calls above this line drop tables that left the product entirely (and their
    -- inbound keys). The first one that dismantles a dependent object OF a declared table is the
    -- foreign-key drop further down, and a rebuild drops all of those wholesale anyway; a rebuild
    -- inheriting a half-dismantled table would have RebuildTable's pre-rebuild refusals reasoning
    -- about a live state that no longer matches the declared file. Renames land earlier still, in
    -- MissingTableAndColumnQuench, which matters: RebuildTable refuses outright while a table or
    -- column rename is pending, because the copy matches columns by their CURRENT name.
    --
    -- Placing the decision even earlier than the remaining "Collect Existing ..." snapshots is
    -- deliberate on this engine: those snapshots are taken from the live catalog, so taking them AFTER
    -- the rebuild means the drop passes see the post-rebuild reality (indexes, constraints and keys
    -- already gone with the old table) instead of emitting drops for objects that no longer exist.
    --
    -- OPT-IN BY CONSTRUCTION. The election below is built by a WHERE that only an explicit
    -- ALWAYS/THRESHOLD, or an explicit OnOrderMismatch, can satisfy. A package with no RebuildPolicy
    -- anywhere resolves to the domain object's NEVER default with OnOrderMismatch false at every level,
    -- matches nothing, and the loop body never runs: no rebuild,
    -- no statement, nothing added to the run. A rebuild moves user data, so a table that did not ask
    -- for one must never get one, and that has to be structurally true rather than true because the
    -- conditions happen not to match.
    --
    -- WHOLE-OBJECT RESOLUTION. "RebuildPolicySpecified" picks WHICH policy applies -- the table's own,
    -- or the resolved upper-tier one passed in -- and then every field comes from that ONE policy.
    -- Never a per-field COALESCE: a table declaring only { "Mode": "ALWAYS" } must not inherit a
    -- product's Threshold. Mirrors ProductQuench.ResolveCascadedPolicy.
    ------------------------------------------------------------------------------------------------

    ------------------------------------------------------------------------------------------------
    -- COLUMN-ORDER DRIFT, the input to the OnOrderMismatch trigger.
    --
    -- Reordering existing columns is impossible in place on every engine SchemaSmith supports, so a
    -- rebuild is the only mechanism that can converge a table whose columns are in the wrong order.
    -- This pass names the tables where that is true.
    --
    -- DECLARED ORDER IS "_RowId", because that is what RebuildTable orders the shadow's CREATE by.
    -- Detection and repair MUST read the declared order off the same column: if this pass elected on
    -- one definition of "declared order" and the rebuild produced another, the table would be
    -- re-elected on every subsequent deploy and rebuilt forever -- which on this feature means copying
    -- every row of the table, every deploy.
    --
    -- THE COMPARISON IS RELATIVE, NEVER ABSOLUTE. temp_declared_column_order pairs each column's
    -- declared position with its live ordinal_position, and the mismatch test below looks only for an
    -- INVERSION -- two columns whose declared order disagrees with their live order. Comparing the two
    -- positions for EQUALITY instead would be wrong: PostgreSQL derives ordinal_position from attnum,
    -- which keeps the gap left by every column ever dropped, so a table that is correctly ordered but
    -- has ever lost a column would show declared 2 against live 3 and be rebuilt on every deploy --
    -- the infinite-rebuild trap. An inversion test never reads a position's value, only two positions'
    -- order, so a uniform shift by any number of gaps is invisible to it.
    --
    -- THE COMPARED SET IS THE INTERSECTION, which the join produces by construction.
    --   * Declared AND live -- compared. This is the real question.
    --   * Live but NOT declared -- excluded, having no declared position to compare. These are the
    --     columns this run drops by absence (a table RETAINING one cannot reach the election at all:
    --     the suppressed-drop guard in the election's WHERE excludes it), so they will not exist after
    --     the run and must not drag a correctly-ordered table into a rebuild. Including them would
    --     re-elect any table with a retained column forever -- the same loop from the other direction.
    --   * Declared but NOT live -- cannot occur here: MissingTableAndColumnQuench added it earlier in
    --     the same run, so by this line it is live and the join finds it. It needs no special case.
    --     Note this makes a NEW column in a mid-file position a genuine mismatch, correctly: the ADD
    --     appended it to the end, and only a rebuild can move it.
    ------------------------------------------------------------------------------------------------
    -- #242. A generated column's expression is compared in a dozen places downstream (rebuild election, alter
    -- detection, SET EXPRESSION emit, drop/re-add). Patching each one is how a fix looks done and still emits
    -- DDL -- so this neutralises the difference ONCE, at the source: where the mapping says the declared
    -- expression is what produced the live one, the live snapshot adopts the authored text and every later
    -- comparison compares equal. Only the SNAPSHOT is touched; the authored value the ALTER/CREATE paths emit
    -- is untouched, and the recorder reads the catalog directly, so the mapping still stores the real pair.
    UPDATE temp_existing_columns ec
       SET "GenerationExpression" = c."GenerationExpression"
      FROM temp_columns c
     WHERE c."TableSchema" = ec."TableSchema"
       AND c."TableName" = ec."TableName"
       AND c."Name" = ec."ColumnName"
       AND COALESCE(c."GenerationExpression", '') != ''
       AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
       AND "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'COLUMN', c."Name",
             'generated', c."GenerationExpression", COALESCE(ec."GenerationExpression", ''));

    RAISE NOTICE 'Detect declared-vs-deployed column order drift';
    DROP TABLE IF EXISTS temp_declared_column_order;
    CREATE TEMPORARY TABLE temp_declared_column_order AS
      SELECT c."TableSchema", c."TableName", c."_RowId" AS "DeclaredPos", ic.ordinal_position AS "LivePos"
        FROM temp_columns c
        JOIN information_schema.columns ic ON ic.table_schema = c."TableSchema"
                                          AND ic.table_name = c."TableName"
                                          AND ic.column_name = c."Name";

    DROP TABLE IF EXISTS temp_rebuild_order_mismatch;
    CREATE TEMPORARY TABLE temp_rebuild_order_mismatch AS
      SELECT DISTINCT a."TableSchema", a."TableName"
        FROM temp_declared_column_order a
        JOIN temp_declared_column_order b ON b."TableSchema" = a."TableSchema"
                                         AND b."TableName" = a."TableName"
       WHERE a."DeclaredPos" < b."DeclaredPos"
         AND a."LivePos" > b."LivePos";

    RAISE NOTICE 'Elect tables for rebuild';
    -- Materialized rather than iterated straight out of the SELECT, because the loop body DELETEs from
    -- temp_existing_columns and that table is read by the election query itself.
    DROP TABLE IF EXISTS temp_rebuild_election;
    CREATE TEMPORARY TABLE temp_rebuild_election AS
      SELECT p."Schema", p."Name"
        FROM (SELECT t."Schema", t."Name",
                     -- The winning policy, taken WHOLE from one level.
                     UPPER(TRIM(COALESCE(CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyMode" ELSE p_RebuildPolicyMode END, 'NEVER'))) AS "Mode",
                     CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyThreshold" ELSE p_RebuildPolicyThreshold END AS "Threshold",
                     -- OnOrderMismatch COMPOSES with Mode rather than replacing it -- it is one more OR
                     -- arm on the WHERE below, not a fourth Mode value. { "Mode": "THRESHOLD",
                     -- "Threshold": 3, "OnOrderMismatch": true } therefore reads "rebuild once three
                     -- modifications pile up OR once the column order has drifted", and pairing it with
                     -- the NEVER default asks for a rebuild on order drift and nothing else -- the case
                     -- the trigger mainly exists for.
                     COALESCE(CASE WHEN COALESCE(t."RebuildPolicySpecified", FALSE) THEN t."RebuildPolicyOnOrderMismatch" ELSE p_RebuildPolicyOnOrderMismatch END, FALSE) AS "OnOrderMismatch",
                     EXISTS (SELECT 1 FROM temp_rebuild_order_mismatch m
                               WHERE m."TableSchema" = t."Schema" AND m."TableName" = t."Name") AS "OrderMismatch",
                     -- THE THRESHOLD COUNT: column-MODIFICATION passes only, which is what a rebuild
                     -- actually eliminates. The predicate is the one the "Alter Modified Columns" pass
                     -- uses to decide a column needs an ALTER -- MUST stay in lockstep with it (and with
                     -- the two version-gated drop-and-re-add passes, whose columns this deliberately
                     -- counts too: the version tail that carves them OUT of the ALTER pass is omitted
                     -- here, so the count is the same on every server version). Columns that exist only
                     -- in the package (adds) and columns that exist only live (by-absence drops) are not
                     -- counted -- an add is cheap and already applied by MissingTableAndColumnQuench, a
                     -- drop is metadata-only, and index/constraint/statistics churn is not something a
                     -- rebuild saves either. Counting work a rebuild does not save would fire rebuilds
                     -- that cost data movement and buy nothing.
                     (SELECT COUNT(*)
                        FROM temp_columns c
                        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                                     AND ec."TableName" = c."TableName"
                                                     AND ec."ColumnName" = c."Name"
                        WHERE c."TableSchema" = t."Schema" AND c."TableName" = t."Name"
                          AND (REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')
                            OR c."Nullable" != ec."Nullable"
                            OR COALESCE("SchemaSmith"."StripTypeCast"(c."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(ec."Default"), '')
                            OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
                            OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
                            OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
                            OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
                            OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> ''))) AS "ModificationPasses",
                     -- ALWAYS fires on ANY detected column change, which includes a column present live
                     -- but absent from the package -- a rebuild delivers that removal as part of building
                     -- the replacement from the declared definition.
                     (EXISTS (SELECT 1
                                FROM temp_existing_columns ec
                                WHERE ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name"
                                  AND NOT EXISTS (SELECT 1 FROM temp_columns c
                                                    WHERE c."TableSchema" = ec."TableSchema"
                                                      AND c."TableName" = ec."TableName"
                                                      AND c."Name" = ec."ColumnName"))) AS "AnyColumnDrop"
                FROM temp_tables t
                -- A rebuild is a by-absence destroyer: the old table goes whole and only the DECLARED
                -- definition comes back, so anything this run deliberately declined to drop by absence
                -- would go anyway. p_CaptureWouldDrop is set exactly when the environment is in protected
                -- mode (ProductQuench sets CaptureWouldDrop = _protectedMode), which promises to destroy
                -- nothing by absence at all. The second arm is the same promise scoped to one table's
                -- columns: a live column the package no longer declares, whose drop THIS run is
                -- suppressing. Either one outranks the policy -- declining to rebuild costs an in-place
                -- ALTER, rebuilding anyway costs the user the data that protection existed to keep.
                WHERE NOT p_CaptureWouldDrop
                  AND NOT (NOT (p_DropColumnsRemovedFromProduct AND COALESCE(t."DropColumnsRemovedFromProduct", TRUE))
                           AND EXISTS (SELECT 1
                                         FROM temp_existing_columns ec
                                         WHERE ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name"
                                           AND NOT EXISTS (SELECT 1 FROM temp_columns c
                                                             WHERE c."TableSchema" = ec."TableSchema"
                                                               AND c."TableName" = ec."TableName"
                                                               AND c."Name" = ec."ColumnName")))
                  AND EXISTS (SELECT 1 FROM information_schema.tables it
                                WHERE it.table_schema = t."Schema" AND it.table_name = t."Name"
                                  AND it.table_type = 'BASE TABLE')) p
       WHERE (p."Mode" = 'ALWAYS' AND (p."ModificationPasses" > 0 OR p."AnyColumnDrop"))
          OR (p."Mode" = 'THRESHOLD' AND p."Threshold" IS NOT NULL AND p."ModificationPasses" >= p."Threshold")
          -- Deliberately NOT conjoined with any Mode or with a detected column change: drifted column
          -- order is a standing reason to rebuild on its own, and on a table whose columns are merely in
          -- the wrong order there is no column CHANGE to detect -- requiring one would make the trigger
          -- unreachable in exactly the case it was added for.
          OR (p."OnOrderMismatch" AND p."OrderMismatch");

    FOR rebuild_target IN SELECT "Schema", "Name" FROM temp_rebuild_election LOOP
      -- p_WhatIf goes straight through: RebuildTable prints its whole sequence and records 'wouldRebuild'
      -- without executing anything, and it applies its refusals in BOTH modes. So a policy that elects a
      -- rebuild on a BLOCKED table surfaces RebuildTable's refusal as an exception and the quench fails --
      -- deliberately. It does NOT quietly fall back to altering in place: that would let a package ask for
      -- a rebuild and silently get something else, and the states that block a rebuild are exactly the
      -- ones where that difference matters.
      CALL "SchemaSmith"."RebuildTable"(rebuild_target."Schema", rebuild_target."Name", p_WhatIf);
    END LOOP;

    -- BYPASS THE IN-PLACE COLUMN PHASES. Every column pass below joins temp_existing_columns, so removing
    -- a rebuilt table's rows from it is the WHOLE bypass, in one place, instead of a "was it rebuilt?"
    -- test threaded through eight queries where one missed site leaves the table both rebuilt AND altered.
    -- It is also simply true: the replacement was built to the declared definition, so there is no longer
    -- any live column state that differs from it. The one column pass that does not read this snapshot --
    -- "Add New Physical Columns Switched From Generated" -- tests information_schema directly and finds
    -- every declared column already present, so it falls out for the same reason rather than needing its
    -- own guard.
    DELETE FROM temp_existing_columns ec
      WHERE EXISTS (SELECT 1 FROM temp_rebuild_election r
                      WHERE r."Schema" = ec."TableSchema" AND r."Name" = ec."TableName");
    DROP TABLE IF EXISTS temp_rebuild_election;

    RAISE NOTICE 'Collect Existing Index Definitions';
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

    RAISE NOTICE 'Collect Existing Foreign Key Definitions';
    DROP TABLE IF EXISTS temp_existing_foreignkeys;
    CREATE TEMPORARY TABLE temp_existing_foreignkeys AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             con.conname AS "KeyName",
             (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                FROM pg_attribute a
                CROSS JOIN LATERAL UNNEST(con.conkey) WITH ORDINALITY AS u(element, idx)
                WHERE a.attrelid = con.conrelid
                  AND a.attnum = element) AS "Columns",
             fnsp.nspname AS "RelatedTableSchema",
             frel.relname AS "RelatedTable",
             (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                FROM pg_attribute a
                CROSS JOIN LATERAL UNNEST(con.confkey) WITH ORDINALITY AS u(element, idx)
                WHERE a.attrelid = frel.oid
                  AND a.attnum = element) AS "RelatedColumns",
             CASE con.confdeltype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "DeleteAction",
             -- The subset a SET NULL applies to (15+; empty below, where the declared value is folded to empty too).
             "SchemaSmith"."ForeignKeySetNullColumns"(con.oid) AS "SetNullColumns",
             CASE con.confupdtype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "UpdateAction",
             con.condeferrable AS "Deferrable",
             con.condeferred AS "InitiallyDeferred",
             CASE con.confmatchtype WHEN 'f' THEN 'FULL' WHEN 'p' THEN 'PARTIAL' ELSE 'SIMPLE' END AS "MatchType"
        FROM temp_tables t
        JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") ||  '.' || "SchemaSmith"."QuoteName"(t."Name"))
        JOIN pg_catalog.pg_class frel ON frel.oid = con.confrelid
        JOIN pg_catalog.pg_namespace fnsp ON fnsp.oid = frel.relnamespace
        WHERE con.contype = 'f';

    RAISE NOTICE 'Collect Existing Check Constraint Definitions';
    DROP TABLE IF EXISTS temp_existing_checks;
    CREATE TEMPORARY TABLE temp_existing_checks AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             con.conname AS "CheckName",
             -- SAME RULE EXTRACTION USES (GenerateTableJson's check-constraint read), and it has to be:
             -- when the two disagree, a constraint round-trips into a package that the comparison then
             -- reports as changed on every deploy. This was a regex requiring DOUBLE parens, but
             -- pg_get_constraintdef renders SINGLE parens for a bare boolean column or a top-level
             -- function call -- so CHECK (flag) and CHECK (starts_with(tag, 'a')) never had the prefix
             -- stripped and could never compare equal, while CHECK ((length(tag) > 0)) did.
             -- StripParenWrapping counts balanced parens instead of pattern-matching a fixed depth,
             -- so it is right for both shapes. SUBSTRING(... FROM 6) drops the leading "CHECK ".
             "SchemaSmith"."CheckPredicate"(con.oid) AS "Expression",
             COALESCE(con.connoinherit, FALSE) AS "NoInherit",
             "SchemaSmith"."ConstraintEnforced"(con.oid) AS "Enforced"
        FROM temp_tables t
        JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") ||  '.' || "SchemaSmith"."QuoteName"(t."Name"))
        WHERE con.contype = 'c';

    RAISE NOTICE 'Collect Existing Exclude Constraint Definitions';
    DROP TABLE IF EXISTS temp_existing_excludes;
    CREATE TEMPORARY TABLE temp_existing_excludes AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             i.relname AS "ExcludeName",
             (SELECT am.amname FROM pg_am am WHERE i.relam = am.oid AND i.relkind = 'i') AS "AccessMethod",
             -- Each key in the engine's canonical form (operator class, COLLATE, parameters; IndexKeyForms), paired
             -- with its exclusion operator by position; the declared side is normalised to the same form below.
             (SELECT STRING_AGG(k.item || ' WITH ' || COALESCE(nsp.nspname || '.' || o.oprname, o.oprname), ',' ORDER BY k.idx)
                FROM UNNEST("SchemaSmith"."IndexKeyItems"(idx.indexrelid)) WITH ORDINALITY AS k(item, idx)
                LEFT JOIN LATERAL (SELECT (con.conexclop::oid[])[k.idx] AS opr_oid) co ON TRUE
                LEFT JOIN pg_operator o ON o.oid = co.opr_oid
                LEFT JOIN pg_namespace nsp ON nsp.oid = o.oprnamespace AND nsp.nspname != 'pg_catalog') AS "ExcludeColumns",
             COALESCE("SchemaSmith"."StripParenWrapping"(PG_GET_EXPR(idx.indpred, idx.indrelid)), '') AS "FilterExpression",
             COALESCE(con.condeferrable, FALSE) AS "Deferrable",
             COALESCE(con.condeferred, FALSE) AS "InitiallyDeferred",
             -- The backing index's extras: covering columns and every storage parameter (fillfactor included).
             COALESCE((SELECT STRING_AGG(a.attname, ',' ORDER BY u.idx)
                         FROM pg_attribute a
                         CROSS JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS u(element, idx)
                        WHERE a.attrelid = idx.indrelid AND u.idx > idx.indnkeyatts AND a.attnum = u.element), '') AS "IncludeColumns",
             COALESCE((SELECT STRING_AGG(opt, ',' ORDER BY opt) FROM UNNEST(i.reloptions) AS o(opt)), '') AS "StorageParameters"
        FROM temp_tables t
        JOIN pg_index idx ON idx.indrelid = to_regclass("SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name"))
        JOIN pg_class i ON i.oid = idx.indexrelid
        JOIN pg_catalog.pg_constraint con ON con.conrelid = idx.indrelid AND con.conname = i.relname AND con.contype = 'x';

    RAISE NOTICE 'Collect Existing Statistics Definitions';
    DROP TABLE IF EXISTS temp_existing_statistics;
    CREATE TEMPORARY TABLE temp_existing_statistics AS
      SELECT t."Schema" AS "TableSchema",
             t."Name" AS "TableName",
             se.stxname AS "StatisticsName",
             (SELECT sn.nspname FROM pg_namespace sn WHERE sn.oid = se.stxnamespace) AS "StatisticsSchema",
             -- Both definitions in the normalised forms of SchemaSmith.StatisticsDefinitionForms; the declared side
             -- is put through the same functions wherever it is compared.
             "SchemaSmith"."NormalizeStatisticsKind"((SELECT STRING_AGG(CASE k WHEN 'd' THEN 'NDISTINCT' WHEN 'f' THEN 'DEPENDENCIES' WHEN 'm' THEN 'MCV' ELSE NULL END, ',')
                                                       FROM UNNEST(se.stxkind) AS k)) AS "Kind",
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

    -- No-drop protection tier (#270): the FK drop pass below still runs in protected mode but its
    -- by-absence branch is gated by p_DropForeignKeysRemovedFromProduct (forced FALSE), so only
    -- modified (same-name) FKs are dropped. Record the FKs that WOULD be dropped by absence — name
    -- gone from the product, per-table flag still honored — to the ChangeAudit seam as 'dropSuppressed'.
    -- Mirrors the drop pass's removed-from-package branch (NOT EXISTS same-name + per-table flag).
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture foreign keys suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'dropSuppressed'
          FROM temp_existing_foreignkeys ek
          JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                             AND tt."Name" = ek."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_fks fk
                              WHERE ek."TableSchema" = fk."TableSchema"
                                AND ek."TableName" = fk."TableName"
                                AND ek."KeyName" = fk."Name"
                                AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                                AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                                AND ek."RelatedTable" = fk."RelatedTable"
                                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                                AND ek."DeleteAction" = fk."DeleteAction"
                                AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType"), ''), 'SIMPLE'))
            AND NOT EXISTS (SELECT 1
                              FROM temp_fks fk2
                              WHERE ek."TableSchema" = fk2."TableSchema"
                                AND ek."TableName" = fk2."TableName"
                                AND ek."KeyName" = fk2."Name")
            AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Modified or Removed Foreign Keys';
    SELECT STRING_AGG('RAISE NOTICE ''  Foreign Key ' || ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName" || ' no longer in product'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ek."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ek."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ek."KeyName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName" || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_foreignkeys ek
      JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                         AND tt."Name" = ek."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_fks fk
                          WHERE ek."TableSchema" = fk."TableSchema"
                            AND ek."TableName" = fk."TableName"
                            AND ek."KeyName" = fk."Name"
                            AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                            AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                            AND ek."RelatedTable" = fk."RelatedTable"
                            AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                            AND ek."DeleteAction" = fk."DeleteAction"
                            AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType"), ''), 'SIMPLE'))
        -- Split modified vs removed: a same-named FK whose definition changed is dropped
        -- unconditionally (the create-missing pass recreates it); a FK whose name is gone
        -- from the product is a by-absence removal, gated by the cascade flag.
        AND (EXISTS (SELECT 1
                       FROM temp_fks fk2
                       WHERE ek."TableSchema" = fk2."TableSchema"
                         AND ek."TableName" = fk2."TableName"
                         AND ek."KeyName" = fk2."Name")
             OR (p_DropForeignKeysRemovedFromProduct AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)))
        -- WhatIf drops nothing, so a key the inbound pass would drop is still here; preview it once.
        AND (NOT p_WhatIf OR NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                          WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop'
                                            AND a."ObjectName" = ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'foreignKey'/'dropped' audit above; same source/predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'wouldDrop'
          FROM temp_existing_foreignkeys ek
          JOIN temp_tables tt ON tt."Schema" = ek."TableSchema"
                             AND tt."Name" = ek."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_fks fk
                              WHERE ek."TableSchema" = fk."TableSchema"
                                AND ek."TableName" = fk."TableName"
                                AND ek."KeyName" = fk."Name"
                                AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                                AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                                AND ek."RelatedTable" = fk."RelatedTable"
                                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                                AND ek."DeleteAction" = fk."DeleteAction"
                                AND ek."UpdateAction" = fk."UpdateAction"
                                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType"), ''), 'SIMPLE'))
            AND (EXISTS (SELECT 1
                           FROM temp_fks fk2
                           WHERE ek."TableSchema" = fk2."TableSchema"
                             AND ek."TableName" = fk2."TableName"
                             AND ek."KeyName" = fk2."Name")
                 OR (p_DropForeignKeysRemovedFromProduct AND COALESCE(tt."DropForeignKeysRemovedFromProduct", TRUE)))
        -- WhatIf drops nothing, so a key the inbound pass would drop is still here; preview it once.
        AND (NOT p_WhatIf OR NOT EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                          WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop'
                                            AND a."ObjectName" = ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName"));
    END IF;

    -- A changed DEFERRABLE / INITIALLY DEFERRED is applied in place: ALTER CONSTRAINT changes it without re-validating
    -- the rows, which a drop and re-create would. Only keys the pass above left standing, so every other attribute agrees.
    RAISE NOTICE 'Alter Foreign Key Deferral';
    SELECT STRING_AGG('ALTER TABLE ' || "SchemaSmith"."QuoteName"(ek."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ek."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(ek."KeyName") ||
                      CASE WHEN fk."Deferrable" THEN ' DEFERRABLE' || CASE WHEN fk."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE ' INITIALLY IMMEDIATE' END
                           ELSE ' NOT DEFERRABLE' END || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ''' || ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName" || ''', ''modified'');', CHR(10))
      INTO sql_script
      FROM temp_existing_foreignkeys ek
      JOIN temp_fks fk ON ek."TableSchema" = fk."TableSchema"
                      AND ek."TableName" = fk."TableName"
                      AND ek."KeyName" = fk."Name"
                      AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                      AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                      AND ek."RelatedTable" = fk."RelatedTable"
                      AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                      AND ek."DeleteAction" = fk."DeleteAction"
                      AND ek."UpdateAction" = fk."UpdateAction"
                      AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                      AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType"), ''), 'SIMPLE')
     WHERE ek."Deferrable" <> fk."Deferrable"
        OR (fk."Deferrable" AND ek."InitiallyDeferred" <> fk."InitiallyDeferred");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'foreignKey', ek."TableSchema" || '.' || ek."TableName" || '.' || ek."KeyName", 'wouldModify'
          FROM temp_existing_foreignkeys ek
          JOIN temp_fks fk ON ek."TableSchema" = fk."TableSchema"
                          AND ek."TableName" = fk."TableName"
                          AND ek."KeyName" = fk."Name"
                          AND ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                          AND ek."RelatedTableSchema" = fk."RelatedTableSchema"
                          AND ek."RelatedTable" = fk."RelatedTable"
                          AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                          AND ek."DeleteAction" = fk."DeleteAction"
                          AND ek."UpdateAction" = fk."UpdateAction"
                          AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                          AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType"), ''), 'SIMPLE')
         WHERE ek."Deferrable" <> fk."Deferrable"
            OR (fk."Deferrable" AND ek."InitiallyDeferred" <> fk."InitiallyDeferred");
    END IF;

    -- No-drop protection tier (#270): record check constraints that WOULD be dropped by absence —
    -- name gone from the product, per-table flag still honored — as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch, keeping the column-level-check (CK_<table>_<column>)
    -- exclusion so a column-owned check is never mis-attributed to the table-level pass.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture check constraints suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName", 'dropSuppressed'
          FROM temp_existing_checks ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_checks c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."CheckName" = c."Name"
                                AND (ec."Expression" = c."Expression"
                                     -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                     OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                          'expression', c."Expression", ec."Expression")))
            AND NOT EXISTS (SELECT 1
                              FROM temp_columns col
                              WHERE col."TableSchema" = ec."TableSchema"
                                AND col."TableName" = ec."TableName"
                                AND NULLIF(col."CheckExpression", '') IS NOT NULL
                                AND ec."CheckName" = 'CK_' || col."TableName" || '_' || col."Name")
            AND NOT EXISTS (SELECT 1
                              FROM temp_checks c2
                              WHERE ec."TableSchema" = c2."TableSchema"
                                AND ec."TableName" = c2."TableName"
                                AND ec."CheckName" = c2."Name")
            AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Modified or Removed Check Constraints';
    SELECT STRING_AGG('RAISE NOTICE ''  Check Constraint ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName" || ' modified or no longer in product'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."CheckName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''constraint'', ''' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName" || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_checks ec
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                         AND tt."Name" = ec."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_checks c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."CheckName" = c."Name"
                            -- NO INHERIT and, on a check, NOT ENFORCED are create-time state (PostgreSQL cannot alter a check's
                            -- enforceability): a change is a drop and re-create. Below 18 a check is always enforced, so a
                            -- declared false is the degrade, not a difference.
                            AND ec."NoInherit" = c."NoInherit"
                            AND (c."EnforcedDeclared" IS NULL OR ec."Enforced" = (c."Enforced" OR "SchemaSmith"."ServerVersionNum"() < 18))
                            AND (ec."Expression" = c."Expression"
                                 -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                 OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                      'expression', c."Expression", ec."Expression")))
        -- Column-level checks (CK_<table>_<column>) are owned by the column pass below, not the
        -- table-level CheckConstraints array; excluding them here prevents a phantom drop on every run.
        AND NOT EXISTS (SELECT 1
                          FROM temp_columns col
                          WHERE col."TableSchema" = ec."TableSchema"
                            AND col."TableName" = ec."TableName"
                            AND NULLIF(col."CheckExpression", '') IS NOT NULL
                            AND ec."CheckName" = 'CK_' || col."TableName" || '_' || col."Name")
        -- Split modified vs removed: a same-named check whose expression changed is dropped
        -- unconditionally (the create pass re-adds it); a check whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag.
        AND (EXISTS (SELECT 1
                       FROM temp_checks c2
                       WHERE ec."TableSchema" = c2."TableSchema"
                         AND ec."TableName" = c2."TableName"
                         AND ec."CheckName" = c2."Name")
             OR (p_DropCheckConstraintsRemovedFromProduct AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'constraint'/'dropped' (check) audit above; same predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName", 'wouldDrop'
          FROM temp_existing_checks ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_checks c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."CheckName" = c."Name"
                                AND (ec."Expression" = c."Expression"
                                     -- #242: PostgreSQL rewrites what it stores, so ask what was applied before calling the text a change.
                                     OR "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'CHECK', c."Name",
                                          'expression', c."Expression", ec."Expression")))
            AND NOT EXISTS (SELECT 1
                              FROM temp_columns col
                              WHERE col."TableSchema" = ec."TableSchema"
                                AND col."TableName" = ec."TableName"
                                AND NULLIF(col."CheckExpression", '') IS NOT NULL
                                AND ec."CheckName" = 'CK_' || col."TableName" || '_' || col."Name")
            AND (EXISTS (SELECT 1
                           FROM temp_checks c2
                           WHERE ec."TableSchema" = c2."TableSchema"
                             AND ec."TableName" = c2."TableName"
                             AND ec."CheckName" = c2."Name")
                 OR (p_DropCheckConstraintsRemovedFromProduct AND COALESCE(tt."DropCheckConstraintsRemovedFromProduct", TRUE)));
    END IF;

    RAISE NOTICE 'Drop Modified Column Check Constraints';
    -- A column-check (CK_<table>_<column>) whose live, normalized definition differs from the desired
    -- CheckExpression is dropped here so the create pass re-adds it with the new expression. Reuses the
    -- SAME pg_get_constraintdef normalization (temp_existing_checks."Expression") as the table-level
    -- compare above, so an unchanged expression compares equal and is left untouched (idempotent).
    SELECT STRING_AGG('RAISE NOTICE ''  Column Check Constraint ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."CheckName" || ' modified'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."CheckName") || ' CASCADE;', CHR(10))
      INTO sql_script
      FROM temp_existing_checks ec
      JOIN temp_columns col ON col."TableSchema" = ec."TableSchema"
                           AND col."TableName" = ec."TableName"
                           AND NULLIF(col."CheckExpression", '') IS NOT NULL
                           AND ec."CheckName" = 'CK_' || col."TableName" || '_' || col."Name"
      WHERE ec."Expression" != col."CheckExpression"
        -- #242: the texts differ, but they always differ once the engine has rewritten the expression
        -- (starts_with(tag, 'a') comes back as starts_with(tag, 'a'::text)). Ask what was actually applied
        -- before calling it a change.
        AND NOT "SchemaSmith"."ExpressionMapUnchanged"(ec."TableSchema", ec."TableName", 'CHECK', ec."CheckName",
              'expression', col."CheckExpression", ec."Expression");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- No-drop protection tier (#270): record statistics objects that WOULD be dropped by absence —
    -- name gone from the product, per-table flag still honored — as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch. Statistics are schema-scoped, so the object name follows the
    -- pass's own notice form (schema.statisticsName); the drop pass emits no 'dropped' audit row.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture statistics suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'statistic', es."TableSchema" || '.' || es."StatisticsName", 'dropSuppressed'
          FROM temp_existing_statistics es
          JOIN temp_tables tt ON tt."Schema" = es."TableSchema"
                             AND tt."Name" = es."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_statistics ts
                              WHERE es."TableSchema" = ts."TableSchema"
                                AND es."TableName" = ts."TableName"
                                AND es."StatisticsName" = ts."Name"
                                AND es."Kind" = "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
                                AND es."StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns"))
            AND NOT EXISTS (SELECT 1
                              FROM temp_statistics ts2
                              WHERE es."TableSchema" = ts2."TableSchema"
                                AND es."TableName" = ts2."TableName"
                                AND es."StatisticsName" = ts2."Name")
            AND COALESCE(tt."DropStatisticsRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Modified or Removed Statistics';
    SELECT STRING_AGG('RAISE NOTICE ''  Statistics ' || es."TableSchema" || '.' || es."StatisticsName" || ' modified or no longer in product'';' || CHR(10) ||
                      'DROP STATISTICS IF EXISTS ' || "SchemaSmith"."QuoteName"(es."StatisticsSchema") || '.' || "SchemaSmith"."QuoteName"(es."StatisticsName") || ' CASCADE;', CHR(10))
      INTO sql_script
      FROM temp_existing_statistics es
      JOIN temp_tables tt ON tt."Schema" = es."TableSchema"
                         AND tt."Name" = es."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_statistics ts
                          WHERE es."TableSchema" = ts."TableSchema"
                            AND es."TableName" = ts."TableName"
                            AND es."StatisticsName" = ts."Name"
                            AND es."Kind" = "SchemaSmith"."NormalizeStatisticsKind"(ts."Kind")
                            AND es."StatisticsColumns" = "SchemaSmith"."NormalizeStatisticsColumnList"(ts."StatisticsColumns"))
        -- Split modified vs removed: a same-named statistics object whose definition changed is
        -- dropped unconditionally (the create pass re-adds it); one whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag + per-table tightening.
        AND (EXISTS (SELECT 1
                       FROM temp_statistics ts2
                       WHERE es."TableSchema" = ts2."TableSchema"
                         AND es."TableName" = ts2."TableName"
                         AND es."StatisticsName" = ts2."Name")
             OR (p_DropStatisticsRemovedFromProduct AND COALESCE(tt."DropStatisticsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- No-drop protection tier (#270): record exclude constraints that WOULD be dropped by absence —
    -- name gone from the product, per-table flag still honored — as 'dropSuppressed'. Mirrors the drop
    -- pass's removed-from-package branch. Object name follows the pass's own notice form
    -- (schema.table.excludeName); the drop pass emits no 'dropped' audit row, ObjectType 'constraint'.
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture exclude constraints suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'constraint', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ExcludeName", 'dropSuppressed'
          FROM temp_existing_excludes ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_excludes c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."ExcludeName" = c."Name"
                                AND (ec."AccessMethod" = c."AccessMethod" OR c."AccessMethod" = '')
                                AND ec."ExcludeColumns" = (SELECT STRING_AGG("SchemaSmith"."IndexKeyDeclared"(c."TableSchema", c."TableName", c."AccessMethod", (celem ->> 'Column')::TEXT) || ' WITH ' || (celem ->> 'Operator')::TEXT, ',')
                                                             FROM JSON_ARRAY_ELEMENTS(c."ExcludeColumns"::JSON) AS celem)
                                AND ec."IncludeColumns" = "SchemaSmith"."NormalizeIndexColumnList"(c."IncludeColumns")
                                AND ec."StorageParameters" = c."StorageParameters"
                                AND ec."FilterExpression" = c."FilterExpression"
                                AND ec."Deferrable" = c."Deferrable"
                                AND ec."InitiallyDeferred" = c."InitiallyDeferred")
            AND NOT EXISTS (SELECT 1
                              FROM temp_excludes c2
                              WHERE ec."TableSchema" = c2."TableSchema"
                                AND ec."TableName" = c2."TableName"
                                AND ec."ExcludeName" = c2."Name")
            AND COALESCE(tt."DropExcludeConstraintsRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Modified or Removed Exclude Constraints';
    SELECT STRING_AGG('RAISE NOTICE ''  Exclude Constraint ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ExcludeName" || ' modified or no longer in product'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ExcludeName") || ' CASCADE;', CHR(10))
      INTO sql_script
      FROM temp_existing_excludes ec
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                         AND tt."Name" = ec."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_excludes c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."ExcludeName" = c."Name"
                            AND (ec."AccessMethod" = c."AccessMethod" OR c."AccessMethod" = '')
                            AND ec."ExcludeColumns" = (SELECT STRING_AGG("SchemaSmith"."IndexKeyDeclared"(c."TableSchema", c."TableName", c."AccessMethod", (celem ->> 'Column')::TEXT) || ' WITH ' || (celem ->> 'Operator')::TEXT, ',')
                                                         FROM JSON_ARRAY_ELEMENTS(c."ExcludeColumns"::JSON) AS celem)
                            AND ec."IncludeColumns" = "SchemaSmith"."NormalizeIndexColumnList"(c."IncludeColumns")
                            AND ec."StorageParameters" = c."StorageParameters"
                            AND ec."FilterExpression" = c."FilterExpression"
                            AND ec."Deferrable" = c."Deferrable"
                            AND ec."InitiallyDeferred" = c."InitiallyDeferred")
        -- Split modified vs removed: a same-named exclude constraint whose definition changed is
        -- dropped unconditionally (the create pass re-adds it); one whose name is gone from the
        -- product is a by-absence removal, gated by the cascade flag + per-table tightening.
        AND (EXISTS (SELECT 1
                       FROM temp_excludes c2
                       WHERE ec."TableSchema" = c2."TableSchema"
                         AND ec."TableName" = c2."TableName"
                         AND ec."ExcludeName" = c2."Name")
             OR (p_DropExcludeConstraintsRemovedFromProduct AND COALESCE(tt."DropExcludeConstraintsRemovedFromProduct", TRUE)));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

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
                         AND "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") = ei."IndexColumns"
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
                            AND i."Name" = ei."IndexName");
    SELECT STRING_AGG('RAISE NOTICE ''  Renaming ' || CASE WHEN rn."PrimaryKey" OR rn."UniqueConstraint" THEN 'Constraint' ELSE 'Index' END || ' ' || rn."TableSchema" || '.' || rn."TableName" || '.' || rn."OldName" || ' to ' || rn."NewName" || ''';' || CHR(10) ||
                      CASE WHEN NOT (rn."PrimaryKey" OR rn."UniqueConstraint")
                           THEN 'ALTER INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."OldName") || ' RENAME TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';'
                           ELSE 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(rn."TableSchema") || '.' || "SchemaSmith"."QuoteName"(rn."TableName") || ' RENAME CONSTRAINT ' || "SchemaSmith"."QuoteName"(rn."OldName") || ' TO ' || "SchemaSmith"."QuoteName"(rn."NewName") || ';' END, CHR(10))
      INTO sql_script
      FROM temp_index_renames rn;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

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
                            -- A storage-parameter change rebuilds the index (hnsw m and ivfflat lists cannot
                            -- be ALTERed in place), so it drops here and the missing-index pass recreates it.
                            OR COALESCE(i."StorageParameters", '') != COALESCE(ei."StorageParameters", '')
                            -- An invalid index (a failed CONCURRENTLY build) is present by name and used by nothing:
                            -- not the declared index, so it is dropped and the declared one created.
                            OR NOT ei."Valid"))
           OR (p_DropIndexesRemovedFromProduct -- Index Removed from Product Definition (gated)
               AND COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE)
               AND EXISTS (SELECT 1
                        FROM temp_product_ownership tp
                        WHERE tp."IndexName" = ei."IndexName"
                          AND tp."Schema" = ei."TableSchema"
                          AND tp."TableName" = ei."TableName"
                          AND NOT EXISTS (SELECT 1
                                            FROM temp_indexes i
                                            WHERE i."TableSchema" = ei."TableSchema"
                                              AND i."TableName" = ei."TableName"
                                              AND i."Name" = ei."IndexName"))));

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
            AND (NOT EXISTS (SELECT 1 -- Unknown Index (minus the p_DropUnknownIndexes gate)
                              FROM temp_indexes i
                              WHERE i."TableSchema" = ei."TableSchema"
                                AND i."TableName" = ei."TableName"
                                AND i."Name" = ei."IndexName")
             OR (COALESCE((SELECT tt."DropIndexesRemovedFromProduct" FROM temp_tables tt WHERE tt."Schema" = ei."TableSchema" AND tt."Name" = ei."TableName"), TRUE) -- Index Removed from Product (minus the p_DropIndexesRemovedFromProduct gate; per-table opt-out kept)
                 AND EXISTS (SELECT 1
                               FROM temp_product_ownership tp
                               WHERE tp."IndexName" = ei."IndexName"
                                 AND tp."Schema" = ei."TableSchema"
                                 AND tp."TableName" = ei."TableName")
                 AND NOT EXISTS (SELECT 1
                                   FROM temp_indexes i
                                   WHERE i."TableSchema" = ei."TableSchema"
                                     AND i."TableName" = ei."TableName"
                                     AND i."Name" = ei."IndexName")));
    END IF;

    -- A foreign key this deploy will not re-create references an index it would drop or change. Dropping a constraint
    -- CASCADE took the key with it for good, and a plain unique index a key references cannot be dropped at all, so the
    -- index is kept as it is.
    DROP TABLE IF EXISTS temp_indexes_kept_for_fks;
    CREATE TEMPORARY TABLE temp_indexes_kept_for_fks AS
      SELECT DISTINCT ti."TableSchema", ti."TableName", ti."IndexName",
             fkn.nspname || '.' || fkr.relname || '.' || fkc.conname AS "KeyName"
        FROM temp_indexes_to_drop ti
        JOIN pg_namespace icn ON icn.nspname = ti."TableSchema"
        JOIN pg_class ic ON ic.relnamespace = icn.oid AND ic.relname = ti."IndexName" AND ic.relkind = 'i'
        JOIN pg_constraint fkc ON fkc.contype = 'f' AND fkc.conindid = ic.oid
        JOIN pg_class fkr ON fkr.oid = fkc.conrelid
        JOIN pg_namespace fkn ON fkn.oid = fkr.relnamespace
        WHERE TRUE
          -- A key the package declares is dropped with the constraint and put back by ForeignKeyQuench.
          AND NOT EXISTS (SELECT 1 FROM temp_fks f
                          WHERE f."TableSchema" = fkn.nspname AND f."TableName" = fkr.relname AND f."Name" = fkc.conname);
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

    RAISE NOTICE 'Drop Unknown, Removed, and Modified Indexes';
    -- OnlineApply: an index the package no longer declares is dropped CONCURRENTLY after this procedure. A changed one
    -- is dropped here, because the missing-index pass builds it again only once it is gone.
    UPDATE temp_indexes_to_drop ti
       SET "Online" = TRUE
     WHERE NOT ti."IsConstraint"
       AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                        WHERE i."TableSchema" = ti."TableSchema" AND i."TableName" = ti."TableName" AND i."Name" = ti."IndexName")
       AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, ti."TableSchema", ti."TableName", 'index') = 'online';
    SELECT STRING_AGG(CASE WHEN ti."Online"
                           THEN 'RAISE NOTICE ''  Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' (online, after this pass)'';' || CHR(10) ||
                                CASE WHEN p_WhatIf THEN d."Statement"
                                     ELSE 'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Dropping Index ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ' concurrently') || ', ' ||
                                          quote_literal(d."Statement") || ', NULL, ' ||
                                          quote_literal('INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''index'', ''' ||
                                                        ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''', ''dropped'', ''online'');') || ');' END
                           ELSE 'RAISE NOTICE ''  Dropping ' || CASE WHEN "IsConstraint" THEN 'Constraint' ELSE 'Index' END || ' ' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''';' || CHR(10) ||
                                CASE WHEN "IsConstraint"
                                     THEN 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."TableName") || ' DROP CONSTRAINT IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."IndexName") || ' CASCADE;'
                                     ELSE 'DROP INDEX IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' END || CHR(10) ||
                                'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END || ''', ''' || ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName" || ''', ''dropped'');'
                      END, CHR(10))
      INTO sql_script
      FROM temp_indexes_to_drop ti
      CROSS JOIN LATERAL (SELECT 'DROP INDEX CONCURRENTLY IF EXISTS ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."IndexName") || ';' AS "Statement") d;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'index'/'constraint' 'dropped' audit above; same source.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
        SELECT pg_backend_pid(), CASE WHEN "IsConstraint" THEN 'constraint' ELSE 'index' END,
               ti."TableSchema" || '.' || ti."TableName" || '.' || ti."IndexName", 'wouldDrop',
               CASE WHEN ti."Online" THEN 'online' END
          FROM temp_indexes_to_drop ti;
    END IF;

    -- Every drop has run, so a declared index or constraint missing now is one this deploy builds.
    CALL "SchemaSmith"."RefuseUnmetOnlineRequire"(p_OnlineApply, p_WhatIf, FALSE);

    -- No-drop protection tier (#270): the column drop pass below is gated inline by
    -- p_DropColumnsRemovedFromProduct (forced FALSE in protected mode), so it drops nothing. Record
    -- the columns that WOULD be dropped by absence — gone from the product, per-table flag still
    -- honored — as 'dropSuppressed'. This is a straight by-absence pass (no modified branch).
    IF p_CaptureWouldDrop THEN
      RAISE NOTICE 'Capture columns suppressed by PreventDrop (would drop by absence)';
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'dropSuppressed'
          FROM temp_existing_columns ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_columns c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."ColumnName" = c."Name")
            AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
    END IF;
    RAISE NOTICE 'Drop Columns No Longer Part of The Product Definition';
    SELECT STRING_AGG('RAISE NOTICE ''  Column ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ' no longer in product'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_columns ec
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                         AND tt."Name" = ec."TableName"
      WHERE NOT EXISTS (SELECT 1
                          FROM temp_columns c
                          WHERE ec."TableSchema" = c."TableSchema"
                            AND ec."TableName" = c."TableName"
                            AND ec."ColumnName" = c."Name")
        AND p_DropColumnsRemovedFromProduct
        AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- #363: WhatIf twin of the embedded 'column'/'dropped' audit above; same source/predicate.
    IF p_WhatIf THEN
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'wouldDrop'
          FROM temp_existing_columns ec
          JOIN temp_tables tt ON tt."Schema" = ec."TableSchema"
                             AND tt."Name" = ec."TableName"
          WHERE NOT EXISTS (SELECT 1
                              FROM temp_columns c
                              WHERE ec."TableSchema" = c."TableSchema"
                                AND ec."TableName" = c."TableName"
                                AND ec."ColumnName" = c."Name")
            AND p_DropColumnsRemovedFromProduct
            AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
    END IF;

    RAISE NOTICE 'Fixup Any Modified Index Fill Factors';
    SELECT STRING_AGG('RAISE NOTICE ''  Modify Fillfactor for ' || ti."TableSchema" || '.' || ti."Name" || ''';' || CHR(10) ||
                      'ALTER INDEX ' || "SchemaSmith"."QuoteName"(ti."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ti."Name") || ' SET (fillfactor = ' || ti."FillFactor" || ');', CHR(10))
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
        -- Positive gate, not a deny-list: an extension AM (e.g. pgvector's hnsw/ivfflat) can't be
        -- enumerated in advance, so allow-listing the AMs verified to accept fillfactor fails safe
        -- (skip the ALTER) instead of failing loud (PostgreSQL's "unrecognized parameter" error).
        AND COALESCE(ti."AccessMethod", 'btree') IN ('btree', 'gist', 'hash', 'spgist');
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Drop Generated Columns Referencing Columns That Are Changing Data Type';
    SELECT STRING_AGG('RAISE NOTICE ''  Column ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ' affected by type change'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;', CHR(10))
      INTO sql_script
      FROM temp_existing_columns ec
      WHERE ec."Generated" = 'ALWAYS'
        AND EXISTS (SELECT 1
                      FROM temp_columns c
                      JOIN temp_existing_columns ec2 ON ec2."TableSchema" = c."TableSchema"
                                                    AND ec2."TableName" = c."TableName"
                                                    AND ec2."ColumnName" = c."Name"                                                    
                      WHERE c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND ((c."Name" = ec."ColumnName" AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'))
                          OR (c."Name" = ec."ColumnName" AND ec."Virtual" AND c."GenerationExpression" = '')
                          OR (c."Name" != ec."ColumnName" AND (REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec2."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') OR COALESCE(ec2."Collation", '') != COALESCE(c."Collation", '')) AND ec."GenerationExpression" LIKE '%' || c."Name" || '%')))
         AND EXISTS (SELECT 1
                       FROM information_schema.columns ic
                       WHERE ic.table_schema = ec."TableSchema"
                         AND ic.table_name = ec."TableName"
                         AND ic.column_name = ec."ColumnName");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Drop Columns Changing to Generated';
    SELECT STRING_AGG('RAISE NOTICE ''  Column ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ' now generated'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;', CHR(10))
    INTO sql_script
    FROM temp_existing_columns ec
    JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND c."Name" = ec."ColumnName"
                        AND c."Generated" = 'ALWAYS'
    WHERE ec."Generated" = 'NEVER'
      AND EXISTS (SELECT 1
                  FROM information_schema.columns ic
                  WHERE ic.table_schema = ec."TableSchema"
                    AND ic.table_name = ec."TableName"
                    AND ic.column_name = ec."ColumnName");
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- STORED <-> VIRTUAL has no ALTER, so the column is dropped here and the create pass adds it back as declared. A
    -- generated column holds nothing of its own, so nothing is lost. Only from 18: below it there is no VIRTUAL to keep,
    -- and the create pass skips a declared VIRTUAL there, so a drop would lose the column.
    IF "SchemaSmith"."ServerVersionNum"() >= 18 THEN
      RAISE NOTICE 'Drop Generated Columns Changing Between STORED and VIRTUAL';
      SELECT STRING_AGG('RAISE NOTICE ''  Column ' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ' becomes ' || CASE WHEN c."Virtual" THEN 'VIRTUAL' ELSE 'STORED' END || ''';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(ec."TableSchema") || '.' || "SchemaSmith"."QuoteName"(ec."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(ec."ColumnName") || ' CASCADE;' || CHR(10) ||
                        'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''column'', ''' || ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName" || ''', ''dropped'');', CHR(10))
        INTO sql_script
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                           AND c."TableName" = ec."TableName"
                           AND c."Name" = ec."ColumnName"
                           AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
       WHERE ec."Generated" = 'ALWAYS'
         AND c."Virtual" <> ec."Virtual";
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
      IF p_WhatIf THEN
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'column', ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName", 'wouldDrop'
            FROM temp_existing_columns ec
            JOIN temp_columns c ON c."TableSchema" = ec."TableSchema"
                               AND c."TableName" = ec."TableName"
                               AND c."Name" = ec."ColumnName"
                               AND c."Generated" = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
           WHERE ec."Generated" = 'ALWAYS'
             AND c."Virtual" <> ec."Virtual";
      END IF;
    END IF;

    DELETE FROM temp_existing_columns ec
      WHERE NOT EXISTS (SELECT 1
                          FROM information_schema.columns ic
                          WHERE ic.table_schema = ec."TableSchema"
                            AND ic.table_name = ec."TableName"
                            AND ic.column_name = ec."ColumnName");


    -- The objects a column type change must take down and put back: views and materialized views (pg_rewrite), SQL-standard
    -- routines (pg_proc, PostgreSQL 14) and row-level security policies (pg_policy) that read a column whose type changes.
    -- Only what the package declares can be put back -- a view or routine by its script, a materialized view or a policy
    -- by its declaration -- so when the deploy says what it declares (temp_declared_modules, staged by SchemaQuench), a
    -- dependent it does not declare stops the deploy by name before anything is dropped, as SQL Server's schema-bound
    -- dependents do. Dropping it would lose it.
    DROP TABLE IF EXISTS temp_type_change_dependents;
    CREATE TEMPORARY TABLE temp_type_change_dependents AS
      SELECT DISTINCT dep.*
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_class ref_obj ON ref_obj.oid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
        JOIN pg_attribute ref_attr ON ref_attr.attrelid = ref_obj.oid AND ref_attr.attname = ec."ColumnName"
        JOIN pg_depend d ON d.refclassid = 'pg_class'::regclass AND d.refobjid = ref_obj.oid AND d.refobjsubid = ref_attr.attnum
        CROSS JOIN LATERAL (
          SELECT CASE vc.relkind WHEN 'm' THEN 'materialized view' ELSE 'view' END AS "Kind", vn.nspname AS "Schema", vc.relname AS "Name", NULL::TEXT AS "OnTable"
            FROM pg_rewrite r JOIN pg_class vc ON vc.oid = r.ev_class JOIN pg_namespace vn ON vn.oid = vc.relnamespace
           WHERE d.classid = 'pg_rewrite'::regclass AND r.oid = d.objid AND r.rulename = '_RETURN' AND vc.oid <> ref_obj.oid
          UNION ALL
          SELECT CASE p.prokind WHEN 'p' THEN 'procedure' ELSE 'function' END, pn.nspname, p.proname, NULL
            FROM pg_proc p JOIN pg_namespace pn ON pn.oid = p.pronamespace
           WHERE d.classid = 'pg_proc'::regclass AND p.oid = d.objid
          UNION ALL
          SELECT 'policy', ec."TableSchema", pol.polname, ec."TableName"
            FROM pg_policy pol
           WHERE d.classid = 'pg_policy'::regclass AND pol.oid = d.objid) dep
       WHERE REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC');

    IF to_regclass('pg_temp.temp_declared_modules') IS NOT NULL THEN
      SELECT STRING_AGG(dep."Kind" || ' ' || dep."Schema" || '.' || dep."Name", ', ' ORDER BY dep."Kind", dep."Schema", dep."Name")
        INTO undeclared_dependents
        FROM temp_type_change_dependents dep
       WHERE (dep."Kind" <> 'policy'
              AND NOT EXISTS (SELECT 1 FROM temp_declared_modules m WHERE m."Schema" = dep."Schema" AND m."Name" = dep."Name"))
          OR (dep."Kind" = 'policy'
              AND NOT EXISTS (SELECT 1 FROM temp_policies tp WHERE tp."TableSchema" = dep."Schema" AND tp."TableName" = dep."OnTable" AND tp."Name" = dep."Name"));
      IF undeclared_dependents IS NOT NULL THEN
        RAISE EXCEPTION 'A column type change in this package has to drop and re-create what reads that column, and the package does not declare: %. Declare it in the package so it can be put back, or drop it in a Before script. Nothing was changed.', undeclared_dependents;
      END IF;
    END IF;

    -- A DROP takes the object's privileges, owner and comments with it, and the script or declaration that re-creates it
    -- does not carry them. They are captured here and put back by SchemaQuench once the run has re-created the object.
    IF NOT p_WhatIf AND to_regclass('pg_temp.temp_preserved_module_permissions') IS NOT NULL THEN
      INSERT INTO temp_preserved_module_permissions ("ObjectType", "Schema", "Name", "Script")
        SELECT cap."ObjectType", cap."Schema", cap."Name", cap."Script"
          FROM (SELECT CASE dep."Kind" WHEN 'materialized view' THEN 'matview' ELSE dep."Kind" END AS "ObjectType",
                       dep."Schema", dep."Name",
                       "SchemaSmith"."CapturePermissions"(dep."Schema", dep."Name", UPPER(dep."Kind")) AS "Script"
                  FROM (SELECT DISTINCT "Kind", "Schema", "Name" FROM temp_type_change_dependents WHERE "Kind" <> 'policy') dep) cap
         WHERE cap."Script" IS NOT NULL;
    END IF;

    -- Declared policies over a type-changing column: dropped here, created again by MissingIndexesAndConstraintsQuench.
    SELECT STRING_AGG('RAISE NOTICE ''  Dropping Policy ' || REPLACE(dep."Name", '''', '''''') || ' on ' || REPLACE(dep."Schema" || '.' || dep."OnTable", '''', '''''') || ''';' || CHR(10) ||
                      'DROP POLICY IF EXISTS ' || QUOTE_IDENT(dep."Name") || ' ON ' || QUOTE_IDENT(dep."Schema") || '.' || QUOTE_IDENT(dep."OnTable") || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''policy'', ''' ||
                      REPLACE(dep."Schema" || '.' || dep."OnTable" || '.' || dep."Name", '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_type_change_dependents dep
     WHERE dep."Kind" = 'policy';
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- A trigger whose WHEN clause or column list reads a type-changing column ("used in a trigger definition") and a
    -- publication's row filter or column list over one (PostgreSQL 15, "used by a publication WHERE clause") block the
    -- change too. The catalog describes both in full, so they are scripted here, taken down, and put back right after
    -- the column pass, whether or not the package carries them.
    DROP TABLE IF EXISTS temp_type_change_rebuilds;
    CREATE TEMPORARY TABLE temp_type_change_rebuilds ("Kind" TEXT, "Name" TEXT, "DropSql" TEXT, "CreateSql" TEXT);
    INSERT INTO temp_type_change_rebuilds
      SELECT DISTINCT 'trigger', tn.nspname || '.' || tc.relname || '.' || tg.tgname,
             'DROP TRIGGER ' || QUOTE_IDENT(tg.tgname) || ' ON ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ';',
             pg_get_triggerdef(tg.oid) || ';' ||
             CASE tg.tgenabled WHEN 'D' THEN ' ALTER TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ' DISABLE TRIGGER ' || QUOTE_IDENT(tg.tgname) || ';'
                               WHEN 'R' THEN ' ALTER TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ' ENABLE REPLICA TRIGGER ' || QUOTE_IDENT(tg.tgname) || ';'
                               WHEN 'A' THEN ' ALTER TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ' ENABLE ALWAYS TRIGGER ' || QUOTE_IDENT(tg.tgname) || ';'
                               ELSE '' END ||
             COALESCE(' COMMENT ON TRIGGER ' || QUOTE_IDENT(tg.tgname) || ' ON ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ' IS ' ||
                      QUOTE_LITERAL(obj_description(tg.oid, 'pg_trigger')) || ';', '')
        FROM temp_existing_columns ec
        JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
        JOIN pg_class tc ON tc.oid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
        JOIN pg_namespace tn ON tn.oid = tc.relnamespace
        JOIN pg_attribute a ON a.attrelid = tc.oid AND a.attname = ec."ColumnName"
        JOIN pg_depend d ON d.classid = 'pg_trigger'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid = tc.oid AND d.refobjsubid = a.attnum
        JOIN pg_trigger tg ON tg.oid = d.objid AND NOT tg.tgisinternal
       WHERE REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC');
    -- prqual and prattrs are PostgreSQL 15 columns, so the query is only planned where they exist. The catalog is asked
    -- rather than the version, which a test may pin above the server it runs on.
    IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'pg_catalog.pg_publication_rel'::regclass AND attname = 'prqual') THEN
      EXECUTE $q$
        INSERT INTO temp_type_change_rebuilds
          SELECT DISTINCT 'publication', pub.pubname || ' ' || tn.nspname || '.' || tc.relname,
                 'ALTER PUBLICATION ' || QUOTE_IDENT(pub.pubname) || ' DROP TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ';',
                 'ALTER PUBLICATION ' || QUOTE_IDENT(pub.pubname) || ' ADD TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) ||
                 COALESCE(' (' || (SELECT STRING_AGG(QUOTE_IDENT(pa.attname), ', ' ORDER BY k.ord)
                                     FROM UNNEST(pr.prattrs::int2[]) WITH ORDINALITY k(attnum, ord)
                                     JOIN pg_attribute pa ON pa.attrelid = tc.oid AND pa.attnum = k.attnum) || ')', '') ||
                 COALESCE(' WHERE (' || pg_get_expr(pr.prqual, pr.prrelid) || ')', '') || ';'
            FROM temp_existing_columns ec
            JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
            JOIN pg_class tc ON tc.oid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
            JOIN pg_namespace tn ON tn.oid = tc.relnamespace
            JOIN pg_attribute a ON a.attrelid = tc.oid AND a.attname = ec."ColumnName"
            JOIN pg_depend d ON d.classid = 'pg_publication_rel'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid = tc.oid AND d.refobjsubid = a.attnum
            JOIN pg_publication_rel pr ON pr.oid = d.objid
            JOIN pg_publication pub ON pub.oid = pr.prpubid
           WHERE REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')
      $q$;
    END IF;
    SELECT STRING_AGG('RAISE NOTICE ''  Dropping ' || INITCAP(r."Kind") || ' ' || REPLACE(r."Name", '''', '''''') || ' - it reads a type-changing column; put back after the column pass'';' || CHR(10) ||
                      r."DropSql" || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || r."Kind" || ''', ''' ||
                      REPLACE(r."Name", '''', '''''') || ''', ''dropped'');', CHR(10) ORDER BY r."Kind", r."Name")
      INTO sql_script
      FROM temp_type_change_rebuilds r;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Drop Views and Rules Dependent on Modified Columns';
    SELECT STRING_AGG(CASE WHEN dep_view.relname IS NOT NULL
                           THEN 'RAISE NOTICE ''  Dropping ' || CASE WHEN dep_view.relkind = 'm' THEN 'Materialized View ' ELSE 'View ' END || view_ns.nspname || '.' || dep_view.relname || ''';' || CHR(10) ||
                                'DROP ' || CASE WHEN dep_view.relkind = 'm' THEN 'MATERIALIZED VIEW' ELSE 'VIEW' END || ' IF EXISTS ' || QUOTE_IDENT(view_ns.nspname) || '.' || QUOTE_IDENT(dep_view.relname) || ';' || CHR(10) ||
                                'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || CASE WHEN dep_view.relkind = 'm' THEN 'materializedView' ELSE 'view' END || ''', ''' ||
                                REPLACE(view_ns.nspname || '.' || dep_view.relname, '''', '''''') || ''', ''dropped'');'
                           ELSE CASE WHEN dep_rule.rulename != '_RETURN'
                                     THEN 'RAISE NOTICE ''  Dropping Rule ' || rule_class.relnamespace::regnamespace || '.' || dep_rule.rulename || ''';' || CHR(10) ||
                                          'DROP RULE IF EXISTS ' || rule_class.relnamespace::regnamespace::text || '.' || "SchemaSmith"."QuoteName"(dep_rule.rulename) || ';'
                                     END
                           END, CHR(10))
      INTO sql_script
      FROM temp_existing_columns ec
      JOIN pg_class AS ref_obj ON ref_obj.relnamespace::regnamespace = ("SchemaSmith"."QuoteName"(ec."TableSchema"))::regnamespace
                              AND ref_obj.relname = ec."TableName"
      JOIN pg_depend AS d ON ref_obj.oid = d.refobjid
      JOIN pg_attribute AS ref_attr ON ref_attr.attrelid = d.refobjid AND ref_attr.attnum = d.refobjsubid
                                   AND ref_attr.attname = ec."ColumnName"
      JOIN pg_rewrite AS dep_rule ON dep_rule.oid = d.objid
      JOIN pg_class rule_class ON rule_class.oid = dep_rule.ev_class
      LEFT JOIN pg_class AS dep_view ON dep_view.oid = dep_rule.ev_class
      LEFT JOIN pg_namespace AS view_ns ON view_ns.oid = dep_view.relnamespace
      WHERE EXISTS (SELECT 1 -- need to determine if any changes other than type have the need to drop dependent views/rules
                      FROM temp_columns c
                      WHERE c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND c."Name" = ec."ColumnName"
                        AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- PG-128. A SQL-standard routine body (BEGIN ATOMIC / RETURN, PostgreSQL 14) records a dependency on the columns it
    -- reads, and PostgreSQL refuses to change their type ("cannot alter type of a column used by a function or
    -- procedure"). Dropped here like a dependent view, and put back by the after-tables object pass, which DatabaseQuench
    -- tells from the 'dropped' audit row (a script already applied this run is not run again otherwise). A routine with a dollar-quoted body
    -- records no such dependency, so below 14 this finds nothing.
    RAISE NOTICE 'Drop SQL-Standard Routines Dependent on Modified Columns';
    SELECT STRING_AGG(DISTINCT 'RAISE NOTICE ''  Dropping ' || CASE WHEN p.prokind = 'p' THEN 'Procedure ' ELSE 'Function ' END || REPLACE(p.oid::regprocedure::text, '''', '''''') || ''';' || CHR(10) ||
                      'DROP ' || CASE WHEN p.prokind = 'p' THEN 'PROCEDURE ' ELSE 'FUNCTION ' END || p.oid::regprocedure::text || ';' || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' ||
                      CASE WHEN p.prokind = 'p' THEN 'procedure' ELSE 'function' END || ''', ''' || REPLACE(pn.nspname || '.' || p.proname, '''', '''''') || ''', ''dropped'');', CHR(10))
      INTO sql_script
      FROM temp_existing_columns ec
      JOIN pg_class AS ref_obj ON ref_obj.relnamespace::regnamespace = ("SchemaSmith"."QuoteName"(ec."TableSchema"))::regnamespace
                              AND ref_obj.relname = ec."TableName"
      JOIN pg_attribute AS ref_attr ON ref_attr.attrelid = ref_obj.oid AND ref_attr.attname = ec."ColumnName"
      JOIN pg_depend AS d ON d.refclassid = 'pg_class'::regclass AND d.refobjid = ref_obj.oid AND d.refobjsubid = ref_attr.attnum
                         AND d.classid = 'pg_proc'::regclass
      JOIN pg_proc AS p ON p.oid = d.objid
      JOIN pg_namespace AS pn ON pn.oid = p.pronamespace
      WHERE EXISTS (SELECT 1
                      FROM temp_columns c
                      WHERE c."TableSchema" = ec."TableSchema"
                        AND c."TableName" = ec."TableName"
                        AND c."Name" = ec."ColumnName"
                        AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC'));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Add New Physical Columns Switched From Generated';
    SELECT STRING_AGG('RAISE NOTICE ''  Add new physical columns to ' || tt."Schema" || '.' || tt."Name" || ' (' ||
                      (SELECT STRING_AGG(tc."Name" || CASE WHEN COALESCE(tc."VariantName", '') <> '' THEN ' (variant: ' || REPLACE(tc."VariantName", '''', '''''') || ')' ELSE '' END, ', ')
                         FROM temp_columns tc
                         WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                           AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                           AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")) ||
                      ')'';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tt."Schema") || '.' || "SchemaSmith"."QuoteName"(tt."Name") || ' ' ||
                      (SELECT STRING_AGG('ADD ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || tc."DataType" ||
                              "SchemaSmith"."CollateClause"(tc."Collation") ||
                              CASE WHEN COALESCE(tc."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' THEN ' ' || tc."Generated" ELSE '' END ||
                              CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END ||
                              CASE WHEN COALESCE(tc."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%' AND COALESCE(tc."Default", '') != '' THEN ' DEFAULT ' || tc."Default" ELSE '' END, ', ')
                         FROM temp_columns tc
                         WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                           AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                           AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name")) || ';', CHR(10))
      INTO sql_script
      FROM temp_tables tt
      WHERE EXISTS(SELECT * FROM information_schema.tables t WHERE t.table_schema = tt."Schema" AND t.table_name = tt."Name")
        AND EXISTS (SELECT 1
                      FROM temp_columns tc
                      WHERE tc."TableSchema" = tt."Schema" AND tc."TableName" = tt."Name"
                        AND (COALESCE(tc."Generated", 'NEVER') = 'NEVER' OR COALESCE(tc."Generated", '') LIKE 'GENERATED%IDENTITY%')
                        AND NOT EXISTS (SELECT 1 FROM information_schema.columns ic WHERE ic.table_name = tc."TableName" AND ic.table_schema = tc."TableSchema" AND ic.column_name = tc."Name"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Recreate Generated Columns With Changed Expression (PG < 17)';
    -- Sole handler for a generated-expression change on a generated column (status unchanged) on PG < 17.
    -- The re-add carries the FULL target definition (DataType, Collation, GENERATED ALWAYS AS (...) STORED,
    -- nullability) and applies non-default Storage/Compression on the freshly re-added column, so the column
    -- is fully converged after this pass — type/collation/nullability/storage/compression changes ride along
    -- here even when they changed alongside the expression. The "Alter Modified Columns" pass below excludes
    -- EXACTLY this column set via a matching NOT (...) guard.
    -- MUST match the "Alter Modified Columns" NOT (...) predicate below (Task A1 #296) — keep in lockstep.
    IF "SchemaSmith"."ServerVersionNum"() < 17 THEN
      SELECT STRING_AGG('RAISE NOTICE ''  Recreating generated column ' || c."TableSchema" || '.' || c."TableName" || '.' || c."Name" || ' (expression changed)'';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(c."Name") || ' CASCADE;' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ADD ' || "SchemaSmith"."QuoteName"(c."Name") || ' ' || c."DataType" ||
                        "SchemaSmith"."CollateClause"(c."Collation") ||
                        ' GENERATED ALWAYS AS (' || c."GenerationExpression" || ') STORED' ||
                        -- NOT NULL only when the package asked for it. An undeclared column's Nullable is the live
                        -- value, and re-emitting a NOT NULL an older version applied would fail the re-add -- after
                        -- the DROP -- whenever the new expression can yield NULL.
                        CASE WHEN c."Nullable" OR NOT c."NullableDeclared" THEN '' ELSE ' NOT NULL' END || ';' ||
                        -- Re-added column is at default storage/compression; carry over any non-default target so
                        -- a combined expression+storage/compression change fully converges in this single pass.
                        CASE WHEN COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != 'DEFAULT'
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || c."Storage" || ';'
                             ELSE '' END ||
                        CASE WHEN COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != 'DEFAULT' AND "SchemaSmith"."ServerVersionNum"() >= 14
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET COMPRESSION ' || c."Compression" || ';'
                             ELSE '' END, CHR(10))
        INTO sql_script
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                     AND ec."TableName" = c."TableName"
                                     AND ec."ColumnName" = c."Name"
        WHERE COALESCE(c."Generated", 'NEVER') != 'NEVER'
          AND COALESCE(c."GenerationExpression", '') != ''
          AND COALESCE(c."Generated", 'NEVER') = COALESCE(ec."Generated", 'NEVER')  -- generated status NOT changing — pure expression edit
          AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
          AND EXISTS (SELECT 1
                        FROM information_schema.columns ic
                        WHERE ic.table_schema = c."TableSchema"
                          AND ic.table_name = c."TableName"
                          AND ic.column_name = c."Name");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    END IF;

    -- Un-generate a column (target is no longer GENERATED) on PostgreSQL < 13, which lacks
    -- ALTER COLUMN ... DROP EXPRESSION. Drop and re-add the column as a plain column (decision: Paul,
    -- 2026-07-30 — achieve the un-generation on old PG; the previously-computed values are NOT preserved,
    -- unlike PG13+ in-place DROP EXPRESSION). Runs before the "Alter Modified Columns" pass, which excludes
    -- these columns (the re-add carries the full target definition — type/collation/nullability/default).
    IF "SchemaSmith"."ServerVersionNum"() < 13 THEN
      -- The lost values go on the record: 'fail' refuses before anything is dropped, 'warn' records a
      -- downgrade row per column, and the drop-and-re-add below runs.
      IF EXISTS (SELECT 1 FROM temp_columns c
                   JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
                  WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                    AND COALESCE(ec."GenerationExpression", '') != '') THEN
        IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' THEN
          RAISE EXCEPTION 'Turning a generated column into a plain one keeps its values from PostgreSQL 13 (DROP EXPRESSION); below that the column is dropped and re-added empty (detected major %); column(s): %',
            "SchemaSmith"."ServerVersionNum"(),
            (SELECT STRING_AGG(c."TableSchema" || '.' || c."TableName" || '.' || c."Name", ', ')
               FROM temp_columns c
               JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
              WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                AND COALESCE(ec."GenerationExpression", '') != '');
        END IF;
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'un-generated column, values not kept (PG13)',
                 c."TableSchema" || '.' || c."TableName" || '.' || c."Name", 'downgraded'
            FROM temp_columns c
            JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
           WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
             AND COALESCE(ec."GenerationExpression", '') != '';
      END IF;

      SELECT STRING_AGG('RAISE NOTICE ''  Un-generating column ' || c."TableSchema" || '.' || c."TableName" || '.' || c."Name" || ' (drop+re-add as plain; PG < 13 has no DROP EXPRESSION)'';' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' DROP COLUMN IF EXISTS ' || "SchemaSmith"."QuoteName"(c."Name") || ' CASCADE;' || CHR(10) ||
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ADD ' || "SchemaSmith"."QuoteName"(c."Name") || ' ' || c."DataType" ||
                        "SchemaSmith"."CollateClause"(c."Collation") ||
                        CASE WHEN c."Nullable" THEN '' ELSE ' NOT NULL' END ||
                        CASE WHEN COALESCE(c."Default", '') != '' THEN ' DEFAULT ' || c."Default" ELSE '' END || ';' ||
                        CASE WHEN COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != 'DEFAULT'
                             THEN CHR(10) || 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || c."Storage" || ';'
                             ELSE '' END, CHR(10))
        INTO sql_script
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                     AND ec."TableName" = c."TableName"
                                     AND ec."ColumnName" = c."Name"
        WHERE (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')  -- target no longer generated
          AND COALESCE(ec."GenerationExpression", '') != ''                                                -- but it currently is a generated column
          AND EXISTS (SELECT 1
                        FROM information_schema.columns ic
                        WHERE ic.table_schema = c."TableSchema"
                          AND ic.table_name = c."TableName"
                          AND ic.column_name = c."Name");
      CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
    END IF;

    -- Unsupported-feature policy: per-column compression (SET COMPRESSION) requires PostgreSQL 14. The emit
    -- below is gated off under 14; 'fail' aborts, 'warn' (default) records a downgrade manifest per column
    -- that declared a non-default compression. Same routing spine as NULLS NOT DISTINCT / expression stats.
    IF "SchemaSmith"."ServerVersionNum"() < 14 THEN
      IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
         AND EXISTS (SELECT 1 FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT')) THEN
        RAISE EXCEPTION 'Per-column compression requires PostgreSQL 14 (detected major %); column(s): %',
          "SchemaSmith"."ServerVersionNum"(),
          (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
             FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT'));
      ELSE
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'per-column compression (PG14)',
                 "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
            FROM temp_columns WHERE COALESCE("Compression", '') NOT IN ('', 'DEFAULT');
      END IF;
    END IF;

    -- Which identity columns' declared sequence options differ, decided before the ALTER below changes the sequence: the
    -- audit after it reads this, because by then the live sequence already matches.
    DROP TABLE IF EXISTS temp_identity_option_changes;
    CREATE TEMPORARY TABLE temp_identity_option_changes AS
      SELECT c."TableSchema", c."TableName", c."Name"
        FROM temp_columns c
        JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
       WHERE (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> '');

    -- PG-095. A column cannot become nullable while it is in the index the table uses as its replica identity, and the
    -- declared identity is applied later (ReplicaIdentityQuench), so a package that moves the identity off that index and
    -- relaxes the column failed: "column ... is in index used as replica identity". The identity steps aside to DEFAULT
    -- first; ReplicaIdentityQuench then sets the declared one. A package that keeps the index gets the engine's refusal.
    RAISE NOTICE 'Release Replica Identity Index Ahead of a Nullability Change';
    SELECT STRING_AGG(DISTINCT 'ALTER TABLE ' || QUOTE_IDENT(t."Schema") || '.' || QUOTE_IDENT(t."Name") || ' REPLICA IDENTITY DEFAULT;', CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN pg_class c ON c.oid = to_regclass(QUOTE_IDENT(t."Schema") || '.' || QUOTE_IDENT(t."Name")) AND c.relreplident = 'i'
      JOIN pg_index ri ON ri.indrelid = c.oid AND ri.indisreplident
      JOIN pg_class ric ON ric.oid = ri.indexrelid
      JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = ANY (ri.indkey)
      JOIN temp_columns col ON col."TableSchema" = t."Schema" AND col."TableName" = t."Name" AND col."Name" = a.attname AND col."Nullable"
      JOIN temp_existing_columns ec ON ec."TableSchema" = t."Schema" AND ec."TableName" = t."Name" AND ec."ColumnName" = a.attname AND NOT ec."Nullable"
     WHERE COALESCE(t."ReplicaIdentity", '') != ''
       AND NOT (t."ReplicaIdentity" = 'INDEX' AND t."ReplicaIdentityIndex" = ric.relname);
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    RAISE NOTICE 'Alter Modified Columns';
    SELECT STRING_AGG("code", CHR(10))
      INTO sql_script
      FROM (
    SELECT 'RAISE NOTICE ''Modified columns found in ' || c."TableSchema" || '.' || c."TableName" || '(' || 
           (SELECT STRING_AGG(ic."Name", ', ')
              FROM temp_columns ic
              JOIN temp_existing_columns iec ON iec."TableSchema" = ic."TableSchema"
                                            AND iec."TableName" = ic."TableName"
                                            AND iec."ColumnName" = ic."Name"
              WHERE EXISTS (SELECT 1
                              FROM information_schema.columns ic2
                              WHERE ic2.table_schema = c."TableSchema"
                                AND ic2.table_name = c."TableName"
                                AND ic2.column_name = ic."Name")
                AND ic."TableSchema" = c."TableSchema"
                AND ic."TableName" = c."TableName"
                AND (REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ic."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(iec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')
                  OR ic."Nullable" != iec."Nullable"
                  OR COALESCE("SchemaSmith"."StripTypeCast"(ic."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(iec."Default"), '')
                  OR COALESCE(ic."Collation", '') != COALESCE(iec."Collation", '')
                  OR COALESCE(REGEXP_REPLACE(ic."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(iec."Generated", '\s*\(.*$', ''), 'NEVER')
                  OR COALESCE(ic."GenerationExpression", '') != COALESCE(iec."GenerationExpression", '')
                  OR (COALESCE(ic."Storage", '') != '' AND COALESCE(ic."Storage", '') != COALESCE(iec."Storage", ''))
                  OR (COALESCE(ic."Compression", '') != '' AND COALESCE(ic."Compression", '') != COALESCE(iec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(ic."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(iec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(ic."Generated", ic."TableSchema", ic."TableName", ic."Name") <> ''))) || ')' ||
           -- OnlineApply has no lower-lock form for a column change here (a type change rewrites the table), so under
           -- Prefer or Require it runs as written and says so.
           CASE WHEN "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, c."TableSchema", c."TableName") <> 'OFF'
                THEN ' (not covered by OnlineApply)' ELSE '' END || ''';' || CHR(10) ||
           -- A column converging to serial needs its sequence first: created and owned by the column here, made the
           -- default by the ALTER below. IF NOT EXISTS keeps an earlier half-applied run harmless.
           COALESCE((SELECT STRING_AGG('CREATE SEQUENCE IF NOT EXISTS ' || QUOTE_IDENT(sc."TableSchema") || '.' || QUOTE_IDENT(sc."TableName" || '_' || sc."Name" || '_seq') ||
                                       ' OWNED BY ' || QUOTE_IDENT(sc."TableSchema") || '.' || QUOTE_IDENT(sc."TableName") || '.' || QUOTE_IDENT(sc."Name") || ';', CHR(10))
                       FROM temp_columns sc
                       JOIN temp_existing_columns sec ON sec."TableSchema" = sc."TableSchema" AND sec."TableName" = sc."TableName" AND sec."ColumnName" = sc."Name"
                      WHERE sc."TableSchema" = c."TableSchema" AND sc."TableName" = c."TableName" AND sc."IsSerial"
                        AND COALESCE("SchemaSmith"."StripTypeCast"(sc."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(sec."Default"), '')) || CHR(10), '') ||
           'ALTER TABLE ' || "SchemaSmith"."QuoteName"(c."TableSchema") || '.' || "SchemaSmith"."QuoteName"(c."TableName") || CHR(10) ||
           STRING_AGG(NULLIF(RTRIM(TRIM(TRAILING ',' FROM
                      CASE WHEN REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET DATA TYPE ' || c."DataType" ||
                                                    "SchemaSmith"."CollateClause"(c."Collation") || ','
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
                           THEN CASE WHEN (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                                     THEN CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 13
                                               THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP EXPRESSION,'
                                               ELSE '' END  -- PG < 13: handled by the un-generate drop-and-re-add pass above
                                     WHEN "SchemaSmith"."ServerVersionNum"() >= 17
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET EXPRESSION AS (' || COALESCE(c."GenerationExpression", '') || '),'
                                     ELSE '' END  -- PG < 17: expression change is handled by the drop-and-re-add pass below
                           ELSE '' END ||
                      CASE WHEN COALESCE(ec."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%'
                                AND COALESCE(c."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%'
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP IDENTITY IF EXISTS,'
                           ELSE '' END ||
                      CASE WHEN c."Nullable" != ec."Nullable"
                           THEN CASE WHEN c."Nullable"
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP NOT NULL,'
                                     ELSE ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET NOT NULL,' END
                           ELSE '' END ||
                      CASE WHEN COALESCE("SchemaSmith"."StripTypeCast"(c."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(ec."Default"), '')
                           THEN CASE WHEN COALESCE(c."Default", '') = ''
                                     THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' DROP DEFAULT,'
                                     ELSE ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET DEFAULT ' || c."Default" || ',' END
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."Storage", '') != COALESCE(ec."Storage", '') AND COALESCE(c."Storage", '') != ''
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET STORAGE ' || COALESCE(c."Storage", '') || ','
                           ELSE '' END ||
                      CASE WHEN COALESCE(c."Compression", '') != COALESCE(ec."Compression", '') AND COALESCE(c."Compression", '') != '' AND "SchemaSmith"."ServerVersionNum"() >= 14
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET COMPRESSION ' || COALESCE(c."Compression", '') || ','
                           ELSE '' END ||
                      -- Identity kind, in place: a switch between ALWAYS and BY DEFAULT, or a plain column becoming identity
                      -- with the declared sequence options. Last, after the NOT NULL and the dropped default identity needs.
                      CASE WHEN COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%'
                                AND REGEXP_REPLACE(c."Generated", '\s*\(.*$', '') != ec."Generated"
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' SET GENERATED ' || CASE WHEN UPPER(c."Generated") LIKE 'GENERATED ALWAYS%' THEN 'ALWAYS' ELSE 'BY DEFAULT' END || ','
                           WHEN COALESCE(c."Generated", 'NEVER') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", 'NEVER') = 'NEVER'
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || ' ADD ' || c."Generated" || ','
                           ELSE '' END ||
                      -- The declared sequence options, in place (only those declared, and only where they differ).
                      CASE WHEN (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> '')
                           THEN ' ALTER COLUMN ' || "SchemaSmith"."QuoteName"(c."Name") || "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") || ','
                           ELSE '' END)), ''), ',' || CHR(10)) || ';' AS "code"
      FROM temp_columns c
      JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                   AND ec."TableName" = c."TableName"
                                   AND ec."ColumnName" = c."Name"
      WHERE EXISTS (SELECT 1
                      FROM information_schema.columns ic
                      WHERE ic.table_schema = c."TableSchema"
                        AND ic.table_name = c."TableName"
                        AND ic.column_name = c."Name")
        AND (REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')
          OR c."Nullable" != ec."Nullable"
          OR COALESCE("SchemaSmith"."StripTypeCast"(c."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(ec."Default"), '')
          OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
          -- Identity KIND only, both sides. The catalog records the kind and nothing else (see the live
          -- rendering above), while a package may legitimately declare
          -- GENERATED ALWAYS AS IDENTITY(START WITH 1 INCREMENT BY 1) -- and the create path still emits
          -- those options. Comparing the declared string verbatim re-modified every identity column on
          -- every deploy. SchemaSmith does not manage the sequence options declaratively, so they must not
          -- take part in the comparison either.
          OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
          OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
          OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
          OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR (COALESCE(c."Generated", '') LIKE 'GENERATED%IDENTITY%' AND COALESCE(ec."Generated", '') LIKE 'GENERATED%IDENTITY%'
                      AND "SchemaSmith"."IdentityOptionChanges"(c."Generated", c."TableSchema", c."TableName", c."Name") <> ''))
        AND NOT (-- PG < 17 generated-expression change on a generated column (status unchanged): handled SOLELY by the
                 -- drop-and-re-add pass above, which re-adds the FULL target definition. Exclude such columns from the
                 -- ALTER pass entirely — regardless of whether type/collation/nullability ALSO changed (the re-add carries
                 -- them). This guard must partition the column set IDENTICALLY to that pass: same predicate, no extra
                 -- "all other attributes equal" tail (a mixed change still belongs solely to drop-and-re-add).
                 -- MUST match the "Recreate Generated Columns With Changed Expression (PG < 17)" predicate above (Task A1 #296) — keep in lockstep.
                 "SchemaSmith"."ServerVersionNum"() < 17
                 AND COALESCE(c."Generated", 'NEVER') != 'NEVER'
                 AND COALESCE(c."GenerationExpression", '') != ''
                 AND COALESCE(c."Generated", 'NEVER') = COALESCE(ec."Generated", 'NEVER')
                 AND COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", ''))
        AND NOT (-- PG < 13 un-generate (target no longer GENERATED, currently generated): handled SOLELY by the
                 -- "Un-generating column" drop-and-re-add pass above (which re-adds the full plain-column
                 -- definition). MUST match that pass's predicate — keep in lockstep.
                 "SchemaSmith"."ServerVersionNum"() < 13
                 AND (COALESCE(c."Generated", 'NEVER') = 'NEVER' OR COALESCE(c."GenerationExpression", '') = '')
                 AND COALESCE(ec."GenerationExpression", '') != '')
       GROUP BY c."TableSchema", c."TableName") x;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    SELECT STRING_AGG('RAISE NOTICE ''  Creating ' || INITCAP(r."Kind") || ' ' || REPLACE(r."Name", '''', '''''') || ' again'';' || CHR(10) ||
                      r."CreateSql" || CHR(10) ||
                      'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || r."Kind" || ''', ''' ||
                      REPLACE(r."Name", '''', '''''') || ''', ''created'');', CHR(10) ORDER BY r."Kind", r."Name")
      INTO sql_script
      FROM temp_type_change_rebuilds r;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    -- Object-change audit (#243 E5): one row per column altered above. Reuses the identical
    -- modified-column predicate; temp_existing_columns is a stable snapshot, so it stays valid
    -- after the ALTER ran (per-column, not folded per-table like the ALTER).
    -- #363: runs regardless of p_WhatIf; the action carries the mode (wouldModify under WhatIf).
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
        SELECT pg_backend_pid(), 'column', c."TableSchema" || '.' || c."TableName" || '.' || c."Name", CASE WHEN p_WhatIf THEN 'wouldModify' ELSE 'modified' END,
               CASE WHEN "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, c."TableSchema", c."TableName") <> 'OFF' THEN 'notCovered' END
          FROM temp_columns c
          JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema"
                                       AND ec."TableName" = c."TableName"
                                       AND ec."ColumnName" = c."Name"
          WHERE EXISTS (SELECT 1
                          FROM information_schema.columns ic
                          WHERE ic.table_schema = c."TableSchema"
                            AND ic.table_name = c."TableName"
                            AND ic.column_name = c."Name")
            AND (REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC') != REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ec."DataType"), ' (', '('), '( ', '('), ' )', ')'), ', ', ','), ' ,', ','), 'DECIMAL', 'NUMERIC')
              OR c."Nullable" != ec."Nullable"
              OR COALESCE("SchemaSmith"."StripTypeCast"(c."Default"), '') != COALESCE("SchemaSmith"."StripTypeCast"(ec."Default"), '')
              OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
              OR COALESCE(REGEXP_REPLACE(c."Generated", '\s*\(.*$', ''), 'NEVER') != COALESCE(REGEXP_REPLACE(ec."Generated", '\s*\(.*$', ''), 'NEVER')
              OR COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
              OR (COALESCE(c."Storage", '') != '' AND COALESCE(c."Storage", '') != COALESCE(ec."Storage", ''))
              OR (COALESCE(c."Compression", '') != '' AND COALESCE(c."Compression", '') != COALESCE(ec."Compression", ''))
                  -- Declared identity sequence options that differ from the live sequence (only the ones declared).
                  OR EXISTS (SELECT 1 FROM temp_identity_option_changes io
                         WHERE io."TableSchema" = c."TableSchema" AND io."TableName" = c."TableName" AND io."Name" = c."Name"));
    -- Without the ALTER pass's PG < 17 exclusion: a generated column whose expression changed there is altered by the
    -- drop-and-re-add pass above instead, and it is a column change all the same.

    -- Unsupported-feature policy: CHANGING an existing table's access method (ALTER TABLE ... SET ACCESS METHOD)
    -- requires PostgreSQL 15. The emit above is gated off under 15 (and the fixup WHERE ignores the AccessMethod
    -- difference there so it doesn't churn); 'fail' aborts, 'warn' (default) records a downgrade manifest per table
    -- whose live access method differs from the declared one. A new table already got its method from CREATE TABLE
    -- ... USING (PostgreSQL 12+), so it never reaches this. Same routing spine as per-column compression.
    IF "SchemaSmith"."ServerVersionNum"() < 15 THEN
      IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
         AND EXISTS (SELECT 1 FROM temp_tables t
                       JOIN pg_class c ON c.relname = t."Name"
                       JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
                       JOIN pg_am am ON am.oid = c.relam
                      WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname) THEN
        RAISE EXCEPTION 'Table access method (SET ACCESS METHOD) requires PostgreSQL 15 (detected major %); table(s): %',
          "SchemaSmith"."ServerVersionNum"(),
          (SELECT STRING_AGG(t."Schema" || '.' || t."Name", ', ')
             FROM temp_tables t
             JOIN pg_class c ON c.relname = t."Name"
             JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
             JOIN pg_am am ON am.oid = c.relam
            WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname);
      ELSE
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
          SELECT pg_backend_pid(), 'table access method (PG15)',
                 t."Schema" || '.' || t."Name", 'downgraded'
            FROM temp_tables t
            JOIN pg_class c ON c.relname = t."Name"
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
            JOIN pg_am am ON am.oid = c.relam
           WHERE c.relkind IN ('r', 'p') AND COALESCE(t."AccessMethod", '') <> '' AND t."AccessMethod" <> am.amname;
      END IF;
    END IF;

    -- Placement drift. Same posture as SQL Server's FileGroup, and for the same reasons:
    --   * An UNSET Tablespace means "SchemaSmith does not manage placement here", NOT a declaration of
    --     the database default. Reading unset as "the default" would fail every object a DBA placed
    --     elsewhere on its SECOND deploy, in packages that never mentioned placement at all.
    --   * A DECLARED tablespace that differs from where the object already lives is a MOVE.
    --     ALTER TABLE ... SET TABLESPACE rewrites the whole table under an ACCESS EXCLUSIVE lock, and
    --     ALTER INDEX ... SET TABLESPACE rebuilds the index, so this errors naming both rather than
    --     silently moving data. Clearing a declared value back to unset is a no-op, which is the right
    --     side to err on: SchemaSmith never moves objects between tablespaces either way.
    --   * An object on the database default records tablespace 0 whatever it was created with, so the default's
    --     own name (pg_default, or the database's TABLESPACE) is where it lives, not a move (#545).
    DECLARE
      v_move RECORD;
      v_default_tablespace TEXT := (SELECT ts.spcname FROM pg_database d JOIN pg_tablespace ts ON ts.oid = d.dattablespace
                                     WHERE d.datname = current_database());
    BEGIN
      FOR v_move IN
        SELECT t."Schema" AS sch, t."Name" AS obj, 'table' AS kind,
               t."Tablespace" AS declared, COALESCE(ts.spcname, v_default_tablespace) AS live
          FROM temp_tables t
          JOIN pg_class c ON c.relname = t."Name"
                         AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
                         AND c.relkind = 'r'
          LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
         WHERE COALESCE(t."Tablespace", '') <> ''
           AND t."Tablespace" IS DISTINCT FROM COALESCE(ts.spcname, v_default_tablespace)
        UNION ALL
        SELECT ti."TableSchema", ti."Name", 'index',
               ti."Tablespace", COALESCE(ts.spcname, v_default_tablespace)
          FROM temp_indexes ti
          JOIN pg_class c ON c.relname = ti."Name"
                         AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = ti."TableSchema")
                         AND c.relkind = 'i'
          LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
         WHERE COALESCE(ti."Tablespace", '') <> ''
           AND ti."Tablespace" IS DISTINCT FROM COALESCE(ts.spcname, v_default_tablespace)
      LOOP
        RAISE EXCEPTION '% %.% declares tablespace %, but is currently deployed on %. SchemaSmith does not move an existing object to a different tablespace (that is a rewrite) -- migrate it manually, or correct the declared tablespace to match.',
          v_move.kind, v_move.sch, v_move.obj, v_move.declared, v_move.live;
      END LOOP;
    END;

    RAISE NOTICE 'Fixup Table Attributes';
    SELECT STRING_AGG('RAISE NOTICE ''  Fixing up attributes for ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                      'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' ' ||
                      TRIM(TRAILING ',' FROM
                           CASE WHEN t."PersistenceType" != '' AND LOWER(t."PersistenceType") != CASE rls.relpersistence WHEN 'p' THEN 'logged' WHEN 'u' THEN 'unlogged' END
                                THEN 'SET ' || UPPER(t."PersistenceType") || ','
                                ELSE '' END ||
                           CASE WHEN t."AccessMethod" != '' AND t."AccessMethod" != am.amname AND "SchemaSmith"."ServerVersionNum"() >= 15
                                THEN ' SET ACCESS METHOD ' || t."AccessMethod" || ','
                                ELSE '' END ||
                           CASE WHEN t."RowLevelSecurity" != rls.relrowsecurity
                                THEN ' ' || CASE WHEN t."RowLevelSecurity" THEN 'ENABLE' ELSE 'DISABLE' END || ' ROW LEVEL SECURITY,'
                                ELSE '' END ||
                           CASE WHEN t."ForceRowLevelSecurity" != rls.relforcerowsecurity
                                THEN ' ' || CASE WHEN t."ForceRowLevelSecurity" THEN '' ELSE 'NO ' END || 'FORCE ROW LEVEL SECURITY,'
                                ELSE '' END ||
                           CASE WHEN t."UpdateFillFactor" AND t."FillFactor" != COALESCE((SELECT SPLIT_PART(opt, '=', 2) FROM UNNEST(rls.reloptions) AS opts(opt) WHERE opt LIKE 'fillfactor=%'), '100')::INT2
                                THEN ' SET (FILLFACTOR = ' || t."FillFactor" || '),'
                                ELSE '' END), ';' || CHR(10)) || ';'
      INTO sql_script
      FROM temp_tables t
      JOIN pg_class rls ON rls.relname = t."Name"
                       AND rls.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
                       AND rls.relkind = 'r'
      JOIN pg_am am ON rls.relam = am.oid
      WHERE (t."PersistenceType" != '' AND LOWER(t."PersistenceType") != CASE rls.relpersistence WHEN 'p' THEN 'logged' WHEN 'u' THEN 'unlogged' END)
         OR (t."AccessMethod" != '' AND t."AccessMethod" != am.amname AND "SchemaSmith"."ServerVersionNum"() >= 15)
         OR t."RowLevelSecurity" != rls.relrowsecurity
         OR t."ForceRowLevelSecurity" != rls.relforcerowsecurity
         OR (t."UpdateFillFactor" AND t."FillFactor" != COALESCE((SELECT SPLIT_PART(opt, '=', 2) FROM UNNEST(rls.reloptions) AS opts(opt) WHERE opt LIKE 'fillfactor=%'), '100')::INT2);
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
END $_$;


--
-- Name: NormalizeIndexColumnList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."NormalizeIndexColumnList"(p_list text) RETURNS text
    LANGUAGE plpgsql IMMUTABLE
    AS $$
BEGIN
    RETURN COALESCE((SELECT STRING_AGG("SchemaSmith"."IndexKeyCanonical"(item, FALSE), ',' ORDER BY ord)
                       FROM UNNEST("SchemaSmith"."SplitTopLevelList"(p_List)) WITH ORDINALITY AS u(item, ord)
                      WHERE TRIM(item) <> ''), '');
END $$;


--
-- Name: NormalizeIndexColumnList(text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."NormalizeIndexColumnList"(p_schema text, p_table text, p_access_method text, p_list text) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $$
BEGIN
    RETURN COALESCE((SELECT STRING_AGG("SchemaSmith"."IndexKeyDeclared"(p_schema, p_table, p_access_method, item), ',' ORDER BY ord)
                       FROM UNNEST("SchemaSmith"."SplitTopLevelList"(p_List)) WITH ORDINALITY AS u(item, ord)
                      WHERE TRIM(item) <> ''), '');
END $$;


--
-- Name: NormalizeStatisticsColumnList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."NormalizeStatisticsColumnList"(p_list text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT COALESCE(ARRAY_TO_STRING(
           ARRAY(SELECT "SchemaSmith"."BareName"(x)
                   FROM UNNEST("SchemaSmith"."SplitTopLevelList"(p_List)) AS x
                  WHERE TRIM(x) <> '' AND TRIM(x) NOT LIKE '%(%'
                  ORDER BY "SchemaSmith"."BareName"(x) COLLATE "C")
           || ARRAY(SELECT "SchemaSmith"."StripParenWrapping"(TRIM(x))
                      FROM UNNEST("SchemaSmith"."SplitTopLevelList"(p_List)) WITH ORDINALITY AS u(x, ord)
                     WHERE TRIM(x) LIKE '%(%'
                     ORDER BY ord), ','), '')
$$;


--
-- Name: NormalizeStatisticsKind(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."NormalizeStatisticsKind"(p_kind text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT COALESCE(NULLIF(ARRAY_TO_STRING(
           ARRAY(SELECT DISTINCT UPPER(TRIM(k))
                   FROM UNNEST(STRING_TO_ARRAY(COALESCE(p_Kind, ''), ',')) AS k
                  WHERE UPPER(TRIM(k)) NOT IN ('', 'EXPRESSIONS')
                  ORDER BY 1), ','), ''), 'DEPENDENCIES,MCV,NDISTINCT')
$$;


--
-- Name: OnlineApplyForm(text, text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."OnlineApplyForm"(p_onlineapply text, p_schema text, p_table text, p_kind text) RETURNS text
    LANGUAGE plpgsql STABLE
    SET jit TO 'off'
    AS $$
BEGIN
  IF "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, p_Schema, p_Table) = 'OFF' THEN RETURN NULL; END IF;
  RETURN CASE WHEN "SchemaSmith"."OnlineUnavailableReason"(p_Schema, p_Table, p_Kind) IS NULL THEN 'online' ELSE 'unavailable' END;
END $$;


--
-- Name: OnlineApplyMode(text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."OnlineApplyMode"(p_onlineapply text, p_schema text, p_table text) RETURNS text
    LANGUAGE plpgsql STABLE
    SET jit TO 'off'
    AS $$
DECLARE
  v_mode TEXT;
BEGIN
  IF EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
              WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'table' AND a."ActionType" IN ('created', 'wouldCreate')
                AND a."ObjectName" = p_Schema || '.' || p_Table) THEN
    RETURN 'OFF';
  END IF;
  SELECT NULLIF(tt."OnlineApply", '') INTO v_mode FROM temp_tables tt WHERE tt."Schema" = p_Schema AND tt."Name" = p_Table LIMIT 1;
  RETURN COALESCE(v_mode, UPPER(NULLIF(TRIM(p_OnlineApply), '')), 'OFF');
END $$;


--
-- Name: OnlineBuildQueued(text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."OnlineBuildQueued"(p_schema text, p_index text) RETURNS boolean
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  v_queued BOOLEAN;
BEGIN
  IF to_regclass('pg_temp.temp_deferred_online_work') IS NULL THEN
    RETURN FALSE;
  END IF;
  EXECUTE 'SELECT EXISTS (SELECT 1 FROM pg_temp.temp_deferred_online_work WHERE "CleanupIndex" = $1)'
     INTO v_queued USING "SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Index);
  RETURN v_queued;
END $_$;


--
-- Name: OnlineUnavailableReason(text, text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."OnlineUnavailableReason"(p_schema text, p_table text, p_kind text) RETURNS text
    LANGUAGE plpgsql STABLE
    SET jit TO 'off'
    AS $$
DECLARE
  v_partitioned BOOLEAN := EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                                    WHERE n.nspname = p_Schema AND c.relname = p_Table AND c.relkind = 'p');
BEGIN
  RETURN CASE p_Kind
           WHEN 'check' THEN NULL
           WHEN 'foreignKey' THEN CASE WHEN v_partitioned AND "SchemaSmith"."ServerVersionNum"() < 18
                                       THEN 'a foreign key on a partitioned table cannot be added NOT VALID before PostgreSQL 18' END
           WHEN 'exclusion' THEN 'an exclusion constraint cannot be built concurrently'
           WHEN 'withoutOverlaps' THEN 'a WITHOUT OVERLAPS key cannot be built concurrently'
           ELSE CASE WHEN v_partitioned THEN 'a partitioned table cannot be indexed concurrently' END
         END;
END $$;


--
-- Name: ParseTableJson(text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ParseTableJson"(IN p_tabledefinitions text, IN p_updatefillfactor boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  table_json JSON = p_TableDefinitions::JSON;
  sql_script TEXT = '';
BEGIN
-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

    DROP TABLE IF EXISTS temp_tables;

    -- "_RowId" gives each parsed row a unique identifier so the per-row ShouldApply DELETE
    -- below targets exactly the source row whose expression evaluated false. Without it,
    -- the DELETE matched on ("Schema", "Name") and would silently wipe both rows when two
    -- entries shared a name with mutually exclusive ShouldApply expressions.
    CREATE TEMPORARY TABLE temp_tables AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "Schema",
           elem ->> 'Name' AS "Name",
           COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(elem ->> 'VariantName', '') AS "VariantName",
           -- An editor that quotes identifiers stores OldName WITH the quotes -- "users", not users.
           -- PostgreSQL takes an authored name verbatim, so the rename match downstream found nothing,
           -- NO rename happened, the new name was created empty and the old object survived
           -- unreferenced -- and a later deploy with a Drop...RemovedFromProduct flag then dropped it
           -- WITH ITS DATA. Strip one wrapping pair here, once, so the match and the emitted DDL agree.
           -- SQL Server and MySQL already unwrap at their rename sites (fn_StripBracketWrapping /
           -- SchemaSmith_StripBacktickWrapping); PostgreSQL was the engine that did not.
           -- Collapse "" to " ONLY when a wrapper was stripped. Inside a quoted PostgreSQL
           -- identifier "" denotes one ", so the escaped form "a""b" names the column the catalog
           -- stores as a"b -- and stripping the wrapper alone left a""b, which matches nothing and
           -- silently skips the rename exactly as the unwrapped case did. Outside a wrapper the
           -- doubling is literal, so it is deliberately NOT collapsed there.
           CASE WHEN (elem ->> 'OldName') LIKE '"%"' AND LENGTH(elem ->> 'OldName') > 1
                THEN REPLACE(SUBSTRING((elem ->> 'OldName'), 2, LENGTH(elem ->> 'OldName') - 2), '""', '"')
                ELSE COALESCE(elem ->> 'OldName', '') END AS "OldName",
           COALESCE((elem ->> 'RowLevelSecurity')::BOOLEAN, false) AS "RowLevelSecurity",
           COALESCE((elem ->> 'ForceRowLevelSecurity')::BOOLEAN, false) AS "ForceRowLevelSecurity",
           COALESCE(elem ->> 'AccessMethod', '') AS "AccessMethod",
           -- Empty means "placement not managed here", NOT "the database default" -- the FileGroup
           -- contract. Treating unset as the default fails every object a DBA placed elsewhere on its
           -- SECOND deploy, in packages that never mentioned placement.
           COALESCE(elem ->> 'Tablespace', '') AS "Tablespace",
           COALESCE(elem ->> 'PersistenceType', '') AS "PersistenceType",
           -- NULL when omitted (leave the database's comment alone), '' when the package asks for it removed.
           elem ->> 'Description' AS "Description",
           -- Empty string means "not declared, leave the server alone", the AccessMethod convention. #407
           COALESCE(UPPER(elem ->> 'ReplicaIdentity'), '') AS "ReplicaIdentity",
           COALESCE(elem ->> 'ReplicaIdentityIndex', '') AS "ReplicaIdentityIndex",
           CASE WHEN p_UpdateFillFactor THEN true ELSE COALESCE((elem ->> 'UpdateFillFactor')::BOOLEAN, false) END AS "UpdateFillFactor",
           COALESCE(NULLIF((elem ->> 'FillFactor')::INT2, 0), 100) AS "FillFactor",
           COALESCE((elem ->> 'PreventDrop')::BOOLEAN, FALSE) AS "PreventDrop",
           (elem ->> 'DropColumnsRemovedFromProduct')::BOOLEAN AS "DropColumnsRemovedFromProduct",
           (elem ->> 'DropForeignKeysRemovedFromProduct')::BOOLEAN AS "DropForeignKeysRemovedFromProduct",
           (elem ->> 'DropCheckConstraintsRemovedFromProduct')::BOOLEAN AS "DropCheckConstraintsRemovedFromProduct",
           (elem ->> 'DropExcludeConstraintsRemovedFromProduct')::BOOLEAN AS "DropExcludeConstraintsRemovedFromProduct",
           (elem ->> 'DropStatisticsRemovedFromProduct')::BOOLEAN AS "DropStatisticsRemovedFromProduct",
           (elem ->> 'DropIndexesRemovedFromProduct')::BOOLEAN AS "DropIndexesRemovedFromProduct",
           -- RebuildPolicy resolves MOST-SPECIFIC-WINS on the WHOLE object (ProductQuench.ResolveCascadedPolicy),
           -- so the apply side needs to know whether this table declared one AT ALL -- not just what its
           -- fields say. "RebuildPolicySpecified" is that sentinel. It tests the value's TYPE rather than
           -- mere key presence: an undeclared policy serializes as '"RebuildPolicy": null', and a key-
           -- containment test (jsonb ?) would read that null as a declaration and stop the product- or
           -- environment-level policy from applying. JSON_TYPEOF returns 'null' there and NULL when the key
           -- is absent entirely, so both fall out as FALSE.
           elem #>> '{RebuildPolicy,Mode}' AS "RebuildPolicyMode",
           (elem #>> '{RebuildPolicy,Threshold}')::INT AS "RebuildPolicyThreshold",
           (elem #>> '{RebuildPolicy,OnOrderMismatch}')::BOOLEAN AS "RebuildPolicyOnOrderMismatch",
           COALESCE(JSON_TYPEOF(elem -> 'RebuildPolicy') = 'object', FALSE) AS "RebuildPolicySpecified",
           -- The table's OnlineApply (OFF, PREFER, REQUIRE) over the deploy's; NULL inherits (OnlineApplyMode).
           UPPER(NULLIF(TRIM(elem ->> 'OnlineApply'), '')) AS "OnlineApply"
    FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem;

    -- ShouldApply scoped by "_RowId" so each generated DELETE targets exactly the source row.
    SELECT STRING_AGG('DELETE FROM temp_tables WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_tables
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_columns;
    CREATE TEMPORARY TABLE temp_columns AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE(celem ->> 'DataType', '') AS "DataType",
           COALESCE((celem ->> 'Nullable')::BOOLEAN, false) AS "Nullable",
           (celem ->> 'Nullable') IS NOT NULL AS "NullableDeclared",
           COALESCE(celem ->> 'Default', '') AS "Default",
           COALESCE(celem ->> 'Collation', '') AS "Collation",
           celem ->> 'Description' AS "Description",
           -- An expression is only ever a generated column on PostgreSQL, so an omitted Generated beside one means
           -- ALWAYS. Reading it as NEVER built a plain column that every later comparison then read as generated.
           CASE WHEN NULLIF(celem ->> 'Generated', '') IS NOT NULL THEN celem ->> 'Generated'
                WHEN NULLIF(celem ->> 'GenerationExpression', '') IS NOT NULL THEN 'ALWAYS'
                ELSE 'NEVER' END AS "Generated",
           COALESCE(celem ->> 'GenerationExpression', '') AS "GenerationExpression",
           COALESCE((celem ->> 'Virtual')::BOOLEAN, false) AS "Virtual",
           COALESCE(celem ->> 'Storage', '') AS "Storage",
           COALESCE(celem ->> 'Compression', '') AS "Compression",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- An editor that quotes identifiers stores OldName WITH the quotes -- "users", not users.
           -- PostgreSQL takes an authored name verbatim, so the rename match downstream found nothing,
           -- NO rename happened, the new name was created empty and the old object survived
           -- unreferenced -- and a later deploy with a Drop...RemovedFromProduct flag then dropped it
           -- WITH ITS DATA. Strip one wrapping pair here, once, so the match and the emitted DDL agree.
           -- SQL Server and MySQL already unwrap at their rename sites (fn_StripBracketWrapping /
           -- SchemaSmith_StripBacktickWrapping); PostgreSQL was the engine that did not.
           -- Collapse "" to " ONLY when a wrapper was stripped. Inside a quoted PostgreSQL
           -- identifier "" denotes one ", so the escaped form "a""b" names the column the catalog
           -- stores as a"b -- and stripping the wrapper alone left a""b, which matches nothing and
           -- silently skips the rename exactly as the unwrapped case did. Outside a wrapper the
           -- doubling is literal, so it is deliberately NOT collapsed there.
           CASE WHEN (celem ->> 'OldName') LIKE '"%"' AND LENGTH(celem ->> 'OldName') > 1
                THEN REPLACE(SUBSTRING((celem ->> 'OldName'), 2, LENGTH(celem ->> 'OldName') - 2), '""', '"')
                ELSE COALESCE(celem ->> 'OldName', '') END AS "OldName",
           COALESCE(celem ->> 'CheckExpression', '') AS "CheckExpression"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Columns')::JSON) AS celem(value);

    -- A generated column's nullability is the engine's unless the package states one, as on SQL Server. Taking the
    -- live value (nullable for a new column) makes every comparison downstream agree without touching any of them;
    -- reading an omission as NOT NULL narrowed the column a deploy late, and failed outright on rows whose
    -- expression is NULL.
    UPDATE temp_columns tc
       SET "Nullable" = COALESCE((SELECT NOT a.attnotnull
                                    FROM pg_attribute a
                                   WHERE a.attrelid = to_regclass("SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName"))
                                     AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped), TRUE)
     WHERE NOT tc."NullableDeclared"
       AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> '';

    -- A column typed by an enum, domain or composite type is compared against the catalog's own spelling of it --
    -- schema-qualified, identifiers quoted where they need it, and a domain always quoted -- so any other spelling
    -- re-altered the column on every deploy, and a bare name did not resolve at all outside the search path (a
    -- schema-template tenant table typed by its own tenant's enum failed with 42704). Resolve each user-defined type
    -- name once, here, and spell it as the catalog does, so the DDL finds it and every comparison agrees:
    --   * a qualified name as written, quoted or not;
    --   * a bare name first to the type the live column already has, if that is a candidate -- re-resolving an
    --     existing column to a different same-named type would change its type -- then the table's own schema,
    --     then public.
    -- Only real enums, domains and standalone composites qualify: every table and view also has a row type
    -- (typtype 'c'), and the SQL-standard type spellings (serial, character, ...) are not catalog names, so a
    -- table named like one must never capture a column declared with it. Arrays and typmods are left alone.
    UPDATE temp_columns tc
       SET "DataType" = r."Rendered"
      FROM (SELECT c."_RowId",
                   (SELECT CASE WHEN ty.typtype = 'd' THEN "SchemaSmith"."QuoteName"(ns.nspname) || '.' || "SchemaSmith"."QuoteName"(ty.typname)
                                ELSE QUOTE_IDENT(ns.nspname) || '.' || QUOTE_IDENT(ty.typname) END
                      FROM pg_type ty
                      JOIN pg_namespace ns ON ns.oid = ty.typnamespace
                      LEFT JOIN pg_class rc ON rc.oid = ty.typrelid
                     WHERE (ty.typtype IN ('e', 'd') OR (ty.typtype = 'c' AND rc.relkind = 'c'))
                       AND ty.typname = COALESCE(m[3], LOWER(m[4]))
                       AND ns.nspname = ANY (CASE WHEN m[1] IS NOT NULL OR m[2] IS NOT NULL
                                                  THEN ARRAY[COALESCE(m[1], LOWER(m[2]))]
                                                  ELSE ARRAY[live.nspname, c."TableSchema", 'public'] END)
                       AND NOT EXISTS (SELECT 1 FROM pg_type bt JOIN pg_namespace bn ON bn.oid = bt.typnamespace
                                        WHERE bn.nspname = 'pg_catalog' AND bt.typname = ty.typname)
                       AND LOWER(ty.typname) NOT IN ('int', 'integer', 'bigint', 'smallint', 'boolean', 'bool',
                                                     'real', 'float', 'double', 'decimal', 'dec', 'numeric',
                                                     'serial', 'bigserial', 'smallserial', 'serial2', 'serial4',
                                                     'serial8', 'character', 'char', 'varchar', 'nchar',
                                                     'national', 'time', 'timestamp', 'interval')
                     ORDER BY ns.nspname = live.nspname DESC NULLS LAST, ns.nspname = c."TableSchema" DESC
                     LIMIT 1) AS "Rendered"
              FROM temp_columns c
              CROSS JOIN LATERAL REGEXP_MATCH(TRIM(c."DataType"),
                   '^(?:(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_]*))\.)?(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_]*))$') AS m
              LEFT JOIN LATERAL (SELECT lns.nspname
                                   FROM pg_attribute la
                                   JOIN pg_type lt ON lt.oid = la.atttypid
                                   JOIN pg_namespace lns ON lns.oid = lt.typnamespace
                                  WHERE la.attrelid = TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"))
                                    AND la.attname = c."Name" AND NOT la.attisdropped
                                    AND lt.typname = COALESCE(m[3], LOWER(m[4]))) AS live ON TRUE
             WHERE COALESCE(c."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%') r
     WHERE tc."_RowId" = r."_RowId"
       AND r."Rendered" IS NOT NULL;

    -- PostgreSQL names an array type _element in the catalog, and that is what extraction used to emit, so
    -- packages in the wild carry both spellings: "_text" and "text[]". They mean the same column. Fold the
    -- catalog spelling to the SQL one FIRST, so the synonym mapping below sees a normal element name and
    -- whichever spelling a package happens to use stops re-modifying the column on every deploy.
    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '^_(.+)$', '\1[]')
     WHERE "DataType" ~ '^_';

    -- Synonym mapping
    UPDATE temp_columns
       SET "DataType" = CASE WHEN TRIM(UPPER("DataType")) = 'BIGINT' THEN 'INT8'
                             WHEN TRIM(UPPER("DataType")) = 'BIGINT[]' THEN 'INT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'BOOLEAN[]' THEN 'BOOL[]'
                             WHEN TRIM(UPPER("DataType")) = 'DOUBLE PRECISION[]' THEN 'FLOAT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'FLOAT[]' THEN 'FLOAT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'INTEGER[]' THEN 'INT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'INT[]' THEN 'INT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'REAL[]' THEN 'FLOAT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLINT[]' THEN 'INT2[]'
                             WHEN TRIM(UPPER("DataType")) = 'BIGSERIAL' THEN 'SERIAL8'
                             WHEN TRIM(UPPER("DataType")) = 'BOOLEAN' THEN 'BOOL'
                             WHEN TRIM(UPPER("DataType")) = 'DOUBLE PRECISION' THEN 'FLOAT8'
                             WHEN TRIM(UPPER("DataType")) = 'FLOAT' THEN 'FLOAT8'
                             WHEN TRIM(UPPER("DataType")) = 'INTEGER' THEN 'INT4'
                             WHEN TRIM(UPPER("DataType")) = 'INT' THEN 'INT4'
                             WHEN TRIM(UPPER("DataType")) = 'REAL' THEN 'FLOAT4'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLINT' THEN 'INT2'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLSERIAL' THEN 'SERIAL2'
                             WHEN TRIM(UPPER("DataType")) = 'SERIAL' THEN 'SERIAL4'
                             WHEN "DataType" ILIKE 'bit varying%' THEN REGEXP_REPLACE("DataType", 'bit varying', 'VARBIT', 'i')
                             WHEN "DataType" ILIKE 'character varying%' THEN REGEXP_REPLACE("DataType", 'character varying', 'VARCHAR', 'i')
                             WHEN "DataType" ILIKE 'character%' THEN REGEXP_REPLACE("DataType", 'character', 'CHAR', 'i')
                             WHEN "DataType" ILIKE 'decimal%' THEN REGEXP_REPLACE("DataType", 'decimal', 'NUMERIC', 'i')
                             WHEN "DataType" ILIKE 'bpchar%' THEN REGEXP_REPLACE("DataType", 'bpchar', 'CHAR', 'i')
                             -- The four SQL-standard datetime spellings. The catalog reports udt_name --
                             -- timestamptz, timetz, timestamp, time -- and these were the gap this list's
                             -- own note predicted: it "was written against reported cases, not derived from
                             -- the engine's synonym table". Auditing it against the engine found all four
                             -- churning, and they are not exotic spellings: they are what the SQL standard
                             -- says, what pg_dump writes, and what most ORMs generate.
                             --
                             -- Matched by regex rather than by literal, because the precision sits in the
                             -- MIDDLE -- timestamp(3) with time zone -- so no whole-string equality or
                             -- prefix rule reaches them. The precision is carried across verbatim and an
                             -- array suffix is preserved, since _timestamptz has already been folded to
                             -- timestamptz[] by the pass above.
                             WHEN "DataType" ~* '^\s*timestamp\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMESTAMPTZ' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*timestamp\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMESTAMP' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*time\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMETZ' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*time\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIME' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             ELSE "DataType" END;

    -- A serial column is the engine's own declaration of an integer with an owned sequence. For comparison and ALTER
    -- it is that integer, NOT NULL, with the sequence's nextval as its default; for CREATE TABLE, ADD COLUMN and the
    -- rebuild's shadow table the keyword is kept, so the engine creates and owns the sequence. SERIAL4 is not a type
    -- name the engine accepts in DDL at all, which is why a declared serial failed outright before this fold.
    -- The default names the sequence the column already owns when it has one (rendered as the catalog renders it,
    -- search_path-aware), else the one the ALTER pass creates by the engine's own naming convention.
    ALTER TABLE temp_columns ADD COLUMN "IsSerial" BOOLEAN NOT NULL DEFAULT FALSE, ADD COLUMN "SerialKeyword" TEXT;
    UPDATE temp_columns c
       SET "IsSerial" = TRUE,
           "SerialKeyword" = CASE TRIM(UPPER(c."DataType")) WHEN 'SERIAL2' THEN 'SMALLSERIAL' WHEN 'SERIAL8' THEN 'BIGSERIAL' ELSE 'SERIAL' END,
           "DataType" = CASE TRIM(UPPER(c."DataType")) WHEN 'SERIAL2' THEN 'INT2' WHEN 'SERIAL8' THEN 'INT8' ELSE 'INT4' END,
           "Nullable" = FALSE,
           "Default" = 'nextval(''' ||
                       CASE WHEN TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName")) IS NOT NULL
                             AND EXISTS (SELECT 1 FROM pg_attribute a
                                          WHERE a.attrelid = TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"))
                                            AND a.attname = c."Name" AND NOT a.attisdropped)
                             AND pg_get_serial_sequence(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"), c."Name") IS NOT NULL
                            THEN pg_get_serial_sequence(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"), c."Name")::regclass::text
                            ELSE QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName" || '_' || c."Name" || '_seq') END ||
                       '''::regclass)'
     WHERE TRIM(UPPER(c."DataType")) IN ('SERIAL2', 'SERIAL4', 'SERIAL8');
    -- Family defaults, applied AFTER the synonym fold so both spellings of a type reach one rule.
    -- ColumnTypeArguments renders the catalog side bare when the value equals the family default, so an
    -- explicitly-declared default has to be dropped here or it compares unequal to its own deployment --
    -- and the column is re-altered on every deploy for declaring what it already is.
    --   6 is the datetime family's default precision; 1 is BIT's default length ('bit' IS 'bit(1)').
    -- BIT VARYING is deliberately excluded: bare 'bit varying' is UNLIMITED, so 'bit varying(1)' is a
    -- different type, not a verbose spelling of the same one.
    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '\(6\)', '')
     WHERE "DataType" ~* '^(TIMESTAMPTZ|TIMESTAMP|TIMETZ|TIME)\(6\)';

    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '\(1\)', '')
     WHERE "DataType" ~* '^BIT\(1\)';

    SELECT STRING_AGG('DELETE FROM temp_columns WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_columns
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_indexes;
    CREATE TEMPORARY TABLE temp_indexes AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE((celem ->> 'PrimaryKey')::BOOLEAN, false) AS "PrimaryKey",
           COALESCE((celem ->> 'Unique')::BOOLEAN, false) AS "Unique",
           COALESCE((celem ->> 'UniqueConstraint')::BOOLEAN, false) AS "UniqueConstraint",
           COALESCE((celem ->> 'Clustered')::BOOLEAN, false) AS "Clustered",
           REGEXP_REPLACE(COALESCE(celem ->> 'IndexColumns', ''), '\s*,\s*', ',', 'g') AS "IndexColumns",
           COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
           -- A temporal key's backing index is GiST, implied by the flag rather than declared.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 AND COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) THEN 'gist'
                ELSE COALESCE(celem ->> 'AccessMethod', 'btree') END AS "AccessMethod",
           COALESCE(celem ->> 'Tablespace', '') AS "Tablespace",
           COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
           celem ->> 'Description' AS "Description",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           -- Below PG15 NULLS NOT DISTINCT does not exist: the effective column drives compare + emit
           -- (coerced false so an old target neither churns nor emits an unsupported clause); the raw
           -- declared value drives the unsupported-feature policy (fail | warn-with-downgrade).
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
           -- Index storage parameters (the WITH clause), canonicalised as key=value pairs sorted by key so
           -- reloptions' own ordering does not matter, with fillfactor excluded (FillFactor owns it). This is
           -- what carries a vector index's m / ef_construction / lists. Same shape as IndexOnlyQuench's own
           -- temp_indexes -- both must declare it because they build the table independently.
           COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                       FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)
                      WHERE sp.k <> 'fillfactor'), '') AS "StorageParameters"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Indexes')::JSON) AS celem(value);

    UPDATE temp_indexes -- Table-level setting overrides index-level setting when true
      SET "UpdateFillFactor" = true
      WHERE NOT "UpdateFillFactor"
        AND EXISTS (SELECT *
                      FROM temp_tables t
                      WHERE t."Schema" = "TableSchema"
                        AND t."Name" = "TableName"
                        AND t."UpdateFillFactor" = true);

    SELECT STRING_AGG('DELETE FROM temp_indexes WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_indexes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_checks;
    CREATE TEMPORARY TABLE temp_checks AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE(celem ->> 'Expression', '') AS "Expression",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           COALESCE((celem ->> 'Enforced')::BOOLEAN, true) AS "Enforced",
           COALESCE((celem ->> 'Validated')::BOOLEAN, true) AS "Validated",
           -- NULL when omitted: an existing constraint's state is converged only when the package declares it.
           (celem ->> 'Enforced')::BOOLEAN AS "EnforcedDeclared",
           (celem ->> 'Validated')::BOOLEAN AS "ValidatedDeclared",
           COALESCE((celem ->> 'NoInherit')::BOOLEAN, false) AS "NoInherit",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'CheckConstraints')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_checks WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_checks
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_fks;
    CREATE TEMPORARY TABLE temp_fks AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           celem ->> 'Columns' AS "Columns",
           celem ->> 'RelatedTableSchema' AS "RelatedTableSchema",
           celem ->> 'RelatedTable' AS "RelatedTable",
           celem ->> 'RelatedColumns' AS "RelatedColumns",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- 'NO ACTION' is a legal literal per the domain pattern, but extraction (confdeltype/confupdtype
           -- code 'a') always renders the default action as '' -- normalize the alias here, on the declared
           -- side only, so a package can spell it either way without churning against every '' package already
           -- on disk.
           COALESCE(NULLIF(celem ->> 'DeleteAction', 'NO ACTION'), '') AS "DeleteAction",
           COALESCE(NULLIF(celem ->> 'UpdateAction', 'NO ACTION'), '') AS "UpdateAction",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           celem ->> 'MatchType' AS "MatchType",
           COALESCE((celem ->> 'Enforced')::BOOLEAN, true) AS "Enforced",
           COALESCE((celem ->> 'Validated')::BOOLEAN, true) AS "Validated",
           -- NULL when omitted: an existing constraint's state is converged only when the package declares it.
           (celem ->> 'Enforced')::BOOLEAN AS "EnforcedDeclared",
           (celem ->> 'Validated')::BOOLEAN AS "ValidatedDeclared",
           -- ON DELETE SET NULL (columns) is PostgreSQL 15: the effective list drives compare + emit (empty below 15,
           -- where a plain SET NULL sets every column, so an old target neither churns nor emits the clause); the
           -- declared one drives the unsupported-feature policy. Written as the catalog reads it back: no spaces.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 15 THEN REGEXP_REPLACE(COALESCE(celem ->> 'SetNullColumns', ''), '\s*,\s*', ',', 'g') ELSE '' END AS "SetNullColumns",
           REGEXP_REPLACE(COALESCE(celem ->> 'SetNullColumns', ''), '\s*,\s*', ',', 'g') AS "SetNullColumnsDeclared"
    FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'ForeignKeys')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_fks WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_fks
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_statistics;
    CREATE TEMPORARY TABLE temp_statistics AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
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
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Statistics')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_statistics WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_statistics
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_excludes;
    CREATE TEMPORARY TABLE temp_excludes AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           (celem ->> 'ExcludeColumns')::JSON AS "ExcludeColumns",
           COALESCE(celem ->> 'AccessMethod', '') AS "AccessMethod",
           COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- The backing index's extras, as an index declares them; every storage parameter counts here, fillfactor
           -- included, there being no FillFactor property on an exclusion constraint.
           COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
           COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                       FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)), '') AS "StorageParameters",
           COALESCE(celem ->> 'Tablespace', '') AS "Tablespace"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'ExcludeConstraints')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_excludes WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_excludes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_policies;
    CREATE TEMPORARY TABLE temp_policies AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           pelem ->> 'Name' AS "Name",
           UPPER(COALESCE(pelem ->> 'Permissive', 'PERMISSIVE')) AS "Permissive",
           UPPER(COALESCE(pelem ->> 'Command', 'ALL')) AS "Command",
           COALESCE(NULLIF(pelem ->> 'Roles', ''), 'PUBLIC') AS "Roles",
           COALESCE(pelem ->> 'UsingExpression', '') AS "UsingExpression",
           COALESCE(pelem ->> 'WithCheckExpression', '') AS "WithCheckExpression",
           COALESCE(pelem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(pelem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Policies')::JSON) AS pelem(value);

    SELECT STRING_AGG('DELETE FROM temp_policies WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_policies
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);


END $_$;


--
-- Name: QuoteColumnList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."QuoteColumnList"(p_list text) RETURNS text
    LANGUAGE plpgsql
    AS $$
BEGIN
  RETURN (SELECT STRING_AGG("SchemaSmith"."QuoteName"("SchemaSmith"."BareName"(item)), ',')
            FROM UNNEST(STRING_TO_ARRAY(p_List, ',')) AS item);
END $$;


--
-- Name: QuoteIndexColumnList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."QuoteIndexColumnList"(p_list text) RETURNS text
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF p_List IS NULL OR TRIM(p_List) = '' THEN
        RETURN NULL;
    END IF;
    RETURN (SELECT STRING_AGG("SchemaSmith"."IndexKeyCanonical"(item, TRUE), ',' ORDER BY ord)
              FROM UNNEST("SchemaSmith"."SplitTopLevelList"(p_List)) WITH ORDINALITY AS u(item, ord)
             WHERE TRIM(item) <> '');
END $$;


--
-- Name: QuoteName(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."QuoteName"(p_name text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT
    AS $$
  SELECT '"' || REPLACE(p_Name, '"', '""') || '"'
$$;


--
-- Name: ReapplyPermissions(text, text, text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ReapplyPermissions"(IN p_script text, IN p_objecttype text, IN p_objectname text, IN p_whatif boolean)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
BEGIN
  IF NULLIF(p_Script, '') IS NULL THEN
    RETURN;
  END IF;
  IF p_WhatIf THEN
    RAISE NOTICE '  Would re-apply the privileges, owner and comments on %', p_ObjectName;
    CALL "SchemaSmith"."ExecuteOrDebug"(p_Script, TRUE);
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      VALUES (pg_backend_pid(), p_ObjectType, p_ObjectName, 'wouldReapply');
  ELSE
    RAISE NOTICE '  Re-applying the privileges, owner and comments on %', p_ObjectName;
    CALL "SchemaSmith"."ExecuteOrDebug"(p_Script, FALSE);
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      VALUES (pg_backend_pid(), p_ObjectType, p_ObjectName, 'reapplied');
  END IF;
END $$;


--
-- Name: RebuildBlockedReason(text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."RebuildBlockedReason"(p_schema text, p_table text) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $$
DECLARE
  v_oid OID;
  v_relkind "char";
BEGIN
  SELECT c.oid, c.relkind
  INTO v_oid, v_relkind
  FROM pg_catalog.pg_class c
  JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
  WHERE n.nspname = p_Schema
    AND c.relname = p_Table
    AND c.relkind IN ('r', 'p');

  -- Unknown table: there is nothing to rebuild, so nothing blocks one. The caller decides what a missing
  -- table means; this function does not invent a blocking reason for it.
  IF v_oid IS NULL THEN
    RETURN NULL;
  END IF;

  -- Partitioning is checked before inheritance because a partition is ALSO a pg_inherits child: reporting a
  -- leaf as a plain inheritance child would name the wrong state in the operator's error message.
  IF v_relkind = 'p' THEN
    RETURN 'the table is a partitioned table';
  END IF;

  IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = v_oid AND c.relispartition) THEN
    RETURN 'the table is a partition of a partitioned table';
  END IF;

  IF EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhrelid = v_oid) THEN
    RETURN 'the table inherits from a parent table';
  END IF;

  IF EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhparent = v_oid) THEN
    RETURN 'the table has child tables that inherit from it';
  END IF;

  -- pg_publication_tables resolves FOR ALL TABLES / FOR TABLES IN SCHEMA publications as well as
  -- individually-added articles, which pg_publication_rel alone would miss.
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_publication_tables pt
             WHERE pt.schemaname = p_Schema AND pt.tablename = p_Table) THEN
    RETURN 'the table is a member of a logical replication publication';
  END IF;

  RETURN NULL;
END $$;


--
-- Name: RebuildTable(text, text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."RebuildTable"(IN p_schema text, IN p_table text, IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  v_SchemaRaw TEXT;
  v_TableRaw TEXT;
  v_Qualified TEXT;
  v_ObjectName TEXT;
  v_PreserveSql TEXT;
  v_Oid OID;
  v_BlockedReason TEXT;
  v_ShadowRaw TEXT;
  v_OldRaw TEXT;
  v_ShadowQualified TEXT;
  v_OldQualified TEXT;
  v_ShadowColumnList TEXT;
  v_CopyColumnList TEXT;
  v_NeedsOverriding BOOLEAN;
  v_HasRows BOOLEAN;
  v_RowsBefore BIGINT;
  v_RowsAfter BIGINT;
  v_Col RECORD;
  v_SeqText TEXT;
  v_SeqName TEXT;
  v_SeqPosition BIGINT;
  v_LockSql TEXT;
  v_DropInboundFkSql TEXT;
  v_CreateShadowSql TEXT;
  v_CopySql TEXT;
  v_SeqRestoreSql TEXT;
  v_SeqRenameSql TEXT;
  v_SwapSql TEXT;
  v_DropOldSql TEXT;
BEGIN
  -- Identifiers are interpolated into dynamic DDL on the one code path in SchemaSmith that destroys data,
  -- so they go through quote_ident() rather than the hand-built '"' || x || '"' form the sibling quench
  -- scripts use. quote_ident is the engine's own escaper and cannot be broken out of by a name containing a
  -- double quote; the hand-built form silently can be, and here the consequence is DDL aimed at the wrong
  -- object. Same reasoning drives quote_literal() for every value embedded in a generated statement.
  v_SchemaRaw := TRIM(COALESCE(p_Schema, ''));
  v_TableRaw := TRIM(COALESCE(p_Table, ''));
  v_Qualified := quote_ident(v_SchemaRaw) || '.' || quote_ident(v_TableRaw);
  -- ChangeAudit's ObjectName shape on PostgreSQL is unquoted schema.name everywhere else, so match it --
  -- an operator filtering the manifest should not have to know which pass wrote the row.
  v_ObjectName := v_SchemaRaw || '.' || v_TableRaw;

  ----------------------------------------------------------------------------------------------------
  -- 1. REFUSE WHEN BLOCKED -- before any DDL, and in WhatIf too.
  --
  -- RebuildBlockedReason names the live state a shadow copy would silently destroy (a logical replication
  -- publication's article, an inheritance or partition edge, a partitioned parent that holds no rows of its
  -- own). A WhatIf preview that hid the refusal would tell the operator a rebuild is available on a table
  -- where it can never be, so the refusal fires in both modes.
  ----------------------------------------------------------------------------------------------------
  v_BlockedReason := "SchemaSmith"."RebuildBlockedReason"(v_SchemaRaw, v_TableRaw);
  IF v_BlockedReason IS NOT NULL THEN
    RAISE EXCEPTION 'Table rebuild refused for %: %. A rebuild replaces the table with a shadow copy, and that state lives outside the schema package -- the copy discards it and no re-deploy can put it back. Move this table with Before/After migration scripts, or clear the blocking state first and re-run.',
      v_ObjectName, v_BlockedReason;
  END IF;

  ----------------------------------------------------------------------------------------------------
  -- 2. CONTRACT AND SAFETY REFUSALS -- all before any DDL, all in both modes.
  ----------------------------------------------------------------------------------------------------

  -- No parsed working set in the session. Reaching the copy without one would build a shadow from nothing.
  -- This check has to come first among the working-set reads: plpgsql plans a statement on its first
  -- execution, so a static reference to a temp table that does not exist would surface the engine's
  -- "relation does not exist" instead of an explanation.
  IF to_regclass('pg_temp.temp_tables') IS NULL OR to_regclass('pg_temp.temp_columns') IS NULL THEN
    RAISE EXCEPTION 'Table rebuild refused for %: SchemaSmith.RebuildTable was called with no parsed table definition in scope. It reads the declared column set from the temp_tables / temp_columns temporary tables that ParseTableJsonIntoTempTables populates, so it must be called from a session where that parse has already run.',
      v_ObjectName;
  END IF;

  -- relkind 'r' only: a partitioned parent ('p') is already refused above, and a view or foreign table is
  -- not something this procedure knows how to replace.
  SELECT c.oid
    INTO v_Oid
    FROM pg_catalog.pg_class c
    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = v_SchemaRaw
      AND c.relname = v_TableRaw
      AND c.relkind = 'r';

  IF v_Oid IS NULL THEN
    RAISE EXCEPTION 'Table rebuild refused: % does not exist as an ordinary table. There is nothing to rebuild. If this table is mid-rename, the rename pass has to land before a rebuild can be considered.',
      v_ObjectName;
  END IF;

  IF NOT EXISTS (SELECT 1 FROM temp_tables t WHERE t."Schema" = v_SchemaRaw AND t."Name" = v_TableRaw) THEN
    RAISE EXCEPTION 'Table rebuild refused for %: the parsed working set carries no declaration for this table. Rebuilding to a definition that is not in the package would replace the table with an empty one.',
      v_ObjectName;
  END IF;

  -- An UNAPPLIED TABLE RENAME. The package renames OldName -> Name; if BOTH names resolve to live tables the
  -- rename has not happened (or has been re-declared), and rebuilding the destination would act on the wrong
  -- table while the source still holds rows. Refuse rather than pick one.
  IF EXISTS (SELECT 1
               FROM temp_tables t
               WHERE t."Schema" = v_SchemaRaw
                 AND t."Name" = v_TableRaw
                 AND COALESCE(t."OldName", '') <> ''
                 AND EXISTS (SELECT 1
                               FROM pg_catalog.pg_class oc
                               JOIN pg_catalog.pg_namespace onsp ON onsp.oid = oc.relnamespace
                               WHERE onsp.nspname = v_SchemaRaw
                                 AND oc.relname = t."OldName"
                                 AND oc.relkind IN ('r', 'p'))) THEN
    RAISE EXCEPTION 'Table rebuild refused for %: the package declares an OldName that still resolves to a live table, so a table rename is pending. Let the rename land first -- rebuilding now would copy from the wrong table.',
      v_ObjectName;
  END IF;

  -- An UNAPPLIED COLUMN RENAME. The copy matches columns BY CURRENT NAME. A column declared under its new
  -- name whose data still lives under OldName would match nothing, and the rebuild would drop that column's
  -- data with no error at all. This is the quietest data-loss shape in the whole procedure, so it is refused
  -- outright rather than guessed at.
  IF EXISTS (SELECT 1
               FROM temp_columns c
               WHERE c."TableSchema" = v_SchemaRaw
                 AND c."TableName" = v_TableRaw
                 AND COALESCE(c."OldName", '') <> ''
                 AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute oa
                               WHERE oa.attrelid = v_Oid AND oa.attname = c."OldName"
                                 AND oa.attnum > 0 AND NOT oa.attisdropped)
                 AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute na
                                   WHERE na.attrelid = v_Oid AND na.attname = c."Name"
                                     AND na.attnum > 0 AND NOT na.attisdropped)) THEN
    RAISE EXCEPTION 'Table rebuild refused for %: a declared column carries an OldName that still exists on the live table under that old name, so a column rename is pending. The copy matches columns by their current name and would silently discard that column''s data. Let the rename land first.',
      v_ObjectName;
  END IF;

  ----------------------------------------------------------------------------------------------------
  -- 3. NAMES FOR THE SHADOW AND THE RENAMED-OUT ORIGINAL.
  --
  -- PostgreSQL caps a relation name at 63 BYTES and TRUNCATES silently past it, so a name built from a long
  -- table name would not be the name the engine actually stored -- and every collision check and rename
  -- below would then be aimed at a name that does not exist. Truncate the base first, then refuse outright
  -- if the result still does not fit (a multi-byte name can exceed 63 bytes at 44 characters). Both working
  -- names are refused if already taken: a leftover from a previous run is an operator decision, not
  -- something to overwrite.
  ----------------------------------------------------------------------------------------------------
  v_ShadowRaw := LEFT(v_TableRaw, 44) || '_SchemaSmithRebuild';
  v_OldRaw := LEFT(v_TableRaw, 44) || '_SchemaSmithOld';

  IF OCTET_LENGTH(v_ShadowRaw) > 63 OR OCTET_LENGTH(v_OldRaw) > 63 THEN
    RAISE EXCEPTION 'Table rebuild refused for %: the working names this rebuild needs (% / %) do not fit PostgreSQL''s 63-byte relation-name limit, and a silently truncated name would make the swap and the collision checks target the wrong object.',
      v_ObjectName, v_ShadowRaw, v_OldRaw;
  END IF;

  v_ShadowQualified := quote_ident(v_SchemaRaw) || '.' || quote_ident(v_ShadowRaw);
  v_OldQualified := quote_ident(v_SchemaRaw) || '.' || quote_ident(v_OldRaw);

  IF to_regclass(v_ShadowQualified) IS NOT NULL OR to_regclass(v_OldQualified) IS NOT NULL THEN
    RAISE EXCEPTION 'Table rebuild refused for %: the working names % / % are already in use. That is normally a leftover from an interrupted rebuild -- inspect it and drop it deliberately rather than having this run overwrite it.',
      v_ObjectName, v_ShadowQualified, v_OldQualified;
  END IF;

  ----------------------------------------------------------------------------------------------------
  -- 4. COLUMN LISTS.
  --
  -- The shadow's CREATE takes the WHOLE declared column set, ordered by "_RowId" -- the order the columns
  -- appear in the package file. Generated columns are included: PostgreSQL allows a GENERATED ALWAYS AS
  -- (...) expression to reference a column DECLARED LATER in the same CREATE TABLE, so the declared order
  -- can be honoured literally with no follow-up ALTER.
  --
  -- The COPY moves only the INTERSECTION of declared and live, which is what makes the three cases fall out
  -- without special-casing: a column declared but not live is new (it takes its DEFAULT or NULL and must not
  -- appear in the SELECT), a column live but not declared is being removed (it appears in neither list), and
  -- a column on both sides carries its data.
  --
  -- Columns generated ON THE DECLARED SIDE are excluded from the copy, because the SHADOW derives them and
  -- INSERT cannot target a generated column at all. The exclusion is deliberately declared-side only: the
  -- live table is only ever READ from, and a live generated column the package now declares plain is
  -- perfectly selectable -- carrying its computed values across is the right answer, and excluding it on a
  -- live-side test would lose them silently.
  --
  -- A newly declared NOT NULL column with no DEFAULT on a non-empty table is NOT special-cased: the copy
  -- fails on the null violation, the transaction aborts, and the original table is untouched. Failing loudly
  -- beats inventing a value.
  --
  -- The insert list and the select list are ONE string by construction: same columns, same order, so they
  -- cannot drift apart into a positional mismatch that would write data into the wrong column.
  ----------------------------------------------------------------------------------------------------
  SELECT STRING_AGG(quote_ident(c."Name") || ' ' || CASE WHEN c."IsSerial" THEN c."SerialKeyword" ELSE c."DataType" END ||
           "SchemaSmith"."CollateClause"(c."Collation") ||
           CASE WHEN UPPER(COALESCE(c."Generated", 'NEVER')) LIKE 'GENERATED%IDENTITY%' THEN ' ' || c."Generated" ELSE '' END ||
           CASE WHEN COALESCE(c."Generated", 'NEVER') = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> ''
                THEN ' GENERATED ALWAYS AS (' || c."GenerationExpression" || ') ' || CASE WHEN c."Virtual" THEN 'VIRTUAL' ELSE 'STORED' END
                ELSE '' END ||
           CASE WHEN c."Nullable" THEN '' ELSE ' NOT NULL' END ||
           CASE WHEN UPPER(COALESCE(c."Generated", 'NEVER')) NOT LIKE 'GENERATED%IDENTITY%'
                 AND NOT (COALESCE(c."Generated", 'NEVER') = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '')
                 AND NOT c."IsSerial"
                 AND COALESCE(c."Default", '') <> ''
                THEN ' DEFAULT ' || c."Default" ELSE '' END,
         ', ' ORDER BY c."_RowId")
    INTO v_ShadowColumnList
    FROM temp_columns c
    WHERE c."TableSchema" = v_SchemaRaw
      AND c."TableName" = v_TableRaw
      -- VIRTUAL generated columns need PostgreSQL 18. Below it they cannot exist live either, and
      -- MissingIndexesAndConstraintsQuench already routes the declared-but-unsupported column through the
      -- unsupported-feature policy and records the downgrade. Skipping it here keeps the shadow buildable
      -- and leaves that ONE policy/manifest decision with the pass that owns it, rather than emitting a
      -- second downgrade row for the same column from a second place.
      AND NOT (c."Virtual" AND COALESCE(c."Generated", 'NEVER') = 'ALWAYS'
               AND COALESCE(c."GenerationExpression", '') <> ''
               AND "SchemaSmith"."ServerVersionNum"() < 18);

  IF COALESCE(v_ShadowColumnList, '') = '' THEN
    RAISE EXCEPTION 'Table rebuild refused for %: the declared definition produced no columns to build the replacement from.',
      v_ObjectName;
  END IF;

  SELECT STRING_AGG(quote_ident(c."Name"), ', ' ORDER BY c."_RowId")
    INTO v_CopyColumnList
    FROM temp_columns c
    WHERE c."TableSchema" = v_SchemaRaw
      AND c."TableName" = v_TableRaw
      AND NOT (COALESCE(c."Generated", 'NEVER') = 'ALWAYS' AND COALESCE(c."GenerationExpression", '') <> '')
      AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                    WHERE a.attrelid = v_Oid AND a.attname = c."Name"
                      AND a.attnum > 0 AND NOT a.attisdropped);

  -- Nothing to copy AND rows to lose. Every live column is being removed, so the rows would survive only as
  -- empty shells -- and manufacturing those is a guess about intent, not a data-preserving rebuild.
  IF v_CopyColumnList IS NULL THEN
    EXECUTE 'SELECT EXISTS (SELECT 1 FROM ' || v_Qualified || ')' INTO v_HasRows;
    IF v_HasRows THEN
      RAISE EXCEPTION 'Table rebuild refused for %: no declared column also exists on the live table, so there is nothing to copy, and the table is not empty. Rebuilding would destroy every row. Use Before/After migration scripts if the rows are meant to survive a full column replacement.',
        v_ObjectName;
    END IF;
  END IF;

  -- A GENERATED ALWAYS AS IDENTITY column rejects an explicit value unless the INSERT says OVERRIDING SYSTEM
  -- VALUE. Without it the copy fails outright on exactly the tables whose identifiers matter most. Gated on
  -- the column also being live, because a brand-new identity column is not in the copy list at all.
  SELECT EXISTS (SELECT 1
                   FROM temp_columns c
                   WHERE c."TableSchema" = v_SchemaRaw
                     AND c."TableName" = v_TableRaw
                     AND UPPER(COALESCE(c."Generated", '')) LIKE 'GENERATED ALWAYS AS IDENTITY%'
                     AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                                   WHERE a.attrelid = v_Oid AND a.attname = c."Name"
                                     AND a.attnum > 0 AND NOT a.attisdropped))
    INTO v_NeedsOverriding;

  ----------------------------------------------------------------------------------------------------
  -- 5. SEQUENCES -- capture the POSITION and the NAME before anything is created or copied.
  --
  -- POSITION. pg_sequences.last_value is the last value the sequence WROTE, which is not the same as the
  -- largest value the table still holds. With ids 1-3 and id 3 deleted, last_value is 3 while max(id) is 2;
  -- restoring to the copied max makes the next insert re-issue 3, a value already given to a row that
  -- existed, and anything that recorded the old 3 then aliases two different entities. PostgreSQL is
  -- unforgiving about it in a useful way -- the shadow's sequence is NOT advanced by an explicit-value copy,
  -- so the naive path fails immediately with a duplicate key on id 1 rather than quietly re-issuing later --
  -- but it is wrong either way. So: capture first, setval to the capture, never to max(). last_value is NULL
  -- until the sequence has issued something, which distinguishes "never inserted" from "seeded at 1";
  -- forcing a never-used sequence would burn its start value for no reason, so that case is skipped.
  --
  -- NAME -- the PostgreSQL-only trap. An identity/serial column owns a NAMED sequence, and the sequence does
  -- NOT follow a table rename. Rebuild t through t_SchemaSmithRebuild and the surviving table ends up using
  -- t_SchemaSmithRebuild_id_seq. The data is correct, so a single functional test passes; the defect only
  -- shows up in a pg_dump or a puzzled \d, and it compounds across repeated rebuilds. The fix is in the
  -- DROP/RENAME script below and its ORDERING IS LOAD-BEARING: the old table still owns the natural sequence
  -- name until it is dropped, so the DROP must come first or the rename collides.
  --
  -- The names are derived with pg_get_serial_sequence rather than string-built, and resolved at RUN time
  -- inside the emitted statement, so the shadow's ACTUAL sequence is renamed even where PostgreSQL had to
  -- truncate or disambiguate the name it generated. pg_get_serial_sequence is called one column at a time in
  -- this loop rather than joined into the query: it ERRORS on a column that does not exist, and a planner
  -- free to evaluate it before the live-column join would hit exactly that.
  --
  -- KNOWN GAP, deliberate: a declared identity column that is NOT on the live table has no captured natural
  -- name to restore -- PostgreSQL names the shadow's new sequence after the shadow -- so its name is left
  -- alone rather than renamed to a string-built guess on a path that destroys data. It does not compound:
  -- the next rebuild captures that name as the natural one and restores it.
  ----------------------------------------------------------------------------------------------------
  FOR v_Col IN
    SELECT c."Name" AS "ColumnName"
      FROM temp_columns c
      JOIN pg_catalog.pg_attribute a ON a.attrelid = v_Oid AND a.attname = c."Name"
                                    AND a.attnum > 0 AND NOT a.attisdropped
      WHERE c."TableSchema" = v_SchemaRaw
        AND c."TableName" = v_TableRaw
        -- Only a column the SHADOW will build with a sequence of its own is interesting here. A live
        -- sequence whose column the package no longer declares as identity/serial simply dies with the old
        -- table, and there is nothing on the new one to restore it to.
        AND (UPPER(COALESCE(c."Generated", 'NEVER')) LIKE 'GENERATED%IDENTITY%'
             OR c."IsSerial")
      ORDER BY c."_RowId"
  LOOP
    v_SeqText := pg_get_serial_sequence(v_Qualified, v_Col."ColumnName");

    IF v_SeqText IS NULL THEN
      -- The live column carries no sequence but the package now declares one. There is no counter to carry
      -- and no name to put back -- but the copied rows already hold values, and PostgreSQL does NOT advance
      -- a sequence for an explicit-value insert, so the shadow's brand-new sequence would still be sitting
      -- at its start value and the very next insert would collide with a copied row. (SQL Server hides this
      -- case: IDENTITY_INSERT advances the counter to the highest value inserted, so 3a has nothing to do
      -- here.) Seed past the data instead. max() is the right authority in THIS case precisely because no
      -- counter ever existed to be more authoritative than it -- which is not true anywhere else.
      EXECUTE 'SELECT MAX(' || quote_ident(v_Col."ColumnName") || ') FROM ' || v_Qualified INTO v_SeqPosition;
      IF v_SeqPosition IS NOT NULL THEN
        v_SeqRestoreSql := COALESCE(v_SeqRestoreSql || CHR(10), '') ||
          'RAISE NOTICE ' || quote_literal('  Seeding new sequence past the copied data at ' || v_SeqPosition::TEXT || ' for ' || v_ObjectName || '.' || v_Col."ColumnName") || ';' || CHR(10) ||
          'PERFORM setval(pg_get_serial_sequence(' || quote_literal(v_ShadowQualified) || ', ' ||
            quote_literal(v_Col."ColumnName") || '), ' || v_SeqPosition::TEXT || ', TRUE);';
      END IF;
      CONTINUE;
    END IF;

    SELECT s.relname, sq.last_value
      INTO v_SeqName, v_SeqPosition
      FROM pg_catalog.pg_class s
      JOIN pg_catalog.pg_namespace sn ON sn.oid = s.relnamespace
      LEFT JOIN pg_catalog.pg_sequences sq ON sq.schemaname = sn.nspname AND sq.sequencename = s.relname
      WHERE s.oid = v_SeqText::REGCLASS;

    IF v_SeqPosition IS NOT NULL THEN
      v_SeqRestoreSql := COALESCE(v_SeqRestoreSql || CHR(10), '') ||
        'RAISE NOTICE ' || quote_literal('  Restoring sequence position ' || v_SeqPosition::TEXT || ' for ' || v_ObjectName || '.' || v_Col."ColumnName") || ';' || CHR(10) ||
        'PERFORM setval(pg_get_serial_sequence(' || quote_literal(v_ShadowQualified) || ', ' ||
          quote_literal(v_Col."ColumnName") || '), ' || v_SeqPosition::TEXT || ', TRUE);';
    END IF;

    -- Resolved against v_Qualified, which by the time this statement runs names the SWAPPED-IN shadow.
    -- EXECUTE rather than a literal ALTER SEQUENCE because the shadow's sequence name is not knowable until
    -- it exists -- and a WhatIf preview has to be able to show this statement without creating anything.
    v_SeqRenameSql := COALESCE(v_SeqRenameSql || CHR(10), '') ||
      'RAISE NOTICE ' || quote_literal('  Restoring sequence name ' || v_SeqName) || ';' || CHR(10) ||
      'EXECUTE ' || quote_literal('ALTER SEQUENCE ') || ' || pg_get_serial_sequence(' ||
        quote_literal(v_Qualified) || ', ' || quote_literal(v_Col."ColumnName") || ') || ' ||
        quote_literal(' RENAME TO ' || quote_ident(v_SeqName)) || ';';
  END LOOP;

  ----------------------------------------------------------------------------------------------------
  -- 6. BUILD EVERY STATEMENT UP FRONT.
  --
  -- Built before anything executes so WhatIf can print exactly what a real run would do, from exactly the
  -- same source -- a preview assembled by a second code path is a preview of something else. Each script is
  -- valid plpgsql because ExecuteOrDebug runs it inside a DO block (hence PERFORM, not SELECT).
  ----------------------------------------------------------------------------------------------------

  -- ACCESS EXCLUSIVE, held for the life of the transaction: without it a row inserted by another session
  -- AFTER the copy scan and BEFORE the swap is copied nowhere and then dropped with the old table -- a
  -- silent loss with no error on either side.
  v_LockSql := 'LOCK TABLE ' || v_Qualified || ' IN ACCESS EXCLUSIVE MODE;';

  -- Inbound foreign keys: OTHER tables pointing AT this one (a self-reference included -- it is declared in
  -- this table's own JSON and comes back with the rest). These must go before the swap, and the reason is
  -- NOT that they block the DROP.
  --
  -- An inbound foreign key FOLLOWS a table rename on PostgreSQL, so after a swap the child would be
  -- constrained against the table that was moved aside instead of the one that replaced it. The DROP failing
  -- afterwards is merely what makes that visible.
  --
  -- They are NOT re-added here. Each one is defined in its OWNING table's JSON, so that table's foreign-key
  -- quench pass sees it missing and re-creates it from the package. Re-adding them inside this procedure
  -- would mean maintaining FK construction against a second source of truth.
  SELECT STRING_AGG('RAISE NOTICE ' || quote_literal('  Dropping inbound foreign key ' || pn.nspname || '.' || pc.relname || '.' || con.conname) || ';' || CHR(10) ||
                    'ALTER TABLE ' || quote_ident(pn.nspname) || '.' || quote_ident(pc.relname) ||
                      ' DROP CONSTRAINT ' || quote_ident(con.conname) || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''foreignKey'', ' ||
                      quote_literal(pn.nspname || '.' || pc.relname || '.' || con.conname) || ', ''dropped'');', CHR(10))
    INTO v_DropInboundFkSql
    FROM pg_catalog.pg_constraint con
    JOIN pg_catalog.pg_class pc ON pc.oid = con.conrelid
    JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
    WHERE con.contype = 'f'
      AND con.confrelid = v_Oid;

  v_CreateShadowSql := 'CREATE TABLE ' || v_ShadowQualified || ' (' || v_ShadowColumnList || ');';

  v_CopySql := CASE WHEN v_CopyColumnList IS NULL THEN NULL
                    ELSE 'INSERT INTO ' || v_ShadowQualified || ' (' || v_CopyColumnList || ')' || CHR(10) ||
                         CASE WHEN v_NeedsOverriding THEN '  OVERRIDING SYSTEM VALUE' || CHR(10) ELSE '' END ||
                         '  SELECT ' || v_CopyColumnList || ' FROM ' || v_Qualified || ';'
               END;

  v_SwapSql := 'ALTER TABLE ' || v_Qualified || ' RENAME TO ' || quote_ident(v_OldRaw) || ';' || CHR(10) ||
               'ALTER TABLE ' || v_ShadowQualified || ' RENAME TO ' || quote_ident(v_TableRaw) || ';';

  -- The DROP comes FIRST and the sequence renames follow it -- see section 5 for why that order cannot be
  -- flipped. They are ONE script so nothing can ever run them apart. No CASCADE: a view or other dependent
  -- that would block this DROP is the user's object, and silently destroying it is not this procedure's
  -- call. The DROP fails, the transaction aborts, and the original table is still standing under its own
  -- name with its rows and its inbound keys.
  v_DropOldSql := 'DROP TABLE ' || v_OldQualified || ';' || COALESCE(CHR(10) || v_SeqRenameSql, '');

  -- What the swap strips: the ACL, owner and comments sit on the relation, and the one renamed out is the one that
  -- has them. Captured now, put back on the replacement after the swap.
  v_PreserveSql := "SchemaSmith"."CapturePermissions"(v_SchemaRaw, v_TableRaw, 'TABLE');

  ----------------------------------------------------------------------------------------------------
  -- 7. WHATIF -- print, execute nothing.
  ----------------------------------------------------------------------------------------------------
  IF p_WhatIf THEN
    RAISE NOTICE '  Would rebuild table %', v_ObjectName;
    CALL "SchemaSmith"."ExecuteOrDebug"(v_LockSql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_DropInboundFkSql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_CreateShadowSql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_CopySql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_SeqRestoreSql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_SwapSql, TRUE);
    CALL "SchemaSmith"."ExecuteOrDebug"(v_DropOldSql, TRUE);
    CALL "SchemaSmith"."ReapplyPermissions"(v_PreserveSql, 'table', v_ObjectName, TRUE);

    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      VALUES (pg_backend_pid(), 'table', v_ObjectName, 'wouldRebuild');

    -- WhatIf twin of the 'foreignKey'/'dropped' rows embedded in the drop batch above (that batch is
    -- printed, not executed, under WhatIf). Same source and same ObjectName shape as ModifiedTableQuench, so
    -- a preview's manifest lists the inbound keys a real run would take out.
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'foreignKey', pn.nspname || '.' || pc.relname || '.' || con.conname, 'wouldDrop'
        FROM pg_catalog.pg_constraint con
        JOIN pg_catalog.pg_class pc ON pc.oid = con.conrelid
        JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
        WHERE con.contype = 'f'
          AND con.confrelid = v_Oid;
    RETURN;
  END IF;

  ----------------------------------------------------------------------------------------------------
  -- 8. THE DESTRUCTIVE SEQUENCE -- see the ATOMICITY note at the top of this file for what a failure at any
  -- point below leaves behind. Nothing here is wrapped in an EXCEPTION block, on purpose.
  ----------------------------------------------------------------------------------------------------
  RAISE NOTICE '  Rebuilding table %', v_ObjectName;

  CALL "SchemaSmith"."ExecuteOrDebug"(v_LockSql, FALSE);

  -- Counted under the lock taken above, so the before/after comparison below is a real invariant and not a
  -- race. This is the one operation in SchemaSmith that destroys user data, so it pays for a verification
  -- scan rather than trusting that INSERT ... SELECT moved everything.
  EXECUTE 'SELECT COUNT(*) FROM ' || v_Qualified INTO v_RowsBefore;

  CALL "SchemaSmith"."ExecuteOrDebug"(v_DropInboundFkSql, FALSE);
  CALL "SchemaSmith"."ExecuteOrDebug"(v_CreateShadowSql, FALSE);

  IF v_CopySql IS NOT NULL THEN
    CALL "SchemaSmith"."ExecuteOrDebug"(v_CopySql, FALSE);

    EXECUTE 'SELECT COUNT(*) FROM ' || v_ShadowQualified INTO v_RowsAfter;

    IF COALESCE(v_RowsAfter, -1) <> v_RowsBefore THEN
      RAISE EXCEPTION 'Table rebuild aborted for %: the replacement holds % rows but the original holds %. Nothing has been changed -- the whole rebuild is rolled back.',
        v_ObjectName, COALESCE(v_RowsAfter, -1), v_RowsBefore;
    END IF;
  END IF;

  CALL "SchemaSmith"."ExecuteOrDebug"(v_SeqRestoreSql, FALSE);
  CALL "SchemaSmith"."ExecuteOrDebug"(v_SwapSql, FALSE);
  CALL "SchemaSmith"."ExecuteOrDebug"(v_DropOldSql, FALSE);
  CALL "SchemaSmith"."ReapplyPermissions"(v_PreserveSql, 'table', v_ObjectName, FALSE);

  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
    VALUES (pg_backend_pid(), 'table', v_ObjectName, 'rebuilt');
END $$;


--
-- Name: RecordWouldChanges(text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."RecordWouldChanges"(IN p_script text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
    m TEXT[];
BEGIN
    FOR m IN
        SELECT regexp_matches(COALESCE(p_Script, ''),
            'INSERT INTO "SchemaSmith"\."ChangeAudit"\s*\("SessionId",\s*"ObjectType",\s*"ObjectName",\s*"ActionType"(?:,\s*"Mode")?\)\s*VALUES\s*\(pg_backend_pid\(\),\s*''((?:[^'']|'''')*)'',\s*''((?:[^'']|'''')*)'',\s*''(created|modified|dropped)''(?:,\s*(?:''([a-z]+)''|NULL))?\)',
            'g')
    LOOP
        -- The form the statement takes (OnlineApply) rides along when the row names one.
        INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode")
            VALUES (pg_backend_pid(), REPLACE(m[1], '''''', ''''), REPLACE(m[2], '''''', ''''),
                    CASE m[3] WHEN 'created' THEN 'wouldCreate' WHEN 'modified' THEN 'wouldModify' ELSE 'wouldDrop' END, m[4]);
    END LOOP;
END $$;


--
-- Name: RefuseUnmetOnlineRequire(text, boolean, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."RefuseUnmetOnlineRequire"(IN p_onlineapply text, IN p_whatif boolean, IN p_indexesonly boolean)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  v_refused TEXT;
BEGIN
  DROP TABLE IF EXISTS temp_online_builds;
  CREATE TEMPORARY TABLE temp_online_builds AS
    SELECT ti."TableSchema", ti."TableName", ti."Name",
           CASE WHEN ti."WithoutOverlaps" THEN 'withoutOverlaps' WHEN ti."PrimaryKey" OR ti."UniqueConstraint" THEN 'constraint' ELSE 'index' END AS "Kind",
           NOT EXISTS (SELECT 1 FROM pg_index idx
                         JOIN pg_class tc ON tc.oid = idx.indrelid
                         JOIN pg_namespace tn ON tn.oid = tc.relnamespace
                         JOIN pg_class i ON i.oid = idx.indexrelid
                        WHERE tn.nspname = ti."TableSchema" AND tc.relname = ti."TableName" AND i.relname = ti."Name") AS "Missing"
      FROM temp_indexes ti;
  IF NOT p_IndexesOnly THEN
    INSERT INTO temp_online_builds
      SELECT tx."TableSchema", tx."TableName", tx."Name", 'exclusion',
             NOT EXISTS (SELECT 1 FROM pg_constraint con
                           JOIN pg_class rel ON rel.oid = con.conrelid
                           JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                          WHERE con.contype = 'x' AND nsp.nspname = tx."TableSchema" AND rel.relname = tx."TableName" AND con.conname = tx."Name")
        FROM temp_excludes tx;
    INSERT INTO temp_online_builds
      SELECT fk."TableSchema", fk."TableName", fk."Name", 'foreignKey',
             NOT EXISTS (SELECT 1 FROM pg_constraint con
                           JOIN pg_class rel ON rel.oid = con.conrelid
                           JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                          WHERE con.contype = 'f' AND nsp.nspname = fk."TableSchema" AND rel.relname = fk."TableName" AND con.conname = fk."Name")
        FROM temp_fks fk;
  END IF;

  SELECT STRING_AGG(b."TableSchema" || '.' || b."TableName" || '.' || b."Name" || ' (' ||
                    "SchemaSmith"."OnlineUnavailableReason"(b."TableSchema", b."TableName", b."Kind") || ')', '; '
                    ORDER BY b."TableSchema", b."TableName", b."Name")
    INTO v_refused
    FROM temp_online_builds b
   WHERE "SchemaSmith"."OnlineApplyMode"(p_OnlineApply, b."TableSchema", b."TableName") = 'REQUIRE'
     AND "SchemaSmith"."OnlineUnavailableReason"(b."TableSchema", b."TableName", b."Kind") IS NOT NULL
     AND (b."Missing"
          OR (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                    WHERE a."SessionId" = pg_backend_pid() AND a."ActionType" = 'wouldDrop'
                                      AND a."ObjectName" = b."TableSchema" || '.' || b."TableName" || '.' || b."Name")));
  DROP TABLE IF EXISTS temp_online_builds;
  IF v_refused IS NOT NULL THEN
    RAISE EXCEPTION 'OnlineApply is Require, and these cannot be built online: %. Set the table''s OnlineApply to Prefer to build them with the plain statement.', v_refused;
  END IF;
END $$;


--
-- Name: ReplicaIdentityQuench(boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ReplicaIdentityQuench"(IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
    sql_script TEXT;
    bad_row RECORD;
BEGIN
    -- An undeclared ReplicaIdentity means "leave the server alone", so this is a hard no-op for every
    -- package authored before this shipped -- including every package extraction produces for a table
    -- still at the default.
    IF NOT EXISTS (SELECT 1 FROM temp_tables WHERE COALESCE("ReplicaIdentity", '') != '') THEN
        RETURN;
    END IF;

    FOR bad_row IN
        SELECT "Schema", "Name"
          FROM temp_tables
         WHERE "ReplicaIdentity" = 'INDEX'
           AND COALESCE("ReplicaIdentityIndex", '') = ''
    LOOP
        RAISE EXCEPTION 'Table %.% declares ReplicaIdentity INDEX but no ReplicaIdentityIndex. Name the unique index that carries the identity.',
            bad_row."Schema", bad_row."Name";
    END LOOP;

    -- Under WhatIf nothing has been created, so a not-yet-existing index is expected rather than wrong.
    IF NOT p_WhatIf THEN
        FOR bad_row IN
            SELECT t."Schema", t."Name", t."ReplicaIdentityIndex"
              FROM temp_tables t
             WHERE t."ReplicaIdentity" = 'INDEX'
               AND NOT EXISTS (SELECT 1
                                 FROM pg_class ic
                                 JOIN pg_namespace n ON n.oid = ic.relnamespace
                                WHERE ic.relname = t."ReplicaIdentityIndex"
                                  AND n.nspname = t."Schema"
                                  AND ic.relkind = 'i')
               -- OnlineApply: an index built concurrently arrives after this procedure, and the identity with it.
               AND NOT "SchemaSmith"."OnlineBuildQueued"(t."Schema", t."ReplicaIdentityIndex")
        LOOP
            RAISE EXCEPTION 'Table %.% declares ReplicaIdentityIndex "%" but no such index exists. PostgreSQL requires a unique, non-partial index over NOT NULL columns.',
                bad_row."Schema", bad_row."Name", bad_row."ReplicaIdentityIndex";
        END LOOP;
    END IF;

    RAISE NOTICE 'Fixup Replica Identity';
    SELECT STRING_AGG('RAISE NOTICE ''  Setting replica identity for ' || t."Schema" || '.' || t."Name" || ''';' || CHR(10) ||
                      "SchemaSmith"."AfterOnlineBuild"(t."Schema", CASE WHEN t."ReplicaIdentity" = 'INDEX' THEN t."ReplicaIdentityIndex" END,
                        'Setting replica identity for ' || t."Schema" || '.' || t."Name",
                        'ALTER TABLE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' REPLICA IDENTITY ' ||
                        CASE t."ReplicaIdentity"
                             WHEN 'INDEX' THEN 'USING INDEX ' || "SchemaSmith"."QuoteName"(t."ReplicaIdentityIndex")
                             ELSE t."ReplicaIdentity"
                             END || ';'), CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN pg_class c ON c.relname = t."Name"
                     AND c.relnamespace IN (SELECT oid FROM pg_namespace WHERE nspname = t."Schema")
                     AND c.relkind = 'r'
     WHERE t."ReplicaIdentity" != ''
       -- Compare the MODE, and for INDEX also the index actually carrying the identity: switching the
       -- identity from one unique index to another leaves relreplident at 'i' and would otherwise look
       -- like no change at all.
       AND (CASE c.relreplident WHEN 'd' THEN 'DEFAULT' WHEN 'f' THEN 'FULL' WHEN 'n' THEN 'NOTHING' WHEN 'i' THEN 'INDEX' END
              IS DISTINCT FROM t."ReplicaIdentity"
            OR (t."ReplicaIdentity" = 'INDEX'
                AND COALESCE((SELECT ic.relname
                                FROM pg_index ix
                                JOIN pg_class ic ON ic.oid = ix.indexrelid
                               WHERE ix.indrelid = c.oid
                                 AND ix.indisreplident), '') IS DISTINCT FROM t."ReplicaIdentityIndex"));
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
END $$;


--
-- Name: SequenceQuench(character varying, text, boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."SequenceQuench"(IN p_productname character varying, IN p_sequences text, IN p_whatif boolean DEFAULT false)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT;
BEGIN
  -- Converges declared sequences.
  --
  -- Unlike enum types, every attribute here is genuinely alterable in place, so this converges properly
  -- and has nothing to refuse.
  --
  -- THE CURRENT VALUE IS NEVER TOUCHED, and that is the important line. A sequence's current position is
  -- DATA -- it records which numbers have already been handed out. "Start" is the declared starting
  -- point, which only applies at creation. Managing the current value would mean a deploy resetting a
  -- live sequence and re-issuing keys that are already in use, so nothing here reads or writes it.
  --
  -- ENGINE-OWNED SEQUENCES ARE INVISIBLE HERE by construction: this only ever considers what the package
  -- declares, and extraction excludes any sequence owned by a serial/IDENTITY column. Those belong to the
  -- column that generated them.
  DROP TABLE IF EXISTS temp_sequences;
  CREATE TEMPORARY TABLE temp_sequences AS
  WITH src(arr) AS (VALUES(p_Sequences::JSON))
  SELECT COALESCE(elem ->> 'Schema', 'public') AS "Schema",
         elem ->> 'Name' AS "Name",
         COALESCE(elem ->> 'DataType', 'bigint') AS "DataType",
         (elem ->> 'Start')::BIGINT AS "Start",
         COALESCE((elem ->> 'Increment')::BIGINT, 1) AS "Increment",
         (elem ->> 'MinValue')::BIGINT AS "MinValue",
         (elem ->> 'MaxValue')::BIGINT AS "MaxValue",
         COALESCE((elem ->> 'Cache')::BIGINT, 1) AS "Cache",
         COALESCE((elem ->> 'Cycle')::BOOLEAN, false) AS "Cycle",
         LOWER(NULLIF(TRIM(elem ->> 'PersistenceType'), '')) AS "PersistenceType",
         COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
         elem ->> 'Description' AS "Description"
    FROM src, JSON_ARRAY_ELEMENTS(arr) AS elem;

  -- Evaluate ShouldApplyExpression: drop sequences whose condition is false so a conditional variant is
  -- SKIPPED rather than silently always applied. Always executes, even under --WhatIf -- this filters the
  -- internal working set, it is not user-visible DDL.
  SELECT STRING_AGG('DELETE FROM temp_sequences WHERE "Schema" = ''' || "Schema" || ''' AND "Name" = ''' || "Name" || ''' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
    INTO sql_script
    FROM temp_sequences
    WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

  -- Unsupported-feature policy: an UNLOGGED sequence needs PostgreSQL 15. Below it the clause is left off the create
  -- and the persistence change below is skipped; 'fail' refuses naming the sequences, 'warn' records each as
  -- downgraded.
  IF "SchemaSmith"."ServerVersionNum"() < 15 AND EXISTS (SELECT 1 FROM temp_sequences WHERE "PersistenceType" = 'unlogged') THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail' THEN
      RAISE EXCEPTION 'An UNLOGGED sequence requires PostgreSQL 15 (detected major %); sequence(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("Schema" || '.' || "Name", ', ') FROM temp_sequences WHERE "PersistenceType" = 'unlogged');
    END IF;
    INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
      SELECT pg_backend_pid(), 'UNLOGGED sequence (PG15)', "Schema" || '.' || "Name", 'downgraded'
        FROM temp_sequences WHERE "PersistenceType" = 'unlogged';
  END IF;

  RAISE NOTICE 'Add Missing Sequences';
  SELECT STRING_AGG('RAISE NOTICE ''  Create sequence ' || s."Schema" || '.' || s."Name" || ''';' || CHR(10) ||
                    'CREATE ' || CASE WHEN s."PersistenceType" = 'unlogged' AND "SchemaSmith"."ServerVersionNum"() >= 15 THEN 'UNLOGGED ' ELSE '' END ||
                    'SEQUENCE ' || "SchemaSmith"."QuoteName"(s."Schema") || '.' || "SchemaSmith"."QuoteName"(s."Name") || ' AS ' || s."DataType" ||
                    ' INCREMENT BY ' || s."Increment" ||
                    CASE WHEN s."MinValue" IS NOT NULL THEN ' MINVALUE ' || s."MinValue" ELSE ' NO MINVALUE' END ||
                    CASE WHEN s."MaxValue" IS NOT NULL THEN ' MAXVALUE ' || s."MaxValue" ELSE ' NO MAXVALUE' END ||
                    CASE WHEN s."Start" IS NOT NULL THEN ' START WITH ' || s."Start" ELSE '' END ||
                    ' CACHE ' || s."Cache" ||
                    CASE WHEN s."Cycle" THEN ' CYCLE' ELSE ' NO CYCLE' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''sequence'', ''' || s."Schema" || '.' || s."Name" || ''', ''created'');', CHR(10))
    INTO sql_script
    FROM temp_sequences s
   WHERE NOT EXISTS (SELECT 1 FROM pg_class c
                       JOIN pg_namespace n ON n.oid = c.relnamespace
                      WHERE c.relname = s."Name" AND n.nspname = s."Schema" AND c.relkind = 'S');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Converge the ones that exist. Every clause below is emitted only when it actually differs, so an
  -- unchanged sequence produces no statement at all rather than a no-op ALTER on every deploy.
  --
  -- START is compared but NOT restarted: ALTER SEQUENCE ... START WITH changes the declared start for a
  -- future RESTART and leaves the current value alone, which is exactly the intent. Nothing here emits
  -- RESTART, because that WOULD move the current value.
  RAISE NOTICE 'Fixup Modified Sequences';
  SELECT STRING_AGG('RAISE NOTICE ''  Altering sequence ' || s."Schema" || '.' || s."Name" || ''';' || CHR(10) ||
                    'ALTER SEQUENCE ' || "SchemaSmith"."QuoteName"(s."Schema") || '.' || "SchemaSmith"."QuoteName"(s."Name") ||
                    CASE WHEN FORMAT_TYPE(q.seqtypid, NULL) <> s."DataType" THEN ' AS ' || s."DataType" ELSE '' END ||
                    CASE WHEN q.seqincrement <> s."Increment" THEN ' INCREMENT BY ' || s."Increment" ELSE '' END ||
                    CASE WHEN s."MinValue" IS NOT NULL AND q.seqmin <> s."MinValue" THEN ' MINVALUE ' || s."MinValue"
                         -- Declared value CLEARED (back to unset) but the server still carries a non-default
                         -- bound: reset it. NO MINVALUE/NO MAXVALUE restore PostgreSQL's own default (1 or the
                         -- type min for ascending/descending), gated on "not already default" so an unchanged
                         -- sequence emits nothing. (Start has no NO-START primitive and only affects a future
                         -- RESTART, so a cleared Start is deliberately not reset here.)
                         WHEN s."MinValue" IS NULL AND q.seqmin <> (CASE WHEN q.seqincrement > 0 THEN 1 ELSE (CASE FORMAT_TYPE(q.seqtypid, NULL) WHEN 'smallint' THEN -32768 WHEN 'integer' THEN -2147483648 ELSE -9223372036854775808 END) END) THEN ' NO MINVALUE'
                         ELSE '' END ||
                    CASE WHEN s."MaxValue" IS NOT NULL AND q.seqmax <> s."MaxValue" THEN ' MAXVALUE ' || s."MaxValue"
                         WHEN s."MaxValue" IS NULL AND q.seqmax <> (CASE WHEN q.seqincrement > 0 THEN (CASE FORMAT_TYPE(q.seqtypid, NULL) WHEN 'smallint' THEN 32767 WHEN 'integer' THEN 2147483647 ELSE 9223372036854775807 END) ELSE -1 END) THEN ' NO MAXVALUE'
                         ELSE '' END ||
                    CASE WHEN s."Start" IS NOT NULL AND q.seqstart <> s."Start" THEN ' START WITH ' || s."Start" ELSE '' END ||
                    CASE WHEN q.seqcache <> s."Cache" THEN ' CACHE ' || s."Cache" ELSE '' END ||
                    CASE WHEN q.seqcycle <> s."Cycle" THEN CASE WHEN s."Cycle" THEN ' CYCLE' ELSE ' NO CYCLE' END ELSE '' END ||
                    ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''sequence'', ''' || s."Schema" || '.' || s."Name" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_sequences s
    JOIN pg_class c ON c.relname = s."Name" AND c.relkind = 'S'
    JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = s."Schema"
    JOIN pg_sequence q ON q.seqrelid = c.oid
   WHERE FORMAT_TYPE(q.seqtypid, NULL) <> s."DataType"
      OR q.seqincrement <> s."Increment"
      OR (s."MinValue" IS NOT NULL AND q.seqmin <> s."MinValue")
      OR (s."MinValue" IS NULL AND q.seqmin <> (CASE WHEN q.seqincrement > 0 THEN 1 ELSE (CASE FORMAT_TYPE(q.seqtypid, NULL) WHEN 'smallint' THEN -32768 WHEN 'integer' THEN -2147483648 ELSE -9223372036854775808 END) END))
      OR (s."MaxValue" IS NOT NULL AND q.seqmax <> s."MaxValue")
      OR (s."MaxValue" IS NULL AND q.seqmax <> (CASE WHEN q.seqincrement > 0 THEN (CASE FORMAT_TYPE(q.seqtypid, NULL) WHEN 'smallint' THEN 32767 WHEN 'integer' THEN 2147483647 ELSE 9223372036854775807 END) ELSE -1 END))
      OR (s."Start" IS NOT NULL AND q.seqstart <> s."Start")
      OR q.seqcache <> s."Cache"
      OR q.seqcycle <> s."Cycle";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- Persistence is its own statement (ALTER SEQUENCE ... SET LOGGED / UNLOGGED, PostgreSQL 15+). Only a declared
  -- value is converged, so a package that leaves it out never touches an existing sequence.
  RAISE NOTICE 'Fixup Sequence Persistence';
  SELECT STRING_AGG('RAISE NOTICE ''  Setting sequence ' || s."Schema" || '.' || s."Name" || ' ' || UPPER(s."PersistenceType") || ''';' || CHR(10) ||
                    'ALTER SEQUENCE ' || "SchemaSmith"."QuoteName"(s."Schema") || '.' || "SchemaSmith"."QuoteName"(s."Name") || ' SET ' || UPPER(s."PersistenceType") || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''sequence'', ''' || s."Schema" || '.' || s."Name" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_sequences s
    JOIN pg_class c ON c.relname = s."Name" AND c.relkind = 'S'
    JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = s."Schema"
   WHERE s."PersistenceType" IN ('logged', 'unlogged')
     AND "SchemaSmith"."ServerVersionNum"() >= 15
     AND (s."PersistenceType" = 'unlogged') <> (c.relpersistence = 'u');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;

  -- The declared description, once the object exists. '' removes the comment; an omitted one leaves whatever is there.
  RAISE NOTICE 'Fixup Sequence Descriptions';
  SELECT STRING_AGG('RAISE NOTICE ''  ' || CASE WHEN t."Description" = '' THEN 'Removing' ELSE 'Setting' END || ' the description of sequence ' ||
                    REPLACE(REPLACE(t."Schema" || '.' || t."Name", '''', ''''''), '%', '%%') || ''';' || CHR(10) ||
                    'COMMENT ON SEQUENCE ' || "SchemaSmith"."QuoteName"(t."Schema") || '.' || "SchemaSmith"."QuoteName"(t."Name") || ' IS ' ||
                    CASE WHEN t."Description" = '' THEN 'NULL' ELSE '''' || REPLACE(t."Description", '''', '''''') || '''' END || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") ' ||
                    'VALUES (pg_backend_pid(), ''sequence'', ''' || REPLACE(t."Schema" || '.' || t."Name", '''', '''''') || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_sequences t
    JOIN pg_class c ON c.relname = t."Name" AND c.relkind = 'S'
    JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = t."Schema"
   WHERE t."Description" IS NOT NULL
     AND COALESCE(OBJ_DESCRIPTION(c.oid, 'pg_class'), '') IS DISTINCT FROM t."Description";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $$;


--
-- Name: ServerVersionNum(); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."ServerVersionNum"() RETURNS integer
    LANGUAGE sql STABLE
    AS $$
  -- Override (test affordance) wins; otherwise server_version_num (e.g. 160004) -> major 16.
  SELECT COALESCE(NULLIF(current_setting('schemasmith.version_override', true), '')::int,
                  current_setting('server_version_num')::int / 10000);
$$;


--
-- Name: SplitTopLevelList(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."SplitTopLevelList"(p_list text) RETURNS text[]
    LANGUAGE plpgsql IMMUTABLE
    AS $$
DECLARE
    parts TEXT[] := ARRAY[]::TEXT[];
    len INT;
    i INT := 1;
    ch TEXT;
    cur TEXT := '';
    paren_level INT := 0;
    in_double BOOLEAN := FALSE;
    in_single BOOLEAN := FALSE;
BEGIN
    IF p_List IS NULL OR TRIM(p_List) = '' THEN
        RETURN parts;
    END IF;

    len := CHAR_LENGTH(p_List);
    WHILE i <= len LOOP
        ch := SUBSTR(p_List, i, 1);
        IF ch = '"' AND NOT in_single THEN
            IF in_double AND i < len AND SUBSTR(p_List, i + 1, 1) = '"' THEN
                cur := cur || '""';
                i := i + 2;
                CONTINUE;
            END IF;
            in_double := NOT in_double;
        ELSIF ch = '''' AND NOT in_double THEN
            IF in_single AND i < len AND SUBSTR(p_List, i + 1, 1) = '''' THEN
                cur := cur || '''''';
                i := i + 2;
                CONTINUE;
            END IF;
            in_single := NOT in_single;
        ELSIF ch = '(' AND NOT in_single AND NOT in_double THEN
            paren_level := paren_level + 1;
        ELSIF ch = ')' AND NOT in_single AND NOT in_double THEN
            IF paren_level > 0 THEN
                paren_level := paren_level - 1;
            END IF;
        ELSIF ch = ',' AND paren_level = 0 AND NOT in_double AND NOT in_single THEN
            parts := ARRAY_APPEND(parts, cur);
            cur := '';
            i := i + 1;
            CONTINUE;
        END IF;
        cur := cur || ch;
        i := i + 1;
    END LOOP;
    RETURN ARRAY_APPEND(parts, cur);
END $$;


--
-- Name: StatisticsExpressionColumns(text, text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StatisticsExpressionColumns"(p_schema text, p_stxname text) RETURNS text[]
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_result TEXT[];
BEGIN
  -- Expression-based extended statistics are PostgreSQL 14+. Below 14 none can exist, so the result is an empty
  -- array. The expressions are read from the statistics OBJECT (pg_get_statisticsobjdef_expressions, in
  -- declared order) rather than pg_stats_ext_exprs: that view is over statistics DATA, filtered by the caller's
  -- column privileges, carries a row per inheritance flavour once analyzed, and has no defined order. Read
  -- through EXECUTE so the 14+ function is referenced only at runtime on a server that has it. Keyed on the
  -- REAL server version (a physical existence question), not the override-aware ServerVersionNum().
  IF (current_setting('server_version_num')::int / 10000) >= 14 THEN
    EXECUTE 'SELECT pg_get_statisticsobjdef_expressions(se.oid)
               FROM pg_statistic_ext se
               JOIN pg_namespace n ON n.oid = se.stxnamespace
              WHERE n.nspname = $1 AND se.stxname = $2'
      INTO v_result USING p_schema, p_stxname;
  END IF;
  RETURN COALESCE(v_result, ARRAY[]::text[]);
END $_$;


--
-- Name: StatisticsKindClause(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StatisticsKindClause"(p_kind text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT COALESCE(' (' || NULLIF(ARRAY_TO_STRING(
           ARRAY(SELECT UPPER(TRIM(k))
                   FROM UNNEST(STRING_TO_ARRAY(COALESCE(p_Kind, ''), ',')) AS k
                  WHERE UPPER(TRIM(k)) NOT IN ('', 'EXPRESSIONS')), ','), '') || ')', '')
$$;


--
-- Name: StatisticsLiveColumns(oid); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StatisticsLiveColumns"(p_statoid oid) RETURNS text
    LANGUAGE plpgsql STABLE
    AS $_$
DECLARE
  v_exprs TEXT[] := ARRAY[]::TEXT[];
BEGIN
  -- pg_get_statisticsobjdef_expressions is PostgreSQL 14+, so it is referenced only through EXECUTE; below 14
  -- no statistic can have an expression.
  IF (current_setting('server_version_num')::int / 10000) >= 14 THEN
    EXECUTE 'SELECT COALESCE(pg_get_statisticsobjdef_expressions($1), ARRAY[]::text[])' INTO v_exprs USING p_StatOid;
  END IF;
  RETURN COALESCE(ARRAY_TO_STRING(
           ARRAY(SELECT a.attname::text
                   FROM pg_statistic_ext se
                   CROSS JOIN LATERAL UNNEST(se.stxkeys) AS k(attnum)
                   JOIN pg_attribute a ON a.attrelid = se.stxrelid AND a.attnum = k.attnum
                  WHERE se.oid = p_StatOid
                  ORDER BY a.attname::text COLLATE "C")
           || ARRAY(SELECT "SchemaSmith"."StripParenWrapping"(e) FROM UNNEST(v_exprs) WITH ORDINALITY AS u(e, ord) ORDER BY ord),
           ','), '');
END $_$;


--
-- Name: StatisticsTargetQuench(boolean); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."StatisticsTargetQuench"(IN p_whatif boolean)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT;
BEGIN
  IF "SchemaSmith"."ServerVersionNum"() < 13 THEN
    IF "SchemaSmith"."UnsupportedFeaturePolicy"() = 'fail'
       AND EXISTS (SELECT 1 FROM temp_statistics WHERE "StatisticsTarget" IS NOT NULL) THEN
      RAISE EXCEPTION 'A statistics target requires PostgreSQL 13 (detected major %); statistic(s): %',
        "SchemaSmith"."ServerVersionNum"(),
        (SELECT STRING_AGG("TableSchema" || '.' || "TableName" || '.' || "Name", ', ')
           FROM temp_statistics WHERE "StatisticsTarget" IS NOT NULL);
    ELSE
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType")
        SELECT pg_backend_pid(), 'statistics target (PG13)',
               "TableSchema" || '.' || "TableName" || '.' || "Name", 'downgraded'
          FROM temp_statistics
          WHERE "StatisticsTarget" IS NOT NULL;
    END IF;
    RETURN;
  END IF;

  RAISE NOTICE 'Converge Statistics Targets';
  -- stxstattarget is read through to_jsonb so this procedure also compiles below 13, where the column is absent;
  -- -1 (before 17) and NULL (17+) both mean the default.
  SELECT STRING_AGG('RAISE NOTICE ''  Set statistics target of ' || ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name" || ' to ' || ts."StatisticsTarget" || ''';' || CHR(10) ||
                    'ALTER STATISTICS ' || "SchemaSmith"."QuoteName"(COALESCE(ts."StatisticsSchema", ts."TableSchema")) || '.' || "SchemaSmith"."QuoteName"(ts."Name") || ' SET STATISTICS ' || ts."StatisticsTarget" || ';' || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''statistic'', ''' || ts."TableSchema" || '.' || ts."TableName" || '.' || ts."Name" || ''', ''modified'');', CHR(10))
    INTO sql_script
    FROM temp_statistics ts
    JOIN pg_namespace sn ON sn.nspname = COALESCE(ts."StatisticsSchema", ts."TableSchema")
    JOIN pg_statistic_ext se ON se.stxnamespace = sn.oid AND se.stxname = ts."Name"
   WHERE ts."StatisticsTarget" IS NOT NULL
     AND ts."StatisticsTarget" IS DISTINCT FROM NULLIF((to_jsonb(se) ->> 'stxstattarget')::int, -1);
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN CALL "SchemaSmith"."RecordWouldChanges"(sql_script); END IF;
END $$;


--
-- Name: StripLeadingSelect(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StripLeadingSelect"(p_text text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $$
  SELECT CASE
           WHEN p_text IS NULL THEN p_text
           WHEN ltrim(p_text) ~* '^select\s' THEN regexp_replace(ltrim(p_text), '^select\s+', '', 'i')
           ELSE p_text
         END;
$$;


--
-- Name: StripParenWrapping(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StripParenWrapping"(p_text text) RETURNS text
    LANGUAGE plpgsql IMMUTABLE
    AS $$
DECLARE
  s text := TRIM(p_text);
  len int;
  i int;
  cnt int;
  ch text;
  match_pos int;
BEGIN
  IF s IS NULL THEN RETURN NULL; END IF;
  LOOP len := LENGTH(s); EXIT WHEN len < 2;
    IF SUBSTRING(s, 1, 1) <> '(' OR substring(s, len, 1) <> ')' THEN EXIT; END IF;
    cnt := 1;
    match_pos := 0;
    FOR i IN 2..len LOOP
      ch := SUBSTRING(s, i, 1);
      IF ch = '(' THEN
        cnt := cnt + 1;
      ELSIF ch = ')' THEN
        cnt := cnt - 1;
      END IF;
      IF cnt = 0 THEN
        match_pos := i;
        EXIT;
      END IF;
    END LOOP;
    -- only strip if the first '(' matches the final ')' of the string
    IF match_pos = len THEN s := TRIM(SUBSTRING(s, 2, len - 2)); ELSE EXIT; END IF;
  END LOOP;
  
RETURN s;
END;
$$;


--
-- Name: StripTypeCast(text); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."StripTypeCast"(p_text text) RETURNS text
    LANGUAGE sql IMMUTABLE
    AS $_$
  SELECT CASE
           WHEN p_text IS NULL THEN NULL
           ELSE regexp_replace(p_text, '(::(?:(?:"[^"]+"|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:"[^"]+"|[A-Za-z_][A-Za-z0-9_ ]*)(?:\([0-9, ]+\))?(?:\[\])*)+$', '')
         END;
$_$;


--
-- Name: TableQuench(character varying, text, boolean, boolean, boolean, boolean, text, integer, boolean, text); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."TableQuench"(IN p_productname character varying, IN p_tabledefinitions text, IN p_whatif boolean DEFAULT false, IN p_dropunknownindexes boolean DEFAULT false, IN p_droptablesremovedfromproduct boolean DEFAULT true, IN p_updatefillfactor boolean DEFAULT true, IN p_rebuildpolicymode text DEFAULT 'NEVER'::text, IN p_rebuildpolicythreshold integer DEFAULT NULL::integer, IN p_rebuildpolicyonordermismatch boolean DEFAULT false, IN p_onlineapply text DEFAULT 'OFF'::text)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $_$
DECLARE
  table_json TEXT = CASE WHEN LEFT(p_TableDefinitions, 1) = '[' THEN p_TableDefinitions ELSE '[' || p_TableDefinitions || ']' END;
  sql_script TEXT = '';
BEGIN
-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

    DROP TABLE IF EXISTS temp_tables;

    -- "_RowId" gives each parsed row a unique identifier so the per-row ShouldApply DELETE
    -- below targets exactly the source row whose expression evaluated false. Without it,
    -- the DELETE matched on ("Schema", "Name") and would silently wipe both rows when two
    -- entries shared a name with mutually exclusive ShouldApply expressions.
    CREATE TEMPORARY TABLE temp_tables AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "Schema",
           elem ->> 'Name' AS "Name",
           COALESCE(elem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(elem ->> 'VariantName', '') AS "VariantName",
           -- An editor that quotes identifiers stores OldName WITH the quotes -- "users", not users.
           -- PostgreSQL takes an authored name verbatim, so the rename match downstream found nothing,
           -- NO rename happened, the new name was created empty and the old object survived
           -- unreferenced -- and a later deploy with a Drop...RemovedFromProduct flag then dropped it
           -- WITH ITS DATA. Strip one wrapping pair here, once, so the match and the emitted DDL agree.
           -- SQL Server and MySQL already unwrap at their rename sites (fn_StripBracketWrapping /
           -- SchemaSmith_StripBacktickWrapping); PostgreSQL was the engine that did not.
           -- Collapse "" to " ONLY when a wrapper was stripped. Inside a quoted PostgreSQL
           -- identifier "" denotes one ", so the escaped form "a""b" names the column the catalog
           -- stores as a"b -- and stripping the wrapper alone left a""b, which matches nothing and
           -- silently skips the rename exactly as the unwrapped case did. Outside a wrapper the
           -- doubling is literal, so it is deliberately NOT collapsed there.
           CASE WHEN (elem ->> 'OldName') LIKE '"%"' AND LENGTH(elem ->> 'OldName') > 1
                THEN REPLACE(SUBSTRING((elem ->> 'OldName'), 2, LENGTH(elem ->> 'OldName') - 2), '""', '"')
                ELSE COALESCE(elem ->> 'OldName', '') END AS "OldName",
           COALESCE((elem ->> 'RowLevelSecurity')::BOOLEAN, false) AS "RowLevelSecurity",
           COALESCE((elem ->> 'ForceRowLevelSecurity')::BOOLEAN, false) AS "ForceRowLevelSecurity",
           COALESCE(elem ->> 'AccessMethod', '') AS "AccessMethod",
           -- Empty means "placement not managed here", NOT "the database default" -- the FileGroup
           -- contract. Treating unset as the default fails every object a DBA placed elsewhere on its
           -- SECOND deploy, in packages that never mentioned placement.
           COALESCE(elem ->> 'Tablespace', '') AS "Tablespace",
           COALESCE(elem ->> 'PersistenceType', '') AS "PersistenceType",
           -- NULL when omitted (leave the database's comment alone), '' when the package asks for it removed.
           elem ->> 'Description' AS "Description",
           -- Empty string means "not declared, leave the server alone", the AccessMethod convention. #407
           COALESCE(UPPER(elem ->> 'ReplicaIdentity'), '') AS "ReplicaIdentity",
           COALESCE(elem ->> 'ReplicaIdentityIndex', '') AS "ReplicaIdentityIndex",
           CASE WHEN p_UpdateFillFactor THEN true ELSE COALESCE((elem ->> 'UpdateFillFactor')::BOOLEAN, false) END AS "UpdateFillFactor",
           COALESCE(NULLIF((elem ->> 'FillFactor')::INT2, 0), 100) AS "FillFactor",
           COALESCE((elem ->> 'PreventDrop')::BOOLEAN, FALSE) AS "PreventDrop",
           (elem ->> 'DropColumnsRemovedFromProduct')::BOOLEAN AS "DropColumnsRemovedFromProduct",
           (elem ->> 'DropForeignKeysRemovedFromProduct')::BOOLEAN AS "DropForeignKeysRemovedFromProduct",
           (elem ->> 'DropCheckConstraintsRemovedFromProduct')::BOOLEAN AS "DropCheckConstraintsRemovedFromProduct",
           (elem ->> 'DropExcludeConstraintsRemovedFromProduct')::BOOLEAN AS "DropExcludeConstraintsRemovedFromProduct",
           (elem ->> 'DropStatisticsRemovedFromProduct')::BOOLEAN AS "DropStatisticsRemovedFromProduct",
           (elem ->> 'DropIndexesRemovedFromProduct')::BOOLEAN AS "DropIndexesRemovedFromProduct",
           -- RebuildPolicy resolves MOST-SPECIFIC-WINS on the WHOLE object (ProductQuench.ResolveCascadedPolicy),
           -- so the apply side needs to know whether this table declared one AT ALL -- not just what its
           -- fields say. "RebuildPolicySpecified" is that sentinel. It tests the value's TYPE rather than
           -- mere key presence: an undeclared policy serializes as '"RebuildPolicy": null', and a key-
           -- containment test (jsonb ?) would read that null as a declaration and stop the product- or
           -- environment-level policy from applying. JSON_TYPEOF returns 'null' there and NULL when the key
           -- is absent entirely, so both fall out as FALSE.
           elem #>> '{RebuildPolicy,Mode}' AS "RebuildPolicyMode",
           (elem #>> '{RebuildPolicy,Threshold}')::INT AS "RebuildPolicyThreshold",
           (elem #>> '{RebuildPolicy,OnOrderMismatch}')::BOOLEAN AS "RebuildPolicyOnOrderMismatch",
           COALESCE(JSON_TYPEOF(elem -> 'RebuildPolicy') = 'object', FALSE) AS "RebuildPolicySpecified",
           -- The table's OnlineApply (OFF, PREFER, REQUIRE) over the deploy's; NULL inherits (OnlineApplyMode).
           UPPER(NULLIF(TRIM(elem ->> 'OnlineApply'), '')) AS "OnlineApply"
    FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem;

    -- ShouldApply scoped by "_RowId" so each generated DELETE targets exactly the source row.
    SELECT STRING_AGG('DELETE FROM temp_tables WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_tables
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_columns;
    CREATE TEMPORARY TABLE temp_columns AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE(celem ->> 'DataType', '') AS "DataType",
           COALESCE((celem ->> 'Nullable')::BOOLEAN, false) AS "Nullable",
           (celem ->> 'Nullable') IS NOT NULL AS "NullableDeclared",
           COALESCE(celem ->> 'Default', '') AS "Default",
           COALESCE(celem ->> 'Collation', '') AS "Collation",
           celem ->> 'Description' AS "Description",
           -- An expression is only ever a generated column on PostgreSQL, so an omitted Generated beside one means
           -- ALWAYS. Reading it as NEVER built a plain column that every later comparison then read as generated.
           CASE WHEN NULLIF(celem ->> 'Generated', '') IS NOT NULL THEN celem ->> 'Generated'
                WHEN NULLIF(celem ->> 'GenerationExpression', '') IS NOT NULL THEN 'ALWAYS'
                ELSE 'NEVER' END AS "Generated",
           COALESCE(celem ->> 'GenerationExpression', '') AS "GenerationExpression",
           COALESCE((celem ->> 'Virtual')::BOOLEAN, false) AS "Virtual",
           COALESCE(celem ->> 'Storage', '') AS "Storage",
           COALESCE(celem ->> 'Compression', '') AS "Compression",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- An editor that quotes identifiers stores OldName WITH the quotes -- "users", not users.
           -- PostgreSQL takes an authored name verbatim, so the rename match downstream found nothing,
           -- NO rename happened, the new name was created empty and the old object survived
           -- unreferenced -- and a later deploy with a Drop...RemovedFromProduct flag then dropped it
           -- WITH ITS DATA. Strip one wrapping pair here, once, so the match and the emitted DDL agree.
           -- SQL Server and MySQL already unwrap at their rename sites (fn_StripBracketWrapping /
           -- SchemaSmith_StripBacktickWrapping); PostgreSQL was the engine that did not.
           -- Collapse "" to " ONLY when a wrapper was stripped. Inside a quoted PostgreSQL
           -- identifier "" denotes one ", so the escaped form "a""b" names the column the catalog
           -- stores as a"b -- and stripping the wrapper alone left a""b, which matches nothing and
           -- silently skips the rename exactly as the unwrapped case did. Outside a wrapper the
           -- doubling is literal, so it is deliberately NOT collapsed there.
           CASE WHEN (celem ->> 'OldName') LIKE '"%"' AND LENGTH(celem ->> 'OldName') > 1
                THEN REPLACE(SUBSTRING((celem ->> 'OldName'), 2, LENGTH(celem ->> 'OldName') - 2), '""', '"')
                ELSE COALESCE(celem ->> 'OldName', '') END AS "OldName",
           COALESCE(celem ->> 'CheckExpression', '') AS "CheckExpression"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Columns')::JSON) AS celem(value);

    -- A generated column's nullability is the engine's unless the package states one, as on SQL Server. Taking the
    -- live value (nullable for a new column) makes every comparison downstream agree without touching any of them;
    -- reading an omission as NOT NULL narrowed the column a deploy late, and failed outright on rows whose
    -- expression is NULL.
    UPDATE temp_columns tc
       SET "Nullable" = COALESCE((SELECT NOT a.attnotnull
                                    FROM pg_attribute a
                                   WHERE a.attrelid = to_regclass("SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName"))
                                     AND a.attname = tc."Name" AND a.attnum > 0 AND NOT a.attisdropped), TRUE)
     WHERE NOT tc."NullableDeclared"
       AND tc."Generated" = 'ALWAYS' AND COALESCE(tc."GenerationExpression", '') <> '';

    -- A column typed by an enum, domain or composite type is compared against the catalog's own spelling of it --
    -- schema-qualified, identifiers quoted where they need it, and a domain always quoted -- so any other spelling
    -- re-altered the column on every deploy, and a bare name did not resolve at all outside the search path (a
    -- schema-template tenant table typed by its own tenant's enum failed with 42704). Resolve each user-defined type
    -- name once, here, and spell it as the catalog does, so the DDL finds it and every comparison agrees:
    --   * a qualified name as written, quoted or not;
    --   * a bare name first to the type the live column already has, if that is a candidate -- re-resolving an
    --     existing column to a different same-named type would change its type -- then the table's own schema,
    --     then public.
    -- Only real enums, domains and standalone composites qualify: every table and view also has a row type
    -- (typtype 'c'), and the SQL-standard type spellings (serial, character, ...) are not catalog names, so a
    -- table named like one must never capture a column declared with it. Arrays and typmods are left alone.
    UPDATE temp_columns tc
       SET "DataType" = r."Rendered"
      FROM (SELECT c."_RowId",
                   (SELECT CASE WHEN ty.typtype = 'd' THEN "SchemaSmith"."QuoteName"(ns.nspname) || '.' || "SchemaSmith"."QuoteName"(ty.typname)
                                ELSE QUOTE_IDENT(ns.nspname) || '.' || QUOTE_IDENT(ty.typname) END
                      FROM pg_type ty
                      JOIN pg_namespace ns ON ns.oid = ty.typnamespace
                      LEFT JOIN pg_class rc ON rc.oid = ty.typrelid
                     WHERE (ty.typtype IN ('e', 'd') OR (ty.typtype = 'c' AND rc.relkind = 'c'))
                       AND ty.typname = COALESCE(m[3], LOWER(m[4]))
                       AND ns.nspname = ANY (CASE WHEN m[1] IS NOT NULL OR m[2] IS NOT NULL
                                                  THEN ARRAY[COALESCE(m[1], LOWER(m[2]))]
                                                  ELSE ARRAY[live.nspname, c."TableSchema", 'public'] END)
                       AND NOT EXISTS (SELECT 1 FROM pg_type bt JOIN pg_namespace bn ON bn.oid = bt.typnamespace
                                        WHERE bn.nspname = 'pg_catalog' AND bt.typname = ty.typname)
                       AND LOWER(ty.typname) NOT IN ('int', 'integer', 'bigint', 'smallint', 'boolean', 'bool',
                                                     'real', 'float', 'double', 'decimal', 'dec', 'numeric',
                                                     'serial', 'bigserial', 'smallserial', 'serial2', 'serial4',
                                                     'serial8', 'character', 'char', 'varchar', 'nchar',
                                                     'national', 'time', 'timestamp', 'interval')
                     ORDER BY ns.nspname = live.nspname DESC NULLS LAST, ns.nspname = c."TableSchema" DESC
                     LIMIT 1) AS "Rendered"
              FROM temp_columns c
              CROSS JOIN LATERAL REGEXP_MATCH(TRIM(c."DataType"),
                   '^(?:(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_]*))\.)?(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_]*))$') AS m
              LEFT JOIN LATERAL (SELECT lns.nspname
                                   FROM pg_attribute la
                                   JOIN pg_type lt ON lt.oid = la.atttypid
                                   JOIN pg_namespace lns ON lns.oid = lt.typnamespace
                                  WHERE la.attrelid = TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"))
                                    AND la.attname = c."Name" AND NOT la.attisdropped
                                    AND lt.typname = COALESCE(m[3], LOWER(m[4]))) AS live ON TRUE
             WHERE COALESCE(c."Generated", 'NEVER') NOT LIKE 'GENERATED%IDENTITY%') r
     WHERE tc."_RowId" = r."_RowId"
       AND r."Rendered" IS NOT NULL;

    -- PostgreSQL names an array type _element in the catalog, and that is what extraction used to emit, so
    -- packages in the wild carry both spellings: "_text" and "text[]". They mean the same column. Fold the
    -- catalog spelling to the SQL one FIRST, so the synonym mapping below sees a normal element name and
    -- whichever spelling a package happens to use stops re-modifying the column on every deploy.
    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '^_(.+)$', '\1[]')
     WHERE "DataType" ~ '^_';

    -- Synonym mapping
    UPDATE temp_columns
       SET "DataType" = CASE WHEN TRIM(UPPER("DataType")) = 'BIGINT' THEN 'INT8'
                             WHEN TRIM(UPPER("DataType")) = 'BIGINT[]' THEN 'INT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'BOOLEAN[]' THEN 'BOOL[]'
                             WHEN TRIM(UPPER("DataType")) = 'DOUBLE PRECISION[]' THEN 'FLOAT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'FLOAT[]' THEN 'FLOAT8[]'
                             WHEN TRIM(UPPER("DataType")) = 'INTEGER[]' THEN 'INT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'INT[]' THEN 'INT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'REAL[]' THEN 'FLOAT4[]'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLINT[]' THEN 'INT2[]'
                             WHEN TRIM(UPPER("DataType")) = 'BIGSERIAL' THEN 'SERIAL8'
                             WHEN TRIM(UPPER("DataType")) = 'BOOLEAN' THEN 'BOOL'
                             WHEN TRIM(UPPER("DataType")) = 'DOUBLE PRECISION' THEN 'FLOAT8'
                             WHEN TRIM(UPPER("DataType")) = 'FLOAT' THEN 'FLOAT8'
                             WHEN TRIM(UPPER("DataType")) = 'INTEGER' THEN 'INT4'
                             WHEN TRIM(UPPER("DataType")) = 'INT' THEN 'INT4'
                             WHEN TRIM(UPPER("DataType")) = 'REAL' THEN 'FLOAT4'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLINT' THEN 'INT2'
                             WHEN TRIM(UPPER("DataType")) = 'SMALLSERIAL' THEN 'SERIAL2'
                             WHEN TRIM(UPPER("DataType")) = 'SERIAL' THEN 'SERIAL4'
                             WHEN "DataType" ILIKE 'bit varying%' THEN REGEXP_REPLACE("DataType", 'bit varying', 'VARBIT', 'i')
                             WHEN "DataType" ILIKE 'character varying%' THEN REGEXP_REPLACE("DataType", 'character varying', 'VARCHAR', 'i')
                             WHEN "DataType" ILIKE 'character%' THEN REGEXP_REPLACE("DataType", 'character', 'CHAR', 'i')
                             WHEN "DataType" ILIKE 'decimal%' THEN REGEXP_REPLACE("DataType", 'decimal', 'NUMERIC', 'i')
                             WHEN "DataType" ILIKE 'bpchar%' THEN REGEXP_REPLACE("DataType", 'bpchar', 'CHAR', 'i')
                             -- The four SQL-standard datetime spellings. The catalog reports udt_name --
                             -- timestamptz, timetz, timestamp, time -- and these were the gap this list's
                             -- own note predicted: it "was written against reported cases, not derived from
                             -- the engine's synonym table". Auditing it against the engine found all four
                             -- churning, and they are not exotic spellings: they are what the SQL standard
                             -- says, what pg_dump writes, and what most ORMs generate.
                             --
                             -- Matched by regex rather than by literal, because the precision sits in the
                             -- MIDDLE -- timestamp(3) with time zone -- so no whole-string equality or
                             -- prefix rule reaches them. The precision is carried across verbatim and an
                             -- array suffix is preserved, since _timestamptz has already been folded to
                             -- timestamptz[] by the pass above.
                             WHEN "DataType" ~* '^\s*timestamp\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMESTAMPTZ' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*timestamp\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMESTAMP' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*time\s*(\([0-9]+\))?\s*with\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIMETZ' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             WHEN "DataType" ~* '^\s*time\s*(\([0-9]+\))?\s*without\s+time\s+zone\s*(\[\])?\s*$'
                                  THEN 'TIME' || COALESCE(SUBSTRING("DataType" FROM '\([0-9]+\)'), '')
                                       || CASE WHEN "DataType" LIKE '%[]%' THEN '[]' ELSE '' END
                             ELSE "DataType" END;

    -- A serial column is the engine's own declaration of an integer with an owned sequence. For comparison and ALTER
    -- it is that integer, NOT NULL, with the sequence's nextval as its default; for CREATE TABLE, ADD COLUMN and the
    -- rebuild's shadow table the keyword is kept, so the engine creates and owns the sequence. SERIAL4 is not a type
    -- name the engine accepts in DDL at all, which is why a declared serial failed outright before this fold.
    -- The default names the sequence the column already owns when it has one (rendered as the catalog renders it,
    -- search_path-aware), else the one the ALTER pass creates by the engine's own naming convention.
    ALTER TABLE temp_columns ADD COLUMN "IsSerial" BOOLEAN NOT NULL DEFAULT FALSE, ADD COLUMN "SerialKeyword" TEXT;
    UPDATE temp_columns c
       SET "IsSerial" = TRUE,
           "SerialKeyword" = CASE TRIM(UPPER(c."DataType")) WHEN 'SERIAL2' THEN 'SMALLSERIAL' WHEN 'SERIAL8' THEN 'BIGSERIAL' ELSE 'SERIAL' END,
           "DataType" = CASE TRIM(UPPER(c."DataType")) WHEN 'SERIAL2' THEN 'INT2' WHEN 'SERIAL8' THEN 'INT8' ELSE 'INT4' END,
           "Nullable" = FALSE,
           "Default" = 'nextval(''' ||
                       CASE WHEN TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName")) IS NOT NULL
                             AND EXISTS (SELECT 1 FROM pg_attribute a
                                          WHERE a.attrelid = TO_REGCLASS(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"))
                                            AND a.attname = c."Name" AND NOT a.attisdropped)
                             AND pg_get_serial_sequence(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"), c."Name") IS NOT NULL
                            THEN pg_get_serial_sequence(QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName"), c."Name")::regclass::text
                            ELSE QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName" || '_' || c."Name" || '_seq') END ||
                       '''::regclass)'
     WHERE TRIM(UPPER(c."DataType")) IN ('SERIAL2', 'SERIAL4', 'SERIAL8');
    -- Family defaults, applied AFTER the synonym fold so both spellings of a type reach one rule.
    -- ColumnTypeArguments renders the catalog side bare when the value equals the family default, so an
    -- explicitly-declared default has to be dropped here or it compares unequal to its own deployment --
    -- and the column is re-altered on every deploy for declaring what it already is.
    --   6 is the datetime family's default precision; 1 is BIT's default length ('bit' IS 'bit(1)').
    -- BIT VARYING is deliberately excluded: bare 'bit varying' is UNLIMITED, so 'bit varying(1)' is a
    -- different type, not a verbose spelling of the same one.
    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '\(6\)', '')
     WHERE "DataType" ~* '^(TIMESTAMPTZ|TIMESTAMP|TIMETZ|TIME)\(6\)';

    UPDATE temp_columns
       SET "DataType" = REGEXP_REPLACE("DataType", '\(1\)', '')
     WHERE "DataType" ~* '^BIT\(1\)';

    SELECT STRING_AGG('DELETE FROM temp_columns WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_columns
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_indexes;
    CREATE TEMPORARY TABLE temp_indexes AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE((celem ->> 'PrimaryKey')::BOOLEAN, false) AS "PrimaryKey",
           COALESCE((celem ->> 'Unique')::BOOLEAN, false) AS "Unique",
           COALESCE((celem ->> 'UniqueConstraint')::BOOLEAN, false) AS "UniqueConstraint",
           COALESCE((celem ->> 'Clustered')::BOOLEAN, false) AS "Clustered",
           REGEXP_REPLACE(COALESCE(celem ->> 'IndexColumns', ''), '\s*,\s*', ',', 'g') AS "IndexColumns",
           COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
           -- A temporal key's backing index is GiST, implied by the flag rather than declared.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 18 AND COALESCE((celem ->> 'WithoutOverlaps')::BOOLEAN, false) THEN 'gist'
                ELSE COALESCE(celem ->> 'AccessMethod', 'btree') END AS "AccessMethod",
           COALESCE(celem ->> 'Tablespace', '') AS "Tablespace",
           COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
           celem ->> 'Description' AS "Description",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           -- Below PG15 NULLS NOT DISTINCT does not exist: the effective column drives compare + emit
           -- (coerced false so an old target neither churns nor emits an unsupported clause); the raw
           -- declared value drives the unsupported-feature policy (fail | warn-with-downgrade).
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
           -- Index storage parameters (the WITH clause), canonicalised as key=value pairs sorted by key so
           -- reloptions' own ordering does not matter, with fillfactor excluded (FillFactor owns it). This is
           -- what carries a vector index's m / ef_construction / lists. Same shape as IndexOnlyQuench's own
           -- temp_indexes -- both must declare it because they build the table independently.
           COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                       FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)
                      WHERE sp.k <> 'fillfactor'), '') AS "StorageParameters"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Indexes')::JSON) AS celem(value);

    UPDATE temp_indexes -- Table-level setting overrides index-level setting when true
      SET "UpdateFillFactor" = true
      WHERE NOT "UpdateFillFactor"
        AND EXISTS (SELECT *
                      FROM temp_tables t
                      WHERE t."Schema" = "TableSchema"
                        AND t."Name" = "TableName"
                        AND t."UpdateFillFactor" = true);

    SELECT STRING_AGG('DELETE FROM temp_indexes WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_indexes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_checks;
    CREATE TEMPORARY TABLE temp_checks AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           COALESCE(celem ->> 'Expression', '') AS "Expression",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           COALESCE((celem ->> 'Enforced')::BOOLEAN, true) AS "Enforced",
           COALESCE((celem ->> 'Validated')::BOOLEAN, true) AS "Validated",
           -- NULL when omitted: an existing constraint's state is converged only when the package declares it.
           (celem ->> 'Enforced')::BOOLEAN AS "EnforcedDeclared",
           (celem ->> 'Validated')::BOOLEAN AS "ValidatedDeclared",
           COALESCE((celem ->> 'NoInherit')::BOOLEAN, false) AS "NoInherit",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'CheckConstraints')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_checks WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_checks
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_fks;
    CREATE TEMPORARY TABLE temp_fks AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           celem ->> 'Columns' AS "Columns",
           celem ->> 'RelatedTableSchema' AS "RelatedTableSchema",
           celem ->> 'RelatedTable' AS "RelatedTable",
           celem ->> 'RelatedColumns' AS "RelatedColumns",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- 'NO ACTION' is a legal literal per the domain pattern, but extraction (confdeltype/confupdtype
           -- code 'a') always renders the default action as '' -- normalize the alias here, on the declared
           -- side only, so a package can spell it either way without churning against every '' package already
           -- on disk.
           COALESCE(NULLIF(celem ->> 'DeleteAction', 'NO ACTION'), '') AS "DeleteAction",
           COALESCE(NULLIF(celem ->> 'UpdateAction', 'NO ACTION'), '') AS "UpdateAction",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           celem ->> 'MatchType' AS "MatchType",
           COALESCE((celem ->> 'Enforced')::BOOLEAN, true) AS "Enforced",
           COALESCE((celem ->> 'Validated')::BOOLEAN, true) AS "Validated",
           -- NULL when omitted: an existing constraint's state is converged only when the package declares it.
           (celem ->> 'Enforced')::BOOLEAN AS "EnforcedDeclared",
           (celem ->> 'Validated')::BOOLEAN AS "ValidatedDeclared",
           -- ON DELETE SET NULL (columns) is PostgreSQL 15: the effective list drives compare + emit (empty below 15,
           -- where a plain SET NULL sets every column, so an old target neither churns nor emits the clause); the
           -- declared one drives the unsupported-feature policy. Written as the catalog reads it back: no spaces.
           CASE WHEN "SchemaSmith"."ServerVersionNum"() >= 15 THEN REGEXP_REPLACE(COALESCE(celem ->> 'SetNullColumns', ''), '\s*,\s*', ',', 'g') ELSE '' END AS "SetNullColumns",
           REGEXP_REPLACE(COALESCE(celem ->> 'SetNullColumns', ''), '\s*,\s*', ',', 'g') AS "SetNullColumnsDeclared"
    FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'ForeignKeys')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_fks WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_fks
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_statistics;
    CREATE TEMPORARY TABLE temp_statistics AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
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
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Statistics')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_statistics WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_statistics
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_excludes;
    CREATE TEMPORARY TABLE temp_excludes AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           celem ->> 'Name' AS "Name",
           (celem ->> 'ExcludeColumns')::JSON AS "ExcludeColumns",
           COALESCE(celem ->> 'AccessMethod', '') AS "AccessMethod",
           COALESCE(celem ->> 'FilterExpression', '') AS "FilterExpression",
           COALESCE((celem ->> 'Deferrable')::BOOLEAN, false) AS "Deferrable",
           COALESCE((celem ->> 'InitiallyDeferred')::BOOLEAN, false) AS "InitiallyDeferred",
           COALESCE(celem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(celem ->> 'VariantName', '') AS "VariantName",
           -- The backing index's extras, as an index declares them; every storage parameter counts here, fillfactor
           -- included, there being no FillFactor property on an exclusion constraint.
           COALESCE(celem ->> 'IncludeColumns', '') AS "IncludeColumns",
           COALESCE((SELECT STRING_AGG(sp.k || '=' || sp.v, ',' ORDER BY sp.k)
                       FROM JSON_EACH_TEXT(COALESCE(celem -> 'StorageParameters', '{}'::JSON)) AS sp(k, v)), '') AS "StorageParameters",
           COALESCE(celem ->> 'Tablespace', '') AS "Tablespace"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'ExcludeConstraints')::JSON) AS celem(value);

    SELECT STRING_AGG('DELETE FROM temp_excludes WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_excludes
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);

    DROP TABLE IF EXISTS temp_policies;
    CREATE TEMPORARY TABLE temp_policies AS
    WITH my_tables(arr) AS (VALUES(table_json::JSON))
    SELECT ROW_NUMBER() OVER () AS "_RowId",
           elem ->> 'Schema' AS "TableSchema",
           elem ->> 'Name' AS "TableName",
           pelem ->> 'Name' AS "Name",
           UPPER(COALESCE(pelem ->> 'Permissive', 'PERMISSIVE')) AS "Permissive",
           UPPER(COALESCE(pelem ->> 'Command', 'ALL')) AS "Command",
           COALESCE(NULLIF(pelem ->> 'Roles', ''), 'PUBLIC') AS "Roles",
           COALESCE(pelem ->> 'UsingExpression', '') AS "UsingExpression",
           COALESCE(pelem ->> 'WithCheckExpression', '') AS "WithCheckExpression",
           COALESCE(pelem ->> 'ShouldApplyExpression', '') AS "ShouldApplyExpression",
           COALESCE(pelem ->> 'VariantName', '') AS "VariantName"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
      CROSS JOIN LATERAL JSON_ARRAY_ELEMENTS((elem ->> 'Policies')::JSON) AS pelem(value);

    SELECT STRING_AGG('DELETE FROM temp_policies WHERE "_RowId" = ' || "_RowId"::TEXT || ' AND NOT (' || "SchemaSmith"."StripLeadingSelect"("ShouldApplyExpression") || ');', CHR(10))
      INTO sql_script
      FROM temp_policies
      WHERE NULLIF("ShouldApplyExpression", '') IS NOT NULL;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, false);



  -- Before anything is created or renamed, so a refusal (another product's table, a missing tablespace) changes nothing.
  CALL "SchemaSmith"."ValidateTableOwnership"(p_ProductName, p_WhatIf);
  -- #508: before any table or column is created, so only what already exists is checked on a scratch copy.
  CALL "SchemaSmith"."ExpressionMapAdopt"(p_WhatIf);
  CALL "SchemaSmith"."MissingTableAndColumnQuench"(p_WhatIf);
  CALL "SchemaSmith"."ModifiedTableQuench"(p_WhatIf := p_WhatIf, p_DropUnknownIndexes := p_DropUnknownIndexes, p_DropTablesRemovedFromProduct := p_DropTablesRemovedFromProduct,
                                           p_RebuildPolicyMode := p_RebuildPolicyMode, p_RebuildPolicyThreshold := p_RebuildPolicyThreshold, p_RebuildPolicyOnOrderMismatch := p_RebuildPolicyOnOrderMismatch,
                                           p_OnlineApply := p_OnlineApply);
  CALL "SchemaSmith"."MissingIndexesAndConstraintsQuench"(p_WhatIf, p_OnlineApply);
  -- After the passes above: a description is a property of an object that must already exist.
  CALL "SchemaSmith"."DescriptionQuench"(p_WhatIf);
  CALL "SchemaSmith"."ReplicaIdentityQuench"(p_WhatIf);
  CALL "SchemaSmith"."ForeignKeyQuench"(p_WhatIf, p_OnlineApply);
  -- After the keys exist: enforcement and validation are state on a constraint that must already be there.
  CALL "SchemaSmith"."ConstraintStateQuench"(p_WhatIf, p_OnlineApply);
  CALL "SchemaSmith"."FixupTableOwnership"(p_ProductName, p_WhatIf);
  CALL "SchemaSmith"."FixupIndexOwnership"(p_ProductName, p_WhatIf);
  -- #242: last, so anything the passes above created is recorded on this run rather than churning once more.
  CALL "SchemaSmith"."ExpressionMapRecord"(p_WhatIf);
END $_$;


--
-- Name: UnsupportedFeaturePolicy(); Type: FUNCTION; Schema: SchemaSmith; Owner: -
--

CREATE FUNCTION "SchemaSmith"."UnsupportedFeaturePolicy"() RETURNS text
    LANGUAGE sql STABLE
    AS $$
  -- Policy for a model feature the DETECTED target version cannot support: 'warn' (default) emits the
  -- degraded form plus a downgrade manifest row; 'fail' aborts. Set per-connection by ProductQuench from
  -- Target:UnsupportedFeaturePolicy (session GUC, mirroring schemasmith.version_override). Any value
  -- other than an explicit 'fail' resolves to the safe 'warn' default.
  SELECT CASE WHEN LOWER(COALESCE(NULLIF(current_setting('schemasmith.unsupported_policy', true), ''), 'warn')) = 'fail'
              THEN 'fail' ELSE 'warn' END;
$$;


--
-- Name: ValidateMaterializedViewOwnership(character varying, boolean, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ValidateMaterializedViewOwnership"(IN p_productname character varying, IN p_whatif boolean DEFAULT false, IN p_templatename character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT = '';
BEGIN
    RAISE NOTICE 'Validate Materialized View Ownership';
    SELECT STRING_AGG('RAISE NOTICE ''  Materialized View ' || tp."Schema" || '.' || tp."TableName" || ' owned by different product. [' || tp."ProductName" || '] <> [' || p_ProductName || ']'';', CHR(10))
      INTO sql_script
      FROM temp_materialized_views t
      JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema"
                                              AND tp."TableName" = t."Name"
                                              AND tp."IndexName" IS NULL
      WHERE tp."ProductName" <> p_ProductName;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    IF EXISTS (SELECT 1
                 FROM temp_materialized_views t
                 JOIN "SchemaSmith"."ProductOwnership" tp ON t."Schema" = tp."Schema" AND t."Name" = tp."TableName" AND tp."IndexName" IS NULL
                 WHERE tp."ProductName" <> p_ProductName) THEN
        RAISE EXCEPTION 'One or more materialized views in this quench are already owned by another product';
    END IF;

END $$;


--
-- Name: ValidateTableOwnership(character varying, boolean, character varying, character varying); Type: PROCEDURE; Schema: SchemaSmith; Owner: -
--

CREATE PROCEDURE "SchemaSmith"."ValidateTableOwnership"(IN p_productname character varying, IN p_whatif boolean DEFAULT false, IN p_templatename character varying DEFAULT ''::character varying, IN p_schemaname character varying DEFAULT ''::character varying)
    LANGUAGE plpgsql
    SET jit TO 'off'
    AS $$
DECLARE
  sql_script TEXT = '';
  missing_tablespaces TEXT;
BEGIN
    -- #571: a declared tablespace that does not exist failed mid-deploy with the engine's 42704. Refused here, before any
    -- DDL and on every path that deploys tables, naming what declares it, as SQL Server refuses a missing filegroup.
    missing_tablespaces := (SELECT STRING_AGG(d.what || ' declares tablespace ' || d.ts, '; ' ORDER BY d.what)
                              FROM (SELECT 'table ' || t."Schema" || '.' || t."Name" AS what, t."Tablespace" AS ts FROM temp_tables t
                                  UNION ALL SELECT 'index ' || i."TableSchema" || '.' || i."TableName" || '.' || i."Name", i."Tablespace"
                                    FROM temp_indexes i JOIN temp_tables t ON t."Schema" = i."TableSchema" AND t."Name" = i."TableName"
                                  UNION ALL SELECT 'exclude constraint ' || x."TableSchema" || '.' || x."TableName" || '.' || x."Name", x."Tablespace"
                                    FROM temp_excludes x JOIN temp_tables t ON t."Schema" = x."TableSchema" AND t."Name" = x."TableName") d
                             WHERE d.ts <> '' AND NOT EXISTS (SELECT 1 FROM pg_tablespace s WHERE s.spcname IN (d.ts, LOWER(d.ts))));
    IF missing_tablespaces IS NOT NULL THEN
      RAISE EXCEPTION 'Tablespace not found: %. Create it, or remove Tablespace from the declaration.', missing_tablespaces;
    END IF;

    RAISE NOTICE 'Validate Table Ownership';
    SELECT STRING_AGG('RAISE NOTICE ''  Table ' || tp."Schema" || '.' || tp."TableName" || ' owned by different product. [' || tp."ProductName" || '] <> [' || p_ProductName || ']'';', CHR(10))
      INTO sql_script
      FROM temp_tables t
      JOIN "SchemaSmith"."ProductOwnership" tp ON tp."Schema" = t."Schema"
                                              AND (tp."TableName" = t."Name"
                                                   -- A table declared under a new name is still the old one until the rename, which runs
                                                   -- only when the old name exists and the new one does not.
                                                   OR (COALESCE(t."OldName", '') <> '' AND tp."TableName" = t."OldName"
                                                       AND NOT EXISTS (SELECT 1 FROM information_schema.tables it WHERE it.table_schema = t."Schema" AND it.table_name = t."Name")))
                                              AND tp."IndexName" IS NULL -- table level ownership
      WHERE tp."ProductName" <> p_ProductName;
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

    IF EXISTS (SELECT 1
                 FROM temp_tables t
                 JOIN "SchemaSmith"."ProductOwnership" tp ON t."Schema" = tp."Schema" AND tp."IndexName" IS NULL -- table level ownership
                                                  AND (tp."TableName" = t."Name"
                                                   OR (COALESCE(t."OldName", '') <> '' AND tp."TableName" = t."OldName"
                                                       AND NOT EXISTS (SELECT 1 FROM information_schema.tables it WHERE it.table_schema = t."Schema" AND it.table_name = t."Name")))
                 WHERE tp."ProductName" <> p_ProductName) THEN
        RAISE EXCEPTION 'One or more tables in this quench are already owned by another product';
    END IF;

    -- Per-iteration ownership scope. p_SchemaName non-empty => schema-template iteration:
    -- restrict to rows in THIS schema so a TenantBody iteration for tenant_acme cannot
    -- propose drops against tenant_beta tables (both owned by the same template).
    -- p_SchemaName empty => regular template: no per-schema restriction.
    RAISE NOTICE 'Collect Existing Column Definitions';
    DROP TABLE IF EXISTS temp_product_ownership;
    CREATE TEMPORARY TABLE temp_product_ownership AS
      SELECT "Schema", "TableName", "IndexName", "PreventDrop"
        FROM "SchemaSmith"."ProductOwnership"
        WHERE "ProductName" = p_ProductName
          AND template_name = p_TemplateName
          AND (p_SchemaName = '' OR "Schema" = p_SchemaName);

END $$;


SET default_tablespace = '';

SET default_table_access_method = heap;

--
-- Name: ChangeAudit; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."ChangeAudit" (
    "Id" bigint NOT NULL,
    "SessionId" integer NOT NULL,
    "ObjectType" character varying(64) NOT NULL,
    "ObjectName" character varying(512) NOT NULL,
    "ActionType" character varying(16) NOT NULL,
    "Mode" character varying(16),
    "CreatedAt" timestamp without time zone DEFAULT now() NOT NULL
);


--
-- Name: ChangeAudit_Id_seq; Type: SEQUENCE; Schema: SchemaSmith; Owner: -
--

ALTER TABLE "SchemaSmith"."ChangeAudit" ALTER COLUMN "Id" ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME "SchemaSmith"."ChangeAudit_Id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- Name: CompletedMigrationScripts; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."CompletedMigrationScripts" (
    "ScriptPath" character varying(800) NOT NULL,
    "ProductName" character varying(100) NOT NULL,
    "QuenchSlot" character varying(30) NOT NULL,
    template_name character varying(256) DEFAULT ''::character varying NOT NULL,
    schema_name character varying(256) DEFAULT ''::character varying NOT NULL,
    "QuenchDate" timestamp without time zone DEFAULT now() NOT NULL
);


--
-- Name: ExpressionMap; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."ExpressionMap" (
    "ObjectSchema" character varying(256) NOT NULL,
    "ObjectTable" character varying(256) NOT NULL,
    "ObjectKind" character varying(32) NOT NULL,
    "ObjectName" character varying(256) NOT NULL,
    "Slot" character varying(32) NOT NULL,
    "AuthoredText" text NOT NULL,
    "CanonicalText" text NOT NULL,
    "PlatformName" character varying(20) NOT NULL,
    "EngineVersion" character varying(200) NOT NULL,
    "CompatLevel" integer,
    "UpdatedUtc" timestamp with time zone DEFAULT now() NOT NULL
);


--
-- Name: KindleStamp; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."KindleStamp" (
    "Stamp" character varying(64) NOT NULL,
    "UpdatedUtc" timestamp without time zone DEFAULT now() NOT NULL
);


--
-- Name: ProductOwnership; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."ProductOwnership" (
    "Schema" character varying(256) NOT NULL,
    "TableName" character varying(256) NOT NULL,
    "IndexName" character varying(256),
    "ProductName" character varying(100) NOT NULL,
    template_name character varying(256) DEFAULT ''::character varying NOT NULL,
    "PreventDrop" boolean DEFAULT false NOT NULL
);


--
-- Name: ScriptStamp; Type: TABLE; Schema: SchemaSmith; Owner: -
--

CREATE TABLE "SchemaSmith"."ScriptStamp" (
    "ProductName" character varying(100) NOT NULL,
    "TemplateName" character varying(256) NOT NULL,
    "PathHash" character varying(64) NOT NULL,
    "ScriptPath" character varying(1024) NOT NULL,
    "TextHash" character varying(64) NOT NULL,
    "DefinitionHash" character varying(64) NOT NULL,
    "UpdatedUtc" timestamp without time zone DEFAULT CURRENT_TIMESTAMP NOT NULL
);


--
-- Name: CompletedMigrationScripts PK_CompletedMigrationScripts; Type: CONSTRAINT; Schema: SchemaSmith; Owner: -
--

ALTER TABLE ONLY "SchemaSmith"."CompletedMigrationScripts"
    ADD CONSTRAINT "PK_CompletedMigrationScripts" PRIMARY KEY ("ScriptPath", "ProductName", "QuenchSlot", template_name, schema_name);


--
-- Name: ChangeAudit pk_changeaudit; Type: CONSTRAINT; Schema: SchemaSmith; Owner: -
--

ALTER TABLE ONLY "SchemaSmith"."ChangeAudit"
    ADD CONSTRAINT pk_changeaudit PRIMARY KEY ("Id");


--
-- Name: ExpressionMap pk_expressionmap; Type: CONSTRAINT; Schema: SchemaSmith; Owner: -
--

ALTER TABLE ONLY "SchemaSmith"."ExpressionMap"
    ADD CONSTRAINT pk_expressionmap PRIMARY KEY ("ObjectSchema", "ObjectTable", "ObjectKind", "ObjectName", "Slot");


--
-- Name: PK_ProductOwnership; Type: INDEX; Schema: SchemaSmith; Owner: -
--

CREATE UNIQUE INDEX "PK_ProductOwnership" ON "SchemaSmith"."ProductOwnership" USING btree ("Schema", "TableName", "IndexName") NULLS NOT DISTINCT;


--
-- Name: PK_ScriptStamp; Type: INDEX; Schema: SchemaSmith; Owner: -
--

CREATE UNIQUE INDEX "PK_ScriptStamp" ON "SchemaSmith"."ScriptStamp" USING btree ("ProductName", "TemplateName", "PathHash");


--
-- Name: ix_changeaudit_sessionid; Type: INDEX; Schema: SchemaSmith; Owner: -
--

CREATE INDEX ix_changeaudit_sessionid ON "SchemaSmith"."ChangeAudit" USING btree ("SessionId");


--
-- Name: ix_completedmigrationscripts_slot_scope; Type: INDEX; Schema: SchemaSmith; Owner: -
--

CREATE INDEX ix_completedmigrationscripts_slot_scope ON "SchemaSmith"."CompletedMigrationScripts" USING btree ("ProductName", "QuenchSlot", template_name, schema_name);


--
-- PostgreSQL database dump complete
--

INSERT INTO "SchemaSmith"."KindleStamp" ("Stamp", "UpdatedUtc") VALUES ('2b36ea2094eff804cf7a8526c40d7941852079ecbe7bd30ff9299b3abd259259', NOW());
