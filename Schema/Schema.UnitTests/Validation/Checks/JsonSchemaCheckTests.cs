// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.Isolators;
using Schema.Utility;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

/// <summary>
/// Slice 2.4: the final `--Validate` check. Presents a fake package tree via IFile/IDirectory
/// isolator mocks (schema text + JSON text in memory — no real disk, no DB), same convention as
/// TokenCheckTests. NJsonSchema validation and SchemaGenerator run FOR REAL against the mocked
/// content, so these tests exercise the actual staleness-compare and structural-validation logic,
/// not a stand-in.
/// </summary>
[TestFixture]
public class JsonSchemaCheckTests
{
    private const string PackagePath = @"C:\pkg";
    private static readonly string SchemaDir = Path.Combine(PackagePath, ".json-schemas");
    private static readonly string TablesSchemaPath = Path.Combine(SchemaDir, "tables.sqlserver.schema");
    private static readonly string ProductsSchemaPath = Path.Join(SchemaDir, "products.sqlserver.schema");

    private IFile _mockFile;
    private IDirectory _mockDirectory;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _mockFile = Substitute.For<IFile>();
        _mockDirectory = Substitute.For<IDirectory>();
        FactoryContainer.Register(_mockFile);
        FactoryContainer.Register(_mockDirectory);

        _mockDirectory.Exists(SchemaDir).Returns(true);
        _mockDirectory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(System.Array.Empty<string>());
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private static Product Product() => new() { Name = "Acme", Platform = Platform.SqlServer };

    private static ValidationContext Context() => new(Product(), new List<Template>(), PackagePath);

    // Mirrors JsonSchemaCheck's own private PlatformElementResolver for Platform.SqlServer — used
    // here only to build the "current model" fresh schema fixtures, exactly as the check itself
    // would generate it, so committed-vs-fresh comparisons in these tests are meaningful.
    private static System.Func<System.Type, System.Type> SqlServerElementResolver() => t =>
        t == typeof(Column) ? typeof(SqlServerColumn)
        : t == typeof(Schema.Domain.Index) ? typeof(SqlServerIndex)
        : t == typeof(ForeignKey) ? typeof(SqlServerForeignKey)
        : t == typeof(CheckConstraint) ? typeof(SqlServerCheckConstraint)
        : t;

    // Platform-scoped, exactly as RepositoryHelper writes it: a committed schema is per-platform, so
    // a stand-in generated without one carries properties the real file does not and reads as stale.
    private static JObject FreshTablesSchema() =>
        SchemaGenerator.GenerateSchema(typeof(SqlServerTable), SqlServerElementResolver(), Platform.SqlServer);

    // Product has no Column/Index/ForeignKey/CheckConstraint members needing platform-subclass
    // resolution, so the identity resolver mirrors what JsonSchemaCheck's own
    // PlatformElementResolver would do for it.
    private static JObject FreshProductsSchema() =>
        SchemaGenerator.GenerateSchema(typeof(Product), t => t, Platform.SqlServer);

    private static JObject ColumnItemsProperties(JObject tableSchema) =>
        (JObject)tableSchema["properties"]!["Columns"]!["items"]!["properties"]!;

    private void CommitTablesSchema(JObject schema) =>
        FileContent(TablesSchemaPath, schema.ToString(Formatting.None));

    private void CommitProductsSchema(JObject schema) =>
        FileContent(ProductsSchemaPath, schema.ToString(Formatting.None));

    private void JsonFiles(params string[] files) =>
        _mockDirectory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(files);

    private void FileContent(string path, string content)
    {
        _mockFile.Exists(path).Returns(true);
        _mockFile.ReadAllText(path).Returns(content);
    }

    private static string TableFilePath(string name = "Customer.json") =>
        Path.Combine(PackagePath, "Templates", "Main", "Tables", name);

    [Test]
    public void MisnamedProperty_IsError()
    {
        CommitTablesSchema(FreshTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Nam"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Some.Matches<Finding>(f => f.Code == "SS-JSON-001" && f.Message.Contains("Nam")));
        Assert.That(findings, Has.All.Matches<Finding>(f => f.Severity == Severity.Error && f.Category == "JsonSchema" && f.Location == tableFile));
    }

    [Test]
    public void MissingRequiredProperty_IsError()
    {
        CommitTablesSchema(FreshTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-JSON-001"));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
        Assert.That(findings[0].Category, Is.EqualTo("JsonSchema"));
        Assert.That(findings[0].Location, Is.EqualTo(tableFile));
        Assert.That(findings[0].Message, Does.Contain("DataType"));
    }

    // IndexColumns is required unless the index is a columnstore. The generated schema says so with if/else, which
    // NJsonSchema does not evaluate, so an index with neither produced no finding at all.
    [Test]
    public void AnIndexWithNeitherColumnsNorColumnStore_IsError()
    {
        CommitTablesSchema(FreshTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ],
                                  ""Indexes"": [ { ""Name"": ""IX_Customer"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items, string.Join("\n", findings.Select(f => f.Message)));
        Assert.That(findings[0].Code, Is.EqualTo("SS-JSON-001"));
        Assert.That(findings[0].Message, Does.Contain("IndexColumns").And.Contain("ColumnStore"));
    }

    [TestCase(@"{ ""Name"": ""CCI_Customer"", ""ColumnStore"": true, ""Clustered"": true }")]
    [TestCase(@"{ ""Name"": ""IX_Customer"", ""IndexColumns"": ""Id"" }")]
    [TestCase(@"{ ""Name"": ""IX_Customer"", ""IndexColumns"": ""Id"", ""ColumnStore"": false }")]
    public void AnIndexWithColumnsOrAColumnStore_IsClean(string index)
    {
        CommitTablesSchema(FreshTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ],
                                  ""Indexes"": [ " + index + " ] }");

        Assert.That(new JsonSchemaCheck().Run(Context()).Select(f => f.Message), Is.Empty);
    }

    [Test]
    public void CustomPropertyGovernanceViolation_IsError()
    {
        // Simulates a hand-authored Extensions fragment: the committed schema (not the bare
        // generated one) constrains a custom Column-level "DataClassification" property to an
        // enum. MergeExtensionsDefinition preserves exactly this kind of fragment across
        // regeneration, so validating the JSON file against the COMMITTED schema is what makes
        // custom-property governance work automatically.
        var schema = FreshTablesSchema();
        ColumnItemsProperties(schema)["Extensions"] = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["DataClassification"] = new JObject { ["type"] = "string", ["enum"] = new JArray("Public", "PII", "Confidential") }
            },
            ["additionalProperties"] = false
        };
        CommitTablesSchema(schema);

        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""Extensions"": { ""DataClassification"": ""Nope"" } } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-JSON-001"));
        Assert.That(findings[0].Message, Does.Contain("DataClassification"));
    }

    // A fragment that requires a key requires it of every object of that type, as the docs promise: an object with no
    // Extensions bag at all used to pass, since JSON Schema reads properties.Extensions only when Extensions is present.
    private static JObject RequiresKeys(params string[] keys) =>
        new() { ["type"] = "object", ["required"] = new JArray(keys.Cast<object>().ToArray()) };

    private static JObject LevelOf(JObject schema, string level) => level switch
    {
        "table" => schema,
        "column" => (JObject)schema["properties"]!["Columns"]!["items"]!,
        _ => (JObject)schema["properties"]!["Indexes"]!["items"]!
    };

    [TestCase("table", @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""Extensions"": { ""Owner"": ""x"" } } ], ""Indexes"": [ { ""Name"": ""IX"", ""IndexColumns"": ""Id"", ""Extensions"": { ""Owner"": ""x"" } } ] }", "#")]
    [TestCase("column", @"{ ""Name"": ""Customer"", ""Extensions"": { ""Owner"": ""x"" }, ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ], ""Indexes"": [ { ""Name"": ""IX"", ""IndexColumns"": ""Id"", ""Extensions"": { ""Owner"": ""x"" } } ] }", "Columns[0]")]
    [TestCase("index", @"{ ""Name"": ""Customer"", ""Extensions"": { ""Owner"": ""x"" }, ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""Extensions"": { ""Owner"": ""x"" } } ], ""Indexes"": [ { ""Name"": ""IX"", ""IndexColumns"": ""Id"" } ] }", "Indexes[0]")]
    public void ARequiredCustomProperty_IsRequiredOfAnObjectWithNoExtensions_AtEveryLevel(string level, string tableJson, string path)
    {
        var authored = FreshTablesSchema();
        foreach (var l in new[] { "table", "column", "index" })
            ((JObject)LevelOf(authored, l)["properties"]!)["Extensions"] = RequiresKeys("Owner");
        // As --WriteSchemasOnly writes it: the merge carries the fragments forward.
        CommitTablesSchema(SchemaGenerator.MergeExtensionsDefinition(FreshTablesSchema(), authored));
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, tableJson);

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items, string.Join("\n", findings.Select(f => $"{f.Code} {f.Message}")));
        Assert.That(findings[0].Code, Is.EqualTo("SS-JSON-001"));
        Assert.That(findings[0].Message, Does.Contain("missing required property 'Extensions'").And.Contain("requires Owner in it").And.Contain(path));
    }

    // A schema file written before the rule reads as stale once, and the rule is still enforced against it.
    [Test]
    public void ACommittedFragmentWrittenBeforeTheRule_ReadsAsStale_AndIsStillEnforced()
    {
        var old = FreshTablesSchema();
        ColumnItemsProperties(old)["Extensions"] = RequiresKeys("DataClassification");
        CommitTablesSchema(old);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(findings.Select(f => f.Code), Does.Contain("SS-STALE-001"));
            Assert.That(findings.Where(f => f.Code == "SS-JSON-001").Select(f => f.Message), Has.Some.Contains("requires DataClassification"));
        });
    }

    [Test]
    public void ValidFileAgainstFreshSchema_NoFindings()
    {
        CommitTablesSchema(FreshTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    // A stale committed schema is an error, and structural validation NO LONGER SKIPS THE TYPE.
    // It is validated against the CURRENT model merged with the governance recovered from the stale
    // file -- so the user's own Extensions rules keep being enforced, while structure is judged by
    // the model that will actually deploy.
    //
    // This test previously asserted the opposite (SkipsStructural). The skip existed so a stale
    // SCHEMA would not produce misleading findings; that reasoning does not apply to the merged
    // schema, whose structure is the current model. The consequence, accepted deliberately: a
    // package authored against the old model now surfaces findings it did not before -- which is
    // the honest report, because those files really are invalid against what ships.
    [Test]
    public void StaleCommittedSchema_IsError_AndStillValidatesAgainstTheCurrentModel()
    {
        // Committed schema is deliberately out of date: the current model generates "DataType" as
        // a Column property (Required), but the committed file omits it entirely.
        var schema = FreshTablesSchema();
        var columnProps = ColumnItemsProperties(schema);
        columnProps.Remove("DataType");
        var required = (JArray)schema["properties"]!["Columns"]!["items"]!["required"]!;
        required.Remove(required.Single(t => t.ToString() == "DataType"));
        CommitTablesSchema(schema);

        // Missing "Name", so it is genuinely invalid against the CURRENT model.
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        var stale = findings.SingleOrDefault(f => f.Code == "SS-STALE-001");
        Assert.Multiple(() =>
        {
            Assert.That(stale, Is.Not.Null, "a stale committed schema must still be reported");
            Assert.That(stale.Severity, Is.EqualTo(Severity.Error));
            Assert.That(stale.Category, Is.EqualTo("Staleness"));
            Assert.That(stale.Location, Is.EqualTo(TablesSchemaPath));
            Assert.That(findings.Any(f => f.Code == "SS-JSON-001"), Is.True,
                "structural validation must still run for a stale type -- the file is missing Name, "
                + "which is invalid against the model that will deploy. Skipping it hid that");
        });
    }

    // A malformed committed schema falls back to a freshly generated one, which carries NO
    // hand-authored Extensions fragment -- so any custom-property governance the user wrote is not
    // enforced on that run. The failure is directional: validation still PASSES, so the rule reads
    // as satisfied when it was never evaluated. SS-STALE-002 must therefore name that consequence,
    // not just report that the file is malformed -- "your governance did not run" is what a reader
    // acts on, "your schema is malformed" is not.
    //
    // Unlike the STALE path, nothing can be recovered here: a fragment cannot be parsed out of JSON
    // that does not parse. Saying so is the whole remedy.
    [Test]
    public void MalformedCommittedSchema_SaysAuthoredGovernanceDidNotRun()
    {
        // FileContent sets both Exists and ReadAllText, so this is a committed file that is present
        // and unparseable -- the SS-STALE-002 path, distinct from a missing file.
        FileContent(TablesSchemaPath, "{ this is not valid json");

        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        var malformed = findings.SingleOrDefault(f => f.Code == "SS-STALE-002");
        Assert.That(malformed, Is.Not.Null, "an unparseable committed schema must be reported");
        Assert.Multiple(() =>
        {
            Assert.That(malformed.Message, Does.Contain("governance"),
                "the finding must name the governance consequence -- a reader who is only told the file "
                + "is malformed has no reason to suspect their own Extensions rules stopped being enforced");
            Assert.That(malformed.Message, Does.Contain("NOT applied"));
        });
    }

    // THE POINT OF RECOVERING GOVERNANCE FROM A STALE FILE. The committed schema is out of date
    // structurally AND carries a hand-authored Extensions rule. The rule must still be enforced:
    // skipping the type meant a package could violate its own governance and be told nothing, while
    // the only finding pointed at the schema file rather than at the violation.
    [Test]
    public void StaleCommittedSchema_StillEnforcesItsAuthoredGovernance()
    {
        var schema = FreshTablesSchema();
        ColumnItemsProperties(schema)["Extensions"] = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["DataClassification"] = new JObject { ["type"] = "string", ["enum"] = new JArray("Public", "PII") }
            },
            ["additionalProperties"] = false
        };
        // ...and make it stale as well, by dropping a property the current model generates.
        var columnProps = ColumnItemsProperties(schema);
        columnProps.Remove("DataType");
        var required = (JArray)schema["properties"]!["Columns"]!["items"]!["required"]!;
        required.Remove(required.Single(t => t.ToString() == "DataType"));
        CommitTablesSchema(schema);

        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""Extensions"": { ""DataClassification"": ""Nope"" } } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(findings.Any(f => f.Code == "SS-STALE-001"), Is.True,
                "the file is still stale and must still say so");
            Assert.That(findings.Any(f => f.Code == "SS-JSON-001" && f.Message.Contains("DataClassification")), Is.True,
                "the authored governance rule must be enforced even though the file is stale -- that is "
                + "the whole reason a stale file is still read as a governance source");
        });
    }

    // ---- #560: a schema a NEWER SchemaSmith wrote describes more than this version generates. Calling it stale, and
    // advising a regen, would have this version rewrite it in the older shape and drop what the newer one enforces. ----

    private static JObject NewerTablesSchema()
    {
        var schema = FreshTablesSchema();
        ColumnItemsProperties(schema)["FutureOption"] = new JObject { ["type"] = "boolean", ["description"] = "Added later." };
        // A newer release also rewords descriptions; that alone is not a difference worth reporting.
        ((JObject)schema["properties"]!["Name"]!)["description"] = "Reworded by a newer release.";
        return schema;
    }

    [Test]
    public void ASchemaWrittenByANewerVersion_IsAWarning_NamingWhatThisVersionDoesNotKnow()
    {
        CommitTablesSchema(NewerTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-STALE-003" }), string.Join("\n", findings.Select(f => f.Message)));
        Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
        Assert.That(findings[0].Message, Does.Contain("FutureOption"));
        Assert.That(findings[0].Message, Does.Not.Contain("--WriteSchemasOnly"));
    }

    [Test]
    public void ASchemaWrittenByANewerVersion_StillValidatesWhatThisVersionCanDeploy()
    {
        // The property is in the committed file but not in this version's model, so this version's deploy would refuse it.
        CommitTablesSchema(NewerTablesSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""FutureOption"": true } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings.Any(f => f.Code == "SS-JSON-001" && f.Message.Contains("FutureOption")), Is.True,
            string.Join("\n", findings.Select(f => f.Message)));
    }

    // The real shapes a release produces: an enum-like pattern gains a value (and may turn case-insensitive), and a
    // oneOf member gains a property.
    [Test]
    public void ASchemaWithAWiderEnumPatternAndAWiderOneOfMember_IsANewerVersion()
    {
        var schema = FreshTablesSchema();
        var pattern = schema.Descendants().OfType<JProperty>()
            .First(p => p.Name == "pattern" && ((string)p.Value!).StartsWith("^(?:") && ((string)p.Value!).EndsWith(")$"));
        var widened = ((string)pattern.Value!)[..^2] + "|FUTUREVALUE)$";
        pattern.Value = widened;
        var oneOf = schema.Descendants().OfType<JProperty>().First(p => p.Name == "oneOf" && p.Value is JArray a && a.OfType<JObject>().Any(o => o["properties"] is JObject));
        var member = ((JArray)oneOf.Value).OfType<JObject>().First(o => o["properties"] is JObject);
        ((JObject)member["properties"]!)["FutureMember"] = new JObject { ["type"] = "string" };
        CommitTablesSchema(schema);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-STALE-003" }), string.Join("\n", findings.Select(f => f.Message)));
        Assert.That(findings[0].Message, Does.Contain("FUTUREVALUE").And.Contain("FutureMember"));
    }

    [Test]
    public void ASchemaWithANarrowerEnumPattern_IsStillStale()
    {
        var schema = FreshTablesSchema();
        var pattern = schema.Descendants().OfType<JProperty>()
            .First(p => p.Name == "pattern" && ((string)p.Value!).StartsWith("^(?:") && ((string)p.Value!).Contains('|'));
        var text = (string)pattern.Value!;
        pattern.Value = "^(?:" + text[4..text.IndexOf('|')] + ")$";
        CommitTablesSchema(schema);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        Assert.That(new JsonSchemaCheck().Run(Context()).Select(f => f.Code), Is.EqualTo(new[] { "SS-STALE-001" }));
    }

    [Test]
    public void ASchemaMissingWhatThisVersionGenerates_IsStillStale()
    {
        var schema = NewerTablesSchema();
        ColumnItemsProperties(schema).Remove("DataType");
        CommitTablesSchema(schema);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        var stale = findings.Single(f => f.Code == "SS-STALE-001");
        Assert.That(stale.Severity, Is.EqualTo(Severity.Error));
        Assert.That(stale.Message, Does.Contain("SchemaTongs --WriteSchemasOnly"), "only SchemaTongs has the switch, and this is SchemaQuench's output");
        Assert.That(findings.Any(f => f.Code == "SS-STALE-003"), Is.False);
    }

    [Test]
    public void ASchemaDifferingOnlyInDescriptions_IsStillStale()
    {
        var schema = FreshTablesSchema();
        ((JObject)schema["properties"]!["Name"]!)["description"] = "An older wording.";
        CommitTablesSchema(schema);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        Assert.That(new JsonSchemaCheck().Run(Context()).Select(f => f.Code), Is.EqualTo(new[] { "SS-STALE-001" }));
    }

    // ---- A newer release may make an existing allowed value case-insensitive, and a space in such a value may be written
    // plain or as "\ ". Both make the pattern wider, not different, so the file reads as newer and names the widening. ----

    private static JObject WithPattern(string pattern) => new()
    {
        ["type"] = "object",
        ["properties"] = new JObject { ["Value"] = new JObject { ["type"] = "string", ["pattern"] = pattern } }
    };

    [TestCase(@"^(?:[Ss][Mm][Aa][Ll][Ll][Ii][Nn][Tt]|[Bb][Ii][Gg][Ii][Nn][Tt])$", "^(?:smallint|bigint)$", "'smallint' in any case")]
    [TestCase(@"^(?:[Nn][Oo]\ [Aa][Cc][Tt][Ii][Oo][Nn]|[Cc][Aa][Ss][Cc][Aa][Dd][Ee])$", "^(?:NO ACTION|CASCADE)$", "'NO ACTION' in any case")]
    [TestCase(@"^(?:[Nn][Oo]\ [Aa][Cc][Tt][Ii][Oo][Nn]|[Cc][Aa][Ss][Cc][Aa][Dd][Ee]|)$", "^(NO ACTION|CASCADE)?$", "'CASCADE' in any case")]
    [TestCase(@"^(?:[Nn][Oo] [Aa][Cc][Tt][Ii][Oo][Nn]|[Cc][Aa][Ss][Cc][Aa][Dd][Ee]|)$", "^(NO ACTION|CASCADE)?$", "'NO ACTION' in any case")]
    [TestCase(@"^(?:[Ss][Mm][Aa][Ll][Ll][Ii][Nn][Tt]|[Tt][Ii][Nn][Yy][Ii][Nn][Tt])$", "^(?:smallint)$", "'tinyint'")]
    public void AValueANewerReleaseAcceptsInAnyCase_ReadsAsNewer_AndIsNamed(string newer, string older, string named)
    {
        var unknown = new List<string>();

        Assert.That(JsonSchemaCheck.DescribesForTest(WithPattern(newer), WithPattern(older), unknown), Is.True,
            $"{newer} must hold everything {older} accepts");
        Assert.That(unknown, Has.Some.Contains(named), string.Join("; ", unknown));
    }

    [TestCase("^(?:smallint|bigint)$", @"^(?:[Ss][Mm][Aa][Ll][Ll][Ii][Nn][Tt]|[Bb][Ii][Gg][Ii][Nn][Tt])$", TestName = "Narrower: the older accepted any case")]
    [TestCase("^(?:Primary)$", "^(?:PRIMARY)$", TestName = "Another spelling, not a wider one")]
    [TestCase("^(?:[Ss]mallint)$", "^(?:smallint)$", TestName = "Partly folded: not a value list")]
    [TestCase("^(?:smallint|bigint)$", "^(?:smallint|bigint|integer)$", TestName = "A value removed")]
    public void APatternThatDoesNotHoldEverythingTheOlderAccepts_IsNotNewer(string newer, string older)
    {
        Assert.That(JsonSchemaCheck.DescribesForTest(WithPattern(newer), WithPattern(older), []), Is.False);
    }

    // What 2.8.0 and this release write for the same packages. This release only widened what 2.8.0 accepted (any case,
    // new properties, the foreign-key actions' optional group now an empty alternative), so each file must read as newer.
    private static JToken ReleaseSchema(string type, string release)
    {
        var name = typeof(JsonSchemaCheckTests).Assembly.GetManifestResourceNames().Single(n => n.EndsWith($".ReleaseSchemaPairs.{type}.{release}.schema"));
        using var reader = new StreamReader(typeof(JsonSchemaCheckTests).Assembly.GetManifestResourceStream(name)!);
        return JToken.Parse(reader.ReadToEnd());
    }

    [TestCase("tables.sqlserver")]
    [TestCase("tables.postgresql")]
    [TestCase("sequences.postgresql")]
    [TestCase("tables.mysql")]
    [TestCase("events.mysql")]
    [TestCase("tables.mariadb")]
    [TestCase("events.mariadb")]
    public void TheSchemasThisReleaseWrites_ReadAsNewer_ThanThose280Wrote(string type)
    {
        var unknown = new List<string>();

        Assert.That(JsonSchemaCheck.DescribesForTest(ReleaseSchema(type, "2026.12.0"), ReleaseSchema(type, "2.8.0"), unknown), Is.True,
            $"{type}: this release's file must hold everything 2.8.0's does");
        Assert.That(unknown, Has.Some.Contains("in any case"), $"{type}: and name the values it now accepts in any case: {string.Join("; ", unknown)}");
    }

    // 2.8.0 wrote the MariaDB sequence type as a nested regex, "(tinyint|...)( unsigned)?", not a list of values. A
    // structure change is not something the comparison can read as wider, so it stays stale.
    [Test]
    public void TheMariaDbSequenceSchema_ChangedStructure_AndStillReadsAsStale()
    {
        Assert.That(JsonSchemaCheck.DescribesForTest(ReleaseSchema("sequences.mariadb", "2026.12.0"), ReleaseSchema("sequences.mariadb", "2.8.0"), []), Is.False);
    }

    // ---- Regression: #326 — a table named "Product" (MySQL-style file layout: no schema
    // prefix, so the table file is just Tables/Product.json) must classify as a TABLE, never
    // as the product manifest, purely on directory context. ----

    [Test]
    public void TableNamedProductUnderTablesFolder_ClassifiesAsTable_NotProductManifest()
    {
        CommitTablesSchema(FreshTablesSchema());
        CommitProductsSchema(FreshProductsSchema());
        var tableFile = TableFilePath("Product.json");
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Product"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        // Valid table JSON, validated against the tables schema — if misclassified as the product
        // manifest instead, this would spuriously fail with "missing required property
        // 'ValidationScript'" (a Product-only required field).
        Assert.That(findings, Is.Empty);
    }

    // #563: a subfolder under Tables organises tables; a table file there named product.json or template.json was
    // validated as the manifest, with an error for every table property. The nearest component folder decides.
    [Test]
    public void TableFileInASubfolderOfTables_NamedProduct_ClassifiesAsTable()
    {
        CommitTablesSchema(FreshTablesSchema());
        CommitProductsSchema(FreshProductsSchema());
        var tableFile = TableFilePath(Path.Join("Core", "product.json"));
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""product"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }

    // Only folders inside the package count: a package kept under a folder that happens to be called Tables still has a
    // manifest, not a table.
    [Test]
    public void ComponentFolder_IsLookedForInsideThePackageOnly()
    {
        var package = Path.Join("C:", "Tables", "pkg");

        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Product.json")), Is.EqualTo("products"));
        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Templates", "Main", "Template.json")), Is.EqualTo("templates"));
        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Templates", "Main", "Tables", "a", "b", "product.json")), Is.EqualTo("tables"));
        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Templates", "Main", "Sequences", "x", "Template.json")), Is.EqualTo("sequences"));
    }

    [Test]
    public void SettingsFiles_MapToTheirSchemas()
    {
        var package = Path.Join("C:", "pkg");

        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "ServerSettings.json")), Is.EqualTo("serversettings"));
        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Templates", "Main", "DatabaseSettings.json")), Is.EqualTo("databasesettings"));
        Assert.That(JsonSchemaCheck.MapFileToType(package, Path.Join(package, "Templates", "Main", "Tables", "ServerSettings.json")), Is.EqualTo("tables"),
            "a table that happens to share the name is still a table");
    }

    [Test]
    public void RealRootProductJson_StillClassifiesAsProductManifest()
    {
        CommitProductsSchema(FreshProductsSchema());
        var productFile = Path.Join(PackagePath, "Product.json");
        JsonFiles(productFile);
        // TemplateOrder is a Product-only array. Validated against the products schema this is a TYPE
        // error; misclassified as a table it would instead be an unknown-property error, so the
        // must-be-a-list wording is what proves the classification. (This used to lean on
        // ValidationScript being required, which it no longer is.)
        FileContent(productFile, @"{ ""Name"": ""Acme"", ""TemplateOrder"": ""not-an-array"" }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.That(findings[0].Code, Is.EqualTo("SS-JSON-001"));
        Assert.That(findings[0].Location, Is.EqualTo(productFile));
        Assert.That(findings[0].Message, Is.EqualTo(@"'TemplateOrder' at #/TemplateOrder is the text ""not-an-array""; it must be a list"));
    }

    // ---- Extra coverage beyond the brief's mandatory list ----

    [Test]
    public void NoJsonSchemasDirectory_ViolationStillReported()
    {
        // No .json-schemas directory at all — nothing committed for ANY type. Decorative only:
        // the SUT no longer queries directory existence directly (it drives entirely off
        // per-file IFile.Exists), but this keeps the mock state honestly matching the scenario
        // this test names. The domain model is the authority regardless of what's committed, so
        // a table file is still validated against a schema generated fresh in memory — this is
        // the headline case of the "validation must not depend on a committed artifact" decision.
        _mockDirectory.Exists(SchemaDir).Returns(false);
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Nam"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Some.Matches<Finding>(f => f.Code == "SS-JSON-001" && f.Message.Contains("Nam") && f.Location == tableFile));
        Assert.That(findings.Any(f => f.Code is "SS-STALE-001" or "SS-STALE-002"), Is.False,
            "Nothing was ever committed, so there is nothing to compare for staleness.");
    }

    [Test]
    public void NoCommittedTablesSchema_TableFileStillValidatedAgainstGeneratedSchema()
    {
        // .json-schemas/ exists and carries a current committed schema for another type
        // (products), but tables.sqlserver.schema specifically was never committed (e.g. a
        // package that ran --WriteSchemasOnly before a new type existed, or just never had one
        // added). Distinct from NoJsonSchemasDirectory_ViolationStillReported's missing-
        // everything case: this is the missing-one-file case. The table file must still be
        // validated, against a schema generated fresh in memory for the tables type.
        CommitProductsSchema(FreshProductsSchema());
        var tableFile = TableFilePath();
        JsonFiles(tableFile);
        FileContent(tableFile, @"{ ""Name"": ""Customer"", ""Columns"": [ { ""Nam"": ""Id"", ""DataType"": ""int"" } ] }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Has.Some.Matches<Finding>(f => f.Code == "SS-JSON-001" && f.Message.Contains("Nam") && f.Location == tableFile));
        Assert.That(findings.Any(f => f.Code is "SS-STALE-001" or "SS-STALE-002"), Is.False,
            "tables.sqlserver.schema was never committed, so there is nothing to compare for staleness — and " +
            "products.sqlserver.schema, which IS committed, is current and must not report stale either.");
    }

    [Test]
    public void JsonSchemasDirectoryFile_ExcludedFromStructuralScan()
    {
        CommitTablesSchema(FreshTablesSchema());
        var schemaFileAsJson = Path.Combine(SchemaDir, "tables.sqlserver.schema.json");
        JsonFiles(schemaFileAsJson);
        FileContent(schemaFileAsJson, @"{ ""whatever"": true }");

        var findings = new JsonSchemaCheck().Run(Context()).ToList();

        Assert.That(findings, Is.Empty);
    }
}
