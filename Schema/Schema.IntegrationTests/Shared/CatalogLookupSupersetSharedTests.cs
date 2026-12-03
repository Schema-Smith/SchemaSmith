// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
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

    private bool HasBothNameColumns(string view) =>
        Count("SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = 'information_schema' "
              + $"AND TABLE_NAME = '{view}' AND COLUMN_NAME IN ('TABLE_SCHEMA', 'TABLE_NAME')") == 2;

    private int Count(string sql) => Convert.ToInt32(Scalar(sql));

    private object Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
