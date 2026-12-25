// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using Schema.DataAccess;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Shared GenerateTableJSON integration tests for the MySQL/MariaDb family. The MySQL and MariaDb
/// subclasses supply the platform + fixture accessors; every [Test] body here runs on both engines.
/// </summary>
public abstract class GenerateTableJsonSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection _connection = null!;
    private string _testDb = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _testDb = MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();

        // ForgeKindler is already deployed by the fixture
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _connection?.Close();
        _connection?.Dispose();
    }

    [Test]
    public void GenerateTableJSON_ActorTable_ReturnsValidJson()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'actor')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        Assert.That(json, Is.Not.Empty);
        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table, Is.Not.Null);
        Assert.That(table.Name, Does.Contain("actor"));
    }

    [Test]
    public void GenerateTableJSON_ActorTable_HasExpectedColumns()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'actor')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table.Columns, Has.Count.EqualTo(4));

        // Verify actor_id column
        var actorId = (MySqlColumn)table.Columns.Find(c => c.Name.Contains("actor_id"));
        Assert.That(actorId, Is.Not.Null);
        Assert.That(actorId.AutoIncrement, Is.True);
        Assert.That(actorId.Nullable, Is.False);

        // Verify first_name column
        var firstName = table.Columns.Find(c => c.Name.Contains("first_name"));
        Assert.That(firstName, Is.Not.Null);
        Assert.That(firstName.DataType, Does.Contain("varchar"));
        Assert.That(firstName.Nullable, Is.False);

        // Verify last_update column
        var lastUpdate = table.Columns.Find(c => c.Name.Contains("last_update"));
        Assert.That(lastUpdate, Is.Not.Null);
        Assert.That(lastUpdate.DataType, Does.Contain("timestamp"));
    }

    // MySQL 5.7 reports a BTREE key on a POINT column as prefix 25, the whole value; extraction writes it as declared.
    [Test]
    public void GenerateTableJSON_BtreeKeyOnAPoint_IsExtractedWithoutAPrefix()
    {
        if (Platform != Platform.MySQL) Assert.Ignore("Only MySQL gives a POINT key an implicit prefix.");
        using (var versionCmd = _connection.CreateCommand())
        {
            versionCmd.CommandText = "SELECT VERSION()";
            if (VersionHelper.ParsePatchComparable(versionCmd.ExecuteScalar()?.ToString(), Platform) >= 80000)
                Assert.Ignore("MySQL 8.0 and later refuse a BTREE key on a POINT column.");
        }
        var table = $"pt_{Guid.NewGuid():N}"[..16];
        using var command = _connection.CreateCommand();
        command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (Id INT PRIMARY KEY, Val POINT NOT NULL, KEY ix_val (Val) USING BTREE)";
        command.ExecuteNonQuery();
        try
        {
            command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', '{table}')";
            var json = "";
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    json += reader[0];

            var extracted = (MySqlTable)PlatformDeserializer.DeserializeTable(json, Platform);
            Assert.That(extracted.Indexes.Single(i => i.Name.Contains("ix_val")).IndexColumns, Is.EqualTo("`Val`"));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    // The catalog prefixes a check's string literals with a charset introducer, which extraction removes. Removing every
    // _utf8mb4 / _binary / _latin1 it found also cut them out of names and text: `raw_binary` came out as `raw`.
    [Test]
    public void GenerateTableJSON_ACheckReadingNamesThatEndInACharsetName_KeepsThem_AndLosesOnlyTheIntroducer()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'information_schema' AND TABLE_NAME = 'CHECK_CONSTRAINTS'";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0) Assert.Ignore("This server keeps no check constraints.");
        var table = $"ck_{Guid.NewGuid():N}"[..16];
        command.CommandText = $"CREATE TABLE `{_testDb}`.`{table}` (Id INT PRIMARY KEY, raw_binary INT, note_latin1 VARCHAR(20), " +
                              $"CONSTRAINT `{table}_ck` CHECK (raw_binary > 0 AND note_latin1 <> _utf8mb4'x_binary' AND note_latin1 <> '_latin1' AND note_latin1 <> 'x _utf8mb4'))";
        command.ExecuteNonQuery();
        try
        {
            command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', '{table}')";
            var json = "";
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    json += reader[0];

            var expression = ((MySqlTable)PlatformDeserializer.DeserializeTable(json, Platform)).CheckConstraints.Single().Expression;
            Assert.Multiple(() =>
            {
                Assert.That(expression, Does.Contain("`raw_binary`"));
                Assert.That(expression, Does.Contain("`note_latin1`"));
                Assert.That(expression, Does.Contain("'x_binary'"));
                Assert.That(expression, Does.Contain("'_latin1'").And.Contain("'x _utf8mb4'"), "a literal keeps its own text");
                Assert.That(expression, Does.Not.Contain("_utf8mb4'x_binary'"), "the introducer is the catalog's, not the declaration's");
            });
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS `{_testDb}`.`{table}`";
            command.ExecuteNonQuery();
        }
    }

    [Test]
    public void GenerateTableJSON_ActorTable_HasPrimaryKey()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'actor')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        var primaryKey = table.Indexes.Find(i => i.PrimaryKey);
        Assert.That(primaryKey, Is.Not.Null);
        Assert.That(primaryKey.IndexColumns, Does.Contain("actor_id"));
    }

    [Test]
    public void GenerateTableJSON_FilmTable_HasForeignKeys()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'film')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table.ForeignKeys, Is.Not.Null);
        Assert.That(table.ForeignKeys.Count, Is.GreaterThanOrEqualTo(1));

        // Film should have FK to language table
        var languageFk = table.ForeignKeys.Find(fk => fk.RelatedTable.Contains("language"));
        Assert.That(languageFk, Is.Not.Null);
    }

    [Test]
    public void GenerateTableJSON_FilmTable_HasMultipleIndexes()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'film')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table.Indexes, Is.Not.Null);
        Assert.That(table.Indexes.Count, Is.GreaterThanOrEqualTo(2)); // PK + at least one FK index
    }

    [Test]
    public void GenerateTableJSON_FilmTextTable_HasFullTextIndex()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'film_text')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table.FullTextIndexes, Is.Not.Null);
        Assert.That(table.FullTextIndexes.Count, Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public void GenerateTableJSON_PaymentTable_ReturnsTableMetadata()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'payment')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        Assert.That(table, Is.Not.Null);
        Assert.That(table.Engine, Is.EqualTo("InnoDB"));
        Assert.That(table.CharacterSet, Is.Not.Null.And.Not.Empty);
        Assert.That(table.Collation, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void GenerateTableJSON_FilmTable_EnumDefaultIsQuoted()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'film')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        var rating = table.Columns.Find(c => c.Name.Contains("rating"));
        Assert.That(rating, Is.Not.Null, "Film table should have a rating column");
        Assert.That(rating.DataType, Does.Contain("enum").IgnoreCase);
        Assert.That(rating.Default, Is.EqualTo("'G'"), "ENUM default should be single-quoted");
    }

    [Test]
    public void GenerateTableJSON_ActorTable_TimestampDefaultIsNotQuoted()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', 'actor')";

        string json = "";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                json += reader[0];
        }

        var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
        var lastUpdate = table.Columns.Find(c => c.Name.Contains("last_update"));
        Assert.That(lastUpdate, Is.Not.Null);
        Assert.That(lastUpdate.Default, Does.Contain("CURRENT_TIMESTAMP").IgnoreCase,
            "CURRENT_TIMESTAMP defaults should not be quoted");
        Assert.That(lastUpdate.Default, Does.Not.StartWith("'"),
            "Function defaults should not be wrapped in quotes");
    }

    [Test]
    public void GenerateTableJSON_AllTestTables_ProduceValidJson()
    {
        using var command = _connection.CreateCommand();

        // Get all tables in test database
        command.CommandText = $@"
            SELECT TABLE_NAME
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = '{_testDb}'
            AND TABLE_TYPE = 'BASE TABLE'";

        var tables = new System.Collections.Generic.List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        Assert.That(tables.Count, Is.GreaterThan(0), "Test database should have tables");

        foreach (var tableName in tables)
        {
            command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_testDb}', '{tableName}')";

            string json = "";
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    json += reader[0];
            }

            Assert.That(json, Is.Not.Empty, $"Table {tableName} should return JSON");

            var table = PlatformDeserializer.DeserializeTable(json, Platform) as MySqlTable;
            Assert.That(table, Is.Not.Null, $"Table {tableName} JSON should deserialize");
            Assert.That(table.Name, Does.Contain(tableName), $"Table name should match for {tableName}");
            Assert.That(table.Columns, Is.Not.Null.And.Count.GreaterThan(0), $"Table {tableName} should have columns");
        }
    }

    // A table another session's DDL holds reads short past the lock wait, with only a warning on MariaDB and none the
    // caller can see on MySQL 5.7. The procedure refuses it with the lock-wait error instead of returning part of the
    // table. Its own database, so no read of MainDb meets the held table.
    [Test]
    [NonParallelizable]
    public void GenerateTableJSON_ATableAnotherSessionsDdlHolds_IsRefusedWithTheLockWaitError_NotReturnedShort()
    {
        var db = $"gtj_held_{Guid.NewGuid():N}"[..20];
        Exec(_connection, $"CREATE DATABASE `{db}`");
        try
        {
            using (var setup = OpenIn(db))
            {
                using (var kindle = setup.CreateCommand()) { kindle.CommandTimeout = 300; ForgeKindler.KindleTheForge(kindle, Platform); }
                Exec(setup, "CREATE TABLE busy_t (id INT PRIMARY KEY, w INT, x INT)");
                Exec(setup, "CREATE TABLE busy_t_zp (id INT PRIMARY KEY, y INT)");
            }

            using var locker = OpenIn(db);
            Exec(locker, "LOCK TABLES busy_t_zp WRITE");
            var renamer = OpenIn(db);
            var rename = System.Threading.Tasks.Task.Run(() => Exec(renamer, "RENAME TABLE busy_t TO busy_t_old, busy_t_zp TO busy_t"));
            try
            {
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); ; System.Threading.Thread.Sleep(200))
                {
                    using var check = locker.CreateCommand();
                    check.CommandText = "SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE INFO LIKE 'RENAME TABLE busy_t TO busy_t_old%' AND STATE LIKE 'Waiting for table metadata lock'";
                    if (Convert.ToInt32(check.ExecuteScalar()) > 0) break;
                    if (waited.Elapsed > TimeSpan.FromSeconds(30)) Assert.Fail("setup: the RENAME never waited on the held table");
                }

                using var reader = OpenIn(db);
                Exec(reader, "SET SESSION lock_wait_timeout = 2");
                var json = "";
                Exception refused = null;
                try
                {
                    using var command = reader.CreateCommand();
                    command.CommandTimeout = 60;
                    command.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{db}', 'busy_t')";
                    using var rows = command.ExecuteReader();
                    var set = 0;
                    do
                    {
                        json += $"[set {set++}, {rows.FieldCount} fields] ";
                        while (rows.Read()) json += rows[0] + " ";
                    } while (rows.NextResult());
                }
                catch (DbException ex)
                {
                    refused = ex;
                }
                // MySQL 8.0's data dictionary reads it in full past the hold; MariaDB and 5.7 read it short, which is refused.
                if (refused == null)
                    Assert.That(json, Does.Contain("`id`").And.Contain("`w`").And.Contain("`x`"), "the held table was returned short, not refused");
                else
                    Assert.That(refused.Message, Does.Contain("Lock wait timeout exceeded"), "the refusal is the lock-wait error, which extraction turns into its held-table stop");
            }
            finally
            {
                Exec(locker, "UNLOCK TABLES");
                rename.Wait(TimeSpan.FromSeconds(30));
                renamer.Dispose();
            }
        }
        finally
        {
            Exec(_connection, $"DROP DATABASE IF EXISTS `{db}`");
        }
    }

    private IDbConnection OpenIn(string database)
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        Exec(connection, $"USE `{database}`");
        return connection;
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
