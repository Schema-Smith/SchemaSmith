-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Everything that stops a column's change, or that a drop of the column takes with it, with the statements that take it down
-- and, where the catalog describes it in full, put it back: views and materialized views, SQL-standard routines
-- (PostgreSQL 14), row-level security policies, triggers, rules, and publications with a row filter or column list. Views and
-- routines are followed through the views and routines that read them; "Depth" is the longest way there, so the deepest is
-- dropped first. "OnView" marks a trigger or rule of a view in the list, which can only go back once the view has.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ColumnReaders"(p_Schema TEXT, p_Table TEXT, p_Column TEXT)
    RETURNS TABLE ("Kind" TEXT, "Schema" TEXT, "Name" TEXT, "OnTable" TEXT, "OnView" BOOLEAN, "Depth" INT, "DropSql" TEXT, "CreateSql" TEXT)
    LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_Table REGCLASS := to_regclass(QUOTE_IDENT(p_Schema) || '.' || QUOTE_IDENT(p_Table));
  v_Column SMALLINT;
BEGIN
  SELECT a.attnum INTO v_Column FROM pg_attribute a WHERE a.attrelid = v_Table AND a.attname = p_Column AND a.attnum > 0 AND NOT a.attisdropped;
  IF v_Column IS NULL THEN RETURN; END IF;

  RETURN QUERY
  WITH RECURSIVE reader AS (
    SELECT n.classid, n.objid, 1 AS depth, ARRAY[v_Table::OID, n.objid] AS path
      FROM pg_depend d
      CROSS JOIN LATERAL (SELECT 'pg_class'::regclass::OID AS classid, rw.ev_class AS objid FROM pg_rewrite rw WHERE d.classid = 'pg_rewrite'::regclass AND rw.oid = d.objid AND rw.rulename = '_RETURN'
                          UNION ALL
                          SELECT d.classid, d.objid WHERE d.classid IN ('pg_proc'::regclass, 'pg_policy'::regclass, 'pg_trigger'::regclass)
                          UNION ALL
                          SELECT d.classid, d.objid FROM pg_rewrite rw WHERE d.classid = 'pg_rewrite'::regclass AND rw.oid = d.objid AND rw.rulename <> '_RETURN') n
     WHERE d.refclassid = 'pg_class'::regclass AND d.refobjid = v_Table AND d.refobjsubid = v_Column AND n.objid <> v_Table
    UNION ALL
    SELECT n.classid, n.objid, r.depth + 1, r.path || n.objid
      FROM reader r
      CROSS JOIN LATERAL (SELECT d.classid, d.objid FROM pg_depend d WHERE d.refclassid = r.classid AND d.refobjid = r.objid
                          UNION ALL
                          -- A routine that returns or takes a view's row.
                          SELECT d.classid, d.objid FROM pg_class c JOIN pg_depend d ON d.refclassid = 'pg_type'::regclass AND d.refobjid = c.reltype
                           WHERE r.classid = 'pg_class'::regclass AND c.oid = r.objid AND d.classid = 'pg_proc'::regclass) d
      CROSS JOIN LATERAL (SELECT 'pg_class'::regclass::OID AS classid, rw.ev_class AS objid FROM pg_rewrite rw WHERE d.classid = 'pg_rewrite'::regclass AND rw.oid = d.objid AND rw.rulename = '_RETURN'
                          UNION ALL
                          SELECT d.classid, d.objid WHERE d.classid IN ('pg_proc'::regclass, 'pg_policy'::regclass, 'pg_trigger'::regclass)
                          UNION ALL
                          SELECT d.classid, d.objid FROM pg_rewrite rw WHERE d.classid = 'pg_rewrite'::regclass AND rw.oid = d.objid AND rw.rulename <> '_RETURN') n
     WHERE r.classid IN ('pg_class'::regclass, 'pg_proc'::regclass) AND n.objid <> ALL (r.path)
  ), found AS (
    SELECT r.classid, r.objid, MAX(r.depth)::INT AS depth FROM reader r GROUP BY r.classid, r.objid
  )
  SELECT CASE vc.relkind WHEN 'm' THEN 'materialized view' ELSE 'view' END, vn.nspname::TEXT, vc.relname::TEXT, NULL::TEXT, FALSE, f.depth,
         'DROP ' || CASE vc.relkind WHEN 'm' THEN 'MATERIALIZED VIEW ' ELSE 'VIEW ' END || QUOTE_IDENT(vn.nspname) || '.' || QUOTE_IDENT(vc.relname) || ';', NULL::TEXT
    FROM found f JOIN pg_class vc ON vc.oid = f.objid JOIN pg_namespace vn ON vn.oid = vc.relnamespace
   WHERE f.classid = 'pg_class'::regclass
  UNION ALL
  SELECT CASE p.prokind WHEN 'p' THEN 'procedure' ELSE 'function' END, pn.nspname::TEXT, p.proname::TEXT, NULL, FALSE, f.depth,
         'DROP ' || CASE p.prokind WHEN 'p' THEN 'PROCEDURE ' ELSE 'FUNCTION ' END || p.oid::regprocedure::TEXT || ';', NULL
    FROM found f JOIN pg_proc p ON p.oid = f.objid JOIN pg_namespace pn ON pn.oid = p.pronamespace
   WHERE f.classid = 'pg_proc'::regclass
  UNION ALL
  SELECT 'policy', tn.nspname::TEXT, pol.polname::TEXT, tc.relname::TEXT, FALSE, f.depth,
         'DROP POLICY ' || QUOTE_IDENT(pol.polname) || ' ON ' || o.on_table || ';',
         'CREATE POLICY ' || QUOTE_IDENT(pol.polname) || ' ON ' || o.on_table || ' AS ' || CASE WHEN pol.polpermissive THEN 'PERMISSIVE' ELSE 'RESTRICTIVE' END ||
         ' FOR ' || CASE pol.polcmd WHEN 'r' THEN 'SELECT' WHEN 'a' THEN 'INSERT' WHEN 'w' THEN 'UPDATE' WHEN 'd' THEN 'DELETE' ELSE 'ALL' END ||
         ' TO ' || (SELECT STRING_AGG(CASE WHEN x.role = 0 THEN 'PUBLIC' ELSE QUOTE_IDENT(pg_get_userbyid(x.role)) END, ', ' ORDER BY x.ord) FROM UNNEST(pol.polroles) WITH ORDINALITY x(role, ord)) ||
         COALESCE(' USING (' || pg_get_expr(pol.polqual, pol.polrelid) || ')', '') || COALESCE(' WITH CHECK (' || pg_get_expr(pol.polwithcheck, pol.polrelid) || ')', '') || ';' ||
         COALESCE(' COMMENT ON POLICY ' || QUOTE_IDENT(pol.polname) || ' ON ' || o.on_table || ' IS ' || QUOTE_LITERAL(obj_description(pol.oid, 'pg_policy')) || ';', '')
    FROM found f JOIN pg_policy pol ON pol.oid = f.objid JOIN pg_class tc ON tc.oid = pol.polrelid JOIN pg_namespace tn ON tn.oid = tc.relnamespace
    CROSS JOIN LATERAL (SELECT QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) AS on_table) o
   WHERE f.classid = 'pg_policy'::regclass
  UNION ALL
  SELECT 'trigger', tn.nspname::TEXT, tg.tgname::TEXT, tc.relname::TEXT, tc.relkind IN ('v', 'm'), f.depth,
         'DROP TRIGGER ' || QUOTE_IDENT(tg.tgname) || ' ON ' || o.on_table || ';',
         pg_get_triggerdef(tg.oid) || ';' ||
         CASE WHEN tg.tgenabled = 'O' THEN '' ELSE ' ALTER TABLE ' || o.on_table || CASE tg.tgenabled WHEN 'D' THEN ' DISABLE' WHEN 'R' THEN ' ENABLE REPLICA' ELSE ' ENABLE ALWAYS' END || ' TRIGGER ' || QUOTE_IDENT(tg.tgname) || ';' END ||
         COALESCE(' COMMENT ON TRIGGER ' || QUOTE_IDENT(tg.tgname) || ' ON ' || o.on_table || ' IS ' || QUOTE_LITERAL(obj_description(tg.oid, 'pg_trigger')) || ';', '')
    FROM found f JOIN pg_trigger tg ON tg.oid = f.objid AND NOT tg.tgisinternal JOIN pg_class tc ON tc.oid = tg.tgrelid JOIN pg_namespace tn ON tn.oid = tc.relnamespace
    CROSS JOIN LATERAL (SELECT QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) AS on_table) o
   WHERE f.classid = 'pg_trigger'::regclass
  UNION ALL
  SELECT 'rule', tn.nspname::TEXT, rw.rulename::TEXT, tc.relname::TEXT, tc.relkind IN ('v', 'm'), f.depth,
         'DROP RULE ' || QUOTE_IDENT(rw.rulename) || ' ON ' || o.on_table || ';',
         pg_get_ruledef(rw.oid) ||
         CASE WHEN rw.ev_enabled = 'O' THEN '' ELSE ' ALTER TABLE ' || o.on_table || CASE rw.ev_enabled WHEN 'D' THEN ' DISABLE' WHEN 'R' THEN ' ENABLE REPLICA' ELSE ' ENABLE ALWAYS' END || ' RULE ' || QUOTE_IDENT(rw.rulename) || ';' END ||
         COALESCE(' COMMENT ON RULE ' || QUOTE_IDENT(rw.rulename) || ' ON ' || o.on_table || ' IS ' || QUOTE_LITERAL(obj_description(rw.oid, 'pg_rewrite')) || ';', '')
    FROM found f JOIN pg_rewrite rw ON rw.oid = f.objid JOIN pg_class tc ON tc.oid = rw.ev_class JOIN pg_namespace tn ON tn.oid = tc.relnamespace
    CROSS JOIN LATERAL (SELECT QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) AS on_table) o
   WHERE f.classid = 'pg_rewrite'::regclass;

  -- prqual and prattrs are PostgreSQL 15 columns, so the query is only planned where they exist. The catalog is asked
  -- rather than the version, which a test may pin above the server it runs on.
  IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'pg_catalog.pg_publication_rel'::regclass AND attname = 'prqual') THEN
    RETURN QUERY EXECUTE $q$
      SELECT DISTINCT 'publication', tn.nspname::TEXT, pub.pubname::TEXT, tc.relname::TEXT, FALSE, 1,
             'ALTER PUBLICATION ' || QUOTE_IDENT(pub.pubname) || ' DROP TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) || ';',
             'ALTER PUBLICATION ' || QUOTE_IDENT(pub.pubname) || ' ADD TABLE ' || QUOTE_IDENT(tn.nspname) || '.' || QUOTE_IDENT(tc.relname) ||
             COALESCE(' (' || (SELECT STRING_AGG(QUOTE_IDENT(pa.attname), ', ' ORDER BY k.ord)
                                 FROM UNNEST(pr.prattrs::int2[]) WITH ORDINALITY k(attnum, ord)
                                 JOIN pg_attribute pa ON pa.attrelid = tc.oid AND pa.attnum = k.attnum) || ')', '') ||
             COALESCE(' WHERE (' || pg_get_expr(pr.prqual, pr.prrelid) || ')', '') || ';'
        FROM pg_depend d
        JOIN pg_publication_rel pr ON pr.oid = d.objid
        JOIN pg_publication pub ON pub.oid = pr.prpubid
        JOIN pg_class tc ON tc.oid = pr.prrelid
        JOIN pg_namespace tn ON tn.oid = tc.relnamespace
       WHERE d.classid = 'pg_publication_rel'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid = $1 AND d.refobjsubid = $2
    $q$ USING v_Table::OID, v_Column::INT;
  END IF;
END $$;

-- Takes down what reads the columns in temp_columns_coming_off (schema, table, column, "Removed"): each is about to change
-- type, to be dropped and added again, or, removed from the package, to be dropped. Only what the package declares can be put
-- back -- a view or routine by its script, a materialized view or a policy by its declaration -- so when the deploy says what
-- it declares (temp_declared_modules and temp_declared_attachments, staged by SchemaQuench), a reader it does not declare
-- stops the deploy by name first, as SQL Server's schema-bound dependents do. p_RefuseOnly stops there. The catalog describes
-- the rest in full: PutBackColumnReaders puts it back in this transaction, unless it reads a column that is gone.
--
-- "Refuses" is the whole decision. For a removed column: a policy of a declared table does not refuse, because the package
-- decides which policies that table has; nor does a materialized view this deploy drops ("Leaving"). A trigger, rule or
-- publication refuses when no script of the package creates it, since without the column it cannot go back.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."TakeDownColumnReaders"(p_RefuseOnly BOOLEAN, p_WhatIf BOOLEAN)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  undeclared TEXT;
  v_Removed BOOLEAN;
BEGIN
  DROP TABLE IF EXISTS temp_column_readers;
  CREATE TEMPORARY TABLE temp_column_readers AS
    SELECT r."Kind", r."Schema", r."Name", r."OnTable", r."OnView", MAX(r."Depth") AS "Depth", r."DropSql", MAX(r."CreateSql") AS "CreateSql",
           BOOL_OR(c."Removed") AS "Removed", BOOL_OR(NOT c."Removed") AS "Changing", FALSE AS "Refuses", FALSE AS "Leaving",
           STRING_AGG(DISTINCT c."TableSchema" || '.' || c."TableName" || '.' || c."ColumnName", ', ') AS "Columns"
      FROM temp_columns_coming_off c
      CROSS JOIN LATERAL "SchemaSmith"."ColumnReaders"(c."TableSchema", c."TableName", c."ColumnName") r
     GROUP BY r."Kind", r."Schema", r."Name", r."OnTable", r."OnView", r."DropSql";

  IF to_regclass('pg_temp.temp_declared_modules') IS NOT NULL THEN
    UPDATE temp_column_readers r
       SET "Leaving" = r."Kind" = 'materialized view' AND EXISTS (SELECT 1 FROM temp_undeclared_matviews u WHERE u."Schema" = r."Schema" AND u."Name" = r."Name" AND u."Drops");
    UPDATE temp_column_readers r
       SET "Refuses" = CASE
             WHEN r."Kind" IN ('view', 'materialized view', 'function', 'procedure')
               THEN NOT r."Leaving" AND NOT EXISTS (SELECT 1 FROM temp_declared_modules m WHERE m."Schema" = r."Schema" AND m."Name" = r."Name")
             WHEN r."Kind" = 'policy'
               THEN NOT EXISTS (SELECT 1 FROM temp_policies tp WHERE tp."TableSchema" = r."Schema" AND tp."TableName" = r."OnTable" AND tp."Name" = r."Name")
                    AND (r."Changing" OR NOT EXISTS (SELECT 1 FROM temp_tables t WHERE t."Schema" = r."Schema" AND t."Name" = r."OnTable"))
             ELSE r."Removed" AND NOT r."OnView"
                  AND NOT EXISTS (SELECT 1 FROM temp_declared_attachments d
                                   WHERE d."Kind" = r."Kind" AND d."Name" = r."Name" AND (d."Kind" = 'publication' OR (d."Schema" = r."Schema" AND d."OnTable" = r."OnTable")))
             END;

    FOREACH v_Removed IN ARRAY ARRAY[FALSE, TRUE] LOOP
      SELECT STRING_AGG(DISTINCT r."Kind" || ' ' || CASE WHEN r."Kind" = 'publication' THEN r."Name" || ' ' || r."Schema" || '.' || r."OnTable"
                                                         ELSE r."Schema" || '.' || COALESCE(r."OnTable" || '.', '') || r."Name" END, ', ')
        INTO undeclared
        FROM temp_column_readers r
       WHERE r."Refuses" AND CASE WHEN v_Removed THEN r."Removed" ELSE r."Changing" END;
      CONTINUE WHEN undeclared IS NULL;
      IF v_Removed THEN
        RAISE EXCEPTION 'The package no longer has %, and dropping it would also drop what reads it and the package does not declare: %. Drop it in a Before script, or keep it in the package, changed so that it does not read the column.% Nothing was dropped.',
          (SELECT STRING_AGG(DISTINCT r."Columns", ', ') FROM temp_column_readers r WHERE r."Refuses" AND r."Removed"), undeclared,
          CASE WHEN EXISTS (SELECT 1 FROM temp_column_readers r JOIN temp_undeclared_matviews u ON u."Schema" = r."Schema" AND u."Name" = r."Name"
                             WHERE r."Kind" = 'materialized view' AND r."Refuses")
               THEN ' A materialized view this product deployed is also dropped when DropViewsRemovedFromProduct is on.' ELSE '' END;
      ELSE
        RAISE EXCEPTION 'A column change in this package has to drop and re-create what reads the column, and the package does not declare: %. Column(s): %. Declare it in the package so it can be put back, or drop it in a Before script. Nothing was dropped.',
          undeclared, (SELECT STRING_AGG(DISTINCT r."Columns", ', ') FROM temp_column_readers r WHERE r."Refuses" AND r."Changing");
      END IF;
    END LOOP;
  END IF;
  IF p_RefuseOnly THEN RETURN; END IF;

  -- A DROP takes the object's privileges, owner and comments with it, and the script or declaration that re-creates it
  -- does not carry them; nor does it carry a trigger or a rule on a view. They are captured here and put back by
  -- SchemaQuench once the run has re-created the object.
  IF NOT p_WhatIf AND to_regclass('pg_temp.temp_preserved_module_permissions') IS NOT NULL THEN
    INSERT INTO temp_preserved_module_permissions ("ObjectType", "Schema", "Name", "Script")
      SELECT cap."ObjectType", cap."Schema", cap."Name", cap."Script"
        FROM (SELECT CASE dep."Kind" WHEN 'materialized view' THEN 'matview' ELSE dep."Kind" END AS "ObjectType", dep."Schema", dep."Name",
                     COALESCE("SchemaSmith"."CapturePermissions"(dep."Schema", dep."Name", UPPER(dep."Kind" COLLATE "C")), '') ||
                     CASE WHEN dep."Kind" = 'materialized view' OR EXISTS (SELECT 1 FROM temp_declared_modules m WHERE m."Schema" = dep."Schema" AND m."Name" = dep."Name" AND m."Grants") THEN ''
                          ELSE COALESCE("SchemaSmith"."ModuleDefaultPrivilegeChanges"(dep."Schema", dep."Name"), '') END ||
                     COALESCE((SELECT STRING_AGG('DO ' || QUOTE_LITERAL('BEGIN IF NOT EXISTS (SELECT 1 FROM ' ||
                                                 CASE v."Kind" WHEN 'trigger' THEN 'pg_trigger WHERE tgrelid = ' ELSE 'pg_rewrite WHERE ev_class = ' END ||
                                                 QUOTE_LITERAL(QUOTE_IDENT(v."Schema") || '.' || QUOTE_IDENT(v."OnTable")) || '::regclass AND ' ||
                                                 CASE v."Kind" WHEN 'trigger' THEN 'tgname = ' ELSE 'rulename = ' END || QUOTE_LITERAL(v."Name") || ') THEN ' ||
                                                 v."CreateSql" || ' END IF; END') || ';' || CHR(10), '')
                                 FROM temp_column_readers v
                                WHERE v."OnView" AND NOT v."Removed" AND v."Schema" = dep."Schema" AND v."OnTable" = dep."Name" AND dep."Kind" LIKE '%view'), '') AS "Script"
                FROM (SELECT DISTINCT r."Kind", r."Schema", r."Name" FROM temp_column_readers r WHERE r."Kind" IN ('view', 'materialized view', 'function', 'procedure') AND NOT r."Leaving") dep) cap
       WHERE cap."Script" <> '';
  END IF;

  DROP TABLE IF EXISTS temp_column_rebuilds;
  CREATE TEMPORARY TABLE temp_column_rebuilds AS
    SELECT r."Kind", r."Schema", r."OnTable", r."Name",
           CASE r."Kind" WHEN 'publication' THEN r."Name" || ' ' || r."Schema" || '.' || r."OnTable" ELSE r."Schema" || '.' || r."OnTable" || '.' || r."Name" END AS "Label",
           r."DropSql", CASE WHEN NOT r."Removed" THEN r."CreateSql" END AS "CreateSql",
           -- What reads a removed column cannot go back as it was: a policy goes back as declared, the rest by its script.
           NOT r."Removed" OR (r."Kind" = 'policy' AND EXISTS (SELECT 1 FROM temp_policies tp WHERE tp."TableSchema" = r."Schema" AND tp."TableName" = r."OnTable" AND tp."Name" = r."Name")) AS "GoesBack"
      FROM temp_column_readers r
     WHERE r."Kind" IN ('policy', 'trigger', 'rule', 'publication') AND NOT r."OnView"
    UNION ALL
    -- A column added again has none of the grants and comment it had.
    SELECT 'column', c."TableSchema", c."TableName", c."ColumnName", c."TableSchema" || '.' || c."TableName" || '.' || c."ColumnName", NULL,
           COALESCE((SELECT STRING_AGG('GRANT ' || acl.privilege_type || ' (' || QUOTE_IDENT(a.attname) || ') ON TABLE ' || t.qualified || ' TO ' ||
                                       CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE QUOTE_IDENT(pg_get_userbyid(acl.grantee)) END ||
                                       CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';', CHR(10))
                       FROM aclexplode(a.attacl) acl), '') ||
           COALESCE(CHR(10) || 'COMMENT ON COLUMN ' || t.qualified || '.' || QUOTE_IDENT(a.attname) || ' IS ' || QUOTE_LITERAL(col_description(a.attrelid, a.attnum)) || ';', ''), TRUE
      FROM temp_columns_coming_off c
      CROSS JOIN LATERAL (SELECT QUOTE_IDENT(c."TableSchema") || '.' || QUOTE_IDENT(c."TableName") AS qualified) t
      JOIN pg_attribute a ON a.attrelid = to_regclass(t.qualified) AND a.attname = c."ColumnName" AND a.attnum > 0 AND NOT a.attisdropped
     WHERE NOT c."Removed" AND (a.attacl IS NOT NULL OR col_description(a.attrelid, a.attnum) IS NOT NULL);

  SELECT STRING_AGG('RAISE NOTICE ''  Dropping % % - it reads a %'', ' || QUOTE_LITERAL(INITCAP(r."Kind" COLLATE "C")) || ', ' || QUOTE_LITERAL(r."Label") || ', ' ||
                    CASE WHEN r."GoesBack" THEN '''changing column; put back after the column pass''' ELSE '''column this package removes''' END || ';' || CHR(10) ||
                    r."DropSql" || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' || QUOTE_LITERAL(r."Kind") || ', ' ||
                    QUOTE_LITERAL(r."Label") || ', ''dropped'');', CHR(10) ORDER BY r."Kind", r."Label")
    INTO sql_script
    FROM temp_column_rebuilds r
   WHERE r."DropSql" IS NOT NULL;
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  -- DatabaseQuench tells from the 'dropped' audit row which scripts to run again.
  SELECT STRING_AGG('RAISE NOTICE ''  Dropping % %'', ' || QUOTE_LITERAL(INITCAP(r."Kind" COLLATE "C")) || ', ' || QUOTE_LITERAL(r."Schema" || '.' || r."Name") || ';' || CHR(10) ||
                    r."DropSql" || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' ||
                    CASE r."Kind" WHEN 'materialized view' THEN '''materializedView''' ELSE QUOTE_LITERAL(r."Kind") END || ', ' ||
                    QUOTE_LITERAL(r."Schema" || '.' || r."Name") || ', ''dropped'');', CHR(10) ORDER BY r."Depth" DESC, r."Schema", r."Name")
    INTO sql_script
    FROM temp_column_readers r
   WHERE r."Kind" IN ('view', 'materialized view', 'function', 'procedure');
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
END $$;

-- Puts back what TakeDownColumnReaders took down and the catalog described, once the columns are there again. A policy goes
-- back as the package declares it, or else as it was: when neither is accepted the step fails and its transaction undoes the
-- column change, so no deploy leaves a table without its policy.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."PutBackColumnReaders"(p_WhatIf BOOLEAN)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT = '';
  lost RECORD;
  v_Refusal TEXT;
BEGIN
  IF to_regclass('pg_temp.temp_column_rebuilds') IS NULL THEN RETURN; END IF;

  -- A column that only changed type still has its own.
  DELETE FROM temp_column_rebuilds r
   USING pg_attribute a
   WHERE r."Kind" = 'column' AND a.attrelid = to_regclass(QUOTE_IDENT(r."Schema") || '.' || QUOTE_IDENT(r."OnTable")) AND a.attname = r."Name" AND NOT a.attisdropped
     AND (a.attacl IS NOT NULL OR col_description(a.attrelid, a.attnum) IS NOT NULL);
  SELECT STRING_AGG(r."CreateSql", CHR(10)) INTO sql_script FROM temp_column_rebuilds r WHERE r."Kind" = 'column';
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);

  IF p_WhatIf THEN
    SELECT STRING_AGG(r."CreateSql", CHR(10) ORDER BY r."Label") INTO sql_script FROM temp_column_rebuilds r WHERE r."Kind" = 'policy' AND r."GoesBack";
    CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, TRUE);
  ELSE
    FOR lost IN
      SELECT r."Label", r."CreateSql", "SchemaSmith"."DeclaredPolicyStatement"(TO_JSONB(tp)) AS "Declared"
        FROM temp_column_rebuilds r
        LEFT JOIN temp_policies tp ON tp."TableSchema" = r."Schema" AND tp."TableName" = r."OnTable" AND tp."Name" = r."Name"
       WHERE r."Kind" = 'policy' AND r."GoesBack" ORDER BY r."Label"
    LOOP
      BEGIN
        EXECUTE COALESCE(lost."Declared", lost."CreateSql");
      EXCEPTION WHEN OTHERS THEN
        v_Refusal := SQLERRM;
        BEGIN
          IF lost."CreateSql" IS NULL THEN RAISE EXCEPTION '%', v_Refusal; END IF;
          EXECUTE lost."CreateSql";
        EXCEPTION WHEN OTHERS THEN
          RAISE EXCEPTION 'Row-level security policy % reads a column this package changes, and PostgreSQL does not accept it afterwards: %. The column change was undone, so the policy is still in force.', lost."Label", v_Refusal;
        END;
      END;
      RAISE NOTICE '  Creating Policy % again', lost."Label";
      INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), 'policy', lost."Label", 'created');
    END LOOP;
  END IF;

  SELECT STRING_AGG('RAISE NOTICE ''  Creating % % again'', ' || QUOTE_LITERAL(INITCAP(r."Kind" COLLATE "C")) || ', ' || QUOTE_LITERAL(r."Label") || ';' || CHR(10) ||
                    r."CreateSql" || CHR(10) ||
                    'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ' || QUOTE_LITERAL(r."Kind") || ', ' ||
                    QUOTE_LITERAL(r."Label") || ', ''created'');', CHR(10) ORDER BY r."Kind", r."Label")
    INTO sql_script
    FROM temp_column_rebuilds r
   WHERE r."Kind" IN ('trigger', 'rule', 'publication') AND r."GoesBack";
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  DROP TABLE temp_column_rebuilds;
END $$;
