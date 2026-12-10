// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.UnitTests;

// An extraction writes Product.json, Template.json and the table files back after reading them. Read leniently, a key the
// type does not declare was dropped without a word; read as the base type, a SQL Server template lost its ServerToQuench.
// Each is now read as the deploy reads it, and a run that would lose something stops before it writes anything.
[TestFixture]
[NonParallelizable]
public class PackageFilesTests
{
    private string _product = "", _template = "";

    [SetUp]
    public void APackage()
    {
        FactoryContainer.Clear();
        _product = Path.Join(Path.GetTempPath(), $"PackageFiles_{Guid.NewGuid():N}");
        _template = Path.Join(_product, "Templates", "Main");
        Directory.CreateDirectory(Path.Join(_template, "Tables"));
    }

    [TearDown]
    public void RemoveIt()
    {
        if (Directory.Exists(_product)) Directory.Delete(_product, true);
        FactoryContainer.Clear();
    }

    private void Write(string relative, string json) => File.WriteAllText(Path.Join(_product, relative), json);

    private const string Product = """{ "$schema": "./.json-schemas/products.schema", "Name": "P", "TemplateOrder": [ "Main" ], "ScriptFolders": [] }""";
    private const string Template = """{ "$schema": "../../.json-schemas/templates.schema", "Name": "Main", "DatabaseIdentificationScript": "SELECT 1", "ScriptFolders": [] }""";

    // Keys a package keeps for its own use go under Extensions, at any level, and "$schema" points an editor at the schema:
    // the deploy reads both, so the check must not refuse them.
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void ExtensionsAtEveryLevel_AndSchema_AreNotRefused(Platform platform)
    {
        Write("Product.json", Product);
        Write("Templates/Main/Template.json", Template);
        Write("Templates/Main/Tables/t.json", """
            { "$schema": "../../../.json-schemas/tables.schema", "Name": "t",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false, "Extensions": { "DataClassification": "Internal", "OwningTeam": "billing" } } ],
              "Indexes": [ { "Name": "pk_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "id", "Extensions": { "OwningTeam": "billing" } } ],
              "Extensions": { "OwningTeam": "billing", "DataClassification": "Confidential" } }
            """);

        Assert.That(PackageFiles.Problems(_product, _template, platform, tables: true), Is.Empty);
    }

    [Test]
    public void EveryUnknownKey_InEveryFile_IsNamed_WithItsPathAndPosition()
    {
        Write("Product.json", """{ "Name": "P", "TemplateOrder": [ "Main" ], "Owner": "team-a" }""");
        Write("Templates/Main/Template.json", """{ "Name": "Main", "DatabaseIdentificationScript": "SELECT 1", "Owner": "team-a", "ScriptTokns": { "x": "y" } }""");
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Owner": "team-a", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "Note": "keep me" } ] }""");

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems.Select(p => p[(p.IndexOf(": ", StringComparison.Ordinal) + 2)..]), Is.EqualTo(new[]
        {
            "unexpected property 'Owner'. Path 'Owner', line 1, position 61.",
            "unexpected property 'Owner'. Path 'Owner', line 1, position 79.",
            "unexpected property 'ScriptTokns'. Path 'ScriptTokns', line 1, position 97.",
            "unexpected property 'Owner'. Path 'Owner', line 1, position 32.",
            "unexpected property 'Note'. Path 'Columns[0].Note', line 1, position 118.",
        }), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.StartWith(Path.Join(_product, "Product.json")));
        Assert.That(problems[4], Does.StartWith(Path.Join(_template, "Tables", "p.json")));
    }

    // A key under Extensions with the name of one refused elsewhere in the file is the package's own, and stays unnamed.
    [Test]
    public void AKeyUnderExtensions_IsNeverTakenForAnUnknownKeyOfTheSameName()
    {
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Extensions": { "Note": "ours" }, "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "Extensions": { "Note": "ours too" }, "Note": "refused" } ] }""");

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.EndWith("unexpected property 'Note'. Path 'Columns[0].Note', line 1, position 171."));
    }

    // A column, index, foreign key or check is read on its own, so the deploy's message gives the key's path from the item
    // ("Description", not "ForeignKeys[0].Description"). A key of that name the deploy accepts elsewhere in the file, earlier
    // in it, is never the one named.
    private const string ColumnLevel = """{ "Name": "p", "Indexes": [ { "Name": "ix", "Unique": true, "IndexColumns": "id" } ], "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "Unique": true } ] }""";
    private const string IndexLevel = """{ "Name": "p", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ], "Indexes": [ { "Name": "ix", "IndexColumns": "id", "DataType": "int" } ] }""";
    private const string ForeignKeyLevel = """{ "Name": "p", "OldName": "kept", "Description": "kept", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "OldName": "kept", "Description": "kept" } ], "Indexes": [ { "Name": "ix", "IndexColumns": "id", "Description": "kept" } ], "ForeignKeys": [ { "Name": "fk", "Columns": "id", "RelatedTable": "q", "RelatedColumns": "id", "OldName": "refused" } ] }""";
    private const string CheckLevel = """{ "Name": "p", "OldName": "kept", "Description": "kept", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "OldName": "kept", "Description": "kept" } ], "CheckConstraints": [ { "Name": "ck", "Expression": "id > 0", "OldName": "refused" } ] }""";

    [Test]
    public void AnUnknownKeyInAnItem_IsNamedThere_NotAtAValidKeyOfTheSameNameEarlierInTheFile(
        [Values(Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb)] Platform platform,
        [Values("column", "index", "foreign key", "check")] string level)
    {
        var (json, path) = level switch
        {
            "column" => (ColumnLevel, "Columns[0].Unique"),
            "index" => (IndexLevel, "Indexes[0].DataType"),
            "foreign key" => (ForeignKeyLevel, "ForeignKeys[0].OldName"),
            _ => (CheckLevel, "CheckConstraints[0].OldName"),
        };
        Write("Templates/Main/Tables/p.json", json);

        var problems = PackageFiles.Problems(_product, _template, platform, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.Contain($"Path '{path}', line 1, position "));
    }

    [Test]
    public void ATableFileThatCannotBeReadAtAll_IsNamed_WithHowToGoOn()
    {
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Columns": [ """);

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1));
        Assert.That(problems[0], Does.StartWith(Path.Join(_template, "Tables", "p.json") + " cannot be read: ")
            .And.EndWith("Correct it, or delete it to have the table extracted fresh."));
    }

    // The deploy reads table files from every folder under Tables, and an extraction writes one back where it found it.
    [Test]
    public void ATableFileInAFolderUnderTables_IsChecked_AsTheDeployReadsIt()
    {
        Directory.CreateDirectory(Path.Join(_template, "Tables", "billing"));
        Write("Templates/Main/Tables/billing/p.json", """{ "Name": "p", "Owner": "team-a" }""");

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.StartWith(Path.Join(_template, "Tables", "billing", "p.json") + ": unexpected property 'Owner'."));
    }

    // A value of the wrong type is not a key to move or remove: the file cannot be read as the deploy reads it.
    [Test]
    public void AValueOfTheWrongType_IsNamedAsAFileThatCannotBeRead()
    {
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": "maybe" } ] }""");

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.StartWith(Path.Join(_template, "Tables", "p.json") + " cannot be read: ")
            .And.Contain("maybe")
            .And.EndWith("Correct it, or delete it to have the table extracted fresh."));
    }

    [Test]
    public void AValueOfTheWrongType_IsPlacedAtItsLineInTheFile_NotInTheTextTheCheckRead()
    {
        Write("Templates/Main/Tables/p.json", string.Join("\n",
            "{",
            "  \"Name\": \"p\",",
            "  \"Columns\": [",
            "    { \"Name\": \"id\", \"DataType\": \"int\",",
            "      \"Nullable\": \"maybe\" }",
            "  ]",
            "}"));

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.Contain("Path 'Columns[0].Nullable', line 5, position 25.").And.Not.Contain("line 1,"));
    }

    [Test]
    public void AnUnknownKeyWithAnApostrophe_IsNamedWhole_AndTheKeyItBeginsWithIsLeftAlone()
    {
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false, "Name's": "refused" } ] }""");

        var problems = PackageFiles.Problems(_product, _template, Platform.MySQL, tables: true);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(Environment.NewLine, problems));
        Assert.That(problems[0], Does.Contain("unexpected property 'Name's'").And.Contain("Columns[0]['Name\\'s']"));
    }

    [Test]
    public void TableFiles_AreNotChecked_WhenTablesAreNotExtracted()
    {
        Write("Templates/Main/Tables/p.json", """{ "Name": "p", "Owner": "team-a" }""");

        Assert.That(PackageFiles.Problems(_product, _template, Platform.MySQL, tables: false), Is.Empty);
    }

    [Test]
    public void ASqlServerTemplatesServerToQuench_IsDeclared_NotRefused_AndReadBack()
    {
        Write("Templates/Main/Template.json", """{ "Name": "Main", "DatabaseIdentificationScript": "SELECT 1", "ServerToQuench": "Secondary", "ScriptFolders": [] }""");

        var template = PackageFiles.ReadTemplate(Path.Join(_template, "Template.json"), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(PackageFiles.Problems(_product, _template, Platform.SqlServer, tables: true), Is.Empty);
            Assert.That(template, Is.TypeOf<SqlServerTemplate>().With.Property(nameof(SqlServerTemplate.ServerToQuench)).EqualTo(ServerToQuench.Secondary));
        });
    }
}
