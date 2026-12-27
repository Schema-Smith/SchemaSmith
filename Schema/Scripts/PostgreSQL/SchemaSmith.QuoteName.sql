-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Delimits one raw (unquoted) identifier for emitted SQL: always quoted, with an embedded double quote doubled.
-- Use it for every identifier new PostgreSQL emission writes. quote_ident is not a substitute: it leaves a name bare
-- when the name does not need quoting, which changes the text of every statement SchemaSmith emits, while this keeps
-- it byte-identical for any name without a quote in it. NULL in, NULL out, like every other concatenation.
CREATE OR REPLACE FUNCTION "SchemaSmith"."QuoteName"(p_Name TEXT)
    RETURNS TEXT
    LANGUAGE sql
    IMMUTABLE
    STRICT
AS $$
  SELECT '"' || REPLACE(p_Name, '"', '""') || '"'
$$;

-- A name as extraction writes it inside a comma-separated list (IndexColumns, a key's Columns, StatisticsColumns): bare,
-- unless it holds a quote of either kind or a comma, which a list cannot carry bare, and then quoted with its quotes doubled.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ListName"(p_Name TEXT)
    RETURNS TEXT
    LANGUAGE sql
    IMMUTABLE
    STRICT
AS $$
  SELECT CASE WHEN p_Name ~ '[",'']' THEN '"' || REPLACE(p_Name, '"', '""') || '"' ELSE p_Name END
$$;

-- The same for a list whose items carry options after the name (IndexColumns, StatisticsColumns, an exclusion's columns):
-- a space ends the name there and a parenthesis makes it an expression, so a name holding either is quoted as well.
CREATE OR REPLACE FUNCTION "SchemaSmith"."KeyListName"(p_Name TEXT)
    RETURNS TEXT
    LANGUAGE sql
    IMMUTABLE
    STRICT
AS $$
  SELECT CASE WHEN p_Name ~ '[" ,()'']' THEN '"' || REPLACE(p_Name, '"', '""') || '"' ELSE p_Name END
$$;

-- #781: a column list with one column renamed, for a preview that reads the working set under the names the server still
-- has. An entry is renamed where the column is its first word, bare or quoted, and keeps the rest (DESC, an operator
-- class); any other entry is left as written. What follows a bare name must be such an option: renaming Order took the
-- column Order Date for Order with something after it.
CREATE OR REPLACE FUNCTION "SchemaSmith"."RenameInList"(p_List TEXT, p_From TEXT, p_To TEXT)
    RETURNS TEXT
    LANGUAGE sql
    STABLE
AS $$
  SELECT CASE WHEN COALESCE(p_List, '') = '' THEN p_List ELSE
    array_to_string(ARRAY(
      SELECT CASE WHEN btrim(e.x) = p_From
                    OR (starts_with(btrim(e.x), p_From || ' ')
                        AND (upper(o.word) IN ('ASC', 'DESC', 'NULLS', 'COLLATE')
                             OR EXISTS (SELECT 1 FROM pg_catalog.pg_opclass c WHERE c.opcname = btrim(regexp_replace(o.word, '^.*[.]|[(].*$', '', 'g'), '"'))))
                    THEN p_To || substr(btrim(e.x), length(p_From) + 1)
                  WHEN btrim(e.x) = "SchemaSmith"."QuoteName"(p_From) OR starts_with(btrim(e.x), "SchemaSmith"."QuoteName"(p_From) || ' ')
                    THEN "SchemaSmith"."QuoteName"(p_To) || substr(btrim(e.x), length("SchemaSmith"."QuoteName"(p_From)) + 1)
                  ELSE e.x END
        FROM unnest("SchemaSmith"."SplitTopLevelList"(p_List)) WITH ORDINALITY AS e(x, n)
       CROSS JOIN LATERAL (SELECT split_part(btrim(substr(btrim(e.x), length(p_From) + 1)), ' ', 1)) AS o(word)
       ORDER BY e.n), ',') END
$$;
