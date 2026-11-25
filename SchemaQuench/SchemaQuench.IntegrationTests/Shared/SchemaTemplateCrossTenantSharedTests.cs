// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A schema template deploys the same declarations into every tenant schema it discovers. A foreign key or a DataType
/// that names one of those tenants outright makes every other tenant's copy reach into it: the deploy goes ahead and
/// warns, naming the declaration and both ways out. A table pinned to a schema is refused before anything changes. Each
/// test deploys into two tenant schemas of its own in the suite's main database.
/// </summary>
public abstract class SchemaTemplateCrossTenantSharedTests : ObjectScriptDeployFixture
{
    /// <summary>Creates the two tenant schemas and, in <paramref name="typeSchema"/>, the type <see cref="TenantTypeName"/> names.</summary>
    protected abstract string CreateTenantsSql(string first, string second, string typeSchema);
    protected abstract string DropTenantsSql(string first, string second);
    /// <summary>A schema-qualified DataType naming the type <see cref="CreateTenantsSql"/> made in <paramref name="schema"/>.</summary>
    protected abstract string TenantTypeName(string schema);
    protected abstract string CustomersJson(string schemaProperty);
    protected abstract string OrdersJson(string relatedTableSchemaProperty, string phoneType);
    protected abstract string TableCountSql(string schema);
    /// <summary>The schema of the table the foreign key on <paramref name="schema"/>'s Orders references.</summary>
    protected abstract string ForeignKeyTargetSchemaSql(string schema);
    /// <summary>A table or column name as the package declares it.</summary>
    protected abstract string Declared(string name);

    private static readonly Dictionary<string, string> NoKindle = new() { ["KindleTheForge"] = "false" };
    private readonly string _acme = "xt" + Guid.NewGuid().ToString("N")[..6] + "_acme";
    private readonly string _beta = "xt" + Guid.NewGuid().ToString("N")[..6] + "_beta";

    [SetUp]
    public void CreateTenants()
    {
        Exec(DropTenantsSql(_acme, _beta));
        Exec(CreateTenantsSql(_acme, _beta, _acme));
    }

    [TearDown]
    public void DropTenants() => Exec(DropTenantsSql(_acme, _beta));

    private void WriteTenantPackage(string customersSchemaProperty = "", string relatedTableSchemaProperty = null, string phoneType = null)
    {
        if (Directory.Exists(PackageDir)) Directory.Delete(PackageDir, true);
        var template = Path.Join(PackageDir, "Templates", "TenantBody");
        Directory.CreateDirectory(Path.Join(template, "Tables"));
        File.WriteAllText(Path.Join(PackageDir, "Product.json"), $$"""
            { "Name": "{{ProductName}}", "Platform": "{{Platform}}", "TemplateOrder": [ "TenantBody" ] }
            """);
        // Serial, so the first tenant's Customers exists before the second tenant's key references it.
        File.WriteAllText(Path.Join(template, "Template.json"), $$"""
            { "Name": "TenantBody", "DatabaseIdentificationScript": "SELECT '{{MainDb}}'",
              "SchemaIdentificationScript": "SELECT '{{_acme}}' UNION ALL SELECT '{{_beta}}'", "AllowParallel": false }
            """);
        File.WriteAllText(Path.Join(template, "Tables", "Customers.json"), CustomersJson(customersSchemaProperty));
        File.WriteAllText(Path.Join(template, "Tables", "Orders.json"),
            OrdersJson(relatedTableSchemaProperty ?? $"\"RelatedTableSchema\": \"{_acme}\",", phoneType ?? TenantTypeName(_acme)));
    }

    private static List<string> Warnings(DriftRun run) => run.Log.Where(l => l != null && l.StartsWith("WARN ")).ToList();

    private void AssertTheTwoReferencesAreWarned(DriftRun run)
    {
        var warnings = Warnings(run).Where(w => w.Contains("Template 'TenantBody'")).ToList();
        Assert.That(warnings, Has.Count.EqualTo(2), run.Describe());
        Assert.That(warnings, Has.One.Contains(Path.Join("Templates", "TenantBody", "Tables", "Orders.json"))
            .And.Contains($"names schema '{_acme}' (RelatedTableSchema '{_acme}')")
            .And.Contains($"every other tenant's copy reaches into '{_acme}'")
            .And.Contains("Remove RelatedTableSchema so each tenant's key references the table in its own schema")
            .And.Contains($"or exclude '{_acme}' from the template's SchemaIdentificationScript"), run.Describe());
        Assert.That(warnings, Has.One.Contains($"column '{Declared("Phone")}' of table '{Declared("Orders")}'")
            .And.Contains($"names schema '{_acme}'")
            .And.Contains("Qualify the type with {{SchemaName}} so each tenant uses its own"), run.Describe());
    }

    [Test]
    public void ForeignKeyAndDataTypeIntoAnotherTenant_DeployToEveryTenant_AndWarn()
    {
        WriteTenantPackage();

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.Describe());
            AssertTheTwoReferencesAreWarned(run);
            Assert.That(Count(TableCountSql(_acme)), Is.EqualTo(2), "both tables deploy to the first tenant");
            Assert.That(Count(TableCountSql(_beta)), Is.EqualTo(2), "both tables deploy to the second tenant");
            Assert.That(Scalar(ForeignKeyTargetSchemaSql(_beta))?.ToString(), Is.EqualTo(_acme),
                "the second tenant's key references the first tenant's table, which is what the warning is about");
        });
    }

    [TestCase("--WhatIf", 0)]
    [TestCase("--Drift", 5)]
    public void ForeignKeyAndDataTypeIntoAnotherTenant_WarnInAPreview_AndChangeNothing(string switches, int exitCode)
    {
        WriteTenantPackage();

        var run = RunDrift(switches, NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(exitCode), run.Describe());
            AssertTheTwoReferencesAreWarned(run);
            Assert.That(Count(TableCountSql(_acme)) + Count(TableCountSql(_beta)), Is.Zero, "a preview creates nothing");
        });
    }

    [Test]
    public void TemplateTargetsNarrowedToTheTenantNamed_WarnsThatItIsTheOnlyTenant_AndDeploysIt()
    {
        WriteTenantPackage(phoneType: "varchar(20)");

        var run = RunDrift("", new Dictionary<string, string>(NoKindle) { ["Target:TemplateTargets:TenantBody:Schemas:0"] = _acme });

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.Describe());
            Assert.That(Warnings(run).Where(w => w.Contains("Template 'TenantBody'")).ToList(), Has.Count.EqualTo(1)
                .And.One.Contains($"'{_acme}' is the only tenant this template deploys to in this database")
                .And.One.Contains("once a second tenant is added"), run.Describe());
            Assert.That(Count(TableCountSql(_acme)), Is.EqualTo(2), run.Describe());
            Assert.That(Count(TableCountSql(_beta)), Is.Zero, "TemplateTargets left the second tenant out");
        });
    }

    [Test]
    public void ForeignKeysIntoTheirOwnTenant_AndUnqualifiedTypes_DeployWithoutAWarning()
    {
        WriteTenantPackage(relatedTableSchemaProperty: "", phoneType: "varchar(20)");

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.Describe());
            Assert.That(Warnings(run).Where(w => w.Contains("Template 'TenantBody'")), Is.Empty, run.Describe());
            Assert.That(Scalar(ForeignKeyTargetSchemaSql(_beta))?.ToString(), Is.EqualTo(_beta));
        });
    }

    // The hub shape: shared tables pinned to a schema the identification script also returns. A schema template refuses
    // any Schema but {{SchemaName}} when it loads, before the product's scripts or any template run.
    [TestCase("")]
    [TestCase("--WhatIf")]
    [TestCase("--Drift")]
    public void ATablePinnedToATenant_IsRefusedBeforeAnythingChanges(string switches)
    {
        WriteTenantPackage(customersSchemaProperty: $"\"Schema\": \"{_acme}\",", relatedTableSchemaProperty: "", phoneType: "varchar(20)");

        var run = RunDrift(switches, NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Refusal, Does.Contain("Template 'TenantBody'").Or.Contain("template 'TenantBody'"), run.Describe());
            Assert.That(run.Refusal, Does.Contain($"explicit Schema='{_acme}'").And.Contain("customers").IgnoreCase, run.Describe());
            Assert.That(Count(TableCountSql(_acme)) + Count(TableCountSql(_beta)), Is.Zero, "nothing deploys to either tenant");
        });
    }
}
