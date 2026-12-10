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
}
