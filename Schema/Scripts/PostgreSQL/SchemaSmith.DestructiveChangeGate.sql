-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- H3. What the deploy removes -- tables, columns and row-level security policies dropped because the package does not declare
-- them. A policy takes no data, but without a restrictive one a role sees the rows it hid. With each table's
-- rows from the catalog (reltuples: never COUNT(*), which would scan exactly the big tables this is for), recorded in the
-- change audit. Under 'fail' the step is refused, unless the change is named in p_Accept: ';schema.table;' accepts every
-- change to the table, ';schema.table.column;' one column (or policy), without quotes and in the case of the name, as SchemaQuench renders the list.
-- ModifiedTableQuench is one transaction, so the refusal rolls back the table drops that ran before it -- and the audit rows
-- with them, which is why the refused changes travel in the exception's HINT as JSON (Npgsql redacts DETAIL unless the connection asks for it) for SchemaQuench to report.
-- Reads the caller's temp_product_ownership, temp_tables, temp_existing_columns, temp_columns and temp_undeclared_policies, and temp_table_drop_rows:
-- the table drops run before this step, so ModifiedTableQuench records each one's rows there while the table still exists.

-- reltuples is -1 on 14+ for a table never analyzed, and 0 with pages on 12-13: unknown, not zero. A partitioned table
-- holds no rows of its own, so its leaves' are summed, at every depth; pg_partition_tree lists nothing for a plain
-- table, which is counted as itself. NULL for a table that does not exist.
CREATE OR REPLACE FUNCTION "SchemaSmith"."EstimatedTableRows"(p_Schema TEXT, p_Table TEXT)
RETURNS BIGINT
LANGUAGE sql STABLE
AS $$
  SELECT CASE WHEN COUNT(*) FILTER (WHERE c.reltuples < 0 OR (c.reltuples = 0 AND c.relpages > 0)) > 0 THEN NULL
              ELSE SUM(c.reltuples)::BIGINT END
    FROM pg_class c
   WHERE c.relkind = 'r'
     AND c.oid IN (SELECT pt.relid FROM pg_partition_tree(to_regclass("SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Table))) pt
                   UNION SELECT to_regclass("SchemaSmith"."QuoteName"(p_Schema) || '.' || "SchemaSmith"."QuoteName"(p_Table)));
$$;

CREATE OR REPLACE PROCEDURE "SchemaSmith"."DestructiveChangeGate"(
  p_Policy TEXT,
  p_Accept TEXT,
  p_WhatIf BOOLEAN,
  p_DropTables BOOLEAN,
  p_DropColumns BOOLEAN)
LANGUAGE plpgsql
  -- JIT off, as on every SchemaSmith procedure: see SchemaSmith.TableQuench.sql.
  SET jit = 'off'
AS $$
DECLARE
  v_accept TEXT := COALESCE(p_Accept, '') COLLATE "C";
  v_list TEXT;
  v_detail TEXT;
BEGIN
  DROP TABLE IF EXISTS temp_destructive;
  CREATE TEMP TABLE temp_destructive ("Kind" TEXT, "TableName" TEXT, "ObjectName" TEXT, "Detail" TEXT, "EstimatedRows" BIGINT, "Accepted" BOOLEAN, "Disposition" TEXT);

  IF p_DropTables THEN
    -- A table the drop hook takes is not dropped by SchemaSmith: Detail names the hook, and the lines say where the table went.
    INSERT INTO temp_destructive ("Kind", "TableName", "ObjectName", "Detail")
      SELECT 'table drop', tp."Schema" || '.' || tp."TableName", tp."Schema" || '.' || tp."TableName",
             CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON p.pronamespace = n.oid
                                WHERE p.proname = 'CustomTableDrop' AND n.nspname = 'SchemaSmith') THEN 'SchemaSmith.CustomTableDrop' END
        FROM temp_product_ownership tp
        WHERE tp."IndexName" IS NULL
          AND NOT COALESCE(tp."PreventDrop", FALSE)
          AND NOT EXISTS (SELECT 1 FROM temp_tables t WHERE tp."Schema" = t."Schema" AND tp."TableName" = t."Name")
          AND NOT EXISTS (SELECT 1 FROM pg_matviews mv WHERE mv.schemaname = tp."Schema" AND mv.matviewname = tp."TableName");
  END IF;

  IF p_DropColumns THEN
    -- The keys, checks, indexes and statistics over the column go with it, another table's key too, and nothing puts back one
    -- the package does not declare: whoever accepts the column under 'fail' accepts that too, so Detail names it. Otherwise
    -- the drop says it by itself.
    INSERT INTO temp_destructive ("Kind", "TableName", "ObjectName", "Detail")
      SELECT 'column drop', ec."TableSchema" || '.' || ec."TableName", ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName",
             (SELECT CASE WHEN LENGTH(g."List") > 400 THEN LEFT(g."List", 397) || '...' ELSE g."List" END
                FROM (SELECT STRING_AGG(DISTINCT k."Kind" || ' ' || tn.nspname || '.' || tc.relname || '.' || k."Name", ', '
                                        ORDER BY k."Kind" || ' ' || tn.nspname || '.' || tc.relname || '.' || k."Name") AS "List"
                        FROM pg_attribute a
                        JOIN pg_depend dp ON dp.refclassid = 'pg_class'::regclass AND dp.refobjid = a.attrelid AND dp.refobjsubid = a.attnum
                        JOIN LATERAL (
                          SELECT CASE con.contype WHEN 'c' THEN 'check constraint' WHEN 'f' THEN 'foreign key' WHEN 'p' THEN 'primary key' WHEN 'u' THEN 'unique constraint' ELSE 'exclusion constraint' END AS "Kind",
                                 con.conrelid AS "TableId", con.conname::TEXT AS "Name"
                            FROM pg_constraint con
                           WHERE dp.classid = 'pg_constraint'::regclass AND con.oid = dp.objid AND con.contype IN ('c', 'f', 'p', 'u', 'x')
                          UNION ALL
                          SELECT 'index', ix.indrelid, ic.relname::TEXT
                            FROM pg_index ix JOIN pg_class ic ON ic.oid = ix.indexrelid
                           WHERE dp.classid = 'pg_class'::regclass AND ix.indexrelid = dp.objid
                          UNION ALL
                          SELECT 'statistics', se.stxrelid, se.stxname::TEXT
                            FROM pg_statistic_ext se
                           WHERE dp.classid = 'pg_statistic_ext'::regclass AND se.oid = dp.objid) k ON TRUE
                        JOIN pg_class tc ON tc.oid = k."TableId"
                        JOIN pg_namespace tn ON tn.oid = tc.relnamespace
                       WHERE p_Policy = 'fail' AND a.attname = ec."ColumnName"
                         AND a.attrelid = to_regclass(QUOTE_IDENT(ec."TableSchema") || '.' || QUOTE_IDENT(ec."TableName"))
                         AND NOT EXISTS (SELECT 1 FROM temp_fks x WHERE k."Kind" = 'foreign key' AND x."TableSchema" = tn.nspname AND x."TableName" = tc.relname AND x."Name" = k."Name")
                         AND NOT EXISTS (SELECT 1 FROM temp_checks x WHERE k."Kind" = 'check constraint' AND x."TableSchema" = tn.nspname AND x."TableName" = tc.relname AND x."Name" = k."Name")
                         AND NOT EXISTS (SELECT 1 FROM temp_excludes x WHERE k."Kind" = 'exclusion constraint' AND x."TableSchema" = tn.nspname AND x."TableName" = tc.relname AND x."Name" = k."Name")
                         AND NOT EXISTS (SELECT 1 FROM temp_statistics x WHERE k."Kind" = 'statistics' AND x."TableSchema" = tn.nspname AND x."TableName" = tc.relname AND x."Name" = k."Name")
                         AND NOT EXISTS (SELECT 1 FROM temp_indexes x WHERE k."Kind" IN ('primary key', 'unique constraint', 'index') AND x."TableSchema" = tn.nspname AND x."TableName" = tc.relname AND x."Name" = k."Name")) g)
        FROM temp_existing_columns ec
        JOIN temp_tables tt ON tt."Schema" = ec."TableSchema" AND tt."Name" = ec."TableName"
        WHERE NOT EXISTS (SELECT 1 FROM temp_columns c
                           WHERE ec."TableSchema" = c."TableSchema" AND ec."TableName" = c."TableName" AND ec."ColumnName" = c."Name")
          AND COALESCE(tt."DropColumnsRemovedFromProduct", TRUE);
  END IF;

  -- A column whose type change rounds or cuts values without an error (ColumnChangeLoss), and a plain column the deploy
  -- drops and adds again as generated -- or, below 13, a generated one added again plain and empty -- whose stored values
  -- are replaced. Before a rebuilt table's columns leave temp_existing_columns, so a rebuild's are judged too.
  INSERT INTO temp_destructive ("Kind", "TableName", "ObjectName", "Detail")
    SELECT CASE WHEN replaced THEN 'column replaced' ELSE 'type change' END,
           ec."TableSchema" || '.' || ec."TableName", ec."TableSchema" || '.' || ec."TableName" || '.' || ec."ColumnName",
           LEFT(ec."DataType" || ' -> ' || CASE WHEN replaced AND COALESCE(c."GenerationExpression", '') <> '' THEN 'generated' ELSE c."DataType" END, 400)
      FROM temp_existing_columns ec
      JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
      JOIN temp_tables tt ON tt."Schema" = ec."TableSchema" AND tt."Name" = ec."TableName"
      CROSS JOIN LATERAL (SELECT (COALESCE(c."GenerationExpression", '') <> '' AND COALESCE(ec."GenerationExpression", '') = '')
                                 OR (COALESCE(c."GenerationExpression", '') = '' AND COALESCE(ec."GenerationExpression", '') <> ''
                                     AND "SchemaSmith"."ServerVersionNum"() < 13) AS replaced) r
      WHERE replaced
         OR (COALESCE(ec."GenerationExpression", '') = '' AND COALESCE(c."GenerationExpression", '') = ''
             AND "SchemaSmith"."ColumnChangeLoss"(ec."DataType", c."DataType") = 'loses'
             -- The deploy's own cast keeps every value: a domain, whose base type ColumnChangeLoss does not see.
             AND "SchemaSmith"."ColumnTypeCast"(ec."TableSchema", ec."TableName", ec."ColumnName", c."DataType") IS NULL);

  INSERT INTO temp_destructive ("Kind", "TableName", "ObjectName")
    SELECT 'policy drop', p."TableName", p."ObjectName" FROM temp_undeclared_policies p;

  IF NOT EXISTS (SELECT 1 FROM temp_destructive) THEN
    RETURN;
  END IF;

  -- A generated column declared as it is, over a column that goes, could not be added again without it: whatever the
  -- policy, the step stops before it changes anything. One declared with another expression is replaced.
  WITH held AS (SELECT d."ObjectName" AS "Name", ' is no longer in the package, but generated column ' || ec."ColumnName" || ', which the package declares, reads it' AS "Why"
    FROM temp_existing_columns ec
    JOIN temp_columns c ON c."TableSchema" = ec."TableSchema" AND c."TableName" = ec."TableName" AND c."Name" = ec."ColumnName"
                       AND c."GenerationExpression" = ec."GenerationExpression" AND ec."GenerationExpression" <> ''
    JOIN pg_attribute ga ON ga.attrelid = to_regclass(quote_ident(ec."TableSchema") || '.' || quote_ident(ec."TableName")) AND ga.attname = ec."ColumnName"
    JOIN pg_attrdef ad ON ad.adrelid = ga.attrelid AND ad.adnum = ga.attnum
    JOIN pg_attribute ra ON ra.attrelid = ga.attrelid AND ra.attnum > 0 AND ra.attnum <> ga.attnum
    JOIN temp_destructive d ON d."Kind" = 'column drop' AND d."ObjectName" = ec."TableSchema" || '.' || ec."TableName" || '.' || ra.attname
   WHERE EXISTS (SELECT 1 FROM pg_depend dp
                  WHERE dp.refclassid = 'pg_class'::regclass AND dp.refobjid = ga.attrelid AND dp.refobjsubid = ra.attnum
                    AND ((dp.classid = 'pg_attrdef'::regclass AND dp.objid = ad.oid) OR (dp.classid = 'pg_class'::regclass AND dp.objid = ga.attrelid AND dp.objsubid = ga.attnum)))),
  recorded AS (INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Detail")
               SELECT pg_backend_pid(), 'column', h."Name", 'wouldRefuse', 'it' || h."Why" FROM held h WHERE p_WhatIf)
  SELECT STRING_AGG('column ' || h."Name" || h."Why", '; ' ORDER BY h."Name", h."Why") INTO v_list FROM held h;
  IF v_list IS NOT NULL AND p_WhatIf THEN
    RAISE NOTICE '  WARNING: Would refuse the column change: %. Keep the column in the package, or change or remove the generated one', v_list;
  ELSIF v_list IS NOT NULL THEN
    RAISE EXCEPTION 'Column change refused: %. Keep the column in the package, or change or remove the generated one. Nothing in this step was dropped or altered; tables and columns already added or renamed stay.', v_list;
  END IF;

  CREATE TEMP TABLE IF NOT EXISTS temp_table_drop_rows ("TableName" TEXT, "EstimatedRows" BIGINT);
  UPDATE temp_destructive d
     SET "EstimatedRows" = CASE WHEN d."Kind" = 'table drop'
                                     AND EXISTS (SELECT 1 FROM temp_table_drop_rows r WHERE r."TableName" = d."TableName")
                                THEN (SELECT r."EstimatedRows" FROM temp_table_drop_rows r WHERE r."TableName" = d."TableName" LIMIT 1)
                                ELSE "SchemaSmith"."EstimatedTableRows"(split_part(d."TableName", '.', 1), split_part(d."TableName", '.', 2)) END
   WHERE d."Kind" <> 'policy drop';

  UPDATE temp_destructive
     SET "Accepted" = POSITION(';' || "ObjectName" || ';' IN v_accept) > 0 OR POSITION(';' || "TableName" || ';' IN v_accept) > 0;
  UPDATE temp_destructive
     SET "Disposition" = CASE WHEN "Accepted" THEN 'accepted'
                              WHEN p_Policy = 'fail' THEN CASE WHEN p_WhatIf THEN 'wouldRefuse' ELSE 'refused' END
                              WHEN p_Policy = 'warn' THEN 'warned'
                              ELSE 'allowed' END;

  IF EXISTS (SELECT 1 FROM temp_destructive WHERE "Disposition" = 'refused') THEN
    SELECT STRING_AGG(CASE "Kind" WHEN 'table drop' THEN 'table ' || "ObjectName" || COALESCE(' handed to the drop hook ' || "Detail", ' dropped') WHEN 'column drop' THEN 'column ' || "ObjectName" || ' dropped' || COALESCE(' together with ' || "Detail", '')
                                  WHEN 'policy drop' THEN 'policy ' || "ObjectName" || ' dropped'
                                  ELSE "Kind" || ' ' || "ObjectName" || ' ' || COALESCE("Detail", '') END
                      -- Grouped by thousands (1,200), as the summary writes it.
                      || COALESCE(' (about ' || to_char("EstimatedRows", 'FM999,999,999,999,999,990')
                                  || CASE WHEN "EstimatedRows" = 1 THEN ' row)' ELSE ' rows)' END, ''), '; ' ORDER BY "ObjectName") FILTER (WHERE "Disposition" = 'refused'),
           'SchemaSmith.Destructive:' || json_agg(json_build_object('kind', "Kind", 'name', "ObjectName", 'detail', "Detail", 'rows', "EstimatedRows", 'mode', "Disposition"))::TEXT
      INTO v_list, v_detail
      FROM temp_destructive;
    RAISE EXCEPTION 'Destructive change refused (DestructiveChangePolicy is fail): %. Nothing in this step was dropped or altered; tables and columns already added or renamed stay. Name each one in AcceptDestructive to proceed, %', v_list,
      CASE WHEN EXISTS (SELECT 1 FROM temp_destructive WHERE "Disposition" = 'refused' AND "Kind" <> 'policy drop')
           THEN 'restore it to the package, or keep it with DropColumnsRemovedFromProduct or PreventDrop.'
                || CASE WHEN EXISTS (SELECT 1 FROM temp_destructive WHERE "Disposition" = 'refused' AND "Kind" = 'policy drop') THEN ' Of the two, only PreventDrop keeps a policy.' ELSE '' END
           ELSE 'restore it to the package, or keep it with PreventDrop.' END
      USING HINT = v_detail;
  END IF;

  INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode", "Detail", "EstimatedRows")
    SELECT pg_backend_pid(), "Kind", "ObjectName", 'destructive', "Disposition", "Detail", "EstimatedRows" FROM temp_destructive;
END;
$$;
