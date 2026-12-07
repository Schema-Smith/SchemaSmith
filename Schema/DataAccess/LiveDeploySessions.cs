// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using MySqlConnector;

namespace Schema.DataAccess;

/// <summary>
/// The MySQL and MariaDB sessions a deploy is working on, so a deploy that is stopped (Ctrl-C) ends them. The deploy lock
/// belongs to the session that took it, and a session whose statement is waiting on a lock lives on when its client goes,
/// until that wait ends: the next deploy was refused as a second deploy by one that no longer existed (measured on MySQL
/// 5.7; SQL Server ends such a session, and PostgreSQL holds the deploy lock on another session, so neither is tracked).
/// </summary>
public static class LiveDeploySessions
{
    private static readonly ConcurrentDictionary<MySqlConnection, byte> Sessions = new();

    /// <summary>Tracks the connection until the result is disposed; nothing for an engine other than MySQL and MariaDB.</summary>
    public static IDisposable Track(IDbConnection connection)
    {
        if (connection is not MySqlConnection mySql) return null;
        Sessions[mySql] = 0;
        return new Untrack(mySql);
    }

    /// <summary>Ends every tracked session that is confirmed to be this deploy's; the number ended.</summary>
    public static int EndAll()
    {
        var ended = 0;
        foreach (var connection in Sessions.Keys)
        {
            try
            {
                if (EndIfOurs(connection)) ended++;
            }
            catch (DbException) { /* a session that cannot be reached or confirmed is left: its lock ends with it */ }
            catch (InvalidOperationException) { }
        }
        return ended;
    }

    // The id must name this deploy's session: the same account from the same host, in its database, as a script that ran
    // past its limit is confirmed before it is killed. Another server behind a proxy can show the same id for someone else.
    private static bool EndIfOurs(MySqlConnection connection)
    {
        var id = connection.ServerThread;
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

    private sealed class Untrack(MySqlConnection connection) : IDisposable
    {
        public void Dispose() => Sessions.TryRemove(connection, out _);
    }
}
