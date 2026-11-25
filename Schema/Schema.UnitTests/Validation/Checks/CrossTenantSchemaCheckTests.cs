// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

/// <summary>
/// SS-TEN-001: offline, the only tenants --Validate can know are the ones a SchemaIdentificationScript spells out as
/// string literals. A foreign key or DataType naming one of them reaches across tenants.
/// </summary>
[TestFixture]
public class CrossTenantSchemaCheckTests
{
    private static Finding[] Run(Platform platform, string identification, Table table)
    {
        var product = new Product { Name = "Acme", Platform = platform, TemplateOrder = [] };
        var template = new Template { Name = "TenantBody", SchemaIdentificationScript = identification, Product = product };
        template.Tables.Add(table);
        return new CrossTenantSchemaCheck().Run(new ValidationContext(product, [template], "pkg")).ToArray();
    }

    private static SqlServerTable Orders(string relatedSchema = "{{SchemaName}}", string phoneType = "varchar(20)") => new()
    {
        Name = "Orders",
        Schema = "{{SchemaName}}",
        Columns = { new SqlServerColumn { Name = "CustomerId", DataType = "int" }, new SqlServerColumn { Name = "Phone", DataType = phoneType } },
        ForeignKeys = { new SqlServerForeignKey { Name = "FK_Orders_Customers", Columns = "CustomerId", RelatedTable = "Customers", RelatedColumns = "Id", RelatedTableSchema = relatedSchema } }
    };

    [Test]
    public void ForeignKey_IntoATenantTheScriptSpellsOut_Warns()
    {
        var findings = Run(Platform.SqlServer, "SELECT 'main' UNION ALL SELECT name FROM dbo.Tenants", Orders(relatedSchema: "main"));

        Assert.That(findings.Select(f => (f.Code, f.Severity)), Is.EqualTo(new[] { ("SS-TEN-001", Severity.Warning) }));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'TenantBody' / Table 'Orders' / FK 'FK_Orders_Customers'"));
        Assert.That(findings[0].Message, Does.Contain("RelatedTableSchema 'main'")
            .And.Contain("SchemaIdentificationScript returns 'main' as a tenant")
            .And.Contain("Remove RelatedTableSchema")
            .And.Contain("or exclude 'main' from the template's SchemaIdentificationScript"));
    }

    [Test]
    public void DataType_QualifiedWithATenantTheScriptSpellsOut_Warns()
    {
        var findings = Run(Platform.SqlServer, "SELECT N'acme' UNION ALL SELECT N'beta'", Orders(phoneType: "[ACME].[Phone]"));

        Assert.That(findings.Select(f => (f.Code, f.Severity)), Is.EqualTo(new[] { ("SS-TEN-001", Severity.Warning) }));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'TenantBody' / Table 'Orders' / Column 'Phone'"));
        Assert.That(findings[0].Message, Does.Contain("DataType '[ACME].[Phone]'").And.Contain("Qualify the type with {{SchemaName}}"));
    }

    [Test]
    public void PostgreSql_ComparesExactly()
    {
        var table = new PostgreSqlTable
        {
            Name = "orders",
            Schema = "{{SchemaName}}",
            ForeignKeys = { new PostgreSqlForeignKey { Name = "fk", Columns = "a", RelatedTable = "t", RelatedColumns = "id", RelatedTableSchema = "Acme" } }
        };
        Assert.Multiple(() =>
        {
            Assert.That(Run(Platform.PostgreSQL, "SELECT 'acme'", table), Is.Empty);
            Assert.That(Run(Platform.PostgreSQL, "SELECT 'Acme'", table).Select(f => f.Code), Is.EqualTo(new[] { "SS-TEN-001" }));
        });
    }

    [Test]
    public void Quiet_WhenTheSchemaIsNotSpelledOut_OrNotNamed()
    {
        Assert.Multiple(() =>
        {
            // The tenants come from a table, so offline there is nothing to compare with.
            Assert.That(Run(Platform.SqlServer, "SELECT name FROM dbo.Tenants", Orders(relatedSchema: "acme")), Is.Empty);
            // A literal in the script that no reference names, and a reference to a shared schema.
            Assert.That(Run(Platform.SqlServer, "SELECT name FROM dbo.Tenants WHERE kind = 'tenant'", Orders(relatedSchema: "dbo", phoneType: "common.Phone")), Is.Empty);
            // A comment is not part of the result.
            Assert.That(Run(Platform.SqlServer, "-- e.g. 'acme'\nSELECT name FROM dbo.Tenants", Orders(relatedSchema: "acme")), Is.Empty);
            Assert.That(Run(Platform.SqlServer, "SELECT 'acme'", Orders()), Is.Empty);
            // The script keeps the shared schema out of discovery, which is the way to share it.
            Assert.That(Run(Platform.SqlServer, "SELECT name FROM sys.schemas WHERE name NOT IN ('dbo', 'main')", Orders(relatedSchema: "main")), Is.Empty);
        });
    }

    [Test]
    public void Quiet_OnARegularTemplate()
    {
        Assert.That(Run(Platform.SqlServer, null, Orders(relatedSchema: "acme")), Is.Empty);
    }

    [Test]
    public void IsRegistered()
    {
        Assert.That(ValidationCheckRegistry.Default().OfType<CrossTenantSchemaCheck>(), Has.Exactly(1).Items);
    }
}
