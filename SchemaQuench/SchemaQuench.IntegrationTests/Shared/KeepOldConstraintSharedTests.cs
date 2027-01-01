// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed check, unique key or foreign key that the stored rows break is refused. The deploy used to drop the old one first, so
/// the refusal left the table with neither until a later deploy succeeded. The old one now stays until the new one is in.
/// </summary>
[NonParallelizable]
public abstract class KeepOldConstraintSharedTests : ObjectScriptDeployFixture
{
    // The names end in the set of starting tables the test took (TakeStartingTables); a test that deploys its own has none.
    private string _set = "";
    protected string Table => "kot_orders" + _set;
    protected string Check => $"ck_{Table}_v";
    protected string Parent => "kot_parent" + _set;
    protected string Child => "kot_child" + _set;
    protected string Key => $"fk_{Child}_parent";
    protected string Uniq => "kot_uniq" + _set;
    protected string UniqueKey => "ux_" + Uniq;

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

    // Most tests start from a deployed table and test the deploy after it. One package deploys the starting tables of all of
    // them, a set for each test, and a test that takes a set makes only its own deploy, from a package of its own tables.
    // When that package does not deploy, each test deploys its own starting tables, so the tests still tell what is wrong.
    private Queue<string> _checkSets, _keySets, _uniqueSets;
    private string _startingTablesFailure;

    /// <summary>How many tests start from a parent and a child: one set of the two is deployed for each.</summary>
    protected virtual int ForeignKeyTests => ChangedKeyComesOffForRows ? 17 : 7;

    private void DeployStartingTables()
    {
        if (_checkSets != null) return;
        _checkSets = Sets("c", CheckSupportIgnoreReason == null ? 5 : 0);
        _keySets = Sets("k", ForeignKeyTests);
        _uniqueSets = Sets("u", 4);
        DropEverySet();
        WritePackage("");
        foreach (var set in _checkSets) InSet(set, () => WriteTable("v >= 0"));
        foreach (var set in _keySets) InSet(set, WriteKeyTables);
        foreach (var set in _uniqueSets) InSet(set, () => WriteUniq("a"));
        var run = Deploy(expectSuccess: false);
        if (run.Failure == null) return;
        _startingTablesFailure = run.Failure.Error;
        DropEverySet();
        _checkSets.Clear();
        _keySets.Clear();
        _uniqueSets.Clear();
    }

    private static Queue<string> Sets(string kind, int count) => new(Enumerable.Range(1, count).Select(i => $"_{kind}{i:00}"));

    private void InSet(string set, System.Action act)
    {
        var mine = _set;
        _set = set;
        try { act(); }
        finally { _set = mine; }
    }

    private void DropEverySet()
    {
        foreach (var set in _checkSets.Concat(_keySets).Concat(_uniqueSets)) InSet(set, DropTables);
    }

    [OneTimeTearDown]
    public void DropTheSetsNoTestTook()
    {
        if (_checkSets != null) DropEverySet();
    }

    // Writes the test's own package with its starting tables, and deploys them only when no set of them is left to take.
    private void StartFrom(System.Func<Queue<string>> sets, System.Action writeTables, string scriptFoldersJson, string[] folders)
    {
        DeployStartingTables();
        var taken = sets().TryDequeue(out var set);
        if (taken) _set = set;
        WritePackage(scriptFoldersJson, folders);
        writeTables();
        if (!taken) Deploy();
    }

    [Test]
    public void TheStartingTablesOfEveryTest_DeployInOnePackage()
    {
        DeployStartingTables();
        Assert.That(_startingTablesFailure, Is.Null, "each test deployed its own starting tables instead");
    }

    // A run-once script is recorded by its path, so tests that share a file name would find theirs done already.
    private string OwnScript(string name) => $"{name}{_set}.sql";

    [SetUp]
    public void StartClean()
    {
        _set = "";
        DropTables();
    }

    [TearDown]
    public void DropTables() => TransientRetry.Run(() =>
    {
        Exec(DropTableSql(Table));
        Exec(DropTableSql(Uniq));
        Exec(DropTableSql(Child));
        Exec(DropTableSql(ByHand));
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
        StartFrom(() => _checkSets, () => WriteTable("v >= 0"), scriptFoldersJson, folders);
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
        WriteFile("Between", OwnScript("repair"),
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

    private void WriteParent(string typeOfK = "INT", string policyJson = "", string typeOfId = "INT") =>
        WriteFile("Tables", Parent + ".json", $$"""
            { {{TableIdentityJson(Parent)}},{{policyJson}}
              "Columns": [ { "Name": "id", "DataType": "{{typeOfId}}", "Nullable": false }, { "Name": "k", "DataType": "{{typeOfK}}", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Parent)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "uq_{{Parent}}_k", "Unique": true, "IndexColumns": "k" } ] }
            """);

    private void WriteChild(string relatedColumn, string typeOfPid = "INT", string moreOfKey = "") =>
        WriteFile("Tables", Child + ".json", $$"""
            { {{TableIdentityJson(Child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "{{typeOfPid}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Child)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "{{relatedColumn}}"{{moreOfKey}} } ] }
            """);

    /// <summary>The referenced table in a foreign key's JSON.</summary>
    protected virtual string RelatedTableJson(string name) => $"\"RelatedTable\": \"{name}\"";

    private void WriteKeyTables()
    {
        WriteParent();
        WriteChild("id");
    }

    private void ADeployedKeyWithRows(int parentKey)
    {
        StartFrom(() => _keySets, WriteKeyTables, "", []);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, {parentKey})");
        Exec($"INSERT INTO {Qualified(Child)} (id, pid) VALUES (1, 1)");
    }

    // A rebuild takes the keys other tables hold off for the swap, and the step that puts them back is not reached.
    [Test]
    public void ADeployThatFailsAfterATableRebuild_PutsBackTheKeyItSetAside()
    {
        StartFrom(() => _keySets, WriteKeyTables, """{ "FolderPath": "AfterTables", "QuenchSlot": "AfterTablesScripts" }""", ["AfterTables"]);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 1)");
        WriteParent("BIGINT", """ "RebuildPolicy": { "Mode": "ALWAYS" },""");
        WriteFile("AfterTables", OwnScript("fails"), "SELECT * FROM kot_no_such_table");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the script fails");
            Assert.That(run.Audit.Select(r => r.Action), Does.Contain("rebuilt"), "setup: the parent was rebuilt; " + run.DescribeAudit());
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the child has its key: " + string.Join(" | ", run.Log));
            Assert.That(RefusesChild(2, 99), Is.True, "in force");
        });
    }

    [Test]
    public void ADeployThatFailsAfterAKeysColumnsChangedType_PutsBackTheKey()
    {
        StartFrom(() => _keySets, WriteKeyTables, """{ "FolderPath": "AfterTables", "QuenchSlot": "AfterTablesScripts" }""", ["AfterTables"]);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 1)");
        WriteParent(typeOfId: "BIGINT");
        WriteChild("id", "BIGINT");
        WriteFile("AfterTables", OwnScript("fails"), "SELECT * FROM kot_no_such_table");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the script fails");
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the child has its key: " + string.Join(" | ", run.Log));
            Assert.That(RefusesChild(2, 99), Is.True, "in force");
        });
    }

    // Where a script of the package drops the key it references, it cannot go back: the run says it is off, and the next one adds it.
    [Test]
    public void ADeployThatFailsRightAfterARebuild_PutsTheKeyBack_UnlessItsOwnScriptTookTheReferencedKey([Values] bool takesIt)
    {
        StartFrom(() => _keySets, WriteKeyTables, """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", ["Between"]);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 1)");
        WriteParent("BIGINT", """ "RebuildPolicy": { "Mode": "ALWAYS" },""");
        if (takesIt)
        {
            if (Platform is Schema.Domain.Platform.MySQL or Schema.Domain.Platform.MariaDb) Assert.Ignore("the key is back by then, and the engine keeps the key it references");
            WriteFile("Between", OwnScript("drops"), $"ALTER TABLE {Qualified(Parent)} DROP CONSTRAINT {PrimaryKeyName(Parent)}");
        }
        WriteFile("Between", OwnScript("fails"), "SELECT * FROM kot_no_such_table");

        var run = Deploy(expectSuccess: false);
        var isBack = ForeignKeyCount(Child, Key) == 1;
        WriteFile("Between", OwnScript("drops"), "SELECT 1");
        WriteFile("Between", OwnScript("fails"), "SELECT 1");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the script fails");
            Assert.That(isBack, Is.EqualTo(!takesIt), "the key is back where the table still has the key it references");
            if (!isBack) Assert.That(run.Log, Has.Some.Match($"^WARN .*{Child}.*{Key}.* is off until a later deploy reaches its foreign-key step, which puts it back"), string.Join(" | ", run.Log));
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the next deploy adds it");
            Assert.That(RefusesChild(2, 99), Is.True, "in force");
        });
    }

    // The column a key made by hand references leaves the package, and the key goes with it. It can never go back, so nothing is
    // recorded to put it back, and no later deploy speaks of it.
    [Test]
    public void AKeyWhoseReferencedColumnThePackageRemoves_GoesWithIt_AndIsNotRecorded()
    {
        WritePackage("");
        WriteParent();
        Deploy();
        Exec($"CREATE TABLE {Qualified(ByHand)} (id INT NOT NULL PRIMARY KEY, pk INT NULL, CONSTRAINT fk_{ByHand} FOREIGN KEY (pk) REFERENCES {Qualified(Parent)} (k))");
        WriteFile("Tables", Parent + ".json", $$"""
            { {{TableIdentityJson(Parent)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Parent)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);

        var run = Deploy();
        var next = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ForeignKeyCount(ByHand, $"fk_{ByHand}"), Is.Zero, "the key is gone with the column: " + string.Join(" | ", run.Log));
            Assert.That(run.Log, Has.None.Contains("Not restoring"), string.Join(" | ", run.Log));
            Assert.That(next.Log, Has.None.Contains($"fk_{ByHand}"), string.Join(" | ", next.Log));
        });
    }

    private string ByHand => "kot_by_hand" + _set;

    protected bool RefusesChild(int id, int pid) => Refused($"INSERT INTO {Qualified(Child)} (id, pid) VALUES ({id}, {pid})");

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

    /// <summary>A changed foreign key comes off before the package's rows are written. MySQL and MariaDB keep it until step 23.</summary>
    protected virtual bool ChangedKeyComesOffForRows => true;

    /// <summary>1 when the key was validated against the stored rows, else 0.</summary>
    protected virtual long KeyIsValidated(string table, string key) => throw new System.NotSupportedException();

    /// <summary>Leaves the key as a stopped deploy does: recorded as taken off for the table data, and gone from the table.</summary>
    protected virtual void LeaveKeyTakenOffByAStoppedDeploy() => throw new System.NotSupportedException();

    protected virtual long KeysSetAside() => throw new System.NotSupportedException();

    // The child as the package now declares it: its key references k where it referenced id, and it delivers a row.
    protected void WriteChildThatDelivers(string rows, string moreColumns = "")
    {
        WriteFile("Tables", Child + ".json", $$"""
            { {{TableIdentityJson(Child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true }{{moreColumns}} ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Child)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "k" } ],
              "DataDelivery": { "ContentFile": "child.tabledata", "MergeType": "Insert" } }
            """);
        WriteFile("", "child.tabledata", rows);
    }

    protected void ADeployedKeyAndAParentRow(string scriptFoldersJson = "", params string[] folders)
    {
        if (!ChangedKeyComesOffForRows) Assert.Ignore("MySQL and MariaDB keep the old key while the rows are written; see AChangedForeignKey_StaysWhileRowsAreDelivered.");
        StartFrom(() => _keySets, WriteKeyTables, scriptFoldersJson, folders);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 50)");
    }

    private void AssertTheDeclaredKeyIsInForce() => Assert.Multiple(() =>
    {
        Assert.That(KeyIsValidated(Child, Key), Is.EqualTo(1), "the declared key is there, validated");
        Assert.That(RefusesChild(90, 1), Is.True, "1 is an id, which the declared key does not reference");
        Assert.That(RefusesChild(91, 50), Is.False, "50 is a k, which it does");
        Assert.That(KeysSetAside(), Is.Zero, "nothing stays recorded");
    });

    // The rows a package delivers fit the key as declared, not the one it replaces.
    [Test]
    public void AChangedForeignKey_TakesTheRowsThePackageDelivers()
    {
        ADeployedKeyAndAParentRow();
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 50 } ]");

        var preview = string.Join("\n", Deploy(whatIf: true, deliverData: true).Log);
        Assert.Multiple(() =>
        {
            Assert.That(preview, Does.Match($"Taking foreign key .*off until the table data is in.*{Key}|Taking foreign key .*{Key}.* off until the table data is in"), "the preview says so");
            Assert.That(preview, Does.Match($"ADD CONSTRAINT .?{Key}.? FOREIGN KEY"), "and prints the declared key");
            Assert.That(preview, Does.Not.Contain("Replacing foreign key"), "once");
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the preview changes nothing");
            Assert.That(KeysSetAside(), Is.Zero, "the preview records nothing");
        });

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Qualified(Child)} WHERE pid = 50"), Is.EqualTo(1), "the row is delivered");
        AssertTheDeclaredKeyIsInForce();
    }

    /// <summary>The old key as someone re-added it by hand, without a check of the stored rows.</summary>
    protected virtual string ReAddKeyUnvalidatedSql() => throw new System.NotSupportedException();

    // The declared key is a new one: what the old one tolerated is not carried onto it.
    [Test]
    public void AChangedForeignKeyThatWasNotValidated_IsAddedValidatedAfterTheRows()
    {
        ADeployedKeyAndAParentRow();
        Exec(ReAddKeyUnvalidatedSql());
        Assert.That(KeyIsValidated(Child, Key), Is.Zero, "setup: the old key is not validated");
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 50 } ]");

        var log = string.Join("\n", Deploy(deliverData: true).Log);

        Assert.That(log, Does.Contain("Taking foreign key").And.Not.Contain("recorded by an earlier run"));
        AssertTheDeclaredKeyIsInForce();
    }

    [TestCase("AfterTablesScripts")]
    [TestCase("TableData")]
    public void AChangedForeignKey_TakesTheRowsAScriptWrites(string slot)
    {
        ADeployedKeyAndAParentRow($$"""{ "FolderPath": "Rows", "QuenchSlot": "{{slot}}" }""", "Rows");
        WriteChild("k");
        WriteFile("Rows", OwnScript("rows"), $"INSERT INTO {Qualified(Child)} (id, pid) VALUES (1, 50)");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Qualified(Child)} WHERE pid = 50"), Is.EqualTo(1), "the script ran");
        AssertTheDeclaredKeyIsInForce();
    }

    [Test]
    public void AChangedForeignKeyTheDeliveredRowsBreak_IsRefused_AndTheOldKeyIsPutBackUnvalidated()
    {
        ADeployedKeyAndAParentRow();
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 77 } ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        var warning = run.Log.FirstOrDefault(l => l != null && l.Contains("is back as it was before this deploy"));
        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "77 fits neither key: " + string.Join(" | ", run.Log));
            Assert.That(warning, Does.Contain(Key).And.Contain("not validated").And.Contain("ALTER TABLE"), "the log names the key and the statement that validates it");
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the table has its key");
            Assert.That(KeyIsValidated(Child, Key), Is.Zero, "not validated, as the delivered row breaks it");
            Assert.That(RefusesChild(2, 50), Is.True, "the old key, not the declared one");
            Assert.That(RefusesChild(3, 1), Is.False, "the old key takes an id");
            Assert.That(KeysSetAside(), Is.Zero, "nothing stays recorded");
        });

        Exec($"DELETE FROM {Qualified(Child)}");
        Exec(warning![warning.IndexOf("ALTER TABLE", System.StringComparison.Ordinal)..]);
        Assert.That(KeyIsValidated(Child, Key), Is.EqualTo(1), "the statement the log gives validates it once the rows fit");
    }

    // The old key goes back over a delivered row that breaks it, and the package goes back to declaring that key.
    private void AnOldKeyPutBackOverARowThatBreaksIt()
    {
        ADeployedKeyAndAParentRow();
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 77 } ]");
        Deploy(expectSuccess: false, deliverData: true);
        Assert.That(KeyIsValidated(Child, Key), Is.Zero, "setup: the old key is back, not validated");
        WriteChild("id");
    }

    [Test]
    public void AnOldKeyPutBackUnvalidated_FailsEveryDeployUntilTheRowsFit()
    {
        AnOldKeyPutBackOverARowThatBreaksIt();

        foreach (var deploy in new[] { "first", "second" })
            Assert.That(Deploy(expectSuccess: false).Failure?.Error ?? "it succeeded", Does.Contain(Key), $"the {deploy} deploy after it names the key the stored row breaks");

        Exec($"DELETE FROM {Qualified(Child)}");
        var preview = string.Join("\n", Deploy(whatIf: true).Log);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview, Does.Contain("Validating").And.Contain(Key), "a preview says it validates the key");
            Assert.That(KeyIsValidated(Child, Key), Is.EqualTo(1), "the deploy validates it once the rows fit");
        });
        Exec(ReAddKeyUnvalidatedSql());
        Deploy();
        Assert.That(KeyIsValidated(Child, Key), Is.Zero, "one someone else leaves so afterwards is not touched");
    }

    [Test]
    public void AnOldKeyPutBackUnvalidated_StaysSoWhenThePackageDeclaresIt()
    {
        AnOldKeyPutBackOverARowThatBreaksIt();

        WriteChild("id", moreOfKey: ", \"Validated\": false");
        Deploy();
        WriteChild("id");
        Deploy();

        Assert.That(KeyIsValidated(Child, Key), Is.Zero, "declared once, it is the package's own state and no longer unfinished");
    }

    [Test]
    public void ADeliveryThatFails_PutsTheOldKeyBackValidated()
    {
        ADeployedKeyAndAParentRow();
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 50, \"n\": null } ]", """, { "Name": "n", "DataType": "INT", "Nullable": false, "Default": "0" }""");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "n takes no NULL: " + string.Join(" | ", run.Log));
            Assert.That(KeyIsValidated(Child, Key), Is.EqualTo(1), "no row was stored, so the old key is back validated");
            Assert.That(RefusesChild(2, 50), Is.True, "the old key, not the declared one");
            Assert.That(KeysSetAside(), Is.Zero, "nothing stays recorded");
        });
    }

    [TestCase(50, true)]
    [TestCase(77, false)]
    public void AKeyAStoppedDeployTookOff_IsDealtWithByTheNextOne(int pid, bool fits)
    {
        ADeployedKeyAndAParentRow();
        LeaveKeyTakenOffByAStoppedDeploy();
        Exec($"INSERT INTO {Qualified(Child)} (id, pid) VALUES (1, {pid})");
        WriteChild("k");

        var run = Deploy(expectSuccess: fits);

        if (fits)
        {
            AssertTheDeclaredKeyIsInForce();
            return;
        }
        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "77 fits neither key");
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the old key is back: " + string.Join(" | ", run.Log));
            Assert.That(RefusesChild(2, 50), Is.True, "the old key, not the declared one");
            Assert.That(KeysSetAside(), Is.Zero, "nothing stays recorded");
        });
    }

    [Test]
    public void AChangedForeignKeyBetweenTablesThatTakeNoRows_KeepsItsPlace()
    {
        ADeployedKeyAndAParentRow();
        WriteChild("k");
        WriteFile("Tables", Uniq + ".json", $$"""
            { {{TableIdentityJson(Uniq)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Uniq)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "uniq.tabledata", "MergeType": "Insert" } }
            """);
        WriteFile("", "uniq.tabledata", "[ { \"id\": 1 } ]");

        var log = string.Join("\n", Deploy(deliverData: true).Log);

        Assert.That(log, Does.Not.Contain("Taking foreign key").And.Contain("Replacing foreign key"));
        AssertTheDeclaredKeyIsInForce();
    }

    // MySQL and MariaDB: dropping a key and adding it are two statements that cannot be taken back, so the old key stays until
    // the rows are in, and the package drops it itself when its rows need that.
    [Test]
    public void AChangedForeignKey_StaysWhileRowsAreDelivered()
    {
        if (ChangedKeyComesOffForRows) Assert.Ignore("SQL Server and PostgreSQL take the key off for the rows.");
        StartFrom(() => _keySets, WriteKeyTables, """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", ["Between"]);
        Exec($"INSERT INTO {Qualified(Parent)} (id, k) VALUES (1, 50)");
        WriteChildThatDelivers("[ { \"id\": 1, \"pid\": 50 } ]");
        if (Deploy(expectSuccess: false, deliverData: true) is { Log: var log } && log.Any(l => l != null && l.Contains("downgraded")))
            Assert.Ignore("This version has no data delivery.");
        Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the old key stays");
        Assert.That(Count($"SELECT COUNT(*) FROM {Qualified(Child)}"), Is.Zero, "and refuses the row");

        WriteFile("Between", "010_drop.sql", $"""
            SET @drop_key = IF(EXISTS (SELECT 1 FROM information_schema.TABLE_CONSTRAINTS
                                        WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = '{Child}'
                                          AND CONSTRAINT_NAME = '{Key}' AND CONSTRAINT_TYPE = 'FOREIGN KEY'),
                               'ALTER TABLE {Child} DROP FOREIGN KEY {Key}', 'DO 0');
            PREPARE drop_key FROM @drop_key;
            EXECUTE drop_key;
            DEALLOCATE PREPARE drop_key;
            """);
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Qualified(Child)} WHERE pid = 50"), Is.EqualTo(1), "with the old key dropped first, the row is delivered");
        Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "and the declared key is in force");
    }

    // A refused change is not recorded as applied: the same package is refused again, and until the rows are right it is drift.
    [Test]
    public void AChangeTheRowsRefuse_IsRefusedEveryTime_AndIsDrift([Values("check", "foreign key", "unique")] string kind)
    {
        var prefer = new Dictionary<string, string> { ["OnlineApply"] = "Prefer" };
        switch (kind)
        {
            case "check":
                ADeployedCheckWithARow();
                WriteTable("v > 10");
                break;
            case "foreign key":
                ADeployedKeyWithRows(parentKey: 100);
                WriteChild("k");
                break;
            default:
                StartFrom(() => _uniqueSets, () => WriteUniq("a"), "", []);
                Exec($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");
                WriteUniq("b");
                break;
        }

        var refused = Deploy(expectSuccess: false, settings: prefer);
        var again = Deploy(expectSuccess: false, settings: prefer);
        var drift = RunDrift(settings: new Dictionary<string, string>(prefer) { ["KindleTheForge"] = "false" });

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "the first deploy: " + string.Join(" | ", refused.Log));
            Assert.That(again.Failure, Is.Not.Null, "the rows still break it: " + string.Join(" | ", again.Log));
            Assert.That(drift.ExitCode, Is.EqualTo(5), $"the live object is not the declared one: {drift.Refusal} {string.Join(" | ", drift.Log)}");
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
        StartFrom(() => _uniqueSets, () => WriteUniq("a"), "", []);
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
        StartFrom(() => _uniqueSets, () => WriteUniq("a"), "", []);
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
        StartFrom(() => _uniqueSets, () => WriteUniq("a"), """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", ["Between"]);
        Exec($"INSERT INTO {Qualified(Uniq)} (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");
        WriteUniq("b");
        // A repair that makes b unique by writing an a the old key forbids: it drops the old key first, as the docs say.
        WriteFile("Between", OwnScript("repair"), $"{DropIndexSql(Uniq, UniqueKey)};\nUPDATE {Qualified(Uniq)} SET a = 1, b = 8 WHERE id = 2;");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexCount(Uniq, UniqueKey), Is.EqualTo(1), "the declared key is created as a missing one");
            Assert.That(RefusesUniq(3, 5, 7), Is.True, "the new key is in force");
        });
    }
}
