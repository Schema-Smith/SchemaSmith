-- Run as an admin in each tenant, after the kindle has created SchemaSmith's run-once record and deployment record.
-- The run-once and deployment records, plus read-only on the status messages a deploy reports progress through.
GRANT SELECT, INSERT, DELETE ON SchemaSmith_CompletedMigrationScripts TO 'datafix_user'@'%';
GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith_DeploymentHistory TO 'datafix_user'@'%';
GRANT SELECT ON SchemaSmith_StatusMessages TO 'datafix_user'@'%';
