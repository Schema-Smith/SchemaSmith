// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The capture a timed-out MySQL-family test writes must name what it waited on. A second connection holds a table
/// lock, a statement waits on it until its command timeout, and the capture taken then must name the session holding the
/// lock, and on MySQL the lock itself.
/// </summary>
public abstract class CommandTimeoutCaptureSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    [Test]
    public void ACommandThatTimesOutOnALock_IsCapturedWithItsHolder()
    {
        var table = $"tmo_cap_{Guid.NewGuid():N}"[..20];
        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        using var waiter = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        holder.Open();
        waiter.Open();
        Exec(holder, $"CREATE TABLE `{MainDb}`.`{table}` (id INT PRIMARY KEY)");
        try
        {
            var holderId = Convert.ToInt64(Scalar(holder, "SELECT CONNECTION_ID()"));
            // Read before LOCK TABLES: a session holding table locks may read no other table.
            var locksRecorded = Platform == Platform.MySQL && Convert.ToString(Scalar(holder,
                "SELECT ENABLED FROM performance_schema.setup_instruments WHERE NAME = 'wait/lock/metadata/sql/mdl'")) == "YES";
            Exec(holder, $"LOCK TABLES `{MainDb}`.`{table}` WRITE");

            var timedOut = Assert.Catch(() =>
            {
                using var cmd = waiter.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM `{MainDb}`.`{table}`";
                cmd.CommandTimeout = 2;
                cmd.ExecuteScalar();
            });
            Assert.That(CommandTimeoutCaptureAttribute.IsCommandTimeout(timedOut?.ToString()), Is.True,
                $"Precondition: the wait ended on the command timeout, which the capture keys on. Got: {timedOut?.Message}");

            var capture = CommandTimeoutCapturer.Describe(Platform, MainConnectionString);
            TestContext.Out.WriteLine(capture);
            Assert.Multiple(() =>
            {
                Assert.That(capture, Does.Match($@"\bID={holderId} \| USER="), $"the capture names the holding session {holderId}:{Environment.NewLine}{capture}");
                // The server reports its catalog spelling of the database: lower case under lower_case_table_names 1.
                if (locksRecorded)
                    Assert.That(capture, Does.Contain($"PROCESSLIST_ID={holderId} | OBJECT_TYPE=TABLE | OBJECT_SCHEMA={MainDb} | OBJECT_NAME={table}").IgnoreCase,
                        $"the capture names the table lock the session holds:{Environment.NewLine}{capture}");
                // MySQL 5.7 ships the instrument off, so it records no lock to name; the capture must say so, not report none held.
                else if (Platform == Platform.MySQL)
                    Assert.That(capture, Does.Contain(CommandTimeoutCapturer.MetadataLockInstrumentOff),
                        $"the capture says why it names no lock:{Environment.NewLine}{capture}");
            });
        }
        finally
        {
            Exec(holder, "UNLOCK TABLES");
            Exec(holder, $"DROP TABLE IF EXISTS `{MainDb}`.`{table}`");
        }
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object Scalar(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
