// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Stopping a MySQL-family script at Target:CommandTimeoutSeconds kills its session by id from a second connection. Behind a
/// connection proxy, or through a multi-host connection string, that connection can reach another server, where the same
/// id names someone else's session. So the session is killed only once it is confirmed as the script's own: the same user
/// from the same host, in its database, running a statement of the script.
/// </summary>
[NonParallelizable]
public abstract class ScriptStopIdentitySharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private const string Sleep = "DO SLEEP(30)";

    // Another session of the same account, in the same database, running a statement that is not the script's.
    private (MySqlConnection Connection, Task Running, long Id) StartAnotherSession()
    {
        var other = new MySqlConnection(MainConnectionString);
        other.Open();
        long id;
        using (var command = other.CreateCommand())
        {
            command.CommandText = "SELECT CONNECTION_ID()";
            id = Convert.ToInt64(command.ExecuteScalar());
        }
        var running = Task.Run(() =>
        {
            using var command = other.CreateCommand();
            command.CommandTimeout = 60;
            command.CommandText = Sleep;
            try { command.ExecuteNonQuery(); }
            catch (MySqlException) { /* killed: the outcome is read from the server */ }
        });
        Thread.Sleep(1500);
        return (other, running, id);
    }

    private long SessionsWithId(long id)
    {
        using var connection = new MySqlConnection(MainConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {id}";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [Test]
    public void ASessionRunningAnotherStatement_IsNotKilled_AndTheStopSaysWhy()
    {
        var (other, running, id) = StartAnotherSession();
        try
        {
            using var scriptConnection = new MySqlConnection(MainConnectionString);
            scriptConnection.Open();

            var outcome = ScriptStatement.KillIfBusy(scriptConnection, id, "UPDATE accounts SET balance = 0;\nSELECT 1;", out var notStopped);

            Assert.Multiple(() =>
            {
                Assert.That(SessionsWithId(id), Is.EqualTo(1), "a session that is not the script's was killed");
                Assert.That(notStopped, Is.EqualTo(ScriptStatement.NotConfirmedOurs));
                Assert.That(outcome, Is.Not.EqualTo(ScriptStatement.Stopping), "reported as killed");
            });
        }
        finally
        {
            KillQuietly(id);
            running.Wait(TimeSpan.FromSeconds(30));
            other.Dispose();
        }
    }

    [Test]
    public void TheScriptsOwnSession_IsKilled()
    {
        var (other, running, id) = StartAnotherSession();
        try
        {
            using var scriptConnection = new MySqlConnection(MainConnectionString);
            scriptConnection.Open();

            var outcome = ScriptStatement.KillIfBusy(scriptConnection, id, Sleep + ";\nCREATE TABLE never_created (id INT);", out var notStopped);

            Assert.Multiple(() =>
            {
                Assert.That(SessionsWithId(id), Is.EqualTo(0), "the script's own session was left running");
                Assert.That(notStopped, Is.Null);
                Assert.That(outcome, Is.EqualTo(ScriptStatement.Stopping));
            });
        }
        finally
        {
            KillQuietly(id);
            running.Wait(TimeSpan.FromSeconds(30));
            other.Dispose();
        }
    }

    private void KillQuietly(long id)
    {
        try
        {
            using var connection = new MySqlConnection(MainConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"KILL {id}";
            command.ExecuteNonQuery();
        }
        catch (MySqlException) { /* already gone */ }
    }
}
