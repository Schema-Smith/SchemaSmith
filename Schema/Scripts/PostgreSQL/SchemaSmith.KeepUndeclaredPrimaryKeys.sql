-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- A primary key a table's declaration leaves out is kept, with a warning: it leaves temp_existing_indexes, which every drop by
-- absence reads. A table that declares another primary key, or an index under the key's own name, has said what it wants. Only
-- a key the run would otherwise drop is named: one the product owns, or any under DropUnknownIndexes.
CREATE OR REPLACE PROCEDURE "SchemaSmith"."KeepUndeclaredPrimaryKeys"(p_DropUnknownIndexes BOOLEAN)
LANGUAGE plpgsql
SET jit = 'off'
AS $$
DECLARE
  v_Kept RECORD;
BEGIN
  FOR v_Kept IN
    DELETE FROM temp_existing_indexes ei
     WHERE ei."PrimaryKey"
       AND NOT EXISTS (SELECT 1 FROM temp_indexes i
                        WHERE i."TableSchema" = ei."TableSchema" AND i."TableName" = ei."TableName"
                          AND (COALESCE(i."PrimaryKey", FALSE) OR i."Name" = ei."IndexName"))
       -- A partition's key belongs to its parent's.
       AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_inherits ih
                         JOIN pg_catalog.pg_class ic ON ic.oid = ih.inhrelid
                         JOIN pg_catalog.pg_namespace n ON n.oid = ic.relnamespace
                        WHERE n.nspname = ei."TableSchema" AND ic.relname = ei."IndexName")
    RETURNING ei."TableSchema", ei."TableName", ei."IndexName"
  LOOP
    IF p_DropUnknownIndexes
       OR EXISTS (SELECT 1 FROM temp_product_ownership tp
                   WHERE tp."Schema" = v_Kept."TableSchema" AND tp."TableName" = v_Kept."TableName" AND tp."IndexName" = v_Kept."IndexName") THEN
      RAISE WARNING '  WARNING: Kept primary key %.%.%: the package does not declare it. An entry in Indexes with "PrimaryKey": true declares it; to remove it, drop it in a script',
        v_Kept."TableSchema", v_Kept."TableName", v_Kept."IndexName";
    END IF;
  END LOOP;
END $$;
