// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Two deploys of one product to one database at once both ran every run-once migration neither had recorded, and the older
/// release could undo the newer one's changes. A deploy now takes a lock for its product, template and schema in the target
/// database, and a second deploy that finds it held fails that target at once, changing nothing.
/// </summary>
public abstract class ConcurrentDeploySharedTests : ObjectScriptDeployFixture
{
    [Test]
    public void ASecondDeploy_WhileAnotherHoldsTheTarget_FailsAtOnce_RunsNothing_AndAPreviewStillRuns()
    {
        WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
        WriteFile("After", "001_seed.sql", "SELECT 1;");

        using var holder = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform));
        holder.Open();
        using var holderCommand = holder.CreateCommand();
        var key = DeployLock.Key(ProductName, "Main", null);
        Assert.That(DeployLock.TryAcquire(holderCommand, Platform, key), Is.True, "the stand-in for the first deploy takes the lock");
        holderCommand.CommandText = Platform.GetBasePlatform() switch
        {
            Schema.Domain.Platform.SqlServer => "SELECT @@SPID",
            Schema.Domain.Platform.PostgreSQL => "SELECT pg_backend_pid()",
            _ => "SELECT CONNECTION_ID()"
        };
        var holderSession = System.Convert.ToInt64(holderCommand.ExecuteScalar());
        var endIt = Platform.GetBasePlatform() == Schema.Domain.Platform.PostgreSQL ? $"SELECT pg_terminate_backend({holderSession});" : $"KILL {holderSession};";
        try
        {
            var refused = Deploy(expectSuccess: false);
            var preview = Deploy(whatIf: true);
            Assert.Multiple(() =>
            {
                Assert.That(refused.Failure?.Error, Does.Contain($"Another deploy of product '{ProductName}'").And.Contain($"This deploy changed nothing in {MainDb}"));
                // A deploy stopped while it waited leaves its session holding the lock; the refusal names it and how to end it.
                Assert.That(refused.Failure?.Error, Does.Contain($"The lock is held by session {holderSession}").And.Contain(endIt),
                    "the refusal names the session holding the lock and the statement that ends it");
                Assert.That(refused.Failure?.Kind, Is.EqualTo("deployLocked"));
                Assert.That(refused.Log, Has.None.Contains("--WriteDebugSql"), "a lock refusal ran no SQL, so there is none to debug");
                Assert.That(refused.Log, Has.None.Contains("001_seed.sql"), "no migration script ran");
                Assert.That(preview.Failure, Is.Null, "a preview changes nothing and takes no lock");
            });
        }
        finally
        {
            DeployLock.Release(holderCommand, Platform, key);
        }

        var after = Deploy();
        Assert.That(after.Log, Has.Some.Contains("001_seed.sql"), "with the lock free, the deploy runs the script");
    }

    // A run that is not resuming starts its target's checkpoint fresh, deleting the file, and it did so before taking the
    // deploy lock: a second deploy the lock refused deleted the resume point of the deploy that held it.
    [Test]
    public void ASecondDeploy_TheLockRefuses_LeavesTheCheckpointOfTheDeployThatHoldsIt()
    {
        WritePackage("""{ "FolderPath": "After", "QuenchSlot": "After" }""", "After");
        WriteFile("After", "001_seed.sql", "SELECT 1;");
        var checkpointDir = System.IO.Path.Join(System.IO.Path.GetTempPath(), $"Checkpoint_{System.Guid.NewGuid():N}");
        new Schema.Checkpointing.FileCheckpointManager(checkpointDir).MarkStepCompleted(new Schema.Checkpointing.TrackingScope
        {
            ProductName = ProductName, TemplateName = "Main", Server = "127.0.0.1", DatabaseName = MainDb, SchemaName = ""
        }, "MissingTablesAndColumns");
        var before = System.IO.Directory.GetFiles(checkpointDir, "*", System.IO.SearchOption.AllDirectories);

        using var holder = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform));
        holder.Open();
        using var holderCommand = holder.CreateCommand();
        var key = DeployLock.Key(ProductName, "Main", null);
        Assert.That(DeployLock.TryAcquire(holderCommand, Platform, key), Is.True, "the stand-in for the first deploy takes the lock");
        try
        {
            var refused = Deploy(expectSuccess: false, checkpointDir: checkpointDir);
            Assert.Multiple(() =>
            {
                Assert.That(before, Has.Length.EqualTo(1), "setup: the holder's checkpoint was written");
                Assert.That(refused.Failure?.Kind, Is.EqualTo("deployLocked"), "setup: the second deploy was refused by the lock");
                Assert.That(System.IO.Directory.GetFiles(checkpointDir, "*", System.IO.SearchOption.AllDirectories), Is.EquivalentTo(before),
                    "the refused deploy deleted the checkpoint of the deploy holding the lock");
            });
        }
        finally
        {
            DeployLock.Release(holderCommand, Platform, key);
            if (System.IO.Directory.Exists(checkpointDir)) System.IO.Directory.Delete(checkpointDir, true);
        }
    }

    // A deploy stopped while its statement runs (Ctrl-C) ends its own sessions on the way out: a session whose client has
    // gone lives on until its statement ends, on MySQL and MariaDB holding the deploy lock (the next deploy was refused as a
    // second one), on PostgreSQL going on to make its change after the deploy had gone. SQL Server ends it itself.
    [Test]
    public void AStoppedDeploy_EndsItsOwnSession_SoTheNextDeployIsNotLockedOut()
    {
        if (Platform.GetBasePlatform() == Platform.SqlServer) Assert.Ignore("SQL Server ends a gone client's session itself.");
        var postgres = Platform.GetBasePlatform() == Platform.PostgreSQL;
        WritePackage("""{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        WriteFile("Before Scripts", "001_wait.sql", postgres ? "SELECT pg_sleep(120);" : "SELECT SLEEP(120);");
        var deploy = System.Threading.Tasks.Task.Run(() => Deploy(expectSuccess: false));

        using var watcher = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform) + ";Pooling=false");
        watcher.Open();
        using var watch = watcher.CreateCommand();
        watch.CommandText = postgres
            ? "SELECT COUNT(*) FROM pg_stat_activity WHERE query LIKE 'SELECT pg_sleep(120)%' AND state = 'active'"
            : "SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE INFO LIKE 'SELECT SLEEP(120)%'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (System.Convert.ToInt64(watch.ExecuteScalar()) == 0 && waiting.Elapsed < System.TimeSpan.FromSeconds(60) && !deploy.IsCompleted)
            System.Threading.Thread.Sleep(200);
        Assert.That(System.Convert.ToInt64(watch.ExecuteScalar()), Is.EqualTo(1), "setup: the deploy is running its waiting script");

        var ended = LiveDeploySessions.EndAll();
        // A stop holds for the rest of its run; this process runs further tests, so the next one starts unstopped.
        LiveDeploySessions.BeginRun();

        var key = DeployLock.Key(ProductName, "Main", null);
        var free = false;
        for (var tries = System.Diagnostics.Stopwatch.StartNew(); !free && tries.Elapsed < System.TimeSpan.FromSeconds(10); System.Threading.Thread.Sleep(200))
        {
            free = DeployLock.TryAcquire(watch, Platform, key);
            if (free) DeployLock.Release(watch, Platform, key);
        }
        Assert.Multiple(() =>
        {
            Assert.That(ended, Is.GreaterThanOrEqualTo(1), "no session of the deploy was ended");
            Assert.That(free, Is.True, "the stopped deploy's session still holds the deploy lock");
            Assert.That(deploy.Wait(System.TimeSpan.FromSeconds(30)), Is.True, "the stopped deploy did not end");
        });
    }

    // SQL Server and PostgreSQL run a deploy on several sessions, and the deploy lock is on one of them: with that one gone
    // (killed, ended by an admin, a dropped connection), the deploy's other sessions go on running their statements. Each
    // holds the work lock while it works, so until such a session ends the next deploy is refused, naming it and the
    // statement that ends it.
    [Test]
    public void ASessionAnotherDeployLeftWorking_KeepsTheNextDeployOut_NamingIt()
    {
        if (Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("MySQL and MariaDB run a deploy's work on the one session that holds its lock.");
        var postgres = Platform.GetBasePlatform() == Platform.PostgreSQL;
        using var orphan = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform) + ";Pooling=false");
        orphan.Open();
        using var orphanCommand = orphan.CreateCommand();
        var key = DeployLock.Key(ProductName, "Main", null);
        DeployLock.JoinWork(orphanCommand, Platform, key);
        var pid = DeployLock.SessionId(orphanCommand, Platform);
        DeployResult refused;
        try
        {
            refused = Deploy(expectSuccess: false);
        }
        finally
        {
            DeployLock.LeaveWork(orphanCommand, Platform, key);
        }
        var after = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Kind, Is.EqualTo("deployLocked"), "a deploy ran while another deploy's session was still working");
            Assert.That(refused.Failure?.Error, Does.Contain($"The lock is held by session {pid}").And.Contain(postgres ? $"SELECT pg_terminate_backend({pid});" : $"KILL {pid};"),
                "the refusal did not name the working session and the statement that ends it");
            Assert.That(after.Failure, Is.Null, "with the session gone the next deploy was still refused: the deploy's own sessions keep the work lock past it");
        });
    }

    // SQL Server and PostgreSQL: a deploy's main session ended under it (killed, ended by an admin) is reopened and takes the
    // deploy lock back. Its own working sessions still held the work lock, so the take always failed: the deploy reported it
    // had lost the lock, named one of its own sessions as the holder with the statement that ends it, and the script's own
    // error was not reported at all.
    [Test]
    public void AMainSessionEndedUnderTheDeploy_ReportsTheScriptsOwnError_AndNamesNoSessionOfItsOwn()
    {
        if (Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("MySQL and MariaDB run a deploy's work on the one session that holds its lock.");
        var postgres = Platform.GetBasePlatform() == Platform.PostgreSQL;
        WritePackage("""{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        DropMarkers("c1_main_done");
        WriteFile("Before Scripts", "001_wait.sql", WaitUnless("c1_main_done"));

        using var watcher = Watcher();
        var deploy = System.Threading.Tasks.Task.Run(() => Deploy(expectSuccess: false));
        EndTheSessionWaitingOn(watcher, "c1_main_done", deploy);
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Not.Null, "the deploy's script was stopped, so the deploy fails");
            Assert.That(result.Failure?.Kind, Is.Not.EqualTo("deployLocked"), "the deploy took its lock back; the failure is the script's");
            Assert.That(result.Failure?.Error, Does.Contain("001_wait.sql").And.Contain(postgres ? "57P01" : "kill state"), "the script's own error is what the summary carries");
            Assert.That(result.Failure?.Error, Does.Not.Contain("deploy lock"));
            foreach (var line in result.Log.Prepend(result.Failure?.Error))
                Assert.That(line ?? "", Does.Not.Contain("KILL ").And.Not.Contain("pg_terminate_backend"), "no session is named to be ended");
        });
    }

    // A working session that is reopened joins the work lock again under a new server session. The main session, reopened
    // later in the same deploy, must count that new session as its own when it takes the deploy lock back.
    [Test]
    public void AWorkingSessionReopened_IsStillTheDeploysOwn_WhenTheMainSessionTakesTheLockBack()
    {
        if (Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("MySQL and MariaDB run a deploy's work on the one session that holds its lock.");
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects" }, { "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "Views", "After Scripts");
        DropMarkers("c1_worker_done", "c1_after_done");
        WriteFile("Views", "001_wait.sql", WaitUnless("c1_worker_done"));
        WriteFile("After Scripts", "001_wait.sql", WaitUnless("c1_after_done"));

        using var watcher = Watcher();
        // SQL Server gives a new session the lowest free id, so the reopened working session would get the ended one's id back
        // and the case would not be tested. A spare session opened first holds a lower id; it is closed just before the
        // working session is ended, so the reopen takes the spare's id instead.
        var spare = Watcher();
        var deploy = System.Threading.Tasks.Task.Run(() => Deploy(expectSuccess: false));
        var worker = EndTheSessionWaitingOn(watcher, "c1_worker_done", deploy, beforeEnding: () => CloseAndWait(watcher, spare));
        string holders = null;
        var main = EndTheSessionWaitingOn(watcher, "c1_after_done", deploy, beforeEnding: () => holders = LockHolders(watcher));
        var result = deploy.Result;

        Assert.Multiple(() =>
        {
            Assert.That(main, Is.Not.EqualTo(worker), "setup: the two scripts ran on different sessions");
            Assert.That(holders.Split(',').Select(long.Parse), Does.Not.Contain(worker),
                $"setup: the reopened working session has a new id (holders {holders}, the ended one was {worker})");
            Assert.That(result.Failure?.Kind, Is.Not.EqualTo("deployLocked"), "the deploy took its lock back beside its own reopened working session");
            Assert.That(result.Failure?.Error ?? "", Does.Not.Contain("deploy lock"));
            foreach (var line in result.Log.Prepend(result.Failure?.Error))
                Assert.That(line ?? "", Does.Not.Contain("KILL ").And.Not.Contain("pg_terminate_backend"), "no session is named to be ended");
        });
    }

    protected void DropMarkers(params string[] markers)
    {
        foreach (var marker in markers)
            Exec(Platform.GetBasePlatform() == Platform.PostgreSQL ? $"DROP TABLE IF EXISTS public.{marker}" : $"DROP TABLE IF EXISTS dbo.{marker}");
    }

    // The sessions holding this database's application locks (SQL Server) or advisory locks (PostgreSQL), comma-separated.
    private string LockHolders(System.Data.IDbConnection watcher)
    {
        using var command = watcher.CreateCommand();
        command.CommandText = Platform.GetBasePlatform() == Platform.PostgreSQL
            ? "SELECT string_agg(DISTINCT pid::text, ',') FROM pg_locks WHERE locktype = 'advisory' AND granted AND pid <> pg_backend_pid() "
              + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"
            : "SELECT STRING_AGG(CAST(request_session_id AS VARCHAR(10)), ',') FROM (SELECT DISTINCT request_session_id FROM sys.dm_tran_locks "
              + "WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND request_status = 'GRANT' AND request_session_id <> @@SPID) h";
        return System.Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    // Closes the connection and waits until the server has let its session go, so its id is free.
    private void CloseAndWait(System.Data.IDbConnection watcher, System.Data.IDbConnection connection)
    {
        long id;
        using (var c = connection.CreateCommand()) id = DeployLock.SessionId(c, Platform);
        connection.Dispose();
        using var command = watcher.CreateCommand();
        command.CommandText = Platform.GetBasePlatform() == Platform.PostgreSQL
            ? $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {id}"
            : $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = {id}";
        for (var i = 0; i < 100 && System.Convert.ToInt64(command.ExecuteScalar()) != 0; i++) System.Threading.Thread.Sleep(50);
    }

    // A script that waits until the test creates the marker table, so it runs long the first time and at once when retried.
    protected string WaitUnless(string marker) => Platform.GetBasePlatform() == Platform.PostgreSQL
        ? $"SELECT pg_sleep(CASE WHEN to_regclass('public.{marker}') IS NULL THEN 120 ELSE 0 END);"
        : $"IF OBJECT_ID('dbo.{marker}') IS NULL WAITFOR DELAY '00:02:00';";

    // A connection of the test's own, opened before the deploy starts.
    protected System.Data.IDbConnection Watcher()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform) + ";Pooling=false");
        connection.Open();
        return connection;
    }

    // Ends the session running the script that waits on the marker, as an admin would, once the marker that lets the
    // deploy's retry of that script through exists. Returns its id.
    protected long EndTheSessionWaitingOn(System.Data.IDbConnection watcher, string marker, System.Threading.Tasks.Task<DeployResult> deploy, System.Action beforeEnding = null)
    {
        var postgres = Platform.GetBasePlatform() == Platform.PostgreSQL;
        using var command = watcher.CreateCommand();
        command.CommandText = postgres
            ? $"SELECT pid FROM pg_stat_activity WHERE state = 'active' AND query LIKE '%{marker}%' AND pid <> pg_backend_pid() LIMIT 1"
            : "SELECT TOP 1 r.session_id FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t "
              + $"WHERE t.text LIKE '%{marker}%' AND r.session_id <> @@SPID";
        object found = null;
        for (var waiting = System.Diagnostics.Stopwatch.StartNew(); (found is null or System.DBNull) && waiting.Elapsed < System.TimeSpan.FromSeconds(60) && !deploy.IsCompleted;
             System.Threading.Thread.Sleep(200))
            found = command.ExecuteScalar();
        Assert.That(found, Is.Not.Null.And.Not.TypeOf<System.DBNull>(), $"setup: the deploy is running the script that waits on {marker}"
            + (deploy.IsCompleted ? $"; the deploy ended: {deploy.Result.Failure?.Error}\n{string.Join("\n", deploy.Result.Log)}" : ""));
        var id = System.Convert.ToInt64(found);
        beforeEnding?.Invoke();
        // The marker first: the running script has already read it as missing and keeps waiting until it is ended, while the
        // deploy's retry, which can start as soon as the session ends, must find it there or it waits its full time again.
        command.CommandText = postgres ? $"CREATE TABLE public.{marker} (i int)" : $"CREATE TABLE dbo.{marker} (i INT)";
        command.ExecuteNonQuery();
        command.CommandText = postgres ? $"SELECT pg_terminate_backend({id})" : $"KILL {id}";
        command.ExecuteNonQuery();
        // The timeout form, pg_terminate_backend(pid, timeout), arrived in PostgreSQL 14; wait for the session to be gone here.
        if (postgres)
        {
            command.CommandText = $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {id}";
            for (var i = 0; i < 100 && System.Convert.ToInt32(command.ExecuteScalar()) != 0; i++) System.Threading.Thread.Sleep(100);
        }
        return id;
    }

    // A script that switches database and does not switch back is followed by a switch back to the target. Only "USE " with a
    // space was seen as one: USE`db`, USE[db] or USE and a tab left the session in the other database, so the deploy said it
    // had lost its lock, took a second one, warned that it could not read the change audit, and ran the next script there.
    // A comment straight after USE, with no space before it, is a form too.
    [TestCase("tab")]
    [TestCase("quoted")]
    [TestCase("block comment")]
    [TestCase("line comment")]
    [TestCase("hash comment")]
    public void AScriptThatSwitchesDatabase_InAnyForm_IsSwitchedBack_AndTheRestOfTheDeployRunsInTheTarget(string form)
    {
        var basePlatform = Platform.GetBasePlatform();
        if (basePlatform == Platform.PostgreSQL) Assert.Ignore("A PostgreSQL session cannot change database.");
        var mysql = basePlatform == Platform.MySQL;
        const string other = "use_switch_other";
        const string landed = "use_switch_landed";
        string TablesNamed(string database) => mysql
            ? $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{database}' AND TABLE_NAME = '{landed}'"
            : $"SELECT COUNT(*) FROM [{database}].sys.tables WHERE name = '{landed}'";
        try
        {
            Exec(mysql ? $"CREATE DATABASE IF NOT EXISTS {other}" : $"IF DB_ID('{other}') IS NULL CREATE DATABASE [{other}]");
            Exec(mysql ? $"DROP TABLE IF EXISTS `{MainDb}`.{landed}" : $"DROP TABLE IF EXISTS [{MainDb}].dbo.{landed}");
            WritePackage("""{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
            if (form == "hash comment" && !mysql) Assert.Ignore("Only MySQL and MariaDB read # as a comment.");
            var use = form switch
            {
                "tab" => $"USE\t{other};",
                "block comment" => $"USE/*the other one*/{other};",
                "line comment" => $"USE-- the other one\n{other};",
                "hash comment" => $"USE#the other one\n{other};",
                _ => mysql ? $"USE`{other}`;" : $"USE[{other}];"
            };
            // Names of its own per case: an After script that ran is recorded, and would not run again in the next case.
            WriteFile("After Scripts", $"001_switch_{form.Replace(' ', '_')}.sql", use + "\nSELECT 1;");
            WriteFile("After Scripts", $"002_land_{form.Replace(' ', '_')}.sql", $"CREATE TABLE {landed} (i INT);");

            var result = Deploy();

            Assert.Multiple(() =>
            {
                Assert.That(result.Log, Has.None.Contains("had lost it"), "the deploy kept its lock");
                Assert.That(result.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, "no warning or error");
                Assert.That(Count(TablesNamed(MainDb)), Is.EqualTo(1), "the next script ran in the target database");
                Assert.That(Count(TablesNamed(other)), Is.EqualTo(0), "and not in the one the script switched to");
            });
        }
        finally
        {
            Exec(mysql ? $"DROP TABLE IF EXISTS `{MainDb}`.{landed}" : $"DROP TABLE IF EXISTS [{MainDb}].dbo.{landed}");
            Exec(mysql ? $"DROP DATABASE IF EXISTS {other}" : $"IF DB_ID('{other}') IS NOT NULL BEGIN ALTER DATABASE [{other}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{other}]; END");
        }
    }

    // A script with "use" anywhere in it, a comment included, had PostgreSQL's deploy reopen its connection. The deploy finished
    // on another session, the one holding the lock went back to the pool still holding it, and the next deploy was refused.
    [Test]
    public void AScriptThatSaysUse_LeavesTheTargetFree_ForTheNextDeploy()
    {
        WritePackage("""{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        WriteFile("Before Scripts", "001_note.sql", "-- Use a plain select here.\nSELECT 1;");
        Deploy();

        // A fresh session: every engine's deploy lock is re-entrant, so a pooled session that still held it would be granted it again.
        using var next = DbConnectionFactory.ForPlatform(Platform)
            .GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform) + ";Pooling=false");
        next.Open();
        using var nextCommand = next.CreateCommand();
        var key = DeployLock.Key(ProductName, "Main", null);
        var free = DeployLock.TryAcquire(nextCommand, Platform, key);
        if (free) DeployLock.Release(nextCommand, Platform, key);
        Assert.That(free, Is.True, "the finished deploy released the target, so the next one can take it");
    }
}
