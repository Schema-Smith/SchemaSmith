// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Delivery;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.UnitTests.Delivery;

[TestFixture]
public class DataDeliveryConfiguratorImplTests
{
    // Explicitly-rooted base (not the drive-relative "C:" + "template" -> "C:template") so the
    // downstream Path.Join chain is unambiguous; the file system is mocked so the location is inert.
    private static readonly string TemplateRoot = Path.Join(Path.GetTempPath(), "ss_dd_configurator_template");
    private static readonly string TablesDir = Path.Join(TemplateRoot, "Tables");
    private static readonly string TableJsonPath = Path.Join(TablesDir, "dbo.TestTable.json");
    private static readonly string ContentFilePath = Path.Join(TemplateRoot, "Content", "dbo.TestTable.tabledata");

    private IFile _file;
    private IDirectory _directory;
    private List<string> _warnings;
    private List<string> _progress;

    [SetUp]
    public void SetUp()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            _file = Substitute.For<IFile>();
            _directory = Substitute.For<IDirectory>();
            FactoryContainer.Register(_file);
            FactoryContainer.Register(_directory);
        }

        _warnings = new List<string>();
        _progress = new List<string>();

        _directory.Exists(TablesDir).Returns(true);
        _file.Exists(TableJsonPath).Returns(true);
    }

    [TearDown]
    public void TearDown()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
        }
    }

    private DataDeliveryConfiguratorContext MakeContext() => new()
    {
        TemplateRootPath = TemplateRoot,
        Platform = "SqlServer",
        TableSchema = "dbo",
        TableName = "TestTable",
        ContentFilePath = ContentFilePath,
        DefaultMergeType = "Insert/Update",
        WarningLog = _warnings.Add,
        ProgressLog = _progress.Add
    };

    // The deploy reads every table file under Tables/, subfolders included, and knows a table by the name it declares, but the
    // configurator looked for two file names at the top level only, so these tables were reported as unreachable.
    [Test]
    public void FindTableJsonFile_FindsATableInASubfolderOrUnderAnotherFileName()
    {
        _file.Exists(TableJsonPath).Returns(false);
        var inSubfolder = Path.Join(TablesDir, "Sales", "dbo.TestTable.json");
        var otherName = Path.Join(TablesDir, "Reference", "test_table_v2.json");
        var unrelated = Path.Join(TablesDir, "dbo.Other.json");

        _directory.GetFiles(TablesDir, "*.json", SearchOption.AllDirectories).Returns([unrelated, inSubfolder]);
        Assert.That(DataDeliveryConfiguratorImpl.FindTableJsonFile(MakeContext()), Is.EqualTo(inSubfolder));

        _directory.GetFiles(TablesDir, "*.json", SearchOption.AllDirectories).Returns([unrelated, otherName]);
        _file.ReadAllText(unrelated).Returns("""{ "Schema": "[dbo]", "Name": "[Other]", "Columns": [] }""");
        _file.ReadAllText(otherName).Returns("""{ "Schema": "[dbo]", "Name": "[TestTable]", "Columns": [] }""");
        Assert.That(DataDeliveryConfiguratorImpl.FindTableJsonFile(MakeContext()), Is.EqualTo(otherName));
    }

    private string FileConfiguredFor(string platform, string schema, string name, params (string File, string Json)[] files)
    {
        _file.Exists(TableJsonPath).Returns(false);
        foreach (var (file, json) in files)
        {
            _file.Exists(Path.Join(TablesDir, file)).Returns(true);
            _file.ReadAllText(Path.Join(TablesDir, file)).Returns(json);
        }
        _directory.GetFiles(TablesDir, "*.json", SearchOption.AllDirectories).Returns(files.Select(f => Path.Join(TablesDir, f.File)).ToArray());
        string written = null;
        _file.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>())).Do(c => written = Path.GetFileName(c.ArgAt<string>(0)));
        var context = MakeContext();
        (context.Platform, context.TableSchema, context.TableName) = (platform, schema, name);
        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);
        return written;
    }

    // SchemaTongs writes public.orders to orders.json, and that name was looked for before sales.orders.json.
    [TestCase("PostgreSQL", """{ "Name": "orders" }""")]
    [TestCase("PostgreSQL", """{ "Schema": "public", "Name": "orders" }""")]
    [TestCase("SqlServer", """{ "Name": "[orders]" }""")]
    public void Configure_ATableOfTheSameNameInAnotherSchema_IsNotGivenTheDelivery(string platform, string otherTable)
    {
        Assert.That(FileConfiguredFor(platform, "sales", "orders", ("orders.json", otherTable), ("sales.orders.json", """{ "Schema": "sales", "Name": "orders" }""")),
            Is.EqualTo("sales.orders.json"));
    }

    [Test]
    public void Configure_WhereOnlyAnotherSchemasTableHasAFile_WarnsAndWritesNothing()
    {
        Assert.That(FileConfiguredFor("PostgreSQL", "sales", "orders", ("orders.json", """{ "Name": "orders" }""")), Is.Null);
        Assert.That(_warnings, Has.One.Contains("Table.json not found for sales.orders"));
    }

    [TestCase("orders", "orders.v2.json")]
    [TestCase("Orders", "orders.json")]
    public void Configure_PostgreSqlTablesApartOnlyInCase_EachGetTheirOwn(string name, string file)
    {
        Assert.That(FileConfiguredFor("PostgreSQL", "public", name, ("orders.json", """{ "Name": "Orders" }"""), ("orders.v2.json", """{ "Name": "orders" }""")),
            Is.EqualTo(file));
    }

    [Test]
    public void Configure_ASchemaTemplatesTable_DeclaresNoSchema()
    {
        var context = MakeContext();
        (context.TableSchema, context.SchemaTemplate) = ("tenant_a", true);
        var path = Path.Join(TablesDir, "TestTable.json");
        _file.Exists(path).Returns(true);
        _file.ReadAllText(path).Returns("""{ "Name": "[TestTable]" }""");

        Assert.That(DataDeliveryConfiguratorImpl.FindTableJsonFile(context), Is.EqualTo(path));
    }

    [TestCase("SqlServer", """{ "Schema": "[DBO]", "Name": "[Orders]" }""")]
    [TestCase("SqlServer", """{ "Schema": "{{Owner}}", "Name": "[orders]" }""")]
    [TestCase("MySQL", """{ "Name": "`orders`" }""")]
    public void Configure_AFileThatMayBeTheTables_IsStillFound(string platform, string json)
    {
        Assert.That(FileConfiguredFor(platform, "dbo", "orders", ("orders.json", json)), Is.EqualTo("orders.json"));
    }

    [Test]
    public void Configure_WhenDataDeliveryAbsent_CreatesSingleObject()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": []
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            s.ContainsIgnoringCase("\"DataDelivery\": {") &&
            s.ContainsIgnoringCase("\"MergeType\": \"Insert/Update\"")));
    }

    [Test]
    public void Configure_XmlContentEncoding_StampsIt()
    {
        _file.ReadAllText(TableJsonPath).Returns("""
            { "Schema": "dbo", "Name": "TestTable", "Columns": [] }
            """);
        var context = MakeContext();
        context.ContentEncoding = "Xml";

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            s.ContainsIgnoringCase("\"ContentEncoding\": \"Xml\"")));
    }

    [Test]
    public void Configure_ExtractionTimeZone_IsRecorded_AndAbsentRemovesIt()
    {
        _file.ReadAllText(TableJsonPath).Returns("""
            { "Name": "TestTable", "Columns": [], "DataDelivery": { "ContentFile": "x", "TimeZone": "+05:00" } }
            """);
        var context = MakeContext();
        context.TimeZone = "+00:00";
        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);
        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s => s.Contains("\"TimeZone\": \"+00:00\"")));

        _file.ClearReceivedCalls();
        context.TimeZone = null;
        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);
        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s => !s.Contains("TimeZone")));
    }

    // B23: the extracted column list is recorded so a column NULL in every row is still delivered.
    [Test]
    public void Configure_ExtractedColumns_AreRecorded_AndAbsentRemovesThem()
    {
        _file.ReadAllText(TableJsonPath).Returns("""
            { "Name": "TestTable", "Columns": [], "DataDelivery": { "ContentFile": "x", "Columns": "old" } }
            """);
        var context = MakeContext();
        context.Columns = "Id,Note";
        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);
        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s => s.Contains("\"Columns\": \"Id,Note\"")));

        _file.ClearReceivedCalls();
        context.Columns = null;
        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);
        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s => !s.Contains("\"Columns\": \"")));
    }

    [Test]
    public void Configure_JsonContentEncoding_DoesNotStampIt()
    {
        // JSON is the default encoding, so no redundant "ContentEncoding": "Json" is written.
        _file.ReadAllText(TableJsonPath).Returns("""
            { "Schema": "dbo", "Name": "TestTable", "Columns": [] }
            """);
        var context = MakeContext();
        context.ContentEncoding = "Json";

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            !s.ContainsIgnoringCase("ContentEncoding")));
    }

    [Test]
    public void Configure_WhenDataDeliveryIsObject_UpdatesInPlace()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": {
                "ContentFile": "Content/dbo.TestTable.tabledata",
                "MergeType": "Insert"
              }
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            s.ContainsIgnoringCase("\"MergeType\": \"Insert/Update\"") &&
            !s.ContainsIgnoringCase("\"DataDelivery\": [")));
    }

    [Test]
    public void Configure_ContentFileInAnotherCase_IsRecorded_AndAMergeTypeInAnotherCaseIsNotAChange()
    {
        _file.ReadAllText(TableJsonPath).Returns("""
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": {
                "ContentFile": "content/dbo.testtable.tabledata",
                "MergeType": "insert/update"
              }
            }
            """);

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            s.Contains("\"ContentFile\": \"Content/dbo.TestTable.tabledata\"") && s.Contains("\"MergeType\": \"insert/update\"")));
    }

    [Test]
    public void Configure_WhenDataDeliveryIsArray_LeavesArrayIntactAndWarns()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.prod.tabledata",
                  "MergeType": "Insert/Update",
                  "ShouldApplyExpression": "Target.Environment == 'Prod'",
                  "VariantName": "Prod"
                },
                {
                  "ContentFile": "Content/dbo.TestTable.dev.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Environment == 'Dev'",
                  "VariantName": "Dev"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        _file.DidNotReceiveWithAnyArgs().WriteAllText(default, default);
        Assert.That(_warnings, Has.Some.Contains("array"));
    }

    [Test]
    public void Configure_ArrayWithMatchingVariant_ReconcilesThatElement_PreservesGateAndOtherVariants()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.eu.stale.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU'",
                  "VariantName": "EU"
                },
                {
                  "ContentFile": "Content/dbo.TestTable.us.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'US'",
                  "VariantName": "US"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var context = MakeContext();
        context.VariantName = "EU";

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.Received(1).WriteAllText(TableJsonPath, Arg.Is<string>(s =>
            s.ContainsIgnoringCase("\"ContentFile\": \"Content/dbo.TestTable.tabledata\"") &&
            s.ContainsIgnoringCase("\"MergeType\": \"Insert/Update\"") &&
            s.ContainsIgnoringCase("\"ShouldApplyExpression\": \"Target.Region == 'EU'\"") &&
            s.ContainsIgnoringCase("\"VariantName\": \"EU\"") &&
            s.ContainsIgnoringCase("\"ContentFile\": \"Content/dbo.TestTable.us.tabledata\"") &&
            s.ContainsIgnoringCase("\"ShouldApplyExpression\": \"Target.Region == 'US'\"") &&
            s.ContainsIgnoringCase("\"VariantName\": \"US\"")));
    }

    [Test]
    public void Configure_ArrayWithVariantNotFound_LeavesArrayUntouched_Warns()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.eu.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU'",
                  "VariantName": "EU"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var context = MakeContext();
        context.VariantName = "APAC";

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.DidNotReceiveWithAnyArgs().WriteAllText(default, default);
        Assert.That(_warnings, Has.Some.Matches<string>(w => w.ContainsIgnoringCase("APAC") && w.ContainsIgnoringCase("not found")));
    }

    [Test]
    public void Configure_ArrayWithNoVariantProvided_LeavesArrayUntouched_Warns()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.eu.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU'",
                  "VariantName": "EU"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var context = MakeContext();
        context.VariantName = null;

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.DidNotReceiveWithAnyArgs().WriteAllText(default, default);
        Assert.That(_warnings, Has.Some.Matches<string>(w => w.ContainsIgnoringCase("array") && w.ContainsIgnoringCase("left untouched")));
    }

    [Test]
    public void Configure_ArrayWithAmbiguousVariant_LeavesArrayUntouched_Warns()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.eu1.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU' && Target.Shard == 1",
                  "VariantName": "EU"
                },
                {
                  "ContentFile": "Content/dbo.TestTable.eu2.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU' && Target.Shard == 2",
                  "VariantName": "EU"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var context = MakeContext();
        context.VariantName = "EU";

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        _file.DidNotReceiveWithAnyArgs().WriteAllText(default, default);
        Assert.That(_warnings, Has.Some.Matches<string>(w => w.ContainsIgnoringCase("ambiguous")));
    }

    // Delivery-precedence (#390 part 2) keys merge-script suppression off this return value, per
    // table -- so it must be true whenever delivery was actually configured (changed or already up
    // to date) and false whenever Configure declined.
    [Test]
    public void Configure_TableJsonFound_ReturnsTrue()
    {
        _file.ReadAllText(TableJsonPath).Returns("""
            { "Schema": "dbo", "Name": "TestTable", "Columns": [] }
            """);

        var result = DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        Assert.That(result, Is.True);
    }

    // The loader takes a key in any case: a second DataDelivery beside the file's own would be read as another delivery.
    [Test]
    public void Configure_KeysInAnotherCase_AreTheKeysItUpdates()
    {
        _file.ReadAllText(TableJsonPath).Returns("""{ "schema": "dbo", "name": "TestTable", "dataDelivery": { "contentFile": "old.tabledata", "mergeType": "Insert", "mergeDisableTriggers": true } }""");
        var written = "";
        _file.When(f => f.WriteAllText(TableJsonPath, Arg.Any<string>())).Do(ci => written = ci.ArgAt<string>(1));

        DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        var json = Newtonsoft.Json.Linq.JObject.Parse(written);
        Assert.That(json.Properties().Select(p => p.Name), Is.EqualTo(new[] { "schema", "name", "dataDelivery" }));
        Assert.That(((Newtonsoft.Json.Linq.JObject)json["dataDelivery"])!.Properties().Select(p => $"{p.Name}={p.Value}"),
            Is.EqualTo(new[] { "contentFile=Content/dbo.TestTable.tabledata", "mergeType=Insert/Update" }));
    }

    [Test]
    public void Configure_AlreadyUpToDate_StillReturnsTrue()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": {
                "ContentFile": "Content/dbo.TestTable.tabledata",
                "MergeType": "Insert/Update"
              }
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var result = DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        _file.DidNotReceiveWithAnyArgs().WriteAllText(default, default);
        Assert.That(result, Is.True, "Already-up-to-date is still 'delivery configured for this table'.");
    }

    [Test]
    public void Configure_TableJsonNotFound_ReturnsFalse()
    {
        _file.Exists(TableJsonPath).Returns(false);

        var result = DataDeliveryConfiguratorImpl.GetFromFactory().Configure(MakeContext());

        Assert.That(result, Is.False, "A table delivery never covered must not be reported as configured.");
    }

    [Test]
    public void Configure_ArrayWithNoVariantProvided_ReturnsFalse()
    {
        var tableJson = """
            {
              "Schema": "dbo",
              "Name": "TestTable",
              "Columns": [],
              "DataDelivery": [
                {
                  "ContentFile": "Content/dbo.TestTable.eu.tabledata",
                  "MergeType": "Insert",
                  "ShouldApplyExpression": "Target.Region == 'EU'",
                  "VariantName": "EU"
                }
              ]
            }
            """;
        _file.ReadAllText(TableJsonPath).Returns(tableJson);

        var context = MakeContext();
        context.VariantName = null;

        var result = DataDeliveryConfiguratorImpl.GetFromFactory().Configure(context);

        Assert.That(result, Is.False);
    }
}
