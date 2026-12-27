// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Schema.Domain;
using Schema.Isolators;
using Schema.UnitTests.Isolators;
using Schema.Utility;

namespace SchemaTongs.UnitTests;

/// <summary>
/// #936: on Linux an extraction into a package with a <c>tables/</c> folder wrote a second one, <c>Tables/</c>, and the package then
/// held each table twice. The disk here keeps case apart on every OS, and refuses every write.
/// </summary>
[TestFixture]
[NonParallelizable]
public class FoldersInAnotherCaseTests
{
    private const string Template = """{ "Name": "Main", "ScriptFolders": [ { "FolderPath": "Code/Views", "QuenchSlot": "Objects", "ObjectType": "Views" } ] }""";
    private const string Table = """{ "Schema": "public", "Name": "a", "Columns": [ { "Name": "id", "DataType": "integer" } ] }""";
    private CaseSensitiveDisk _disk;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
        _disk = new CaseSensitiveDisk();
        FactoryContainer.Register<IDirectory>(_disk);
        FactoryContainer.Register<IFile>(_disk);
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void Package(string product = "Product.json", string main = "Templates/Main", string template = "Template.json", string folder = "Tables/public.a.json") =>
        _disk.With($"/pkg/{product}", """{ "Name": "P", "Platform": "PostgreSQL", "TemplateOrder": [ "Main" ] }""")
            .With($"/pkg/{main}/{template}", Template)
            .With($"/pkg/{main}/{folder}", Table);

    private static System.Exception Extract(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string>
        {
            ["Source:Platform"] = "PostgreSQL", ["Source:Server"] = "localhost", ["Source:Database"] = "db", ["Product:Path"] = "/pkg", ["Product:Name"] = "P", ["Template:Name"] = "Main"
        };
        foreach (var (key, value) in settings) values[key] = value;
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        return Assert.Catch(() => new SchemaTongs(Platform.PostgreSQL).CastTemplate());
    }

    [TestCase("Templates/Main", "Template.json", "tables/public.a.json", "'Templates/Main/tables' to 'Templates/Main/Tables'")]
    [TestCase("Templates/Main", "Template.json", "code/Views/v.sql", "'Templates/Main/code' to 'Templates/Main/Code'")]
    [TestCase("Templates/Main", "Template.json", "materialized views/v.json", "'Templates/Main/materialized views' to 'Templates/Main/Materialized Views'")]
    [TestCase("templates/Main", "Template.json", "Tables/public.a.json", "'templates' to 'Templates'")]
    [TestCase("Templates/main", "Template.json", "Tables/public.a.json", "'Templates/main' to 'Templates/Main'")]
    [TestCase("Templates/Main", "template.json", "Tables/public.a.json", "'Templates/Main/template.json' to 'Templates/Main/Template.json'")]
    public void AFolderInAnotherCase_StopsTheRunBeforeItWrites_AndIsNamed(string main, string template, string folder, string named)
    {
        Package(main: main, template: template, folder: folder);

        var stopped = Extract();

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.InstanceOf<RunFailedException>());
            Assert.That(stopped.Message, Does.StartWith("Stopped before writing anything").And.Contain(named));
        });
    }

    [Test]
    public void EveryFolderIsNamedAtOnce_AlsoBesideOneOfTheRightCase_AndInsideOneOfAnotherCase()
    {
        Package(product: "product.json", main: "templates/Main", folder: "tables/public.a.json");
        _disk.With("/pkg/Templates/Main/Tables/public.b.json", Table);

        Assert.That(Extract().Message, Does.Contain("'product.json' to 'Product.json'")
            .And.Contain("'templates' into 'Templates'")
            .And.Contain("'templates/Main/tables' into 'Templates/Main/Tables'"));
    }

    // The write is the first thing the disk refuses, so a run that gets that far was not stopped.
    [Test]
    public void AnOrdinaryPackage_AndAFolderTheRunDoesNotWrite_AreNotRefused()
    {
        Package();
        _disk.With("/pkg/Templates/Main/notes/a.txt").With("/pkg/Templates/Main/Notes/a.txt");
        Assert.That(Extract(), Is.InstanceOf<System.NotSupportedException>(), "an ordinary package");

        _disk.With("/pkg/Templates/Main/tables/public.a.json", Table);
        Assert.That(Extract(("ShouldCast:Tables", "false")), Is.InstanceOf<System.NotSupportedException>(), "no table is extracted");
    }

    [Test]
    public void AFolderThatOnlyAnotherCaseOfItselfNames_IsTheDisksOwn_WhereCaseIsIgnored()
    {
        var folder = System.IO.Path.Join(System.IO.Path.GetTempPath(), $"TongsCase_{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(System.IO.Path.Join(folder, "Templates", "Main", "tables"));
        FactoryContainer.Clear();
        try
        {
            var found = PackageFiles.OtherSpellings(folder, ["Templates/Main/Tables"], []);
            Assert.That(found, FileSystemCase.IsIgnoredIn(folder) ? Is.Empty : Has.Count.EqualTo(1));
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    }
}
