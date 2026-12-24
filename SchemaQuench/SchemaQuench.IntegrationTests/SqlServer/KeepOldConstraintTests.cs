// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintTests : KeepOldConstraintSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "KeepOldConstraintProduct";

    protected override int ForeignKeyTests => base.ForeignKeyTests + 1;
    protected override string PreviewedReplace => $"{Check} in one transaction";
    protected override string TableIdentityJson(string name) => $"\"Schema\": \"[dbo]\", \"Name\": \"[{name}]\"";
    protected override string RelatedTableJson(string name) => $"\"RelatedTableSchema\": \"[dbo]\", \"RelatedTable\": \"[{name}]\"";
    protected override string Qualified(string name) => $"[{MainDb}].[dbo].[{name}]";

    protected override string Audited(string table, string name) => $"[dbo].[{table}].[{name}]";
    // DROP TABLE IF EXISTS arrives in SQL Server 2016; the floor is 2008 R2.
    protected override string DropTableSql(string name) => $"IF OBJECT_ID(N'{Qualified(name)}', N'U') IS NOT NULL DROP TABLE {Qualified(name)}";
    protected override long CheckCount(string table, string check) =>
        Count($"SELECT COUNT(*) FROM [{MainDb}].sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'{Qualified(table)}') AND [name] = '{check}'");
    protected override long IndexCount(string table, string index) =>
        Count($"SELECT COUNT(*) FROM [{MainDb}].sys.indexes WHERE [object_id] = OBJECT_ID(N'{Qualified(table)}') AND [name] = '{index}'");
    protected override long KeyIsValidated(string table, string key) =>
        Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('dbo.{table}') AND name = '{key}' AND is_not_trusted = 0");
    protected override long KeysSetAside() => Count("SELECT COUNT(*) FROM SchemaSmith.RebuildSetAsideForeignKeys");
    // An option the package leaves out is kept from the key it replaces, taken off for the rows or not.
    [Test]
    public void AChangedForeignKeyTakenOffForTheRows_KeepsNotForReplication()
    {
        ADeployedKeyAndAParentRow();
        Exec($"ALTER TABLE dbo.{Child} DROP CONSTRAINT {Key}; ALTER TABLE dbo.{Child} ADD CONSTRAINT {Key} FOREIGN KEY (pid) REFERENCES dbo.{Parent} (id) NOT FOR REPLICATION;");
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 50 } ]");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{Key}' AND is_not_for_replication = 1"), Is.EqualTo(1));
        Assert.That(RefusesChild(90, 1), Is.True, "the declared key is in force");
    }

    protected override string ReAddKeyUnvalidatedSql() =>
        $"ALTER TABLE dbo.{Child} DROP CONSTRAINT {Key}; ALTER TABLE dbo.{Child} WITH NOCHECK ADD CONSTRAINT {Key} FOREIGN KEY (pid) REFERENCES dbo.{Parent} (id);";
    protected override void LeaveKeyTakenOffByAStoppedDeploy() => Exec($"""
        INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames,
                                                            DeleteAction, UpdateAction, NotForReplication, WasTrusted, WasEnabled, Declared, ForDelivery)
          VALUES ('dbo', '{Child}', '{Key}', 'dbo', '{Parent}', '<c i="1">pid</c>', '<c i="1">id</c>', 'NO ACTION', 'NO ACTION', 0, 1, 1, 1, 1);
        ALTER TABLE dbo.{Child} DROP CONSTRAINT {Key};
        """);
    protected override string DropIndexSql(string table, string index) => $"DROP INDEX [{index}] ON {Qualified(table)}";
    protected override long ForeignKeyCount(string table, string key) =>
        Count($"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'{Qualified(table)}') AND [name] = '{key}'");
}
