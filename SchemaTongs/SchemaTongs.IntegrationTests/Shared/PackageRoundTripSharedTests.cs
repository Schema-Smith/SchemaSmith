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

    // MySQL's catalog shows a generated column's string literals with the introducer of the client character set that
    // created it and every quote escaped (_utf8mb4\'-\'), which is not SQL: the package extracted from it did not deploy.
    [TestCase("utf8mb4")]
    [TestCase("latin1")]
    public void AGeneratedColumnHoldingStringLiterals_DeploysAsItWasExtracted(string clientCharacterSet)
    {
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            Run(cmd, $"SET NAMES {clientCharacterSet}");
            var create = """
                CREATE TABLE t (id INT NOT NULL PRIMARY KEY, c VARCHAR(20) NOT NULL,
                  plain VARCHAR(60) AS (CONCAT(c, '-', 'x')) STORED, quoted VARCHAR(60) AS (CONCAT(c, 'it''s "q"')) STORED,
                  slashed VARCHAR(60) AS (CONCAT('C:\\new\\', c, '\\')) VIRTUAL, marked VARCHAR(60) AS (CONCAT(c, '_utf8mb4', ' raw_binary')) VIRTUAL,
                  exact INT AS (CONCAT(id, 'a') = _binary'1A') VIRTUAL,
                  `it's` VARCHAR(20) NOT NULL DEFAULT 'n', named VARCHAR(60) AS (CONCAT(`it's`, '_latin1', 'z')) VIRTUAL)
                """;
            // MySQL 5.7 shows a quote inside a literal unescaped, which cannot be read back: a documented limit.
            if (VersionOf(cmd).StartsWith("5.")) create = create.Replace("'it''s \"q\"'", "'q'");
            Run(cmd, create);
            Run(cmd, "INSERT INTO t (id, c) VALUES (1, 'a')");
        }
        var source = GeneratedValues(_sourceDb);
        Assert.That(source, Is.EqualTo("a-x | ait's \"q\" | C:\\new\\a\\ | a_utf8mb4 raw_binary | 0 | n_latin1z")
            .Or.EqualTo("a-x | aq | C:\\new\\a\\ | a_utf8mb4 raw_binary | 0 | n_latin1z"), "the source holds what the test is about");

        Extract("Tables");
        Quench();
        using (var conn = Open(_targetDb))
        using (var cmd = conn.CreateCommand()) Run(cmd, "INSERT INTO t (id, c) VALUES (1, 'a')");
        Assert.That(GeneratedValues(_targetDb), Is.EqualTo(source), "deployed to an empty database");

        Quench();
        Assert.That(ChangesApplied(_targetDb), Is.Zero, "a redeploy finds nothing to change");

        // Back to the database it came from, where SchemaSmith has no record of the column yet.
        Quench(_sourceDb);
        Assert.Multiple(() =>
        {
            // A literal a latin1 client wrote is latin1 text, and the deploy declares utf8mb4 text: MySQL 8.0 and later
            // keep the difference, so those columns are applied once. Every other column is already the declared one.
            if (clientCharacterSet == "utf8mb4" || Platform == Platform.MariaDb)
                Assert.That(ChangesApplied(_sourceDb), Is.Zero, "the columns are the ones the package was written from");
            Assert.That(GeneratedValues(_sourceDb), Is.EqualTo(source));
        });
        Quench(_sourceDb);
        Assert.That(ChangesApplied(_sourceDb), Is.Zero, "and nothing is left to change");
    }

    // MySQL 8.0 and later show an expression's bytes one character each, so 'é' reads as two characters, in names too.
    [Test]
    public void AGeneratedColumnHoldingNonAsciiText_DeploysAsItWasExtracted()
    {
        string Values(string db)
        {
            using var conn = Open(db);
            using var cmd = conn.CreateCommand();
            Run(cmd, "INSERT INTO t (id, `né`) VALUES (1, 'a')");
            cmd.CommandText = "SELECT CONCAT_WS(' | ', accented, marked) FROM t";
            return cmd.ExecuteScalar()?.ToString();
        }

        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            if (VersionOf(cmd).StartsWith("5.")) Assert.Ignore("MySQL 5.7 cuts the expression short.");
            Run(cmd, """
                CREATE TABLE t (id INT NOT NULL PRIMARY KEY, `né` VARCHAR(20) NOT NULL,
                  accented VARCHAR(60) AS (CONCAT(`né`, 'é€', 'ÿÃ©')) STORED, marked VARCHAR(60) AS (CONCAT(`né`, '_utf8mb4é', 'x')) VIRTUAL)
                """);
        }
        var source = Values(_sourceDb);
        Assert.That(source, Is.EqualTo("aé€ÿÃ© | a_utf8mb4éx"), "the source holds what the test is about");

        Extract("Tables");
        Quench();
        Assert.That(Values(_targetDb), Is.EqualTo(source), "deployed to an empty database");
        Quench(_sourceDb);
        Assert.That(ChangesApplied(_sourceDb), Is.Zero, "the columns are the ones the package was written from");
    }

    // The same catalog text, for an expression default: 'é' arrived as two characters, with success reported.
    [Test]
    public void AnExpressionDefaultHoldingStringLiterals_DeploysAsItWasExtracted()
    {
        string Values(string db)
        {
            using var conn = Open(db);
            using var cmd = conn.CreateCommand();
            Run(cmd, "INSERT INTO t (id) VALUES (1)");
            cmd.CommandText = "SELECT CONCAT_WS(' | ', accented, marked) FROM t";
            return cmd.ExecuteScalar()?.ToString();
        }

        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            var version = VersionOf(cmd);
            if (Platform == Platform.MySQL && Version.Parse(version.Split('-')[0]) < new Version(8, 0, 13))
                Assert.Ignore("MySQL takes an expression default from 8.0.13.");
            Run(cmd, """
                CREATE TABLE t (id INT NOT NULL PRIMARY KEY, accented VARCHAR(60) DEFAULT (CONCAT('é€', 'x')),
                  marked VARCHAR(60) DEFAULT (CONCAT('a_utf8mb4', '_utf8mb4', 'it''s')))
                """);
        }
        var source = Values(_sourceDb);
        Assert.That(source, Is.EqualTo("é€x | a_utf8mb4_utf8mb4it's"), "the source holds what the test is about");

        Extract("Tables");
        Quench();
        Assert.That(Values(_targetDb), Is.EqualTo(source), "deployed to an empty database");
    }

    // Bytes of another character set cannot be read back, so the text stays as the server shows it: that fails a
    // deploy, where a guess would store another value and report success.
    [Test]
    public void AGeneratedColumnHoldingNonAsciiTextOfAnotherCharacterSet_IsNotGuessed()
    {
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB shows the expression as SQL.");
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            if (VersionOf(cmd).StartsWith("5.")) Assert.Ignore("MySQL 5.7 shows no character set.");
            Run(cmd, "CREATE TABLE t (id INT NOT NULL PRIMARY KEY, g VARCHAR(60) CHARACTER SET utf8mb4 AS (CONCAT(id, _latin1'é')) STORED)");
        }
        Extract("Tables");
        Assert.That(string.Concat(Directory.GetFiles(_productPath, "*t.json", SearchOption.AllDirectories).Select(File.ReadAllText)), Does.Contain(@"_latin1\\'"));
    }

    private static string VersionOf(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT VERSION()";
        return cmd.ExecuteScalar()!.ToString()!;
    }

    // What the last deploy to the database recorded about itself.
    private int ChangesApplied(string db)
    {
        using var conn = Open(db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ChangesApplied FROM SchemaSmith_DeploymentHistory ORDER BY StartedUtc DESC LIMIT 1";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private string GeneratedValues(string db)
    {
        using var conn = Open(db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CONCAT_WS(' | ', plain, quoted, slashed, marked, exact, named) FROM t";
        return cmd.ExecuteScalar()?.ToString();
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

    private void Quench(string database = null)
    {
        var errors = new List<string>();
        var exitCode = RunTool(database ?? _targetDb, errors, [], () =>
        {
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
            SchemaQuench.Program.Main([]);
            return 0;
        });
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            // 1 is a deploy that left something out and said so: MariaDB before 10.2.37 takes no COLLATE on a generated column.
            Assert.That(exitCode, Is.EqualTo(_log.Any(l => l.Contains("downgraded")) ? 1 : 0), "SchemaQuench");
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
