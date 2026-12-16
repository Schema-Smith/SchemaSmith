// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A domain declared over an enum the same package declares. Domains were deployed before enums, so the first deploy of
/// such a package failed with the enum not found.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class DeclaredTypeOrderTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "DeclaredTypeOrder";

    private const string Schema = "dto_types";

    [SetUp]
    public void CreateSchema() => Exec($"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema};");

    [TearDown]
    public void DropSchema() => Exec($"DROP SCHEMA IF EXISTS {Schema} CASCADE;");

    [Test]
    public void ADomainOverADeclaredEnum_DeploysOnTheFirstRun()
    {
        WritePackage("", "Enum Types", "Domain Types");
        WriteFile("Enum Types", "tier.json", $$"""{ "Schema": "{{Schema}}", "Name": "tier", "Values": [ "basic", "gold" ] }""");
        WriteFile("Domain Types", "premium_tier.json", $$"""
            { "Schema": "{{Schema}}", "Name": "premium_tier", "DataType": "{{Schema}}.tier",
              "CheckConstraints": [ { "Name": "not_basic", "Expression": "VALUE <> 'basic'::{{Schema}}.tier" } ] }
            """);
        WriteFile("Tables", "accounts.json", $$"""
            { "Schema": "{{Schema}}", "Name": "accounts",
              "Columns": [ { "Name": "account_id", "DataType": "integer", "Nullable": false },
                           { "Name": "level", "DataType": "{{Schema}}.premium_tier", "Nullable": true } ] }
            """);

        Deploy();

        Assert.That(Scalar($@"
SELECT b.typname FROM pg_type d JOIN pg_type b ON b.oid = d.typbasetype
 WHERE d.typname = 'premium_tier' AND d.typnamespace = '{Schema}'::regnamespace")?.ToString(), Is.EqualTo("tier"),
            "the domain is created over the package's enum");
        Assert.That(Scalar($"SELECT format_type(atttypid, NULL) FROM pg_attribute WHERE attrelid = '{Schema}.accounts'::regclass AND attname = 'level'")?.ToString(),
            Is.EqualTo($"{Schema}.premium_tier"), "the table's column is of the domain");
    }
}
