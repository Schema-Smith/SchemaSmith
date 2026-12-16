// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Schema.Validation;

namespace SchemaQuench.IntegrationTests.Validate;

/// <summary>
/// A schema template whose SchemaIdentificationScript returns a hub schema ('main') along with the tenants read from a
/// table, and whose Orders table has a foreign key and a column type in 'main' (<c>CrossTenantSchemaCheck</c>,
/// SS-TEN-001), against a real on-disk package. A foreign key into a shared schema the script does not return is quiet,
/// and so, on PostgreSQL, is a quoted "Main", which is a different schema there.
/// </summary>
[TestFixture]
[Category("Validate")]
public class ValidateCrossTenantSchemaTests : ValidateFixtureTestBase
{
    [TestCase("SqlServer", "FK_Orders_Customers", "Phone")]
    [TestCase("PostgreSQL", "fk_orders_customers", "tier")]
    public void Validate_ReferencesIntoATenantTheScriptSpellsOut_WarnWithoutFailingTheRun(string engine, string foreignKey, string column)
    {
        var result = RunValidate(FixturePath("CrossTenantSchema", engine));
        var describe = string.Join("\n", result.Findings.Select(f => $"{f.Severity} {f.Code} {f.Location}: {f.Message}"));

        var tenant = result.Findings.Where(f => f.Code == "SS-TEN-001").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(tenant.Select(f => f.Severity), Is.EqualTo(new[] { Severity.Warning, Severity.Warning }), describe);
            Assert.That(tenant, Has.One.Matches<Finding>(f => f.Location.Contains($"FK '{(engine == "SqlServer" ? $"[{foreignKey}]" : foreignKey)}'")
                && f.Message.Contains("SchemaIdentificationScript returns 'main' as a tenant")
                && f.Message.Contains("or exclude 'main' from the template's SchemaIdentificationScript")), describe);
            Assert.That(tenant, Has.One.Matches<Finding>(f => f.Location.Contains($"Column '{(engine == "SqlServer" ? $"[{column}]" : column)}'")
                && f.Message.Contains("Qualify the type with {{SchemaName}}")), describe);
            Assert.That(result.HasErrors, Is.False, describe);
        });
    }
}
