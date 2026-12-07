// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MySqlConnector;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The same, with the helpers installed by an account limited to the one database, as least-rights installs are: it has
/// no PROCESS, so InnoDB's foreign-key dictionary cannot be read. An unrelated held table is then deferred rather than
/// waited for. A step the engine refuses over a key from another table (a column changed or dropped, a table dropped)
/// acts without reading the held table's keys, and reads them only on that refusal, waiting for the table; still held past
/// the lock wait, it is refused by name. A preview of such a step does not wait and says what it did not check.
/// </summary>
[NonParallelizable]
public abstract class UnrelatedHeldTableWithoutProcessSharedTests : UnrelatedHeldTableSharedTests
{
    private const string Installer = "ss_np_installer", InstallerPassword = "No-Process-2026x";
    private object _trustFunctionCreators;

    protected override bool InstallerHasProcess => false;

    // The helpers are created by whoever kindles them, and run as that account (SQL SECURITY DEFINER).
    private void Kindle(string connectionString)
    {
        using var connection = new MySqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        Schema.Utility.ForgeKindler.KindleTheForge(command, Platform, forceReKindle: true);
    }

    [OneTimeSetUp]
    public void HelpersInstalledByAnAccountWithoutProcess()
    {
        MySqlConnection.ClearAllPools();
        _trustFunctionCreators = Scalar("SELECT @@GLOBAL.log_bin_trust_function_creators");
        Exec("SET GLOBAL log_bin_trust_function_creators = 1");
        Exec($"DROP USER IF EXISTS '{Installer}'@'%'");
        Exec($"CREATE USER '{Installer}'@'%' IDENTIFIED BY '{InstallerPassword}'; GRANT ALL ON `{MainDb}`.* TO '{Installer}'@'%'");
        Kindle(new MySqlConnectionStringBuilder(MainConnectionString) { UserID = Installer, Password = InstallerPassword, Pooling = false }.ConnectionString);
        Assert.That(Scalar($"SELECT DEFINER FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = 'SchemaSmith_FirstRelevantSkip'")?.ToString(),
            Does.StartWith(Installer + "@"), "setup: the helpers run as the installer without PROCESS");
    }

    [OneTimeTearDown]
    public void HelpersBackAsTheAdmin()
    {
        MySqlConnection.ClearAllPools();
        Kindle(new MySqlConnectionStringBuilder(MainConnectionString) { Pooling = false }.ConnectionString);
        Exec($"DROP USER IF EXISTS '{Installer}'@'%'");
        Exec($"SET GLOBAL log_bin_trust_function_creators = {Convert.ToInt32(_trustFunctionCreators)}");
    }

    private long PidColumns() =>
        Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_t' AND COLUMN_NAME = 'pid'");

    private long BusyKeys() =>
        Count($"SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_busy'");

    // A key from ut_busy into the column the package drops.
    private void KeyFromBusyIntoPid()
    {
        Exec($"CREATE INDEX ix_pid ON `{MainDb}`.ut_t (pid)");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, p INT, CONSTRAINT fk_busy FOREIGN KEY (p) REFERENCES `{MainDb}`.ut_t (pid))");
    }

    // The engine refuses a column drop over a key from another table and changes nothing, so the drop is made without
    // reading the held table's keys first: one with none does not hold the deploy up (2.8.0 finished here; the head had
    // waited for the table until its DDL ended).
    [Test]
    public void AColumnDropWhileAnUnrelatedTableIsHeld_IsMadeWithoutWaiting()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld, held;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = Task.Run(() => Deploy(expectSuccess: false));
            finishedWhileHeld = deploy.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(finishedWhileHeld, Is.True, "the deploy waited for a table with no key into the column");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(Mentions(result.Log, "ut_busy"), Is.Empty, "the unrelated table was mentioned");
            Assert.That(PidColumns(), Is.Zero, "the column was not dropped");
        });
    }

    // A held table that does have a key into the column: the engine refuses the drop, the deploy reads that table's keys
    // (waiting for it) and ends as it does when it sees the key from the start: the key goes, then the column.
    [Test]
    public void AColumnDropOverAKeyFromAHeldTable_EndsAsItDoesWithTheKeySeen()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        KeyFromBusyIntoPid();
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld, held;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = Task.Run(() => Deploy(expectSuccess: false));
            finishedWhileHeld = deploy.Wait(TimeSpan.FromSeconds(10));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(finishedWhileHeld, Is.False, "the drop went ahead over a key it had not read");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed: an engine error instead of the handled key");
            Assert.That(result.Log, Has.Some.Contains("Reading the foreign keys of ut_busy before a column drop"), "the wait was not said");
            Assert.That(PidColumns(), Is.Zero, "the column was not dropped");
            Assert.That(BusyKeys(), Is.Zero, "the key into the dropped column was not handled as a seen one is");
        });
    }

    // The same with the key's table still held past the lock wait: refused by name, saying PROCESS lets the deploy decide
    // without waiting, and nothing is dropped.
    [Test]
    public void AColumnDropOverAKeyFromATableThatStaysHeld_IsRefusedByName()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        KeyFromBusyIntoPid();
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            var deploy = Task.Run(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:LockTimeoutSeconds"] = "3" }));
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(2)), Is.True, "the deploy did not end while the table stayed held");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Does.Contain("ut_busy").And.Contain("PROCESS"), "the refusal names the held table and the grant");
            Assert.That(result.Log, Has.Some.Contains("Could not check a column drop: ut_busy"), "the step that was not checked is named");
            Assert.That(PidColumns(), Is.EqualTo(1), "the column was dropped");
            Assert.That(BusyKeys(), Is.EqualTo(1), "the key was dropped");
        });
    }

    // What a deploy leaves: the note column's type and the keys ut_busy has.
    private string EndState() =>
        Scalar($"SELECT CONCAT(COLUMN_TYPE, ' keys=', (SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_busy'), "
               + $"' pk=', (SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_t' AND INDEX_NAME = 'PRIMARY')) "
               + $"FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_t' AND COLUMN_NAME = 'note'")?.ToString();

    private static string PrimaryKeyOnIdAndNote() => """
        { "Name": "ut_t", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "note", "DataType": "varchar(20)", "Nullable": false, "Default": "''" },
            { "Name": "pid", "DataType": "int", "Nullable": true } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id, note" } ] }
        """;

    // Runs the same change twice from the same start, once with ut_busy free (its keys seen from the start) and once with it
    // held until the deploy has had 8 seconds: the held run must end where the free one did, never on an engine error.
    private (string Seen, string SeenFailure, string Held, DeployResult HeldResult) SeenAndHeld(Action setUp, string tableJson)
    {
        setUp();
        WriteFile("Tables", "ut_t.json", tableJson);
        var seenFailure = Deploy(expectSuccess: false).Failure?.Error;
        var seen = EndState();

        DropThem();
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)"));
        Deploy();
        setUp();
        WriteFile("Tables", "ut_t.json", tableJson);
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            var deploy = Task.Run(() => Deploy(expectSuccess: false));
            deploy.Wait(TimeSpan.FromSeconds(8));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }
        return (seen, seenFailure, EndState(), result);
    }

    // A narrowed column with a key from the held table into it: the engine refuses the change (1833), the deploy reads the
    // held table's keys and ends as it does with the key seen: refused by name, because the key is not in the package and
    // a column change would break it, with nothing changed.
    [Test]
    public void AColumnTypeChangeOverAKeyFromAHeldTable_EndsAsItDoesWithTheKeySeen()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        var (seen, seenFailure, held, result) = SeenAndHeld(() =>
        {
            Exec($"CREATE INDEX ix_note ON `{MainDb}`.ut_t (note)");
            Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, n VARCHAR(20), CONSTRAINT fk_busy_note FOREIGN KEY (n) REFERENCES `{MainDb}`.ut_t (note))");
        }, TableJson("varchar(10)"));

        Assert.Multiple(() =>
        {
            Assert.That(seenFailure, Does.Contain("fk_busy_note"), "setup: the run that saw the key did not refuse over it");
            Assert.That(result.Failure?.Error, Is.EqualTo(seenFailure), "the held run did not end as the run that saw the key did (an engine error?)");
            Assert.That(held, Is.EqualTo(seen), "the held run did not leave the table as the run that saw the key did");
            Assert.That(held, Does.StartWith("varchar(20)"), "the column was changed over the key");
        });
    }

    // On MySQL a primary key change over a key it was not shown is refused (1553) and the key is kept, as it is for one the
    // deploy reads; so MySQL does not wait. MariaDB 10.6 and later make the change, so there the keys are read first.
    [Test]
    public void APrimaryKeyChangeOverAKeyFromAHeldTable_EndsAsItDoesWithTheKeySeen()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        var (seen, seenFailure, held, result) = SeenAndHeld(() =>
        {
            Exec($"ALTER TABLE `{MainDb}`.ut_t MODIFY note VARCHAR(20) NOT NULL DEFAULT ''");
            Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, t INT, CONSTRAINT fk_busy_id FOREIGN KEY (t) REFERENCES `{MainDb}`.ut_t (id))");
        }, PrimaryKeyOnIdAndNote());

        Assert.Multiple(() =>
        {
            Assert.That(seenFailure, Is.Null, "setup: the run that saw the key failed");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(held, Is.EqualTo(seen), "the held run did not end where the run that saw the key did");
        });
    }

    // A narrowed column is a change the engine would refuse over a key into it (a widening within its length class is made
    // under the key, so it never asks): with no such key, it does not wait for an unrelated held table. The regression
    // cell: 2.8.0 finished here on MySQL 5.7, and this release had waited until the other session's DDL ended.
    [Test]
    public void AColumnTypeChangeWhileAnUnrelatedTableIsHeld_IsMadeWithoutWaiting()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(10)"));
        bool finishedWhileHeld, held;
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = Task.Run(() => Deploy(expectSuccess: false));
            finishedWhileHeld = deploy.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(finishedWhileHeld, Is.True, "the type change waited for a table with no key into the column");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(Mentions(result.Log, "ut_busy"), Is.Empty, "the unrelated table was mentioned");
            Assert.That(EndState(), Does.StartWith("varchar(10)"), "the change did not land");
        });
    }

    // With no key into it, a primary key change on MySQL does not wait for an unrelated held table (2.8.0 did not).
    [Test]
    public void APrimaryKeyChangeWhileAnUnrelatedTableIsHeld_IsMadeWithoutWaitingOnMySql()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB makes a primary key change over a key it was not shown, so the keys are read first.");
        Exec($"ALTER TABLE `{MainDb}`.ut_t MODIFY note VARCHAR(20) NOT NULL DEFAULT ''");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", PrimaryKeyOnIdAndNote());
        bool finishedWhileHeld;
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            var deploy = Task.Run(() => Deploy(expectSuccess: false));
            finishedWhileHeld = deploy.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(finishedWhileHeld, Is.True, "the primary key change waited for a table with no key into it");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed");
            Assert.That(EndState(), Does.EndWith("pk=id,note"), "the primary key did not change");
        });
    }

    // A preview runs no statement for the engine to refuse: it does not wait, and it says what it did not check, counted
    // so the preview is not read as clean.
    [Test]
    public void APreviewOfAColumnDropWhileATableIsHeld_SaysWhatItDidNotCheck()
    {
        if (!SkipsUnderDdl) Assert.Ignore("MySQL 8.0 reads through another session's DDL: nothing is skipped.");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld;
        using (var hold = Hold("ut_busy"))
        {
            var preview = Task.Run(() => Deploy(whatIf: true, expectSuccess: false));
            finishedWhileHeld = preview.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            preview.Wait(TimeSpan.FromMinutes(3));
            result = preview.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(finishedWhileHeld, Is.True, "the preview waited for the held table");
            Assert.That(result.Failure?.Error, Is.Null, "the preview failed");
            Assert.That(result.Log, Has.Some.Contains("Not checked in this preview: whether ut_busy"), "the preview did not say what it did not check");
            Assert.That(result.Audit.Any(r => r.Action == "notChecked" && r.ObjectName == "ut_busy"), Is.True,
                "the unchecked key was not counted, so the preview reads as clean: " + result.DescribeAudit());
            Assert.That(PidColumns(), Is.EqualTo(1), "a preview changed the table");
        });
    }
}
