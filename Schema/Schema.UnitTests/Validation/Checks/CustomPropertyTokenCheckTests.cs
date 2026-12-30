// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

// SS-TOK-006, -007 and -008: custom-property tokens resolved per object, as the deploy resolves them.
[TestFixture]
public class CustomPropertyTokenCheckTests
{
    private const string PackagePath = @"C:\pkg";
    private static readonly string Tables = Path.Join(PackagePath, "Templates", "Main", "Tables");

    private IFile _file;
    private IDirectory _directory;
    private readonly List<string> _jsonFiles = [];

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _file = Substitute.For<IFile>();
        _directory = Substitute.For<IDirectory>();
        FactoryContainer.Register(_file);
        FactoryContainer.Register(_directory);
        _directory.Exists(PackagePath).Returns(true);
        _jsonFiles.Clear();
        _directory.GetFiles(PackagePath, "*.json", SearchOption.AllDirectories).Returns(_ => _jsonFiles.ToArray());
    }

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private void Write(string path, string json)
    {
        _jsonFiles.Add(path);
        _file.Exists(path).Returns(true);
        _file.ReadAllText(path).Returns(json);
    }

    private List<Finding> Run(Platform platform = Platform.SqlServer) =>
        new CustomPropertyTokenCheck().Run(new ValidationContext(new Product { Name = "P", Platform = platform }, new List<Template>(), PackagePath)).ToList();

    private static List<Finding> Code(IEnumerable<Finding> findings, string code) => findings.Where(f => f.Code == code).ToList();

    // ---- One implementation: the per-object entry the editors call gives what Run gives ----

    [Test]
    public void ThePerObjectEntry_GivesExactlyWhatRunGives_ForEachObject()
    {
        var product = Path.Join(PackagePath, "Product.json");
        var template = Path.Join(PackagePath, "Templates", "Main", "Template.json");
        var view = Path.Join(PackagePath, "Templates", "Main", "Indexed Views", "v.json");
        var documents = new Dictionary<string, string>
        {
            [product] = """{ "Name": "P", "ScriptTokens": { "Env": "prod", "Region": "<*Query*>SELECT 'eu'" } }""",
            [template] = """{ "Name": "Main", "ScriptTokens": { "Tier": "t" } }""",
            [Path.Join(Tables, "hot.json")] = """{ "Name": "hot", "Extensions": { "Tier": "Hot", "a.b": "1", "a": { "b": "2" }, "n\nl": "x" } }""",
            [Path.Join(Tables, "cold.json")] = """
                { "Name": "cold", "ShouldApplyExpression": "'{{Region}}' = 'eu'",
                  "Columns": [ { "Name": "c", "Extensions": { "Table.Tier": "x" }, "Default": "'{{Table.a.b}}'" },
                               { "Name": "d", "ShouldApplyExpression": "'{{table.TIER}}' = 'x'" } ] }
                """,
            [Path.Join(Tables, "self.json")] = """
                { "Name": "self", "Extensions": { "Own": "y" }, "Columns": [ { "Name": "e", "ShouldApplyExpression": "'{{Own}}' = 'y'" } ] }
                """,
            [view] = """{ "Name": "v", "Extensions": { "Audience": "R" }, "ShouldApplyExpression": "'{{Audience}}' <> ''" }"""
        };
        foreach (var (path, json) in documents) Write(path, json);

        var fromRun = Run();

        // A caller reproduces Run from the public surface alone: the same files in the same order, the same rules.
        var exists = new System.Func<string, bool>(documents.ContainsKey);
        var parsed = _jsonFiles.Select(f => (Path: f, Json: JObject.Parse(documents[f]))).ToList();
        var defined = CustomPropertyTokenCheck.DefinedNames(parsed.Select(d => (d.Path, d.Json, CustomPropertyTokenCheck.HoldsScriptTokens(PackagePath, d.Path))));
        var caseSensitive = defined.ToDictionary(kv => kv.Key, kv => kv.Value);
        List<Finding> FromObjects(IReadOnlyDictionary<string, string> definedNames) => parsed
            .Where(d => CustomPropertyTokenCheck.ObjectPrefixFor(PackagePath, d.Path) != null)
            .SelectMany(d =>
            {
                var templateFile = CustomPropertyTokenCheck.TemplateFileFor(PackagePath, d.Path, exists);
                var (inScope, query) = CustomPropertyTokenCheck.ScriptTokensFor(
                    templateFile == null ? null : JObject.Parse(documents[templateFile]), JObject.Parse(documents[product]));
                return CustomPropertyTokenCheck.CheckObject(d.Json, CustomPropertyTokenCheck.ObjectPrefixFor(PackagePath, d.Path), d.Path,
                    new CustomPropertyTokenCheck.ObjectTokenContext(Platform.SqlServer, inScope, query, definedNames));
            }).ToList();
        static string Key(Finding f) => $"{f.Severity}|{f.Code}|{f.Location}|{f.Message}";

        Assert.Multiple(() =>
        {
            Assert.That(fromRun.Select(f => f.Code).Distinct(), Is.SupersetOf(new[] { "SS-TOK-006", "SS-TOK-007", "SS-TOK-008" }), "the package exercises every code");
            Assert.That(fromRun.Select(f => f.Message), Has.Some.Contains("{{table.TIER}}").And.Some.Contains("self Columns[0] 'e'"),
                "a case-mismatched token and a component reading its table's property bare are both reported");
            Assert.That(FromObjects(defined).Select(Key), Is.EquivalentTo(fromRun.Select(Key)));
            Assert.That(FromObjects(caseSensitive).Select(Key), Is.EquivalentTo(fromRun.Select(Key)),
                "a case-sensitive dictionary passed in is matched without case, as Run matches");
        });
    }

    [Test]
    public void ThePerObjectEntry_RefusesAPrefixThatIsNotAnObjects()
    {
        var context = new CustomPropertyTokenCheck.ObjectTokenContext(Platform.SqlServer, [], [], new Dictionary<string, string>());
        Assert.Throws<System.ArgumentException>(() => CustomPropertyTokenCheck.CheckObject(new JObject(), "Column.", "x", context));
    }

    // ---- SS-TOK-007: two names for one token ----

    [Test]
    public void AFlatDottedName_AndANestedPath_GivingOneToken_IsReported_NamingWhichADeployUses()
    {
        Write(Path.Join(Tables, "t.json"), """
            { "Name": "t", "Extensions": { "a.b": "flat", "a": { "b": "nested" } },
              "Columns": [ { "Name": "c", "Default": "'{{Table.a.b}}'" } ] }
            """);

        var finding = Code(Run(), "SS-TOK-007").Single();
        Assert.Multiple(() =>
        {
            Assert.That(finding.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(finding.Message, Does.Contain("{{a.b}}").And.Contain("t Extensions 'a > b'").And.Contain("a deploy uses t Extensions 'a.b'"));
        });
    }

    [Test]
    public void TwoNamesDifferingOnlyInCase_AreReported()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "Tier": "Hot", "tier": "Cold" } }""");
        Assert.That(Code(Run(), "SS-TOK-007").Single().Message, Does.Contain("'Tier'").And.Contain("'tier'").And.Contain("a deploy uses t Extensions 'Tier'"));
    }

    [Test]
    public void AComponentName_ReachingTheTablesPrefixedName_IsReported_AndTheTablesWins()
    {
        Write(Path.Join(Tables, "t.json"), """
            { "Name": "t", "Extensions": { "Tier": "Hot" },
              "Columns": [ { "Name": "c", "Extensions": { "Table.Tier": "Cold" } } ] }
            """);
        Assert.That(Code(Run(), "SS-TOK-007").Single().Message,
            Does.Contain("{{Table.Tier}}").And.Contain("a deploy uses t Extensions 'Tier'").And.Contain("Columns[0] 'c'"));
    }

    [Test]
    public void ACustomPropertyNamedLikeAScriptToken_IsReported_AndTheScriptTokenWins()
    {
        Write(Path.Join(PackagePath, "Product.json"), """{ "Name": "P", "ScriptTokens": { "Tier": "Gold" } }""");
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "Tier": "Hot" } }""");
        _jsonFiles.Remove(Path.Join(PackagePath, "Product.json"));
        Assert.That(Code(Run(), "SS-TOK-007").Single().Message, Does.Contain("a deploy uses the script token 'Tier' in Product.json"));
    }

    [Test]
    public void DistinctNames_AndADottedNameAlone_AreNotReported()
    {
        Write(Path.Join(Tables, "t.json"), """
            { "Name": "t", "Extensions": { "Tier": "Hot", "solo.dot": "x", "Retention": { "Days": "9" } },
              "Columns": [ { "Name": "c", "Extensions": { "Tier": "Cold" }, "Default": "'{{Table.Tier}}{{Tier}}{{Table.Retention.Days}}{{Table.solo.dot}}'" } ] }
            """);
        Assert.That(Run(), Is.Empty, "a column's own Tier and the table's Table.Tier are two tokens");
    }

    // ---- SS-TOK-006: declared on another object ----

    [Test]
    public void ATokenNamingAPropertyOfAnotherTable_IsReported_WithTheFieldAndWhereItIsDeclared()
    {
        var hot = Path.Join(Tables, "hot.json");
        Write(hot, """{ "Name": "hot", "Extensions": { "Tier": "Hot" }, "Columns": [ { "Name": "a", "ShouldApplyExpression": "'{{Table.Tier}}' = 'Hot'" } ] }""");
        Write(Path.Join(Tables, "cold.json"), """
            { "Name": "cold", "Columns": [ { "Name": "b", "ShouldApplyExpression": "'{{Table.Tier}}' = 'Hot'" } ],
              "Indexes": [ { "Name": "ix", "FilterExpression": "{{Tier}} > 0" } ] }
            """);

        var findings = Code(Run(), "SS-TOK-006");
        Assert.Multiple(() =>
        {
            Assert.That(findings, Has.Count.EqualTo(2), string.Join("\n", findings.Select(f => f.Message)));
            Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Error, Severity.Warning }), "a deploy refuses the gate, and sends the filter as written");
            Assert.That(findings[0].Message, Does.Contain("cold Columns[0] 'b'").And.Contain("{{Table.Tier}}").And.Contain("Columns[0] 'b'.ShouldApplyExpression")
                .And.Contain($"is given in {hot}").And.Contain("A deploy refuses the package"));
            Assert.That(findings[1].Message, Does.Contain("{{Tier}}").And.Contain("FilterExpression").And.Contain("reaches the server"));
        });
    }

    [Test]
    public void AnOptionalPropertyDeclaredEmpty_OnTheObjectThatReadsIt_IsNotReported()
    {
        Write(Path.Join(Tables, "hot.json"), """{ "Name": "hot", "Extensions": { "Tier": "Hot" } }""");
        Write(Path.Join(Tables, "cold.json"), """{ "Name": "cold", "Extensions": { "Tier": "" }, "Columns": [ { "Name": "b", "ShouldApplyExpression": "'{{Table.Tier}}' = 'Hot'" } ] }""");
        Assert.That(Run(), Is.Empty);
    }

    [Test]
    public void AViewsOwnGate_ReadsItsNamesOnlyWithItsPrefix()
    {
        var views = Path.Join(PackagePath, "Templates", "Main", "Indexed Views");
        Write(Path.Join(views, "v.json"), """
            { "Name": "v", "Extensions": { "Audience": "R" }, "ShouldApplyExpression": "'{{Audience}}{{IndexedView.Audience}}' <> ''" }
            """);
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("'{{Audience}}' in ShouldApplyExpression"),
            "a view's gate has no bare form, so {{Audience}} stays literal there");
    }

    // ---- SS-TOK-008: a name no token can reach, proved against the deploy's own resolver ----

    [TestCase("plain")]
    [TestCase("a.b")]
    [TestCase("x}y")]
    [TestCase("x{y")]
    [TestCase("{x")]
    [TestCase("x{{y")]
    [TestCase("n\nl")]
    [TestCase("x}}y")]
    [TestCase("x}")]
    public void Reachable_AgreesWithTheResolver(string name)
    {
        var tokens = Table.GetCustomTokens(new JObject { [name] = "VALUE" });
        var resolved = Table.TableTokenReplace("{{" + name + "}}", tokens) == "VALUE";
        Assert.That(CustomPropertyTokenCheck.Reachable(name), Is.EqualTo(resolved), $"'{name}' resolves: {resolved}");
    }

    [TestCase(99, true)]
    [TestCase(100, false)]
    public void Reachable_AgreesWithTheResolver_OnLength(int length, bool expected)
    {
        var name = new string('a', length);
        var resolved = Table.TableTokenReplace("{{" + name + "}}", Table.GetCustomTokens(new JObject { [name] = "VALUE" })) == "VALUE";
        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.EqualTo(expected));
            Assert.That(CustomPropertyTokenCheck.Reachable(name), Is.EqualTo(resolved));
        });
    }

    [Test]
    public void AnUnreachableName_IsReported_AndAReachableOneWithABraceIsNot()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "n\nl": "x", "x}y": "y", "ends}": "z" } }""");
        var findings = Code(Run(), "SS-TOK-008");
        Assert.Multiple(() =>
        {
            Assert.That(findings, Has.Count.EqualTo(2));
            Assert.That(findings.Select(f => f.Message), Has.Some.Contains("'n\\nl'").And.Some.Contains("'ends}'"));
        });
    }

    [Test]
    public void ANameReachableBare_ButTooLongWithTheTablePrefix_IsReported()
    {
        var name = new string('a', 95);
        Write(Path.Join(Tables, "t.json"), $$"""{ "Name": "t", "Extensions": { "{{name}}": "x" } }""");
        Assert.That(Code(Run(), "SS-TOK-008").Single().Message, Does.Contain("{{Table." + name + "}}").And.Contain("own gate can still read it bare"));
    }

    // ---- What SS-TOK-001 counts as defined, SS-TOK-006 must see too ----

    [Test]
    public void ANameAComponentOfAnotherTableDeclares_IsReported()
    {
        Write(Path.Join(Tables, "a.json"), """{ "Name": "a", "Columns": [ { "Name": "x", "Extensions": { "Tier": "Hot" } } ] }""");
        Write(Path.Join(Tables, "b.json"), """{ "Name": "b", "Columns": [ { "Name": "y", "ShouldApplyExpression": "'{{Table.Tier}}' = 'Hot'" } ] }""");
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("b Columns[0] 'y'").And.Contain("{{Table.Tier}}"));
    }

    [Test]
    public void AViewPrefixedNameOnlyATableDeclares_IsReported()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "Tier": "Hot" } }""");
        Write(Path.Join(PackagePath, "Templates", "Main", "Indexed Views", "v.json"),
            """{ "Name": "v", "ShouldApplyExpression": "'{{IndexedView.Tier}}' = 'Hot'" }""");
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("{{IndexedView.Tier}}"));
    }

    [Test]
    public void AScriptTokenOnlyAnotherTemplateDeclares_IsReported()
    {
        var other = Path.Join(PackagePath, "Templates", "Other", "Template.json");
        Write(other, """{ "Name": "Other", "ScriptTokens": { "Env": "prod" } }""");
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "ShouldApplyExpression": "'{{Env}}' = 'prod'" }""");
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("{{Env}}").And.Contain($"is given in {other}"));
    }

    // Query tokens are set aside before tables resolve: a custom property of the same name is the only entry, and a table
    // expression cannot read a query token at all.
    [Test]
    public void AQueryToken_NeitherWinsOverACustomProperty_NorResolvesInATable()
    {
        Write(Path.Join(PackagePath, "Product.json"), """{ "Name": "P", "ScriptTokens": { "Region": "<*Query*>SELECT 'eu'" } }""");
        Write(Path.Join(Tables, "a.json"), """{ "Name": "a", "Extensions": { "Region": "eu" } }""");
        Write(Path.Join(Tables, "b.json"), """{ "Name": "b", "ShouldApplyExpression": "'{{Region}}' = 'eu'" }""");
        var findings = Run();
        Assert.Multiple(() =>
        {
            Assert.That(Code(findings, "SS-TOK-007"), Is.Empty);
            Assert.That(Code(findings, "SS-TOK-006").Single().Message, Does.Contain("b: '{{Region}}'").And.Contain("is a query token"));
        });
    }

    // Template.Load merges the template's script tokens over the product's, then sets the query tokens aside: a template's
    // query token takes the product's plain token of the same name with it.
    [Test]
    public void ATemplatesQueryToken_HidesTheProductsPlainTokenOfThatName()
    {
        Write(Path.Join(PackagePath, "Product.json"), """{ "Name": "P", "ScriptTokens": { "Env": "prod" } }""");
        Write(Path.Join(PackagePath, "Templates", "Main", "Template.json"), """{ "Name": "Main", "ScriptTokens": { "Env": "<*Query*>SELECT 'x'" } }""");
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "ShouldApplyExpression": "'{{Env}}' = 'prod'" }""");
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("{{Env}}").And.Contain("is a query token"));
    }

    // A column's CheckExpression is substituted on SQL Server, PostgreSQL and MariaDB (a MySQL column has none); its
    // ComputedExpression only on SQL Server; its GenerationExpression on PostgreSQL, MySQL and MariaDB. A field the deploy
    // never fills is not read.
    [TestCase(Platform.SqlServer, "CheckExpression", 1)]
    [TestCase(Platform.PostgreSQL, "CheckExpression", 1)]
    [TestCase(Platform.MariaDb, "CheckExpression", 1)]
    [TestCase(Platform.MySQL, "CheckExpression", 0)]
    [TestCase(Platform.PostgreSQL, "GenerationExpression", 1)]
    [TestCase(Platform.MySQL, "GenerationExpression", 1)]
    [TestCase(Platform.SqlServer, "GenerationExpression", 0)]
    [TestCase(Platform.MySQL, "FilterExpression", 0)]
    public void TheFieldsRead_AreTheOnesThePlatformSubstitutes(Platform platform, string field, int expected)
    {
        TheFieldsRead(platform, field, expected);
    }

    // The gates of a SQL Server edge constraint and a MySQL or MariaDB full-text index take tokens, so they are read.
    [TestCase(Platform.SqlServer, "EdgeConstraints", 1)]
    [TestCase(Platform.MySQL, "FullTextIndexes", 1)]
    [TestCase(Platform.MariaDb, "FullTextIndexes", 1)]
    [TestCase(Platform.PostgreSQL, "EdgeConstraints", 0)]
    public void AComponentGateThePlatformSubstitutes_IsRead(Platform platform, string array, int expected)
    {
        Write(Path.Join(Tables, "hot.json"), """{ "Name": "hot", "Extensions": { "Keep": "yes" } }""");
        Write(Path.Join(Tables, "cold.json"), $$$"""
            { "Name": "cold", "{{{array}}}": [ { "Name": "x", "ShouldApplyExpression": "'{{Table.Keep}}' = 'yes'" } ] }
            """);
        Assert.That(Code(Run(platform), "SS-TOK-006"), Has.Count.EqualTo(expected), $"{platform} {array}");
    }

    private void TheFieldsRead(Platform platform, string field, int expected)
    {
        Write(Path.Join(Tables, "hot.json"), """{ "Name": "hot", "Extensions": { "Limit": "9" } }""");
        Write(Path.Join(Tables, "cold.json"), $$$"""
            { "Name": "cold", "Columns": [ { "Name": "b", "{{{field}}}": "b < {{Table.Limit}}" } ], "Indexes": [ { "Name": "ix", "{{{field}}}": "b < {{Table.Limit}}" } ] }
            """);
        Assert.That(Code(Run(platform), "SS-TOK-006"), Has.Count.EqualTo(expected), $"{platform} {field}");
    }

    [Test]
    public void APropertyOfThisFileReadAtTheWrongLevel_IsReported_SayingSo()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "Tier": "Hot" }, "Columns": [ { "Name": "c", "ShouldApplyExpression": "'{{Tier}}' = 'Hot'" } ] }""");
        Assert.That(Code(Run(), "SS-TOK-006").Single().Message, Does.Contain("at another level").And.Contain("Correct the prefix"));
    }

    [Test]
    public void FieldsTheDeployDoesNotSubstitute_AreNotRead()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": "t", "Extensions": { "Tier": "Hot" } }""");
        Write(Path.Join(PackagePath, "Templates", "Main", "Indexed Views", "v.json"), """
            { "Name": "v", "Definition": "SELECT '{{Table.Tier}}' AS x", "Indexes": [ { "Name": "ix", "FilterExpression": "{{Table.Tier}} > 0" } ] }
            """);
        Assert.That(Code(Run(), "SS-TOK-006"), Is.Empty, "a view's definition and an indexed-view index's filter are not substituted");
    }

    [Test]
    public void ATableFieldTheDeployDoesNotSubstitute_IsNotRead()
    {
        Write(Path.Join(Tables, "hot.json"), """{ "Name": "hot", "Extensions": { "Tier": "Hot" } }""");
        Write(Path.Join(Tables, "cold.json"), """{ "Name": "cold", "Description": "{{Tier}}", "Columns": [ { "Name": "b", "Description": "{{Table.Tier}}" } ] }""");
        Assert.That(Code(Run(), "SS-TOK-006"), Is.Empty, "a description is never substituted, so it says nothing about resolution");
    }

    [Test]
    public void AMalformedName_DoesNotStopTheCheck()
    {
        Write(Path.Join(Tables, "t.json"), """{ "Name": { "oops": 1 }, "Extensions": { "Tier": "Hot", "tier": "Cold" } }""");
        Assert.That(Code(Run(), "SS-TOK-007").Single().Message, Does.StartWith("t:"));
    }
}
