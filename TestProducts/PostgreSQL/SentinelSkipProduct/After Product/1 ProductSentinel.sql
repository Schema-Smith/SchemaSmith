-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

-- Raised behind {{ServerMajorVersion}}: left unresolved, the token is a syntax error and the run fails instead.
DO $$
BEGIN
  IF {{ServerMajorVersion}} > 0 THEN
    RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY';
  END IF;
END $$ LANGUAGE plpgsql;
