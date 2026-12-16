// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The MySQL and MariaDB scripts match catalog rows through SchemaSmith_IdentifierKey(), and beside each such match
/// carry a lookup MariaDB can use: (@@lower_case_table_names = 2 OR TABLE_NAME = CONVERT(key USING utf8mb3)). That
/// lookup is only an addition if it never drops a row the keyed match keeps; a table it missed would read as absent,
/// and a deploy would try to create it again. Every catalog view the scripts read this way is checked here, on
/// whatever server and lower_case_table_names setting the leg runs, for a table, a partitioned table, a view and
/// tables named outside ASCII, looked up in the declared spelling, all lower case, all upper case, and for a table that
/// does not exist.
/// </summary>
public abstract class CatalogLookupSupersetSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private static readonly string[] Views =
        ["COLUMNS", "STATISTICS", "TABLES", "PARTITIONS", "TABLE_CONSTRAINTS", "KEY_COLUMN_USAGE", "CHECK_CONSTRAINTS", "PERIODS", "KEY_PERIOD_USAGE"];

    private const string Keyed = "SchemaSmith_IdentifierKey(v.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@db) AND SchemaSmith_IdentifierKey(v.TABLE_NAME) = SchemaSmith_IdentifierKey(@t)";
    // The production form, as the scripts MySQL shares carry it: MariaDB runs the comment, MySQL skips it.
    private const string Lookup =
        "/*M! AND (@@lower_case_table_names = 2 OR v.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @db, LOWER(@db)) USING utf8mb3))"
        + " AND (@@lower_case_table_names = 2 OR v.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @t, LOWER(@t)) USING utf8mb3)) */";

    private IDbConnection _connection = null!;
    private readonly string _database = "SsLookup_" + Guid.NewGuid().ToString("N")[..8];
    private int _lowerCaseTableNames;

    [OneTimeSetUp]
    public void CreateTheObjects()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
        _lowerCaseTableNames = Convert.ToInt32(Scalar("SELECT @@lower_case_table_names"));
        Exec($"CREATE DATABASE `{_database}`");
        Exec($"CREATE TABLE `{_database}`.`Parent` (id INT PRIMARY KEY) ENGINE=InnoDB");
        Exec($"CREATE TABLE `{_database}`.`MixedCase` (id INT PRIMARY KEY, other_id INT, amount INT, KEY ix_other (other_id), "
             + $"CONSTRAINT fk_mixed_parent FOREIGN KEY (other_id) REFERENCES `{_database}`.`Parent` (id), CONSTRAINT ck_amount CHECK (amount >= 0)) ENGINE=InnoDB");
        Exec($"CREATE TABLE `{_database}`.`PartedCase` (id INT PRIMARY KEY) ENGINE=InnoDB PARTITION BY HASH(id) PARTITIONS 2");
        Exec($"CREATE VIEW `{_database}`.`MixedView` AS SELECT id FROM `{_database}`.`MixedCase`");
        // Letters outside ASCII: the server's lower-casing of a stored name and LOWER() of the declared one must agree.
        Exec($"CREATE TABLE `{_database}`.`Ärger` (id INT PRIMARY KEY) ENGINE=InnoDB");
        Exec($"CREATE TABLE `{_database}`.`İndex` (id INT PRIMARY KEY) ENGINE=InnoDB");
        // Under lower_case_table_names 0 the same letters in another case are another table; the lookup must keep them apart.
        if (_lowerCaseTableNames == 0) Exec($"CREATE TABLE `{_database}`.`mixedcase` (id INT PRIMARY KEY, extra INT) ENGINE=InnoDB");
    }

    [OneTimeTearDown]
    public void DropTheObjects()
    {
        try { Exec($"DROP DATABASE IF EXISTS `{_database}`"); }
        finally { _connection.Dispose(); }
    }

    [Test]
    public void TheLookupBesideEachKeyedMatch_NeverDropsARowTheKeyKeeps()
    {
        var views = Views.Where(HasBothNameColumns).ToList();
        Assert.That(views, Does.Contain("COLUMNS").And.Contain("STATISTICS").And.Contain("TABLES"), "the core catalog views must be checked on every server");

        var databases = new[] { _database, _database.ToLowerInvariant() };
        var tables = new[] { "MixedCase", "mixedcase", "MIXEDCASE", "PartedCase", "MixedView", "Ärger", "ärger", "ÄRGER", "İndex", "NoSuchTable" };
        var mismatches = new List<string>();
        var rowsKept = 0;
        foreach (var view in views)
        foreach (var db in databases)
        foreach (var table in tables)
        {
            Exec($"SET @db = '{db}', @t = '{table}'");
            var keyed = Count($"SELECT COUNT(*) FROM information_schema.{view} v WHERE {Keyed}");
            var looked = Count($"SELECT COUNT(*) FROM information_schema.{view} v WHERE {Keyed} {Lookup}");
            rowsKept += keyed;
            if (keyed != looked) mismatches.Add($"{view} {db}.{table}: keyed {keyed}, with the lookup {looked}");
        }

        Exec($"SET @db = '{_database}', @t = 'MixedCase'");
        Assert.Multiple(() =>
        {
            Assert.That(mismatches, Is.Empty, $"lower_case_table_names={_lowerCaseTableNames}: the lookup dropped rows the keyed match keeps");
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.COLUMNS v WHERE {Keyed} {Lookup}"), Is.EqualTo(3),
                "the declared table's three columns, found through the lookup");
            Assert.That(rowsKept, Is.GreaterThan(20), $"the keyed matches found {rowsKept} rows in {string.Join(", ", views)}; the objects or the scan are broken");
        });
    }

    // A read that needs only a table's schema and name, as the scripts write it: the schema lookup and no name lookup.
    private const string SchemaLookup =
        "/*M! AND (@@lower_case_table_names = 2 OR v.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @db, LOWER(@db)) USING utf8mb3)) */";

    private static readonly (string View, string Columns)[] DataReads =
    [
        ("TABLES", "v.TABLE_NAME, v.TABLE_TYPE, v.ENGINE, v.ROW_FORMAT"),
        ("COLUMNS", "v.TABLE_NAME, v.COLUMN_NAME, v.COLUMN_TYPE"),
        ("STATISTICS", "v.TABLE_NAME, v.INDEX_NAME, v.COLUMN_NAME"),
        ("PARTITIONS", "v.TABLE_NAME, v.PARTITION_NAME"),
        ("TABLE_CONSTRAINTS", "v.TABLE_NAME, v.CONSTRAINT_NAME, v.CONSTRAINT_TYPE"),
        ("KEY_COLUMN_USAGE", "v.TABLE_NAME, v.CONSTRAINT_NAME, v.COLUMN_NAME"),
    ];

    /// <summary>
    /// The lookups must give the same answer while another session's DDL holds a table, not only on a quiet server: a
    /// lookup that makes the server open a table the keyed read did not need to open turns "exists" into a skipped
    /// table (warning 1684), which reads as absent. A RENAME on another connection holds an exclusive metadata lock on
    /// a table, and every form the scripts use must return the same rows and the same warnings as its keyed form, for
    /// that table and for a table beside it.
    /// </summary>
    [Test]
    public void UnderAnotherSessionsDdl_TheLookupsGiveTheKeyedAnswer()
    {
        if (Platform != Platform.MariaDb) Assert.Ignore("MySQL skips the /*M! */ lookups, so each form is the keyed read.");

        var reads = new List<(string Label, string Keyed, string Rewritten)>();
        foreach (var (view, columns) in DataReads)
            reads.Add(($"{view} data", $"SELECT {columns} FROM information_schema.{view} v WHERE {Keyed}",
                $"SELECT {columns} FROM information_schema.{view} v WHERE {Keyed} {Lookup}"));
        reads.Add(("TABLES names", $"SELECT v.TABLE_SCHEMA, v.TABLE_NAME FROM information_schema.TABLES v WHERE {Keyed}",
            $"SELECT v.TABLE_SCHEMA, v.TABLE_NAME FROM information_schema.TABLES v WHERE {Keyed} {SchemaLookup}"));
        reads.Add(("TABLES count", $"SELECT COUNT(*) FROM information_schema.TABLES v WHERE {Keyed}",
            $"SELECT COUNT(*) FROM information_schema.TABLES v WHERE {Keyed} {SchemaLookup}"));
        const string inList = "SchemaSmith_IdentifierKey(v.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@db) "
                              + "AND SchemaSmith_IdentifierKey(v.TABLE_NAME) IN (SchemaSmith_IdentifierKey(@t), SchemaSmith_IdentifierKey('NoSuchTable'))";
        reads.Add(("TABLES count IN", $"SELECT COUNT(*) FROM information_schema.TABLES v WHERE {inList}",
            $"SELECT COUNT(*) FROM information_schema.TABLES v WHERE {inList} {SchemaLookup}"));

        Exec($"CREATE TABLE `{_database}`.`Locked` (id INT PRIMARY KEY, other_id INT, KEY ix_other (other_id), "
             + $"CONSTRAINT fk_locked_parent FOREIGN KEY (other_id) REFERENCES `{_database}`.`Parent` (id)) ENGINE=InnoDB");
        Exec($"CREATE TABLE `{_database}`.`Locked_zPartner` (id INT PRIMARY KEY) ENGINE=InnoDB");
        try
        {
            var (mismatches, keyedSkips, held) = ReadAllWhileHeld(reads);
            Assert.Multiple(() =>
            {
                Assert.That(held, Is.True, "the RENAME did not hold its lock on Locked through the reads; the test proved nothing");
                Assert.That(keyedSkips, Is.GreaterThan(0), "no keyed read skipped the held table, so the lock never reached the catalog reads");
                Assert.That(mismatches, Is.Empty, "a lookup changed what a catalog read returns while another session's DDL holds the table");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{_database}`.`Locked`, `{_database}`.`Locked_zPartner`");
        }
    }

    // A deterministic hold, not a race against a copy: the holder's open transaction keeps a shared lock on the partner,
    // and a RENAME of both tables takes its exclusive locks in name order, so it is granted Locked and then waits on the
    // partner, holding Locked until it is killed.
    private (List<string> Mismatches, int KeyedSkips, bool Held) ReadAllWhileHeld(List<(string Label, string Keyed, string Rewritten)> reads)
    {
        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        holder.Open();
        Exec(holder, "START TRANSACTION");
        Scalar(holder, $"SELECT SQL_NO_CACHE COUNT(*) FROM `{_database}`.`Locked_zPartner`");

        using var renamer = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        renamer.Open();
        var renamerId = Convert.ToInt64(Scalar(renamer, "SELECT CONNECTION_ID()"));
        var rename = Task.Run(() =>
        {
            using var cmd = renamer.CreateCommand();
            cmd.CommandTimeout = 0;
            cmd.CommandText = $"RENAME TABLE `{_database}`.`Locked` TO `{_database}`.`Locked_h`, `{_database}`.`Locked_zPartner` TO `{_database}`.`Locked_zPartner_h`";
            cmd.ExecuteNonQuery();
        });
        var mismatches = new List<string>();
        var keyedSkips = 0;
        var held = false;
        try
        {
            for (var i = 0; i < 100 && !RenameIsWaiting(renamerId); i++) Thread.Sleep(100);
            held = LockIsHeld();
            foreach (var table in new[] { "Locked", "MixedCase" })
            {
                foreach (var (label, keyed, rewritten) in reads)
                {
                    Exec($"SET @db = '{_database}', @t = '{table}'");
                    var k = ReadWithWarnings(keyed);
                    var r = ReadWithWarnings(rewritten);
                    if (k.Contains("1684", StringComparison.Ordinal)) keyedSkips++;
                    if (k != r) mismatches.Add($"{label}, {table}:\n      keyed:       {k}\n      with lookup: {r}");
                }
            }
            held = held && LockIsHeld();
        }
        finally
        {
            try { Exec($"KILL QUERY {renamerId}"); }
            catch (DbException) { /* the rename may already have ended */ }
            try { rename.Wait(TimeSpan.FromMinutes(1)); }
            catch (AggregateException) { /* the killed RENAME ends in "Query execution was interrupted" */ }
            Exec(holder, "ROLLBACK");
            Exec("SET SESSION lock_wait_timeout = DEFAULT");
        }
        return (mismatches, keyedSkips, held);
    }

    private bool RenameIsWaiting(long renamerId) =>
        Convert.ToString(Scalar($"SELECT IFNULL(MAX(STATE), '') FROM information_schema.PROCESSLIST WHERE ID = {renamerId}"))!
            .Contains("metadata lock", StringComparison.OrdinalIgnoreCase);

    // The control: a plain read of the table must wait on the lock and time out.
    private bool LockIsHeld()
    {
        try
        {
            Exec($"SET SESSION lock_wait_timeout = 1");
            Scalar(_connection, $"SELECT SQL_NO_CACHE COUNT(*) FROM `{_database}`.`Locked` WHERE id = 1");
            return false;
        }
        catch (DbException e) when (e.Message.Contains("Lock wait timeout", StringComparison.OrdinalIgnoreCase)) { return true; }
        finally { Exec("SET SESSION lock_wait_timeout = 5"); }
    }

    // The rows in order, then the warnings that name this test's database (another database's DDL is not this test's).
    private string ReadWithWarnings(string sql)
    {
        var rows = new List<string>();
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandTimeout = 60;
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i)))));
        }
        var warnings = new List<string>();
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = "SHOW WARNINGS";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (Convert.ToString(reader.GetValue(2))!.Contains(_database, StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"{reader.GetValue(1)} {reader.GetValue(2)}");
        }
        rows.Sort(StringComparer.Ordinal);
        return $"[{string.Join("; ", rows)}] warnings [{string.Join("; ", warnings)}]";
    }

    private bool HasBothNameColumns(string view) =>
        Count("SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = 'information_schema' "
              + $"AND TABLE_NAME = '{view}' AND COLUMN_NAME IN ('TABLE_SCHEMA', 'TABLE_NAME')") == 2;

    private int Count(string sql) => Convert.ToInt32(Scalar(sql));

    private object Scalar(string sql) => Scalar(_connection, sql);

    private void Exec(string sql) => Exec(_connection, sql);

    private static object Scalar(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
