// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// On MariaDB and MySQL 5.7 a whole-database catalog read skips a table another session's DDL holds. A table the deploy
/// cannot act on (not declared, not owned, no foreign key to or from a declared table) is left out of the read rather
/// than waited for, so a busy database does not stall a deploy over a table it never touches; a table the deploy can
/// act on through any of those is still waited for, and the deploy goes on once the DDL ends.
/// </summary>
[NonParallelizable]
public abstract class UnrelatedHeldTableSharedTests : ObjectScriptDeployFixture
{
    private const string Table = "ut_t";
    private static readonly string[] Others = ["ut_busy", "ut_old", "ut_new", "ut_own", "ut_child", "ut_parent"];

    /// <summary>Whether the account the helpers run as can read InnoDB's foreign-key dictionary (PROCESS).</summary>
    protected virtual bool InstallerHasProcess => true;

    protected static string TableJson(string noteType, string name = Table, string extra = "", string moreColumns = "", bool withPid = true) => $$"""
        { "Name": "{{name}}", {{extra}} "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "note", "DataType": "{{noteType}}", "Nullable": true }
            {{(withPid ? """, { "Name": "pid", "DataType": "int", "Nullable": true }""" : "")}} {{moreColumns}} ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;

    [SetUp]
    public void TheDeclaredTable()
    {
        DropThem();
        WritePackage("");
        WriteFile("Tables", Table + ".json", TableJson("varchar(20)"));
        Deploy();
    }

    [TearDown]
    public void DropThem()
    {
        // Every table this fixture uses, whichever product recorded it: the class with PROCESS and the class without deploy
        // the same table under different product names, so one left behind refused the other's deploy as another
        // product's table, and the second class to run failed every test.
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ObjectName IN ({string.Join(", ", new[] { Table }.Concat(Others).Select(n => $"'{n}'"))})");
        foreach (var name in new[] { "ut_child", Table }.Concat(Others).Distinct())
            Exec($"SET foreign_key_checks = 0; DROP TABLE IF EXISTS `{MainDb}`.`{name}`, `{MainDb}`.`{name}_h`, `{MainDb}`.`{name}_zp`, `{MainDb}`.`{name}_zp_h`; SET foreign_key_checks = 1");
    }

    protected IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        return connection;
    }

    protected bool SkipsUnderDdl =>
        Platform == Platform.MariaDb || (Scalar("SELECT VERSION()")?.ToString() ?? "").StartsWith("5.", StringComparison.Ordinal);

    protected MetadataLockHold Hold(string table)
    {
        Exec($"CREATE TABLE IF NOT EXISTS `{MainDb}`.`{table}_zp` (id INT PRIMARY KEY)");
        return new MetadataLockHold(Open, MainDb, table, table + "_zp");
    }

    protected static List<string> Mentions(IEnumerable<string> log, string table) =>
        log.Where(l => l != null && l.Contains(table, StringComparison.OrdinalIgnoreCase)).ToList();

    // A widened column is a change a key into it would matter to; an added column is not. Neither waits: with PROCESS the
    // dictionary shows the unrelated table has no keys, and without it the change is made and only the engine's refusal
    // over a key would send the deploy to read them (the 2.8.0 outcome on MySQL 5.7, which this release had lost).
    [TestCase("widen")]
    [TestCase("addColumn")]
    public void AnUnrelatedTableHeldByAnotherSession_IsNotWaitedFor_AndTheDeployFinishesWhileItIsStillHeld(string change)
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", Table + ".json", change == "widen" ? TableJson("varchar(50)")
            : TableJson("varchar(20)", moreColumns: """, { "Name": "added", "DataType": "int", "Nullable": true }"""));
        using var hold = Hold("ut_busy");
        var held = hold.IsHeld();

        var deploy = Task.Run(() => Deploy(expectSuccess: false));
        var finishedWhileHeld = deploy.Wait(TimeSpan.FromSeconds(90));
        hold.Dispose();
        deploy.Wait(TimeSpan.FromMinutes(3));
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(finishedWhileHeld, Is.True, "the deploy waited for a table it does not touch");
            Assert.That(Mentions(result.Log, "ut_busy"), Is.Empty, "the unrelated table was mentioned");
            Assert.That(change == "widen"
                    ? Scalar($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'note'")?.ToString()
                    : Scalar($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'added'")?.ToString(),
                Is.EqualTo(change == "widen" ? "50" : "1"), "the change landed");
        });
    }

    // The combined SchemaSmith_TableQuench, called on its own by an in-process caller, says what it declares as the deploy
    // does: an unrelated held table does not hold it up, and it leaves its session with no scope, failed or not.
    [Test]
    public void TheCombinedTableQuench_DoesNotWaitForAnUnrelatedHeldTable_AndLeavesNoScope()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        var json = ("[" + TableJson("varchar(50)") + "]").Replace("'", "''");
        string scopeAfter = null;
        bool finishedWhileHeld, held;
        Exception failure = null;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var call = Task.Run(() =>
            {
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandTimeout = 300;
                try
                {
                    command.CommandText = $"CALL SchemaSmith_TableQuench('{ProductName}', '{MainDb}', '{json}', 0, 0, 0)";
                    command.ExecuteNonQuery();
                }
                catch (MySqlConnector.MySqlException e) { failure = e; }
                command.CommandText = "SELECT CAST(CONCAT(COALESCE(@ss_skip_scope_product, '-'), COALESCE(@ss_skip_scope_db, '-'), COALESCE(@ss_exempt_held, '-')) AS CHAR)";
                scopeAfter = command.ExecuteScalar()?.ToString();
            });
            finishedWhileHeld = call.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            Assert.That(call.Wait(TimeSpan.FromMinutes(3)), Is.True, "the call did not finish once the DDL ended");
        }

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(failure, Is.Null, "the combined quench failed");
            Assert.That(finishedWhileHeld, Is.True, "the combined quench waited for a table it does not touch");
            Assert.That(Scalar($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'note'")?.ToString(),
                Is.EqualTo("50"), "the change landed");
            Assert.That(scopeAfter, Is.EqualTo("---"), "the combined quench left its scope on the session");
        });
    }

    // The scope is the deploy's alone: its end-of-unit cleanup, which runs on the error path too, leaves the connection
    // with no scope and no deferral records, so a caller handed that session next inherits nothing. Tested here rather
    // than through the pool: the driver hands a reopened connection a fresh server session, so the pool cannot be made
    // to show one session twice.
    [Test]
    public void TheDeploysCleanup_LeavesItsConnectionWithNoScope()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SET @ss_skip_scope_product = 'p', @ss_skip_scope_db = DATABASE(); "
                              + "CREATE TEMPORARY TABLE _SchemaSmith_DeferredSkips (TABLE_NAME VARCHAR(128) PRIMARY KEY); "
                              + "CREATE TEMPORARY TABLE _SchemaSmith_KnownRelevantSkips (TABLE_NAME VARCHAR(128) PRIMARY KEY)";
        command.ExecuteNonQuery();

        SchemaQuench.DatabaseQuench.CleanupMySqlTempTables(command);

        command.CommandText = "SELECT CAST(CONCAT(COALESCE(@ss_skip_scope_product, '-'), COALESCE(@ss_skip_scope_db, '-')) AS CHAR)";
        var scope = command.ExecuteScalar()?.ToString();
        var records = 0;
        foreach (var table in new[] { "_SchemaSmith_DeferredSkips", "_SchemaSmith_KnownRelevantSkips" })
        {
            command.CommandText = $"SELECT 1 FROM {table} LIMIT 0";
            try { command.ExecuteNonQuery(); records++; }
            catch (MySqlConnector.MySqlException e) when (e.Number == 1146) { }
        }
        Assert.Multiple(() =>
        {
            Assert.That(scope, Is.EqualTo("--"), "the scope was left on the connection");
            Assert.That(records, Is.Zero, "a deferral record was left on the connection");
        });
    }

    // A preview and a drift check read the catalog the same way and take the same rule: the unrelated table is neither
    // waited for nor reported, as a change or as a table that could not be checked.
    [Test]
    public void APreviewAndADriftCheck_NeitherWaitForNorReportAnUnrelatedHeldTable()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
        using var hold = Hold("ut_busy");

        var preview = Task.Run(() => Deploy(whatIf: true, expectSuccess: false));
        var previewFinished = preview.Wait(TimeSpan.FromSeconds(90));
        WriteFile("Tables", Table + ".json", TableJson("varchar(20)"));
        var drift = Task.Run(() => RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" }));
        var driftFinished = drift.Wait(TimeSpan.FromSeconds(90));
        hold.Dispose();
        preview.Wait(TimeSpan.FromMinutes(3));
        drift.Wait(TimeSpan.FromMinutes(3));

        Assert.Multiple(() =>
        {
            Assert.That(previewFinished, Is.True, "the preview waited for a table it does not touch");
            Assert.That(preview.Result.Failure?.Error, Is.Null, "the preview failed");
            Assert.That(preview.Result.DescribeAudit(), Does.Contain(Table).And.Not.Contain("ut_busy"), "the preview showed its change and nothing of the unrelated table");
            Assert.That(Mentions(preview.Result.Log, "ut_busy"), Is.Empty, "the preview mentioned the unrelated table");
            Assert.That(driftFinished, Is.True, "the drift check waited for a table it does not touch");
            Assert.That(drift.Result.ExitCode, Is.EqualTo(0), drift.Result.Describe());
            Assert.That(Mentions(drift.Result.Log, "ut_busy"), Is.Empty, "the drift check mentioned the unrelated table");
        });
    }

    // Each way a held table can matter to the deploy, on its own: the deploy waits for it, says so, and goes on.
    [TestCase("declared")]
    [TestCase("oldname")]
    [TestCase("owned")]
    [TestCase("keyIntoDeclared")]
    [TestCase("declaredKeyOut")]
    public void AHeldTableTheDeployCanActOn_IsWaitedFor(string how)
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        string held;
        switch (how)
        {
            case "declared":
                held = Table;
                // Declared only: the deploy that created it recorded it as owned, which is a reason of its own.
                Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ObjectName = '{Table}'");
                WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
                break;
            case "oldname":
                held = "ut_old";
                Exec($"CREATE TABLE `{MainDb}`.ut_old (id INT PRIMARY KEY, note VARCHAR(20), pid INT)");
                WriteFile("Tables", "ut_new.json", TableJson("varchar(20)", "ut_new", "\"OldName\": \"ut_old\","));
                break;
            case "owned":
                held = "ut_own";
                Exec($"CREATE TABLE `{MainDb}`.ut_own (id INT PRIMARY KEY)");
                Exec($"INSERT INTO `{MainDb}`.SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName) VALUES ('{ProductName}', 'Main', '{MainDb}', 'TABLE', 'ut_own')");
                WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
                break;
            case "keyIntoDeclared":
                held = "ut_child";
                Exec($"CREATE TABLE `{MainDb}`.ut_child (id INT PRIMARY KEY, tid INT, CONSTRAINT fk_ut_child FOREIGN KEY (tid) REFERENCES `{MainDb}`.`{Table}` (id))");
                WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
                break;
            default:
                held = "ut_parent";
                Exec($"CREATE TABLE `{MainDb}`.ut_parent (id INT PRIMARY KEY)");
                WriteFile("Tables", Table + ".json", TableJson("varchar(20)", extra:
                    """ "ForeignKeys": [ { "Name": "fk_ut_parent", "Columns": "pid", "RelatedTable": "ut_parent", "RelatedColumns": "id" } ], """));
                break;
        }

        DeployResult result;
        bool isHeld;
        using (var hold = Hold(held))
        {
            isHeld = hold.IsHeld();
            var deploy = Task.Run(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:ContentionRetryAttempts"] = "2" }));
            Thread.Sleep(TimeSpan.FromSeconds(6));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        // Without PROCESS a key from the held table into a declared one cannot be seen until the table is opened, so it is
        // deferred: the widening needs none of its keys and the engine makes it, so nothing waits for that table.
        var deferred = how == "keyIntoDeclared" && !InstallerHasProcess;
        Assert.Multiple(() =>
        {
            Assert.That(isHeld, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            if (deferred)
                Assert.That(result.Log, Has.None.Contains($"{held} is being changed by another session; waiting"),
                    "a deferred table was waited for");
            else
                Assert.That(result.Log, Has.Some.Contains($"{held} is being changed by another session; waiting"), $"the held table ({how}) was not waited for");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
        });
    }
}
