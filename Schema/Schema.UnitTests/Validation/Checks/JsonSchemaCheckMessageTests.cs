// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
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

// The sentence a user reads for each kind of schema mismatch, asserted whole: a fragment match passes over a message
// that names the wrong thing, or two findings where there should be one.
[TestFixture]
public class JsonSchemaCheckMessageTests
{
    private const string PackagePath = @"C:\pkg";
    private static readonly string SchemaDir = Path.Join(PackagePath, ".json-schemas");
    private static readonly string TablesSchemaPath = Path.Join(SchemaDir, "tables.sqlserver.schema");
    private static readonly string TableFile = Path.Join(PackagePath, "Templates", "Main", "Tables", "Customer.json");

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
        _directory.Exists(SchemaDir).Returns(true);
        _directory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns([]);
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private static System.Func<System.Type, System.Type> SqlServerElements() => t =>
        t == typeof(Column) ? typeof(SqlServerColumn)
        : t == typeof(Schema.Domain.Index) ? typeof(SqlServerIndex)
        : t == typeof(ForeignKey) ? typeof(SqlServerForeignKey)
        : t == typeof(CheckConstraint) ? typeof(SqlServerCheckConstraint)
        : t;

    private static JObject TablesSchema() => SchemaGenerator.GenerateSchema(typeof(SqlServerTable), SqlServerElements(), Platform.SqlServer);

    private void Content(string path, string text)
    {
        _file.Exists(path).Returns(true);
        _file.ReadAllText(path).Returns(text);
    }

    // A column-level Extensions fragment, as an author writes one into the committed schema.
    private void ColumnExtensions(string propertiesJson)
    {
        var schema = TablesSchema();
        schema["properties"]!["Columns"]!["items"]!["properties"]!["Extensions"] =
            new JObject { ["type"] = "object", ["properties"] = JObject.Parse(propertiesJson) };
        Content(TablesSchemaPath, schema.ToString(Formatting.None));
    }

    private string[] TableMessages(string tableJson, JsonSchemaCheck check = null)
    {
        _directory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns([TableFile]);
        Content(TableFile, tableJson);
        return (check ?? new JsonSchemaCheck()).Run(new ValidationContext(new Product { Name = "Acme", Platform = Platform.SqlServer }, [], PackagePath))
            .Select(f => f.Message).ToArray();
    }

    private string[] ColumnExtensionMessages(string extensionsJson, JsonSchemaCheck check = null) =>
        TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"", ""Extensions"": " + extensionsJson + " } ] }", check);

    private void PlainTables() => Content(TablesSchemaPath, TablesSchema().ToString(Formatting.None));

    // ---- Type ----

    [Test]
    public void AValueOfTheWrongType_SaysWhatItIsAndWhatItMustBe()
    {
        PlainTables();
        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ],
                                         ""Indexes"": [ { ""Name"": ""IX"", ""IndexColumns"": ""Id"", ""Clustered"": ""yes"" } ] }");

        Assert.That(messages, Is.EqualTo(new[] { @"'Clustered' at #/Indexes[0].Clustered is the text ""yes""; it must be true or false" }));
    }

    [Test]
    public void AValueOfNoneOfSeveralTypes_NamesEachTypeAllowed()
    {
        ColumnExtensions(@"{ ""Steward"": { ""type"": [""string"", ""null""] } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Steward"": 7 }"),
            Is.EqualTo(new[] { "'Steward' at #/Columns[0].Extensions.Steward is the number 7; it must be text or null" }));
    }

    // ---- Format ----

    [Test]
    public void AValueNotInTheRequiredFormat_SaysTheFormatWithAnExample()
    {
        ColumnExtensions(@"{ ""ReviewedOn"": { ""type"": ""string"", ""format"": ""date"" } }");

        Assert.That(ColumnExtensionMessages(@"{ ""ReviewedOn"": ""last week"" }"),
            Is.EqualTo(new[] { @"'ReviewedOn' at #/Columns[0].Extensions.ReviewedOn is the text ""last week""; it must be a date, such as 2026-12-31" }));
    }

    // ---- Range ----

    [Test]
    public void ANumberBelowTheMinimum_SaysTheMinimum()
    {
        ColumnExtensions(@"{ ""RetentionDays"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 3650 } }");

        Assert.That(ColumnExtensionMessages(@"{ ""RetentionDays"": 0 }"),
            Is.EqualTo(new[] { "'RetentionDays' at #/Columns[0].Extensions.RetentionDays is the number 0; it must be at least 1" }));
    }

    [TestCase(5, 0, 3, "it must be at least 5")]
    [TestCase(0, 5, 3, "it must be greater than 5")]
    public void ANumberUnderTwoLowerBounds_NamesTheOneItBreaks(int minimum, int exclusiveMinimum, int value, string requirement)
    {
        ColumnExtensions(@"{ ""Tier"": { ""type"": ""integer"", ""minimum"": " + minimum + @", ""exclusiveMinimum"": " + exclusiveMinimum + " } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Tier"": " + value + " }"),
            Is.EqualTo(new[] { $"'Tier' at #/Columns[0].Extensions.Tier is the number {value}; {requirement}" }));
    }

    // The validator measures three emoji as six; the length in the message is the one the limit was checked against.
    [Test]
    public void TextLengthIsCountedAsTheValidatorCountsIt()
    {
        ColumnExtensions(@"{ ""Mood"": { ""type"": ""string"", ""maxLength"": 5 } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Mood"": ""😀😀😀"" }"),
            Is.EqualTo(new[] { "'Mood' at #/Columns[0].Extensions.Mood is the text \"\U0001F600\U0001F600\U0001F600\" (6 characters); it can be at most 5 characters" }));
    }

    [Test]
    public void ANumberAboveTheModelsMaximum_SaysTheMaximumAsAWholeNumber()
    {
        PlainTables();
        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ],
                                         ""Indexes"": [ { ""Name"": ""IX"", ""IndexColumns"": ""Id"", ""FillFactor"": 101 } ] }");

        Assert.That(messages, Is.EqualTo(new[] { "'FillFactor' at #/Indexes[0].FillFactor is the number 101; it must be at most 100" }));
    }

    [Test]
    public void AProductNumberBelowTheModelsMinimum_SaysTheMinimumAsAWholeNumber()
    {
        var productsSchemaPath = Path.Join(SchemaDir, "products.sqlserver.schema");
        var productFile = Path.Join(PackagePath, "Product.json");
        Content(productsSchemaPath, SchemaGenerator.GenerateSchema(typeof(Product), t => t, Platform.SqlServer).ToString(Formatting.None));
        _directory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns([productFile]);
        Content(productFile, @"{ ""Name"": ""Acme"", ""Platform"": ""SqlServer"", ""RebuildPolicy"": { ""Mode"": ""THRESHOLD"", ""Threshold"": 0 } }");

        var messages = new JsonSchemaCheck().Run(new ValidationContext(new Product { Name = "Acme", Platform = Platform.SqlServer }, [], PackagePath))
            .Select(f => f.Message).ToArray();

        Assert.That(messages, Is.EqualTo(new[] { "'Threshold' at #/RebuildPolicy.Threshold is the number 0; it must be at least 1" }));
    }

    [Test]
    public void TextLongerThanTheMaximum_ShowsTheStartOfItAndBothLengths()
    {
        ColumnExtensions(@"{ ""Note"": { ""type"": ""string"", ""maxLength"": 20 } }");
        var note = new string('a', 55) + "bcdefghij" + "klmnopqrst";

        Assert.That(ColumnExtensionMessages($@"{{ ""Note"": ""{note}"" }}"),
            Is.EqualTo(new[] { $@"'Note' at #/Columns[0].Extensions.Note is the text ""{new string('a', 55)}bcdef""... (74 characters); it can be at most 20 characters" }));
    }

    [Test]
    public void AListWithTooManyItems_CountsThem()
    {
        ColumnExtensions(@"{ ""Owners"": { ""type"": ""array"", ""maxItems"": 2 } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Owners"": [ ""a"", ""b"", ""c"" ] }"),
            Is.EqualTo(new[] { "'Owners' at #/Columns[0].Extensions.Owners is a list of 3 items; it can hold at most 2 items" }));
    }

    // ---- Pattern ----

    [Test]
    public void AValueOutsideAGeneratedValueList_NamesTheValuesAllowed()
    {
        PlainTables();
        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ],
                                         ""DataDelivery"": { ""ContentFile"": ""customer.tabledata"", ""MergeType"": ""Upsert"" } }");

        Assert.That(messages, Is.EqualTo(new[]
        {
            @"'MergeType' at #/DataDelivery.MergeType is the text ""Upsert""; it must be one of INSERT, INSERT/UPDATE, INSERT/UPDATE/DELETE (any letter case)"
        }));
    }

    // B is spelled exactly while a is in any case, so "(any letter case)" would be wrong for B: the pattern is quoted.
    [Test]
    public void AListThatFoldsSomeValuesAndNotOthers_QuotesThePattern()
    {
        ColumnExtensions(@"{ ""Grade"": { ""type"": ""string"", ""pattern"": ""^(?:[Aa]|B)$"" } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Grade"": ""c"" }"),
            Is.EqualTo(new[] { @"'Grade' at #/Columns[0].Extensions.Grade is the text ""c""; it must match the pattern ^(?:[Aa]|B)$" }));
    }

    [Test]
    public void AValueNotMatchingAnAuthoredPattern_QuotesThePattern()
    {
        ColumnExtensions(@"{ ""CostCenter"": { ""type"": ""string"", ""pattern"": ""^[A-Z]{3}-[0-9]{4}$"" } }");

        Assert.That(ColumnExtensionMessages(@"{ ""CostCenter"": ""fin-12"" }"),
            Is.EqualTo(new[] { @"'CostCenter' at #/Columns[0].Extensions.CostCenter is the text ""fin-12""; it must match the pattern ^[A-Z]{3}-[0-9]{4}$" }));
    }

    // ---- Composition ----

    [Test]
    public void AOneOfValueOfNoAllowedType_NamesTheFormsAllowed()
    {
        PlainTables();
        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ], ""DataDelivery"": 5 }");

        Assert.That(messages, Is.EqualTo(new[] { "'DataDelivery' at #/DataDelivery is the number 5; it must be an object or a list" }));
    }

    [Test]
    public void AnAnyOfValueOfNoAllowedType_NamesTheFormsAllowed()
    {
        ColumnExtensions(@"{ ""Owner"": { ""anyOf"": [ { ""type"": ""string"" }, { ""type"": ""integer"" } ] } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Owner"": true }"),
            Is.EqualTo(new[] { "'Owner' at #/Columns[0].Extensions.Owner is true; it must be text or a whole number" }));
    }

    // The enum alternative declares no type, so it cannot be the one a boolean was meant for.
    [Test]
    public void AnAnyOfWithAnUntypedAlternative_DoesNotReportThatAlternativeAlone()
    {
        ColumnExtensions(@"{ ""Owner"": { ""anyOf"": [ { ""type"": ""string"" }, { ""enum"": [ 1, 2 ] } ] } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Owner"": true }"),
            Is.EqualTo(new[] { "'Owner' at #/Columns[0].Extensions.Owner is true, which matches none of the 2 forms allowed there" }));
    }

    // Two alternatives take text, so neither one's rule can be named as the rule broken.
    [Test]
    public void AnAnyOfValueThatFailsEveryAlternativeOfItsType_SaysItMatchesNone()
    {
        ColumnExtensions(@"{ ""Owner"": { ""anyOf"": [ { ""type"": ""string"", ""pattern"": ""^team-"" }, { ""type"": ""string"", ""maxLength"": 2 } ] } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Owner"": ""finance"" }"),
            Is.EqualTo(new[] { @"'Owner' at #/Columns[0].Extensions.Owner is the text ""finance"", which matches none of the 2 forms allowed there" }));
    }

    [Test]
    public void AOneOfValueMatchingTwoAlternatives_SaysItMustMatchExactlyOne()
    {
        ColumnExtensions(@"{ ""Owner"": { ""oneOf"": [ { ""type"": ""string"" }, { ""type"": ""string"", ""maxLength"": 20 } ] } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Owner"": ""finance"" }"),
            Is.EqualTo(new[] { "'Owner' at #/Columns[0].Extensions.Owner matches more than one of the 2 forms allowed there; it must match exactly one" }));
    }

    // ---- Secrets ----

    [Test]
    public void AValueUnderASecretName_IsNotShown()
    {
        ColumnExtensions(@"{ ""ApiToken"": { ""type"": ""string"", ""maxLength"": 4 } }");

        var messages = ColumnExtensionMessages(@"{ ""ApiToken"": ""s3cr3t-value"" }");

        Assert.That(messages, Is.EqualTo(new[]
        {
            "'ApiToken' at #/Columns[0].Extensions.ApiToken is a value 12 characters long that is not shown, since 'ApiToken' can name a secret; it can be at most 4 characters"
        }));
    }

    [Test]
    public void AValueInsideAnObjectWithASecretName_IsNotShown()
    {
        ColumnExtensions(@"{ ""ServiceCredentials"": { ""type"": ""object"", ""properties"": { ""Key"": { ""type"": ""integer"" } } } }");

        Assert.That(ColumnExtensionMessages(@"{ ""ServiceCredentials"": { ""Key"": ""k-9f8e7d"" } }"), Is.EqualTo(new[]
        {
            "'Key' at #/Columns[0].Extensions.ServiceCredentials.Key is a value that is not shown, since 'ServiceCredentials' can name a secret; it must be a whole number"
        }));
    }

    // A value whose name is not a secret can still carry one; the message goes through the same scrubber as the logs.
    [Test]
    public void APasswordInsideAShownValue_IsMasked()
    {
        ColumnExtensions(@"{ ""Source"": { ""type"": ""string"", ""maxLength"": 10 } }");

        Assert.That(ColumnExtensionMessages(@"{ ""Source"": ""Server=db1;Password=hunter2"" }"), Is.EqualTo(new[]
        {
            @"'Source' at #/Columns[0].Extensions.Source is the text ""Server=db1;Password=***"" (27 characters); it can be at most 10 characters"
        }));
    }

    // Quoted as JSON, the double quotes would read \"hunter2\" and a line break \n, and the scrubber knows neither form.
    [TestCase(@"CREATE USER u IDENTIFIED BY \""hunter2\""", @"CREATE USER u IDENTIFIED BY ***", 37)]
    [TestCase(@"Password\n=hunter2", @"Password\n=***", 17)]
    public void APasswordTheQuotingWouldEscape_IsMaskedBeforeItIsQuoted(string json, string shown, int length)
    {
        ColumnExtensions(@"{ ""Note"": { ""type"": ""string"", ""maxLength"": 10 } }");

        var messages = ColumnExtensionMessages(@"{ ""Note"": """ + json + @""" }");

        Assert.That(messages, Is.EqualTo(new[] { $@"'Note' at #/Columns[0].Extensions.Note is the text ""{shown}"" ({length} characters); it can be at most 10 characters" }));
        Assert.That(messages[0], Does.Not.Contain("hunter2"));
    }

    [Test]
    public void AValueUnderANameTheLogHygieneSettingsMask_IsNotShown()
    {
        ColumnExtensions(@"{ ""HashSalt"": { ""type"": ""string"", ""maxLength"": 2 } }");
        var hygiene = new LogHygieneOptions();
        hygiene.ScrubPatterns.Add("*Salt*");

        Assert.That(ColumnExtensionMessages(@"{ ""HashSalt"": ""abc"" }", new JsonSchemaCheck(hygiene)), Is.EqualTo(new[]
        {
            "'HashSalt' at #/Columns[0].Extensions.HashSalt is a value 3 characters long that is not shown, since 'HashSalt' can name a secret; it can be at most 2 characters"
        }));
    }

    [TestCase(@"{ ""Credentials"": { ""type"": ""array"", ""items"": { ""type"": ""object"", ""properties"": { ""Key"": { ""type"": ""integer"" } } } } }",
        @"{ ""Credentials"": [ { ""Key"": ""k-9f8e"" } ] }",
        "'Key' at #/Columns[0].Extensions.Credentials[0].Key is a value that is not shown, since 'Credentials' can name a secret; it must be a whole number",
        TestName = "An object in a list under a secret name")]
    [TestCase(@"{ ""Conn[Password]"": { ""type"": ""object"", ""properties"": { ""Value"": { ""type"": ""integer"" } } } }",
        @"{ ""Conn[Password]"": { ""Value"": ""k-9f8e"" } }",
        "'Value' at #/Columns[0].Extensions.Conn[Password].Value is a value that is not shown, since 'Conn[Password]' can name a secret; it must be a whole number",
        TestName = "A secret name written with brackets")]
    public void AValueHeldUnderASecretName_IsNotShown(string fragment, string extensions, string expected)
    {
        ColumnExtensions(fragment);

        Assert.That(ColumnExtensionMessages(extensions), Is.EqualTo(new[] { expected }));
    }

    // ---- Culture ----

    [Test]
    public void NumbersRenderTheSameUnderATurkishCulture()
    {
        ColumnExtensions(@"{ ""Ratio"": { ""type"": ""number"", ""exclusiveMinimum"": 0.5 } }");
        var saved = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("tr-TR");
            Assume.That((1.5m).ToString(), Is.EqualTo("1,5"), "tr-TR is not in force");

            Assert.That(ColumnExtensionMessages(@"{ ""Ratio"": 0.25 }"),
                Is.EqualTo(new[] { "'Ratio' at #/Columns[0].Extensions.Ratio is the number 0.25; it must be greater than 0.5" }));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = saved;
        }
    }

    // ---- Sentences quoted by labs and lessons: byte-identical to the 2.8 text ----

    [Test]
    public void AnUnexpectedProperty_KeepsItsSentence()
    {
        PlainTables();
        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""A"", ""DataType"": ""int"" }, { ""Name"": ""B"", ""DataType"": ""int"" },
                                         { ""Name"": ""C"", ""DataType"": ""int"" }, { ""Name"": ""D"", ""DataType"": ""int"", ""Nullabel"": true } ] }");

        Assert.That(messages, Is.EqualTo(new[] { "unexpected property 'Nullabel' at #/Columns[3].Nullabel" }));
    }

    [Test]
    public void AValueOutsideAnAuthoredEnumeration_KeepsItsSentence()
    {
        var schema = TablesSchema();
        schema["properties"]!["Extensions"] = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["OwningTeam"] = new JObject { ["enum"] = new JArray("Finance", "Sales") } }
        };
        Content(TablesSchemaPath, schema.ToString(Formatting.None));

        var messages = TableMessages(@"{ ""Name"": ""Customer"", ""Extensions"": { ""OwningTeam"": ""Marketing"" }, ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }");

        Assert.That(messages, Is.EqualTo(new[] { "value for 'OwningTeam' not in allowed enumeration at #/Extensions.OwningTeam" }));
    }

    [Test]
    public void AMissingExtensionsBag_KeepsItsSentence()
    {
        var authored = TablesSchema();
        authored["properties"]!["Columns"]!["items"]!["properties"]!["Extensions"] = new JObject { ["type"] = "object", ["required"] = new JArray("Owner") };
        Content(TablesSchemaPath, SchemaGenerator.MergeExtensionsDefinition(TablesSchema(), authored).ToString(Formatting.None));

        Assert.That(TableMessages(@"{ ""Name"": ""Customer"", ""Columns"": [ { ""Name"": ""Id"", ""DataType"": ""int"" } ] }"),
            Is.EqualTo(new[] { "missing required property 'Extensions' at #/Columns[0].Extensions: the package's schema requires Owner in it" }));
    }
}
