// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed check, unique key or foreign key that the stored rows break is refused. The deploy used to drop the old one first, so
/// the refusal left the table with neither until a later deploy succeeded. The old one now stays until the new one is in.
/// </summary>
[NonParallelizable]
public abstract class KeepOldConstraintSharedTests : ObjectScriptDeployFixture
{
    protected const string Table = "kot_orders", Check = "ck_kot_orders_v";
    protected const string Parent = "kot_parent", Child = "kot_child", Key = "fk_kot_child_parent";
    protected const string Uniq = "kot_uniq", UniqueKey = "ux_kot_uniq";

    /// <summary>The table's identity in its JSON ("Name", plus "Schema" where the engine has one).</summary>
    protected abstract string TableIdentityJson(string name);

    /// <summary>The table as SQL can name it.</summary>
    protected abstract string Qualified(string name);

    /// <summary>How many checks of this name the table has.</summary>
    protected abstract long CheckCount(string table, string check);

    protected virtual string CheckSupportIgnoreReason => null;

    /// <summary>How many indexes of this name the table has.</summary>
    protected abstract long IndexCount(string table, string index);

    /// <summary>A statement that drops an index by name.</summary>
    protected abstract string DropIndexSql(string table, string index);

    /// <summary>How many foreign keys of this name the table has.</summary>
    protected abstract long ForeignKeyCount(string table, string key);

    protected virtual string PrimaryKeyName(string table) => "pk_" + table;

    // How the deploy's audit names an object of a table.
    protected virtual string Audited(string table, string name) => $"{table}.{name}";

    private void IgnoreUnlessChecksAreSupported()
    {
        if (CheckSupportIgnoreReason != null) Assert.Ignore(CheckSupportIgnoreReason);
    }

    [SetUp]
    public void StartClean() => DropTables();

    [TearDown]
    public void DropTables() => TransientRetry.Run(() =>
    {
        Exec(DropTableSql(Table));
        Exec(DropTableSql(Uniq));
        Exec(DropTableSql(Child));
        Exec(DropTableSql(Parent));
    });

    protected virtual string DropTableSql(string name) => $"DROP TABLE IF EXISTS {Qualified(name)}";

    private void WriteTable(string checkExpression) =>
        WriteFile("Tables", Table + ".json", $$"""
            { {{TableIdentityJson(Table)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "v", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Table)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "CheckConstraints": [ { "Name": "{{Check}}", "Expression": "{{checkExpression}}" } ] }
            """);

    private void ADeployedCheckWithARow(string scriptFoldersJson = "", params string[] folders)
    {
        IgnoreUnlessChecksAreSupported();
        WritePackage(scriptFoldersJson, folders);
        WriteTable("v >= 0");
        Deploy();
        Exec($"INSERT INTO {Qualified(Table)} (id, v) VALUES (1, 5)");
    }

    private bool Refuses(int id, int v) => Refused($"INSERT INTO {Qualified(Table)} (id, v) VALUES ({id}, {v})");

    private bool Refused(string sql)
    {
        try
        {
            Exec(sql);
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
            Assert.That(run.DescribeAudit(), Does.Contain($"{Audited(Table, Check)} dropped"));
            Assert.That(run.DescribeAudit(), Does.Contain($"{Audited(Table, Check)} created"));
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

    private void WriteParent() =>
        WriteFile("Tables", Parent + ".json", $$"""
            { {{TableIdentityJson(Parent)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Parent)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "uq_kot_parent_k", "Unique": true, "IndexColumns": "k" } ] }
            """);

    private void WriteChild(string relatedColumn) =>
        WriteFile("Tables", Child + ".json", $$"""
            { {{TableIdentityJson(Child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Child)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "{{relatedColumn}}" } ] }
            """);

    /// <summary>The referenced table in a foreign key's JSON.</summary>
    protected virtual string RelatedTableJson(string name) => $"\"RelatedTable\": \"{name}\"";

    private void ADeployedKeyWithRows(int parentKey)
    {
        WritePackage("");
        WriteParent();
        WriteChild("id");
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, {parentKey})");
        Exec($"INSERT INTO {Qualified(Child)} (id, pid) VALUES (1, 1)");
    }

    private bool RefusesChild(int id, int pid) => Refused($"INSERT INTO {Qualified(Child)} (id, pid) VALUES ({id}, {pid})");

    [Test]
    public void AChangedForeignKeyTheRowsBreak_IsRefused_AndTheOldKeyStays()
    {
        ADeployedKeyWithRows(parentKey: 100);
        WriteChild("k");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the child row has no parent by k, so the deploy fails: " + string.Join(" | ", run.Log));
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the child still has its key");
            Assert.That(RefusesChild(2, 99), Is.True, "the old key still refuses a row with no parent");
            Assert.That(RefusesChild(3, 1), Is.False, "the old key, not the new one: pid 1 is a parent id, not a parent k");
        });
    }

    [Test]
    public void AChangedForeignKeyTheRowsFit_ReplacesTheOldOne()
    {
        ADeployedKeyWithRows(parentKey: 1);
        WriteChild("k");

        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (2, 50)");

        Assert.Multiple(() =>
        {
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1));
            Assert.That(RefusesChild(2, 2), Is.True, "the new key refuses pid 2: a parent id, not a parent k");
            Assert.That(RefusesChild(3, 50), Is.False);
        });
    }

    private void WriteUniq(string uniqueColumns) =>
        WriteFile("Tables", Uniq + ".json", $$"""
            { {{TableIdentityJson(Uniq)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Uniq)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "{{UniqueKey}}", "Unique": true, "IndexColumns": "{{uniqueColumns}}" } ] }
            """);

    private bool RefusesUniq(int id, int a, int b) => Refused($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES ({id}, {a}, {b})");

    [Test]
    public void AChangedUniqueKeyTheRowsBreak_IsRefused_AndTheOldKeyStays()
    {
        WritePackage("");
        WriteUniq("a");
        Deploy();
        Exec($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");
        WriteUniq("b");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b, so the deploy fails: " + string.Join(" | ", run.Log));
            Assert.That(IndexCount(Uniq, UniqueKey), Is.EqualTo(1), "the table still has its unique key");
            Assert.That(RefusesUniq(3, 1, 8), Is.True, "the old key still refuses a repeated a");
            Assert.That(RefusesUniq(4, 3, 7), Is.False, "the old key, not the new one: b = 7 repeats");
        });
    }

    [Test]
    public void AChangedUniqueKeyTheRowsFit_ReplacesTheOldOne()
    {
        WritePackage("");
        WriteUniq("a");
        Deploy();
        Exec($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES (1, 1, 7), (2, 2, 8)");
        WriteUniq("b");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexCount(Uniq, UniqueKey), Is.EqualTo(1));
            Assert.That(RefusesUniq(3, 9, 7), Is.True, "the new key refuses a repeated b");
            Assert.That(RefusesUniq(4, 1, 9), Is.False, "a may repeat now");
        });
    }

    [Test]
    public void AScriptBeforeTheKeysStep_CanDropTheOldUniqueKeyItself_AndTheDeclaredOneIsCreated()
    {
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteUniq("a");
        Deploy();
        Exec($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");
        WriteUniq("b");
        // A repair that makes b unique by writing an a the old key forbids: it drops the old key first, as the docs say.
        WriteFile("Between", "repair.sql", $"{DropIndexSql(Uniq, UniqueKey)};\nUPDATE {Qualified(Uniq)} SET a = 1, b = 8 WHERE id = 2;");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexCount(Uniq, UniqueKey), Is.EqualTo(1), "the declared key is created as a missing one");
            Assert.That(RefusesUniq(3, 5, 7), Is.True, "the new key is in force");
        });
    }
}
