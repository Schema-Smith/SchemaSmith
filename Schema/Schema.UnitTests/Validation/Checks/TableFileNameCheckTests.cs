// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

[TestFixture]
public class TableFileNameCheckTests
{
    private const string PackagePath = @"C:\pkg";
    private static readonly string TablesDir = Path.Join(PackagePath, "Templates", "Main", "Tables");

    private IFile _file;
    private IDirectory _directory;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _file = Substitute.For<IFile>();
        _directory = Substitute.For<IDirectory>();
        FactoryContainer.Register(_file);
        FactoryContainer.Register(_directory);
        _directory.Exists(PackagePath).Returns(true);
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private static ValidationContext Context(Platform platform = Platform.SqlServer) =>
        new(new Product { Name = "Acme", Platform = platform }, new List<Template>(), PackagePath);

    private static string TemplateFolder(string folder) => Path.Join(PackagePath, "Templates", "Main", folder);

    private void StubTableFiles(params (string path, string json)[] files)
    {
        foreach (var (path, json) in files)
        {
            _file.Exists(path).Returns(true);
            _file.ReadAllText(path).Returns(json);
        }
        _directory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(files.Select(f => f.path).ToArray());
    }

    private static string TableJson(string schema, string name, string variantName = "", string gate = "")
    {
        var parts = new List<string> { $"\"Name\":\"{name}\"" };
        if (!string.IsNullOrEmpty(schema)) parts.Add($"\"Schema\":\"{schema}\"");
        if (!string.IsNullOrEmpty(variantName)) parts.Add($"\"VariantName\":\"{variantName}\"");
        if (!string.IsNullOrEmpty(gate)) parts.Add($"\"ShouldApplyExpression\":\"{gate}\"");
        return "{" + string.Join(",", parts) + "}";
    }

    // Read from Template.json, so a schema template that failed to load still gets its file names right.
    private void StubSchemaTemplate()
    {
        var templateFile = Path.Join(PackagePath, "Templates", "Main", "Template.json");
        _file.Exists(templateFile).Returns(true);
        _file.ReadAllText(templateFile).Returns(@"{ ""Name"": ""Main"", ""SchemaIdentificationScript"": ""SELECT 'tenant_a'"" }");
    }

    [Test]
    public void SchemaTemplateVariant_InTildeFile_NoFinding()
    {
        StubSchemaTemplate();
        StubTableFiles((Path.Join(TablesDir, "Customers~v1.json"), TableJson("", "Customers", "v1", "1=1")));

        Assert.That(new TableFileNameCheck().Run(Context()), Is.Empty);
    }

    [Test]
    public void SchemaTemplateVariant_InBareFile_SuggestsTheTildeName()
    {
        StubSchemaTemplate();
        StubTableFiles((Path.Join(TablesDir, "Customers.json"), TableJson("", "Customers", "v1", "1=1")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-FILE-NAME-003" }));
        Assert.That(findings[0].Message, Does.Contain("'Customers~v1.json'"));
    }

    // A schema template's table may name its schema as the token (the docs' accepted form) or as any schema; either way
    // the loader refuses a dotted file name there, so the suggestion must never carry a schema segment.
    [TestCase("{{SchemaName}}", "", "Customers.json")]
    [TestCase("[{{SchemaName}}]", "", "Customers.json")]
    [TestCase("{{SchemaName}}", "v1", "Customers~v1.json")]
    public void SchemaTemplateTable_NamingItsSchema_IsCanonicalWithoutASchemaSegment(string schema, string variant, string canonical)
    {
        StubSchemaTemplate();
        StubTableFiles((Path.Join(TablesDir, canonical), TableJson(schema, "Customers", variant, variant == "" ? "" : "1=1")));

        Assert.That(new TableFileNameCheck().Run(Context()), Is.Empty);
    }

    [Test]
    public void SchemaTemplateTable_NamingItsSchema_InAWrongFile_SuggestsTheUndottedName()
    {
        StubSchemaTemplate();
        StubTableFiles((Path.Join(TablesDir, "Orders.json"), TableJson("{{SchemaName}}", "Customers")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-FILE-NAME-003" }));
        Assert.That(findings[0].Message, Does.Contain("canonical name 'Customers.json'"));
    }

    // Materialized views are refused with a schema segment in a schema template, like tables; a sequence may name another
    // schema there, so only the token itself is dropped from its name.
    [TestCase("Materialized Views", "{{SchemaName}}", "order_totals.json")]
    [TestCase("Materialized Views", "reporting", "order_totals.json")]
    [TestCase("Sequences", "{{SchemaName}}", "order_totals.json")]
    [TestCase("Sequences", "shared", "shared.order_totals.json")]
    public void SchemaTemplateModeledObject_IsNamedAsTheLoaderAccepts(string folder, string schema, string canonical)
    {
        StubSchemaTemplate();
        StubTableFiles((Path.Join(TemplateFolder(folder), canonical), TableJson(schema, "order_totals")));

        Assert.That(new TableFileNameCheck().Run(Context(Platform.PostgreSQL)), Is.Empty);
    }

    [Test]
    public void SchemaLessVariant_OutsideASchemaTemplate_KeepsTheDot()
    {
        StubTableFiles((Path.Join(TablesDir, "Orders.EU.json"), TableJson("", "Orders", "EU", "1=1")));

        Assert.That(new TableFileNameCheck().Run(Context(Platform.MySQL)), Is.Empty);
    }

    [Test]
    public void CanonicalName_NoFinding()
    {
        StubTableFiles((Path.Join(TablesDir, "dbo.Orders.json"), TableJson("dbo", "Orders")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void QuotedContentIdentifiers_CanonicalFile_NoFinding()
    {
        // Content loads quoted ([dbo], [Widget]); the canonical filename is the bare identifier.
        StubTableFiles((Path.Join(TablesDir, "dbo.Widget.json"), TableJson("[dbo]", "[Widget]")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void CanonicalVariantName_NoFinding()
    {
        StubTableFiles((Path.Join(TablesDir, "dbo.Orders.EU.json"), TableJson("dbo", "Orders", "EU", "region='EU'")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void NonCanonicalVariantFile_WarnsWithCanonicalName_NeverErrors()
    {
        StubTableFiles((Path.Join(TablesDir, "Orders-EU.json"), TableJson("dbo", "Orders", "EU", "region='EU'")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Count.EqualTo(1));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
        Assert.That(findings[0].Code, Is.EqualTo("SS-FILE-NAME-003"));
        Assert.That(findings[0].Message, Does.Contain("dbo.Orders.EU.json"));
    }

    [Test]
    public void NonTableJsonOutsideTablesFolder_Ignored()
    {
        StubTableFiles((Path.Join(PackagePath, "Templates", "Main", "TableData", "weird-name.json"), TableJson("dbo", "Orders")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty); // not under a Tables/ folder
    }

    // Declared (modeled) objects follow the same <schema>.<name>[.<VariantName>].json convention as tables.
    // They were outside this check entirely, so a renamed object file drifted from its content unreported --
    // and tooling resolves an object by its derived file name, so that drift let a second same-named
    // object be written beside the first.
    [TestCase("Enum Types")]
    [TestCase("Domain Types")]
    [TestCase("Sequences")]
    [TestCase("Materialized Views")]
    public void PostgreSqlModeledObject_NonCanonicalFile_Warns(string folder)
    {
        StubTableFiles((Path.Join(TemplateFolder(folder), "renamed.json"), TableJson("public", "order_status")));

        var findings = new TableFileNameCheck().Run(Context(Platform.PostgreSQL)).ToList();

        Assert.That(findings, Has.Count.EqualTo(1));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
        Assert.That(findings[0].Code, Is.EqualTo("SS-FILE-NAME-003"));
        Assert.That(findings[0].Message, Does.Contain("'renamed.json'").And.Contain("'public.order_status.json'"));
    }

    [Test]
    public void PostgreSqlModeledObject_CanonicalFile_NoFinding()
    {
        StubTableFiles(
            (Path.Join(TemplateFolder("Enum Types"), "public.order_status.json"), TableJson("public", "order_status")),
            (Path.Join(TemplateFolder("Enum Types"), "public.order_status.EU.json"), TableJson("public", "order_status", "EU", "region='EU'")),
            (Path.Join(TemplateFolder("Sequences"), "order_number.json"), TableJson("", "order_number")),
            (Path.Join(TemplateFolder("Sequences"), "Order_Number~2.json"), TableJson("", "Order_Number")));

        var findings = new TableFileNameCheck().Run(Context(Platform.PostgreSQL)).ToList();

        Assert.That(findings, Is.Empty);
    }

    // #968: SchemaTongs numbers the second of two tables whose names come to one file.
    [TestCase("a.b.c~2.json", true)]
    [TestCase("a.b~2.json", false)]
    public void ANumberedTableFile_IsItsTables(string file, bool canonical)
    {
        StubTableFiles((Path.Join(TemplateFolder("Tables"), file), TableJson("a.b", "c")));

        Assert.That(new TableFileNameCheck().Run(Context(Platform.PostgreSQL)), Has.Exactly(canonical ? 0 : 1).Items);
    }

    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void Event_IsNamedWithoutASchemaSegment(Platform platform)
    {
        StubTableFiles(
            (Path.Join(TemplateFolder("Events"), "nightly_cleanup.json"), TableJson("", "nightly_cleanup")),
            (Path.Join(TemplateFolder("Events"), "cleanup-old.json"), TableJson("", "purge_sessions")));

        var findings = new TableFileNameCheck().Run(Context(platform)).ToList();

        Assert.That(findings, Has.Count.EqualTo(1));
        Assert.That(findings[0].Message, Does.Contain("'purge_sessions.json'"));
    }

    [Test]
    public void SqlServerIndexedView_NonCanonicalFile_Warns()
    {
        StubTableFiles((Path.Join(TemplateFolder("Indexed Views"), "summary.json"), TableJson("[dbo]", "[vSummary]")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Count.EqualTo(1));
        Assert.That(findings[0].Message, Does.Contain("'dbo.vSummary.json'"));
    }

    // The loader only reads a modeled folder on its own engine, so a stray one elsewhere is not a declared
    // object and must not be linted as one.
    [Test]
    public void ModeledFolder_OnAnEngineThatDoesNotLoadIt_Ignored()
    {
        StubTableFiles((Path.Join(TemplateFolder("Events"), "renamed.json"), TableJson("", "nightly_cleanup")));

        var findings = new TableFileNameCheck().Run(Context(Platform.PostgreSQL)).ToList();

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public void MalformedModeledObjectFile_IsLeftToOtherChecks()
    {
        StubTableFiles((Path.Join(TemplateFolder("Enum Types"), "broken.json"), "{ not json"));

        Assert.That(new TableFileNameCheck().Run(Context(Platform.PostgreSQL)).ToList(), Is.Empty);
    }

    [TestCase("renamed.json", 1)]
    [TestCase("dbo.order_number.json", 0)]
    public void SqlServerSequence_WarnsOnlyOfANonCanonicalFile(string file, int expected)
    {
        StubTableFiles((Path.Join(TemplateFolder("Sequences"), file), TableJson("[dbo]", "[order_number]")));

        var findings = new TableFileNameCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Count.EqualTo(expected));
        if (expected > 0) Assert.That(findings[0].Message, Does.Contain("'dbo.order_number.json'"));
    }
}
