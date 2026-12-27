// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Domain;
using Schema.Isolators;
using Schema.UnitTests.Isolators;
using Schema.Utility;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Domain;

/// <summary>
/// #936: on Linux a folder or file spelled in another case than the loader looks for was skipped without a word, so its tables
/// were dropped as removed and its scripts never ran. The package now reads as it does on Windows and in a .zip.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PackageInAnotherCaseTests
{
    private const string Folders = """{ "Name": "Main", "ScriptFolders": [ { "FolderPath": "Migs", "QuenchSlot": "Before" } ], "ScriptTokens": { "Text": "<*File*>Texts/Note.txt" } }""";
    private CaseSensitiveDisk _disk;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
        _disk = new CaseSensitiveDisk();
        FactoryContainer.Register<IDirectory>(_disk);
        FactoryContainer.Register<IFile>(_disk);
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["SchemaPackagePath"] = "/pkg" }).Build());
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private static string TableJson(string name) => $$"""{ "Schema": "public", "Name": "{{name}}", "Columns": [ { "Name": "id", "DataType": "integer" } ] }""";

    private void Package(string product = "Product.json", string templates = "Templates", string template = "Template.json", string tables = "Tables", string migs = "Migs",
        string settings = "DatabaseSettings.json", string note = "Texts/Note.txt")
    {
        _disk.With($"/pkg/{product}", """{ "Name": "P", "Platform": "PostgreSQL", "TemplateOrder": [ "Main" ] }""")
            .With($"/pkg/{templates}/Main/{template}", Folders)
            .With($"/pkg/{templates}/Main/{tables}/public.a.json", TableJson("a"))
            .With($"/pkg/{templates}/Main/{migs}/one.sql", "SELECT '{{Text}}'")
            .With($"/pkg/{templates}/Main/{settings}", """{ "Settings": [ { "Kind": "Parameter", "Name": "work_mem", "Value": "8MB", "Fix": true, "OnDrift": "Warn" } ] }""")
            .With($"/pkg/{templates}/Main/{note}", "the note");
    }

    private static (Product Product, Template Template) Load()
    {
        var product = Product.Load();
        return (product, Template.Load("Main", product));
    }

    private static void AssertWhole(Template template) => Assert.Multiple(() =>
    {
        Assert.That(template.Tables.Select(t => t.Name), Is.EqualTo(new[] { "a" }));
        Assert.That(template.ScriptFolders.SelectMany(f => f.Scripts).Select(s => s.Batches.Single().Trim()), Is.EqualTo(new[] { "SELECT 'the note'" }));
        Assert.That(template.DatabaseSettings?.Settings, Has.Count.EqualTo(1));
    });

    private static string[] Messages(Product product, Template template) => product.SpellingNotices.Concat(template.SpellingNotices).Select(n => n.Message.Split(". Rename")[0]).ToArray();

    [Test]
    public void SpelledAsLookedFor_ReadsWhole_AndSaysNothing()
    {
        Package();
        var (product, template) = Load();
        AssertWhole(template);
        Assert.That(Messages(product, template), Is.Empty);
    }

    [TestCase("product.json", "Templates", "Template.json", "Tables", "Migs", "DatabaseSettings.json", "Texts/Note.txt", "The file 'product.json' is read as 'Product.json'")]
    [TestCase("Product.json", "templates", "Template.json", "Tables", "Migs", "DatabaseSettings.json", "Texts/Note.txt", "The folder 'templates' is read as 'Templates'")]
    [TestCase("Product.json", "Templates", "template.json", "Tables", "Migs", "DatabaseSettings.json", "Texts/Note.txt", "The file 'Templates/Main/template.json' is read as 'Templates/Main/Template.json'")]
    [TestCase("Product.json", "Templates", "Template.json", "tables", "Migs", "DatabaseSettings.json", "Texts/Note.txt", "The folder 'Templates/Main/tables' is read as 'Templates/Main/Tables'")]
    [TestCase("Product.json", "Templates", "Template.json", "Tables", "migs", "DatabaseSettings.json", "Texts/Note.txt", "The folder 'Templates/Main/migs' is read as 'Templates/Main/Migs'")]
    [TestCase("Product.json", "Templates", "Template.json", "Tables", "Migs", "databasesettings.json", "Texts/Note.txt", "The file 'Templates/Main/databasesettings.json' is read as 'Templates/Main/DatabaseSettings.json'")]
    [TestCase("Product.json", "Templates", "Template.json", "Tables", "Migs", "DatabaseSettings.json", "Texts/note.TXT", "The file 'Templates/Main/Texts/note.TXT' is read as 'Templates/Main/Texts/Note.txt'")]
    [TestCase("Product.json", "Templates", "Template.json", "Tables", "Migs", "DatabaseSettings.json", "texts/Note.txt", "The folder 'Templates/Main/texts' is read as 'Templates/Main/Texts'")]
    public void ANameInAnotherCase_IsReadAndNamed(string productFile, string templates, string templateFile, string tables, string migs, string settings, string note, string message)
    {
        Package(productFile, templates, templateFile, tables, migs, settings, note);
        var (product, template) = Load();
        AssertWhole(template);
        Assert.That(Messages(product, template), Is.EqualTo(new[] { message }));
    }

    [Test]
    public void TwoFoldersThatDifferOnlyInCase_AreBothRead()
    {
        Package();
        _disk.With("/pkg/Templates/Main/tables/public.b.json", TableJson("b")).With("/pkg/Templates/Main/migs/two.sql", "SELECT 2");
        var (product, template) = Load();
        Assert.Multiple(() =>
        {
            Assert.That(template.Tables.Select(t => t.Name), Is.EquivalentTo(new[] { "a", "b" }));
            Assert.That(template.ScriptFolders.SelectMany(f => f.Scripts).Select(s => s.Name), Is.EqualTo(new[] { "one.sql", "two.sql" }));
            Assert.That(Messages(product, template), Has.Length.EqualTo(2).And.Some.Contains("Main/tables'").And.Some.Contains("Main/migs'"));
        });
    }

    // Tables/product.json is the file of a table called product. Its folder was taken for the package, so tables/ was not read
    // and its tables were dropped as removed.
    [TestCase("product.json")]
    [TestCase("Product.json")]
    public void ATableCalledProduct_DoesNotHideTheOtherFolder(string file)
    {
        Package();
        _disk.With($"/pkg/Templates/Main/Tables/{file}", TableJson("product")).With("/pkg/Templates/Main/tables/public.b.json", TableJson("b"));
        Assert.That(Load().Template.Tables.Select(t => t.Name), Is.EquivalentTo(new[] { "a", "b", "product" }));
    }

    [Test]
    public void ScriptFoldersDeclaredApartOnlyInCase_KeepTheirOwnScripts_AndAreNotNamed()
    {
        Package();
        _disk.With("/pkg/Templates/Main/Template.json", """{ "Name": "Main", "ScriptFolders": [ { "FolderPath": "Migs", "QuenchSlot": "Before" }, { "FolderPath": "migs", "QuenchSlot": "After" } ], "ScriptTokens": { "Text": "x" } }""")
            .With("/pkg/Templates/Main/migs/two.sql", "SELECT 2");
        var (product, template) = Load();
        Assert.Multiple(() =>
        {
            Assert.That(template.ScriptFolders.Where(f => f.Scripts.Count > 0).Select(f => $"{f.FolderPath}/{f.Scripts.Single().Name}"), Is.EquivalentTo(new[] { "Migs/one.sql", "migs/two.sql" }));
            Assert.That(Messages(product, template), Is.Empty);
        });
    }

    [Test]
    public void TwoSettingsFilesThatDifferOnlyInCase_TheExactOneIsReadAndTheOtherNamed()
    {
        Package();
        _disk.With("/pkg/Templates/Main/databasesettings.json", """{ "Settings": [] }""");
        var (product, template) = Load();
        AssertWhole(template);
        Assert.That(Messages(product, template), Is.EqualTo(new[] { "The file 'Templates/Main/databasesettings.json' is not read, because 'Templates/Main/DatabaseSettings.json' is there too. Delete one of them." }));
        Assert.That(template.SpellingNotices.Single().NotApplied, Is.True, "a warning in the deploy's log");
    }

    // A folder above the package is another package's, or none.
    [Test]
    public void AFolderAboveThePackage_IsNotReadInAnotherCase()
    {
        _disk.With("/PKG/Product.json", """{ "Name": "Other", "Platform": "PostgreSQL" }""").With("/PKG/Tables/x.json").With("/pkg/Product.json", "{}");
        Assert.Multiple(() =>
        {
            Assert.That(ProductDirectoryWrapper.GetFromFactory().Exists("/pkg/Tables"), Is.False);
            Assert.That(ProductDirectoryWrapper.GetFromFactory().Exists("/Pkg/Tables"), Is.False);
            Assert.That(ProductFileWrapper.GetFromFactory().Exists("/pkg/Tables/x.json"), Is.False);
        });
    }

    [Test]
    public void AMissingFile_IsNamedAsItWasAskedFor()
    {
        _disk.With("/pkg/Product.json", "{}");
        Assert.That(() => ProductFileWrapper.GetFromFactory().ReadAllText("/pkg/None.sql"), Throws.TypeOf<FileNotFoundException>().With.Message.Contains("/pkg/None.sql"));
    }

    [Test]
    public void Validate_WarnsAboutEachOne()
    {
        Package(tables: "tables", product: "product.json");
        var (product, template) = Load();
        var findings = new TableFileNameCheck().Run(new ValidationContext(product, new List<Template> { template }, "/pkg")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(findings.Select(f => $"{f.Severity} {f.Code}"), Is.EqualTo(new[] { "Warning SS-FILE-NAME-004", "Warning SS-FILE-NAME-004" }));
            Assert.That(findings[1].Location.Replace('\\', '/'), Is.EqualTo("/pkg/Templates/Main/tables"));
        });
    }
}
