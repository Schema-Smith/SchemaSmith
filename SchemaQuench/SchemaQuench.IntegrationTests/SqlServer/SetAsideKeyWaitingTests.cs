// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class SetAsideKeyWaitingTests : SetAsideKeyWaitingSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "SetAsideKeyWaitingProduct";

    protected override string ProductTableJson(string table) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string ProductTableFileName(string table) => $"dbo.{table}.json";
    protected override string CreateParentAndChild =>
        $"CREATE TABLE dbo.{ParentTable} (Id INT NOT NULL PRIMARY KEY); CREATE TABLE dbo.{ChildTable} (Id INT NOT NULL, ParentId INT NULL);";
    protected override string DropParentAndChild => $"DROP TABLE IF EXISTS dbo.{ChildTable}; DROP TABLE IF EXISTS dbo.{ParentTable};";
    protected override string PlantRecord => $@"INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable],
            [ChildColumnNames], [ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared])
        VALUES ('dbo', '{ChildTable}', '{KeyName}', 'dbo', '{ParentTable}', '<c i=""1"">ParentId</c>', '<c i=""1"">Id</c>', 'NO ACTION', 'NO ACTION', 1, 1, 0)";
    protected override string DeleteRecord => $"DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{KeyName}'";
    protected override string HoldLock => "EXEC sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Shared', @LockOwner = 'Session'";
    protected override string LockIsFree => "SELECT APPLOCK_TEST('public', N'SchemaSmith_RebuildSetAside', 'Exclusive', 'Session')";
    protected override string KeyCount => $"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{KeyName}'";
}
