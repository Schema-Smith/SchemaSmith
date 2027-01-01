// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace Schema.DataAccess;

/// <summary>
/// Session settings SchemaSmith pins on a MySQL or MariaDB connection while it does its own work, restoring the server's
/// values afterwards so user scripts on the same connection run as the server is configured.
/// </summary>
public static class MySqlSessionSettings
{
    // Modes that change how SQL text is parsed, what it means (HIGH_NOT_PRECEDENCE, REAL_AS_FLOAT), how values read back
    // (PAD_CHAR_TO_FULL_LENGTH) or how SHOW CREATE renders it. The kindled procedures and the generated delivery scripts
    // are written for the default reading, and a stored routine keeps the mode it was created under.
    // Strictness flags (STRICT_*, NO_ZERO_DATE, ONLY_FULL_GROUP_BY) are the server's to choose and are left alone.
    internal static readonly HashSet<string> ParseAlteringModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANSI_QUOTES", "PIPES_AS_CONCAT", "NO_BACKSLASH_ESCAPES", "IGNORE_SPACE",
        "ANSI", "ORACLE", "MSSQL", "DB2", "POSTGRESQL", "MAXDB",
        "NO_KEY_OPTIONS", "NO_TABLE_OPTIONS", "NO_FIELD_OPTIONS",
        "EMPTY_STRING_IS_NULL", "SIMULTANEOUS_ASSIGNMENT",
        "HIGH_NOT_PRECEDENCE", "REAL_AS_FLOAT", "PAD_CHAR_TO_FULL_LENGTH"
    };

    /// <summary>The mode with every parse-altering flag removed, plus <paramref name="add"/>, in a stable order.</summary>
    public static string ParseNeutral(string sqlMode, params string[] add)
    {
        var kept = (sqlMode ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(m => !ParseAlteringModes.Contains(m))
            .ToList();
        foreach (var flag in add)
            if (!kept.Contains(flag, StringComparer.OrdinalIgnoreCase))
                kept.Add(flag);
        return string.Join(",", kept);
    }

    /// <summary>
    /// Switches the session to <see cref="ParseNeutral"/> of its current mode (plus <paramref name="add"/>) until the
    /// returned scope is disposed. The scope's <see cref="SqlModeScope.Mode"/> is the mode in force inside it.
    /// </summary>
    public static SqlModeScope UseParseNeutralSqlMode(IDbCommand command, params string[] add) => UseSqlMode(command, _ => add);

    /// <summary>
    /// The mode table data is delivered under: parse-neutral, a 0 kept as 0 in an AUTO_INCREMENT column, and, where the
    /// server is strict for transactional tables, strict for the others too: a MyISAM table otherwise stores a changed
    /// value in place of one it refuses, once a statement is past its first row.
    /// </summary>
    public static SqlModeScope UseDeliverySqlMode(IDbCommand command) => UseSqlMode(command, original =>
        original.Contains("STRICT_TRANS_TABLES", StringComparison.OrdinalIgnoreCase)
            ? ["NO_AUTO_VALUE_ON_ZERO", "STRICT_ALL_TABLES"]
            : ["NO_AUTO_VALUE_ON_ZERO"]);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDbConnection, string> ReadModes = new();

    /// <summary>The session's own mode, outside any scope of this class. For a preview, which runs no script that could change it: an answer the run already has is not asked for again.</summary>
    internal static string SqlModeOfPreview(IDbCommand command) =>
        command.Connection is { } connection && ReadModes.TryGetValue(connection, out var mode) ? mode : ReadSqlMode(command);

    private static string ReadSqlMode(IDbCommand command)
    {
        command.CommandText = "SELECT @@SESSION.sql_mode";
        var mode = command.ExecuteScalar()?.ToString() ?? "";
        if (command.Connection is { } connection) ReadModes.AddOrUpdate(connection, mode);
        return mode;
    }

    private static SqlModeScope UseSqlMode(IDbCommand command, Func<string, string[]> add)
    {
        var original = ReadSqlMode(command);
        var neutral = ParseNeutral(original, add(original));
        if (neutral != original)
            SetSqlMode(command, neutral);
        return new SqlModeScope(command, original, neutral);
    }

    /// <summary>
    /// Turns <c>explicit_defaults_for_timestamp</c> on until the returned scope is disposed, so a <c>TIMESTAMP</c> column is
    /// created with exactly the default it declares. With it off (the default on MySQL 5.7 and on MariaDB before 10.10)
    /// the engine invents one. Where the server will not let a session change it, <paramref name="readOnly"/> is told and
    /// nothing changes.
    /// </summary>
    public static IDisposable UseExplicitTimestampDefaults(IDbCommand command, Action readOnly)
    {
        // Unscoped: where the variable is global-only (MariaDB 10.2-10.3) even reading @@SESSION fails with 1238, outside
        // the catch below, and that failed every deploy there. Unscoped reads the session value where one exists.
        command.CommandText = "SELECT @@explicit_defaults_for_timestamp";
        if (command.ExecuteScalar()?.ToString() is "1" or "ON") return null;
        try
        {
            command.CommandText = "SET SESSION explicit_defaults_for_timestamp = 1";
            command.ExecuteNonQuery();
        }
        // 1238: the server reports the variable read-only for a session (MariaDB 10.2-10.3, early 10.4-10.6 patches).
        // 1227: MySQL before 8.0.18 lets only an account with SUPER change it, which a managed service's admin user lacks.
        catch (MySqlConnector.MySqlException ex) when (ex.Number is 1238 or 1227)
        {
            readOnly?.Invoke();
            return null;
        }
        return new RestoreOnDispose(command, () =>
        {
            command.CommandText = "SET SESSION explicit_defaults_for_timestamp = 0";
            command.ExecuteNonQuery();
        });
    }

    // An offset only: named zones need the server's time zone tables, which are often not loaded.
    private static readonly System.Text.RegularExpressions.Regex OffsetZone = new(@"^[+-](0[0-9]|1[0-4]):[0-5][0-9]$");

    /// <summary>Switches the session's time zone to <paramref name="offset"/> until the returned scope is disposed.</summary>
    public static IDisposable UseTimeZone(IDbCommand command, string offset)
    {
        RequireOffset(offset);
        command.CommandText = "SELECT @@SESSION.time_zone";
        var original = command.ExecuteScalar()?.ToString() ?? "SYSTEM";
        if (original == offset) return null;
        command.CommandText = $"SET SESSION time_zone = '{offset}'";
        command.ExecuteNonQuery();
        return new RestoreOnDispose(command, () =>
        {
            command.CommandText = $"SET SESSION time_zone = '{original.Replace("'", "''")}'";
            command.ExecuteNonQuery();
        });
    }

    /// <summary>The same pin as text, for a script run later by hand or by a deploy.</summary>
    public static string WithTimeZone(string script, string offset)
    {
        RequireOffset(offset);
        return $"SET {SavedTimeZone} = @@SESSION.time_zone;\n" +
               $"SET SESSION time_zone = '{offset}';\n" +
               script.TrimEnd() + "\n" +
               $"SET SESSION time_zone = {SavedTimeZone};\n";
    }

    /// <summary>The session variable that holds the zone a script puts back at its end.</summary>
    internal const string SavedTimeZone = "@ss_saved_time_zone";

    private static void RequireOffset(string offset)
    {
        if (offset == null || !OffsetZone.IsMatch(offset))
            throw new ArgumentException($"TimeZone '{offset}' is not an offset such as +00:00.", nameof(offset));
    }

    private sealed class RestoreOnDispose(IDbCommand command, Action restore) : IDisposable
    {
        private Action _restore = restore;

        public void Dispose()
        {
            var restoreNow = _restore;
            _restore = null;
            if (restoreNow != null) Restore(command, restoreNow);
        }
    }

    // A connection that died inside the scope took the session, and its settings, with it: there is nothing left to
    // restore, and the restore's own failure ("Failed to read the result set") would replace the error that killed it.
    // A restore that fails on a connection still open is a real failure and is thrown.
    private static void Restore(IDbCommand command, Action restore)
    {
        if (command.Connection?.State != ConnectionState.Open) return;
        try
        {
            restore();
        }
        catch (System.Data.Common.DbException) when (command.Connection?.State != ConnectionState.Open)
        {
            // The session ended with the connection; see above.
        }
    }

    private static void SetSqlMode(IDbCommand command, string mode)
    {
        // Mode names are plain identifiers read back from the server, so they need no escaping.
        command.CommandText = $"SET SESSION sql_mode = '{mode}'";
        command.ExecuteNonQuery();
    }

    public sealed class SqlModeScope : IDisposable
    {
        private readonly IDbCommand _command;
        private bool _disposed;

        internal SqlModeScope(IDbCommand command, string original, string mode)
        {
            _command = command;
            Original = original;
            Mode = mode;
        }

        public string Mode { get; }

        /// <summary>The mode the session had before the scope, and has again after it.</summary>
        public string Original { get; }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Mode != Original)
                Restore(_command, () => SetSqlMode(_command, Original));
        }
    }
}
