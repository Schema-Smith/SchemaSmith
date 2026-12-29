// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using MySqlConnector;

namespace Schema.DataAccess;

/// <summary>A table a MySQL or MariaDB catalog read skipped because another session's DDL holds it.</summary>
public sealed record SkippedTable(string Database, string Table)
{
    public string Qualified => $"{SkippedTableWait.QuoteIdentifier(Database)}.{SkippedTableWait.QuoteIdentifier(Table)}";
}

/// <summary>How a wait on a skipped table's lock ended.</summary>
public enum SkippedTableProbeOutcome
{
    /// <summary>Opened: whatever held it has finished.</summary>
    Free,
    Gone,
    /// <summary>Another session's DDL still holds it: worth waiting for.</summary>
    Held,
    Deadlock,
    /// <summary>It cannot be opened at all: a lost tablespace, an engine no longer loaded, a damaged definition.</summary>
    Unopenable,
}

/// <param name="Error">The engine's error when the table cannot be opened.</param>
public sealed record SkippedTableProbe(SkippedTableProbeOutcome Outcome, System.Data.Common.DbException Error);

public enum SkippedTableWaitOutcome
{
    /// <summary>The DDL finished: the read can run again.</summary>
    Released,
    /// <summary>The table is gone or renamed: the read can run again and will see that.</summary>
    Gone,
    /// <summary>The wait was chosen as a deadlock victim: retry as for any deadlock.</summary>
    Deadlock,
}

/// <summary>Another session's DDL held a skipped table for longer than this session waits for a lock.</summary>
public sealed class SkippedTableWaitTimeoutException(SkippedTable table, long lockWaitSeconds, Exception inner)
    : Exception($"Gave up waiting for {table.Database}.{table.Table}: another session's DDL held it longer than this session's lock wait " +
                $"({lockWaitSeconds.ToString(CultureInfo.InvariantCulture)} seconds), so its definition could not be read. " +
                "Run the deploy again when that DDL has finished, or raise LockTimeoutSeconds.", inner)
{
    public SkippedTable Table { get; } = table;
    public long LockWaitSeconds { get; } = lockWaitSeconds;
}

/// <summary>A table kept being changed by other sessions' DDL through every wait a caller allowed for it.</summary>
public sealed class SkippedTableKeptChangingException(SkippedTable table, int waits, Exception inner)
    : Exception($"Gave up reading {table.Database}.{table.Table}: other sessions kept changing it, and it was still being changed after " +
                $"{waits.ToString(CultureInfo.InvariantCulture)} waits for it. Run the deploy again when that DDL has stopped.", inner)
{
    public SkippedTable Table { get; } = table;
    public int Waits { get; } = waits;
}

/// <summary>
/// On MariaDB and MySQL 5.7 a catalog read does not wait for a table another session's DDL holds: it skips it, which the
/// server reports as error 1684, and the kindled reads raise the same error where the server stays silent. A skip is a
/// wait the server declined to make, so it is answered with one: a plain read of the table, which waits on its metadata
/// lock for as long as any other statement on the session would (lock_wait_timeout), and then the read runs again.
/// </summary>
public static class SkippedTableWait
{
    public const int SkippedTableError = 1684;
    private const int NoSuchTable = 1146;
    private const int LockWaitTimeout = 1205;
    private const int Deadlock = 1213;
    private const string MessageSuffix = "' was skipped since its definition is being modified by concurrent DDL statement";

    public static bool IsSkippedTable(Exception ex) => ErrorNumber(ex) == SkippedTableError;

    /// <summary>
    /// Which table a 1684 names. A kindled check leaves the names in session variables, which this reads and clears; the
    /// server's own error carries them only in its message, which is read knowing the database the deploy targets, so a
    /// name containing quotes or dots still splits in the right place. Null when neither says.
    /// </summary>
    public static SkippedTable Identify(IDbConnection connection, Exception ex, string targetDatabase)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT @ss_skipped_database, @ss_skipped_table";
            using var reader = command.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1))
            {
                var fromVariables = new SkippedTable(reader.GetString(0), reader.GetString(1));
                reader.Close();
                ClearVariables(connection);
                return fromVariables;
            }
        }
        return ParseMessage(SkippedMessage(ex), targetDatabase);
    }

    /// <summary>The table named in the server's 1684 text, "Table 'db'.'name' was skipped since ...".</summary>
    public static SkippedTable ParseMessage(string message, string targetDatabase)
    {
        if (string.IsNullOrEmpty(message) || !message.StartsWith("Table '", StringComparison.Ordinal)) return null;
        var end = message.LastIndexOf(MessageSuffix, StringComparison.Ordinal);
        if (end < 0) return null;
        var names = message[7..end];
        if (!string.IsNullOrEmpty(targetDatabase) && names.StartsWith(targetDatabase + "'.'", StringComparison.OrdinalIgnoreCase))
            return new SkippedTable(names[..targetDatabase.Length], names[(targetDatabase.Length + 3)..]);
        var split = names.IndexOf("'.'", StringComparison.Ordinal);
        return split < 0 ? null : new SkippedTable(names[..split], names[(split + 3)..]);
    }

    /// <summary>
    /// Waits on the table's metadata lock with a read that touches no rows: a DO, which the query cache (on by default in
    /// MariaDB 10.2) never answers, so it always opens the table. Throws <see cref="SkippedTableWaitTimeoutException"/>
    /// when the session's lock wait runs out first.
    /// </summary>
    public static SkippedTableWaitOutcome WaitForTable(IDbConnection connection, SkippedTable table, int commandTimeoutSeconds)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = commandTimeoutSeconds;
            command.CommandText = $"DO (SELECT 1 FROM {table.Qualified} LIMIT 0)";
            command.ExecuteNonQuery();
            return SkippedTableWaitOutcome.Released;
        }
        catch (DbException e) when (ErrorNumber(e) == NoSuchTable) { return SkippedTableWaitOutcome.Gone; }
        catch (DbException e) when (ErrorNumber(e) == Deadlock) { return SkippedTableWaitOutcome.Deadlock; }
        catch (DbException e) when (ErrorNumber(e) == LockWaitTimeout)
        {
            throw new SkippedTableWaitTimeoutException(table, SessionLockWaitSeconds(connection), e);
        }
    }

    /// <summary>
    /// One look at a skipped table before any wait is announced, with a one-second lock wait: held by another session's
    /// DDL (the lock wait ran out), free again, gone, or unopenable. A table that cannot be opened (a lost tablespace, an
    /// engine no longer loaded) reads like a skipped one, and waiting for it is waiting for nothing.
    /// </summary>
    public static SkippedTableProbe Probe(IDbConnection connection, SkippedTable table)
    {
        var lockWait = SessionLockWaitSeconds(connection);
        SetSessionLockWait(connection, 1);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"DO (SELECT 1 FROM {table.Qualified} LIMIT 0)";
            command.ExecuteNonQuery();
            return new SkippedTableProbe(SkippedTableProbeOutcome.Free, null);
        }
        catch (DbException e) when (ErrorNumber(e) == NoSuchTable) { return new SkippedTableProbe(SkippedTableProbeOutcome.Gone, null); }
        catch (DbException e) when (ErrorNumber(e) == Deadlock) { return new SkippedTableProbe(SkippedTableProbeOutcome.Deadlock, null); }
        catch (DbException e) when (ErrorNumber(e) == LockWaitTimeout) { return new SkippedTableProbe(SkippedTableProbeOutcome.Held, null); }
        catch (DbException e) { return new SkippedTableProbe(SkippedTableProbeOutcome.Unopenable, e); }
        finally
        {
            SetSessionLockWait(connection, lockWait);
        }
    }

    /// <summary>The session's list of tables that cannot be opened; the kindled catalog reads leave them out.</summary>
    public const string UnopenableTables = "_SchemaSmith_UnopenableTables";

    public static void RecordUnopenable(IDbConnection connection, SkippedTable table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TEMPORARY TABLE IF NOT EXISTS {UnopenableTables} (TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY) "
                              + "ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4; "
                              + $"INSERT IGNORE INTO {UnopenableTables} (TABLE_NAME) VALUES ('{table.Table.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)}')";
        command.ExecuteNonQuery();
    }

    private static void SetSessionLockWait(IDbConnection connection, long seconds)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SET SESSION lock_wait_timeout = {seconds.ToString(CultureInfo.InvariantCulture)}";
        command.ExecuteNonQuery();
    }

    public static string QuoteIdentifier(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";

    /// <summary>The session's lock_wait_timeout: how long a wait on a table's metadata lock lasts.</summary>
    public static long SessionLockWaitSeconds(IDbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@SESSION.lock_wait_timeout";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void ClearVariables(IDbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL";
        command.ExecuteNonQuery();
    }

    private static string SkippedMessage(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is MySqlException my && my.Number == SkippedTableError) return my.Message;
        return null;
    }

    private static int ErrorNumber(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is MySqlException my) return my.Number;
        return 0;
    }
}
