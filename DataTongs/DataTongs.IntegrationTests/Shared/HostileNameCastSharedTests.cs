// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using DataTongs.IntegrationTests.Support;
using log4net;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Delivery;
using Schema.Isolators;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// A data cast of a table whose schema, name and columns hold every character a name can carry that SQL treats specially:
/// the run names it in its settings, extracts it, and writes a script that puts the extracted rows back.
/// </summary>
public abstract class HostileNameCastSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    // The database the cast reads, and a connection string to it.
    protected abstract string Database { get; }
    protected abstract string DatabaseConnectionString { get; }
    // The schema the table lives in; empty where the engine has none.
    protected abstract string Schema { get; }
    protected abstract string H { get; }
    protected abstract string Quote(string name);
    // How a user names the table in Tables:N:Name.
    protected virtual string SettingsTableName => string.IsNullOrEmpty(Schema) ? Quote(Table) : $"{Quote(Schema)}.{Quote(Table)}";
    // True where the source holds two tables whose names differ only in case.
    protected abstract bool KeepsTableNamesApart();
    protected virtual void CreateSchema(IDbCommand command) { }
    protected virtual void DropSchema(IDbCommand command) { }
    protected virtual IEnumerable<string> Batches(string script) => new[] { script };

    private string Table => "t" + H;
    private string Key => "k" + H;
    private string Value => "v" + H;
    private string Target => string.IsNullOrEmpty(Schema) ? Quote(Table) : $"{Quote(Schema)}.{Quote(Table)}";
    private IDbConnection _connection = null!;
    private string _outputDir = null!;

    [SetUp]
    public void CreateTheTable()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        _connection.Open();
        _outputDir = Path.Join(Path.GetTempPath(), $"DataTongsHostile_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);
        using var command = _connection.CreateCommand();
        CreateSchema(command);
        Exec($"CREATE TABLE {Target} ({Quote(Key)} INT NOT NULL PRIMARY KEY, {Quote(Value)} VARCHAR(40) NULL)");
        Exec($"INSERT INTO {Target} ({Quote(Key)}, {Quote(Value)}) VALUES (1, 'one'), (2, 'two'), (3, 'three')");
    }

    [TearDown]
    public void DropTheTable()
    {
        try
        {
            Exec($"DROP TABLE IF EXISTS {Target}");
            using var command = _connection.CreateCommand();
            DropSchema(command);
        }
        finally
        {
            _connection.Dispose();
            if (Directory.Exists(_outputDir)) Directory.Delete(_outputDir, true);
        }
    }

    [TestCase("Json")]
    [TestCase("Xml")]
    public void TheCastScript_PutsTheExtractedRowsBack(string encoding)
    {
        using (var probe = _connection.CreateCommand())
            if (Platform == Platform.MySQL && TargetVersionDetector.Detect(probe, Platform, Database).ServerComparable is > 0 and < 800)
                Assert.Ignore("DataTongs writes no merge script below MySQL 8.0, by design.");
        var (errors, progress) = Cast(encoding, SettingsTableName);

        var scripts = Directory.GetFiles(_outputDir, "*.sql");
        Assert.That(errors, Is.Empty, "the cast reported errors");
        Assert.That(scripts, Has.Length.EqualTo(1), "one script for the one table; the run wrote: "
            + string.Join(", ", Directory.GetFiles(_outputDir, "*", SearchOption.AllDirectories).Select(Path.GetFileName))
            + " / progress: " + string.Join(" / ", progress));

        Exec($"DELETE FROM {Target} WHERE {Quote(Key)} = 2");
        Exec($"UPDATE {Target} SET {Quote(Value)} = 'changed' WHERE {Quote(Key)} = 1");
        Exec($"INSERT INTO {Target} ({Quote(Key)}, {Quote(Value)}) VALUES (9, 'stray')");
        foreach (var batch in Batches(File.ReadAllText(scripts[0])))
            Exec(batch);

        Assert.That(Rows(), Is.EqualTo("1:one|2:two|3:three"), "the rows as they were extracted");
    }

    // On Windows and macOS two tables whose names differ only in case share one data file, and one table's rows were lost.
    [Test]
    public void TwoTablesWhoseNamesDifferOnlyInCase_AreRefusedWhereTheyWouldShareAFile()
    {
        string lower = Qualified("pair"), upper = Qualified("PAIR");
        var twoTables = KeepsTableNamesApart();
        var oneFile = Directory.Exists(_outputDir.ToUpperInvariant());
        try
        {
            Exec($"CREATE TABLE {lower} (id INT NOT NULL PRIMARY KEY, v VARCHAR(40))");
            Exec($"INSERT INTO {lower} (id, v) VALUES (1, 'lower')");
            if (twoTables)
            {
                Exec($"CREATE TABLE {upper} (id INT NOT NULL PRIMARY KEY, v VARCHAR(40))");
                Exec($"INSERT INTO {upper} (id, v) VALUES (1, 'upper')");
            }
            List<string> Written() => Directory.GetFiles(_outputDir, "*.tabledata").Select(File.ReadAllText).ToList();

            if (twoTables && oneFile)
            {
                var refusal = Assert.Throws<RunFailedException>(() => Cast("Json", lower, upper));
                Assert.That(refusal.Message, Does.Contain("pair").And.Contain("PAIR"));
                Assert.That(Written(), Is.Empty, "nothing was written");
            }
            else
            {
                Assert.That(Cast("Json", lower, upper).Errors, Is.Empty);
                Assert.That(Written(), Has.Some.Contains("lower"));
                if (twoTables) Assert.That(Written(), Has.Some.Contains("upper"));
            }
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS {lower}");
            Exec($"DROP TABLE IF EXISTS {upper}");
        }
    }

    // #968: the second table's rows replaced the first's, on every file system.
    [Test]
    public void TwoTablesADotGivesOneFileName_AreRefused()
    {
        if (string.IsNullOrEmpty(Schema)) Assert.Ignore("A table has no schema here, so no dot can move from one name to the other.");
        string one = $"{Quote("a")}.{Quote("b.c")}", two = $"{Quote("a.b")}.{Quote("c")}";
        string[] drops = [$"DROP TABLE IF EXISTS {one}", $"DROP TABLE IF EXISTS {two}", $"DROP SCHEMA IF EXISTS {Quote("a")}", $"DROP SCHEMA IF EXISTS {Quote("a.b")}"];
        try
        {
            foreach (var sql in new[] { $"CREATE SCHEMA {Quote("a")}", $"CREATE SCHEMA {Quote("a.b")}", $"CREATE TABLE {one} (id INT NOT NULL PRIMARY KEY)", $"CREATE TABLE {two} (id INT NOT NULL PRIMARY KEY)",
                         $"INSERT INTO {one} VALUES (1)", $"INSERT INTO {two} VALUES (2)" }) Exec(sql);

            var refusal = Assert.Throws<RunFailedException>(() => Cast("Json", one, two));
            Assert.That(refusal.Message, Does.Contain("come to one file name").And.Contain("b.c").And.Contain("a.b"));
            Assert.That(Directory.GetFiles(_outputDir), Is.Empty, "nothing was written");
        }
        finally
        {
            foreach (var sql in drops) Exec(sql);
        }
    }

    private string Qualified(string table) => string.IsNullOrEmpty(Schema) ? Quote(table) : $"{Quote(Schema)}.{Quote(table)}";

    protected (List<string> Errors, List<string> Progress) Cast(string encoding, params string[] tables)
    {
        var errors = new List<string>();
        var progress = new List<string>();
        var errorLog = Substitute.For<ILog>();
        errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        errorLog.When(l => l.Error(Arg.Any<object>(), Arg.Any<Exception>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)} {ci.ArgAt<Exception>(1)?.Message}"));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Unregister<IMergeScriptHelper>();
            LogFactory.Register("ErrorLog", errorLog);
            var progressLog = Substitute.For<ILog>();
            progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => progress.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
            LogFactory.Register("ProgressLog", progressLog);
            ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            using var scope = IsolatedConfigScope.Create();
            var config = scope.Config;
            config["Source:Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config[$"{ConfigPrefix}:Port"];
            config["Source:User"] = config[$"{ConfigPrefix}:User"];
            config["Source:Password"] = config[$"{ConfigPrefix}:Password"];
            config["Source:Database"] = Database;
            foreach (var prop in global::Schema.DataAccess.ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            for (var i = 0; i < tables.Length; i++) config[$"Tables:{i}:Name"] = tables[i];
            config["ShouldCast:OutputContentFiles"] = "true";
            config["ShouldCast:OutputScripts"] = "true";
            config["ShouldCast:TokenizeScripts"] = "false";
            config["ShouldCast:MergeUpdate"] = "true";
            config["ShouldCast:MergeDelete"] = "true";
            config["ShouldCast:DeliveryEncoding"] = encoding;
            config["ContentPath"] = _outputDir;
            config["ScriptPath"] = _outputDir;
            try
            {
                new global::DataTongs.DataTongs(Platform).CastData();
            }
            finally
            {
                LogFactory.Clear();
            }
        }
        return (errors, progress);
    }

    private string Rows()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT {Quote(Key)}, {Quote(Value)} FROM {Target} ORDER BY {Quote(Key)}";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add($"{reader.GetValue(0)}:{reader.GetValue(1)}");
        return string.Join("|", rows);
    }

    protected object Scalar(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    protected void Exec(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return;
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
