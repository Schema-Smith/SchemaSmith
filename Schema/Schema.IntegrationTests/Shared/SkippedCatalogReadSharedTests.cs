// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// A catalog read never answers for a table another session's DDL holds. On MariaDB and MySQL 5.7 the server skips such a
/// table, often without an error: it keeps its TABLES row with the detail NULL, and has no COLUMNS or PARTITIONS row. The
/// kindled reads must raise 1684 for it instead, which the deploy answers by waiting on the table. MySQL 8 reads through
/// the lock and must answer as it does on a quiet server. The hold is deterministic: an open transaction keeps a shared
/// lock on a partner table, and a RENAME of both is granted the held table first and then waits on the partner.
/// </summary>
public abstract class SkippedCatalogReadSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private const int SkippedTable = 1684;
    private IDbConnection _connection = null!;
    private readonly string _database = "SsSkip_" + Guid.NewGuid().ToString("N")[..8];
    private bool _skipsUnderDdl;

    [OneTimeSetUp]
    public void CreateTheObjects()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
        _skipsUnderDdl = Platform == Platform.MariaDb || Convert.ToString(Scalar(_connection, "SELECT VERSION()"))!.StartsWith("5.", StringComparison.Ordinal);
        Exec(_connection, $"CREATE DATABASE `{_database}`");
        // The helpers answer only for the database they are kindled in, so this one gets its own, as a target does.
        Exec(_connection, $"USE `{_database}`");
        using (var kindle = _connection.CreateCommand())
        {
            kindle.CommandTimeout = 300;
            ForgeKindler.KindleTheForge(kindle, Platform);
        }
        Exec(_connection, $"CREATE TABLE `{_database}`.`Held` (id INT PRIMARY KEY) ENGINE=InnoDB PARTITION BY HASH(id) PARTITIONS 2");
        Exec(_connection, $"CREATE TABLE `{_database}`.`Held_zPartner` (id INT PRIMARY KEY) ENGINE=InnoDB");
        // Every other kind of object a schema holds, so a quiet read is shown never to raise for one of them.
        Exec(_connection, $"CREATE TABLE `{_database}`.`Plain` (id INT PRIMARY KEY) ENGINE=InnoDB");
        Exec(_connection, $"CREATE TABLE `{_database}`.`Heap` (id INT PRIMARY KEY) ENGINE=MEMORY");
        Exec(_connection, $"CREATE TABLE `{_database}`.`Flat` (id INT NOT NULL) ENGINE=CSV");
        Exec(_connection, $"CREATE TABLE `{_database}`.`Isam` (id INT PRIMARY KEY) ENGINE=MyISAM");
        Exec(_connection, $"CREATE VIEW `{_database}`.`AView` AS SELECT id FROM `{_database}`.`Plain`");
        // A view whose table is gone has no COLUMNS row; it is still not a skipped table.
        Exec(_connection, $"CREATE TABLE `{_database}`.`Gone` (id INT PRIMARY KEY) ENGINE=InnoDB");
        Exec(_connection, $"CREATE VIEW `{_database}`.`BrokenView` AS SELECT id FROM `{_database}`.`Gone`");
        Exec(_connection, $"DROP TABLE `{_database}`.`Gone`");
        if (Platform == Platform.MariaDb && ServerVersionAtLeast(10, 3))
        {
            Exec(_connection, $"CREATE TABLE `{_database}`.`Versioned` (id INT PRIMARY KEY) WITH SYSTEM VERSIONING");
            Exec(_connection, $"CREATE SEQUENCE `{_database}`.`ASequence`");
        }
    }

    [OneTimeTearDown]
    public void DropTheObjects()
    {
        try { Exec(_connection, $"DROP DATABASE IF EXISTS `{_database}`"); }
        finally { _connection.Dispose(); }
    }

    [Test]
    public void OnAQuietServer_NoReadRaises_AndEachAnswers()
    {
        var failures = new List<string>();
        foreach (var (label, sql) in Snapshots())
        {
            try { Exec(_connection, sql); }
            catch (DbException e) { failures.Add($"{label}: {e.Message}"); }
        }
        var exists = new Dictionary<string, int>();
        foreach (var table in new[] { "Held", "Plain", "Heap", "Isam", "AView", "BrokenView", "NoSuchTable", "Versioned", "ASequence" })
            exists[table] = BaseTableExists(table);

        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.Empty, "a read raised on a server where no DDL is running");
            Assert.That(exists["Held"], Is.EqualTo(1), "a partitioned base table exists");
            Assert.That(exists["Plain"], Is.EqualTo(1), "a base table exists");
            Assert.That(exists["Heap"], Is.EqualTo(1), "a MEMORY table exists");
            Assert.That(exists["Isam"], Is.EqualTo(1), "a MyISAM table exists");
            Assert.That(exists["AView"], Is.EqualTo(0), "a view is not a base table");
            Assert.That(exists["BrokenView"], Is.EqualTo(0), "a broken view is not a base table");
            Assert.That(exists["NoSuchTable"], Is.EqualTo(0), "a missing table does not exist");
            if (Platform == Platform.MariaDb && ServerVersionAtLeast(10, 3))
            {
                Assert.That(exists["Versioned"], Is.EqualTo(1), "a system-versioned table is a base table");
                Assert.That(exists["ASequence"], Is.EqualTo(0), "a sequence is not a base table");
            }
            Assert.That(PartitionedAfterWait(_connection, "Held", "Plain", "Isam"), Is.EqualTo("Held:1,Isam:0,Plain:0"),
                "the guard's read finds the one partitioned table among those it locks");
        });
    }

    // The reads that wait for a table open no transaction of their own: on MySQL and MariaDB that would commit, without a
    // word, the transaction a caller already has open.
    [Test]
    public void TheReadsThatWaitForATable_LeaveTheCallersTransactionOpen()
    {
        using var caller = Open();
        Exec(caller, $"CREATE TABLE IF NOT EXISTS `{_database}`.`Ledger` (id INT PRIMARY KEY) ENGINE=InnoDB");
        Exec(caller, $"DELETE FROM `{_database}`.`Ledger`");
        Exec(caller, "START TRANSACTION");
        Exec(caller, $"INSERT INTO `{_database}`.`Ledger` (id) VALUES (1)");
        var exists = BaseTableExists(caller, "Plain");
        var partitioned = PartitionedAfterWait(caller, "Held", "Plain");
        Exec(caller, "ROLLBACK");
        Assert.Multiple(() =>
        {
            Assert.That(exists, Is.EqualTo(1));
            Assert.That(partitioned, Is.EqualTo("Held:1,Plain:0"));
            Assert.That(Count($"SELECT COUNT(*) FROM `{_database}`.`Ledger`"), Is.Zero,
                "the caller's rolled-back row survived: a read committed the caller's transaction");
        });
    }

    [Test]
    public void UnderAnotherSessionsDdl_EveryReadRaisesOrAnswersInFull()
    {
        var outcomes = new List<string>();
        var held = WhileHeld(() =>
        {
            foreach (var (label, sql) in Snapshots())
                outcomes.Add(Outcome(label, () => Exec(_connection, sql), () => label switch
                {
                    // By the snapshot's own key: a server that folds names lists the table as held.
                    "TABLES" => Count($"SELECT COUNT(*) FROM _SchemaSmith_CatTables WHERE TableKey = `{_database}`.SchemaSmith_IdentifierKey('Held') AND ENGINE IS NOT NULL"),
                    _ => Count($"SELECT COUNT(*) FROM _SchemaSmith_CatColumns WHERE TableKey = `{_database}`.SchemaSmith_IdentifierKey('Held')"),
                }));
        });

        Assert.That(held, Is.True, "the RENAME did not hold its lock on Held through the reads; the test proved nothing");
        var expected = _skipsUnderDdl ? "raised 1684 naming Held" : "answered 1";
        Assert.That(outcomes, Is.All.EndsWith(expected),
            $"every read of the held table must {(_skipsUnderDdl ? "raise the skip, never answer" : "answer as on a quiet server")}");
    }

    // A table is extracted from its own database's catalog rows alone: another database's DDL neither stops it nor is
    // blamed on it. The held table has the same name, so a read narrowed by the name but not the database meets it too.
    [Test]
    public void UnderDdlInAnotherDatabase_ATableIsExtractedInFull()
    {
        var reader = _database + "_r";
        using var connection = Open();
        try
        {
            Exec(connection, $"CREATE DATABASE `{reader}`");
            Exec(connection, $"USE `{reader}`");
            using (var kindle = connection.CreateCommand())
            {
                kindle.CommandTimeout = 300;
                ForgeKindler.KindleTheForge(kindle, Platform);
            }
            Exec(connection, "CREATE TABLE Parent (id INT PRIMARY KEY) ENGINE=InnoDB");
            Exec(connection, "CREATE TABLE Held (id INT PRIMARY KEY, ParentId INT, CONSTRAINT FK_Held FOREIGN KEY (ParentId) REFERENCES Parent (id), CONSTRAINT CK_Held CHECK (id > 0)) ENGINE=InnoDB");
            // As SchemaTongs does before it extracts: without it, MySQL answers where a table lives from InnoDB's own
            // catalog, which waits on every held table on the server.
            if (Platform == Platform.MySQL)
            {
                using var place = connection.CreateCommand();
                MySqlLivePlacement.Record(place, [("Held", (IReadOnlyCollection<string>)["Held"])]);
            }
            string Extract()
            {
                try { return Convert.ToString(Scalar(connection, $"CALL SchemaSmith_GenerateTableJSON('{reader}', 'Held')")); }
                catch (DbException e) { return $"refused: {e.Message}"; }
            }

            var quiet = Extract();
            var busy = "not read";
            var held = WhileHeld(() => busy = Extract());

            Assert.That(held, Is.True, "the RENAME did not hold its lock on the other database's Held through the read; the test proved nothing");
            Assert.Multiple(() =>
            {
                Assert.That(quiet, Does.Contain("FK_Held").And.Contain("Parent"), "the quiet read misses the foreign key; the test proved nothing");
                if (Convert.ToInt32(Scalar(connection, "SELECT SchemaSmith_SupportsCheckConstraints()")) == 1)
                    Assert.That(quiet, Does.Contain("CK_Held"), "the quiet read misses the check; the test proved nothing");
                Assert.That(busy, Is.EqualTo(quiet), "DDL in another database changed what was extracted here");
            });
        }
        finally { Exec(connection, $"DROP DATABASE IF EXISTS `{reader}`"); }
    }

    // A guard that refuses a destructive action reads the catalog under each candidate's own lock, so a held table is
    // waited for and then read as it is, never read as unpartitioned. The hold ends while the guard waits, as the other
    // session's DDL would.
    [Test]
    public void UnderAnotherSessionsDdl_TheGuardsReadWaitsForTheTable_AndThenFindsItPartitioned()
    {
        using var guard = Open();
        var guardId = Convert.ToInt64(Scalar(guard, "SELECT CONNECTION_ID()"));
        Task<string> read = null!;
        var waited = false;
        var held = WhileHeld(() =>
        {
            read = Task.Run(() => PartitionedAfterWait(guard, "Held", "Plain"));
            for (var i = 0; i < 100 && !read.IsCompleted && !waited; i++)
            {
                waited = Count($"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {guardId} AND STATE LIKE '%metadata lock%'") > 0;
                if (!waited) Thread.Sleep(100);
            }
        });
        var answer = read.Wait(TimeSpan.FromMinutes(1)) ? read.Result : "still waiting a minute after the hold ended";

        Assert.That(held, Is.True, "the RENAME did not hold its lock on Held; the test proved nothing");
        Assert.Multiple(() =>
        {
            Assert.That(waited, Is.True, $"the guard's read did not wait for the held table; it answered {answer} while it was held");
            Assert.That(answer, Is.EqualTo("Held:1,Plain:0"), "once the hold ended, the guard read the table as it is");
        });
    }

    // A step that decides from one table asks whether it exists with a plain read of it, which waits for a held table
    // rather than calling it absent, and answers once the hold ends.
    [Test]
    public void UnderAnotherSessionsDdl_WhetherATableExists_WaitsForIt_AndThenSaysItDoes()
    {
        using var asker = Open();
        var askerId = Convert.ToInt64(Scalar(asker, "SELECT CONNECTION_ID()"));
        Task<int> ask = null!;
        var waited = false;
        var held = WhileHeld(() =>
        {
            ask = Task.Run(() => BaseTableExists(asker, "Held"));
            for (var i = 0; i < 100 && !ask.IsCompleted && !waited; i++)
            {
                waited = Count($"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {askerId} AND STATE LIKE '%metadata lock%'") > 0;
                if (!waited) Thread.Sleep(100);
            }
        });
        var answer = ask.Wait(TimeSpan.FromMinutes(1)) ? ask.Result : -2;
        Assert.That(held, Is.True, "the RENAME did not hold its lock on Held; the test proved nothing");
        Assert.Multiple(() =>
        {
            Assert.That(waited, Is.True, $"whether Held exists was answered ({answer}) while it was held, without waiting");
            Assert.That(answer, Is.EqualTo(1), "once the hold ended, Held exists");
        });
    }

    // While another session loops copying ALTERs, a catalog read can miss the table outright for an instant; whether it
    // exists must never be answered "no".
    [Test]
    public void WhileAnotherSessionLoopsCopyingAlters_WhetherATableExists_IsNeverNo()
    {
        using var alterer = Open();
        using var stop = new CancellationTokenSource();
        var altered = 0;
        Exception alterFailure = null;
        var alters = Task.Run(() =>
        {
            var k = 0;
            while (!stop.IsCancellationRequested)
            {
                Exec(alterer, $"ALTER TABLE `{_database}`.`Plain` COMMENT = 'c{k++ % 2}', ALGORITHM=COPY");
                Interlocked.Increment(ref altered);
            }
        });
        var no = 0;
        try
        {
            for (var i = 0; i < 300; i++)
                if (BaseTableExists(_connection, "Plain") != 1) no++;
        }
        finally
        {
            stop.Cancel();
            try { alters.Wait(TimeSpan.FromMinutes(1)); }
            catch (AggregateException e) { alterFailure = e.InnerException; }
        }
        // The loop ends on cancellation without an error: a failed ALTER means nothing was racing the reads.
        Assert.That(alterFailure, Is.Null, $"the other session's ALTER failed, so nothing raced the reads: {alterFailure?.Message}");
        Assert.That(altered, Is.GreaterThan(0), "no ALTER ran while the reads did; the test proved nothing");
        Assert.That(no, Is.Zero, "a table another session was altering was said not to exist");
    }

    // Another session loops copying ALTERs on the partitioned table; every answer the guard's read gives must find it partitioned.
    [Test]
    public void WhileAnotherSessionLoopsCopyingAlters_TheGuardsReadNeverLosesTheTable()
    {
        using var alterer = Open();
        using var stop = new CancellationTokenSource();
        var altered = 0;
        Exception alterFailure = null;
        var alters = Task.Run(() =>
        {
            var k = 0;
            while (!stop.IsCancellationRequested)
            {
                Exec(alterer, $"ALTER TABLE `{_database}`.`Held` COMMENT = 'c{k++ % 2}', ALGORITHM=COPY");
                Interlocked.Increment(ref altered);
            }
        });
        var wrong = new List<string>();
        var answers = 0;
        try
        {
            for (var i = 0; i < 200; i++)
            {
                // A raised skip is no answer: a deploy waits and reads again, as this loop does.
                try
                {
                    var answer = PartitionedAfterWait(_connection, "Held", "Plain");
                    answers++;
                    if (answer != "Held:1,Plain:0") wrong.Add(answer);
                }
                catch (DbException e) when (ErrorNumber(e) == SkippedTable)
                {
                    Exec(_connection, "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL");
                }
            }
        }
        finally
        {
            stop.Cancel();
            try { alters.Wait(TimeSpan.FromMinutes(1)); }
            catch (AggregateException e) { alterFailure = e.InnerException; }
        }
        // The loop ends on cancellation without an error: a failed ALTER means nothing was racing the reads.
        Assert.That(alterFailure, Is.Null, $"the other session's ALTER failed, so nothing raced the reads: {alterFailure?.Message}");
        Assert.That(altered, Is.GreaterThan(0), "no ALTER ran while the reads did; the test proved nothing");
        Assert.Multiple(() =>
        {
            Assert.That(wrong, Is.Empty, "the guard's read lost the partitioned table while another session altered it");
            Assert.That(answers, Is.GreaterThan(0), "the guard's read never answered; the loop proved nothing");
        });
    }

    // The wait a deploy makes for a skipped table: on a table whose name holds a quote, a dot and a backtick, it waits
    // while the table is held and returns once the hold ends.
    [Test]
    public void TheWaitForASkippedTable_WaitsOnAnAwkwardlyNamedTable_UntilTheHoldEnds()
    {
        const string awkward = "we`ird.na'me";
        Exec(_connection, $"CREATE TABLE {Q(awkward)} (id INT PRIMARY KEY)");
        Exec(_connection, $"CREATE TABLE {Q(awkward + "_zPartner")} (id INT PRIMARY KEY)");
        try
        {
            using var waiter = Open();
            var waiterId = Convert.ToInt64(Scalar(waiter, "SELECT CONNECTION_ID()"));
            Task<SkippedTableWaitOutcome> wait = null!;
            // Run once before the hold: where the query cache is on (MariaDB 10.2 ships with it on), a cached answer would
            // come back without opening the table, and the wait under the hold would not wait.
            Assert.That(SkippedTableWait.WaitForTable(waiter, new SkippedTable(_database, awkward), 0), Is.EqualTo(SkippedTableWaitOutcome.Released));
            var waited = false;
            var held = WhileHeld(() =>
            {
                wait = Task.Run(() => SkippedTableWait.WaitForTable(waiter, new SkippedTable(_database, awkward), 0));
                for (var i = 0; i < 100 && !wait.IsCompleted && !waited; i++)
                {
                    waited = Count($"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {waiterId} AND STATE LIKE '%metadata lock%'") > 0;
                    if (!waited) Thread.Sleep(100);
                }
            }, awkward);
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(waited, Is.True, "the wait did not wait on the held table's lock");
            Assert.That(wait.Wait(TimeSpan.FromMinutes(1)) ? wait.Result : (SkippedTableWaitOutcome?)null, Is.EqualTo(SkippedTableWaitOutcome.Released),
                "once the hold ended, the wait returned so the read can run again");
            Exec(_connection, $"DROP TABLE {Q(awkward + "_zPartner")}");
            Assert.That(SkippedTableWait.WaitForTable(waiter, new SkippedTable(_database, awkward + "_zPartner"), 0), Is.EqualTo(SkippedTableWaitOutcome.Gone),
                "a table that is gone ends the wait at once");
        }
        finally
        {
            Exec(_connection, $"DROP TABLE IF EXISTS {Q(awkward)}, {Q(awkward + "_zPartner")}");
        }
    }

    // A hold that outlasts the session's lock wait stops the wait with the table and the limit named.
    [Test]
    public void TheWaitForASkippedTable_StopsAtTheSessionsLockWait_NamingTheTable()
    {
        using var waiter = Open();
        Exec(waiter, "SET SESSION lock_wait_timeout = 1");
        SkippedTableWaitTimeoutException stopped = null;
        var held = WhileHeld(() =>
        {
            try { SkippedTableWait.WaitForTable(waiter, new SkippedTable(_database, "Held"), 0); }
            catch (SkippedTableWaitTimeoutException e) { stopped = e; }
        });
        Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
        Assert.That(stopped?.Message, Does.Contain($"{_database}.Held").And.Contain("(1 seconds)"),
            "the wait must stop at the lock wait and say which table and how long");
    }

    // The wait taken inside a transaction that already holds a lock the DDL needs: the engine's deadlock detection ends
    // it (as a deadlock, for the ordinary deadlock retry, or by failing the DDL), long before the lock wait would.
    [Test]
    public void TheWaitForASkippedTable_InsideATransactionTheDdlWaitsOn_EndsWithoutHanging()
    {
        Exec(_connection, $"CREATE TABLE {Q("aFirst")} (id INT PRIMARY KEY)");
        Exec(_connection, $"CREATE TABLE {Q("zSecond")} (id INT PRIMARY KEY)");
        using var waiter = Open();
        using var renamer = Open();
        try
        {
            Exec(waiter, "SET SESSION lock_wait_timeout = 120");
            Exec(waiter, "START TRANSACTION");
            Scalar(waiter, $"SELECT SQL_NO_CACHE COUNT(*) FROM {Q("zSecond")}");
            var renamerId = Convert.ToInt64(Scalar(renamer, "SELECT CONNECTION_ID()"));
            var rename = Task.Run(() =>
            {
                try { Exec(renamer, $"RENAME TABLE {Q("aFirst")} TO {Q("aFirst_h")}, {Q("zSecond")} TO {Q("zSecond_h")}"); }
                catch (DbException) { /* the deadlock may be resolved by failing the RENAME */ }
            });
            for (var i = 0; i < 100 && !Convert.ToString(Scalar(_connection,
                     $"SELECT IFNULL(MAX(STATE), '') FROM information_schema.PROCESSLIST WHERE ID = {renamerId}"))!.Contains("metadata lock", StringComparison.OrdinalIgnoreCase); i++)
                Thread.Sleep(100);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var outcome = SkippedTableWait.WaitForTable(waiter, new SkippedTable(_database, "aFirst"), 0);
            Exec(waiter, "ROLLBACK");
            rename.Wait(TimeSpan.FromMinutes(1));
            Assert.Multiple(() =>
            {
                Assert.That(outcome, Is.AnyOf(SkippedTableWaitOutcome.Deadlock, SkippedTableWaitOutcome.Released, SkippedTableWaitOutcome.Gone));
                Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "the wait hung on a deadlock instead of ending");
            });
        }
        finally
        {
            try { Exec(waiter, "ROLLBACK"); } catch (DbException) { /* already ended */ }
            Exec(_connection, $"DROP TABLE IF EXISTS {Q("aFirst")}, {Q("zSecond")}, {Q("aFirst_h")}, {Q("zSecond_h")}");
        }
    }

    // The reads that wait for a table trust what the catalog says of a table only from a row it returns. That rests on a
    // returned row never being a wrong one: read straight (no wait), the guard's PARTITIONS read and the existence check's
    // TABLES read of the partitioned table may come back without it, but never with it unpartitioned or of another type,
    // under a held lock or while another session loops copying ALTERs.
    [Test]
    public void ACatalogRowForAChangingTable_IsAbsentOrRight_NeverWrong()
    {
        var wrong = new List<string>();
        var absent = 0;
        var read = 0;
        void ReadOnce(string when)
        {
            read++;
            var partitions = Convert.ToString(Scalar(_connection,
                $"SELECT CAST(CONCAT(COUNT(*), '/', IFNULL(SUM(PARTITION_NAME IS NULL), 0)) AS CHAR) FROM INFORMATION_SCHEMA.PARTITIONS "
                + $"WHERE TABLE_SCHEMA = '{_database}' AND `{_database}`.SchemaSmith_IdentifierKey(TABLE_SCHEMA) = `{_database}`.SchemaSmith_IdentifierKey('{_database}') "
                + $"AND `{_database}`.SchemaSmith_IdentifierKey(TABLE_NAME) = `{_database}`.SchemaSmith_IdentifierKey('Held')"));
            var type = Convert.ToString(Scalar(_connection,
                $"SELECT IFNULL(MAX(TABLE_TYPE), '-') FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_database}' "
                + $"AND `{_database}`.SchemaSmith_IdentifierKey(TABLE_SCHEMA) = `{_database}`.SchemaSmith_IdentifierKey('{_database}') "
                + $"AND TABLE_NAME = 'Held' AND `{_database}`.SchemaSmith_IdentifierKey(TABLE_NAME) = `{_database}`.SchemaSmith_IdentifierKey('Held')"));
            if (partitions == "0/0") absent++;
            else if (partitions != "2/0") wrong.Add($"{when}: PARTITIONS rows/unnamed {partitions}");
            if (type == "-") absent++;
            else if (type != "BASE TABLE") wrong.Add($"{when}: TABLE_TYPE {type}");
        }

        var held = WhileHeld(() => { for (var i = 0; i < 20; i++) ReadOnce("held"); });

        using var alterer = Open();
        using var stop = new CancellationTokenSource();
        var altered = 0;
        Exception alterFailure = null;
        var alters = Task.Run(() =>
        {
            var k = 0;
            while (!stop.IsCancellationRequested)
            {
                Exec(alterer, $"ALTER TABLE `{_database}`.`Held` COMMENT = 'c{k++ % 2}', ALGORITHM=COPY");
                Interlocked.Increment(ref altered);
            }
        });
        try { for (var i = 0; i < 300; i++) ReadOnce("copy loop"); }
        finally
        {
            stop.Cancel();
            try { alters.Wait(TimeSpan.FromMinutes(1)); }
            catch (AggregateException e) { alterFailure = e.InnerException; }
        }
        // The loop ends on cancellation without an error: a failed ALTER means nothing was racing the reads.
        Assert.That(alterFailure, Is.Null, $"the other session's ALTER failed, so nothing raced the reads: {alterFailure?.Message}");
        Assert.That(altered, Is.GreaterThan(0), "no ALTER ran while the reads did; the test proved nothing");

        TestContext.Out.WriteLine($"{read} reads of each shape; {absent} came back without the table");
        Assert.That(held, Is.True, "the RENAME did not hold its lock on Held; the test proved nothing");
        Assert.That(wrong, Is.Empty, "a catalog row for the changing table was present and wrong");
    }

    // The guard's read as the step-8 drop guard and the destructive-change gate call it: the tables to lock in, the
    // partitioned flags out, as "name:flag" in name order.
    private string PartitionedAfterWait(IDbConnection connection, params string[] tables)
    {
        Exec(connection, "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LockTables");
        Exec(connection, "CREATE TEMPORARY TABLE _SchemaSmith_LockTables (RowId INT AUTO_INCREMENT PRIMARY KEY, TABLE_NAME VARCHAR(128) COLLATE utf8mb4_bin NOT NULL) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
        foreach (var table in tables) Exec(connection, $"INSERT INTO _SchemaSmith_LockTables (TABLE_NAME) VALUES ('{table}')");
        Exec(connection, $"CALL `{_database}`.SchemaSmith_PartitionedAfterWait('{_database}')");
        var flags = new List<string>();
        foreach (var table in tables.OrderBy(t => t, StringComparer.Ordinal))
            flags.Add($"{table}:{Convert.ToInt32(Scalar(connection, $"SELECT IFNULL(MAX(Partitioned), -1) FROM _SchemaSmith_CatPartitioned WHERE TableKey = `{_database}`.SchemaSmith_IdentifierKey('{table}')"))}");
        return string.Join(",", flags);
    }

    private IEnumerable<(string Label, string Sql)> Snapshots()
    {
        yield return ("TABLES", $"CALL `{_database}`.SchemaSmith_SnapshotCatalogTables('{_database}')");
        yield return ("COLUMNS", $"CALL `{_database}`.SchemaSmith_SnapshotCatalogColumns('{_database}')");
    }

    // "answered N" when the read completed (with what it says of Held), "raised 1684 naming Held" when it raised the skip.
    private string Outcome(string label, Action read, Func<int> answer)
    {
        try
        {
            read();
            return $"{label}: answered {answer()}";
        }
        catch (DbException e) when (ErrorNumber(e) == SkippedTable)
        {
            // Raised by a kindled check, the names are also in session variables; raised by the server (strict MariaDB), only in the message.
            var named = Convert.ToString(Scalar(_connection, "SELECT CONCAT(@ss_skipped_database, '.', @ss_skipped_table)"));
            Exec(_connection, "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL");
            // A server that folds names (lower_case_table_names 1 or 2) names the database and table in lowercase.
            var namesHeld = string.IsNullOrEmpty(named) || string.Equals(named, $"{_database}.Held", StringComparison.OrdinalIgnoreCase);
            return namesHeld && e.Message.Contains($"'{_database}'.'Held' was skipped", StringComparison.OrdinalIgnoreCase)
                ? $"{label}: raised 1684 naming Held"
                : $"{label}: raised 1684 naming [{named}] / {e.Message}";
        }
    }

    private int BaseTableExists(string table) => BaseTableExists(_connection, table);

    private int BaseTableExists(IDbConnection connection, string table)
    {
        Exec(connection, $"CALL `{_database}`.SchemaSmith_BaseTableExists('{_database}', '{table}', @ss_exists)");
        return Convert.ToInt32(Scalar(connection, "SELECT @ss_exists"));
    }

    private string Q(string table) => $"`{_database}`.`{table.Replace("`", "``")}`";

    private bool WhileHeld(Action reads, string table = "Held")
    {
        var partner = table + "_zPartner";
        using var holder = Open();
        Exec(holder, "START TRANSACTION");
        Scalar(holder, $"SELECT SQL_NO_CACHE COUNT(*) FROM {Q(partner)}");
        using var renamer = Open();
        var renamerId = Convert.ToInt64(Scalar(renamer, "SELECT CONNECTION_ID()"));
        var rename = Task.Run(() =>
        {
            using var cmd = renamer.CreateCommand();
            cmd.CommandTimeout = 0;
            cmd.CommandText = $"RENAME TABLE {Q(table)} TO {Q(table + "_h")}, {Q(partner)} TO {Q(partner + "_h")}";
            cmd.ExecuteNonQuery();
        });
        try
        {
            for (var i = 0; i < 100 && !Convert.ToString(Scalar(_connection,
                     $"SELECT IFNULL(MAX(STATE), '') FROM information_schema.PROCESSLIST WHERE ID = {renamerId}"))!.Contains("metadata lock", StringComparison.OrdinalIgnoreCase); i++)
                Thread.Sleep(100);
            var held = LockIsHeld(table);
            reads();
            return held && LockIsHeld(table);
        }
        finally
        {
            try { Exec(_connection, $"KILL QUERY {renamerId}"); }
            catch (DbException) { /* the rename may already have ended */ }
            try { rename.Wait(TimeSpan.FromMinutes(1)); }
            catch (AggregateException) { /* the killed RENAME ends in "Query execution was interrupted" */ }
            Exec(holder, "ROLLBACK");
        }
    }

    // The control: a plain read of the held table must wait on the lock and time out.
    private bool LockIsHeld(string table = "Held")
    {
        try
        {
            Exec(_connection, "SET SESSION lock_wait_timeout = 1");
            Scalar(_connection, $"SELECT SQL_NO_CACHE COUNT(*) FROM {Q(table)}");
            return false;
        }
        catch (DbException e) when (ErrorNumber(e) == 1205) { return true; }
        finally { Exec(_connection, "SET SESSION lock_wait_timeout = DEFAULT"); }
    }

    private static int ErrorNumber(DbException e) => Convert.ToInt32(e.GetType().GetProperty("Number")?.GetValue(e) ?? 0);

    private bool ServerVersionAtLeast(int major, int minor)
    {
        var version = Convert.ToString(Scalar(_connection, "SELECT VERSION()"))!.Split('-')[0].Split('.');
        return int.Parse(version[0]) > major || (int.Parse(version[0]) == major && int.Parse(version[1]) >= minor);
    }

    private IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        // The helpers' temporary tables are in the session's current database, so it works in this one, as a deploy does.
        Exec(connection, $"USE `{_database}`");
        return connection;
    }

    private int Count(string sql) => Convert.ToInt32(Scalar(_connection, sql));

    private static object Scalar(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
