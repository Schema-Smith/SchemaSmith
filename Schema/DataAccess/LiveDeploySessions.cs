// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using MySqlConnector;
using Npgsql;

namespace Schema.DataAccess;

/// <summary>
/// The MySQL, MariaDB and PostgreSQL sessions a deploy is working on, so a deploy that is stopped (Ctrl-C) ends them. A
/// session whose statement is still running lives on when its client goes, until that statement ends: on MySQL and MariaDB
/// it held the deploy lock and refused the next deploy, and on PostgreSQL it went on to make its change after the deploy
/// had gone (measured). SQL Server ends such a session itself.
/// </summary>
public static class LiveDeploySessions
{
    // Each tracked connection with its server session id, read from the session itself when it was tracked or renewed: behind a
    // connection proxy the id the driver was given at the handshake is the proxy's.
    private static readonly ConcurrentDictionary<DbConnection, long> Sessions = new();
    private static volatile bool _cancelRequested;

    /// <summary>True once the deploy has been stopped: nothing more is sent, no session reopened, no lock retaken.</summary>
    public static bool CancelRequested => _cancelRequested;

    /// <summary>A new run in this process starts unstopped.</summary>
    public static void BeginRun() => _cancelRequested = false;

    /// <summary>Tracks the connection until the result is disposed; nothing for SQL Server.</summary>
    public static IDisposable Track(IDbConnection connection)
    {
        if (connection is not (MySqlConnection or NpgsqlConnection)) return null;
        var tracked = (DbConnection)connection;
        Sessions[tracked] = SessionIdOf(tracked);
        return new Untrack(tracked);
    }

    /// <summary>A tracked connection's session was replaced: its new id is read.</summary>
    public static void Refresh(IDbConnection connection)
    {
        if (connection is DbConnection tracked && Sessions.ContainsKey(tracked)) Sessions[tracked] = SessionIdOf(tracked);
    }

    private static long SessionIdOf(DbConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = connection is MySqlConnection ? "SELECT CONNECTION_ID()" : "SELECT pg_backend_pid()";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (DbException) { return 0; }
        catch (InvalidOperationException) { return 0; }
    }

    /// <summary>Ends every tracked session that is confirmed to be this deploy's; the number ended.</summary>
    public static int EndAll()
    {
        // First, so no deploy thread reopens a session, retakes a lock or sends another script while the sessions are ended.
        _cancelRequested = true;
        var ended = 0;
        foreach (var (connection, id) in Sessions)
        {
            try
            {
                if (EndIfOurs(connection, id)) ended++;
            }
            catch (DbException) { /* a session that cannot be reached or confirmed is left: its lock ends with it */ }
            catch (InvalidOperationException) { }
        }
        return ended;
    }

    // The id must name this deploy's session: the same account from the same host, in its database, as a script that ran
    // past its limit is confirmed before it is killed. Another server behind a proxy can show the same id for someone else.
    private static bool EndIfOurs(DbConnection connection, long id) => connection switch
    {
        MySqlConnection mySql => EndIfOurs(mySql, id),
        NpgsqlConnection npgsql => EndIfOurs(npgsql, id),
        _ => false
    };

    // The backend must be this deploy's: the same role, in the same database.
    private static bool EndIfOurs(NpgsqlConnection connection, long pid)
    {
        if (pid <= 0) return false;
        using var killer = (NpgsqlConnection)((ICloneable)connection).Clone();
        killer.Open();
        using var command = killer.CreateCommand();
        command.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity "
                              + $"WHERE pid = {pid} AND usename = current_user AND datname = current_database()";
        return command.ExecuteScalar() is true;
    }

    private static bool EndIfOurs(MySqlConnection connection, long id)
    {
        var database = connection.Database;
        if (id <= 0) return false;
        using var killer = connection.Clone();
        killer.Open();
        using var command = killer.CreateCommand();
        command.CommandText = "SELECT USER = SUBSTRING_INDEX(USER(), '@', 1), HOST, SUBSTRING_INDEX(USER(), '@', -1), DB "
                              + $"FROM information_schema.PROCESSLIST WHERE ID = {id}";
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return false;
            var sameAccount = !reader.IsDBNull(0) && Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) == 1
                              && ScriptStatement.SameClientHost(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            var db = reader.IsDBNull(3) ? null : reader.GetString(3);
            if (!sameAccount || !string.Equals(db, database, StringComparison.OrdinalIgnoreCase)) return false;
        }
        command.CommandText = $"KILL CONNECTION {id}";
        try { command.ExecuteNonQuery(); }
        catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.NoSuchThread) { return false; }
        return true;
    }

    private sealed class Untrack(DbConnection connection) : IDisposable
    {
        public void Dispose() => Sessions.TryRemove(connection, out _);
    }
}
