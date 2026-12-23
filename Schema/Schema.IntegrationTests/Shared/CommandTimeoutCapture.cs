// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using System.Text;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

[assembly: CommandTimeoutCapture]

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// A MySQL-family test that fails on a command timeout says nothing about what it waited on, and by the time anyone looks
/// the holder is gone. When one fails that way, this reads the server's sessions, transactions and locks on a fresh
/// connection and writes them under the failure. The timed-out statement itself is not among them: the driver cancels
/// it on the server when the timeout fires. MariaDB reports metadata locks only with its METADATA_LOCK_INFO plugin, so
/// there the holder shows as a session, usually idle, rather than as a lock.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class CommandTimeoutCaptureAttribute : Attribute, ITestAction
{
    public ActionTargets Targets => ActionTargets.Test;

    public void BeforeTest(ITest test) { }

    public void AfterTest(ITest test)
    {
        var result = TestContext.CurrentContext.Result;
        if (result.Outcome.Status != TestStatus.Failed || !IsCommandTimeout(result.Message)) return;
        var platform = PlatformOf(test);
        if (platform == null) return;
        string connectionString;
        try
        {
            connectionString = platform == Platform.MariaDb
                ? MariaDb.FixtureSetup.GetMainDbConnectionString()
                : MySQL.FixtureSetup.GetMainDbConnectionString();
        }
        // prepush-allow: generic-catch -- a diagnostic must never replace the failure it describes
        catch (Exception e)
        {
            TestContext.Out.WriteLine($"CommandTimeoutCapture: no connection string ({e.Message})");
            return;
        }
        var capture = CommandTimeoutCapturer.Describe(platform.Value, connectionString);
        TestContext.Out.WriteLine(capture);
        TestContext.Progress.WriteLine($"{test.FullName}: {capture}");
    }

    internal static bool IsCommandTimeout(string message) =>
        message != null && (message.Contains("Command Timeout expired", StringComparison.OrdinalIgnoreCase)
                            || message.Contains("CommandTimeoutExpired", StringComparison.OrdinalIgnoreCase));

    internal static Platform? PlatformOf(ITest test)
    {
        for (var t = test; t != null; t = t.Parent)
        {
            var categories = t.Properties["Category"].Cast<string>().ToList();
            if (categories.Contains("MariaDb")) return Platform.MariaDb;
            if (categories.Contains("MySQL")) return Platform.MySQL;
        }
        return null;
    }
}

public static class CommandTimeoutCapturer
{
    // Each read stands alone: a view the server lacks (MariaDB has no performance_schema.data_lock_waits, MySQL no
    // METADATA_LOCK_INFO) is reported as unavailable and the rest still run.
    private static readonly (string Title, string Sql)[] Reads =
    [
        // Idle sessions too: a session that took a lock and went idle is the usual holder, and shows as Sleep.
        ("sessions", "SELECT ID, USER, DB, COMMAND, TIME, STATE, LEFT(INFO, 300) AS INFO FROM information_schema.PROCESSLIST WHERE ID <> CONNECTION_ID() ORDER BY TIME DESC"),
        ("open transactions", "SELECT trx_mysql_thread_id, trx_state, trx_started, trx_wait_started, trx_rows_locked, LEFT(trx_query, 300) AS trx_query FROM information_schema.INNODB_TRX"),
        ("row lock waits (MySQL)", "SELECT REQUESTING_THREAD_ID, BLOCKING_THREAD_ID, REQUESTING_ENGINE_TRANSACTION_ID, BLOCKING_ENGINE_TRANSACTION_ID FROM performance_schema.data_lock_waits"),
        ("row lock waits (MariaDB)", "SELECT requesting_trx_id, blocking_trx_id FROM information_schema.INNODB_LOCK_WAITS"),
        ("metadata and user locks (MySQL)", "SELECT t.PROCESSLIST_ID, m.OBJECT_TYPE, m.OBJECT_SCHEMA, m.OBJECT_NAME, m.LOCK_TYPE, m.LOCK_STATUS FROM performance_schema.metadata_locks m JOIN performance_schema.threads t ON t.THREAD_ID = m.OWNER_THREAD_ID WHERE m.OBJECT_TYPE IN ('TABLE', 'USER LEVEL LOCK', 'SCHEMA') AND t.PROCESSLIST_ID <> CONNECTION_ID()"),
        ("metadata and user locks (MariaDB)", "SELECT THREAD_ID, LOCK_MODE, LOCK_DURATION, LOCK_TYPE, TABLE_SCHEMA, TABLE_NAME FROM information_schema.METADATA_LOCK_INFO WHERE THREAD_ID <> CONNECTION_ID()"),
    ];

    // An empty lock list can mean nothing was recorded rather than nothing was held: MySQL 5.7 ships the metadata lock
    // instrument off, and MariaDB ships performance_schema off.
    public const string MetadataLockInstrumentOff =
        "   (not recorded: the metadata lock instrument, wait/lock/metadata/sql/mdl, is off on this server)";
    public const string PerformanceSchemaOff = "   (not recorded: performance_schema is off on this server)";

    public static string Describe(Platform platform, string connectionString)
    {
        var text = new StringBuilder("CommandTimeoutCapture: server state at the failure").AppendLine();
        try
        {
            using var connection = DbConnectionFactory.ForPlatform(platform).GetDbConnection(connectionString);
            connection.Open();
            foreach (var (title, sql) in Reads)
            {
                var rows = Read(connection, sql);
                text.AppendLine($"-- {title}").Append(rows);
                if (sql.Contains("performance_schema.metadata_locks", StringComparison.Ordinal) && rows.StartsWith(NoRows, StringComparison.Ordinal))
                    text.Append(WhyNoMetadataLocks(connection));
            }
        }
        // prepush-allow: generic-catch -- a diagnostic must never replace the failure it describes
        catch (Exception e)
        {
            text.AppendLine($"-- could not connect: {e.Message}");
        }
        return text.ToString();
    }

    private static string Read(IDbConnection connection, string sql)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 10;
            using var reader = command.ExecuteReader();
            var rows = new StringBuilder();
            var count = 0;
            while (reader.Read())
            {
                count++;
                rows.AppendLine("   " + string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                    .Select(i => $"{reader.GetName(i)}={(reader.IsDBNull(i) ? "NULL" : reader.GetValue(i))}")));
            }
            return count == 0 ? NoRows + Environment.NewLine : rows.ToString();
        }
        // prepush-allow: generic-catch -- a view one engine lacks is reported, not fatal
        catch (Exception e)
        {
            return $"   (unavailable: {e.Message})" + Environment.NewLine;
        }
    }

    private const string NoRows = "   (none)";

    private static string WhyNoMetadataLocks(IDbConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = "SELECT @@performance_schema";
            if (Convert.ToInt64(command.ExecuteScalar()) == 0) return PerformanceSchemaOff + Environment.NewLine;
            command.CommandText = "SELECT ENABLED FROM performance_schema.setup_instruments WHERE NAME = 'wait/lock/metadata/sql/mdl'";
            return string.Equals(Convert.ToString(command.ExecuteScalar()), "YES", StringComparison.OrdinalIgnoreCase)
                ? ""
                : MetadataLockInstrumentOff + Environment.NewLine;
        }
        // prepush-allow: generic-catch -- a diagnostic must never replace the failure it describes
        catch (Exception)
        {
            return "";
        }
    }
}
