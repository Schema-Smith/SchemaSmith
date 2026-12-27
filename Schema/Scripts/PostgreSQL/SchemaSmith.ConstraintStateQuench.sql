-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

-- The enforcement and validation state of every declared foreign key and check constraint, converged once the
-- constraint exists. On a foreign key, Enforced false stops enforcement (ALTER CONSTRAINT ... NOT ENFORCED, PostgreSQL
-- 18) and Enforced true over a NOT ENFORCED key enforces it, which checks the existing rows; PostgreSQL cannot alter a
-- CHECK constraint's enforceability, so for a check that is create-time state and ModifiedTableQuench converges it by
-- drop and re-create, as it does NoInherit. Validated true over a constraint created NOT VALID validates it (VALIDATE
-- CONSTRAINT), which fails when rows violate it -- the engine reporting the truth. Validated false over a validated
-- constraint changes nothing: PostgreSQL cannot un-validate. An omitted attribute leaves the live state alone, so a
-- package written before the attributes existed never validates a constraint created NOT VALID nor enforces one made
-- NOT ENFORCED by hand; a package converges what it declares. The exception is a constraint a deploy added NOT VALID itself
-- and did not get validated (NotePendingValidation): that deploy is not finished, so it is validated here. Below 18, NOT ENFORCED follows UnsupportedFeaturePolicy: 'fail' aborts naming
-- the constraints, 'warn' records a downgraded manifest row per constraint and leaves it enforced.
-- OnlineApply (OFF, PREFER, REQUIRE; a table's own value over it): on an existing table a validation runs after this
-- procedure (DeferOnlineWork), alone, so it scans under VALIDATE's own weaker lock rather than inside this transaction.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ConstraintStateQuench"(p_WhatIf BOOLEAN, p_OnlineApply TEXT = 'OFF')
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
DECLARE
  sql_script TEXT;
  v_pg18 BOOLEAN := "SchemaSmith"."ServerVersionNum"() >= 18;
BEGIN
  RAISE NOTICE 'Converge constraint enforcement and validation';
  -- A note is kept only while the constraint it names is there and NOT VALID.
  IF NOT p_WhatIf THEN
    DELETE FROM "SchemaSmith"."ExpressionMap" m
     WHERE m."ObjectKind" = 'CONSTRAINT' AND m."Slot" = 'validation'
       AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con
                        WHERE con.conrelid = to_regclass("SchemaSmith"."QuoteName"(m."ObjectSchema") || '.' || "SchemaSmith"."QuoteName"(m."ObjectTable"))
                          AND con.conname = m."ObjectName" AND NOT con.convalidated);
  END IF;
  DROP TABLE IF EXISTS temp_constraint_states;
  CREATE TEMPORARY TABLE temp_constraint_states AS
    SELECT d."ObjectType", d."TableSchema", d."TableName", d."Name",
           COALESCE(d."EnforcedDeclared", "SchemaSmith"."ConstraintEnforced"(con.oid)) AS "Enforced",
           COALESCE(d."ValidatedDeclared",
                    con.convalidated
                    OR (EXISTS (SELECT 1 FROM "SchemaSmith"."ExpressionMap" m
                                 WHERE m."ObjectSchema" = d."TableSchema" AND m."ObjectTable" = d."TableName" AND m."ObjectKind" = 'CONSTRAINT'
                                   AND m."ObjectName" = d."Name" AND m."Slot" = 'validation')
                        -- Added by this run, its validation queued already.
                        AND NOT "SchemaSmith"."OnlineWorkQueued"('ALTER TABLE ' || "SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."TableName") ||
                                                                 ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(d."Name") || ';'))) AS "Validated",
           "SchemaSmith"."ConstraintEnforced"(con.oid) AS "LiveEnforced",
           con.convalidated AS "LiveValidated"
      FROM (SELECT 'constraint' AS "ObjectType", "TableSchema", "TableName", "Name", "EnforcedDeclared", "ValidatedDeclared" FROM temp_checks
            UNION ALL
            -- A check written on a column has no state attributes of its own.
            SELECT 'constraint', c."TableSchema", c."TableName", ('CK_' || c."TableName" || '_' || c."Name")::NAME::TEXT, NULL::BOOLEAN, NULL::BOOLEAN
              FROM temp_columns c
             WHERE NULLIF(c."CheckExpression", '') IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM temp_checks tc WHERE tc."TableSchema" = c."TableSchema" AND tc."TableName" = c."TableName" AND tc."Name" = ('CK_' || c."TableName" || '_' || c."Name")::NAME::TEXT)
            UNION ALL
            SELECT 'foreignKey', "TableSchema", "TableName", "Name", "EnforcedDeclared", "ValidatedDeclared" FROM temp_fks) d
      JOIN pg_catalog.pg_constraint con
        ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(d."TableSchema") || '.' || "SchemaSmith"."QuoteName"(d."TableName"))
       AND con.conname = d."Name"
       AND con.contype IN ('c', 'f');
  -- Declared NOT VALID, it is as the package wants it.
  IF NOT p_WhatIf THEN
    DELETE FROM "SchemaSmith"."ExpressionMap" m
     USING temp_constraint_states s
     WHERE NOT s."Validated" AND NOT s."LiveValidated" AND m."ObjectKind" = 'CONSTRAINT' AND m."Slot" = 'validation'
       AND m."ObjectSchema" = s."TableSchema" AND m."ObjectTable" = s."TableName" AND m."ObjectName" = s."Name"
       AND NOT "SchemaSmith"."OnlineWorkQueued"('ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                                                ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ';');
  END IF;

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
                  'RAISE NOTICE ''  Not enforcing %.%.%'', ''' || REPLACE((s."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                  'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ' NOT ENFORCED;'
                WHEN s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced" THEN
                  'RAISE NOTICE ''  Enforcing %.%.%'', ''' || REPLACE((s."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                  'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") || ' ALTER CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ' ENFORCED;'
                WHEN v."Online" AND NOT p_WhatIf THEN
                  'RAISE NOTICE ''  Validating %.%.% (online, after this pass)'', ''' || REPLACE((s."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."Name")::TEXT, '''', '''''') || ''';' || CHR(10) ||
                  'CALL "SchemaSmith"."DeferOnlineWork"(' || quote_literal('Validating constraint ' || s."TableSchema" || '.' || s."TableName" || '.' || s."Name") || ', ' ||
                  quote_literal(v."Validate") || ', NULL, ' || quote_literal(v."Audit") || ');'
                ELSE
                  'RAISE NOTICE ''  Validating %.%.%'', ''' || REPLACE((s."TableSchema")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."TableName")::TEXT, '''', '''''') || ''', ''' || REPLACE((s."Name" || CASE WHEN v."Online" THEN ' (online, after this pass)' ELSE '' END)::TEXT, '''', '''''') || ''';' || CHR(10) ||
                  v."Validate"
           END ||
           CASE WHEN v."Online" AND NOT p_WhatIf THEN ''
                WHEN v."Online" THEN CHR(10) || v."Audit"
                ELSE CHR(10) || 'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType") VALUES (pg_backend_pid(), ''' || REPLACE((s."ObjectType")::TEXT, '''', '''''') || ''', ''' ||
                     REPLACE((s."TableSchema" || '.' || s."TableName" || '.' || s."Name")::TEXT, '''', '''''') || ''', ''modified'');' END, CHR(10))
    INTO sql_script
    FROM temp_constraint_states s
    -- Only the validation arm is deferred; enforcing or not enforcing a key changes no rows' lock.
    CROSS JOIN LATERAL (SELECT NOT ((s."ObjectType" = 'foreignKey' AND NOT s."Enforced" AND s."LiveEnforced" AND v_pg18)
                                    OR (s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced"))
                               AND "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, s."TableSchema", s."TableName", 'check') = 'online' AS "Online",
                               'ALTER TABLE ' || "SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName") ||
                               ' VALIDATE CONSTRAINT ' || "SchemaSmith"."QuoteName"(s."Name") || ';' AS "Validate",
                               'INSERT INTO "SchemaSmith"."ChangeAudit" ("SessionId", "ObjectType", "ObjectName", "ActionType", "Mode") VALUES (pg_backend_pid(), ''' || REPLACE((s."ObjectType")::TEXT, '''', '''''') || ''', ''' ||
                               REPLACE((s."TableSchema" || '.' || s."TableName" || '.' || s."Name")::TEXT, '''', '''''') || ''', ''modified'', ''online'');' ||
                               CHR(10) || "SchemaSmith"."ForgetPendingValidation"(s."TableSchema", s."TableName", s."Name") AS "Audit") v
    WHERE (s."ObjectType" = 'foreignKey' AND NOT s."Enforced" AND s."LiveEnforced" AND v_pg18)
       OR (s."ObjectType" = 'foreignKey' AND s."Enforced" AND NOT s."LiveEnforced")
       OR (s."Enforced" AND s."Validated" AND s."LiveEnforced" AND NOT s."LiveValidated");
  CALL "SchemaSmith"."ExecuteOrDebug"(sql_script, p_WhatIf);
  IF p_WhatIf THEN
    CALL "SchemaSmith"."RecordWouldChanges"(sql_script);
  ELSE
    -- Validated by now, a constraint is done with its note: one someone leaves NOT VALID from here on is theirs.
    DELETE FROM "SchemaSmith"."ExpressionMap" m
     USING temp_constraint_states s, pg_catalog.pg_constraint con
     WHERE m."ObjectKind" = 'CONSTRAINT' AND m."Slot" = 'validation'
       AND m."ObjectSchema" = s."TableSchema" AND m."ObjectTable" = s."TableName" AND m."ObjectName" = s."Name"
       AND con.conrelid = to_regclass("SchemaSmith"."QuoteName"(s."TableSchema") || '.' || "SchemaSmith"."QuoteName"(s."TableName"))
       AND con.conname = s."Name" AND con.convalidated;
  END IF;

  DROP TABLE IF EXISTS temp_constraint_states;
END $$;
