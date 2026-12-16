// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

// Data-loss guard coverage: drop-by-absence has no partition awareness, so a product-owned table
// that grows and gets manually partitioned (SchemaSmith has no partitioning support of its own)
// looks like an ordinary drop-by-absence candidate once removed from the package. The guard in
// SchemaSmith_ModifiedTableQuench.sql fails closed rather than destroying partitioned data.
//
// MySQL's SIGNAL MESSAGE_TEXT is capped at 128 chars, so the guard logs the offending table
// name(s) to SchemaSmith_StatusMessages BEFORE signaling; the tests read that log rather than the
// (deliberately generic) exception message.
//
// Each test owns a UNIQUE product name so DropTablesRemovedFromProduct is scoped to its own tables
// and never drops a sibling test's tables under parallel execution.
[Category("Integration")]
public abstract class TableQuench_PartitionedTableDropGuardSharedTests : BaseTableQuenchTests
{
    [Test]
    public void TableQuench_PartitionedOwnedTableRemovedFromProduct_IsNotDroppedAndRunFails()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"PartGuardProduct_{uid}";
        var table = $"PartGuardTable_{uid}";
        var keep = $"PartGuardKeep_{uid}"; // anchor table that stays in the package across both quenches

        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithTables(table, keep), productName: product);
            Assert.That(ObjectExists(cmd, table), Is.True, "Setup: table should exist after the first quench.");

            // Manually partition the owned table -- exactly why anyone partitions: it grew.
            // SchemaSmith has no partitioning support, so this can only happen by hand.
            PartitionTable(cmd, table);
            Assert.That(IsPartitioned(cmd, table), Is.True, "Setup: table should be partitioned.");

            cmd.CommandText = "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();

            var ex = Assert.Throws<MySqlException>(() => RunTableQuenchProc(cmd, WithTable(keep), dropTablesRemovedFromProduct: true, productName: product),
                "The partition guard must fail the run instead of dropping a partitioned table.");
            Assert.That(ex!.Message, Does.Contain("PreventDrop"), "Failure message must tell the operator how to proceed (PreventDrop or manual drop).");

            cmd.CommandText = "SELECT GROUP_CONCAT(Message SEPARATOR ' | ') FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()";
            var log = cmd.ExecuteScalar()?.ToString() ?? "";

            Assert.Multiple(() =>
            {
                Assert.That(log, Does.Contain(table), $"Run log must name the offending table. Log: {log}");
                Assert.That(ObjectExists(cmd, table), Is.True, "Guard must prevent the drop: the partitioned table must still exist.");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{_mainDb}`.`{table}`; DROP TABLE IF EXISTS `{_mainDb}`.`{keep}`;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // On MariaDB and MySQL 5.7 a catalog read skips a table another session's DDL holds, and the guard's PARTITIONS read
    // used to read such a table as unpartitioned: the DROP then waited out the DDL and dropped it, and the destructive-change
    // gate listed it as a plain table drop. Under the hold the step must raise the skip, or (MySQL 8, which reads through
    // the lock) refuse by name; the gate must never list the table as a plain drop; and once the DDL ends the guard refuses.
    // Another fixture's DDL can hold a table of its own at any moment, and the server then names that table instead: a deploy
    // runs the step again, and so does this test. The busy case holds such a table on purpose, through both calls.
    [TestCase(false)]
    [TestCase(true)]
    public void TableQuench_PartitionedOwnedTableRemovedWhileAnotherSessionsDdlHoldsIt_IsNotDropped(bool anotherTableIsBusy)
    {
        if (anotherTableIsBusy && Platform == Platform.MySQL && MySqlServerVersion() >= 800)
            Assert.Ignore("MySQL 8 reads the catalog through another session's DDL, so it never names the other table.");
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"PartGuardHeldProduct_{uid}";
        var table = $"PartGuardHeld_{uid}";
        var keep = $"PartGuardHeldKeep_{uid}";
        // The hyphen makes the step report it: a name the engine's dictionary spells differently is never read around.
        // It sorts before the guarded table, so it is the one named while both are held.
        var busy = $"PartGuardBusy-{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        var plainDropsListed = "SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() "
                               + $"AND ObjectType = 'table drop' AND ObjectName LIKE '%{table}'";
        // Not through the retrying helper, which would run the step again on the guarded table's own skip: that skip is an answer.
        var removeIt = $"CALL SchemaSmith_TableQuench('{product}', '{_mainDb}', '{WithTable(keep).Replace("'", "''")}', 0, 0, 1)";

        try
        {
            RunTableQuenchProc(cmd, WithTables(table, keep), productName: product);
            PartitionTable(cmd, table);
            cmd.CommandText = $"CREATE TABLE `{_mainDb}`.`{table}_zPartner` (`Id` INT PRIMARY KEY); CREATE TABLE `{_mainDb}`.`{busy}` (`Id` INT PRIMARY KEY); "
                              + $"CREATE TABLE `{_mainDb}`.`{busy}_zPartner` (`Id` INT PRIMARY KEY)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID(); DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();

            MySqlException underHold = null;
            bool held;
            Task<MySqlException> step;
            var busyNamed = 0;
            var stepId = Convert.ToInt64(Scalar(cmd, "SELECT CONNECTION_ID()"));
            using (var watcher = Open())
            using (var hold = new MetadataLockHold(Open, _mainDb, table, $"{table}_zPartner"))
            using (var busyHold = anotherTableIsBusy ? new MetadataLockHold(Open, _mainDb, busy, $"{busy}_zPartner") : null)
            {
                held = hold.IsHeld();
                // The step runs while the table is held. If it waits on the lock instead of raising, the hold ends then, as
                // another session's DDL would, and the step goes on to do what it decided.
                step = Task.Run(() => WhatTheStepSays(cmd, removeIt, table, () => { busyNamed++; busyHold?.Dispose(); }));
                using var watch = watcher.CreateCommand();
                for (var i = 0; i < 1200 && !step.IsCompleted && Convert.ToInt64(Scalar(watch,
                         $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {stepId} AND STATE LIKE '%metadata lock%'")) == 0; i++)
                    Thread.Sleep(100);
                held = held && (step.IsCompleted || hold.IsHeld());
            }
            if (step.Wait(TimeSpan.FromMinutes(2))) underHold = step.Result;
            cmd.CommandText = "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL";
            cmd.ExecuteNonQuery();
            var listedUnderHold = Count(cmd, plainDropsListed);

            Assert.That(held, Is.True, "the RENAME did not hold its lock on the table through the step; the test proved nothing");
            Assert.Multiple(() =>
            {
                Assert.That(underHold, Is.Not.Null, "the step neither raised the skip nor refused the drop of the held partitioned table");
                Assert.That(underHold?.Number == 1684 && underHold.Message.Contains($"'{table}' was skipped", StringComparison.OrdinalIgnoreCase)
                            || underHold?.Message.Contains("PreventDrop") == true,
                    $"the step must raise the skip of {table} or refuse the drop; it said: {underHold?.Message}");
                Assert.That(ObjectExists(cmd, table) && IsPartitioned(cmd, table), Is.True, "the partitioned table must survive the hold");
                Assert.That(listedUnderHold, Is.Zero, "the destructive-change gate listed the partitioned table as a plain table drop");
            });

            MySqlException after;
            using (var busyHold = anotherTableIsBusy ? new MetadataLockHold(Open, _mainDb, busy, $"{busy}_zPartner") : null)
                after = WhatTheStepSays(cmd, removeIt, table, () => { busyNamed++; busyHold?.Dispose(); });
            if (anotherTableIsBusy)
                Assert.That(busyNamed, Is.GreaterThanOrEqualTo(2), "neither call, or only one, was told of the other busy table; the case proved nothing");
            Assert.That(after, Is.Not.Null, "once the DDL ended, the guard must refuse the drop");
            Assert.Multiple(() =>
            {
                Assert.That(after.Message, Does.Contain("PreventDrop"));
                Assert.That(ObjectExists(cmd, table), Is.True, "and the table is still there");
                Assert.That(Count(cmd, plainDropsListed), Is.Zero, "and the gate never listed it as a plain table drop");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{_mainDb}`.`{table}`, `{_mainDb}`.`{table}_zPartner`, `{_mainDb}`.`{keep}`, `{_mainDb}`.`{busy}`, `{_mainDb}`.`{busy}_zPartner`;"
                              + "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID(); DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    /// <summary>
    /// What one run of the step says: its error, or null when it finishes. A run the server stopped over some other table
    /// another session is changing (1684) says nothing about the guarded one, so it is made again, as a deploy makes it;
    /// a skip of the guarded table, and every other error, is the answer.
    /// </summary>
    private static MySqlException WhatTheStepSays(IDbCommand cmd, string call, string guarded, Action whenAnotherIsNamed) =>
        TransientRetry.Run(() =>
        {
            cmd.CommandText = call;
            try
            {
                cmd.ExecuteNonQuery();
                return null;
            }
            catch (MySqlException e) when (e.Number != SkippedTableWait.SkippedTableError
                                           || e.Message.Contains($"'{guarded}' was skipped", StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }, beforeRetry: whenAnotherIsNamed);

    private IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static object Scalar(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static int Count(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // The guard must not over-reach: an ordinary (non-partitioned) owned table removed from the
    // product must still be dropped by absence exactly as before.
    [Test]
    public void TableQuench_OrdinaryOwnedTableRemovedFromProduct_IsStillDropped()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"PartGuardOrdinaryProduct_{uid}";
        var table = $"PartGuardOrdinaryTable_{uid}";
        var keep = $"PartGuardOrdinaryKeep_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithTables(table, keep), productName: product);
            Assert.That(ObjectExists(cmd, table), Is.True, "Setup: table should exist after the first quench.");

            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, WithTable(keep), dropTablesRemovedFromProduct: true, productName: product),
                "A non-partitioned table must still be dropped by absence -- the guard must not over-reach.");
            Assert.That(ObjectExists(cmd, table), Is.False, "Ordinary owned table removed from the product must be dropped.");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{_mainDb}`.`{table}`; DROP TABLE IF EXISTS `{_mainDb}`.`{keep}`;";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // A partitioned table that is still present in the package must be entirely unaffected by the
    // guard -- it only inspects tables actually selected for drop-by-absence.
    [Test]
    public void TableQuench_PartitionedTableStillPresentInProduct_IsUnaffected()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"PartGuardKeptProduct_{uid}";
        var table = $"PartGuardKeptTable_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithTable(table), productName: product);
            PartitionTable(cmd, table);
            Assert.That(IsPartitioned(cmd, table), Is.True, "Setup: table should be partitioned.");

            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, WithTable(table), dropTablesRemovedFromProduct: true, productName: product),
                "A partitioned table still declared in the product must not trip the drop-by-absence guard.");
            Assert.That(ObjectExists(cmd, table), Is.True, "Table still in the product must survive untouched.");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{_mainDb}`.`{table}`;";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    private void PartitionTable(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"ALTER TABLE `{_mainDb}`.`{table}` PARTITION BY RANGE (`Id`) (PARTITION p0 VALUES LESS THAN (1000000), PARTITION p1 VALUES LESS THAN MAXVALUE);";
        cmd.ExecuteNonQuery();
    }

    private bool IsPartitioned(IDbCommand cmd, string tableName)
    {
        cmd.CommandText = $@"
SELECT COUNT(*) FROM INFORMATION_SCHEMA.PARTITIONS
 WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{tableName}' AND PARTITION_NAME IS NOT NULL";
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static string WithTable(string table) => $$"""
[
  {
    "Name": "{{table}}",
    "Columns": [ { "Name": "`Id`", "DataType": "int", "Nullable": false } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`Id`" } ]
  }
]
""";

    private static string WithTables(string table, string keep) => $$"""
[
  {
    "Name": "{{table}}",
    "Columns": [ { "Name": "`Id`", "DataType": "int", "Nullable": false } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`Id`" } ]
  },
  {
    "Name": "{{keep}}",
    "Columns": [ { "Name": "`Id`", "DataType": "int", "Nullable": false } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`Id`" } ]
  }
]
""";

    private bool ObjectExists(IDbCommand cmd, string tableName)
    {
        cmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{tableName}'";
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }
}
