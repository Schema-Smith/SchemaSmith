-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Fills temp_fk_to_replace with the declared foreign keys whose live definition differs. ForeignKeyQuench replaces them;
-- SetAsideForeignKeysForDelivery takes them off before the table data.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."ChangedForeignKeys"(p_WhatIf BOOLEAN, p_OnlineApply TEXT)
    LANGUAGE plpgsql
  SET jit = 'off'
AS $$
BEGIN
  DROP TABLE IF EXISTS pg_temp.temp_fk_to_replace;
  CREATE TEMPORARY TABLE temp_fk_to_replace AS
    SELECT fk."TableSchema", fk."TableName", fk."Name",
           -- Online needs a validation to defer, as the add below does: a key declared not validated or not enforced is not.
           "SchemaSmith"."OnlineApplyForm"(p_OnlineApply, fk."TableSchema", fk."TableName", 'foreignKey') IS NOT DISTINCT FROM 'online'
             AND COALESCE(fk."ValidatedDeclared", TRUE) AND COALESCE(fk."Enforced", TRUE) AS "Online",
           'ss_swapf_' || LEFT(md5(fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name"), 16) AS "Scratch",
           obj_description(con.oid, 'pg_constraint') AS "Comment",
           fk."Columns", fk."RelatedTableSchema", fk."RelatedTable", fk."RelatedColumns", fk."MatchType", fk."DeleteAction",
           fk."SetNullColumns", fk."UpdateAction", fk."Deferrable", fk."InitiallyDeferred"
      FROM temp_fks fk
      JOIN pg_catalog.pg_constraint con ON con.conrelid = to_regclass("SchemaSmith"."QuoteName"(fk."TableSchema") || '.' || "SchemaSmith"."QuoteName"(fk."TableName"))
                                       AND con.contype = 'f' AND con.conname = fk."Name" AND con.conparentid = 0
      JOIN pg_catalog.pg_class frel ON frel.oid = con.confrelid
      JOIN pg_catalog.pg_namespace fnsp ON fnsp.oid = frel.relnamespace
      CROSS JOIN LATERAL (SELECT (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                                    FROM pg_attribute a
                                    CROSS JOIN LATERAL UNNEST(con.conkey) WITH ORDINALITY AS u(element, idx)
                                   WHERE a.attrelid = con.conrelid AND a.attnum = element) AS "Columns",
                                 (SELECT STRING_AGG(a.attname, ',' ORDER BY idx)
                                    FROM pg_attribute a
                                    CROSS JOIN LATERAL UNNEST(con.confkey) WITH ORDINALITY AS u(element, idx)
                                   WHERE a.attrelid = frel.oid AND a.attnum = element) AS "RelatedColumns",
                                 CASE con.confdeltype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "DeleteAction",
                                 CASE con.confupdtype WHEN 'a' THEN '' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'r' THEN 'RESTRICT' WHEN 'd' THEN 'SET DEFAULT' END AS "UpdateAction",
                                 "SchemaSmith"."ForeignKeySetNullColumns"(con.oid) AS "SetNullColumns",
                                 CASE con.confmatchtype WHEN 'f' THEN 'FULL' WHEN 'p' THEN 'PARTIAL' ELSE 'SIMPLE' END AS "MatchType") ek
     -- The comparison ModifiedTableQuench's foreign key passes make.
     WHERE NOT (ek."Columns" = "SchemaSmith"."BareColumnList"(fk."Columns")
                AND fnsp.nspname = fk."RelatedTableSchema"
                AND frel.relname = fk."RelatedTable"
                AND ek."RelatedColumns" = "SchemaSmith"."BareColumnList"(fk."RelatedColumns")
                AND ek."DeleteAction" = fk."DeleteAction"
                AND ek."UpdateAction" = fk."UpdateAction"
                AND COALESCE(ek."SetNullColumns", '') = COALESCE("SchemaSmith"."BareColumnList"(fk."SetNullColumns"), '')
                AND ek."MatchType" = COALESCE(NULLIF(UPPER(fk."MatchType" COLLATE "C"), ''), 'SIMPLE'))
       -- Under WhatIf a key taken off for the table data is still here, and the add pass previews it.
       AND NOT (p_WhatIf AND EXISTS (SELECT 1 FROM "SchemaSmith"."ChangeAudit" a
                                      WHERE a."SessionId" = pg_backend_pid() AND a."ObjectType" = 'foreignKey' AND a."ActionType" = 'wouldDrop' AND a."Detail" = 'forTableData'
                                        AND a."ObjectName" = fk."TableSchema" || '.' || fk."TableName" || '.' || fk."Name"));
END
$$;
