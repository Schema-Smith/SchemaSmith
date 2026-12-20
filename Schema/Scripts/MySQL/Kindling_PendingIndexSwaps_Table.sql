-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- The indexes the modified-tables step leaves for the indexes step to replace in one statement, kept here rather
-- than in the session so that a run resumed between the two steps still replaces them.
CALL SchemaSmith_BootstrapTableQuench('{{TableDef}}');
