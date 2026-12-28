// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>MySQL and MariaDB, whose locks have no shared mode: each deploy holds one named after its own session, and its records name that session.</summary>
public abstract class SetAsideKeyWaitingMySqlFamilyTests : SetAsideKeyWaitingSharedTests
{
    protected override string ProductName => "SetAsideKeyWaitingProduct";

    protected override string ProductTableJson(string table) => $$"""
        { "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;
    protected override string ProductTableFileName(string table) => $"{table}.json";
    protected override string CreateParentAndChild =>
        $"CREATE TABLE {ParentTable} (id INT NOT NULL PRIMARY KEY); CREATE TABLE {ChildTable} (id INT NOT NULL, parent_id INT NULL)";
    protected override string DropParentAndChild => $"DROP TABLE IF EXISTS {ChildTable}; DROP TABLE IF EXISTS {ParentTable}";
    protected override string PlantRecord => $"""
        INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, SessionId)
        VALUES (DATABASE(), '{ChildTable}', '{KeyName}', DATABASE(), '{ParentTable}', '["parent_id"]', '["id"]', 'RESTRICT', 'RESTRICT', 0, CONNECTION_ID())
        """;
    protected override string DeleteRecord => $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE KeyName = '{KeyName}'";
    protected override string HoldLock => "DO GET_LOCK(CONCAT('ss_rbrun_', CONNECTION_ID()), 0)";
    protected override string LockIsFree =>
        "SELECT CASE WHEN EXISTS (SELECT 1 FROM information_schema.PROCESSLIST WHERE DB = DATABASE() AND IS_USED_LOCK(CONCAT('ss_rbrun_', ID)) IS NOT NULL) THEN 0 ELSE 1 END";
    protected override string KeyCount => $"SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = '{KeyName}'";
}
