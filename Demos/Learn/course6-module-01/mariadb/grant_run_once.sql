-- Run as an admin in each tenant, after the kindle has created SchemaSmith's run-once record and deployment record.
-- SELECT, INSERT and UPDATE come with the tenant-wide grant course6-setup made; DELETE is the one to add.
GRANT DELETE ON SchemaSmith_CompletedMigrationScripts TO 'datafix_user'@'%';
GRANT DELETE ON SchemaSmith_DeploymentHistory TO 'datafix_user'@'%';
