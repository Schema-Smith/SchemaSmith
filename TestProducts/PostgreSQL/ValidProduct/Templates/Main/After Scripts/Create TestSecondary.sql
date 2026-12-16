-- Copyright (c) SchemaSmith, LLC. All rights reserved.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- An after-script can run CREATE DATABASE, which PostgreSQL refuses inside a transaction. The name follows the
-- SecondaryDB token, which a test run makes unique; PostgreSQL has no CREATE DATABASE IF NOT EXISTS, so the drop keeps
-- the script re-runnable. A session can still be found on it (seen once on a shared server, its owner unknown), and
-- DROP DATABASE refuses then; WITH (FORCE) is 13+, so the sessions are ended first.
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{{SecondaryDB}}-after' AND pid <> pg_backend_pid();
DROP DATABASE IF EXISTS "{{SecondaryDB}}-after";
CREATE DATABASE "{{SecondaryDB}}-after";
