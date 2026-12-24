// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MySqlConnector;
using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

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
    private ServerGlobalGuard _trustFunctionCreators;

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
        _trustFunctionCreators = ServerGlobalGuard.Set(Platform, MainConnectionString, "log_bin_trust_function_creators", 1);
        Exec($"DROP USER IF EXISTS '{Installer}'@'%'");
        Exec($"CREATE USER '{Installer}'@'%' IDENTIFIED BY '{InstallerPassword}'; GRANT ALL ON `{MainDb}`.* TO '{Installer}'@'%'");
        // MySQL 8.0 lets no account without SYSTEM_USER replace a routine another account created there (root's, from the
        // suite's own kindle), so the admin clears them first and the restricted account installs them fresh.
        var routines = new List<(string Name, string Type)>();
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME LIKE 'SchemaSmith\\_%'";
            using var reader = command.ExecuteReader();
            while (reader.Read()) routines.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var (name, type) in routines)
            Exec($"DROP {type} IF EXISTS `{MainDb}`.`{name}`");
        Kindle(new MySqlConnectionStringBuilder(MainConnectionString) { UserID = Installer, Password = InstallerPassword, Pooling = false }.ConnectionString);
        Assert.That(Scalar($"SELECT DEFINER FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = 'SchemaSmith_FirstRelevantSkip'")?.ToString(),
            Does.StartWith(Installer + "@"), "setup: the helpers run as the installer without PROCESS");
    }

    [OneTimeTearDown]
    public void HelpersBackAsTheAdmin()
    {
        try
        {
            MySqlConnection.ClearAllPools();
            Kindle(new MySqlConnectionStringBuilder(MainConnectionString) { Pooling = false }.ConnectionString);
            Exec($"DROP USER IF EXISTS '{Installer}'@'%'");
        }
        finally
        {
            _trustFunctionCreators?.Dispose();
        }
    }

    private long PidColumns() =>
        Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_t' AND COLUMN_NAME = 'pid'");

    private long BusyKeys() =>
        Count($"SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_busy'");

    // A key from ut_busy into the column the package drops.
    private void KeyFromBusyIntoPid()
    {
        Exec($"CREATE INDEX ix_pid ON `{MainDb}`.ut_t (pid)");
        WithNonStandardKeysAllowed($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, p INT, CONSTRAINT fk_busy FOREIGN KEY (p) REFERENCES `{MainDb}`.ut_t (pid))");
    }

    // The held table's key goes into a column that is not a whole unique key. MySQL 8.4 and later refuse such a key while
    // restrict_fk_on_non_standard_key is on, its default (8.0 and MariaDB have no such setting), so this setup statement
    // alone runs with it off, on the test's own connection, and sets it back at once: the deploy under test keeps the
    // server's default.
    private void WithNonStandardKeysAllowed(string sql)
    {
        bool hasSetting;
        try { hasSetting = Scalar("SELECT @@SESSION.restrict_fk_on_non_standard_key") != null; }
        catch (System.Data.Common.DbException) { hasSetting = false; }
        if (hasSetting) Exec("SET SESSION restrict_fk_on_non_standard_key = OFF");
        try { Exec(sql); }
        finally { if (hasSetting) Exec("SET SESSION restrict_fk_on_non_standard_key = DEFAULT"); }
    }

    // The engine refuses a column drop over a key from another table and changes nothing, so the drop is made without
    // reading the held table's keys first: one with none does not hold the deploy up (2.8.0 finished here; the head had
    // waited for the table until its DDL ended).
    [Test]
    public void AColumnDropWhileAnUnrelatedTableIsHeld_IsMadeWithoutWaiting()
    {
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld, held;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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
        KeyFromBusyIntoPid();
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld, held;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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
            if (SkipsUnderDdl)
                Assert.That(result.Log, Has.Some.Contains("Reading the foreign keys of ut_busy before a column drop"), "the wait was not said");
            Assert.That(PidColumns(), Is.Zero, "the column was not dropped");
            Assert.That(BusyKeys(), Is.Zero, "the key into the dropped column was not handled as a seen one is");
        });
    }

    // A table removed from the package with a key from the held table into it: the engine refuses the drop (MariaDB 1451,
    // MySQL 5.7 1217), the deploy reads the held table's keys and ends as it does with the key seen: the key goes, then the
    // table, and the held table stays.
    [Test]
    public void ATableDropOverAKeyFromAHeldTable_EndsAsItDoesWithTheKeySeen()
    {
        KeyFromBusyIntoPid();
        File.Delete(Path.Join(TemplateDir, "Tables", "ut_t.json"));
        // A package with no tables left skips the table step altogether, so one other table keeps it running.
        WriteFile("Tables", "ut_new.json", TableJson("varchar(20)", "ut_new", withPid: false));
        DeployResult result;
        bool finishedWhileHeld, held;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, dropRemovedTables: true));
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
            if (SkipsUnderDdl)
                Assert.That(result.Log, Has.Some.Contains("Reading the foreign keys of ut_busy before a table drop"), "the wait was not said");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_t'"), Is.Zero, "the table was not dropped");
            Assert.That(BusyKeys(), Is.Zero, "the key into the dropped table was not handled as a seen one is");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ut_busy'"), Is.EqualTo(1), "the held table was dropped");
        });
    }

    // The same with the key's table still held past the lock wait: refused by name, saying PROCESS lets the deploy decide
    // without waiting, and nothing is dropped.
    [Test]
    public void AColumnDropOverAKeyFromATableThatStaysHeld_IsRefusedByName()
    {
        KeyFromBusyIntoPid();
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            // Each lock-wait timeout is retried up to Target:ContentionRetryAttempts times (20 by default, about two minutes
            // at a 3-second wait with backoff); two keep the run short and still show where it stops.
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string>
                { ["Target:LockTimeoutSeconds"] = "3", ["Target:ContentionRetryAttempts"] = "2" }));
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(2)), Is.True, "the deploy did not end while the table stayed held");
            result = deploy.Result;
        }

        Assert.Multiple(() =>
        {
            if (SkipsUnderDdl)
            {
                Assert.That(result.Failure?.Error, Does.Contain("ut_busy").And.Contain("PROCESS"), "the refusal names the held table and the grant");
                Assert.That(result.Log, Has.Some.Contains("Could not check a column drop: ut_busy"), "the step that was not checked is named");
            }
            else
            {
                // MySQL 8.0 locks a table a key links to for the ALTER itself, so the drop waits there and gives up at the
                // lock timeout like any other held object.
                Assert.That(result.Failure?.Error, Does.Contain("Target:LockTimeoutSeconds"), "the deploy did not stop at the lock timeout");
            }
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
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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
        var (seen, seenFailure, held, result) = SeenAndHeld(() =>
        {
            Exec($"CREATE INDEX ix_note ON `{MainDb}`.ut_t (note)");
            WithNonStandardKeysAllowed($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, n VARCHAR(20), CONSTRAINT fk_busy_note FOREIGN KEY (n) REFERENCES `{MainDb}`.ut_t (note))");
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
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(10)"));
        bool finishedWhileHeld, held;
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            held = hold.IsHeld();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB makes a primary key change over a key it was not shown, so the keys are read first.");
        Exec($"ALTER TABLE `{MainDb}`.ut_t MODIFY note VARCHAR(20) NOT NULL DEFAULT ''");
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", PrimaryKeyOnIdAndNote());
        bool finishedWhileHeld;
        DeployResult result;
        using (var hold = Hold("ut_busy"))
        {
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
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

    // A rebuild keeps a table where it lives. Its tablespace is read from InnoDB's catalog, which an installer without
    // PROCESS cannot read; SHOW CREATE TABLE shows it with a table right, so the deploy reads it from there and the rebuilt
    // table stays in its tablespace (it had moved to the default location without a word).
    [TestCase(false)]
    [TestCase(true)]
    public void ARebuildOfATableInATablespace_KeepsIt_WhenTheInstallerCannotReadTheCatalog(bool whatIf)
    {
        if (Platform != Platform.MySQL) Assert.Ignore("General tablespaces are MySQL's.");
        var sys = (Scalar("SELECT VERSION()")?.ToString() ?? "").StartsWith("5.", StringComparison.Ordinal) ? "SYS_" : "";
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.ut_t");
        Exec("CREATE TABLESPACE ss_np_ts ADD DATAFILE 'ss_np_ts.ibd'");
        try
        {
            Exec($"CREATE TABLE `{MainDb}`.ut_t (id INT NOT NULL PRIMARY KEY, note VARCHAR(30) NULL, pid INT NULL) TABLESPACE ss_np_ts");
            WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", extra: """ "RebuildPolicy": { "Mode": "ALWAYS" }, """));
            var result = Deploy(whatIf: whatIf, expectSuccess: false);
            var inItsSpace = Count($"SELECT COUNT(*) FROM information_schema.INNODB_{sys}TABLES t JOIN information_schema.INNODB_{sys}TABLESPACES s ON s.SPACE = t.SPACE "
                                   + $"WHERE t.NAME = '{MainDb.ToLowerInvariant()}/ut_t' AND s.NAME = 'ss_np_ts'");
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure, Is.Null, "the rebuild was refused although SHOW CREATE TABLE shows where the table lives");
                Assert.That(result.Audit.Any(r => r.Action == (whatIf ? "wouldRebuild" : "rebuilt")), Is.True, "the table was not rebuilt: " + result.DescribeAudit());
                Assert.That(result.Audit.Any(r => r.Action == "notChecked"), Is.False, "the placement was counted as not checked: " + result.DescribeAudit());
                Assert.That(inItsSpace, Is.EqualTo(1), "the table was moved out of its tablespace");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.ut_t");
            Exec("DROP TABLESPACE ss_np_ts");
        }
    }

    // The placement helpers, at their own layer, as the installer without PROCESS: with nothing read from SHOW CREATE TABLE
    // they refuse (1227), which a deploy turns into a refusal by name and a preview into a not-checked row; with it they
    // answer from it.
    [Test]
    public void ThePlacementHelpers_AnswerFromWhatShowCreateTableShowed_AndRefuseWithoutIt()
    {
        if (Platform != Platform.MySQL) Assert.Ignore("MariaDB reads a table's data directory from INFORMATION_SCHEMA without PROCESS.");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_TableTablespace('{MainDb}', 'ut_t', @ss_t)";
        var refused = Assert.Throws<MySqlException>(() => command.ExecuteNonQuery());
        command.CommandText = "CREATE TEMPORARY TABLE _SchemaSmith_LivePlacement (TableName VARCHAR(64) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, Tablespace VARCHAR(64) NULL, "
                              + "DataDirectory VARCHAR(512) NULL) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4; INSERT INTO _SchemaSmith_LivePlacement VALUES ('UT_T', 'some_space', '/data/dir'); "
                              + $"CALL SchemaSmith_TableTablespace('{MainDb}', 'ut_t', @ss_t); CALL SchemaSmith_TableDataDirectory('{MainDb}', 'ut_t', @ss_d); "
                              + "SELECT CONCAT(COALESCE(@ss_t, '-'), '|', COALESCE(@ss_d, '-'))";
        var answer = command.ExecuteScalar()?.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(refused?.Number, Is.EqualTo(1227), "without what SHOW CREATE TABLE showed, the helper did not refuse");
            Assert.That(answer, Is.EqualTo("some_space|/data/dir"), "the helpers did not answer from what SHOW CREATE TABLE showed");
        });
    }

    // A preview runs no statement for the engine to refuse: it does not wait, and it says what it did not check, counted
    // so the preview is not read as clean.
    [Test]
    public void APreviewOfAColumnDropWhileATableIsHeld_SaysWhatItDidNotCheck()
    {
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(20)", withPid: false));
        DeployResult result;
        bool finishedWhileHeld;
        using (var hold = Hold("ut_busy"))
        {
            var preview = StartHoldingTheDeployLock(() => Deploy(whatIf: true, expectSuccess: false));
            finishedWhileHeld = preview.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            preview.Wait(TimeSpan.FromMinutes(3));
            result = preview.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(finishedWhileHeld, Is.True, "the preview waited for the held table");
            Assert.That(result.Failure?.Error, Is.Null, "the preview failed");
            // Where the read skipped the held table the preview says what it did not check; MySQL 8.0 read its keys.
            if (SkipsUnderDdl)
                Assert.That(result.Log, Has.Some.Contains("Not checked in this preview: whether ut_busy"), "the preview did not say what it did not check");
            else
                Assert.That(result.Log, Has.None.Contains("Not checked in this preview"), "the preview claimed it could not check what it read");
            Assert.That(result.Audit.Any(r => r.Action == "notChecked" && r.ObjectName == "ut_busy"), Is.EqualTo(SkipsUnderDdl),
                (SkipsUnderDdl ? "the unchecked key was not counted, so the preview reads as clean: " : "a key the preview read was counted as unchecked: ")
                + result.DescribeAudit());
            Assert.That(PidColumns(), Is.EqualTo(1), "a preview changed the table");
        });
    }

    // The same for a narrowed column, which the engine would refuse over a key into it: the preview said nothing of the held
    // table it could not read, and read as clean.
    [Test]
    public void APreviewOfAColumnTypeChangeWhileATableIsHeld_SaysWhatItDidNotCheck()
    {
        Exec($"CREATE TABLE `{MainDb}`.ut_busy (id INT PRIMARY KEY, v INT)");
        WriteFile("Tables", "ut_t.json", TableJson("varchar(10)"));
        DeployResult result;
        bool finishedWhileHeld;
        using (var hold = Hold("ut_busy"))
        {
            var preview = StartHoldingTheDeployLock(() => Deploy(whatIf: true, expectSuccess: false));
            finishedWhileHeld = preview.Wait(TimeSpan.FromSeconds(90));
            hold.Dispose();
            preview.Wait(TimeSpan.FromMinutes(3));
            result = preview.Result;
        }

        Assert.Multiple(() =>
        {
            Assert.That(finishedWhileHeld, Is.True, "the preview waited for the held table");
            Assert.That(result.Failure?.Error, Is.Null, "the preview failed");
            if (SkipsUnderDdl)
                Assert.That(result.Log, Has.Some.Contains("Not checked in this preview: whether ut_busy"), "the preview did not say what it did not check");
            else
                Assert.That(result.Log, Has.None.Contains("Not checked in this preview"), "the preview claimed it could not check what it read");
            Assert.That(result.Audit.Any(r => r.Action == "notChecked" && r.ObjectName == "ut_busy"), Is.EqualTo(SkipsUnderDdl),
                (SkipsUnderDdl ? "the unchecked key was not counted, so the preview reads as clean: " : "a key the preview read was counted as unchecked: ")
                + result.DescribeAudit());
            Assert.That(EndState(), Does.Not.StartWith("varchar(10)"), "a preview changed the column");
        });
    }
}
