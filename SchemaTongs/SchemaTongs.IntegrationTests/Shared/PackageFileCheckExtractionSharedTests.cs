// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// An extraction writes Product.json, Template.json and the table files back after reading them, and a key the deploy
/// would refuse was dropped without a word. It now stops before writing anything, naming every such key.
/// </summary>
public abstract class PackageFileCheckExtractionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private string _db = "", _productPath = "";
    private IConfigurationRoot _config = null!;

    private string Connection(string database) =>
        ConnectionString.Build(Platform, _config[$"{ConfigPrefix}:Server"], database, _config[$"{ConfigPrefix}:User"],
            _config[$"{ConfigPrefix}:Password"], _config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"));

    private void Run(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection("mysql"));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string Table(string name) => $"CREATE TABLE `{_db}`.`{name}` (id INT NOT NULL, v VARCHAR(20) NULL, PRIMARY KEY (id))";

    [SetUp]
    public void ADatabaseWithATable()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_pkgcheck_{Guid.NewGuid():N}"[..28];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsPkgCheck_{Guid.NewGuid():N}");
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"CREATE DATABASE `{_db}`; {Table("p")}");
    }

    [TearDown]
    public void DropIt()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"DROP DATABASE IF EXISTS `{_db}`");
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void Extract(Action<Exception> stopped = null)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config[$"{ConfigPrefix}:Port"],
                ["Source:User"] = _config[$"{ConfigPrefix}:User"],
                ["Source:Password"] = _config[$"{ConfigPrefix}:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "PkgCheckProduct",
                ["Template:Name"] = "Main",
                [SettingsKeys.ShouldCast.Tables] = "true",
                [SettingsKeys.ShouldCast.Views] = "false",
                [SettingsKeys.ShouldCast.TableTriggers] = "false",
                [SettingsKeys.ShouldCast.Events] = "false",
                [SettingsKeys.ShouldCast.Functions] = "false",
                [SettingsKeys.ShouldCast.Procedures] = "false",
                [SettingsKeys.ShouldCast.Sequences] = "false",
                [SettingsKeys.ShouldCast.Packages] = "false",
                [SettingsKeys.ShouldCast.ValidateScripts] = "false",
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            try
            {
                new global::SchemaTongs.SchemaTongs(Platform).CastTemplate();
            }
            catch (RunFailedException e) when (stopped != null)
            {
                stopped(e);
            }
        }
    }

    private string TablesDir => Path.Join(_productPath, "Templates", "Main", "Tables");

    private Dictionary<string, string> Snapshot() => Directory.GetFiles(_productPath, "*", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Logs{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        .ToDictionary(f => f, f => File.ReadAllText(f) + "|" + File.GetLastWriteTimeUtc(f).Ticks);

    [Test]
    public void AnExtractionIntoAPackageHoldingKeysTheDeployRefuses_StopsBeforeWritingAnything_NamingEachKey()
    {
        Extract();
        var template = Path.Join(_productPath, "Templates", "Main", "Template.json");
        var table = Path.Join(TablesDir, "p.json");
        File.WriteAllText(template, File.ReadAllText(template).TrimEnd().TrimEnd('}') + ", \"ScriptTokns\": { \"x\": \"y\" } }");
        File.WriteAllText(table, File.ReadAllText(table).TrimEnd().TrimEnd('}') + ", \"Owner\": \"team-a\" }");
        Run($"CREATE VIEW `{_db}`.`v1` AS SELECT id FROM `{_db}`.`p`");
        var before = Snapshot();
        Exception stop = null;

        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop?.Message, Does.StartWith("Stopped before writing anything: 2 entries in the package files hold")
                .And.Contain("Template.json: unexpected property 'ScriptTokns'. Path 'ScriptTokns'")
                .And.Contain("p.json: unexpected property 'Owner'. Path 'Owner'"));
            Assert.That(Snapshot(), Is.EqualTo(before), "a file was written");
        });
    }

    [Test]
    public void AnExtractionIntoAPackageWithNoSuchKey_RunsAsBefore()
    {
        Extract();
        Run($"ALTER TABLE `{_db}`.`p` ADD COLUMN w INT NULL");

        Exception stop = null;
        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop, Is.Null);
            Assert.That(File.ReadAllText(Path.Join(TablesDir, "p.json")), Does.Contain("`w`"), "the table was extracted again");
        });
    }

    // The deploy reads table files from every folder under Tables, and an extraction writes a table back to the file it
    // came from, wherever that is.
    private string TableFilesSeen() => string.Join(", ", Directory.GetFiles(TablesDir, "*.json", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(TablesDir, f) + (File.ReadAllText(f).Contains("\"Owner\"", StringComparison.Ordinal) ? " (Owner kept)" : "")).Order(StringComparer.Ordinal));

    private void MoveTableIntoAFolder()
    {
        Directory.CreateDirectory(Path.Join(TablesDir, "billing"));
        File.Move(Path.Join(TablesDir, "p.json"), Path.Join(TablesDir, "billing", "p.json"));
    }

    [Test]
    public void ATableFileInAFolderUnderTables_HoldingAKeyTheDeployRefuses_StopsTheExtractionToo()
    {
        Extract();
        MoveTableIntoAFolder();
        var table = Path.Join(TablesDir, "billing", "p.json");
        File.WriteAllText(table, File.ReadAllText(table).TrimEnd().TrimEnd('}') + ", \"Owner\": \"team-a\" }");
        Run($"ALTER TABLE `{_db}`.`p` ADD COLUMN w INT NULL");
        var before = Snapshot();
        Exception stop = null;

        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop?.Message ?? "(the run did not stop)", Does.Contain(Path.Join("billing", "p.json") + ": unexpected property 'Owner'. Path 'Owner'"),
                "table files after the run: " + TableFilesSeen());
            Assert.That(Snapshot(), Is.EqualTo(before), "a file was written; table files after the run: " + TableFilesSeen());
        });
    }

    [Test]
    public void ATableFileInAFolderUnderTables_IsExtractedAgainWhereItIs()
    {
        Extract();
        MoveTableIntoAFolder();
        Run($"ALTER TABLE `{_db}`.`p` ADD COLUMN w INT NULL");

        Exception stop = null;
        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop, Is.Null);
            Assert.That(TableFilesSeen(), Is.EqualTo(Path.Join("billing", "p.json")));
            Assert.That(File.ReadAllText(Path.Join(TablesDir, "billing", "p.json")), Does.Contain("`w`"), "the table was extracted again");
        });
    }

    // SchemaTongs for one platform pointed at another platform's package: what is wrong is the platform, and that is said
    // first, as it was before the package files were checked, not a list of the other platform's keys to remove.
    [Test]
    public void AnExtractionIntoAnotherPlatformsPackage_IsRefusedForThePlatform_BeforeAnyKeyIsNamed()
    {
        Extract();
        var product = Path.Join(_productPath, "Product.json");
        var template = Path.Join(_productPath, "Templates", "Main", "Template.json");
        var json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(product));
        json["Platform"] = "SqlServer";
        File.WriteAllText(product, json.ToString());
        File.WriteAllText(template, File.ReadAllText(template).TrimEnd().TrimEnd('}') + ", \"ServerToQuench\": \"Secondary\" }");
        var before = Snapshot();

        var stop = Assert.Throws<Exception>(() => Extract());

        Assert.Multiple(() =>
        {
            Assert.That(stop?.Message, Does.StartWith("Platform mismatch: Product 'PkgCheckProduct' is configured for SQL Server but config specifies"));
            Assert.That(stop?.Message, Does.Not.Contain("ServerToQuench"));
            Assert.That(Snapshot(), Is.EqualTo(before), "a file was written");
        });
    }

    [Test]
    public void AnUnknownKeyInProductJson_StopsTheExtraction_NamingIt()
    {
        Extract();
        var product = Path.Join(_productPath, "Product.json");
        File.WriteAllText(product, File.ReadAllText(product).TrimEnd().TrimEnd('}') + ", \"Owner\": \"team-a\" }");
        var before = Snapshot();
        Exception stop = null;

        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop?.Message, Does.StartWith("Stopped before writing anything: a package file holds")
                .And.Contain("Product.json: unexpected property 'Owner'. Path 'Owner'"));
            Assert.That(Snapshot(), Is.EqualTo(before), "a file was written");
        });
    }

    [Test]
    public void ATableFileThatCannotBeRead_StopsTheExtraction_SayingHowToGoOn()
    {
        Extract();
        File.WriteAllText(Path.Join(TablesDir, "p.json"), "{ \"Name\": \"p\", \"Columns\": [ ");
        var before = Snapshot();
        Exception stop = null;

        Extract(e => stop = e);

        Assert.Multiple(() =>
        {
            Assert.That(stop?.Message, Does.Contain(Path.Join(TablesDir, "p.json") + " cannot be read: ")
                .And.Contain("Correct it, or delete it to have the table extracted fresh."));
            Assert.That(Snapshot(), Is.EqualTo(before), "a file was written");
        });
    }

    [Test]
    public void AValueOfTheWrongType_IsPlacedAtItsLineInTheFile()
    {
        Extract();
        var file = Path.Join(TablesDir, "p.json");
        var lines = File.ReadAllLines(file);
        var at = Array.FindIndex(lines, l => l.Contains("\"Nullable\": ", StringComparison.Ordinal));
        Assert.That(at, Is.GreaterThan(0), "the extracted file has no Nullable key on a line of its own");
        lines[at] = System.Text.RegularExpressions.Regex.Replace(lines[at], "\"Nullable\": (true|false)", "\"Nullable\": \"maybe\"");
        File.WriteAllLines(file, lines);
        var position = lines[at].IndexOf("\"maybe\"", StringComparison.Ordinal) + "\"maybe\"".Length;
        Exception stop = null;

        Extract(e => stop = e);

        Assert.That(stop?.Message, Does.Contain(file + " cannot be read: ").And.Contain($", line {at + 1}, position {position}."));
    }
}
