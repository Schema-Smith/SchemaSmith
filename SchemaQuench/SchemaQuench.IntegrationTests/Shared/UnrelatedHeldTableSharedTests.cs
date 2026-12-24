// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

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

    // Whether the engine itself refuses to widen this fixture's note column, varchar(20) to varchar(50) in the database's
    // default character set, while a foreign key references it. Only then can a held table's key stop the change, and only
    // then has a preview something it could not check. Asked of the engine with a scratch pair, never of SchemaSmith's own
    // reading of it: MariaDB 10.2 widens across the key, 11.4 refuses (error 1833).
    protected bool EngineRefusesWideningAReferencedNote()
    {
        const string drop = "SET foreign_key_checks = 0; DROP TABLE IF EXISTS `ut_wp_child`, `ut_wp_parent`; SET foreign_key_checks = 1";
        Exec($"USE `{MainDb}`; {drop}");
        try
        {
            Exec($"CREATE TABLE `{MainDb}`.`ut_wp_parent` (id INT PRIMARY KEY, note VARCHAR(20) NULL, KEY (note)) ENGINE=InnoDB");
            Exec($"CREATE TABLE `{MainDb}`.`ut_wp_child` (id INT PRIMARY KEY, note VARCHAR(20) NULL, FOREIGN KEY (note) REFERENCES `{MainDb}`.`ut_wp_parent` (note)) ENGINE=InnoDB");
            try
            {
                Exec($"SET foreign_key_checks = 1; ALTER TABLE `{MainDb}`.`ut_wp_parent` MODIFY note VARCHAR(50) NULL");
                return false;
            }
            catch (DbException)
            {
                return true;
            }
        }
        finally
        {
            Exec($"USE `{MainDb}`; {drop}");
        }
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
    // A declared check constraint sends the deploy to compare the live ones, a read of every table's constraints.
    [TestCase("check")]
    public void AnUnrelatedTableHeldByAnotherSession_IsNotWaitedFor_AndTheDeployFinishesWhileItIsStillHeld(string change)
    {
        // Runs on MySQL 8.0 too, where the catalog reads through another session's DDL and nothing is skipped: a read
        // that is not filtered (InnoDB's own catalog) still waits there, which is what this catches.
        if (change == "check" && !TestVersionGates.SupportsCheckConstraints(Platform, MainConnectionString))
            Assert.Ignore("CHECK constraints require MySQL 8.0.16; skipped below the floor.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        if (change == "check")
        {
            // The check is in place before the hold, so the held deploy compares it with the declared one.
            WriteFile("Tables", Table + ".json", TableJson("varchar(20)", extra: """ "CheckConstraints": [ { "Name": "ut_ck", "Expression": "id > 0" } ], """));
            Deploy();
        }
        WriteFile("Tables", Table + ".json", change == "widen" ? TableJson("varchar(50)")
            : change == "check" ? TableJson("varchar(50)", extra: """ "CheckConstraints": [ { "Name": "ut_ck", "Expression": "id > 0" } ], """)
            : TableJson("varchar(20)", moreColumns: """, { "Name": "added", "DataType": "int", "Nullable": true }"""));
        using var hold = Hold("ut_busy");
        var held = hold.IsHeld();

        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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
            Assert.That(change != "addColumn"
                    ? Scalar($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'note'")?.ToString()
                    : Scalar($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'added'")?.ToString(),
                Is.EqualTo(change != "addColumn" ? "50" : "1"), "the change landed");
            if (change == "check")
                Assert.That(result.Audit.Where(r => r.ObjectName.Contains("ut_ck", StringComparison.OrdinalIgnoreCase)).Select(r => r.Action), Is.Empty,
                    "the existing check was planned as changed or missing");
        });
    }

    // SchemaSmith_FirstRelevantSkip, at the layer it lives: the deploy's scope, the package parsed, the given names as the
    // held tables a read skipped. Returns the table it says to wait for (null for none) and the names it leaves out.
    private (string WaitFor, string[] LeftOut) Relevance(IReadOnlyList<string> heldNames, string tablesJson = null)
    {
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ObjectName = '{Table}'");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET @ss_skip_scope_product = '{ProductName}', @ss_skip_scope_db = '{MainDb}', @ss_exempt_held = NULL; "
                              + $"CALL SchemaSmith_ParseTableJson('{MainDb}', '{(tablesJson ?? "[" + TableJson("varchar(20)") + "]").Replace("'", "''")}'); CALL SchemaSmith_NewSkipCandidates()";
        command.ExecuteNonQuery();
        foreach (var batch in heldNames.Chunk(2000))
        {
            command.CommandText = "INSERT INTO _SchemaSmith_SkipCandidates (TABLE_NAME) VALUES " + string.Join(", ", batch.Select(n => $"('{n}')"));
            command.ExecuteNonQuery();
        }
        command.CommandText = $"CALL SchemaSmith_FirstRelevantSkip('{MainDb}', @ss_test_skip); SELECT CAST(@ss_test_skip AS CHAR), CAST(@ss_exempt_held AS CHAR)";
        using var reader = command.ExecuteReader();
        while (reader.FieldCount < 2 && reader.NextResult()) { }
        Assert.That(reader.Read(), Is.True, "setup: the routine returned no answer");
        var waitFor = reader.IsDBNull(0) ? null : reader.GetString(0);
        var leftOut = reader.IsDBNull(1) ? Array.Empty<string>() : reader.GetString(1).Split(',');
        return (waitFor, leftOut);
    }

    // A held table the package declares is waited for on that alone, owned or not: a declared table left out of a read
    // would read as missing. (The visibility check also waits for one first, so this arm is tested here, where it lives.)
    [Test]
    public void TheRelevanceCheck_WaitsForAHeldDeclaredTable_OwnedOrNot()
    {
        var (waitFor, leftOut) = Relevance([Table]);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.EqualTo(Table), "a held declared table was not waited for");
            Assert.That(leftOut, Does.Not.Contain(Table), "a held declared table was left out of the reads");
        });
    }

    // The list of left-out names is comma-separated, so a name with a comma (or anything but letters, digits, _ and $)
    // is never put on it: it is waited for instead.
    [Test]
    public void TheRelevanceCheck_WaitsForAHeldTableWhoseNameTheListCannotCarry()
    {
        var (waitFor, leftOut) = Relevance(["ut,comma"]);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.EqualTo("ut,comma"), "a name the list cannot carry was not waited for");
            Assert.That(leftOut, Is.Empty, "a name the list cannot carry was put on it");
        });
    }

    // A few hundred unrelated held tables are all left out, each by its whole name.
    [Test]
    public void TheRelevanceCheck_LeavesOutAFewHundredUnrelatedHeldTables()
    {
        var names = Enumerable.Range(1, 400).Select(i => $"ut_many_{i:D4}").ToList();
        var (waitFor, leftOut) = Relevance(names);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.Null, "an unrelated held table was waited for");
            Assert.That(leftOut, Is.EquivalentTo(names), "not every unrelated held table was left out, by its whole name");
        });
    }

    // Past what one list carries (group_concat_max_len, raised to at least 1,000,000 characters; MariaDB's default is
    // 1,048,576) the list would end in part of a name, which would leave out another table: none is added, so each is
    // waited for and nothing is read wrongly.
    [Test]
    public void AListOfLeftOutTablesTooLongToCarry_LeavesNoneOut()
    {
        var limit = Math.Max(1_000_000L, Convert.ToInt64(Scalar("SELECT @@GLOBAL.group_concat_max_len")));
        var names = Enumerable.Range(1, (int)(limit / 65) + 2000).Select(i => $"ut_many_{i:D6}_" + new string('x', 49)).ToList();
        Assert.That(names.Sum(n => n.Length + 1), Is.GreaterThan(limit), "setup: the names fit in one list");
        var (waitFor, leftOut) = Relevance(names);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.Null, "an unrelated held table was waited for at this read");
            Assert.That(leftOut, Is.Empty, "a list cut short was used: its last name may be part of another");
        });
    }

    // A held table with a key into a table the product owns but no longer declares: a drop by absence acts on that table,
    // so the held table matters to the deploy (it was judged unrelated: the key arms joined declared names only).
    [Test]
    public void TheRelevanceCheck_WaitsForAHeldTableWithAKeyIntoAnOwnedTableThePackageDropped()
    {
        if (!InstallerHasProcess) Assert.Ignore("Without PROCESS a held table's keys are deferred to the step that acts.");
        Exec($"CREATE TABLE `{MainDb}`.ut_own (id INT PRIMARY KEY)");
        Exec($"INSERT INTO `{MainDb}`.SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName) VALUES ('{ProductName}', 'Main', '{MainDb}', 'TABLE', 'ut_own')");
        Exec($"CREATE TABLE `{MainDb}`.ut_child (id INT PRIMARY KEY, o INT, CONSTRAINT fk_ut_child_own FOREIGN KEY (o) REFERENCES `{MainDb}`.ut_own (id))");
        var (waitFor, leftOut) = Relevance(["ut_child"]);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.EqualTo("ut_child"), "a held table with a key into a table the deploy drops by absence was judged unrelated");
            Assert.That(leftOut, Does.Not.Contain("ut_child"), "it was left out of the reads");
        });
    }

    // A held table with a key into a rename's source: after the rename the key points at a declared table.
    [Test]
    public void TheRelevanceCheck_WaitsForAHeldTableWithAKeyIntoARenamesSource()
    {
        if (!InstallerHasProcess) Assert.Ignore("Without PROCESS a held table's keys are deferred to the step that acts.");
        Exec($"CREATE TABLE `{MainDb}`.ut_old (id INT PRIMARY KEY, note VARCHAR(20), pid INT)");
        Exec($"CREATE TABLE `{MainDb}`.ut_child (id INT PRIMARY KEY, o INT, CONSTRAINT fk_ut_child_old FOREIGN KEY (o) REFERENCES `{MainDb}`.ut_old (id))");
        var json = "[" + TableJson("varchar(20)") + ", " + TableJson("varchar(20)", "ut_new", "\"OldName\": \"ut_old\",") + "]";
        var (waitFor, leftOut) = Relevance(["ut_child"], json);
        Assert.Multiple(() =>
        {
            Assert.That(waitFor, Is.EqualTo("ut_child"), "a held table with a key into a rename's source was judged unrelated");
            Assert.That(leftOut, Does.Not.Contain("ut_child"), "it was left out of the reads");
        });
    }

    // The list of left-out tables names tables of the deploy's own database: a table of the same name in another database
    // is not left out of a read that reaches it (it was, by name alone).
    [Test]
    public void ALeftOutName_LeavesOutOnlyTheDeploysOwnTable_NotOneOfTheSameNameElsewhere()
    {
        if (!InstallerHasProcess) Assert.Ignore("The installer here holds rights on its own database only, so it cannot read another.");
        var other = $"ut_other_{Guid.NewGuid():N}"[..20];
        Exec($"CREATE DATABASE `{other}`; CREATE TABLE `{other}`.ut_busy (id INT PRIMARY KEY)");
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SET @ss_skip_scope_db = '{MainDb}', @ss_exempt_held = 'ut_busy'; CALL SchemaSmith_BaseTableExists('{other}', 'ut_busy', @ss_e); SELECT CAST(COALESCE(@ss_e, -1) AS CHAR)";
            Assert.That(command.ExecuteScalar()?.ToString(), Is.EqualTo("1"), "a table in another database was read as absent because a table of its name here was left out");
        }
        finally
        {
            Exec($"DROP DATABASE IF EXISTS `{other}`");
        }
    }

    // The combined SchemaSmith_TableQuench, called on its own by an in-process caller, says what it declares as the deploy
    // does: an unrelated held table does not hold it up, and it leaves its session with no scope, failed or not.
    [Test]
    public void TheCombinedTableQuench_DoesNotWaitForAnUnrelatedHeldTable_AndLeavesNoScope()
    {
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
        var heldKeyCouldStopTheChange = !InstallerHasProcess && SkipsUnderDdl && EngineRefusesWideningAReferencedNote();
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
        using var hold = Hold("ut_busy");

        var preview = StartHoldingTheDeployLock(() => Deploy(whatIf: true, expectSuccess: false));
        Assert.That(preview.Wait(TimeSpan.FromSeconds(90)), Is.True, "the preview waited for a table it does not touch");
        WriteFile("Tables", Table + ".json", TableJson("varchar(20)"));
        var drift = StartHoldingTheDeployLock(() => RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" }));
        var driftFinished = drift.Wait(TimeSpan.FromSeconds(90));
        hold.Dispose();
        preview.Wait(TimeSpan.FromMinutes(3));
        drift.Wait(TimeSpan.FromMinutes(3));

        Assert.Multiple(() =>
        {
            Assert.That(preview.Result.Failure?.Error, Is.Null, "the preview failed");
            if (heldKeyCouldStopTheChange)
            {
                // Without PROCESS the hold cannot be told apart from one with a key into the changed column, which the
                // engine refuses to change (MariaDB 11.4 does, widening included): the preview says so rather than
                // reading as clean. Where the engine widens across a key (MariaDB 10.2), no held key could stop the
                // change, so the preview has nothing it could not check: the other branch, the change shown and nothing
                // of the held table.
                Assert.That(preview.Result.DescribeAudit(), Does.Contain(Table).And.Contain("ut_busy notChecked"), "the preview did not count what it could not check");
                Assert.That(Mentions(preview.Result.Log, "ut_busy"), Has.Some.Contains("Not checked in this preview"), "the preview did not say what it did not check");
            }
            else
            {
                Assert.That(preview.Result.DescribeAudit(), Does.Contain(Table).And.Not.Contain("ut_busy"), "the preview showed its change and nothing of the unrelated table");
                Assert.That(Mentions(preview.Result.Log, "ut_busy"), Is.Empty, "the preview mentioned the unrelated table");
            }
            Assert.That(driftFinished, Is.True, "the drift check waited for a table it does not touch");
            Assert.That(drift.Result.ExitCode, Is.EqualTo(0), drift.Result.Describe());
            Assert.That(Mentions(drift.Result.Log, "ut_busy"), Is.Empty, "the drift check mentioned the unrelated table");
        });
    }

    private static bool SaysItWaitsFor(object message, string table) =>
        message?.ToString()?.Contains($"{table} is being changed by another session; waiting", StringComparison.Ordinal) == true;

    // Each way a held table can matter to the deploy, on its own: the deploy waits for it, says so, and goes on.
    [TestCase("declared")]
    [TestCase("oldname")]
    [TestCase("owned")]
    [TestCase("keyIntoDeclared")]
    [TestCase("declaredKeyOut")]
    public void AHeldTableTheDeployCanActOn_IsWaitedFor(string how)
    {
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

        // Without PROCESS a key from the held table into a declared one cannot be seen until the table is opened, so it is
        // deferred: the widening needs none of its keys and the engine makes it, so nothing waits for that table.
        var deferred = how == "keyIntoDeclared" && !InstallerHasProcess;
        var announced = SkipsUnderDdl && !deferred;
        DeployResult result;
        bool isHeld;
        using (var hold = Hold(held))
        {
            isHeld = hold.IsHeld();
            // The hold lasts until the deploy has met the held table: it says it waits for it, or, where no read skips it
            // (MySQL 8.0) or the deploy defers it, it waits on a lock or finishes.
            using var saidItWaits = new ManualResetEventSlim();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:ContentionRetryAttempts"] = "2" },
                configure: _ => LogFactory.GetLogger("ProgressLog").When(l => l.Info(Arg.Is<object>(m => SaysItWaitsFor(m, held)))).Do(_ => saidItWaits.Set())));
            var met = SpinWait.SpinUntil(() => saidItWaits.Wait(100) || deploy.IsCompleted || (!announced && hold.AnotherSessionWaitsOnALock()), TimeSpan.FromMinutes(2));
            hold.Dispose();
            Assert.That(met, Is.True, "the deploy neither met the held table nor finished in two minutes");
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(isHeld, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            if (deferred)
                Assert.That(result.Log, Has.None.Contains($"{held} is being changed by another session; waiting"),
                    "a deferred table was waited for");
            // The wait is said where a read skipped the held table; MySQL 8.0 reads through the DDL and simply waits.
            else if (SkipsUnderDdl)
                Assert.That(result.Log, Has.Some.Contains($"{held} is being changed by another session; waiting"), $"the held table ({how}) was not waited for");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
        });
    }
}
