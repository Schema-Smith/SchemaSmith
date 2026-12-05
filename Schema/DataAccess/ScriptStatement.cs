// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using MySqlConnector;
using Npgsql;

namespace Schema.DataAccess;

/// <summary>
/// Runs one statement of a script on the command's connection.
/// </summary>
public static class ScriptStatement
{
    private static readonly Regex BeginAtomic = new(@"\bBEGIN\s+ATOMIC\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, System.TimeSpan.FromSeconds(1));

    /// <returns>True when the statement left the command on a new session (MySQL family, stopped at the limit): the caller
    /// sets the database and any session lock again.</returns>
    /// <param name="warn">Told when a MySQL-family statement ran past the limit and could not be stopped.</param>
    public static bool Execute(IDbCommand command, string statement, Action<string> warn = null)
    {
        if (command.Connection is MySqlConnection mySql && command.CommandTimeout > 0)
            return ExecuteStoppingTheWholeBatchAtTheLimit(command, mySql, statement, warn);
        // Npgsql splits a command's text at its semicolons to send each statement on its own, and it does not know a
        // SQL-standard routine body (BEGIN ATOMIC ... END, PostgreSQL 14), so the routine arrived in pieces and failed with
        // "syntax error at end of input". A batch command is sent as written; PostgreSqlStatementSplitter has already made
        // the statement one statement.
        if (command is NpgsqlCommand npgsql && BeginAtomic.IsMatch(statement))
        {
            using var batch = new NpgsqlBatch(npgsql.Connection, npgsql.Transaction) { Timeout = npgsql.CommandTimeout };
            batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
            command.CommandText = statement;
            batch.ExecuteNonQuery();
            return false;
        }
        command.CommandText = statement;
        command.ExecuteNonQuery();
        return false;
    }

    // Running: no decision yet. Stopping: the limit passed and the tool is deciding, or killed the session mid-batch. Spared:
    // the session was idle, its batch finished, and it was left alone. Unstoppable: no second session to kill it from.
    // KilledIdle: killed, but idle at the instant of the kill, so its batch had finished.
    private const int Running = 0, Returned = 1, Stopping = 2, Spared = 3, Unstoppable = 4, KilledIdle = 5;
    // The driver's own timeout, past the tool's, ends the call if the tool's kill cannot be sent (no second session).
    private const int BackstopSeconds = 5;

    // MySqlConnector's own timeout sends KILL QUERY, which ends only the statement running: the server went on to run the
    // batch's later statements, and a SLEEP it ended raised nothing at all, so a stopped script read as quenched. Killing the
    // connection ends the whole batch (measured on MySQL 8.0 and MariaDB 10.6).
    //
    // What the server saw at the instant of the kill decides, not the clock. A session idle then had finished its batch: killed,
    // its replies were cut off, and a script that ran in full read as stopped (9 of 40 runs ending near the limit on MySQL 8.0
    // with a kill sent blind; 2 of 40 with the state read one round trip before it). So the state is read in the same packet
    // as the kill, and only a session busy at that instant is reported stopped.
    private static bool ExecuteStoppingTheWholeBatchAtTheLimit(IDbCommand command, MySqlConnection connection, string statement, Action<string> warn)
    {
        var limit = command.CommandTimeout;
        var serverThread = connection.ServerThread;
        var state = Running;
        var timer = new Timer(_ =>
        {
            // A call that has returned is left alone.
            if (Interlocked.CompareExchange(ref state, Stopping, Running) != Running) return;
            var outcome = KillIfBusy(connection, serverThread);
            if (outcome != Stopping) Volatile.Write(ref state, outcome);
        }, null, TimeSpan.FromSeconds(limit), Timeout.InfiniteTimeSpan);
        Exception failure = null;
        var clock = Stopwatch.StartNew();
        command.CommandTimeout = limit + BackstopSeconds;
        try
        {
            command.CommandText = statement;
            command.ExecuteNonQuery();
            Interlocked.CompareExchange(ref state, Returned, Running);
        }
        // Past the limit, the error is held until the timer's decision is known: the kill's lost connection, or the statement's own.
        catch (DbException e) when (Volatile.Read(ref state) != Running && Volatile.Read(ref state) != Returned)
        {
            failure = e;
        }
        catch (InvalidOperationException e) when (Volatile.Read(ref state) != Running && Volatile.Read(ref state) != Returned)
        {
            failure = e;
        }
        finally
        {
            // Waits for a decision already under way, so what follows is decided by it.
            using (var disposed = new ManualResetEvent(false))
                if (timer.Dispose(disposed)) disposed.WaitOne();
            command.CommandTimeout = limit;
        }

        switch (Volatile.Read(ref state))
        {
            case Stopping:
            case KilledIdle:
                // The session is gone either way, so the command gets a new one. Busy at the kill, the batch was cut short.
                connection.Close();
                try { connection.Open(); }
                catch (DbException) { /* left closed: the caller reopens a connection a failed script left closed */ }
                if (failure != null && state == Stopping) throw new ScriptTimeoutException(limit, failure);
                return true;
            case Unstoppable when failure != null:
                // The driver's backstop closed the socket: the call is over, whatever the server goes on to do.
                throw new ScriptTimeoutException(limit, failure);
            case Unstoppable:
                warn?.Invoke($"A statement ran {clock.Elapsed.TotalSeconds:F0} s, past the {limit} s limit (Target:CommandTimeoutSeconds), and could not be stopped: "
                             + "no second connection could be opened to stop it (the account's connection limit, or the server's). It ran to the end.");
                return false;
            default:
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return false;
        }
    }

    private static readonly TimeSpan SessionEndWait = TimeSpan.FromSeconds(60);

    // Stopping when the session was killed mid-batch, KilledIdle when it was idle at the kill, Spared when it was found idle
    // first and left alone, Unstoppable when no second session could be had.
    private static int KillIfBusy(MySqlConnection connection, int serverThread)
    {
        try
        {
            using var killer = connection.Clone();
            killer.Open();
            using var kill = killer.CreateCommand();
            // An idle session has finished its batch and its replies are on their way; killing it would cut them off.
            kill.CommandText = $"SELECT COMMAND FROM information_schema.PROCESSLIST WHERE ID = {serverThread}";
            if (kill.ExecuteScalar() is not string busy || busy == "Sleep") return Spared;
            // One packet, so the state read is the state the kill met.
            kill.CommandText = $"SELECT COMMAND FROM information_schema.PROCESSLIST WHERE ID = {serverThread}; KILL CONNECTION {serverThread}";
            string atKill;
            try
            {
                using var reader = kill.ExecuteReader();
                atKill = reader.Read() ? reader.GetString(0) : null;
                while (reader.NextResult()) { /* the KILL's own result */ }
            }
            catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.NoSuchThread)
            {
                return Spared;
            }
            WaitForTheSessionToEnd(kill, serverThread);
            return atKill is null or "Sleep" ? KilledIdle : Stopping;
        }
        catch (DbException)
        {
            // No second session (connection limit). Not the driver's cancel: its KILL QUERY ends one statement and lets the rest
            // run. The driver's own timeout, set past the limit, closes the socket instead.
            return Unstoppable;
        }
    }

    // The socket closes at once, but the session lives on until its statement unwinds, holding the deploy lock and any other
    // session lock: a deploy run straight after was refused as a second deploy.
    private static void WaitForTheSessionToEnd(DbCommand command, int serverThread)
    {
        command.CommandText = $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {serverThread}";
        try
        {
            for (var wait = Stopwatch.StartNew(); wait.Elapsed < SessionEndWait && Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;)
                Thread.Sleep(100);
        }
        catch (DbException) { /* the kill was sent; only the wait for it is lost */ }
    }
}

/// <summary>
/// A script statement stopped for running past Target:CommandTimeoutSeconds, with its connection: the statements after it in
/// the batch did not run. The one running at that instant can still have finished: a statement in flight when a session is
/// killed may commit (1 of 40 runs ending within 20 ms of the limit, MySQL 8.0).
/// </summary>
public sealed class ScriptTimeoutException(int limitSeconds, Exception inner)
    : TimeoutException($"Stopped after {limitSeconds} s (Target:CommandTimeoutSeconds): the statements after the one then running did not run, "
                       + "and that one may not have finished.", inner);
