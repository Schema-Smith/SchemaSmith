// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// SQL Server and PostgreSQL: a deploy's main session that is reopened mid-run takes the deploy lock back while the deploy's
/// own working sessions hold the work lock. The proof the first take makes (no session holds the work lock) can never hold
/// then, so the retake always failed and the deploy stopped, naming one of its own sessions as the holder.
/// </summary>
[NonParallelizable]
public abstract class DeployLockMainRetakeSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection Open()
    {
        // Unpooled: a session a test ends is never handed to the next one.
        var unpooled = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = MainConnectionString };
        unpooled["Pooling"] = false;
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(unpooled.ConnectionString);
        connection.Open();
        return connection;
    }

    // The session is ended at the server, as a terminated one is, and is gone before the test goes on.
    private void End(IDbConnection connection)
    {
        long id;
        using (var c = connection.CreateCommand()) id = DeployLock.SessionId(c, Platform);
        using (var admin = Open())
        using (var c = admin.CreateCommand())
        {
            c.CommandText = Platform == Platform.SqlServer ? $"KILL {id}" : $"SELECT pg_terminate_backend({id}, 10000)";
            c.ExecuteNonQuery();
            c.CommandText = Platform == Platform.SqlServer
                ? $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = {id}"
                : $"SELECT COUNT(*) FROM pg_stat_activity WHERE pid = {id}";
            for (var i = 0; i < 100 && Convert.ToInt32(c.ExecuteScalar()) != 0; i++) System.Threading.Thread.Sleep(100);
        }
        try { connection.Dispose(); } catch (System.Data.Common.DbException) { /* already ended */ }
    }

    private static string Key() => DeployLock.Key("MainRetake", "Main", Guid.NewGuid().ToString("N"));

    [Test]
    public void AReopenedMainSession_TakesTheLockBack_WhileOnlyItsOwnWorkingSessionsHoldTheWorkLock()
    {
        var key = Key();
        var main = Open();
        using var worker = Open();
        using var workerCommand = worker.CreateCommand();
        using (var c = main.CreateCommand()) Assert.That(DeployLock.TryAcquire(c, Platform, key), Is.True, "setup: the deploy takes its lock");
        DeployLock.JoinWork(workerCommand, Platform, key);
        var workerId = DeployLock.SessionId(workerCommand, Platform);
        End(main);

        using var reopened = Open();
        using var command = reopened.CreateCommand();
        try
        {
            var result = DeployLock.Retake(command, Platform, key, [workerId]);
            Assert.Multiple(() =>
            {
                Assert.That(result.Outcome, Is.EqualTo(RetakeOutcome.Retaken));
                Assert.That(DeployLock.StillHeld(command, Platform, key), Is.True, "the reopened main holds the deploy lock again");
            });
        }
        finally
        {
            DeployLock.Release(command, Platform, key);
            DeployLock.LeaveWork(workerCommand, Platform, key);
        }
    }

    [Test]
    public void AReopenedMainSession_IsRefused_NamingAnotherDeploysSession_AndKeepsNothing()
    {
        var key = Key();
        var main = Open();
        using var worker = Open();
        using var workerCommand = worker.CreateCommand();
        using var stranger = Open();
        using var strangerCommand = stranger.CreateCommand();
        using (var c = main.CreateCommand()) Assert.That(DeployLock.TryAcquire(c, Platform, key), Is.True, "setup: the deploy takes its lock");
        DeployLock.JoinWork(workerCommand, Platform, key);
        DeployLock.JoinWork(strangerCommand, Platform, key);
        var workerId = DeployLock.SessionId(workerCommand, Platform);
        var strangerId = DeployLock.SessionId(strangerCommand, Platform);
        End(main);

        using var reopened = Open();
        using var command = reopened.CreateCommand();
        try
        {
            var result = DeployLock.Retake(command, Platform, key, [workerId]);
            Assert.Multiple(() =>
            {
                Assert.That(result.Outcome, Is.EqualTo(RetakeOutcome.HeldByAnother));
                Assert.That(result.Holder, Is.EqualTo(strangerId), "the session named is the other deploy's");
                Assert.That(DeployLock.StillHeld(command, Platform, key), Is.False, "the deploy lock it took to look is given back");
                Assert.That(DeployLock.HolderSession(command, Platform, key, [workerId]), Does.Contain($"session {strangerId}").And.Not.Contain($"session {workerId}"));
            });
        }
        finally
        {
            DeployLock.LeaveWork(workerCommand, Platform, key);
            DeployLock.LeaveWork(strangerCommand, Platform, key);
        }
    }

    // A reopened session holds nothing, and releasing what it does not hold is not an error.
    [Test]
    public void ReleasingOnASessionThatDoesNotHoldTheLock_RaisesNothing()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        Assert.DoesNotThrow(() => DeployLock.Release(command, Platform, Key()));
    }
}
