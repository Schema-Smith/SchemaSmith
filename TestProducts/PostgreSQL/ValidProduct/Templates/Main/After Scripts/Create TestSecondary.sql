-- Copyright (c) SchemaSmith, LLC. All rights reserved.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- An after-script can run CREATE DATABASE, which PostgreSQL refuses inside a transaction. The name follows the
-- SecondaryDB token, which a test run makes unique, so no other connection to a shared server holds it when the drop
-- runs; PostgreSQL has no CREATE DATABASE IF NOT EXISTS, so the drop keeps the script re-runnable.
DROP DATABASE IF EXISTS "{{SecondaryDB}}-after";
CREATE DATABASE "{{SecondaryDB}}-after";
