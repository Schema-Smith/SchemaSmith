// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// Drops a test database in a way that survives what has made test drops fail and leak databases:
/// <list type="bullet">
/// <item>an idle pooled connection to it, which makes ROLLBACK IMMEDIATE wait ~3s to kill the session;</item>
/// <item>a CDC capture job, which SQL Agent reconnects into the single-user slot, leaving the database stuck in
/// SINGLE_USER and undroppable -- so CDC is disabled first, which removes its jobs;</item>
/// <item>a deadlock with another process's database DDL, or a transient engine error such as a failed Query Store write,
/// which is retried; a drop that still fails names the database left behind.</item>
/// </list>
/// </summary>
public static class TestDatabaseDrop
{

    /// <summary>
    /// A per-fixture test database is named <c>&lt;Prefix&gt;_&lt;hex&gt;</c> from a Guid. Requiring a hex letter keeps a
    /// date-suffixed name such as <c>Archive_20240101</c> out.
    /// </summary>
    private static readonly Regex GeneratedName = new(@"^[A-Za-z][A-Za-z0-9]*_(?=[0-9a-f]*[a-f])[0-9a-f]{8,32}$", RegexOptions.Compiled);

    internal static bool IsGeneratedTestDatabaseName(string database) => GeneratedName.IsMatch(database);

    /// <summary>
    /// Drops the per-fixture databases an earlier run leaked: a fixture's teardown does not run when its process is
    /// killed, and a leaked CDC database keeps its capture jobs polling the server. Only a database the server says
    /// is more than three hours old is touched: a fixture's database lives as long as the fixture, minutes, so a
    /// database that old belongs to no run still going. The drop forces single-user, so one that is somehow in use
    /// loses its sessions.
    /// </summary>
    public static void DropStaleGeneratedDatabases(IDbCommand master)
    {
        master.CommandText = "SELECT [name] FROM sys.databases WHERE database_id > 4 AND create_date < DATEADD(HOUR, -3, GETDATE())";
        var stale = new List<string>();
        using (var reader = master.ExecuteReader())
            while (reader.Read())
                if (IsGeneratedTestDatabaseName(reader.GetString(0))) stale.Add(reader.GetString(0));

        DropStale(master, stale);
    }

    /// <summary>
    /// Drops what earlier runs left. One that cannot be dropped is reported and stays on the server: housekeeping must
    /// neither stop the suite from starting nor keep the other databases from being dropped.
    /// </summary>
    public static void DropStale(IDbCommand master, IEnumerable<string> databases) => DropStale(master, databases, Thread.Sleep);

    internal static void DropStale(IDbCommand master, IEnumerable<string> databases, Action<TimeSpan> wait)
    {
        foreach (var database in databases)
        {
            try
            {
                Drop(master, database, wait);
            }
            catch (InvalidOperationException e) when (e.InnerException is DbException)
            {
                TestContext.Progress.WriteLine($"Stale database left: {e.Message}");
            }
        }
    }

    /// <summary>
    /// A plain drop, tried first, takes about 0.1 s where forcing single-user takes 3 to 5 s after a deploy: ROLLBACK
    /// IMMEDIATE waits for SQL Server's own Query Store flush that the deploy's queries left running, and a plain drop does
    /// not. A full-text task can still hold the database, and then the drop waits about 20 s before refusing, so it gets a
    /// few seconds and the forced drop takes over. A CDC database always takes the forced path, which removes its jobs.
    /// </summary>
    private static void TryPlainDrop(IDbCommand master, string name, string literal)
    {
        var timeout = master.CommandTimeout;
        try
        {
            EnsureOpen(master);
            master.CommandTimeout = 3;
            master.CommandText = $"IF EXISTS (SELECT 1 FROM sys.databases WHERE [name] = N'{literal}' AND is_cdc_enabled = 0) DROP DATABASE [{name}];";
            master.ExecuteNonQuery();
        }
        catch (DbException)
        {
            // In use or timed out: the forced drop below handles it.
        }
        finally
        {
            master.CommandTimeout = timeout;
        }
    }

    /// <summary>A timeout or a severe error in the caller's previous command, or in the plain drop, can leave the connection closed.</summary>
    private static void EnsureOpen(IDbCommand master)
    {
        if (master.Connection is not { State: not ConnectionState.Open } connection) return;
        connection.Close();
        connection.Open();
    }

    /// <summary>Drops the database over a connection of its own; <paramref name="connectionString"/> names any other database.</summary>
    public static void Drop(string connectionString, string database)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        Drop(command, database);
    }

    public static void Drop(IDbCommand master, string database) => Drop(master, database, Thread.Sleep);

    private static void Drop(IDbCommand master, string database, Action<TimeSpan> wait)
    {
        SqlConnection.ClearAllPools();
        // A drop waits for sessions to be killed and, on a busy server, can take well past the 30-second default; callers
        // often pass a fresh command that still has it.
        if (master.CommandTimeout is > 0 and < 300) master.CommandTimeout = 300;
        var name = database.Replace("]", "]]");
        var literal = database.Replace("'", "''");
        TryPlainDrop(master, name, literal);
        var sql = $@"
IF DB_ID(N'{literal}') IS NOT NULL
BEGIN
    -- Best effort: it only frees the slot a capture job would take. Without SQL Agent there is no job, and the disable
    -- itself can fail (SQL Server 2025 in CI: 22831 / 22912, sp_repldone failed); the drop below works either way.
    IF EXISTS (SELECT 1 FROM sys.databases WHERE [name] = N'{literal}' AND is_cdc_enabled = 1)
    BEGIN
        BEGIN TRY
            EXEC [{name}].sys.sp_cdc_disable_db;
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0 ROLLBACK;
        END CATCH;
    END
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END";
        // Retried on any engine error, not only a deadlock: a Query Store write that fails while the database is being set
        // single-user ("An operation to read/write to the Query Store failed") is transient as well, and an unretried one
        // leaked the database. A drop that still fails says which database is left and why, so the leak is loud.
        RunWithRetries(master, sql, database, wait);
    }

    /// <summary>
    /// An error severe enough closes the connection, so it is opened again before a retry: a retry on the closed one fails
    /// with "the connection is closed", which would replace the error that says why the drop failed.
    /// </summary>
    internal static void RunWithRetries(IDbCommand master, string sql, string database, Action<TimeSpan> wait)
    {
        const int attempts = 5;
        DbException first = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                EnsureOpen(master);
                master.CommandText = sql;
                master.ExecuteNonQuery();
                return;
            }
            catch (DbException e)
            {
                first ??= e;
                if (attempt == attempts)
                {
                    var last = e.Message == first.Message ? "" : $" Last error: {e.Message}";
                    throw new InvalidOperationException(
                        $"Test database {database} could not be dropped after {attempts} attempts and is left on the server; drop it by hand. First error: {first.Message}{last}", first);
                }
                wait(TimeSpan.FromMilliseconds(500 * attempt + (e is SqlException { Number: 1205 } ? 0 : 500)));
            }
        }
    }
}
