// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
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
using Schema.Validation;
using Schema.Validation.Checks;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// A package SchemaTongs just wrote passes its own <c>--Validate</c> table-file-name check (<c>SS-FILE-NAME-003</c>):
/// each table file is named from the schema its content carries, for the default schema and a named one alike.
/// </summary>
[Category("SqlServer")]
[NonParallelizable]
public class TableFileNameReconciliationTests
{
    private const string ProductName = "ReconProductSs";
    private const string TemplateName = "Main";

    private string _db = "";
    private string _masterConnectionString = "";
    private string _tempProductPath = "";

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _masterConnectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master",
            config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _db = $"TongsFileName_{Guid.NewGuid():N}"[..30];
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        Run(cmd, $"CREATE DATABASE [{_db}]");
        conn.ChangeDatabase(_db);
        Run(cmd, "CREATE TABLE dbo.Widget (WidgetId INT NOT NULL CONSTRAINT PK_Widget PRIMARY KEY, Label NVARCHAR(50) NULL)");
        Run(cmd, "EXEC('CREATE SCHEMA sales')");
        // #968: both come to a.b.c.json, and the second replaced the first.
        Run(cmd, "EXEC('CREATE SCHEMA [a]')");
        Run(cmd, "EXEC('CREATE SCHEMA [a.b]')");
        Run(cmd, "CREATE TABLE [a].[b.c] (InA INT NOT NULL)");
        Run(cmd, "CREATE TABLE [a.b].[c] (InAB INT NOT NULL)");
        Run(cmd, "CREATE VIEW [a].[b.v] AS SELECT 1 AS InA");
        Run(cmd, "CREATE VIEW [a.b].[v] AS SELECT 1 AS InAB");
        Run(cmd, "CREATE TABLE sales.Invoice (InvoiceId INT NOT NULL CONSTRAINT PK_Invoice PRIMARY KEY, Total DECIMAL(10, 2) NOT NULL)");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        try
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _db);
        }
        catch (DbException) { /* teardown must not mask an assertion */ }

        if (!string.IsNullOrEmpty(_tempProductPath) && Directory.Exists(_tempProductPath))
        {
            try { Directory.Delete(_tempProductPath, recursive: true); } catch (IOException) { /* best effort */ }
        }
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    [Test]
    public void Extraction_NamesTableFilesFromContentSchema_PassesTableFileNameCheck()
    {
        _tempProductPath = Path.Join(Path.GetTempPath(), $"SchemaTongsFileNameSs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempProductPath);

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(BuildConfig());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            try
            {
                new global::SchemaTongs.SchemaTongs(Platform.SqlServer).CastTemplate();
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }

        var tablesDir = Path.Join(_tempProductPath, "Templates", TemplateName, "Tables");
        var files = Directory.Exists(tablesDir) ? Directory.GetFiles(tablesDir, "*.json").Select(Path.GetFileName).ToList() : [];
        // Without both files the check below would pass over nothing.
        Assert.That(files, Is.EquivalentTo(new[] { "dbo.Widget.json", "sales.Invoice.json", "a.b.c.json", "a.b.c~2.json" }));
        Assert.That(string.Concat(Directory.GetFiles(tablesDir, "a.*").Select(File.ReadAllText)), Does.Contain("[InA]").And.Contain("[InAB]"));
        Assert.That(Directory.GetFiles(Path.Join(tablesDir, "..", "Views"), "a.b.v*").Select(File.ReadAllText),
            Has.Exactly(2).Items.And.One.Contains("[a].[b.v]").And.One.Contains("[a.b].[v]"));

        var ctx = new ValidationContext(new Product { Name = ProductName, Platform = Platform.SqlServer }, new List<Template>(), _tempProductPath);
        var findings = new TableFileNameCheck().Run(ctx).Where(f => f.Code == "SS-FILE-NAME-003").ToList();
        Assert.That(findings, Is.Empty, "SchemaTongs' own extraction output must not trip SS-FILE-NAME-003: "
            + string.Join("; ", findings.Select(f => f.Message)) + " (files: " + string.Join(", ", files) + ")");
    }

    // Where the file system ignores case the second of each pair has a ~2 file, which every tool has to read.
    [Test]
    public void ObjectsWhoseNamesDifferOnlyInCase_AllDeployFromTheExtractedPackage()
    {
        string source = $"{_db}_cs", target = $"{_db}_cst";
        _tempProductPath = Path.Join(Path.GetTempPath(), $"SchemaTongsCasePairs_{Guid.NewGuid():N}");
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        try
        {
            foreach (var db in new[] { source, target }) Run(cmd, $"CREATE DATABASE [{db}] COLLATE Latin1_General_100_CS_AS");
            conn.ChangeDatabase(source);
            foreach (var sql in new[]
                     {
                         "CREATE VIEW dbo.Vw AS SELECT 1 AS upper_one", "CREATE VIEW dbo.vw AS SELECT 1 AS lower_one",
                         "CREATE PROCEDURE dbo.Pr AS SELECT 'upper'", "CREATE PROCEDURE dbo.pr AS SELECT 'lower'",
                         "CREATE SEQUENCE dbo.Sq AS INT INCREMENT BY 3", "CREATE SEQUENCE dbo.sq AS INT INCREMENT BY 4"
                     }) Run(cmd, sql);
            string[] expected = ["Pr upper", "pr lower", "Sq 3", "sq 4", "Vw upper", "vw lower"];
            Assert.That(CasePairs(cmd), Is.EquivalentTo(expected), "the source holds what the test is about");

            RunTool(CasePairConfig(source, source), "", () => new global::SchemaTongs.SchemaTongs(Platform.SqlServer).CastTemplate());
            var files = PackageFiles();
            RunTool(CasePairConfig(source, source), "", () => new global::SchemaTongs.SchemaTongs(Platform.SqlServer).CastTemplate());
            Assert.That(PackageFiles(), Is.EqualTo(files), "extracted again");
            if (FileSystemCase.IsIgnoredIn(_tempProductPath))
                Assert.That(files.Keys.Count(k => k.Contains("~2.")), Is.EqualTo(3), "one suffixed file for each pair: " + string.Join(", ", files.Keys));

            var validation = RunTool(CasePairConfig(source, target), "--Validate", () => SchemaQuench.Program.Main([]));
            Assert.That(validation.Where(l => l.Contains("SS-")), Has.Exactly(1).Items.And.All.Contains("SS-DUP-004").And.All.Contains("dbo.Sq"));

            RunTool(CasePairConfig(source, target), "", () => SchemaQuench.Program.Main([]));
            conn.ChangeDatabase(target);
            Assert.That(CasePairs(cmd), Is.EquivalentTo(expected), "deployed to an empty database");

            RunTool(CasePairConfig(source, target), "", () => SchemaQuench.Program.Main([]));
            Assert.That(CasePairs(cmd), Is.EquivalentTo(expected), "deployed again");
            cmd.CommandText = "SELECT TOP (1) ChangesApplied FROM SchemaSmith.DeploymentHistory ORDER BY StartedUtc DESC";
            Assert.That(cmd.ExecuteScalar(), Is.Zero, "a redeploy finds nothing to change");
        }
        finally
        {
            conn.ChangeDatabase("master");
            foreach (var db in new[] { source, target }) Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, db);
            Directory.Delete(_tempProductPath, recursive: true);
        }
    }

    private static List<string> CasePairs(IDbCommand cmd)
    {
        cmd.CommandText = """
            SELECT o.name + ' ' + COALESCE(CONVERT(VARCHAR(10), s.increment), CASE WHEN m.definition LIKE '%upper%' THEN 'upper' ELSE 'lower' END)
              FROM sys.objects o LEFT JOIN sys.sequences s ON s.object_id = o.object_id LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
             WHERE o.schema_id = SCHEMA_ID('dbo') AND o.name COLLATE Latin1_General_CI_AS IN ('Vw', 'Pr', 'Sq')
            """;
        var found = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) found.Add(reader.GetString(0));
        return found;
    }

    private Dictionary<string, string> PackageFiles() =>
        Directory.GetFiles(_tempProductPath, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(_tempProductPath, f), File.ReadAllText);

    private IConfigurationRoot CasePairConfig(string source, string mainDb)
    {
        var config = BuildConfig();
        config["Source:Database"] = source;
        config["ScriptTokens:MainDb"] = mainDb;
        config["SchemaPackagePath"] = _tempProductPath;
        config["ShouldCast:Tables"] = "false";
        foreach (var kind in new[] { "Views", "Procedures", "Sequences" }) config[$"ShouldCast:{kind}"] = "true";
        return config;
    }

    // What the tool logged; a run that logs an error or exits with one fails here.
    private static List<string> RunTool(IConfigurationRoot config, string commandLine, Action run)
    {
        List<string> lines = [], errors = [];
        var log = Substitute.For<ILog>();
        log.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)}"));
        log.When(l => l.Warn(Arg.Any<object>())).Do(ci => { lock (lines) lines.Add($"{ci.ArgAt<object>(0)}"); });
        log.When(l => l.Info(Arg.Any<object>())).Do(ci => { lock (lines) lines.Add($"{ci.ArgAt<object>(0)}"); });
        var environment = Substitute.For<IEnvironment>();
        environment.CommandLine.Returns(commandLine);
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register(config);
            FactoryContainer.Register(environment);
            LogFactory.Register("ErrorLog", log);
            LogFactory.Register("ProgressLog", log);
            try
            {
                Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
                run();
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
        Assert.That(errors, Is.Empty);
        environment.DidNotReceive().Exit(Arg.Is<int>(c => c != 0));
        return lines;
    }

    private static void Run(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private IConfigurationRoot BuildConfig()
    {
        var root = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var values = new Dictionary<string, string>
        {
            ["Source:Server"] = root["SqlServer:Server"],
            ["Source:Port"] = root["SqlServer:Port"],
            ["Source:User"] = root["SqlServer:User"],
            ["Source:Password"] = root["SqlServer:Password"],
            ["Source:Database"] = _db,
            ["Target:Server"] = root["SqlServer:Server"],
            ["Target:Port"] = root["SqlServer:Port"],
            ["Target:User"] = root["SqlServer:User"],
            ["Target:Password"] = root["SqlServer:Password"],
            ["ScriptTokens:MainDb"] = _db,
            ["Product:Path"] = _tempProductPath,
            ["Product:Name"] = ProductName,
            ["Template:Name"] = TemplateName,
            ["ShouldCast:Tables"] = "true",
            ["ShouldCast:Views"] = "true",
            ["ShouldCast:Procedures"] = "false",
            ["ShouldCast:Functions"] = "false",
            ["ShouldCast:UserDefinedTypes"] = "false",
            ["ShouldCast:TableTriggers"] = "false",
            ["ShouldCast:Schemas"] = "false",
            ["ShouldCast:IndexedViews"] = "false",
            ["ShouldCast:Sequences"] = "false",
            ["ShouldCast:Synonyms"] = "false",
            ["ShouldCast:XmlSchemaCollections"] = "false",
            ["ShouldCast:FullTextCatalogs"] = "false",
            ["ShouldCast:FullTextStopLists"] = "false",
            ["ShouldCast:SecurityPolicies"] = "false",
        };
        foreach (var kv in ConnectionString.ReadProperties(root, "SqlServer:ConnectionProperties"))
        {
            values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            values[$"Target:ConnectionProperties:{kv.Key}"] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
