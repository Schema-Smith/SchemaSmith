-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- One row per object script the deploy applied: the hash of the script text it ran and the hash of the engine's
-- own rendering of the module afterwards. A script runs again only when either changed.
EXEC SchemaSmith.BootstrapTableQuench @TableDefinitions = '{{TableDef}}'

-- Whose stamp it is, compared exactly: products or templates the database reads as one overwrote each other's stamps, and
-- their object scripts ran on every deploy.
IF EXISTS (SELECT 1 FROM sys.columns c
           WHERE c.object_id = OBJECT_ID(N'SchemaSmith.ScriptStamp')
             AND c.name IN (N'ProductName', N'TemplateName') AND c.collation_name <> N'Latin1_General_BIN2')
BEGIN
    IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'SchemaSmith.ScriptStamp') AND name = N'PK_ScriptStamp')
        ALTER TABLE SchemaSmith.ScriptStamp DROP CONSTRAINT [PK_ScriptStamp];
    ALTER TABLE SchemaSmith.ScriptStamp ALTER COLUMN [ProductName] NVARCHAR(100) COLLATE Latin1_General_BIN2 NOT NULL;
    ALTER TABLE SchemaSmith.ScriptStamp ALTER COLUMN [TemplateName] NVARCHAR(256) COLLATE Latin1_General_BIN2 NOT NULL;
    ALTER TABLE SchemaSmith.ScriptStamp ADD CONSTRAINT [PK_ScriptStamp]
        PRIMARY KEY CLUSTERED ([ProductName], [TemplateName], [PathHash]);
END
