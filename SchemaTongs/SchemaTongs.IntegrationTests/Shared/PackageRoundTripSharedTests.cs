// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// The round trip a user makes: SchemaTongs writes a database to a package on disk, and SchemaQuench deploys that
/// package. Both tools run as they are run from the command line, so what either writes into a statement is covered.
/// </summary>
public abstract class PackageRoundTripSharedTests
{
    private const string TemplateName = "Main";
    private const string ProductName = "RoundTrip";

    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string FixtureConnectionString { get; }

    private string _sourceDb = "";
    private string _targetDb = "";
    private string _productPath = "";
    private readonly List<string> _log = [];

    [SetUp]
    public void SetUp()
    {
        var unique = Guid.NewGuid().ToString("N")[..12];
        _sourceDb = $"RoundTripSrc_{unique}";
        _targetDb = $"RoundTripDst_{unique}";
        _productPath = Path.Join(Path.GetTempPath(), $"RoundTrip_{unique}");
        using var conn = Open("information_schema");
        using var cmd = conn.CreateCommand();
        foreach (var db in new[] { _sourceDb, _targetDb }) Run(cmd, $"CREATE DATABASE `{db}`");
    }

    [TearDown]
    public void TearDown()
    {
        using var conn = Open("information_schema");
        using var cmd = conn.CreateCommand();
        foreach (var db in new[] { _sourceDb, _targetDb }) Run(cmd, $"DROP DATABASE IF EXISTS `{db}`");
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
    }

    // The events go to the server as one JSON text. Its backslashes were read as the statement's own, so a line break or a
    // double quote in any body failed every event in the package, and a backslash was lost without an error.
    [Test]
    public void AnEventWithAMultiLineBodyQuotesAndBackslashes_DeploysAsItWasExtracted()
    {
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            Run(cmd, """CREATE EVENT ev_multi ON SCHEDULE EVERY 1 DAY STARTS '2030-01-01 00:00:00' ON COMPLETION PRESERVE DISABLE COMMENT 'C:\\new "q" it''s' DO """
                     + "BEGIN\n  -- first line\n  SELECT 1;\n\tSELECT \"dq\" AS a;\nEND");
            Run(cmd, "CREATE EVENT ev_plain ON SCHEDULE EVERY 2 DAY STARTS '2030-01-01 00:00:00' DISABLE DO SELECT 0");
        }
        var source = Events(_sourceDb);
        Assert.That(source, Has.Count.EqualTo(2).And.Some.Contains("[C:\\new \"q\" it's]").And.Some.Contains("first line\n  SELECT 1;\n\t"), "the source holds what the test is about");

        Extract("Events");
        Quench();
        Assert.That(Events(_targetDb), Is.EqualTo(source), "deployed to an empty database");

        Quench();
        Assert.Multiple(() =>
        {
            Assert.That(Events(_targetDb), Is.EqualTo(source));
            Assert.That(_log.Where(l => l.Contains(" event `")), Is.Empty, "a redeploy finds nothing to change");
        });
    }

    // What 2.8.0 left behind: the comment C:\new stored with a line feed, reported as deployed.
    [Test]
    public void AnEventCreatedWithItsBackslashesLost_IsPutRightByTheNextDeploy()
    {
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
            Run(cmd, """CREATE EVENT ev_path ON SCHEDULE EVERY 1 DAY STARTS '2030-01-01 00:00:00' DISABLE COMMENT 'C:\\new' DO SELECT 0""");
        Extract("Events");
        using (var conn = Open(_targetDb))
        using (var cmd = conn.CreateCommand())
            Run(cmd, """CREATE EVENT ev_path ON SCHEDULE EVERY 1 DAY STARTS '2030-01-01 00:00:00' DISABLE COMMENT 'C:\new' DO SELECT 0""");
        Assert.That(Events(_targetDb), Is.Not.EqualTo(Events(_sourceDb)));

        Quench();

        Assert.Multiple(() =>
        {
            Assert.That(Events(_targetDb), Is.EqualTo(Events(_sourceDb)));
            Assert.That(_log, Has.Some.Contains("Replace changed event `ev_path`"));
        });
    }

    // SHOW CREATE EVENT, with the comment beside it: INFORMATION_SCHEMA shows a body's string literals already unescaped.
    private List<string> Events(string db)
    {
        using var conn = Open(db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT EVENT_NAME, EVENT_COMMENT FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{db}' ORDER BY EVENT_NAME";
        var events = new List<(string Name, string Comment)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) events.Add((reader.GetString(0), reader.GetString(1)));
        return events.Select(e =>
        {
            cmd.CommandText = $"SHOW CREATE EVENT `{e.Name}`";
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return $"[{e.Comment}] {reader["sql_mode"]} {reader["time_zone"]} {reader["Create Event"]}";
        }).ToList();
    }

    private void Extract(params string[] kinds)
    {
        var errors = new List<string>();
        var exitCode = RunTool(_sourceDb, errors, kinds, () =>
        {
            var tongs = new SchemaTongs(Platform);
            tongs.CastTemplate();
            return tongs.ExitCode;
        });
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            Assert.That(exitCode, Is.Zero, "SchemaTongs");
        });
    }

    private void Quench()
    {
        var errors = new List<string>();
        var exitCode = RunTool(_targetDb, errors, [], () =>
        {
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
            SchemaQuench.Program.Main([]);
            return 0;
        });
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            Assert.That(exitCode, Is.Zero, "SchemaQuench");
        });
    }

    private int RunTool(string mainDb, List<string> errors, string[] kinds, Func<int> run)
    {
        _log.Clear();
        var errorLog = Substitute.For<ILog>();
        errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var progressLog = Substitute.For<ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => { lock (_log) _log.Add(ci.ArgAt<object>(0)?.ToString() ?? ""); });
        var environment = Substitute.For<IEnvironment>();
        var exitCode = 0;
        environment.When(e => e.Exit(Arg.Any<int>())).Do(ci => exitCode = ci.ArgAt<int>(0));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(BuildConfig(mainDb, kinds));
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);
            try
            {
                var returned = run();
                return exitCode != 0 ? exitCode : returned;
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    private IConfigurationRoot BuildConfig(string mainDb, string[] kinds)
    {
        var root = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var values = new Dictionary<string, string>
        {
            ["Source:Platform"] = Platform.ToString(),
            ["Source:Database"] = _sourceDb,
            [$"ScriptTokens:{TemplateName}Db"] = mainDb,
            ["SchemaPackagePath"] = _productPath,
            ["Product:Path"] = _productPath,
            ["Product:Name"] = ProductName,
            ["Template:Name"] = TemplateName,
        };
        foreach (var side in new[] { "Source", "Target" })
        {
            foreach (var key in new[] { "Server", "Port", "User", "Password" }) values[$"{side}:{key}"] = root[$"{ConfigPrefix}:{key}"];
            foreach (var prop in ConnectionString.ReadProperties(root, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"{side}:ConnectionProperties:{prop.Key}"] = prop.Value;
        }
        foreach (var kind in new[] { "Tables", "Functions", "Views", "Procedures", "TableTriggers", "Events", "Sequences", "Packages" })
            values[$"ShouldCast:{kind}"] = kinds.Contains(kind) ? "true" : "false";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private IDbConnection Open(string db)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(FixtureConnectionString);
        conn.Open();
        conn.ChangeDatabase(db);
        return conn;
    }

    private static void Run(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
