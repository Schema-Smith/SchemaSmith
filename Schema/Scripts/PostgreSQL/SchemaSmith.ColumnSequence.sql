-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- The sequence behind a column. A serial column that became an identity owns two, and pg_get_serial_sequence answers with
-- the old one, which nothing uses any more. p_Kind 'i' asks for the identity's own, or the owned one where the column is
-- no identity; 'a' asks for the owned one only. NULL when there is none, or no such column.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ColumnSequence"(p_Schema TEXT, p_Table TEXT, p_Column TEXT, p_Kind TEXT) RETURNS REGCLASS
    LANGUAGE sql STABLE
AS $$
  SELECT s.oid::REGCLASS
    FROM pg_catalog.pg_attribute a
    JOIN pg_catalog.pg_depend d ON d.refclassid = 'pg_catalog.pg_class'::REGCLASS AND d.refobjid = a.attrelid AND d.refobjsubid = a.attnum
                               AND d.classid = 'pg_catalog.pg_class'::REGCLASS AND d.objsubid = 0
    JOIN pg_catalog.pg_class s ON s.oid = d.objid AND s.relkind = 'S'
   WHERE a.attrelid = TO_REGCLASS(QUOTE_IDENT(p_Schema) || '.' || QUOTE_IDENT(p_Table)) AND a.attname = p_Column AND NOT a.attisdropped
     AND (d.deptype = 'a' OR (d.deptype = 'i' AND p_Kind = 'i'))
   ORDER BY (d.deptype = 'i') DESC, s.oid
   LIMIT 1
$$;
