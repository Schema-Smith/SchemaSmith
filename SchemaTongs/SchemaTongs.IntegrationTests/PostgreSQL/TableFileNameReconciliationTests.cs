// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;
using Schema.Validation;
using Schema.Validation.Checks;
using Schema.IntegrationTests.Shared;

namespace SchemaTongs.IntegrationTests.PostgreSQL;

/// <summary>
/// Regression coverage for the PostgreSQL extraction / <c>SS-FILE-NAME-003</c> reconciliation
/// (#270 / #343 pre-merge): SchemaTongs must name each extracted table file from the same schema
/// value it writes into the table content, so a package it just produced passes its own
/// <c>--Validate</c> table-file-name check.
///
/// <para>The default PostgreSQL schema (<c>public</c>) is omitted from content — deploy re-resolves
/// an unset Schema to <c>public</c> — so its file is schema-less (<c>widget.json</c>). A named
/// non-default schema is kept in content, so its file stays schema-qualified
/// (<c>sales.invoice.json</c>). Before the fix, a public table extracted as
/// <c>public.widget.json</c> with empty content Schema, which the check flagged because it derives
/// the canonical name from the (empty) content schema.</para>
/// </summary>
[Category("PostgreSQL")]
public class TableFileNameReconciliationTests
{
    private const string TemplateName = "Main";
    private const string ProductName = "ReconProduct";

    private string _integrationDb = "";
    private string _connectionString;
    private string _tempProductPath;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties");
        var server = config["PostgreSQL:Server"];
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, server, "postgres",
            config["PostgreSQL:User"], config["PostgreSQL:Password"], config["PostgreSQL:Port"], connProps);
        _integrationDb = GenerateUniqueDBName("TongsFileName");

        CreateSourceDatabase();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        DropTestDatabase();
        if (!string.IsNullOrEmpty(_tempProductPath) && Directory.Exists(_tempProductPath))
        {
            try { Directory.Delete(_tempProductPath, recursive: true); }
            catch (IOException) { /* best effort — temp cleanup */ }
        }
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    [Test]
    public void Extraction_NamesTableFilesFromContentSchema_PassesTableFileNameCheck()
    {
        _tempProductPath = Path.Join(Path.GetTempPath(), $"SchemaTongsFileNamePg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempProductPath);

        var errorLog = Substitute.For<ILog>();
        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var config = BuildConfig();

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(config);
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);

            try
            {
                // ----- extract (regular mode — no Source:Schema) -----
                var tongs = new SchemaTongs(Platform.PostgreSQL);
                tongs.CastTemplate();

                var tablesDir = Path.Join(_tempProductPath, "Templates", TemplateName, "Tables");
                var publicTableFile = Path.Join(tablesDir, "widget.json");
                var salesTableFile = Path.Join(tablesDir, "sales.invoice.json");

                // Default schema (public) is omitted → schema-less filename; NOT the old public.<t>.json.
                Assert.That(File.Exists(publicTableFile), Is.True,
                    "public-schema table must be emitted schema-less as widget.json.");
                Assert.That(File.Exists(Path.Join(tablesDir, "public.widget.json")), Is.False,
                    "public-schema table must NOT keep the public. prefix in its filename.");

                // Named non-default schema is kept → schema-qualified filename.
                Assert.That(File.Exists(salesTableFile), Is.True,
                    "sales-schema table must be emitted schema-qualified as sales.invoice.json.");

                // Content agrees with the filename: public omitted, sales retained.
                var publicSchema = (JsonHelper.TableLoad(publicTableFile, Platform.PostgreSQL)
                    as IDeliverableTable)?.Schema;
                Assert.That(string.IsNullOrEmpty(publicSchema), Is.True,
                    "public-schema table content must omit the default Schema (deploy re-resolves it).");

                var salesSchema = (JsonHelper.TableLoad(salesTableFile, Platform.PostgreSQL)
                    as IDeliverableTable)?.Schema;
                Assert.That(Identifier.Unwrap(salesSchema ?? "", Platform.PostgreSQL), Is.EqualTo("sales"),
                    "sales-schema table content must keep Schema=sales so it deploys to the right schema.");

                // ----- validate: the extraction output passes its own SS-FILE-NAME-003 check -----
                var ctx = new ValidationContext(
                    new Product { Name = ProductName, Platform = Platform.PostgreSQL },
                    new List<Template>(),
                    _tempProductPath);
                var fileNameFindings = new TableFileNameCheck().Run(ctx)
                    .Where(f => f.Code == "SS-FILE-NAME-003")
                    .ToList();

                Assert.That(fileNameFindings, Is.Empty,
                    "SchemaTongs' own extraction output must not trip SS-FILE-NAME-003: "
                    + string.Join("; ", fileNameFindings.Select(f => f.Message)));
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    // Paul, 2026-11-10: two tables whose names differ only in case are refused by name, before anything is written.
    [Test]
    public void TwoTablesWhoseNamesDifferOnlyInCase_AreRefusedByName()
    {
        ExecSource("CREATE TABLE public.\"Widget\" (id INT NOT NULL PRIMARY KEY)");
        try
        {
            var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsCasePg_{Guid.NewGuid():N}");
            var e = Assert.Throws<RunFailedException>(() => Extract(productPath));
            Assert.That(e.Message, Does.Contain("widget").And.Contain("Widget"));
            var tablesDir = Path.Join(productPath, "Templates", TemplateName, "Tables");
            Assert.That(Directory.Exists(tablesDir) ? Directory.GetFiles(tablesDir, "*.json") : [], Is.Empty, "no table file was written");
        }
        finally
        {
            ExecSource("DROP TABLE IF EXISTS public.\"Widget\"");
        }
    }

    // #968: [a].[b.c] and [a.b].[c] both come to a.b.c.json, and the second extracted replaced the first.
    [Test]
    public void TwoObjectsADotGivesOneFileName_KeepAFileEach_AndDeployAsTwo()
    {
        ExecSource("CREATE SCHEMA a; CREATE SCHEMA \"a.b\"; CREATE TABLE a.\"b.c\" (in_a INT NOT NULL PRIMARY KEY); CREATE TABLE \"a.b\".c (in_ab INT NOT NULL PRIMARY KEY); CREATE VIEW a.\"b.v\" AS SELECT 1 AS in_av; CREATE VIEW \"a.b\".v AS SELECT 1 AS in_abv");
        try
        {
            var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsDotPg_{Guid.NewGuid():N}");
            List<string> Tables() => Directory.GetFiles(Path.Join(productPath, "Templates", TemplateName, "Tables"), "a.*").Order()
                .Select(f => $"{Path.GetFileName(f)}: {File.ReadAllText(f)}").ToList();

            Extract(productPath);
            var first = Tables();
            Extract(productPath);

            Assert.That(first, Has.Count.EqualTo(2));
            Assert.That(first, Has.One.Contains("in_a\"").And.One.Contains("in_ab"), string.Join("\n", first));
            Assert.That(Tables(), Is.EqualTo(first));

            Quench(productPath);
            Assert.That(Scalar("SELECT string_agg(table_schema || ':' || column_name, ' ' ORDER BY column_name) FROM information_schema.columns WHERE column_name LIKE 'in!_a%' ESCAPE '!'", TargetDb),
                Is.EqualTo("a:in_a a.b:in_ab a.b:in_abv a:in_av"));
        }
        finally
        {
            ExecSource("DROP SCHEMA IF EXISTS a CASCADE; DROP SCHEMA IF EXISTS \"a.b\" CASCADE");
            ExecServer($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{TargetDb}' AND pid <> pg_backend_pid()");
            ExecServer($"DROP DATABASE IF EXISTS \"{TargetDb}\"");
        }
    }

    // On Windows and macOS the two views share a file name, and the second extracted replaced the first.
    [Test]
    public void TwoViewsWhoseNamesDifferOnlyInCase_KeepAFileEach_AndDeployAsTwo()
    {
        ExecSource("CREATE VIEW public.\"Pair\" AS SELECT 1 AS upper_one; CREATE VIEW public.pair AS SELECT 2 AS lower_one");
        try
        {
            var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsCasePg_{Guid.NewGuid():N}");
            List<string> Views() => Directory.GetFiles(Path.Join(productPath, "Templates", TemplateName, "Views")).Order()
                .Select(f => $"{Path.GetFileName(f)}: {File.ReadAllText(f)}").ToList();

            Extract(productPath);
            var first = Views();
            Extract(productPath);

            Assert.That(first, Has.Count.EqualTo(2));
            Assert.That(first, Has.One.Contains("upper_one").And.One.Contains("lower_one"), string.Join("\n", first));
            Assert.That(Views(), Is.EqualTo(first));

            // As an extraction that met the two in the other order would have left them.
            var folder = Path.Join(productPath, "Templates", TemplateName, "Views");
            string upper = Path.Join(folder, "public.Pair~2.sql"), lower = Path.Join(folder, "public.pair.sql");
            var files = Directory.GetFiles(folder).Select(f => (Path: f, Text: File.ReadAllText(f))).ToList();
            files.ForEach(f => File.Delete(f.Path));
            File.WriteAllText(upper, files.Single(f => f.Text.Contains("upper_one")).Text);
            File.WriteAllText(lower, files.Single(f => f.Text.Contains("lower_one")).Text);
            var swapped = Views();
            Extract(productPath);
            if (FileSystemCase.IsIgnoredIn(folder)) Assert.That(Views(), Is.EqualTo(swapped), "each view stays in the file it has");

            Directory.Delete(Path.Join(productPath, "Templates", TemplateName, "Tables"), true);
            Quench(productPath);
            Assert.That(Scalar("SELECT string_agg(table_name || ':' || column_name, ' ' ORDER BY column_name) FROM information_schema.columns WHERE table_name IN ('Pair', 'pair')", TargetDb),
                Is.EqualTo("pair:lower_one Pair:upper_one"));
        }
        finally
        {
            ExecSource("DROP VIEW IF EXISTS public.\"Pair\", public.pair");
            // WITH (FORCE) is PostgreSQL 13; ending the sessions first works on every supported version.
            ExecServer($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{TargetDb}' AND pid <> pg_backend_pid()");
            ExecServer($"DROP DATABASE IF EXISTS \"{TargetDb}\"");
        }
    }

    // A name of its own for each deploy: the connection pool still holds sessions to the last one, which was dropped.
    private int _deploys;
    private string TargetDb => $"{_integrationDb}_target{_deploys}";

    private void ExecServer(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string Scalar(string sql, string database)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return $"{cmd.ExecuteScalar()}";
    }

    private void Quench(string productPath)
    {
        _deploys++;
        ExecServer($"CREATE DATABASE \"{TargetDb}\"");
        var productFile = Path.Join(productPath, "Product.json");
        File.WriteAllText(productFile, File.ReadAllText(productFile).Replace(_integrationDb, TargetDb));
        var errors = new List<string>();
        var log = Substitute.For<ILog>();
        log.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)}"));
        var environment = Substitute.For<IEnvironment>();
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var config = BuildConfig();
            foreach (var setting in config.GetSection("Source").AsEnumerable().Where(s => s.Value != null).ToList())
                config["Target" + setting.Key["Source".Length..]] = setting.Value;
            config["SchemaPackagePath"] = productPath;
            FactoryContainer.Register<IConfigurationRoot>(config);
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", log);
            LogFactory.Register("ProgressLog", log);
            try
            {
                Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
                SchemaQuench.Program.Main([]);
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
        Assert.That(errors, Is.Empty);
        environment.DidNotReceive().Exit(Arg.Is<int>(c => c != 0));
    }

    // One table whose file differs from its name only in case: the file is renamed to match.
    [Test]
    public void AFileNamedForTheTableInAnotherCase_IsRenamedToMatch()
    {
        var productPath = Path.Join(Path.GetTempPath(), $"SchemaTongsCasePg_{Guid.NewGuid():N}");
        var tablesDir = Path.Join(productPath, "Templates", TemplateName, "Tables");
        Directory.CreateDirectory(tablesDir);
        File.WriteAllText(Path.Join(tablesDir, "Widget.json"), """{ "Name": "widget", "Columns": [] }""");

        Extract(productPath);

        var names = Directory.GetFiles(tablesDir, "*.json").Select(Path.GetFileName).ToList();
        Assert.That(names, Does.Contain("widget.json").And.Not.Contain("Widget.json"), string.Join(", ", names));
    }

    private void Extract(string productPath)
    {
        _tempProductPath = productPath;
        Directory.CreateDirectory(productPath);
        var config = BuildConfig();
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(config);
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            try
            {
                new SchemaTongs(Platform.PostgreSQL).CastTemplate();
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    private void ExecSource(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ----- setup helpers ---------------------------------------------------------------------

    private void CreateSourceDatabase()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = $"CREATE DATABASE \"{_integrationDb}\";";
        cmd.ExecuteNonQuery();

        conn.ChangeDatabase(_integrationDb);
        ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL);

        cmd.CommandText = @"
CREATE TABLE public.widget (
    widget_id INT NOT NULL CONSTRAINT pk_widget PRIMARY KEY,
    label VARCHAR(50) NULL
);

CREATE SCHEMA sales;
CREATE TABLE sales.invoice (
    invoice_id INT NOT NULL CONSTRAINT pk_invoice PRIMARY KEY,
    total NUMERIC(10, 2) NOT NULL
);";
        cmd.ExecuteNonQuery();

        conn.Close();
    }

    private void DropTestDatabase()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_integrationDb}' AND pid <> pg_backend_pid();";
        cmd.ExecuteNonQuery();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = $"DROP DATABASE IF EXISTS \"{_integrationDb}\";";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    private IConfigurationRoot BuildConfig()
    {
        var rootConfig = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(rootConfig, "PostgreSQL:ConnectionProperties");

        var values = new Dictionary<string, string>
        {
            ["Source:Server"] = rootConfig["PostgreSQL:Server"],
            ["Source:Port"] = rootConfig["PostgreSQL:Port"],
            ["Source:User"] = rootConfig["PostgreSQL:User"],
            ["Source:Password"] = rootConfig["PostgreSQL:Password"],
            ["Source:Database"] = _integrationDb,
            ["Product:Path"] = _tempProductPath,
            ["Product:Name"] = ProductName,
            ["Template:Name"] = TemplateName,
            ["ShouldCast:Tables"] = "true",
            ["ShouldCast:Views"] = "true",
            ["ShouldCast:Procedures"] = "false",
            ["ShouldCast:Functions"] = "false",
            ["ShouldCast:DomainTypes"] = "false",
            ["ShouldCast:EnumTypes"] = "false",
            ["ShouldCast:CompositeTypes"] = "false",
            ["ShouldCast:Aggregates"] = "false",
            ["ShouldCast:Sequences"] = "false",
            ["ShouldCast:Rules"] = "false",
            ["ShouldCast:TableTriggers"] = "false",
            ["ShouldCast:MaterializedViews"] = "false",
            ["ShouldCast:Schemas"] = "true",
            ["ShouldCast:ValidateScripts"] = "false"
        };
        foreach (var prop in connProps)
            values[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string GenerateUniqueDBName(string prefix)
    {
        var uniqueSegment = Guid.NewGuid().ToString().Replace("-", "_").Substring(0, 8);
        return $"{prefix}_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{uniqueSegment}";
    }
}
