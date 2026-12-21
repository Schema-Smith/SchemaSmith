// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using System.Threading;
using MySqlConnector;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: a changed foreign key is refused, and kept as it was, before its old form is dropped, for every reason
/// the foreign-key step can see (rows with no parent, a referenced table with no index the key can use, and on MySQL 8.4 a
/// referenced key that is not a whole primary or unique key). A refusal does not stop the keys a table rebuild set aside
/// from coming back. A parent unique key repointed together with the key that references it converges in one deploy.
/// </summary>
[NonParallelizable]
public abstract class ForeignKeyRefusalMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    // MySQL names a foreign key once per database, so every name here is the fixture's own.
    private const string Rebuilt = "fkr_rebuilt", Other = "fkr_other", OtherKey = "fk_fkr_other";
    private const string Parent = "fkr_parent", Child = "fkr_child", ChildKey = "fk_fkr_child";
    private const string SetAsideChild = "fkr_sa_child", SetAsideKey = "fk_fkr_sa_child";
    private const string P = "fkr_p", C = "fkr_c", CKey = "fk_fkr_c", PUnique = "ux_fkr_p";
    private const string CopyOnly = "fkr_copyonly";

    private string Q(string table) => $"`{MainDb}`.`{table}`";

    [SetUp]
    public void StartClean() => DropTables();

    [TearDown]
    public void DropTables() => TransientRetry.Run(() =>
    {
        foreach (var t in new[] { CopyOnly, Other, Child, SetAsideChild, C, Parent, P, Rebuilt, Rebuilt + "_SchemaSmithRebuild", Rebuilt + "_SchemaSmithOld" })
            Exec($"DROP TABLE IF EXISTS {Q(t)}");
        try
        {
            Exec($"DELETE FROM `{MainDb}`.SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable IN ('{Other}', '{SetAsideChild}', '{C}', '{Child}')");
        }
        catch (System.Data.Common.DbException)
        {
            // The record table is kindled by the first deploy.
        }
    });

    private long ForeignKeyCount(string table, string key) =>
        Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{key}' AND CONSTRAINT_TYPE = 'FOREIGN KEY'");

    private string ReferencedColumn(string table, string key) => Scalar(
        $"SELECT GROUP_CONCAT(REFERENCED_COLUMN_NAME ORDER BY ORDINAL_POSITION) FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{key}'")?.ToString();

    private string IndexColumns(string table, string index) => Scalar(
        $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND INDEX_NAME = '{index}'")?.ToString();

    private string CreateTime(string table) => Scalar(
        $"SELECT CREATE_TIME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}'")?.ToString();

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

    private static string Why(DeployResult run) => " | log: " + string.Join(" | ", run.Log.Where(l => l != null && (l.Contains("oreign key") || l.Contains("index") || l.StartsWith("ERROR"))));

    // ----- A refusal and the keys a table rebuild set aside -----

    private void WriteRebuilt(string valType, bool withUniqueK = false) =>
        WriteFile("Tables", Rebuilt + ".json", $$"""
            { "Name": "{{Rebuilt}}", "RebuildPolicy": { "Mode": "ALWAYS" },
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false },
                           { "Name": "val", "DataType": "{{valType}}", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }{{(withUniqueK ? """, { "Name": "uq_fkr_rebuilt_k", "Unique": true, "IndexColumns": "k" }""" : "")}} ] }
            """);

    private void WriteParent() =>
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "uq_fkr_parent_k", "Unique": true, "IndexColumns": "k" } ] }
            """);

    private void WriteKeyedChild(string table, string key, string relatedTable, string relatedColumn) =>
        WriteFile("Tables", table + ".json", $$"""
            { "Name": "{{table}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{key}}", "Columns": "pid", "RelatedTable": "{{relatedTable}}", "RelatedColumns": "{{relatedColumn}}" } ] }
            """);

    // CREATE_TIME has one-second resolution, so a rebuild in the same second as the seed would not show.
    private static void NextSecond() => Thread.Sleep(1100);

    [Test]
    public void ARefusedForeignKey_DoesNotLeaveTheKeysATableRebuildSetAside_Dropped()
    {
        WritePackage("");
        WriteRebuilt("VARCHAR(50)");
        WriteParent();
        WriteKeyedChild(Child, ChildKey, Parent, "id");
        Deploy();
        // Outside the package: a key on the table the next deploy rebuilds, which the rebuild sets aside.
        Exec($"CREATE TABLE {Q(Other)} (id INT NOT NULL PRIMARY KEY, rid INT NULL, CONSTRAINT {OtherKey} FOREIGN KEY (rid) REFERENCES {Q(Rebuilt)} (id))");
        Exec($"INSERT INTO {Q(Rebuilt)} (id, k, val) VALUES (1, 1, 'a')");
        Exec($"INSERT INTO {Q(Other)} (id, rid) VALUES (10, 1)");
        Exec($"INSERT INTO {Q(Parent)} (id, k) VALUES (1, 100)");
        Exec($"INSERT INTO {Q(Child)} (id, pid) VALUES (1, 1)");
        var before = CreateTime(Rebuilt);
        NextSecond();
        // The table is rebuilt, and the child's key now refers to k, which its row breaks.
        WriteRebuilt("VARCHAR(60)");
        WriteKeyedChild(Child, ChildKey, Parent, "k");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(CreateTime(Rebuilt), Is.Not.EqualTo(before), "setup: the table was rebuilt" + Why(run));
            Assert.That(run.Failure, Is.Not.Null, "the child's key is refused, so the deploy fails" + Why(run));
            // Red before: 0. The refusal was raised before the step that restores set-aside keys, on this and every later
            // deploy, until the child's rows were fixed.
            Assert.That(ForeignKeyCount(Other, OtherKey), Is.EqualTo(1), "the key the rebuild set aside is back" + Why(run));
            Assert.That(Refused($"INSERT INTO {Q(Other)} (id, rid) VALUES (11, 99)"), Is.True, "and in force");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable = '{Other}'"), Is.EqualTo(0),
                "and no longer recorded as set aside");
            Assert.That(ForeignKeyCount(Child, ChildKey), Is.EqualTo(1), "the refused key stays");
            Assert.That(ReferencedColumn(Child, ChildKey), Is.EqualTo("id"), "as it was");
        });
    }

    [Test]
    public void ADeclaredKeyATableRebuildSetAside_ChangedSoTheRowsRefuseIt_ComesBackAsItWas()
    {
        WritePackage("");
        WriteRebuilt("VARCHAR(50)", withUniqueK: true);
        WriteKeyedChild(SetAsideChild, SetAsideKey, Rebuilt, "id");
        Deploy();
        Exec($"INSERT INTO {Q(Rebuilt)} (id, k, val) VALUES (1, 100, 'a')");
        Exec($"INSERT INTO {Q(SetAsideChild)} (id, pid) VALUES (1, 1)");
        var before = CreateTime(Rebuilt);
        NextSecond();
        // The rebuild sets the child's key aside; its new form refers to k, which the child's row breaks.
        WriteRebuilt("VARCHAR(60)", withUniqueK: true);
        WriteKeyedChild(SetAsideChild, SetAsideKey, Rebuilt, "k");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(CreateTime(Rebuilt), Is.Not.EqualTo(before), "setup: the table was rebuilt" + Why(run));
            Assert.That(run.Failure, Is.Not.Null, "the new form is refused, so the deploy fails" + Why(run));
            // Red before: 0. The failed add of the new form was raised before the step that restores set-aside keys.
            Assert.That(ForeignKeyCount(SetAsideChild, SetAsideKey), Is.EqualTo(1), "the table keeps a key" + Why(run));
            Assert.That(ReferencedColumn(SetAsideChild, SetAsideKey), Is.EqualTo("id"), "the old one");
            Assert.That(Refused($"INSERT INTO {Q(SetAsideChild)} (id, pid) VALUES (2, 99)"), Is.True, "in force");
            Assert.That(Refused($"INSERT INTO {Q(SetAsideChild)} (id, pid) VALUES (3, 1)"), Is.False, "pid 1 is a parent id");
        });
    }

    // ----- What the referenced table needs -----

    private void WriteP(string uniqueColumn, string nonUniqueColumn = null)
    {
        var nonUnique = nonUniqueColumn == null ? "" : $", {{ \"Name\": \"ix_fkr_p_{nonUniqueColumn}\", \"IndexColumns\": \"{nonUniqueColumn}\" }}";
        WriteFile("Tables", P + ".json", $$"""
            { "Name": "{{P}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "{{PUnique}}", "Unique": true, "IndexColumns": "{{uniqueColumn}}" }{{nonUnique}} ] }
            """);
    }

    private void WriteC(string relatedColumn) => WriteKeyedChild(C, CKey, P, relatedColumn);

    private void DeployedPAndC(string nonUniqueColumn = null)
    {
        WritePackage("");
        WriteP("a", nonUniqueColumn);
        WriteC("a");
        Deploy();
        // a and b hold the same value, so the child's row fits a key on either.
        Exec($"INSERT INTO {Q(P)} (id, a, b) VALUES (1, 10, 10)");
        Exec($"INSERT INTO {Q(C)} (id, pid) VALUES (1, 10)");
    }

    [Test]
    public void AParentUniqueKeyRepointedTogetherWithTheKeyThatReferencesIt_ConvergesInOneDeploy()
    {
        DeployedPAndC();
        WriteP("b");
        WriteC("b");

        // Red before: the deploy failed. The index step kept the old unique key (the child's key still needed a), the
        // foreign-key step dropped the child's key, and its add on b failed for want of an index: the child had no key.
        var run = Deploy();
        Exec($"INSERT INTO {Q(P)} (id, a, b) VALUES (2, 30, 40)");

        Assert.Multiple(() =>
        {
            Assert.That(IndexColumns(P, PUnique), Is.EqualTo("b"), "the parent's key is on b" + Why(run));
            Assert.That(ForeignKeyCount(C, CKey), Is.EqualTo(1), "the child has its key");
            Assert.That(ReferencedColumn(C, CKey), Is.EqualTo("b"), "on b");
            Assert.That(Refused($"INSERT INTO {Q(C)} (id, pid) VALUES (2, 30)"), Is.True, "30 is an a, not a b");
            Assert.That(Refused($"INSERT INTO {Q(C)} (id, pid) VALUES (3, 40)"), Is.False);
        });
    }

    [Test]
    public void AChangedKeyWhoseReferencedColumnsHaveNoIndex_IsRefused_AndTheOldKeyStays()
    {
        DeployedPAndC();
        // b has no index, and the package declares none.
        WriteC("b");

        // Red before: the key was dropped and its add failed (no index on b), so the child had no key.
        var run = Deploy(expectSuccess: false);
        // A server that requires a whole primary or unique key (MySQL 8.4's setting) says that instead.
        var why = NonStandardKeyIgnoreReason == null ? "has no primary or unique key on exactly (`b`)" : "has no index that begins with (`b`)";

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the key cannot be added, so the deploy fails" + Why(run));
            Assert.That(run.Log.Any(l => l != null && l.Contains($"{C}.{CKey} as declared") && l.Contains(why)), Is.True,
                "the log says why" + Why(run));
            Assert.That(ForeignKeyCount(C, CKey), Is.EqualTo(1), "the child keeps its key");
            Assert.That(ReferencedColumn(C, CKey), Is.EqualTo("a"), "as it was");
            Assert.That(Refused($"INSERT INTO {Q(C)} (id, pid) VALUES (2, 99)"), Is.True, "in force");
        });
    }

    /// <summary>Null when the server refuses a key on a non-unique key by default (MySQL 8.4's setting); otherwise why not.</summary>
    protected abstract string NonStandardKeyIgnoreReason { get; }

    [Test]
    public void OnMySql84_AChangedKeyOnANonUniqueIndex_IsRefused_AndTheOldKeyStays()
    {
        if (NonStandardKeyIgnoreReason != null) Assert.Ignore(NonStandardKeyIgnoreReason);
        DeployedPAndC(nonUniqueColumn: "b");
        WriteC("b");

        // Red before: the key was dropped and its add refused (6125), so the child had no key.
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the key cannot be added, so the deploy fails" + Why(run));
            Assert.That(run.Log, Has.Some.Contains("restrict_fk_on_non_standard_key"), "the log says why" + Why(run));
            Assert.That(ForeignKeyCount(C, CKey), Is.EqualTo(1), "the child keeps its key");
            Assert.That(ReferencedColumn(C, CKey), Is.EqualTo("a"), "as it was");
        });
    }

    protected string ServerNonStandardKeySetting()
    {
        try
        {
            return Scalar("SELECT @@GLOBAL.restrict_fk_on_non_standard_key")?.ToString();
        }
        catch (System.Data.Common.DbException)
        {
            return null;
        }
    }

    protected static bool IsOn(string value) => value != null && (value == "1" || value.Equals("ON", StringComparison.OrdinalIgnoreCase));

    // ----- One refusal among several changes -----

    // Pins the design: the refused key stays as it was, the other changed key is made, and the run still fails, naming
    // the refused one.
    [Test]
    public void OneRefusedKey_DoesNotHoldBackTheOthers_AndTheRunFailsNamingIt()
    {
        WritePackage("");
        WriteParent();
        WriteKeyedChild(Child, ChildKey, Parent, "id");
        WriteP("a");
        WriteC("a");
        Deploy();
        Exec($"INSERT INTO {Q(Parent)} (id, k) VALUES (1, 100)");
        Exec($"INSERT INTO {Q(Child)} (id, pid) VALUES (1, 1)");
        Exec($"INSERT INTO {Q(P)} (id, a, b) VALUES (1, 10, 10)");
        Exec($"INSERT INTO {Q(C)} (id, pid) VALUES (1, 10)");

        // The child's pid 1 is no k, so its key is refused; the c row's 10 is a b, so its key can move.
        WriteKeyedChild(Child, ChildKey, Parent, "k");
        WriteP("b");
        WriteC("b");
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "one key is refused, so the run fails" + Why(run));
            Assert.That(run.Log.Any(l => l != null && l.Contains($"{Child}.{ChildKey} as declared")), Is.True, "naming it" + Why(run));
            Assert.That(ReferencedColumn(Child, ChildKey), Is.EqualTo("id"), "the refused key stays as it was");
            Assert.That(ReferencedColumn(C, CKey), Is.EqualTo("b"), "the other key is changed");
        });
    }

    // ----- A change the engine makes only by copying the table -----

    private string RunCopyOnly(string mode, out bool refused)
    {
        var builder = new MySqlConnectionStringBuilder(MainConnectionString) { AllowUserVariables = true, Pooling = false };
        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CALL `{MainDb}`.SchemaSmith_ExecuteOnline('ALTER TABLE `{MainDb}`.`{CopyOnly}` ADD UNIQUE KEY ux_fkr_copyonly (a), ALGORITHM=COPY', " +
                              $"'{mode}', 0, 2, '{MainDb}', '{CopyOnly}', @ss_form)";
        refused = false;
        try { command.ExecuteNonQuery(); }
        catch (MySqlException) { refused = true; }
        command.CommandText = "SELECT @ss_form";
        return command.ExecuteScalar() as string;
    }

    private bool CopiesWithoutBlocking => Count($"SELECT VERSION() LIKE '%MariaDB%' AND `{MainDb}`.SchemaSmith_ServerVersionNum() >= 1102") == 1;

    // Pins the design: Prefer runs a copy-only change as written where the engine cannot copy without blocking writes,
    // and records it as 'unavailable'; Require refuses it with nothing changed. MariaDB 11.2+ copies with LOCK=NONE.
    [TestCase("PREFER")]
    [TestCase("REQUIRE")]
    public void ACopyOnlyChange_IsRecordedAsWhatRan(string mode)
    {
        WritePackage("");
        Deploy();
        Exec($"CREATE TABLE {Q(CopyOnly)} (id INT NOT NULL PRIMARY KEY, a INT NOT NULL)");

        var form = RunCopyOnly(mode, out var refused);
        var made = Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{CopyOnly}' AND INDEX_NAME = 'ux_fkr_copyonly'") > 0;

        Assert.Multiple(() =>
        {
            if (CopiesWithoutBlocking)
            {
                Assert.That(form, Is.EqualTo("online"), "copied with LOCK=NONE");
                Assert.That(made, Is.True);
            }
            else if (mode == "PREFER")
            {
                Assert.That(form, Is.EqualTo("unavailable"), "run as written, and recorded so");
                Assert.That(made, Is.True);
            }
            else
            {
                Assert.That(refused, Is.True, "Require refuses a change that cannot run online");
                Assert.That(made, Is.False, "and nothing is changed");
            }
        });
    }
}
