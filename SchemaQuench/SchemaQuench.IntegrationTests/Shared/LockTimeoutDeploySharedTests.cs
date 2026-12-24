// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// H2, through a real deploy: another session holds a lock on a table the deploy changes. With no lock timeout the deploy
/// waited for it forever (SQL Server and PostgreSQL have no limit; MySQL's metadata-lock wait is a year). With
/// Target:LockTimeoutSeconds it gives up, retries up to Target:ContentionRetryAttempts times, and either gets through once
/// the lock is free or stops with a message that names the setting.
/// </summary>
[NonParallelizable]
public abstract class LockTimeoutDeploySharedTests : ObjectScriptDeployFixture
{
    /// <summary>The table as the engine's JSON declares it, with column a of the given type.</summary>
    protected abstract string TableJson(string type);
    protected abstract string TableFileName { get; }
    /// <summary>A statement that, inside an open transaction, holds a lock the table change must wait for.</summary>
    protected abstract string HoldLock { get; }
    /// <summary>The declared type of column a, as the catalog reports it.</summary>
    protected abstract string ColumnType();
    protected abstract string DropTable { get; }
    protected abstract string SmallType { get; }
    protected abstract string BigType { get; }

    private const int LockTimeoutSeconds = 2;

    [SetUp]
    public void CreateTheTable()
    {
        Exec(DropTable);
        WritePackage("");
        WriteFile("Tables", TableFileName, TableJson(SmallType));
        Deploy();
    }

    [TearDown]
    public void DropTheTable() => Exec(DropTable);

    // The blocking session, with its lock taken and its transaction left open.
    private (IDbConnection Connection, IDbTransaction Transaction) Block(string statement = null)
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        if (Platform.GetBasePlatform() != Platform.MySQL) connection.ChangeDatabase(MainDb);
        var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = statement ?? HoldLock;
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) { }
        return (connection, transaction);
    }

    private string SessionId((IDbConnection Connection, IDbTransaction Transaction) blocker)
    {
        using var cmd = blocker.Connection.CreateCommand();
        cmd.Transaction = blocker.Transaction;
        cmd.CommandText = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "SELECT @@SPID",
            Platform.PostgreSQL => "SELECT pg_backend_pid()",
            _ => "SELECT CONNECTION_ID()",
        };
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    // How many sessions are waiting on the blocker's lock. MySQL's process list names no blocker, so there it is any
    // session of this database waiting for a metadata lock; the fixture runs alone.
    private string WaitingOn(string blockerId) => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {blockerId}",
        Platform.PostgreSQL => $"SELECT COUNT(*) FROM pg_stat_activity WHERE {blockerId} = ANY(pg_blocking_pids(pid))",
        _ => $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE STATE LIKE 'Waiting for table metadata lock%' AND DB = '{MainDb}'",
    };

    private static void Release((IDbConnection Connection, IDbTransaction Transaction) blocker)
    {
        try { blocker.Transaction.Rollback(); }
        catch (InvalidOperationException) { /* already released */ }
        blocker.Connection.Dispose();
    }

    [Test]
    public void ALockHeldThroughTheDeploy_StopsItWithinTheTimeoutAndNamesTheSetting()
    {
        WriteFile("Tables", TableFileName, TableJson(BigType));
        var blocker = Block();
        var clock = Stopwatch.StartNew();
        // On a task with a deadline: without a lock timeout the deploy waits for the lock forever, which must fail the test
        // rather than hang it. Past the deadline the lock is released so the deploy can finish.
        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string>
        {
            ["Target:LockTimeoutSeconds"] = LockTimeoutSeconds.ToString(),
            ["Target:ContentionRetryAttempts"] = "2",
        }));
        var finishedInTime = deploy.Wait(TimeSpan.FromSeconds(60));
        clock.Stop();
        Release(blocker);
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(finishedInTime, Is.True, $"the deploy was still waiting for the lock after {clock.Elapsed.TotalSeconds:F0} s: the lock timeout was not applied");
            Assert.That(result.Failure?.Kind, Is.EqualTo("lockTimeout"), result.Failure?.Error);
            Assert.That(result.Failure?.Error, Does.Contain("Target:LockTimeoutSeconds").And.Contain("--ResumeQuench"));
            Assert.That(result.LockWaits.Any(w => w.Attempts == 2 && w.Outcome == "failed"), Is.True, "the wait is reported, with its attempts");
            var gaveUp = result.Log.Where(l => l != null && l.Contains("ave up waiting for a lock")).ToList();
            Assert.That(gaveUp, Is.Not.Empty, "the give-up line is logged");
            Assert.That(gaveUp.Where(l => l.Split($"].[{MainDb}]").Length != 2), Is.Empty, "each give-up line names the target once");
            Assert.That(ColumnType(), Is.EqualTo(SmallType).IgnoreCase, "the change did not land");
        });
    }

    // A user script stopped by either setting was reported as kind "other", with the engine's text and no word of the setting:
    // its error arrives wrapped, one per script, and the classifier saw only the wrapper.
    [Test]
    public void AScriptHeldUpByALock_IsReportedAsALockTimeoutNamingTheSetting()
    {
        var table = DropTable.Replace("DROP TABLE IF EXISTS ", "");
        WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
        WriteFile("After", "01_reprice.sql", $"ALTER TABLE {table} ADD script_col INT;");
        var blocker = Block();
        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string>
        {
            ["Target:LockTimeoutSeconds"] = LockTimeoutSeconds.ToString(),
            ["Target:ContentionRetryAttempts"] = "2",
        }));
        var finishedInTime = deploy.Wait(TimeSpan.FromSeconds(60));
        Release(blocker);
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(finishedInTime, Is.True, "the script was still waiting for the lock: the lock timeout was not applied");
            Assert.That(result.Failure?.Kind, Is.EqualTo("lockTimeout"), result.Failure?.Error);
            Assert.That(result.Failure?.Error, Does.Contain("01_reprice.sql").And.Contain("Target:LockTimeoutSeconds").And.Contain("--ResumeQuench"));
        });
    }

    // Data delivery stopped by a lock timeout was reported as "Data delivery failed for 1 table(s)", kind "other": the
    // aggregate carried no table's own error.
    [Test]
    public void ADeliveryHeldUpByARowLock_IsReportedAsALockTimeoutNamingTheSetting()
    {
        // Below 8.0 MySQL has no JSON_TABLE, so the deploy downgrades the delivery and there is nothing for the lock to hold up.
        if (Platform == Platform.MySQL && Scalar("SELECT VERSION()")?.ToString() is { } version && version.StartsWith("5."))
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it, so no delivery waits on the lock.");
        var table = DropTable.Replace("DROP TABLE IF EXISTS ", "");
        Exec($"INSERT INTO {table} (id, a) VALUES (1, 1)");
        var json = TableJson(SmallType).TrimEnd();
        WriteFile("Tables", TableFileName, json[..^1] + ", \"DataDelivery\": { \"ContentFile\": \"lk_t.tabledata\", \"MergeType\": \"Insert/Update\" } }");
        WriteFile("", "lk_t.tabledata", "[ { \"id\": 1, \"a\": 2 } ]");
        var blocker = Block($"UPDATE {table} SET a = a WHERE id = 1");
        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, deliverData: true, settings: new Dictionary<string, string>
        {
            ["Target:LockTimeoutSeconds"] = LockTimeoutSeconds.ToString(),
            ["Target:ContentionRetryAttempts"] = "2",
        }));
        var finishedInTime = deploy.Wait(TimeSpan.FromSeconds(90));
        Release(blocker);
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(finishedInTime, Is.True, "the delivery was still waiting for the lock: the lock timeout was not applied");
            Assert.That(result.Failure?.Kind, Is.EqualTo("lockTimeout"),
                result.Failure?.Error ?? string.Join("\n", result.Log.Where(l => l != null && (l.Contains("lk_t") || l.Contains("eliver")))));
            Assert.That(result.Failure?.Error ?? "", Does.Contain("lk_t").And.Contain("Target:LockTimeoutSeconds").And.Contain("data delivery is not retried"));
        });
    }

    [Test]
    public void AScriptThatRunsTooLong_IsReportedAsACommandTimeoutNamingTheSetting()
    {
        WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
        // A deploy without the script first: on a loaded server the first run's kindling and plan compiles in
        // SchemaSmith's own steps could pass the limit before the script was reached (seen on SQL Server at 5 s).
        Deploy();
        WriteFile("After", "02_rollup.sql", Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "WAITFOR DELAY '00:00:40';",
            Platform.PostgreSQL => "SELECT pg_sleep(40);",
            // MySQL ends a killed SLEEP or BENCHMARK as if it had finished; a killed scan raises 1317, as a real script would.
            _ => "SELECT COUNT(*) FROM information_schema.COLLATIONS a, information_schema.COLLATIONS b, information_schema.COLLATIONS c, information_schema.COLLATIONS d;",
        });

        var result = Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:CommandTimeoutSeconds"] = "10" });

        // One ERROR line for the one stopped script: the line that names the setting. The driver's own text for the timeout
        // ("Execution Timeout Expired", "Exception while reading from stream") went out as a second ERROR line first.
        var errorLines = result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal) && !l.StartsWith(ErrorLogMark, StringComparison.Ordinal)
                                                && l.Contains("02_rollup.sql")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Kind, Is.EqualTo("commandTimeout"), result.Failure?.Error);
            Assert.That(result.Failure?.Error, Does.Contain("02_rollup.sql").And.Contain("Target:CommandTimeoutSeconds").And.Contain("--ResumeQuench"));
            Assert.That(errorLines, Has.Count.EqualTo(1).And.All.Contain("Target:CommandTimeoutSeconds"), string.Join(" | ", errorLines));
        });
    }

    // MySQL and MariaDB end a SLEEP the client killed at the limit as if it had finished, and the driver raised nothing: the
    // script's later statements never ran, the deploy said "Successfully Quenched", and the run-once script was not recorded,
    // so the next deploy ran it again.
    [Test]
    public void AScriptTheEngineEndsQuietlyWhenKilled_IsStillReportedAsACommandTimeout()
    {
        Exec("DROP TABLE IF EXISTS qk_after");
        try
        {
            WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
            Deploy();
            var sleep = Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => "WAITFOR DELAY '00:00:20';",
                Platform.PostgreSQL => "SELECT pg_sleep(20);",
                _ => "DO SLEEP(20);",
            };
            WriteFile("After", "03_nightly.sql", $"{sleep}\nCREATE TABLE qk_after (id INT);");

            var result = Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:CommandTimeoutSeconds"] = "8" });
            var createdByTheKilledRun = AfterTableCount();
            var rerun = Deploy(expectSuccess: false);

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Kind, Is.EqualTo("commandTimeout"),
                    result.Failure?.Error ?? "the deploy reported success for a script the limit stopped: " + string.Join(" | ", result.Log.Where(l => l != null && l.Contains("03_nightly"))));
                Assert.That(result.Failure?.Error ?? "", Does.Contain("03_nightly.sql").And.Contain("Target:CommandTimeoutSeconds"));
                Assert.That(createdByTheKilledRun, Is.EqualTo(0), "the statement after the stopped one ran");
                Assert.That(rerun.Failure?.Error, Is.Null, "the next deploy, with no limit, failed");
                Assert.That(AfterTableCount(), Is.EqualTo(1), "the next deploy did not run the script: the stopped run recorded it as done");
                Assert.That(rerun.Log.Count(l => l != null && l.Contains("Quenching") && l.Contains("03_nightly")), Is.EqualTo(1), "the next deploy runs the script once");
            });
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS qk_after");
        }
    }

    // Stopping a MySQL-family script at the limit kills its session, and the deploy goes on in a new one. The new session had
    // the server's lock wait (a year on MySQL) instead of Target:LockTimeoutSeconds, the default unsupported-feature policy
    // instead of the configured one, and a step-message monitor still reading the old session's id.
    [Test]
    public void AfterAScriptIsStoppedAtTheLimit_TheNewSessionHasTheDeploysSettings()
    {
        if (Platform.GetBasePlatform() != Platform.MySQL)
            Assert.Ignore("Only the MySQL family stops a script by ending its session; SQL Server and PostgreSQL keep it.");
        Exec("DROP TABLE IF EXISTS qk_session");
        Exec("CREATE TABLE qk_session (lock_wait BIGINT, policy VARCHAR(10))");
        try
        {
            WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
            Deploy();
            WriteFile("After", "01_sleep.sql", "DO SLEEP(20);\nSELECT 1;");
            WriteFile("After", "02_record.sql", "INSERT INTO qk_session SELECT @@SESSION.lock_wait_timeout, @schemasmith_unsupported_policy;");

            var result = Deploy(expectSuccess: false, settings: new Dictionary<string, string>
            {
                ["Target:CommandTimeoutSeconds"] = "8",
                ["Target:LockTimeoutSeconds"] = "7",
                ["Target:UnsupportedFeaturePolicy"] = "fail",
            });
            var recorded = Scalar("SELECT CONCAT(COALESCE(lock_wait, 'null'), '/', COALESCE(policy, 'null')) FROM qk_session LIMIT 1")?.ToString();

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Kind, Is.EqualTo("commandTimeout"), result.Failure?.Error);
                Assert.That(recorded ?? "(the script after the stopped one did not run)", Is.EqualTo("7/fail"),
                    "lock wait / unsupported-feature policy of the session the deploy went on in");
            });
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS qk_session");
        }
    }

    private long AfterTableCount() => Convert.ToInt64(Scalar(Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SELECT COUNT(*) FROM sys.tables WHERE name = 'qk_after'",
        Platform.PostgreSQL => "SELECT COUNT(*) FROM pg_class WHERE relname = 'qk_after' AND relkind = 'r'",
        _ => "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'qk_after'",
    }));

    // Through a whole deploy, not only the kindler: Target:LockTimeoutSeconds bounds the wait for another run's kindle. Here
    // another session holds the kindle lock part-way through a kindle (the stamp marked), so this deploy must kindle too.
    [Test]
    public void ADeployWhoseHelpersAnotherRunIsReplacing_WaitsOnlyTheLockTimeout_ThenSaysWhy()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        if (Platform.GetBasePlatform() != Platform.MySQL) connection.ChangeDatabase(MainDb);
        using var holder = connection.CreateCommand();
        Schema.Utility.ForgeKindler.AcquireKindleLock(holder, Platform);
        try
        {
            Schema.Utility.ForgeKindler.WriteStamp(holder, Platform, Schema.Utility.ForgeKindler.KindleInProgressStamp);
            var clock = Stopwatch.StartNew();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:LockTimeoutSeconds"] = "2" }));
            var finishedInTime = deploy.Wait(TimeSpan.FromSeconds(60));
            clock.Stop();
            Schema.Utility.ForgeKindler.ReleaseKindleLock(holder, Platform);
            var result = deploy.Result;

            Assert.Multiple(() =>
            {
                Assert.That(finishedInTime, Is.True, $"the deploy still waited for the kindle lock after {clock.Elapsed.TotalSeconds:F0} s: the setting did not reach it");
                Assert.That(result.Failure?.Error ?? "(the deploy did not stop)", Does.Contain("Waited 2 s for the SchemaSmith kindle lock").And.Contain("Target:LockTimeoutSeconds"));
            });
        }
        finally
        {
            try { Schema.Utility.ForgeKindler.ReleaseKindleLock(holder, Platform); }
            catch (System.Data.Common.DbException) { /* already released */ }
            connection.Dispose();
            // The marked stamp sends the next deploy to kindle again, which puts this build's stamp back.
            Deploy();
        }
    }

    [Test]
    public void ALockReleasedDuringTheRetries_LetsTheChangeThrough()
    {
        WriteFile("Tables", TableFileName, TableJson(BigType));
        var blocker = Block();
        var blockerId = SessionId(blocker);
        // Released once the deploy is seen waiting on it, and one lock timeout later, so at least one attempt has timed
        // out. A fixed delay from the start raced the deploy: on a loaded server it reached the table after the release,
        // never waited, and the retry this test is about never happened.
        var release = Task.Run(() =>
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(90) && Convert.ToInt64(Scalar(WaitingOn(blockerId))) == 0)
                Thread.Sleep(100);
            Thread.Sleep(TimeSpan.FromSeconds(LockTimeoutSeconds + 1));
            Release(blocker);
        });
        DeployResult result;
        try
        {
            result = Deploy(settings: new Dictionary<string, string>
            {
                ["Target:LockTimeoutSeconds"] = LockTimeoutSeconds.ToString(),
                ["Target:ContentionRetryAttempts"] = "10",
            });
        }
        finally
        {
            release.Wait();
        }

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(), Is.EqualTo(BigType).IgnoreCase, "the change landed once the lock was free");
            Assert.That(result.LockWaits.Any(w => w.Attempts >= 2 && w.Outcome == "succeeded"), Is.True,
                "the retried statement is reported: " + string.Join(", ", result.LockWaits.Select(w => $"{w.Step}:{w.Attempts}:{w.Outcome}")));
            Assert.That(result.Log.Where(l => l != null && l.StartsWith("ERROR ")), Is.Empty, "a wait that was retried and got through is not an error");
        });
    }
}
