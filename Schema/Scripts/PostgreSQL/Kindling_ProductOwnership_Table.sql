-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Table definition lives in the sibling Kindling_ProductOwnership.json resource.
-- ForgeKindler substitutes the JSON body into this script's TableDef token before execution.
-- BootstrapTableQuench has zero SchemaSmith_* dependencies, so this script runs early
-- in the kindling pipeline (right after the BootstrapTableQuench proc itself is created).

CALL "SchemaSmith"."BootstrapTableQuench"(p_TableDefinitions := '{{TableDef}}');

-- This table has no primary key, and PostgreSQL refuses a DELETE or UPDATE on such a table once a publication (FOR ALL
-- TABLES takes in this schema too) publishes them, unless its replica identity is set. Only the owner may set it, so
-- another account passes over it.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = 'SchemaSmith' AND c.relname = 'ProductOwnership' AND c.relkind = 'r'
                AND c.relreplident = 'd' AND pg_catalog.pg_has_role(c.relowner, 'USAGE')) THEN
    ALTER TABLE "SchemaSmith"."ProductOwnership" REPLICA IDENTITY FULL;
  END IF;
END $$;
