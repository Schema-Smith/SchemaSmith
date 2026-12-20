-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Table definition lives in the sibling Kindling_PendingIndexSwaps.json resource.
-- The changed unique indexes the modified-tables step leaves for the indexes step to replace in one transaction, kept
-- here so a deploy resumed at the indexes step still replaces them. A preview's rows carry its session and are removed
-- when it ends; a deployment's rows carry 0 and are removed once it has replaced them.

EXEC SchemaSmith.BootstrapTableQuench @TableDefinitions = '{{TableDef}}'
