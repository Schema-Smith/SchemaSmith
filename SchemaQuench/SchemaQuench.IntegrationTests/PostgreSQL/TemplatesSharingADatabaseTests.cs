// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
public class TemplatesSharingADatabaseTests : TemplatesSharingADatabaseSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string ProductPlatform => "PostgreSQL";
    protected override string AdminDatabase => "postgres";
    protected override string DatabaseColumn => "table_catalog";
    protected override string IdentificationScript => "SELECT datname FROM pg_database WHERE datname = '{{ShareDB}}'";
    protected override string CurrentDatabaseScript => "SELECT current_database()";
    protected override string TableFileName(string table) => $"public.{table}.json";
    protected override string TableJson(string table) => $$"""
        { "Schema": "public", "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false }, { "Name": "code", "DataType": "TEXT", "Nullable": true } ],
          "Indexes": [ { "Name": "pk_{{table}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                       { "Name": "ix_{{table}}_code", "IndexColumns": "code" } ] }
        """;
    protected override string Qualified(string table) => $"public.{table}";

    // PostgreSQL records the template that owns a table; a moved table's rows follow it, so that template's own
    // PreventDrop refresh and prunes see them.
    [Test]
    public void AMovedTablesOwnershipRows_NameTheTemplateThatNowDeclaresIt()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(Scalar(Db, """
            SELECT string_agg(DISTINCT template_name, ',') FROM "SchemaSmith"."ProductOwnership"
             WHERE "TableName" = 'p_b'
            """), Is.EqualTo("Tenant"), "the table's row and its index rows");
    }

    // P_A in another template is another table, and was taken for the one that stays behind.
    [Test]
    public void ThePackagesLastTableRemoved_IsNamed_BesideATableApartOnlyInCase()
    {
        Deploy("v1", ("Main", ["p_a"]));

        Deploy("v2", ("Main", []), ("Tenant", ["P_A"]));

        Assert.That(WarningsNaming("declares no table"), Has.Count.EqualTo(1).And.All.Contain("public.p_a"));
    }

    // PostgreSQL stores the first 63 bytes, and the ownership row holds the stored name.
    [Test]
    public void AnotherTemplatesTableWithALongName_KeepsItsRows()
    {
        var name = "p_" + new string('x', 60) + "_the_end";
        var stored = name[..63];
        Deploy("v1", ("Main", [name]), ("Tenant", ["p_b"]));
        AddRow(stored);

        Deploy("v2", ["Tenant"], ("Main", [name]), ("Tenant", ["p_b"]));

        Assert.That(TableExists(stored) ? Rows(stored) : -1, Is.EqualTo(1));
    }

    [Test]
    public void ATemplateWithoutTables_SaysNothingOfAnotherTemplatesTableWithALongName()
    {
        var name = "p_" + new string('x', 60) + "_the_end";
        Deploy("v1", ("Main", [name]), ("Tenant", ["p_b"]));

        Deploy("v2", ("Main", [name]), ("Tenant", []));

        Assert.That(WarningsNaming("declares no table"), Is.Empty);
    }

    protected override string CreateDatabaseSql(string db) => $"CREATE DATABASE {db}";
    // WITH (FORCE) is PostgreSQL 13+; the floor is 12.
    protected override string DropDatabaseSql(string db) =>
        $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{db}' AND pid <> pg_backend_pid();\nDROP DATABASE IF EXISTS {db}";
}
