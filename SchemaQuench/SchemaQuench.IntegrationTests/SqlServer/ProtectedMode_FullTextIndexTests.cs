// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Data;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.SqlServer;

// The environment's PreventDrop keeps a full-text index the package no longer declares, names it in the log and lists it
// in the preventDrop manifest; a declared one that changed is still rebuilt. Once per procedure that can drop one: the
// table pass, and the index-only pass of each ingest encoding.
[Category("SqlServer")]
[TestFixture("modern", false)]
[TestFixture("legacy", false)]
[TestFixture("modern", true)]
[TestFixture("legacy", true)]
public class ProtectedMode_FullTextIndexTests(string encoding, bool indexOnly)
{
    private const string Catalog = "ft_protected";
    private const string Table = "Doc";

    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    private readonly string _root = Path.Join(Path.GetTempPath(), $"FtProtected_{Guid.NewGuid():N}");
    private string _db = "";

    private string Product => "FtProtected_" + _db;

    // One database for the fixture, not one per case: a new one costs a full kindle and a first compile of every deploy
    // procedure, about 10 s, and no case here is about a new database. Each case starts from a table deployed anew.
    [OneTimeSetUp]
    public void CreateDatabase()
    {
        _db = $"ftprot_{Guid.NewGuid():N}"[..20];
        Exec("master", $"CREATE DATABASE [{_db}]");
        Exec(_db, $"CREATE FULLTEXT CATALOG [{Catalog}]");
    }

    [SetUp]
    public void DeployTheFullTextIndex()
    {
        if (indexOnly && TestContext.CurrentContext.Test.Arguments is ["column", ..]) Assert.Ignore("The index-only pass changes no column.");
        Assert.That(LeftBehind(), Is.Empty, "setup: an earlier case left objects in the fixture's database, so this one would not start clean");

        Deploy(FullText("[Title]"), indexOnlyPass: false);
        Assert.That(IndexedColumns(), Is.EqualTo("Title"), "setup: the first deploy creates the full-text index");
    }

    [TearDown]
    public void DropTable() => Exec(_db,
        $"""
         DROP TABLE IF EXISTS dbo.[{Table}];
         IF OBJECT_ID('SchemaSmith.PendingIndexSwaps') IS NOT NULL DELETE FROM SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Table}';
         """);

    // What a case can add outside the helpers' own schema, and a replace it left pending: the table that holds those is not
    // there until the fixture's first deploy.
    private string LeftBehind()
    {
        var objects = Convert.ToString(Scalar(
            """
            SELECT STUFF((SELECT ', ' + SCHEMA_NAME([schema_id]) + '.' + [name] FROM sys.objects
                           WHERE is_ms_shipped = 0 AND parent_object_id = 0 AND SCHEMA_NAME([schema_id]) <> 'SchemaSmith'
                           ORDER BY [name] FOR XML PATH('')), 1, 2, '')
            """));
        var kindled = Scalar("SELECT OBJECT_ID('SchemaSmith.PendingIndexSwaps')") is not (null or DBNull);
        return kindled && Convert.ToInt32(Scalar("SELECT COUNT(*) FROM SchemaSmith.PendingIndexSwaps")) > 0 ? $"{objects} and a pending index replace" : objects ?? "";
    }

    [OneTimeTearDown]
    public void DropDatabase()
    {
        try
        {
            using var conn = Open("master");
            using var cmd = conn.CreateCommand();
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _db);
        }
        finally { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }

    [Test]
    public void ARemovedFullTextIndex_IsKept_LoggedAndListed_UnderPreventDrop()
    {
        Deploy(fullText: null, indexOnlyPass: indexOnly, preventDrop: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexedColumns(), Is.EqualTo("Title"), "kept");
            Assert.That(Logged("skipping drop (protected)"), Is.EqualTo(1), "the log names the withheld drop once");
            Assert.That(Logged("Dropping fulltext index"), Is.Zero);
            Assert.That(Withheld(), Is.EqualTo(new[] { $"fullTextIndex [dbo].[{Table}]" }), "the manifest lists it, and only it");
        });
    }

    [Test]
    public void ARemovedFullTextIndex_IsStillDropped_WithoutPreventDrop()
    {
        Deploy(fullText: null, indexOnlyPass: indexOnly);

        Assert.Multiple(() =>
        {
            Assert.That(IndexedColumns(), Is.Empty, "dropped");
            Assert.That(Logged("Dropping fulltext index"), Is.EqualTo(1));
            Assert.That(Logged("skipping drop (protected)"), Is.Zero);
        });
    }

    [Test]
    public void AChangedFullTextIndex_IsStillRebuilt_UnderPreventDrop()
    {
        Deploy(FullText("[Title],[Body]"), indexOnlyPass: indexOnly, preventDrop: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexedColumns(), Is.EqualTo("Body,Title"), "rebuilt as declared");
            Assert.That(Withheld(), Is.Empty, "a declared change is not a withheld drop");
        });
    }

    [Test]
    public void APreview_UnderPreventDrop_ListsTheRemovedFullTextIndexAsWithheld_NotAsADrop()
    {
        Deploy(fullText: null, indexOnlyPass: indexOnly, preventDrop: true, whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexedColumns(), Is.EqualTo("Title"));
            Assert.That(Logged("DROP FULLTEXT INDEX"), Is.Zero, "the preview prints no statement the deploy would not run");
            Assert.That(Withheld(), Is.EqualTo(new[] { $"fullTextIndex [dbo].[{Table}]" }));
            Assert.That(Changes(), Has.None.Contains("fullTextIndex"), "a withheld drop is not a change");
        });
    }

    // SQL Server changes neither a column a full-text index covers nor the unique index it is keyed on while it is there, and
    // the package has nothing to create this one from again. Each has its own pass, one before the existing ones are read.
    [Test]
    public void ARemovedFullTextIndex_InTheWayOfADeclaredChange_IsDropped_AndNotListedAsKept(
        [Values("column", "key index")] string change, [Values] bool whatIf)
    {
        Deploy(fullText: null, indexOnlyPass: indexOnly, preventDrop: true, whatIf: whatIf,
            titleLength: change == "column" ? 300 : 200, keyOrder: change == "key index" ? " DESC" : "");

        Assert.Multiple(() =>
        {
            Assert.That(IndexedColumns(), Is.EqualTo(whatIf ? "Title" : ""));
            Assert.That(Logged("  Dropping fulltext index"), Is.GreaterThanOrEqualTo(1), "the log says so");
            Assert.That(Withheld(), Is.Empty, "the manifest does not say it was kept");
            Assert.That(Changes(), Has.Some.Contains("fullTextIndex"), "it is listed as a change");
        });
    }

    private static string FullText(string columns) =>
        $$""", "FullTextIndex": { "FullTextCatalog": "{{Catalog}}", "KeyIndex": "UX_{{Table}}", "ChangeTracking": "AUTO", "StopList": "SYSTEM", "Columns": "{{columns}}" }""";

    private string IndexedColumns() => Convert.ToString(Scalar(
        $"""
         SELECT STUFF((SELECT ',' + COL_NAME(object_id, column_id) FROM sys.fulltext_index_columns WHERE object_id = OBJECT_ID('dbo.{Table}')
                        ORDER BY COL_NAME(object_id, column_id) FOR XML PATH('')), 1, 1, '')
         """)) ?? "";

    private int Logged(string text) => _progressLog.ReceivedCalls()
        .SelectMany(c => c.GetArguments()).Select(a => a?.ToString() ?? "").Count(m => m.Contains(text));

    private static JObject Summary() => JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));

    private static string[] Withheld() => Summary()["preventDrop"]!["wouldDrop"]!
        .Select(e => $"{e["objectType"]} {e["objectName"]}").ToArray();

    private static string[] Changes() => Summary()["objectChanges"]!["details"]!.Select(e => e.ToString()).ToArray();

    private void Deploy(string? fullText, bool indexOnlyPass, bool preventDrop = false, bool whatIf = false, int titleLength = 200, string keyOrder = "")
    {
        var package = WritePackage(fullText ?? "", indexOnlyPass, titleLength, keyOrder);
        lock (FactoryContainer.SharedLockObject)
        {
            _progressLog.ClearReceivedCalls();
            _environment.ClearReceivedCalls();
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(Product);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            FixtureSetup.ApplyTargetConfig(config);
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            TemplateTargetsTestSupport.ClearTemplateTargets(config);
            var (savedEncoding, savedWhatIf) = (config["Target:CompatEncoding"], config["WhatIfONLY"]);
            config["Target:CompatEncoding"] = encoding;
            config["SchemaPackagePath"] = package;
            config["PreventDrop"] = preventDrop ? "true" : string.Empty;
            config["WhatIfONLY"] = whatIf ? "true" : "false";
            try
            {
                Program.Main([]);
                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
            }
            finally
            {
                config["Target:CompatEncoding"] = savedEncoding;
                config["WhatIfONLY"] = savedWhatIf;
                config["PreventDrop"] = string.Empty;
                config["SchemaPackagePath"] = string.Empty;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    private string WritePackage(string fullText, bool indexOnlyPass, int titleLength, string keyOrder)
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        var folder = Path.Join(_root, "Templates", "Main");
        Directory.CreateDirectory(Path.Join(folder, "Tables"));
        File.WriteAllText(Path.Join(_root, "Product.json"),
            $$"""{ "Name": "{{Product}}", "Platform": "MSSQL", "ValidationScript": "SELECT 1", "TemplateOrder": [ "Main" ], "ScriptFolders": [] }""");
        File.WriteAllText(Path.Join(folder, "Template.json"),
            $$"""{ "Name": "Main", "DatabaseIdentificationScript": "SELECT '{{_db}}'", "IndexOnlyTableQuenches": {{(indexOnlyPass ? "true" : "false")}}, "ScriptFolders": [] }""");
        File.WriteAllText(Path.Join(folder, "Tables", $"dbo.{Table}.json"),
            $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Title]", "DataType": "NVARCHAR({{titleLength}})", "Nullable": true },
                           { "Name": "[Body]", "DataType": "NVARCHAR(400)", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                           { "Name": "[UX_{{Table}}]", "Unique": true, "IndexColumns": "[Id]{{keyOrder}}" } ]{{fullText}} }
            """);
        return _root;
    }

    private object? Scalar(string sql)
    {
        using var conn = Open(_db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(string database, string sql)
    {
        using var conn = Open(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static IDbConnection Open(string database)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            FixtureSetup.ApplyTargetConfig(config);
            var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(ConnectionString.Build(Platform.SqlServer, config["Target:Server"], database,
                config["Target:User"], config["Target:Password"], config["Target:Port"], ConnectionString.ReadProperties(config, "Target:ConnectionProperties")));
            conn.Open();
            return conn;
        }
    }
}
