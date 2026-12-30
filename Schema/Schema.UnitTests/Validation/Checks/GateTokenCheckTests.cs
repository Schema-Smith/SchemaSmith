// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Domain;
using Schema.Isolators;
using Schema.Validation;

namespace Schema.UnitTests.Validation.Checks;

/// <summary>--Validate, over a package on disk, reports every token in a ShouldApplyExpression that a deploy refuses.</summary>
[TestFixture]
[NonParallelizable]
public class GateTokenCheckTests
{
    private string _package;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _package = Path.Join(Path.GetTempPath(), $"GateTokens_{Guid.NewGuid():N}");
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["SchemaPackagePath"] = _package }).Build());
        Write("Product.json", Product("MySQL"));
        Write("Templates/Main/Template.json", Template());
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        if (Directory.Exists(_package)) Directory.Delete(_package, true);
    }

    private const string Gate = "\"ShouldApplyExpression\": \"'{{Env}}' = 'prod'\"";

    private static string Product(string platform, string more = "") =>
        $$"""{ "Name": "P", "Platform": "{{platform}}", "TemplateOrder": [ "Main" ]{{more}} }""";

    private static string Template(string more = "") =>
        $$"""{ "Name": "Main", "DatabaseIdentificationScript": "SELECT 'db'"{{more}} }""";

    private const string DefinesEnv = ", \"ScriptTokens\": { \"Env\": \"prod\" }";

    private void Write(string file, string json)
    {
        var path = Path.Join(_package, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private (IReadOnlyList<UnresolvedGateToken> Refused, List<Finding> Errors) Ask()
    {
        LoadedPackage loaded = null;
        var findings = new SchemaPackageValidator(() => loaded = PackageLoader.LoadPackage(), ValidationCheckRegistry.Default()).Validate(_package).Findings.ToList();
        return (UnresolvedGateTokens.Find(loaded.Product, loaded.Templates), findings.Where(f => f.Severity == Severity.Error && f.Code.StartsWith("SS-TOK")).ToList());
    }

    private void AssertReportedOnce(string file, string code, string says)
    {
        var (refused, errors) = Ask();

        Assert.That(refused, Has.Count.EqualTo(1), "setup: a deploy refuses the package");
        Assert.That(errors.Select(f => f.Code), Is.EqualTo(new[] { code }), string.Join("\n", errors));
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFullPath(errors[0].Location), Is.EqualTo(Path.GetFullPath(Path.Join(_package, file))));
            Assert.That(errors[0].Message, Does.Contain(says));
        });
    }

    private const string Table = "Templates/Main/Tables/t.json";
    private const string Columns = "\"Columns\": [ { \"Name\": \"id\", \"DataType\": \"INT\", \"Nullable\": false } ]";

    [Test]
    public void ATokenNothingDefines_IsTheUndefinedTokenOnly()
    {
        Write(Table, $$"""{ "Name": "t", {{Gate}}, {{Columns}} }""");

        AssertReportedOnce(Table, "SS-TOK-001", "{{Env}}");
    }

    [Test]
    public void ATokenOnlyAnotherTableGives_IsReportedAsThat()
    {
        Write("Templates/Main/Tables/other.json", $$"""{ "Name": "other", "Extensions": { "Env": "prod" }, {{Columns}} }""");
        Write(Table, $$"""{ "Name": "t", {{Gate}}, {{Columns}} }""");

        AssertReportedOnce(Table, "SS-TOK-006", "{{Env}}");
    }

    [Test]
    public void ABuiltInWithoutAValueThere_IsReported()
    {
        Write(Table, $$$"""{ "Name": "t", "ShouldApplyExpression": "'{{BranchName}}' = 'main'", {{{Columns}}} }""");

        AssertReportedOnce(Table, "SS-TOK-010", "table t (");
    }

    [Test]
    public void ANameThatIsNoIdentifier_IsReported()
    {
        Write(Table, $$$"""{ "Name": "t", "ShouldApplyExpression": "'{{My-Env}}' = 'prod'", {{{Columns}}} }""");

        AssertReportedOnce(Table, "SS-TOK-010", "{{My-Env}}");
    }

    [Test]
    public void AnEvent_IsReported()
    {
        const string file = "Templates/Main/Events/e.json";
        Write("Templates/Main/Template.json", Template(DefinesEnv));
        Write(file, $$"""{ "Name": "e", "ScheduleType": "EVERY", "Interval": "1 DAY", "Definition": "DO 1", {{Gate}} }""");

        AssertReportedOnce(file, "SS-TOK-010", "event e");
    }

    [Test]
    public void ADataDelivery_IsReported()
    {
        Write("Templates/Main/Template.json", Template(DefinesEnv));
        Write(Table, $$"""{ "Name": "t", {{Columns}}, "DataDelivery": { "ContentFile": "t.tabledata", "MergeType": "Insert", {{Gate}} } }""");

        AssertReportedOnce(Table, "SS-TOK-010", "the data delivery of table t");
    }

    [Test]
    public void AFolderOfTheTemplate_IsReported()
    {
        const string file = "Templates/Main/Template.json";
        Write(file, Template(""", "ScriptFolders": [ { "FolderPath": "Seeds", "QuenchSlot": "After", "ShouldApplyExpression": "'{{BranchName}}' = 'main'" } ]"""));

        AssertReportedOnce(file, "SS-TOK-010", "folder 'Seeds'");
    }

    // No database is selected yet where it is evaluated.
    [Test]
    public void AFolderOfTheProduct_IsReported()
    {
        Write("Product.json", Product("MySQL", """, "ScriptFolders": [ { "FolderPath": "Jobs", "QuenchSlot": "After", "ShouldApplyExpression": "{{CompatibilityLevel}} > 1" } ]"""));

        AssertReportedOnce("Product.json", "SS-TOK-010", "folder 'Jobs'");
    }

    // A setting's expression is evaluated without the server's version.
    [Test]
    public void ASetting_IsReported()
    {
        const string file = "Templates/Main/DatabaseSettings.json";
        Write("Product.json", Product("SqlServer"));
        Write(file, """{ "Settings": [ { "Kind": "Option", "Name": "RECOVERY", "Value": "SIMPLE", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "{{ServerMajorVersion}} > 15" } ] }""");

        AssertReportedOnce(file, "SS-TOK-010", "RECOVERY");
    }

    [Test]
    public void AnExpressionTheDeployCanEvaluate_IsNotReported()
    {
        Write("Templates/Main/Template.json", Template(DefinesEnv));
        Write(Table, $$$"""{ "Name": "t", {{{Gate}}}, {{{Columns}}}, "DataDelivery": { "ContentFile": "t.tabledata", "MergeType": "Insert", "ShouldApplyExpression": "{{ServerMajorVersion}} >= 800" } }""");

        var (refused, errors) = Ask();

        Assert.That(refused.Select(t => t.Message).Concat(errors.Select(f => f.Message)), Is.Empty);
    }
}
