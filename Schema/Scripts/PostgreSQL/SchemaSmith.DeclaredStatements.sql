-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- What creates an index, a key, an exclusion constraint or a generated column as the package declares it, from its row in
-- temp_indexes, temp_excludes or temp_columns (TO_JSONB of the row). MissingIndexesAndConstraintsQuench creates what is
-- missing with it, and ModifiedTableQuench puts back what a column's change took away.
CREATE OR REPLACE FUNCTION "SchemaSmith"."DeclaredIndexStatement"(p_index JSONB) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  SELECT CASE WHEN ti."UniqueConstraint" OR ti."PrimaryKey"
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
       END
    FROM JSONB_TO_RECORD(p_index) AS ti("TableSchema" TEXT, "TableName" TEXT, "Name" TEXT, "IndexColumns" TEXT, "IncludeColumns" TEXT,
        "AccessMethod" TEXT, "StorageParameters" TEXT, "Tablespace" TEXT, "FilterExpression" TEXT, "FillFactor" INT2,
        "UniqueConstraint" BOOLEAN, "PrimaryKey" BOOLEAN, "Unique" BOOLEAN, "NullsNotDistinct" BOOLEAN,
        "WithoutOverlaps" BOOLEAN, "FillFactorDeclared" BOOLEAN, "Deferrable" BOOLEAN, "InitiallyDeferred" BOOLEAN)
$$;

CREATE OR REPLACE FUNCTION "SchemaSmith"."DeclaredExcludeStatement"(p_exclude JSONB) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  SELECT 'ALTER TABLE ' || "SchemaSmith"."QuoteName"(tc."TableSchema") || '.' || "SchemaSmith"."QuoteName"(tc."TableName") || ' ADD CONSTRAINT ' || "SchemaSmith"."QuoteName"(tc."Name") || ' EXCLUDE' ||
    CASE WHEN NULLIF(TRIM(tc."AccessMethod"), '') IS NOT NULL THEN ' USING ' || tc."AccessMethod" ELSE '' END ||
    ' (' || (SELECT STRING_AGG("SchemaSmith"."QuoteIndexColumnList"((celem ->> 'Column')::TEXT) || ' WITH ' || (celem ->> 'Operator')::TEXT, ',' ORDER BY ord)
               FROM JSON_ARRAY_ELEMENTS(tc."ExcludeColumns"::JSON) WITH ORDINALITY AS e(celem, ord)) || ')' ||
    -- The backing index's extras, in the grammar's order: INCLUDE, WITH, USING INDEX TABLESPACE, WHERE.
    CASE WHEN NULLIF(tc."IncludeColumns", '') IS NOT NULL THEN ' INCLUDE (' || "SchemaSmith"."QuoteColumnList"(tc."IncludeColumns") || ')' ELSE '' END ||
    CASE WHEN NULLIF(tc."StorageParameters", '') IS NOT NULL THEN ' WITH (' || tc."StorageParameters" || ')' ELSE '' END ||
    CASE WHEN NULLIF(tc."Tablespace", '') IS NOT NULL THEN ' USING INDEX TABLESPACE ' || "SchemaSmith"."QuoteName"(tc."Tablespace") ELSE '' END ||
    CASE WHEN NULLIF(TRIM(tc."FilterExpression"), '') IS NOT NULL THEN ' WHERE (' || tc."FilterExpression" || ')' ELSE '' END ||
    CASE WHEN tc."Deferrable" THEN ' DEFERRABLE' ELSE '' END ||
    CASE WHEN tc."InitiallyDeferred" THEN ' INITIALLY DEFERRED' ELSE '' END || ';'
    FROM JSONB_TO_RECORD(p_exclude) AS tc("TableSchema" TEXT, "TableName" TEXT, "Name" TEXT, "ExcludeColumns" TEXT, "AccessMethod" TEXT,
        "IncludeColumns" TEXT, "StorageParameters" TEXT, "Tablespace" TEXT, "FilterExpression" TEXT,
        "Deferrable" BOOLEAN, "InitiallyDeferred" BOOLEAN)
$$;

-- The ADD COLUMN clause. Nullability belongs in it: left out, every generated column was built nullable, and a declared
-- NOT NULL arrived one deploy late as a SET NOT NULL. PostgreSQL 18 accepts it on VIRTUAL too.
CREATE OR REPLACE FUNCTION "SchemaSmith"."DeclaredGeneratedColumnClause"(p_column JSONB) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  SELECT 'ADD COLUMN ' || "SchemaSmith"."QuoteName"(tc."Name") || ' ' || tc."DataType" || "SchemaSmith"."CollateClause"(tc."Collation") ||
         ' GENERATED ' || tc."Generated" || ' AS (' || tc."GenerationExpression" || ') ' || CASE WHEN tc."Virtual" THEN 'VIRTUAL' ELSE 'STORED' END ||
         CASE WHEN tc."Nullable" THEN '' ELSE ' NOT NULL' END
    FROM JSONB_TO_RECORD(p_column) AS tc("Name" TEXT, "DataType" TEXT, "Collation" TEXT, "Generated" TEXT, "GenerationExpression" TEXT,
        "Virtual" BOOLEAN, "Nullable" BOOLEAN)
$$;

-- A row in temp_policies as the CREATE POLICY it declares.
CREATE OR REPLACE FUNCTION "SchemaSmith"."DeclaredPolicyStatement"(p_policy JSONB) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  SELECT 'CREATE POLICY ' || QUOTE_IDENT(tp."Name") ||
         ' ON ' || QUOTE_IDENT(tp."TableSchema") || '.' || QUOTE_IDENT(tp."TableName") ||
         ' AS ' || tp."Permissive" ||
         ' FOR ' || tp."Command" ||
         ' TO ' || tp."Roles" ||
         CASE WHEN NULLIF(TRIM(tp."UsingExpression"), '') IS NOT NULL
              THEN ' USING (' || tp."UsingExpression" || ')' ELSE '' END ||
         CASE WHEN NULLIF(TRIM(tp."WithCheckExpression"), '') IS NOT NULL
              THEN ' WITH CHECK (' || tp."WithCheckExpression" || ')' ELSE '' END || ';'
    FROM JSONB_TO_RECORD(p_policy) AS tp("TableSchema" TEXT, "TableName" TEXT, "Name" TEXT, "Permissive" TEXT, "Command" TEXT,
        "Roles" TEXT, "UsingExpression" TEXT, "WithCheckExpression" TEXT)
$$;
