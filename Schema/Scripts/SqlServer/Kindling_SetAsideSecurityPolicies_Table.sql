-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Table definition lives in the sibling Kindling_SetAsideSecurityPolicies.json resource.
-- The security policies a deploy has off for its column changes where it cannot do so in a transaction (the template has
-- a memory-optimized table), so the next deploy creates again what a stopped one left off.

EXEC SchemaSmith.BootstrapTableQuench @TableDefinitions = '{{TableDef}}'
