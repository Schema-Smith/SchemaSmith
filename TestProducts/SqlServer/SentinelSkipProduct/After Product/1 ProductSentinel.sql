-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

-- Raised behind {{ServerMajorVersion}}: left unresolved, the token is a syntax error and the run fails instead.
IF {{ServerMajorVersion}} > 0
    RAISERROR('SCHEMASMITH: SHOULD NOT APPLY', 16, 1);
