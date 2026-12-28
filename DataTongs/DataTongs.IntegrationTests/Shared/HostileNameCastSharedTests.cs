// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using DataTongs.IntegrationTests.Support;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Newtonsoft.Json.Linq;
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

    // The tokenized script wrote every column of the table, so a deploy set those the data never held to NULL.
    [Test]
    public void AScriptMadeWithSelectColumns_WritesThoseColumnsAlone([Values("Json", "Xml")] string encoding, [Values] bool tokenized)
    {
        using (var probe = _connection.CreateCommand())
            if (Platform == Platform.MySQL && TargetVersionDetector.Detect(probe, Platform, Database).ServerComparable is > 0 and < 800)
                Assert.Ignore("DataTongs writes no merge script below MySQL 8.0, by design.");
        if (encoding == "Xml" && Platform == Platform.SqlServer) Assert.Ignore("SQL Server's Xml extraction does not use SelectColumns.");
        if (encoding == "Xml" && tokenized && Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("DataTongs refuses a tokenized Xml script here.");
        var table = Qualified("narrow");
        File.WriteAllText(Path.Join(_outputDir, "Template.json"), "{ \"Name\": \"Main\" }");
        try
        {
            Exec($"CREATE TABLE {table} (id INT NOT NULL PRIMARY KEY, n INT NULL, blank INT NULL, kept INT NULL DEFAULT 7)");
            Exec($"INSERT INTO {table} (id, n, blank, kept) VALUES (1, 5, NULL, 100), (2, 6, NULL, 200)");
            var (errors, _) = Cast(encoding, config =>
            {
                config["Tables:0:SelectColumns"] = "id, n, blank";
                config["ShouldCast:TokenizeScripts"] = tokenized ? "true" : "false";
                config["TemplatePath"] = _outputDir;
            }, table);
            Assert.That(errors, Is.Empty);
            var data = Directory.GetFiles(_outputDir, "*.tabledata").Single();
            var script = File.ReadAllText(Directory.GetFiles(_outputDir, "*.sql").Single());
            var token = "{{" + Path.GetFileName(data) + "}}";
            Assert.That(script.Contains(token), Is.EqualTo(tokenized));

            Exec($"DELETE FROM {table} WHERE id = 2");
            Exec($"UPDATE {table} SET n = 0, blank = 3 WHERE id = 1");
            foreach (var batch in Batches(script.Replace(token, File.ReadAllText(data)))) Exec(batch);

            Assert.That(Rows($"SELECT id, n, blank, kept FROM {table} ORDER BY id"), Is.EqualTo("1:5::100|2:6::7"));
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS {table}");
        }
    }

    // FOR JSON and every Xml form leave out a column that is NULL in every row, so a delivery kept the target's old values in it.
    [TestCase("Json", false)]
    [TestCase("Json", true)]
    [TestCase("Xml", false)]
    [TestCase("Xml", true)]
    public void ADeliveryEntry_NamesTheColumnsTheContentFileLeavesOut(string encoding, bool selectColumns)
    {
        var table = Qualified("narrow");
        var tables = Path.Join(_outputDir, "Tables");
        Directory.CreateDirectory(tables);
        File.WriteAllText(Path.Join(_outputDir, "Template.json"), "{ \"Name\": \"Main\" }");
        File.WriteAllText(Path.Join(tables, "narrow.json"), new JObject { ["Schema"] = string.IsNullOrEmpty(Schema) ? null : Quote(Schema), ["Name"] = Quote("narrow") }.ToString());
        try
        {
            Exec($"CREATE TABLE {table} (id INT NOT NULL PRIMARY KEY, n INT NULL, blank INT NULL)");
            Exec($"INSERT INTO {table} (id, n) VALUES (1, 5)");
            var (errors, progress) = Cast(encoding, config =>
            {
                if (selectColumns) config["Tables:0:SelectColumns"] = Platform == Platform.SqlServer ? "DISTINCT id, n, blank" : "id, n, blank";
                config["ShouldCast:OutputScripts"] = "false";
                config["ShouldCast:ConfigureDataDelivery"] = "true";
                config["TemplatePath"] = _outputDir;
            }, table);
            Assert.That(errors, Is.Empty);

            var delivery = JObject.Parse(File.ReadAllText(Path.Join(tables, "narrow.json")))["DataDelivery"];
            Assert.That(delivery, Is.Not.Null, string.Join("\n", progress));
            var columns = ((string)delivery["Columns"])?.Split(',').Order().ToArray();
            // Json holds every key on the other engines, so there the data says it all.
            Assert.That(columns, encoding == "Json" && Platform != Platform.SqlServer ? Is.Null : Is.EqualTo(new[] { "blank", "id", "n" }));
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS {table}");
        }
    }

    private string Qualified(string table) => string.IsNullOrEmpty(Schema) ? Quote(table) : $"{Quote(Schema)}.{Quote(table)}";

    protected (List<string> Errors, List<string> Progress) Cast(string encoding, params string[] tables) => Cast(encoding, _ => { }, tables);

    private (List<string> Errors, List<string> Progress) Cast(string encoding, Action<IConfiguration> configure, params string[] tables)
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
            configure(config);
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

    private string Rows() => Rows($"SELECT {Quote(Key)}, {Quote(Value)} FROM {Target} ORDER BY {Quote(Key)}");

    private string Rows(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(string.Join(":", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))));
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
