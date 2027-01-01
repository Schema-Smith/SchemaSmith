-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Returns the statements that give the table a rebuild puts in place the rules the old one has: its primary key, unique
-- and exclusion constraints, unique indexes, checks and own foreign keys, each as it is now. The later steps then find them
-- there, and a declared change or removal of one is theirs to make. The constraints that come along are listed in
-- temp_rebuild_carried.
-- One is left out when a column it reads goes, or when such a column changes and the package does not declare the rule as it
-- is: the old rule could refuse the new values. An exclusion constraint and a foreign key are left out when any of their
-- columns changes: a foreign key's other end may not have changed yet.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ScriptKeysForRebuild"(p_Oid OID, p_Schema TEXT, p_Table TEXT) RETURNS TEXT
    LANGUAGE plpgsql
AS $$
DECLARE
  v_Table TEXT := 'ALTER TABLE ' || quote_ident(p_Schema) || '.' || quote_ident(p_Table);
  v_Space TEXT := current_setting('default_tablespace');
  v_SearchPath TEXT := current_setting('search_path');
  v_Indexes TEXT;
  v_Rest TEXT;
BEGIN
  -- The live columns: gone is not on the new table, changed is there with another definition.
  DROP TABLE IF EXISTS temp_rebuild_key_columns;
  CREATE TEMPORARY TABLE temp_rebuild_key_columns AS
    SELECT a.attnum, a.attname::TEXT AS name, c."Name" IS NULL AS gone, FALSE AS changed
      FROM pg_catalog.pg_attribute a
      LEFT JOIN temp_columns c ON c."TableSchema" = p_Schema AND c."TableName" = p_Table AND c."Name" = a.attname
     WHERE a.attrelid = p_Oid AND a.attnum > 0 AND NOT a.attisdropped;
  IF to_regclass('pg_temp.temp_existing_columns') IS NOT NULL THEN
    UPDATE temp_rebuild_key_columns k SET changed = TRUE
      FROM temp_columns c
      JOIN temp_existing_columns ec ON ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name"
     WHERE c."TableSchema" = p_Schema AND c."TableName" = p_Table AND c."Name" = k.name
       AND ("SchemaSmith"."DataTypeKey"(c."DataType") != "SchemaSmith"."DataTypeKey"(ec."DataType")
            OR COALESCE(c."Collation", '') != COALESCE(ec."Collation", '')
            OR (COALESCE(c."GenerationExpression", '') != COALESCE(ec."GenerationExpression", '')
                AND NOT "SchemaSmith"."ExpressionMapUnchanged"(c."TableSchema", c."TableName", 'COLUMN', c."Name", 'generation', c."GenerationExpression", ec."GenerationExpression")));
  END IF;

  -- Every rule with the columns it reads. An index has them in its key, its expressions and its filter.
  DROP TABLE IF EXISTS temp_rebuild_carried;
  CREATE TEMPORARY TABLE temp_rebuild_carried AS
    WITH rules AS (
      SELECT ix.indexrelid AS index_oid, con.oid AS constraint_oid, COALESCE(con.contype::TEXT, 'i') AS kind, ic.relname::TEXT AS name,
             ix.indkey::SMALLINT[] || COALESCE(con.conkey, '{}') ||
               ARRAY(SELECT d.refobjsubid::SMALLINT FROM pg_catalog.pg_depend d
                      WHERE d.refclassid = 'pg_class'::regclass AND d.refobjid = p_Oid AND d.refobjsubid > 0
                        AND ((d.classid = 'pg_class'::regclass AND d.objid = ix.indexrelid) OR (d.classid = 'pg_constraint'::regclass AND d.objid = con.oid))) AS columns
        FROM pg_catalog.pg_index ix
        JOIN pg_catalog.pg_class ic ON ic.oid = ix.indexrelid
        LEFT JOIN pg_catalog.pg_constraint con ON con.conindid = ix.indexrelid AND con.conrelid = p_Oid AND con.contype IN ('p', 'u', 'x')
       WHERE ix.indrelid = p_Oid AND ix.indisvalid AND (ix.indisunique OR con.contype = 'x')
      UNION ALL
      SELECT con.conindid, con.oid, con.contype::TEXT, con.conname::TEXT, COALESCE(con.conkey, '{}') || CASE WHEN con.confrelid = p_Oid THEN con.confkey ELSE '{}' END
        FROM pg_catalog.pg_constraint con
       WHERE con.conrelid = p_Oid AND con.contype IN ('c', 'f') AND con.conparentid = 0),
    read AS (
      SELECT r.*, EXISTS (SELECT 1 FROM temp_rebuild_key_columns k WHERE k.gone AND k.attnum = ANY (r.columns)) AS gone,
             EXISTS (SELECT 1 FROM temp_rebuild_key_columns k WHERE k.changed AND k.attnum = ANY (r.columns)) AS changed
        FROM rules r)
    SELECT r.index_oid, r.constraint_oid, r.kind, r.name
      FROM read r
     WHERE NOT r.gone
       AND (NOT r.changed
            OR (r.kind IN ('p', 'u', 'i')
                AND EXISTS (SELECT 1 FROM temp_indexes i
                              JOIN pg_catalog.pg_index ix ON ix.indexrelid = r.index_oid
                             WHERE i."TableSchema" = p_Schema AND i."TableName" = p_Table AND i."Name" = r.name
                               AND "SchemaSmith"."NormalizeIndexColumnList"(i."TableSchema", i."TableName", i."AccessMethod", i."IndexColumns") = "SchemaSmith"."IndexKeyList"(r.index_oid)
                               AND (COALESCE(i."FilterExpression", '') = COALESCE(pg_get_expr(ix.indpred, ix.indrelid), '')
                                    OR "SchemaSmith"."ExpressionMapUnchanged"(p_Schema, p_Table, 'INDEX', i."Name", 'filter', i."FilterExpression", COALESCE(pg_get_expr(ix.indpred, ix.indrelid), '')))))
            OR (r.kind = 'c'
                AND EXISTS (SELECT 1 FROM (SELECT c."Name", c."Expression", 'CHECK' AS scope FROM temp_checks c WHERE c."TableSchema" = p_Schema AND c."TableName" = p_Table
                                           UNION ALL
                                           SELECT ('CK_' || c."TableName" || '_' || c."Name")::NAME::TEXT, c."CheckExpression", 'CHECK'
                                             FROM temp_columns c WHERE c."TableSchema" = p_Schema AND c."TableName" = p_Table AND NULLIF(c."CheckExpression", '') IS NOT NULL) d
                             WHERE d."Name" = r.name
                               AND (d."Expression" = "SchemaSmith"."CheckPredicate"(r.constraint_oid)
                                    OR "SchemaSmith"."ExpressionMapUnchanged"(p_Schema, p_Table, d.scope, d."Name", 'expression', d."Expression", "SchemaSmith"."CheckPredicate"(r.constraint_oid))))));
  -- A key that references the table itself needs the key it references to come along too.
  DELETE FROM temp_rebuild_carried f
   USING pg_catalog.pg_constraint con
   WHERE f.kind = 'f' AND con.oid = f.constraint_oid AND con.confrelid = p_Oid
     AND NOT EXISTS (SELECT 1 FROM temp_rebuild_carried i WHERE i.kind IN ('p', 'u', 'i') AND i.index_oid = con.conindid);

  -- Read with search_path = pg_catalog, so that every name outside it is written with its schema.
  PERFORM set_config('search_path', 'pg_catalog', TRUE);

  -- A key's index is built first and the constraint added over it, because a constraint's definition leaves out the index's
  -- storage parameters. An exclusion constraint, and a key with a PERIOD-style column, cannot be added over an index.
  SELECT STRING_AGG('PERFORM set_config(''default_tablespace'', ' || quote_literal(COALESCE(ts.spcname, '')) || ', TRUE);' || CHR(10) ||
                    CASE WHEN r.kind = 'x' OR COALESCE((to_jsonb(con) ->> 'conperiod')::BOOLEAN, FALSE)
                         THEN v_Table || ' ADD CONSTRAINT ' || quote_ident(r.name) || ' ' || pg_get_constraintdef(con.oid) || ';' || CHR(10)
                         ELSE pg_get_indexdef(r.index_oid) || ';' || CHR(10) ||
                              CASE WHEN r.kind = 'i' THEN ''
                                   ELSE v_Table || ' ADD CONSTRAINT ' || quote_ident(r.name) || CASE WHEN r.kind = 'p' THEN ' PRIMARY KEY' ELSE ' UNIQUE' END ||
                                        ' USING INDEX ' || quote_ident(r.name) || CASE WHEN con.condeferrable THEN ' DEFERRABLE' ELSE '' END ||
                                        CASE WHEN con.condeferred THEN ' INITIALLY DEFERRED' ELSE '' END || ';' || CHR(10) END END ||
                    CASE WHEN ix.indisclustered THEN v_Table || ' CLUSTER ON ' || quote_ident(r.name) || ';' || CHR(10) ELSE '' END ||
                    CASE WHEN ix.indisreplident THEN v_Table || ' REPLICA IDENTITY USING INDEX ' || quote_ident(r.name) || ';' || CHR(10) ELSE '' END,
                    '' ORDER BY r.index_oid)
    INTO v_Indexes
    FROM temp_rebuild_carried r
    JOIN pg_catalog.pg_index ix ON ix.indexrelid = r.index_oid
    JOIN pg_catalog.pg_class ic ON ic.oid = r.index_oid
    LEFT JOIN pg_catalog.pg_tablespace ts ON ts.oid = ic.reltablespace
    LEFT JOIN pg_catalog.pg_constraint con ON con.oid = r.constraint_oid
   WHERE r.kind IN ('p', 'u', 'i', 'x');

  SELECT STRING_AGG(v_Table || ' ADD CONSTRAINT ' || quote_ident(r.name) || ' ' || pg_get_constraintdef(r.constraint_oid) || ';' || CHR(10), '' ORDER BY r.kind, r.constraint_oid)
    INTO v_Rest
    FROM temp_rebuild_carried r
   WHERE r.kind IN ('c', 'f');

  PERFORM set_config('search_path', v_SearchPath, TRUE);
  RETURN NULLIF(COALESCE(v_Indexes || 'PERFORM set_config(''default_tablespace'', ' || quote_literal(v_Space) || ', TRUE);' || CHR(10), '') || COALESCE(v_Rest, ''), '');
END $$;
