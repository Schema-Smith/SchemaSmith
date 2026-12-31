// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.UnitTests.Isolators;
using Schema.Utility;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Domain;

/// <summary>
/// A misnamed folder, such as Event/ for Events/, was read by nothing and named by nothing: with the drop settings on, what
/// it declares was dropped as removed. A pipeline that stops on warnings must not stop on a folder that is kept on purpose.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UnreadFoldersTests
{
    private const string Main = "/pkg/Templates/Main";
    private CaseSensitiveDisk _disk;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void Package(Platform platform, string template = """{ "Name": "Main" }""", string productTokens = "{}")
    {
        _disk = new CaseSensitiveDisk();
        FactoryContainer.Register<IDirectory>(_disk);
        FactoryContainer.Register<IFile>(_disk);
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["SchemaPackagePath"] = "/pkg" }).Build());
        _disk.With("/pkg/Product.json", $$"""{ "Name": "P", "Platform": "{{platform}}", "TemplateOrder": [ "Main" ], "ScriptTokens": {{productTokens}} }""")
            .With($"{Main}/Template.json", template);
    }

    private static List<LoadNotice> Unread() => Template.Load("Main", Product.Load()).SpellingNotices;

    [TestCase(Platform.MySQL, "Event", "Events")]
    [TestCase(Platform.MariaDb, "Event", "Events")]
    [TestCase(Platform.MariaDb, "Sequence", "Sequences")]
    [TestCase(Platform.SqlServer, "Prodecures", "Procedures")]
    [TestCase(Platform.SqlServer, "IndexedViews", "Indexed Views")]
    [TestCase(Platform.PostgreSQL, "Table", "Tables")]
    [TestCase(Platform.PostgreSQL, "Materialised_Views", "Materialized Views")]
    public void AMisnamedFolder_IsAWarningThatNamesIt_AndTheNameItMeant(Platform platform, string folder, string meant)
    {
        Package(platform);
        _disk.With($"{Main}/{folder}/one.json").With($"{Main}/{folder}/sub/two.sql");

        var notice = Unread().Single();

        Assert.Multiple(() =>
        {
            Assert.That(notice.Code, Is.EqualTo("SS-FILE-NAME-005"));
            Assert.That(notice.NotApplied, Is.True, "a counted warning in the deploy's log");
            Assert.That(notice.Location.Replace('\\', '/'), Is.EqualTo($"{Main}/{folder}"));
            Assert.That(notice.Message, Does.StartWith($"Nothing reads the folder 'Templates/Main/{folder}', so the 2 .sql and .json file(s) in it are not deployed").And.Contain($"Did you mean '{meant}'?"));
        });
    }

    [Test]
    public void AFolderThatIsLikeNoOther_IsNamedWithoutAGuess()
    {
        Package(Platform.SqlServer);
        _disk.With($"{Main}/Jobs/nightly.sql");
        Assert.That(Unread().Single().Message, Does.Contain("'Templates/Main/Jobs'").And.Contain("Declare it in the template's ScriptFolders").And.Not.Contain("Did you mean"));
    }

    [Test]
    public void AFolderBesideADeclaredOneBelowTheTop_IsNamed()
    {
        Package(Platform.PostgreSQL, """{ "Name": "Main", "ScriptFolders": [ { "FolderPath": "MigrationScripts/Before", "QuenchSlot": "Before" }, { "FolderPath": "MigrationScripts/After", "QuenchSlot": "After" } ] }""");
        _disk.With($"{Main}/MigrationScripts/Before/release 1/a.sql").With($"{Main}/MigrationScripts/Aftr/b.sql");
        Assert.That(Unread().Single().Message, Does.Contain("'Templates/Main/MigrationScripts/Aftr'").And.Contain("Did you mean 'After'?"));
    }

    [Test]
    public void Validate_ReportsIt_AsAWarning()
    {
        Package(Platform.MySQL);
        _disk.With($"{Main}/Event/nightly.json");
        var product = Product.Load();
        var findings = new TableFileNameCheck().Run(new ValidationContext(product, new List<Template> { Template.Load("Main", product) }, "/pkg")).ToList();
        Assert.That(findings.Select(f => $"{f.Severity} {f.Code}"), Is.EqualTo(new[] { "Warning SS-FILE-NAME-005" }));
    }

    // What people keep in a template on purpose.
    [TestCase("Tables/sales/orders/readme.sql", TestName = "KeptFolder_BelowTables")]
    [TestCase("Procedures/billing/old/p.sql", TestName = "KeptFolder_BelowAScriptFolder")]
    [TestCase("procedures/p.sql", TestName = "KeptFolder_InAnotherCase")]
    [TestCase("My Scripts/deep/p.sql", TestName = "KeptFolder_DeclaredInScriptFolders")]
    [TestCase("Views/v.sql", TestName = "KeptFolder_OfTheEngine_NotDeclared")]
    [TestCase("docs/examples/query.sql", TestName = "KeptFolder_Docs")]
    [TestCase("Documentation/model.json", TestName = "KeptFolder_Documentation")]
    [TestCase("images/model.png", TestName = "KeptFolder_WithNothingToDeploy")]
    [TestCase("notes/README.md", TestName = "KeptFolder_OfNotes")]
    [TestCase("exports/orders.tabledata", TestName = "KeptFolder_OfUnusedTableData")]
    [TestCase("data/other.json", TestName = "KeptFolder_WithTheContentOfADelivery")]
    [TestCase("eu/seed/orders.json", TestName = "KeptFolder_OfADeliveryWithAToken")]
    [TestCase("queries/roster.sql", TestName = "KeptFolder_WithATemplatesFileToken")]
    [TestCase("shared/note.sql", TestName = "KeptFolder_WithAProductsFileToken")]
    [TestCase("Logs/_OrphanCleanup_Tables.sql", TestName = "KeptFolder_Logs")]
    [TestCase(".json-schemas/tables.schema.json", TestName = "KeptFolder_JsonSchemas")]
    [TestCase(".vscode/settings.json", TestName = "KeptFolder_Hidden")]
    [TestCase("_archive/old.sql", TestName = "KeptFolder_Underscore")]
    public void AFolderKeptOnPurpose_IsNotNamed(string file)
    {
        const string table = """
            { "Schema": "dbo", "Name": "Orders", "Columns": [ { "Name": "Id", "DataType": "INT" } ],
              "DataDelivery": [ { "ContentFile": "data/orders.json", "MergeType": "Insert", "ShouldApplyExpression": "1 = 1" }, { "ContentFile": "{{Region}}/seed/orders.json", "MergeType": "None", "ShouldApplyExpression": "1 = 0" } ] }
            """;
        Package(Platform.SqlServer, """
            { "Name": "Main", "ScriptFolders": [ { "FolderPath": "My Scripts", "QuenchSlot": "Before" }, { "FolderPath": "Procedures", "QuenchSlot": "Objects" } ],
              "ScriptTokens": { "Roster": "<*QueryFile*>queries/roster.sql" } }
            """, """{ "Note": "<*File*>Templates/Main/shared/note.sql" }""");
        _disk.With($"{Main}/Tables/dbo.Orders.json", table).With($"{Main}/data/orders.json", "[]")
            .With($"{Main}/queries/roster.sql", "SELECT 1").With($"{Main}/shared/note.sql", "SELECT 1");
        if (file is not ("queries/roster.sql" or "shared/note.sql")) _disk.With($"{Main}/{file}", "{}");
        Assert.That(Unread().Where(n => n.Code == "SS-FILE-NAME-005").Select(n => n.Message), Is.Empty);
    }

    [Test]
    public void AScriptFolderThatIsTheTemplateItself_ReadsEverything()
    {
        Package(Platform.MySQL, """{ "Name": "Main", "ScriptFolders": [ { "FolderPath": ".", "QuenchSlot": "Before" } ] }""");
        _disk.With($"{Main}/anything/a.sql", "SELECT 1");
        Assert.That(Unread(), Is.Empty);
    }

    // The packages of this repository are the ones users copy from.
    [Test]
    public void NoPackageOfThisRepository_HasAnUnreadFolder()
    {
        var (unread, templates) = (new List<string>(), 0);
        foreach (var product in new[] { "Demos", "TestProducts" }.SelectMany(d => Directory.GetFiles(Path.Join(RepoSources.Root, d), "Product.json", SearchOption.AllDirectories)))
        {
            var platform = JObject.Parse(File.ReadAllText(product)).GetValue("Platform", StringComparison.OrdinalIgnoreCase)?.ToString();
            var folder = Path.Join(Path.GetDirectoryName(product), "Templates");
            if (!Enum.TryParse<Platform>(platform, true, out var engine) || !Directory.Exists(folder)) continue;
            // Read as text: loading every package in full takes a minute.
            foreach (var file in Directory.GetFiles(folder, "Template.json", SearchOption.AllDirectories))
            {
                var root = Path.GetDirectoryName(file)!;
                var text = File.ReadAllText(file);
                var contents = !Directory.Exists(Path.Join(root, "Tables")) ? [] : Directory.GetFiles(Path.Join(root, "Tables"), "*.json", SearchOption.AllDirectories)
                    .SelectMany(t => Regex.Matches(File.ReadAllText(t), "\"ContentFile\"\\s*:\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value));
                var template = new Template();
                template.ScriptFolders.AddRange(Regex.Matches(text, "\"FolderPath\"\\s*:\\s*\"([^\"]+)\"").Select(m => new TemplateFolder { FolderPath = m.Groups[1].Value }));
                if (template.ScriptFolders.Count == 0) template.ScriptFolders.AddRange(Template.GetDefaultTemplateFolders(engine));
                if (engine == Platform.SqlServer) template.ApplyLegacyFolderFallbacks(root);
                templates++;
                unread.AddRange(new UnreadFolders(engine, root, Path.GetFileName(root)).Notices(template.ScriptFolders.Select(f => f.FolderPath), contents).Select(n => $"{root}: {n.Message}"));
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(templates, Is.GreaterThan(100), "the packages were read");
            Assert.That(unread, Is.Empty, string.Join(Environment.NewLine, unread));
        });
    }
}
