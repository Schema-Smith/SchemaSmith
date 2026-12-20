// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed check that the stored rows break is refused. The deploy used to drop the old check first, so the refusal
/// left the table with no check at all until a later deploy succeeded. The old one now stays until the new one is in.
/// </summary>
[NonParallelizable]
public abstract class KeepOldConstraintSharedTests : ObjectScriptDeployFixture
{
    protected const string Table = "kot_orders", Check = "ck_kot_orders_v";

    /// <summary>The table's identity in its JSON ("Name", plus "Schema" where the engine has one).</summary>
    protected abstract string TableIdentityJson(string name);

    /// <summary>The table as SQL can name it.</summary>
    protected abstract string Qualified(string name);

    /// <summary>How many checks of this name the table has.</summary>
    protected abstract long CheckCount(string table, string check);

    protected virtual string CheckSupportIgnoreReason => null;

    protected virtual string PrimaryKeyName => "pk_kot_orders";

    [SetUp]
    public void StartClean()
    {
        if (CheckSupportIgnoreReason != null) Assert.Ignore(CheckSupportIgnoreReason);
        DropTable();
    }

    [TearDown]
    public void DropTable() => TransientRetry.Run(() => Exec(DropTableSql(Table)));

    protected virtual string DropTableSql(string name) => $"DROP TABLE IF EXISTS {Qualified(name)}";

    private void WriteTable(string checkExpression) =>
        WriteFile("Tables", Table + ".json", $$"""
            { {{TableIdentityJson(Table)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "v", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "CheckConstraints": [ { "Name": "{{Check}}", "Expression": "{{checkExpression}}" } ] }
            """);

    private void ADeployedCheckWithARow(string scriptFoldersJson = "", params string[] folders)
    {
        WritePackage(scriptFoldersJson, folders);
        WriteTable("v >= 0");
        Deploy();
        Exec($"INSERT INTO {Qualified(Table)} (id, v) VALUES (1, 5)");
    }

    private bool Refuses(int id, int v)
    {
        try
        {
            Exec($"INSERT INTO {Qualified(Table)} (id, v) VALUES ({id}, {v})");
            return false;
        }
        catch (System.Data.Common.DbException)
        {
            return true;
        }
    }

    [Test]
    public void AChangedCheckTheRowsBreak_IsRefused_AndTheOldCheckStays()
    {
        ADeployedCheckWithARow();
        WriteTable("v > 10");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the new check is refused, so the deploy fails: " + string.Join(" | ", run.Log));
            Assert.That(CheckCount(Table, Check), Is.EqualTo(1), "the table still has its check");
            Assert.That(Refuses(2, -1), Is.True, "the old check still refuses a row it forbids");
            Assert.That(Refuses(3, 7), Is.False, "the old check, not the new one: 7 fits v >= 0 and breaks v > 10");
        });
    }

    [Test]
    public void AChangedCheckTheRowsFit_ReplacesTheOldOne()
    {
        ADeployedCheckWithARow();
        WriteTable("v > 1");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(CheckCount(Table, Check), Is.EqualTo(1));
            Assert.That(Refuses(2, 1), Is.True, "the new check refuses 1, which the old one allowed");
            Assert.That(Refuses(3, 2), Is.False);
            Assert.That(run.DescribeAudit(), Does.Contain($"{Table}.{Check} dropped"));
            Assert.That(run.DescribeAudit(), Does.Contain($"{Table}.{Check} created"));
        });
    }

    [Test]
    public void AScriptBeforeTheKeysStep_CanDropTheOldCheckItself_AndTheDeclaredOneIsCreated()
    {
        ADeployedCheckWithARow("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteTable("v > 10");
        // A repair that writes a value the old check forbids: it drops the old check first, as the docs say.
        WriteFile("Between", "repair.sql",
            $"ALTER TABLE {Qualified(Table)} {DropCheckClause} {Check};\nUPDATE {Qualified(Table)} SET v = -20 WHERE v <= 10;\nUPDATE {Qualified(Table)} SET v = 20 WHERE v = -20;");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(CheckCount(Table, Check), Is.EqualTo(1), "the declared check is created as a missing one");
            Assert.That(Refuses(2, 7), Is.True, "the new check is in force");
            Assert.That(Scalar($"SELECT v FROM {Qualified(Table)} WHERE id = 1")?.ToString(), Is.EqualTo("20"));
        });
    }

    /// <summary>Text the preview shows for a replaced check: the drop and the add as one unit.</summary>
    protected abstract string PreviewedReplace { get; }

    [Test]
    public void ThePreview_ShowsTheReplaceAsOneUnit_AndChangesNothing()
    {
        ADeployedCheckWithARow();
        WriteTable("v > 1");

        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains(PreviewedReplace), string.Join("\n", run.Log));
            Assert.That(Refuses(2, 1), Is.False, "the preview left the old check");
        });
    }

    /// <summary>The ALTER TABLE clause that drops a check by name.</summary>
    protected virtual string DropCheckClause => "DROP CONSTRAINT";
}
