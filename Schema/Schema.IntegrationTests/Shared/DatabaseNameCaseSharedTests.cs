// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Where the server keeps database names apart by case, a second database whose name differs from this one's in case only
/// is another database: its tables, events, checks and grants are not this one's.
/// </summary>
public abstract class DatabaseNameCaseSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private const string Table = "dbcase_t", Changed = "dbcase_d", Parent = "dbcase_p", Event = "dbcase_ev", Routine = "dbcase_r";
    private IDbConnection _connection;
    private string _twin = "", _account = "";
    private object _twinChecks;

    [OneTimeSetUp]
    public void CreateTheTwin()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
        if (Convert.ToInt32(Scalar("SELECT @@lower_case_table_names")) != 0) Assert.Ignore("needs a server that keeps database names apart by case (lower_case_table_names=0)");
        // MariaDB 10.6.8 empties a database whose name differs in case from a dropped one and sorts after it (MDEV-28802): the one dropped is
        // the later one.
        Assert.That(MainDb.ToLowerInvariant(), Is.Not.EqualTo(MainDb), "setup: the main database's name needs a capital letter");
        _twin = MainDb.ToLowerInvariant();
        _account = $"'dbcase_{Guid.NewGuid().ToString("N")[..8]}'@'%'";
        Exec($"CREATE DATABASE `{_twin}`");
        Exec($"CREATE USER {_account} IDENTIFIED BY 'DbCase-1-{Guid.NewGuid():N}'");
        foreach (var db in new[] { _twin, MainDb })
        {
            var own = db == _twin ? "there" : "here";
            Exec($"CREATE TABLE `{db}`.`{Parent}` (id INT PRIMARY KEY) ENGINE=InnoDB");
            Exec($"CREATE TABLE `{db}`.`{Table}` (id INT PRIMARY KEY, {own} INT, gone INT, KEY ix_{own} ({own}), "
                 + $"CONSTRAINT fk_dbcase_{own} FOREIGN KEY ({own}) REFERENCES `{_twin}`.`{Parent}` (id)"
                 + (db == _twin ? ", CONSTRAINT ck_dbcase_there CHECK (gone > 0)" : "") + ") ENGINE=InnoDB");
            Exec($"CREATE TABLE `{db}`.`{Changed}` (id INT PRIMARY KEY, {own} INT, gone INT{(db == _twin ? ", CONSTRAINT ck_dbcase_changed CHECK (gone > 0)" : "")}) ENGINE=InnoDB");
            Exec($"CREATE EVENT `{db}`.`{Event}` ON SCHEDULE EVERY 1 DAY DISABLE COMMENT '{own}' DO SET @ss_noop = 1");
            Exec($"CREATE PROCEDURE `{db}`.`{Routine}`() SELECT 1");
        }
        Exec($"GRANT EXECUTE ON PROCEDURE `{_twin}`.`{Routine}` TO {_account}");
        // None before MySQL 8.0.16, which reads a CHECK and keeps nothing of it.
        _twinChecks = Scalar(TwinChecks);
    }

    private string TwinChecks => $"SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE CONSTRAINT_NAME = 'ck_dbcase_changed' AND BINARY TABLE_SCHEMA = '{_twin}'";

    [OneTimeTearDown]
    public void DropTheTwin()
    {
        try
        {
            if (_twin == "") return;
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Changed}`");
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Parent}`");
            Exec($"DROP EVENT IF EXISTS `{MainDb}`.`{Event}`");
            Exec($"DROP PROCEDURE IF EXISTS `{MainDb}`.`{Routine}`");
            Exec($"DELETE FROM SchemaSmith_ProductOwnership WHERE ProductName = 'DbCaseProduct'");
            Exec($"DROP DATABASE IF EXISTS `{_twin}`");
            Exec($"DROP USER IF EXISTS {_account}");
        }
        finally { _connection.Dispose(); }
    }

    [Test]
    public void ATable_IsExtractedWithItsOwnColumnsIndexesAndKeys()
    {
        var table = JObject.Parse(Scalar($"CALL SchemaSmith_GenerateTableJSON('{MainDb}', '{Table}')").ToString());

        string Names(string list, string property = "Name") => string.Join(",", ((JArray)table[list] ?? []).Values<string>(property)).Replace("`", "");
        Assert.Multiple(() =>
        {
            Assert.That(Names("Columns"), Is.EqualTo("gone,here,id"));
            Assert.That(Names("Indexes").Split(','), Is.EquivalentTo(new[] { "PRIMARY", "ix_here" }));
            Assert.That(Names("CheckConstraints"), Is.Empty);
            Assert.That(Names("ForeignKeys"), Is.EqualTo("fk_dbcase_here"));
            Assert.That(Names("ForeignKeys", "RelatedTableSchema"), Is.EqualTo(_twin), "the key points at the other database");
        });
    }

    [Test]
    public void AnEvent_IsExtractedAlone()
    {
        var rows = Rows($"CALL SchemaSmith_GenerateEventJson('{MainDb}', '{Event}')");

        Assert.That(rows, Has.Count.EqualTo(1).And.One.Contains("here").And.None.Contains("there"));
    }

    [Test]
    public void AnUnchangedEvent_IsLeftAlone()
    {
        var statements = Rows($"CALL SchemaSmith_EventQuench('DbCaseProduct', '{MainDb}', '[{{ \"Name\": \"{Event}\", \"Definition\": \"SET @ss_noop = 1\", "
                              + "\"ScheduleType\": \"EVERY\", \"Interval\": \"1 DAY\", \"Status\": \"DISABLE\", \"Preserve\": false, \"Comment\": \"here\" }]', 0, 0, 'Main')");

        Assert.That(statements, Has.None.Contains("CREATE EVENT").And.None.Contains("DROP EVENT").And.None.Contains("ALTER EVENT"));
    }

    // A grant read from the other database would be put on this one's procedure, for an account that never had it.
    [Test]
    public void TheOtherDatabasesGrants_AreNotReadAsThisOnes()
    {
        Assert.That(Rows($"CALL SchemaSmith_CapturePermissions('{MainDb}', '{Routine}', 'PROCEDURE')"), Is.All.Empty);
        Assert.That(Rows($"CALL SchemaSmith_CapturePermissions('{MainDb}', 'dbcase_none', 'PROCEDURE')"), Is.All.Empty, "a routine with no grants reads the same way");
    }

    [Test]
    public void ADroppedColumn_LeavesTheOtherDatabasesCheckOut()
    {
        var json = $"[{{ \"Name\": \"{Changed}\", \"Columns\": [ {{ \"Name\": \"id\", \"DataType\": \"INT\" }}, {{ \"Name\": \"here\", \"DataType\": \"INT\", \"Nullable\": true }} ], "
                   + "\"Indexes\": [ { \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"id\" } ] }]";

        Exec($"CALL SchemaSmith_TableQuench('DbCaseProduct', '{MainDb}', '{json}', 0, 0, 0)");

        Assert.Multiple(() =>
        {
            Assert.That(Columns(MainDb), Is.EqualTo("id,here"));
            Assert.That(Columns(_twin), Is.EqualTo("id,there,gone"));
            Assert.That(Scalar(TwinChecks),
                Is.EqualTo(_twinChecks), "the other database keeps its check");
        });
    }

    private string Columns(string db) =>
        Scalar($"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY ORDINAL_POSITION) FROM information_schema.COLUMNS WHERE BINARY TABLE_SCHEMA = '{db}' AND TABLE_NAME = '{Changed}'").ToString();

    private List<string> Rows(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
        return rows;
    }

    private object Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() ?? "";
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
