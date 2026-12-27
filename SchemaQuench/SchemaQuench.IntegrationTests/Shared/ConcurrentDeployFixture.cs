// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// What the tests of a deploy whose sessions are ended under it share. It holds no test, so an engine can give one of
/// them a fixture of its own.
/// </summary>
public abstract class ConcurrentDeployFixture : ObjectScriptDeployFixture
{
    // A working session that is reopened joins the work lock again under a new server session. The main session, reopened
    // later in the same deploy, must count that new session as its own when it takes the deploy lock back.
    protected void AssertAReopenedWorkingSessionIsStillTheDeploysOwn()
    {
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects" }, { "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "Views", "After Scripts");
        DropMarkers("reopen_worker_done", "reopen_after_done");
        WriteFile("Views", "001_wait.sql", WaitUnless("reopen_worker_done"));
        WriteFile("After Scripts", "001_wait.sql", WaitUnless("reopen_after_done"));

        using var watcher = Watcher();
        // SQL Server gives a new session the lowest free id, so the reopened working session would get the ended one's id back
        // and the case would not be tested. A spare session opened first holds a lower id; it is closed just before the
        // working session is ended, so the reopen takes the spare's id instead. Sessions earlier fixtures left in this process's
        // pool have the lowest ids, and the deploy would work on one of them, so they go first.
        if (Platform.GetBasePlatform() == Platform.SqlServer) EmptyThePool(watcher);
        var spare = Watcher();
        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
        var worker = EndTheSessionWaitingOn(watcher, "reopen_worker_done", deploy, beforeEnding: () => CloseAndWait(watcher, spare));
        string holders = null;
        var main = EndTheSessionWaitingOn(watcher, "reopen_after_done", deploy, beforeEnding: () => holders = LockHolders(watcher));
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

    private static void EmptyThePool(System.Data.IDbConnection watcher)
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        using var command = watcher.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE host_process_id = (SELECT host_process_id FROM sys.dm_exec_sessions WHERE session_id = @@SPID)";
        var before = -1L;
        for (var i = 0; i < 40; i++)
        {
            var now = System.Convert.ToInt64(command.ExecuteScalar());
            if (now == before) return;
            before = now;
            System.Threading.Thread.Sleep(250);
        }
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
        ServerSession.End(command, Platform, id);
        return id;
    }
}
