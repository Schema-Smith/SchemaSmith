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

    // 3.9 MB of ordinary statements were too long to read for a CALL in the time allowed, so a session was not confirmed even
    // when the batch did call a routine.
    [Test]
    public void ALongBatch_IsReadForACallToItsEnd()
    {
        var (other, running, id) = StartAnotherSession();
        try
        {
            using var scriptConnection = new MySqlConnection(MainConnectionString);
            scriptConnection.Open();
            var batch = new System.Text.StringBuilder();
            while (batch.Length < 4_000_000) batch.Append("; /* c */ INSERT INTO t VALUES (1)\n");

            int outcome = 0;
            string notStopped = null;
            Assert.DoesNotThrow(() => outcome = ScriptStatement.KillIfBusy(scriptConnection, id, batch.ToString(), out notStopped));

            Assert.Multiple(() =>
            {
                Assert.That(SessionsWithId(id), Is.EqualTo(1), "a session not confirmed as the script's was killed");
                Assert.That(outcome, Is.EqualTo(ScriptStatement.Unstoppable));
                Assert.That(notStopped, Is.EqualTo(ScriptStatement.NotConfirmedOurs));
            });

            outcome = ScriptStatement.KillIfBusy(scriptConnection, id, batch.Append("; CALL a_routine();").ToString(), out notStopped);
            Assert.Multiple(() =>
            {
                Assert.That(outcome, Is.EqualTo(ScriptStatement.Stopping), "the batch calls a routine, so its session is the script's");
                Assert.That(SessionsWithId(id), Is.Zero);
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

    // Inside a procedure the session shows the procedure's statement, not the CALL the script sent: the session was taken for
    // someone else's and left running, the driver's own timeout ended only the statement inside, and the rest of the script ran.
    [Test]
    public void AScriptThatCallsAProcedure_IsStoppedOnTheServerAtTheLimit()
    {
        using var connection = new MySqlConnection(MainConnectionString);
        connection.Open();
        Run(connection, "DROP PROCEDURE IF EXISTS ssi_sleep; DROP TABLE IF EXISTS ssi_never");
        Run(connection, "CREATE PROCEDURE ssi_sleep() BEGIN DO SLEEP(30); END");
        try
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 2;
            string warning = null;
            ScriptTimeoutException stopped = null;

            try { ScriptStatement.Execute(command, "CALL ssi_sleep();\nCREATE TABLE ssi_never (id INT);", w => warning = w); }
            catch (ScriptTimeoutException e) { stopped = e; }

            using var check = new MySqlConnection(MainConnectionString);
            check.Open();
            var laterStatementRan = Scalar(check, "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ssi_never'") > 0;
            Assert.Multiple(() =>
            {
                Assert.That(stopped, Is.Not.Null, $"the script was not stopped at the limit; warning: {warning ?? "(none)"}");
                Assert.That(stopped?.StoppedAtTheClientOnly, Is.Not.True, $"the session was not stopped on the server: {stopped?.Message}");
                Assert.That(laterStatementRan, Is.False, "the statement after the CALL ran");
            });
        }
        finally
        {
            using var cleanup = new MySqlConnection(MainConnectionString);
            cleanup.Open();
            Run(cleanup, "DROP PROCEDURE IF EXISTS ssi_sleep; DROP TABLE IF EXISTS ssi_never");
        }
    }

    private static void Run(MySqlConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(MySqlConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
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
