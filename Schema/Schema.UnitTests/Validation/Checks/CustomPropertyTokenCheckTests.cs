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

    private List<Finding> Run() =>
        new CustomPropertyTokenCheck().Run(new ValidationContext(new Product { Name = "P", Platform = Platform.SqlServer }, new List<Template>(), PackagePath)).ToList();

    private static List<Finding> Code(IEnumerable<Finding> findings, string code) => findings.Where(f => f.Code == code).ToList();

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
            Assert.That(findings.Select(f => f.Severity), Is.All.EqualTo(Severity.Warning));
            Assert.That(findings[0].Message, Does.Contain("cold Columns[0] 'b'").And.Contain("{{Table.Tier}}").And.Contain("Columns[0] 'b'.ShouldApplyExpression")
                .And.Contain($"declared in {hot}").And.Contain("a gate reads as false"));
            Assert.That(findings[1].Message, Does.Contain("{{Tier}}").And.Contain("FilterExpression"));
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
        Assert.That(Code(Run(), "SS-TOK-008").Single().Message, Does.Contain("{{Table." + name + "}}"));
    }
}
