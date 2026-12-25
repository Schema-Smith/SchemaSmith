// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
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
    internal const int Running = 0, Returned = 1, Stopping = 2, Spared = 3, Unstoppable = 4, KilledIdle = 5;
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
        // Asked of the session itself: behind a connection proxy the id the driver was given at the handshake is the proxy's.
        var serverThread = SessionId(connection);
        // Read here, before the timer, so the stop does not wait for a long batch to be read.
        var calls = CallsARoutine(statement);
        var state = Running;
        string notStopped = null;
        Exception failure = null;
        var clock = Stopwatch.StartNew();
        var timer = new Timer(_ =>
        {
            // A call that has returned is left alone.
            if (Interlocked.CompareExchange(ref state, Stopping, Running) != Running) return;
            var outcome = StopOrRecord(() => (KillIfBusy(connection, serverThread, statement, out var why, calls), why), out notStopped);
            if (outcome != Stopping) Volatile.Write(ref state, outcome);
        }, null, TimeSpan.FromSeconds(limit), Timeout.InfiniteTimeSpan);
        try
        {
            command.CommandTimeout = limit + BackstopSeconds;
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
                throw new ScriptTimeoutException(limit, failure, notStoppedOnTheServer: notStopped ?? NoSecondConnection);
            case Unstoppable:
                warn?.Invoke($"A statement ran {clock.Elapsed.TotalSeconds:F0} s, past the {limit} s limit (Target:CommandTimeoutSeconds), and could not be stopped: "
                             + $"{notStopped}. It ran to the end.");
                return false;
            default:
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return false;
        }
    }

    private static readonly TimeSpan SessionEndWait = TimeSpan.FromSeconds(60);

    private static long SessionId(IDbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONNECTION_ID()";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal const string NoSecondConnection = "no second connection could be opened to stop it (the account's connection limit, or the server's)";
    internal const string NotConfirmedOurs = "the session running it could not be confirmed as this deploy's (its user, host, database and statement), "
                                             + "so it was not killed; behind a connection proxy the server's session ids are not the client's";

    // Stopping when the session was killed mid-batch, KilledIdle when it was idle at the kill, Spared when it was found idle
    // first and left alone, Unstoppable (with the reason) when no second session could be had or the session is not ours.
    internal static int KillIfBusy(MySqlConnection connection, long serverThread, string statement, out string notStopped, bool? calls = null)
    {
        notStopped = null;
        try
        {
            using var killer = connection.Clone();
            killer.Open();
            using var kill = killer.CreateCommand();
            // The id must name this deploy's session: the same user from the same host, in its database, running a statement of
            // this batch. Another connection, through a proxy or a multi-host connection string, can see the same id on another
            // server, where it names someone else's session.
            kill.CommandText = "SELECT COMMAND, USER = SUBSTRING_INDEX(USER(), '@', 1), HOST, SUBSTRING_INDEX(USER(), '@', -1), DB, INFO "
                               + $"FROM information_schema.PROCESSLIST WHERE ID = {serverThread}";
            string busy, db, info;
            bool sameAccount;
            using (var reader = kill.ExecuteReader())
            {
                if (!reader.Read()) return Spared;
                busy = reader.IsDBNull(0) ? null : reader.GetString(0);
                sameAccount = !reader.IsDBNull(1) && Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture) == 1
                              && SameClientHost(reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
                db = reader.IsDBNull(4) ? null : reader.GetString(4);
                info = reader.IsDBNull(5) ? null : reader.GetString(5);
            }
            // An idle session has finished its batch and its replies are on their way; killing it would cut them off.
            if (busy is null or "Sleep") return Spared;
            var runningOne = RunningOneOf(statement, info);
            if (!sameAccount || !string.Equals(db, connection.Database, StringComparison.OrdinalIgnoreCase) || !(runningOne || (calls ?? CallsARoutine(statement))))
            {
                notStopped = NotConfirmedOurs;
                return Unstoppable;
            }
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
            notStopped = NoSecondConnection;
            return Unstoppable;
        }
    }

    // PROCESSLIST's HOST is the client's address and, over TCP, ":port" after it; USER()'s host is the address alone. Only a
    // trailing port is taken off, so an IPv6 address keeps its own colons.
    internal static bool SameClientHost(string processHost, string userHost)
    {
        if (processHost == null || userHost == null) return false;
        var colon = processHost.LastIndexOf(':');
        var address = colon > 0 && colon < processHost.Length - 1 && processHost[(colon + 1)..].All(char.IsAsciiDigit)
            ? processHost[..colon]
            : processHost;
        static string Bare(string host) => host.Trim('[', ']');
        return string.Equals(Bare(address), Bare(userHost), StringComparison.OrdinalIgnoreCase);
    }

    // The statement a session is running is a piece of the batch it was sent, as written; compared with whitespace collapsed.
    internal static bool RunningOneOf(string batch, string info)
    {
        if (string.IsNullOrWhiteSpace(info) || string.IsNullOrEmpty(batch)) return false;
        static string Collapse(string text) => string.Join(' ', text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        var running = Collapse(info);
        return Collapse(batch).Contains(running.Length > 200 ? running[..200] : running, StringComparison.Ordinal);
    }

    // A session inside a procedure shows the procedure's statement, which is not in the batch, so a batch with a CALL in it
    // is confirmed by its user, host and database alone.
    // What stands in a string, a quoted name or a comment is not a statement; /*! and /*M! hold SQL the server runs.
    internal static bool CallsARoutine(string batch)
    {
        var text = batch ?? "";
        var startsAStatement = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) continue;
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '#' || (c == '-' && next == '-' && (i + 2 == text.Length || char.IsWhiteSpace(text[i + 2]) || char.IsControl(text[i + 2]))))
                i = EndOf(text, "\n", i);
            else if (c == '/' && next == '*' && ExecutableComment(text, i) is var sql and > 0)
                i = sql - 1;
            else if (c == '/' && next == '*')
                i = EndOf(text, "*/", i + 2);
            else if (c == '*' && next == '/')
                i++;
            else if (c == ';')
                startsAStatement = true;
            else
            {
                if (startsAStatement && string.Compare(text, i, "CALL", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 && (i + 4 == text.Length || !IsNamePart(text[i + 4])))
                    return true;
                startsAStatement = false;
                if (c is '\'' or '"' or '`') i = EndOfQuoted(text, i);
            }
        }
        return false;
    }

    // Where the SQL of /*!50003 ... or /*M!100600 ... starts; 0 for a plain comment.
    private static int ExecutableComment(string text, int start)
    {
        var i = start + 2;
        if (i < text.Length && text[i] == 'M') i++;
        if (i >= text.Length || text[i] != '!') return 0;
        for (i++; i < text.Length && char.IsAsciiDigit(text[i]);) i++;
        return i;
    }

    private static bool IsNamePart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c > '\u007f';

    // The last character of what the text searched for ends, or of the batch.
    private static int EndOf(string text, string end, int from)
    {
        var at = from < text.Length ? text.IndexOf(end, from, StringComparison.Ordinal) : -1;
        return at < 0 ? text.Length : at + end.Length - 1;
    }

    // A doubled quote reads as the end of one string and the start of the next, which comes to the same.
    private static int EndOfQuoted(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && text[open] != '`') i++;
            else if (text[i] == text[open]) return i;
        }
        return text.Length;
    }

    /// <summary>
    /// Runs a stop on the timer's thread, where an exception that escapes ends the process: any failure is the stop's outcome
    /// instead, not stopped, with its reason.
    /// </summary>
    internal static int StopOrRecord(Func<(int Outcome, string NotStopped)> stop, out string notStopped)
    {
        try
        {
            (var outcome, notStopped) = stop();
            return outcome;
        }
        // prepush-allow: generic-catch -- on the timer thread an escaping exception of any kind ends the process; it is recorded as the stop's outcome
        catch (Exception e)
        {
            notStopped = $"stopping it failed ({e.GetType().Name}: {e.Message})";
            return Unstoppable;
        }
    }

    // The socket closes at once, but the session lives on until its statement unwinds, holding the deploy lock and any other
    // session lock: a deploy run straight after was refused as a second deploy.
    private static void WaitForTheSessionToEnd(DbCommand command, long serverThread)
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
/// <param name="notStoppedOnTheServer">Set when the session could not be stopped on the server: why, as the stop says it.</param>
public sealed class ScriptTimeoutException(int limitSeconds, Exception inner, string notStoppedOnTheServer = null)
    : TimeoutException(notStoppedOnTheServer != null
        ? $"Stopped after {limitSeconds} s (Target:CommandTimeoutSeconds) at the client only: {notStoppedOnTheServer}. "
          + "The server may have gone on to run the statements after it."
        : $"Stopped after {limitSeconds} s (Target:CommandTimeoutSeconds): the statements after the one then running did not run, "
          + "and that one may not have finished.", inner)
{
    /// <summary>The server may still be running the session, and holding its locks, after the call ended.</summary>
    public bool StoppedAtTheClientOnly { get; } = notStoppedOnTheServer != null;
}
