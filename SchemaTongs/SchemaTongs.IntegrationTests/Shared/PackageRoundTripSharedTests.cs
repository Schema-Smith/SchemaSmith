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

    // The body was read from INFORMATION_SCHEMA, which shows a literal's escapes already applied: C:\\new was extracted as
    // C:\new and deployed with a line feed, and on MySQL it''s was extracted as it's, which does not deploy.
    [Test]
    public void AnEventWithEscapesInItsLiterals_DeploysAsItWasWritten_AndThenHasNothingToChange()
    {
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            Run(cmd, "CREATE EVENT ev_escapes ON SCHEDULE EVERY 1 DAY STARTS '2030-01-01 00:00:00' DISABLE COMMENT 'é it''s DO \\\\' DO "
                     + "BEGIN\n  -- it's a \"note\" \\ DO\n  SELECT 'C:\\\\new', 'it''s', 'q\\'q', \"say \"\"hi\"\"\", 'é 日本';\nEND");
            Run(cmd, "SET sql_mode = 'ANSI_QUOTES'");
            Run(cmd, "CREATE EVENT \"do `it\" ON SCHEDULE AT '2037-01-01 00:00:00' ON COMPLETION PRESERVE DISABLE DO SELECT ' DO \\\\ ' AS \"a\"");
        }
        var source = Events(_sourceDb);
        Assert.That(source, Has.Count.EqualTo(2).And.Some.Contains(@"'C:\\new', 'it''s', 'q\'q'"), "the source holds what the test is about");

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
            Run(cmd, create);
            Run(cmd, "INSERT INTO t (id, c) VALUES (1, 'a')");
        }
        var source = GeneratedValues(_sourceDb);
        Assert.That(source, Is.EqualTo("a-x | ait's \"q\" | C:\\new\\a\\ | a_utf8mb4 raw_binary | 0 | n_latin1z"), "the source holds what the test is about");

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
            // A literal a latin1 client wrote is latin1 text, and the deploy declares utf8mb4 text. ASCII is the same
            // value in both, so it is no reason to rebuild a STORED column's table.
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
            // utf8mb4, because MySQL 5.7 refuses every later ALTER of a latin1 table that has such a column (1270).
            Run(cmd, """
                CREATE TABLE t (id INT NOT NULL PRIMARY KEY, `né` VARCHAR(20) NOT NULL,
                  accented VARCHAR(60) AS (CONCAT(`né`, 'é€', 'ÿÃ©')) STORED, marked VARCHAR(60) AS (CONCAT(`né`, '_utf8mb4é', 'x')) VIRTUAL) CHARACTER SET utf8mb4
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

    // The server keeps each literal's bytes in its own character set: text of another one than UTF-8 is written in hex. The
    // UTF-16 'a' is ASCII bytes only, and used to arrive as two characters with success reported.
    [Test]
    public void AGeneratedColumnHoldingTextOfOtherCharacterSets_DeploysAsItWasExtracted()
    {
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB shows the expression as SQL.");
        string Values(string db)
        {
            using var conn = Open(db);
            using var cmd = conn.CreateCommand();
            Run(cmd, "INSERT INTO t (id) VALUES (1)");
            cmd.CommandText = "SELECT CONCAT_WS(' | ', latin, bytes, gbk, wide, HEX(raw), mixed) FROM t";
            return cmd.ExecuteScalar()?.ToString();
        }

        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            if (VersionOf(cmd).StartsWith("5.")) Assert.Ignore("MySQL 5.7 cuts the catalog's text at the first byte that is not UTF-8.");
            Run(cmd, """
                CREATE TABLE t (id INT NOT NULL PRIMARY KEY, latin VARCHAR(60) AS (CONCAT(id, _latin1 0xE9)) STORED,
                  bytes VARCHAR(60) AS (HEX(_latin1 0x27E95C0A5C27C3A9)) VIRTUAL, gbk VARCHAR(60) AS (CONCAT(id, _gbk 0xD55C)) STORED,
                  wide VARCHAR(60) AS (CONCAT(id, _utf16 0x0061)) VIRTUAL, raw VARBINARY(60) AS (CONCAT(_binary'é', _binary 0xFF00)) STORED,
                  mixed VARCHAR(60) AS (CONCAT('é', _latin1 0xE9, 'it''s')) STORED) CHARACTER SET utf8mb4
                """);
        }
        Extract("Tables");
        var source = Values(_sourceDb);
        Assert.That(source, Is.EqualTo("1é | 27E95C0A5C27C3A9 | 1誠 | 1a | C3A9FF00 | ééit's"), "the source holds what the test is about");

        Quench();
        Assert.That(Values(_targetDb), Is.EqualTo(source), "deployed to an empty database");
        Quench();
        Assert.That(ChangesApplied(_targetDb), Is.Zero, "a redeploy finds nothing to change");
        Quench(_sourceDb);
        Assert.That(ChangesApplied(_sourceDb), Is.Zero, "the columns are the ones the package was written from");
    }

    // A preview checks no expression on a copy, so it listed every such column of a database SchemaSmith had not deployed to.
    [TestCase("utf8mb4")]
    [TestCase("latin1")]
    public void APreviewOfTheDatabaseAPackageCameFrom_ListsNoGeneratedColumn(string clientCharacterSet)
    {
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            Run(cmd, $"SET NAMES {clientCharacterSet}");
            Run(cmd, "CREATE TABLE t (id INT NOT NULL PRIMARY KEY, s VARCHAR(60) AS (CONCAT(id, '-', '_word')) STORED, v VARCHAR(60) AS (CONCAT(id, 'x')) VIRTUAL)");
        }
        Extract("Tables");
        Quench(_sourceDb, "--WhatIf");
        Assert.That(_log.Where(l => l.Contains("MODIFY COLUMN")), Is.Empty);

        // The same preview still shows a real change.
        var table = Directory.GetFiles(_productPath, "*t.json", SearchOption.AllDirectories).Single(f => Path.GetFileName(Path.GetDirectoryName(f)) == "Tables");
        File.WriteAllText(table, File.ReadAllText(table).Replace("_word", "_words"));
        Quench(_sourceDb, "--WhatIf");
        Assert.That(_log.Where(l => l.Contains("MODIFY COLUMN")), Has.Exactly(1).Contains("_words").And.None.Contains("`v`"));
    }

    // Packages extracted before such a literal could be read back hold the catalog's own text. It is not SQL, so it deploys
    // only while the comparison still knows it for the live column.
    [Test]
    public void APackageHoldingTheCatalogsOwnText_StillFindsItsDatabaseUnchanged()
    {
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB shows the expression as SQL.");
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            if (Version.Parse(VersionOf(cmd).Split('-')[0]) < new Version(8, 0, 13)) Assert.Ignore("MySQL takes an expression default from 8.0.13.");
            Run(cmd, "CREATE TABLE t (id INT NOT NULL PRIMARY KEY, d VARCHAR(60) DEFAULT (CONCAT('a', _latin1 0xE9)), g VARCHAR(60) AS (CONCAT(id, _latin1 0xE9)) STORED) CHARACTER SET utf8mb4");
        }
        Extract("Tables");
        var table = Directory.GetFiles(_productPath, "*t.json", SearchOption.AllDirectories).Single(f => Path.GetFileName(Path.GetDirectoryName(f)) == "Tables");
        var older = File.ReadAllText(table).Replace("concat('a',_latin1 0xE9)", @"concat(_utf8mb4\\'a\\',_latin1\\'é\\')")
            .Replace("_latin1 0xE9", @"_latin1\\'é\\'");
        Assert.That(older, Does.Not.Contain("0xE9").And.Contain(@"_utf8mb4\\'a\\',_latin1\\'é\\'").And.Contain(@"`id`,_latin1\\'é\\'"));
        File.WriteAllText(table, older);

        Quench(_sourceDb);
        Assert.That(ChangesApplied(_sourceDb), Is.Zero);
    }

    // Where the file system ignores case the second of each pair has a ~2 file, which every tool has to read.
    [Test]
    public void ObjectsWhoseNamesDifferOnlyInCase_AllDeployFromTheExtractedPackage()
    {
        bool sequences;
        using (var conn = Open(_sourceDb))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT @@lower_case_table_names";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) Assert.Ignore("This server reads the two names as one.");
            sequences = Platform == Platform.MariaDb && !VersionOf(cmd).StartsWith("10.2.");
            Run(cmd, "CREATE TABLE t (id INT NOT NULL PRIMARY KEY)");
            Run(cmd, "CREATE VIEW Vw AS SELECT 1 AS upper_one");
            Run(cmd, "CREATE VIEW vw AS SELECT 1 AS lower_one");
            Run(cmd, "CREATE TRIGGER Tr BEFORE INSERT ON t FOR EACH ROW SET NEW.id = NEW.id + 10");
            // MySQL's trigger names ignore case on every setting.
            if (Platform == Platform.MariaDb) Run(cmd, "CREATE TRIGGER tr BEFORE UPDATE ON t FOR EACH ROW SET NEW.id = NEW.id + 20");
            if (sequences) Run(cmd, "CREATE SEQUENCE Sq INCREMENT BY 3");
            if (sequences) Run(cmd, "CREATE SEQUENCE sq INCREMENT BY 4");
        }
        var source = CasePairs(_sourceDb, sequences);
        var expected = new List<string> { "Vw upper_one", "vw lower_one", "Tr INSERT 10" };
        if (Platform == Platform.MariaDb) expected.Add("tr UPDATE 20");
        if (sequences) expected.AddRange(["Sq 3", "sq 4"]);
        Assert.That(source, Is.EqualTo(expected), "the source holds what the test is about");

        Extract("Tables", "Views", "TableTriggers", "Sequences");
        var files = PackageFiles();
        Extract("Tables", "Views", "TableTriggers", "Sequences");
        Assert.That(PackageFiles(), Is.EqualTo(files), "extracted again");
        if (FileSystemCase.IsIgnoredIn(_productPath))
            Assert.That(files.Keys.Count(k => k.Contains("~2.")), Is.EqualTo(expected.Count / 2), "one suffixed file for each pair: " + string.Join(", ", files.Keys));

        Validate();
        Quench();
        Assert.That(CasePairs(_targetDb, sequences), Is.EqualTo(source), "deployed to an empty database");
        Quench();
        Assert.Multiple(() =>
        {
            Assert.That(CasePairs(_targetDb, sequences), Is.EqualTo(source));
            Assert.That(ChangesApplied(_targetDb), Is.Zero, "a redeploy finds nothing to change");
        });
    }

    private Dictionary<string, string> PackageFiles() =>
        Directory.GetFiles(_productPath, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(_productPath, f), File.ReadAllText);

    private List<string> CasePairs(string db, bool sequences)
    {
        using var conn = Open(db);
        using var cmd = conn.CreateCommand();
        var found = new List<string>();
        void Read(string sql)
        {
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) found.Add(string.Join(" ", Enumerable.Range(0, reader.FieldCount).Select(i => $"{reader.GetValue(i)}")));
        }
        foreach (var view in new[] { "Vw", "vw" })
        {
            cmd.CommandText = $"SELECT * FROM {view}";
            using var reader = cmd.ExecuteReader();
            found.Add($"{view} {reader.GetName(0)}");
        }
        Read($"SELECT TRIGGER_NAME, EVENT_MANIPULATION, RIGHT(TRIM(ACTION_STATEMENT), 2) FROM INFORMATION_SCHEMA.TRIGGERS WHERE TRIGGER_SCHEMA = '{db}' ORDER BY EVENT_MANIPULATION");
        if (sequences) Read("SELECT 'Sq', increment FROM Sq UNION ALL SELECT 'sq', increment FROM sq");
        return found;
    }

    private void Validate()
    {
        var errors = new List<string>();
        var exitCode = RunTool(_targetDb, errors, [], () =>
        {
            SchemaQuench.Program.Main([]);
            return 0;
        }, "--Validate --ExitNonZeroOnWarning");
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            // The warning that names each pair, and nothing about the files' names.
            Assert.That(exitCode, Is.EqualTo(_log.Any(l => l.Contains("SS-DUP-004")) ? 1 : 0), string.Join("\n", _log));
            Assert.That(_log.Where(l => l.Contains("SS-") && !l.Contains("SS-DUP-004")), Is.Empty);
        });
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
            cmd.CommandText = $"SHOW CREATE EVENT `{e.Name.Replace("`", "``")}`";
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

    private void Quench(string database = null, string commandLine = "")
    {
        var errors = new List<string>();
        var exitCode = RunTool(database ?? _targetDb, errors, [], () =>
        {
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
            SchemaQuench.Program.Main([]);
            return 0;
        }, commandLine);
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            // 1 is a deploy that left something out and said so: MariaDB before 10.2.37 takes no COLLATE on a generated column.
            Assert.That(exitCode, Is.EqualTo(_log.Any(l => l.Contains("downgraded")) ? 1 : 0), "SchemaQuench");
        });
    }

    private int RunTool(string mainDb, List<string> errors, string[] kinds, Func<int> run, string commandLine = "")
    {
        _log.Clear();
        var errorLog = Substitute.For<ILog>();
        errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var progressLog = Substitute.For<ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        progressLog.When(l => l.Info(Arg.Any<object>())).Do(ci => { lock (_log) _log.Add(ci.ArgAt<object>(0)?.ToString() ?? ""); });
        progressLog.When(l => l.Warn(Arg.Any<object>())).Do(ci => { lock (_log) _log.Add(ci.ArgAt<object>(0)?.ToString() ?? ""); });
        var environment = Substitute.For<IEnvironment>();
        environment.CommandLine.Returns(commandLine);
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
