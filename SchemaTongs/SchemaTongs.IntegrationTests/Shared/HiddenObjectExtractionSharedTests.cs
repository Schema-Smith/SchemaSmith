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
/// MySQL and MariaDB list an account only the tables, views, triggers and events it holds a privilege on, so an extraction
/// by an account that could not see one left it out of the package without a word, with exit 0. Each is now named with
/// the grant it needs, any file it has is kept as it was, and the run exits 1. Every case hides objects of one kind only,
/// so the exit code is that kind's and no other object's.
/// </summary>
public abstract class HiddenObjectExtractionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private const string Account = "ss_hidden_reader";
    private readonly string _password = "Ho" + Guid.NewGuid().ToString("N")[..20];
    private string _db = "", _productPath = "";
    private IConfigurationRoot _config = null!;

    private string Connection(string database, string user = null, string password = null) =>
        ConnectionString.Build(Platform, _config[$"{ConfigPrefix}:Server"], database, user ?? _config[$"{ConfigPrefix}:User"],
            password ?? _config[$"{ConfigPrefix}:Password"], _config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"));

    private void Run(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection("mysql"));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [SetUp]
    public void ADatabase()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_hidden_{Guid.NewGuid():N}"[..26];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsHidden_{Guid.NewGuid():N}");
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"DROP USER IF EXISTS '{Account}'@'%'");
        Run($"CREATE DATABASE `{_db}`; CREATE TABLE `{_db}`.`seen` (id INT PRIMARY KEY)");
    }

    [TearDown]
    public void DropIt()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"DROP DATABASE IF EXISTS `{_db}`");
        Run($"DROP USER IF EXISTS '{Account}'@'%'");
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void Create(string kind) => Run(kind switch
    {
        "TABLE" => $"CREATE TABLE `{_db}`.`hidden_t` (id INT PRIMARY KEY)",
        "VIEW" => $"CREATE VIEW `{_db}`.`hidden_v` AS SELECT id FROM `{_db}`.`seen`",
        "TRIGGER" => $"CREATE TRIGGER `{_db}`.`hidden_tr` BEFORE INSERT ON `{_db}`.`seen` FOR EACH ROW SET NEW.id = NEW.id",
        _ => $"CREATE EVENT `{_db}`.`hidden_e` ON SCHEDULE EVERY 1 DAY DISABLE DO SELECT 1",
    });

    // Reads the seen table and runs the helpers; nothing else in the database is visible to it.
    private void TheAccount(string extraGrants = "")
    {
        Run($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{_password}'");
        Run($"GRANT SELECT ON `{_db}`.`seen` TO '{Account}'@'%'; GRANT EXECUTE ON `{_db}`.* TO '{Account}'@'%'; "
            + $"GRANT SELECT ON `{_db}`.`SchemaSmith_KindleStamp` TO '{Account}'@'%'{extraGrants}");
    }

    private (List<string> Warnings, int ExitCode) Extract(string user = null, string password = null, bool castRoutines = false)
    {
        var warnings = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config[$"{ConfigPrefix}:Port"],
                ["Source:User"] = user ?? _config[$"{ConfigPrefix}:User"],
                ["Source:Password"] = password ?? _config[$"{ConfigPrefix}:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "HiddenProduct",
                ["Template:Name"] = "Main",
                [SettingsKeys.ShouldCast.Tables] = "true",
                [SettingsKeys.ShouldCast.Views] = "true",
                [SettingsKeys.ShouldCast.TableTriggers] = "true",
                [SettingsKeys.ShouldCast.Events] = "true",
                [SettingsKeys.ShouldCast.Functions] = castRoutines ? "true" : "false",
                [SettingsKeys.ShouldCast.Procedures] = castRoutines ? "true" : "false",
                [SettingsKeys.ShouldCast.Sequences] = "false",
                [SettingsKeys.ShouldCast.Packages] = "false",
                [SettingsKeys.ShouldCast.ValidateScripts] = "false",
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            var tongs = new global::SchemaTongs.SchemaTongs(Platform);
            tongs.CastTemplate();
            return (warnings, tongs.ExitCode);
        }
    }

    private Dictionary<string, string> PackageFiles() => Directory.GetFiles(Path.Join(_productPath, "Templates"), "*", SearchOption.AllDirectories)
        .Where(f => f.Contains("hidden", StringComparison.Ordinal)).ToDictionary(f => f, File.ReadAllText);

    [TestCase("TABLE", "Table hidden_t was not extracted", "Grant this account SELECT on the table")]
    [TestCase("VIEW", "View hidden_v was not extracted", "Grant this account SELECT and SHOW VIEW on the view")]
    [TestCase("TRIGGER", "Trigger hidden_tr on table seen was not extracted", "Grant this account TRIGGER on its table")]
    [TestCase("EVENT", "Event hidden_e was not extracted", "Grant this account EVENT on the database")]
    public void AnObjectTheAccountCannotSee_IsNamed_ItsFileKept_AndTheRunExitsOne(string kind, string named, string grant)
    {
        Create(kind);
        var (_, setupExit) = Extract();
        var filesBefore = PackageFiles();
        Assert.That(setupExit, Is.Zero, "setup: a privileged extraction writes everything");
        Assert.That(filesBefore, Has.Count.EqualTo(1), $"setup: the {kind} has a file in the package");
        TheAccount();

        var (warnings, exitCode) = Extract(Account, _password);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains(named).And.Contain("Any file it has in the package is kept as it was").And.Contain(grant),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(exitCode, Is.EqualTo(1), "an object left out is a skip: the run exits 1");
            Assert.That(PackageFiles(), Is.EqualTo(filesBefore), "the object's file is kept as it was");
        });
    }

    // A routine is listed to an account with a privilege on it or on its database; one granted EXECUTE on SchemaSmith's
    // routines by name sees no other, and every routine it was not shown was left out without a word, exit 0.
    [TestCase("PROCEDURE", "Procedure hidden_p was not extracted", "Grant this account EXECUTE on the procedure")]
    [TestCase("FUNCTION", "Function hidden_f was not extracted", "Grant this account EXECUTE on the function")]
    public void ARoutineTheAccountCannotSee_IsNamed_ItsFileKept_AndTheRunExitsOne(string kind, string named, string grant)
    {
        Run(kind == "PROCEDURE"
            ? $"CREATE PROCEDURE `{_db}`.`hidden_p`() SELECT 1"
            : $"CREATE FUNCTION `{_db}`.`hidden_f`() RETURNS INT DETERMINISTIC RETURN 1");
        var (_, setupExit) = Extract(castRoutines: true);
        var filesBefore = PackageFiles();
        Assert.That(setupExit, Is.Zero, "setup: a privileged extraction writes everything");
        Assert.That(filesBefore, Has.Count.EqualTo(1), $"setup: the {kind} has a file in the package");
        Run($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{_password}'");
        Run($"GRANT SELECT ON `{_db}`.`seen` TO '{Account}'@'%'; GRANT SELECT ON `{_db}`.`SchemaSmith_KindleStamp` TO '{Account}'@'%'");
        foreach (var (type, name) in SchemaSmithRoutines())
            Run($"GRANT EXECUTE ON {type} `{_db}`.`{name}` TO '{Account}'@'%'");

        var (warnings, exitCode) = Extract(Account, _password, castRoutines: true);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains(named).And.Contain("Any file it has in the package is kept as it was").And.Contain(grant),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(exitCode, Is.EqualTo(1), "a routine left out is a skip: the run exits 1");
            Assert.That(PackageFiles(), Is.EqualTo(filesBefore), "the routine's file is kept as it was");
        });
    }

    private List<(string Type, string Name)> SchemaSmithRoutines()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection("mysql"));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT ROUTINE_TYPE, ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{_db}' AND ROUTINE_NAME LIKE 'SchemaSmith\\_%'";
        var routines = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) routines.Add((reader.GetString(0), reader.GetString(1)));
        return routines;
    }

    [Test]
    public void AnAccountThatSeesEverything_IsToldNothing()
    {
        foreach (var kind in new[] { "TABLE", "VIEW", "TRIGGER", "EVENT" }) Create(kind);
        Extract();
        TheAccount($"; GRANT SELECT, SHOW VIEW, TRIGGER, EVENT ON `{_db}`.* TO '{Account}'@'%'");

        var (warnings, exitCode) = Extract(Account, _password);

        Assert.Multiple(() =>
        {
            Assert.That(warnings.Where(w => w.Contains("was not extracted", StringComparison.Ordinal)), Is.Empty);
            Assert.That(exitCode, Is.Zero);
        });
    }
}
