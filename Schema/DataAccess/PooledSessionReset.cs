// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using MySqlConnector;
using Npgsql;
using Schema.Utility;

namespace Schema.DataAccess;

/// <summary>
/// A deploy hands each connection back to the driver's pool and opens another for the next work unit. The driver resets
/// a pooled session before reuse unless told not to, and without that reset a unit runs on whatever the last unit's
/// scripts left: foreign_key_checks off, session_replication_role = replica, a user variable or setting. The switches
/// that turn the reset off (MySQL and MariaDB ConnectionReset=False, PostgreSQL No Reset On Close=true) are therefore
/// overridden, with a warning, before any connection string reaches the driver. SQL Server's driver has no such switch.
/// Without pooling no session is reused, so a string with pooling off is left as it is.
/// </summary>
public static class PooledSessionReset
{
    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.OrdinalIgnoreCase);

    internal static Action<string> Warn { get; set; } = message => LogFactory.GetLogger("ProgressLog").Warn(message);

    /// <summary>The MySQL or MariaDB connection string with the reset on; unchanged, character for character, when it already is.</summary>
    public static string ForMySql(string connectionString)
    {
        var result = ForMySql(connectionString, out var overridden);
        if (overridden) WarnOnce("MySQL/MariaDB", "ConnectionReset=False");
        return result;
    }

    /// <summary>
    /// As <see cref="ForMySql(string)"/>, for a caller that builds its own connection: <paramref name="overridden"/> says
    /// whether ConnectionReset=False was turned back on, and nothing is logged, so the caller tells its user its own way.
    /// </summary>
    public static string ForMySql(string connectionString, out bool overridden)
    {
        overridden = false;
        if (string.IsNullOrEmpty(connectionString)) return connectionString;
        var builder = new MySqlConnectionStringBuilder(connectionString);
        if (!builder.Pooling || builder.ConnectionReset) return connectionString;
        builder.ConnectionReset = true;
        overridden = true;
        return builder.ConnectionString;
    }

    /// <summary>The PostgreSQL connection string with the reset on; unchanged, character for character, when it already is.</summary>
    public static string ForPostgreSql(string connectionString)
    {
        var result = ForPostgreSql(connectionString, out var overridden);
        if (overridden) WarnOnce("PostgreSQL", "No Reset On Close=true");
        return result;
    }

    /// <summary>
    /// As <see cref="ForPostgreSql(string)"/>, for a caller that builds its own connection: <paramref name="overridden"/>
    /// says whether No Reset On Close=true was turned off, and nothing is logged, so the caller tells its user its own way.
    /// </summary>
    public static string ForPostgreSql(string connectionString, out bool overridden)
    {
        overridden = false;
        if (string.IsNullOrEmpty(connectionString)) return connectionString;
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!builder.Pooling || !builder.NoResetOnClose) return connectionString;
        builder.NoResetOnClose = false;
        overridden = true;
        return builder.ConnectionString;
    }

    private static void WarnOnce(string engine, string property)
    {
        if (Warned.TryAdd(property, true))
            Warn($"{engine} connection property '{property}' was ignored: every connection is reset before reuse, so a deploy step never "
                 + "runs on the session state an earlier step's scripts left. Remove it from the connection properties or connection string.");
    }

    internal static void ResetWarnings() => Warned.Clear();
}
