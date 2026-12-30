// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// Two templates of one product that declare indexed views in the same database each dropped the other's views, with
// their permissions, on every deploy, so only the last template's were left. A view carries the template that declares
// it, and a template removes only its own. Once per ingest encoding: each has its own IndexedViewQuench.
[Category("SqlServer")]
[TestFixture("modern")]
[TestFixture("legacy")]
public class IndexedViewTemplateScopeTests(string encoding)
{
    private sealed record View(string Name, string Table, string Filter = "", bool SecondIndex = false);
    private sealed record Template(string Name, string[] Tables, View[] Views, bool PerSchema = false);

    private const string Reader = "iv_scope_reader";
    private const string Tenant = "iv_tenant";

    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    private readonly string _db = $"ivscope_{encoding}_{Guid.NewGuid():N}"[..28];
    private readonly string _root = Path.Join(Path.GetTempPath(), $"IvScope_{Guid.NewGuid():N}");
    private string _token = "";
    private bool _preventDrop;
    private string _productFlags = "";

    private string Product => "IvScope_" + _token;
    private string Table(string name) => $"{name}_{_token}";
    private View V(string name, string table, string filter = "") => new(Table(name), Table(table), filter);

    [OneTimeSetUp]
    public void CreateDatabase()
    {
        Exec("master", $"CREATE DATABASE [{_db}]");
        Exec(_db, $"CREATE ROLE [{Reader}]");
        Exec(_db, $"CREATE SCHEMA [{Tenant}]");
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

    // A product and object names of the test's own: the tests share a database, and a product's removals reach all of it.
    // NUnit runs every test on one fixture instance, so a run setting must not outlive the test that set it.
    [SetUp]
    public void NewProduct()
    {
        _token = Guid.NewGuid().ToString("N")[..8];
        _preventDrop = false;
        _productFlags = "";
    }

    [Test]
    public void EachTemplateKeepsItsViews_WithTheirPermissions_WhenTheOtherDeploys()
    {
        var main = new Template("Main", [Table("p_a")], [V("v_a", "p_a")]);
        var report = new Template("Report", [Table("p_b")], [V("v_b", "p_b")]);

        Deploy(main, report);
        var before = new[] { IdOf("v_a"), IdOf("v_b") };
        Assert.That(before, Has.None.Null, "both templates' views exist after one deploy");
        Grant("v_a");
        Grant("v_b");

        Deploy(main, report);
        AssertUntouched("a second deploy", ("v_a", before[0], "Main"), ("v_b", before[1], "Report"));

        Deploy(["Main"], main, report);
        AssertUntouched("a run limited to Main", ("v_a", before[0], "Main"), ("v_b", before[1], "Report"));
        Assert.That(Warnings("ndexed view"), Is.Empty);
    }

    [Test]
    public void AViewItsOwnTemplateNoLongerDeclares_IsStillDropped_AndOnlyThatOne()
    {
        var report = new Template("Report", [Table("p_b")], [V("v_b", "p_b")]);
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a"), V("v_gone", "p_a")]), report);
        Assert.That(IdOf("v_gone"), Is.Not.Null, "setup");
        var (a, b) = (IdOf("v_a"), IdOf("v_b"));

        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a")]), report);

        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_gone"), Is.Null, "removed from the template that declared it, the view goes");
            Assert.That(IdOf("v_a"), Is.EqualTo(a));
            Assert.That(IdOf("v_b"), Is.EqualTo(b));
        });
    }

    [Test]
    public void ASchemaTemplateAndARegularOne_KeepEachOthersViews_AndStillDropTheirOwn()
    {
        var main = new Template("Main", [Table("p_a")], [V("v_a", "p_a")]);
        Deploy(main, new Template("Tenant", [Table("p_t")], [V("v_t", "p_t"), V("v_tgone", "p_t")], PerSchema: true));
        var (a, t) = (IdOf("v_a"), IdOf("v_t", Tenant));
        Assert.That(new[] { a, t, IdOf("v_tgone", Tenant) }, Has.None.Null, "setup: all three exist after one deploy");

        Deploy(main, new Template("Tenant", [Table("p_t")], [V("v_t", "p_t")], PerSchema: true));

        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_a"), Is.EqualTo(a), "the regular template's view");
            Assert.That(IdOf("v_t", Tenant), Is.EqualTo(t), "the schema template's view");
            Assert.That(IdOf("v_tgone", Tenant), Is.Null, "a view the schema template no longer declares goes");
        });
    }

    // What 2.8.0 leaves: the product's mark and no template.
    [Test]
    public void AViewFrom280_IsTakenOverByTheTemplateThatDeclaresIt_WithoutARebuild_OrAWarning()
    {
        var main = new Template("Main", [Table("p_a")], [V("v_a", "p_a"), V("v_a2", "p_a")]);
        DeployAs280(main);
        var before = new[] { IdOf("v_a"), IdOf("v_a2") };
        Assert.That(before, Has.None.Null, "setup");
        Assert.That(TemplateTags("v_a"), Is.Empty, "setup: 2.8.0 records no template");
        Grant("v_a");
        Grant("v_a2");

        Deploy(main);

        AssertUntouched("the first deploy after 2.8.0", ("v_a", before[0], "Main"), ("v_a2", before[1], "Main"));
        Assert.That(Warnings("ndexed view"), Is.Empty);
    }

    [Test]
    public void TwoTemplatesFrom280_WarnOfTheOthersViewOnce_AndNotOnTheNextDeploy()
    {
        var main = new Template("Main", [Table("p_a")], [V("v_a", "p_a")]);
        var report = new Template("Report", [Table("p_b")], [V("v_b", "p_b")]);
        DeployAs280(main, report);
        Assert.That(IdOf("v_a"), Is.Null, "setup: 2.8.0 leaves the last template's views only");
        var b = IdOf("v_b");
        Grant("v_b");

        Deploy(main, report);
        Assert.Multiple(() =>
        {
            Assert.That(Warnings(Table("v_b")), Has.Count.EqualTo(1), "Main's step meets Report's view before Report has recorded it");
            Assert.That(IdOf("v_a"), Is.Not.Null, "Main's view is back, and Report left it");
        });
        AssertUntouched("the first deploy after 2.8.0", ("v_b", b, "Report"));

        Deploy(main, report);
        Assert.That(Warnings("ndexed view"), Is.Empty, "every view now has its template, so a later deploy has nothing to say");
    }

    [Test]
    public void AViewFrom280ThatNoTemplateDeclares_IsKept_AndNamedOnEveryDeploy()
    {
        DeployAs280(new Template("Main", [Table("p_a")], [V("v_a", "p_a"), V("v_old", "p_a")]));
        var old = IdOf("v_old");
        var main = new Template("Main", [Table("p_a")], [V("v_a", "p_a")]);

        foreach (var deploy in new[] { "first", "second" })
        {
            Deploy(main);
            var warnings = Warnings(Table("v_old"));
            Assert.Multiple(() =>
            {
                Assert.That(IdOf("v_old"), Is.EqualTo(old), $"{deploy} deploy: kept");
                Assert.That(warnings, Has.Count.EqualTo(1), $"{deploy} deploy: one line");
                Assert.That(warnings.SingleOrDefault(), Does.Contain("not removed").And.Contain($"DROP VIEW [dbo].[{Table("v_old")}]"));
            });
        }
    }

    [Test]
    public void AViewMovedToAnEarlierTemplate_IsTakenOver_WithoutARebuild()
    {
        var tables = new[] { Table("p_a"), Table("p_b") };
        Deploy(new Template("Main", tables, [V("v_a", "p_a")]), new Template("Report", [], [V("v_b", "p_b"), V("v_moved", "p_b")]));
        var (moved, b) = (IdOf("v_moved"), IdOf("v_b"));
        Assert.That(moved, Is.Not.Null, "setup");
        Grant("v_moved");

        var after = new[] { new Template("Main", tables, [V("v_a", "p_a"), V("v_moved", "p_b")]), new Template("Report", [], [V("v_b", "p_b")]) };
        Deploy(after);
        AssertUntouched("the deploy that moves it", ("v_moved", moved, "Main"));
        Deploy(after);
        AssertUntouched("the next deploy", ("v_moved", moved, "Main"));
        Assert.That(IdOf("v_b"), Is.EqualTo(b));
    }

    // The template it left runs first: it dropped the view, with its permissions, and the later template built it again.
    [Test]
    public void AViewMovedToALaterTemplate_IsTakenOver_WithoutARebuild()
    {
        var tables = new[] { Table("p_a"), Table("p_b") };
        Deploy(new Template("Main", tables, [V("v_a", "p_a"), V("v_moved", "p_b")]), new Template("Report", [], [V("v_b", "p_b")]));
        var moved = IdOf("v_moved");
        Assert.That(moved, Is.Not.Null, "setup");
        Grant("v_moved");

        var after = new[] { new Template("Main", tables, [V("v_a", "p_a")]), new Template("Report", [], [V("v_b", "p_b"), V("v_moved", "p_b")]) };
        Deploy(["Main"], after);
        AssertUntouched("a run limited to the template it left", ("v_moved", moved, "Main"));
        Deploy(after);
        AssertUntouched("the deploy that moves it", ("v_moved", moved, "Report"));
        Deploy(after);
        AssertUntouched("the next deploy", ("v_moved", moved, "Report"));
    }

    [Test]
    public void ARebuiltView_CarriesItsTemplateOnce_AndKeepsItsPermissionsAndOtherProperties()
    {
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a")]));
        var before = IdOf("v_a");
        Grant("v_a");
        Exec(_db, $"EXEC sp_addextendedproperty 'Owner', 'sales', 'SCHEMA', 'dbo', 'VIEW', '{Table("v_a")}'");

        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a", " WHERE [id] > 0")]));

        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_a"), Is.Not.Null.And.Not.EqualTo(before), "a changed definition rebuilds the view; without that the rest is vacuous");
            Assert.That(TemplateTags("v_a"), Is.EqualTo(new[] { "Main" }));
            Assert.That(CanRead("v_a"), Is.True, "the grant is put back");
            Assert.That(Scalar($"SELECT CONVERT(NVARCHAR(50), value) FROM sys.extended_properties WHERE class = 1 AND minor_id = 0 AND major_id = OBJECT_ID('dbo.{Table("v_a")}') AND name = 'Owner'"), Is.EqualTo("sales"));
        });
    }

    // A view rebuilt by the template it moved to: what the rebuild carries over must not bring the old template back.
    [Test]
    public void AViewMovedAndChangedInOneDeploy_CarriesTheNewTemplateOnly()
    {
        var tables = new[] { Table("p_a") };
        Deploy(new Template("Main", tables, [V("v_a", "p_a")]), new Template("Report", [], [V("v_b", "p_a"), V("v_moved", "p_a")]));
        var before = IdOf("v_moved");
        Grant("v_moved");

        Deploy(new Template("Main", tables, [V("v_a", "p_a"), V("v_moved", "p_a", " WHERE [id] > 0")]), new Template("Report", [], [V("v_b", "p_a")]));

        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_moved"), Is.Not.Null.And.Not.EqualTo(before), "rebuilt by Main, and not dropped by Report");
            Assert.That(TemplateTags("v_moved"), Is.EqualTo(new[] { "Main" }));
            Assert.That(CanRead("v_moved"), Is.True);
        });
    }

    // #840: under the environment's PreventDrop, a view the template no longer declares (while it declares another) and an
    // index removed from a view it still declares are kept, and the deployment summary lists both.
    [Test]
    public void UnderPreventDrop_ARemovedViewAndARemovedViewIndex_AreKept_AndListed()
    {
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a") with { SecondIndex = true }, V("v_gone", "p_a")]));
        Assert.That(IdOf("v_gone"), Is.Not.Null, "setup");
        Assert.That(HasIndex("v_a", $"IX_{Table("v_a")}_n"), Is.True, "setup");

        _preventDrop = true;
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a")]));

        _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
        var manifest = WouldDropNames();
        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_gone"), Is.Not.Null, "PreventDrop keeps a view its template no longer declares");
            Assert.That(HasIndex("v_gone", $"CIX_{Table("v_gone")}"), Is.True, "and keeps it indexed");
            Assert.That(HasIndex("v_a", $"IX_{Table("v_a")}_n"), Is.True, "PreventDrop keeps an index removed from a declared view");
            Assert.That(manifest, Has.Some.Contains(Table("v_gone")), $"the summary lists the kept view: [{string.Join(", ", manifest)}]");
            Assert.That(manifest, Has.Some.Contains($"IX_{Table("v_a")}_n"), $"the summary lists the kept index: [{string.Join(", ", manifest)}]");
        });
    }

    // #841: a SchemaShears patch sets DropViewsRemovedFromProduct and DropIndexesRemovedFromProduct false in its
    // Product.json, so a view it does not carry, and an index removed from a view it does, stay.
    [Test]
    public void WithTheProductsViewAndIndexDropsOff_ARemovedViewAndARemovedViewIndex_AreKept()
    {
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a") with { SecondIndex = true }, V("v_gone", "p_a")]));
        Assert.That(IdOf("v_gone"), Is.Not.Null, "setup");

        _productFlags = "\"DropViewsRemovedFromProduct\": false, \"DropIndexesRemovedFromProduct\": false, ";
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a")]));

        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_gone"), Is.Not.Null, "DropViewsRemovedFromProduct false keeps a view its template no longer declares");
            Assert.That(HasIndex("v_gone", $"CIX_{Table("v_gone")}"), Is.True, "and keeps it indexed");
            Assert.That(HasIndex("v_a", $"IX_{Table("v_a")}_n"), Is.True, "DropIndexesRemovedFromProduct false keeps an index removed from a declared view");
        });

        _productFlags = "";
        Deploy(new Template("Main", [Table("p_a")], [V("v_a", "p_a")]));
        Assert.Multiple(() =>
        {
            Assert.That(IdOf("v_gone"), Is.Null, "with the flags back to their default, the view goes");
            Assert.That(HasIndex("v_a", $"IX_{Table("v_a")}_n"), Is.False, "and so does the index");
        });
    }

    private bool HasIndex(string view, string index) => Convert.ToInt32(Scalar(
        $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.{Table(view)}') AND name = N'{index}'")) == 1;

    private static string[] WouldDropNames()
    {
        var root = JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));
        return (root["preventDrop"]?["wouldDrop"] as JArray)?.Select(e => e["objectName"]!.Value<string>()!).ToArray() ?? [];
    }

    private void AssertUntouched(string after, params (string View, object? Id, string Template)[] views) => Assert.Multiple(() =>
    {
        foreach (var (view, id, template) in views)
        {
            Assert.That(IdOf(view), Is.EqualTo(id), $"{view} is the same object after {after}");
            Assert.That(CanRead(view), Is.True, $"{view} keeps its grant after {after}");
            Assert.That(TemplateTags(view), Is.EqualTo(new[] { template }), $"{view} carries its template after {after}");
        }
    });

    private void Grant(string view) => Exec(_db, $"GRANT SELECT ON [dbo].[{Table(view)}] TO [{Reader}]");

    private bool CanRead(string view) => Convert.ToInt32(Scalar(
        $"SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('dbo.{Table(view)}') AND grantee_principal_id = DATABASE_PRINCIPAL_ID('{Reader}')")) == 1;

    // The view's object_id when it exists and is indexed.
    private object? IdOf(string view, string schema = "dbo") => Scalar(
        $"SELECT object_id FROM sys.views WHERE object_id = OBJECT_ID('{schema}.{Table(view)}') AND OBJECTPROPERTY(object_id, 'IsIndexed') = 1");

    private List<string> TemplateTags(string view)
    {
        var tags = new List<string>();
        using var conn = Open(_db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT CONVERT(NVARCHAR(256), value) FROM sys.extended_properties WHERE class = 1 AND minor_id = 0 AND major_id = OBJECT_ID('dbo.{Table(view)}') AND name = 'SchemaSmith_Template'";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) tags.Add(reader.GetString(0));
        return tags;
    }

    private List<string> Warnings(string naming) => _progressLog.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(ILog.Warn)).Select(c => c.GetArguments()[0]?.ToString() ?? "")
        .Where(m => m.Contains(naming)).ToList();

    // The tables come from this version, and the views from 2.8.0's own IndexedViewQuench, one call per template as 2.8.0 made them.
    private void DeployAs280(params Template[] layout)
    {
        Deploy(layout.Select(t => t with { Views = [] }).ToArray());
        var script = File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderRelease", "2.8.0", "SqlServer.sql"), Encoding.UTF8).Replace("\r\n", "\n");
        var start = script.IndexOf("CREATE PROCEDURE [SchemaSmith].[IndexedViewQuench]\n", StringComparison.Ordinal);
        var released = script[start..script.IndexOf("\nGO\n", start, StringComparison.Ordinal)].Replace("[IndexedViewQuench]", "[IndexedViewQuench280]");
        Exec(_db, "IF OBJECT_ID('SchemaSmith.IndexedViewQuench280') IS NOT NULL DROP PROCEDURE SchemaSmith.IndexedViewQuench280");
        Exec(_db, released);
        foreach (var template in layout)
            Exec(_db, $"EXEC SchemaSmith.IndexedViewQuench280 @ProductName = '{Product}', @IndexedViewSchema = N'[{string.Join(",", template.Views.Select(v => ViewJson(v, false))).Replace("'", "''")}]', @TemplateName = N'{template.Name}', @SchemaName = N''");
        Exec(_db, "DROP PROCEDURE SchemaSmith.IndexedViewQuench280");
    }

    private void Deploy(params Template[] layout) => Deploy([], layout);

    private void Deploy(string[] only, params Template[] layout)
    {
        var package = WritePackage(layout);
        lock (FactoryContainer.SharedLockObject)
        {
            _progressLog.ClearReceivedCalls();
            _errorLog.ClearReceivedCalls();
            _environment.ClearReceivedCalls();
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(Product);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            FixtureSetup.ApplyTargetConfig(config);
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            TemplateTargetsTestSupport.ClearTemplateTargets(config);
            for (var i = 0; i < only.Length; i++) config[$"Target:Templates:{i}"] = only[i];
            var savedEncoding = config["Target:CompatEncoding"];
            config["Target:CompatEncoding"] = encoding;
            config["PreventDrop"] = _preventDrop ? "true" : string.Empty;
            config["SchemaPackagePath"] = package;
            try
            {
                Program.Main([]);
                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
            }
            finally
            {
                TemplateTargetsTestSupport.ClearTargetFilters(config);
                config["Target:CompatEncoding"] = savedEncoding;
                config["PreventDrop"] = string.Empty;
                config["SchemaPackagePath"] = string.Empty;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    private string WritePackage(Template[] layout)
    {
        var package = Path.Join(_root, _token);
        if (Directory.Exists(package)) Directory.Delete(package, true);
        foreach (var template in layout)
        {
            var folder = Path.Join(package, "Templates", template.Name);
            Directory.CreateDirectory(Path.Join(folder, "Tables"));
            Directory.CreateDirectory(Path.Join(folder, "Indexed Views"));
            var schemas = template.PerSchema ? $", \"SchemaIdentificationScript\": \"SELECT '{Tenant}'\"" : "";
            File.WriteAllText(Path.Join(folder, "Template.json"),
                $$"""{ "Name": "{{template.Name}}", "DatabaseIdentificationScript": "SELECT '{{_db}}'"{{schemas}}, "ScriptFolders": [] }""");
            foreach (var table in template.Tables) File.WriteAllText(Path.Join(folder, "Tables", $"{table}.json"), TableJson(table, template.PerSchema));
            foreach (var view in template.Views) File.WriteAllText(Path.Join(folder, "Indexed Views", $"{view.Name}.json"), ViewJson(view, template.PerSchema));
        }
        File.WriteAllText(Path.Join(package, "Product.json"),
            $$"""
            { "Name": "{{Product}}", "Platform": "MSSQL", "ValidationScript": "SELECT 1", {{_productFlags}}
              "TemplateOrder": [{{string.Join(", ", layout.Select(t => $"\"{t.Name}\""))}}], "ScriptFolders": [] }
            """);
        return package;
    }

    private static string SchemaOf(bool perSchema) => perSchema ? "" : "\"Schema\": \"[dbo]\", ";

    private static string TableJson(string table, bool perSchema) => $$"""
        { {{SchemaOf(perSchema)}}"Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[code]", "DataType": "NVARCHAR(50)", "Nullable": false } ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;

    private static string ViewJson(View view, bool perSchema) => $$"""
        { {{SchemaOf(perSchema)}}"Name": "[{{view.Name}}]",
          "Definition": "SELECT [code], COUNT_BIG(*) AS [n] FROM [{{(perSchema ? "{{SchemaName}}" : "dbo")}}].[{{view.Table}}]{{view.Filter}} GROUP BY [code]",
          "Indexes": [ { "Name": "[CIX_{{view.Name}}]", "Unique": true, "Clustered": true, "IndexColumns": "[code]" }{{(view.SecondIndex ? $", {{ \"Name\": \"[IX_{view.Name}_n]\", \"IndexColumns\": \"[n]\" }}" : "")}} ] }
        """;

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
        TransientRetry.Run(() => cmd.ExecuteNonQuery());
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
