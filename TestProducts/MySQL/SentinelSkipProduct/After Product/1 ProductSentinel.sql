-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

-- Raised behind {{ServerMajorVersion}}: left unresolved, the token is a syntax error and the run fails instead.
SET @ss_server_major = {{ServerMajorVersion}};

SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY';
