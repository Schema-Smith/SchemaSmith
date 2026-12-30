// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.Settings;

namespace Schema.UnitTests.Domain;

[TestFixture]
public class UnresolvedGateTokenTests
{
    private const string Undefined = "'{{ReproEnv}}' = 'prod'";

    private static Template TemplateWith(params Table[] tables)
    {
        var template = new Template { Name = "Main" };
        template.Tables.AddRange(tables);
        return template;
    }

    private static string[] Find(Template template, Product product = null) => [.. UnresolvedGateTokens.Find(product ?? new Product(), [template]).Select(t => t.Message)];

    [Test]
    public void ATokenNothingDefines_IsNamedWithItsTable_AndOnlyOnce()
    {
        var table = new MySqlTable { Name = "Orders", ShouldApplyExpression = Undefined, Columns = [new() { Name = "Id" }, new() { Name = "Note", ShouldApplyExpression = "1 = 1" }] };

        Assert.That(Find(TemplateWith(table)), Is.EqualTo(new[]
        {
            "Template 'Main': the ShouldApplyExpression of table Orders uses {{ReproEnv}}, which has no value here"
        }), "the columns carry the table's expression too, and are not named for it");
    }

    [Test]
    public void AColumnsOwnExpression_IsNamedWithItsTable() =>
        Assert.That(Find(TemplateWith(new MySqlTable { Name = "Orders", Columns = [new() { Name = "Note", ShouldApplyExpression = Undefined }] })),
            Has.One.Items.And.Some.Contains("of column Note of table Orders uses {{ReproEnv}}"));

    // On PostgreSQL the column's CheckExpression is a check of the table's, and carries the column's expression.
    [Test]
    public void AColumnWithACheckExpression_IsNamedOnce() =>
        Assert.That(Find(TemplateWith(new PostgreSqlTable { Name = "Orders", Columns = [new PostgreSqlColumn { Name = "Note", CheckExpression = "x > 0", ShouldApplyExpression = Undefined }] })),
            Has.One.Items.And.Some.Contains("of column Note"));

    [Test]
    public void TwoTablesWithOneExpression_AreBothNamed() =>
        Assert.That(Find(TemplateWith(new MySqlTable { Name = "a", ShouldApplyExpression = Undefined }, new MySqlTable { Name = "b", ShouldApplyExpression = Undefined })), Has.Exactly(2).Items);

    [TestCase("{{ServerMajorVersion}} >= 800")]
    [TestCase("{{compatibilitylevel}} >= 160")]
    [TestCase("tags = '{{1,2},{3,4}}'")]
    [TestCase("tags = '{{a,b},{c,d}}'")]
    [TestCase("1 = 1")]
    [TestCase(null)]
    public void AnExpressionTheTargetFills_OrWithoutAToken_IsLeftAlone(string gate) =>
        Assert.That(Find(TemplateWith(new MySqlTable { Name = "Orders", ShouldApplyExpression = gate })), Is.Empty);

    [Test]
    public void SchemaName_HasAValueInASchemaTemplateOnly()
    {
        var gated = new PostgreSqlTable { Name = "Orders", ShouldApplyExpression = "'{{SchemaName}}' <> 'archive'" };
        var schemaTemplate = TemplateWith(gated);
        schemaTemplate.SchemaIdentificationScript = "SELECT 'a'";

        Assert.Multiple(() =>
        {
            Assert.That(Find(schemaTemplate), Is.Empty);
            Assert.That(Find(TemplateWith(gated)), Has.One.Items.And.Some.Contains("{{SchemaName}}"));
        });
    }

    [Test]
    public void ADefinedTokenThatIsNotReplacedThere_IsSaidToBeSo()
    {
        var template = TemplateWith();
        template.NonQueryTokens["Env"] = "prod";
        template.Events.Add(new() { Name = "nightly", ShouldApplyExpression = "'{{Env}}' = 'prod'" });

        Assert.That(Find(template), Is.EqualTo(new[] { "Template 'Main': the ShouldApplyExpression of event nightly uses {{Env}}, which is not replaced in this expression" }));
    }

    [Test]
    public void ADataDeliveryAFolderAndASetting_AreCheckedToo()
    {
        var template = TemplateWith(new MySqlTable { Name = "Orders", DataDelivery = [new() { MergeType = "Insert", ShouldApplyExpression = Undefined }] });
        template.ScriptFolders.Add(new TemplateFolder { FolderPath = "Seeds", ShouldApplyExpression = Undefined });
        template.DatabaseSettings = new SettingsFile { Settings = [new Setting { Kind = "Option", Name = "RECOVERY", ShouldApplyExpression = Undefined }] };

        Assert.That(Find(template), Has.Exactly(3).Items.And.Some.Contains("the data delivery of table Orders").And.Some.Contains("folder 'Seeds'").And.Some.Contains("setting Option 'RECOVERY'"));
    }

    // No database is selected yet where a product folder's expression runs.
    [Test]
    public void AProductFolder_HasTheServersVersionOnly()
    {
        var product = new Product();
        product.ScriptFolders.Add(new ProductFolder { FolderPath = "Jobs", ShouldApplyExpression = "{{ServerMajorVersion}} >= 16" });
        product.ScriptFolders.Add(new ProductFolder { FolderPath = "Logins", ShouldApplyExpression = "'{{CompatibilityLevel}}' = '160'" });

        Assert.That(Find(TemplateWith(), product), Is.EqualTo(new[] { "the ShouldApplyExpression of folder 'Logins' uses {{CompatibilityLevel}}, which has no value here" }));
    }
}
