// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A declared table the deploy role holds no privilege on, or a privilege on only some columns of: information_schema,
/// which the comparison reads, shows it none of the columns (or only some). A preview then planned to create the table or
/// add columns it already has, and a drift check of an out-of-band change to it answered "no drift". Such a table is now
/// named and the target stops before anything is compared.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class DeclaredTableVisibilityTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "DeclaredTableVisibility";

    private const string Role = "ss_table_visibility";
    private string _password = NewPassword();

    private static string NewPassword() => "Tv" + Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS public.tv_hidden");
        Exec("DROP SCHEMA IF EXISTS tv_tenant CASCADE");
        Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Role}') THEN EXECUTE 'DROP OWNED BY {Role}'; EXECUTE 'DROP ROLE {Role}'; END IF; END $$");
        Exec("DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" = 'DeclaredTableVisibility'");
    }

    [SetUp]
    public void SetUp()
    {
        DropAll();
        _password = NewPassword();
    }

    [TearDown]
    public void TearDown() => DropAll();

    // tv_hidden (id, note varchar(20)) deployed by the test role, then note widened out of band; the package is unchanged.
    // The deploy role can use SchemaSmith's objects and create in public, and holds what each case grants on tv_hidden.
    private void Arrange(string grantOnTable)
    {
        WritePackage("");
        WriteFile("Tables", "public.tv_hidden.json", """
            { "Schema": "public", "Name": "tv_hidden",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "note", "DataType": "varchar(20)", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tv_hidden", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy();
        Exec("ALTER TABLE public.tv_hidden ALTER COLUMN note TYPE varchar(50)");
        CreateRole(grantOnTable);
    }

    private void CreateRole(string grantOnTable)
    {
        Exec($"""
            CREATE ROLE {Role} LOGIN PASSWORD '{_password}';
            GRANT CONNECT, TEMPORARY ON DATABASE "{MainDb}" TO {Role};
            GRANT USAGE, CREATE ON SCHEMA public TO {Role};
            GRANT USAGE ON SCHEMA "SchemaSmith" TO {Role};
            GRANT ALL ON ALL TABLES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT ALL ON ALL SEQUENCES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL PROCEDURES IN SCHEMA "SchemaSmith" TO {Role};
            {grantOnTable}
            """);
    }

    private string Errors(DeployResult r) => string.Join(" | ", r.Log.Where(l => l != null && l.Contains("ERROR")));

    [TestCase("", false)]
    [TestCase("", true)]
    [TestCase("GRANT SELECT (id) ON public.tv_hidden TO ss_table_visibility;", false)]
    [TestCase("GRANT SELECT (id) ON public.tv_hidden TO ss_table_visibility;", true)]
    public void ADeclaredTableTheRoleCannotFullySee_StopsTheTarget_NamingTheTable(string grantOnTable, bool whatIf)
    {
        Arrange(grantOnTable);

        var result = Deploy(whatIf: whatIf, login: (Role, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains("Table public.tv_hidden exists on the target, but this account holds no privilege on it, or holds one on only some of the columns")
                                                 && l.Contains("Grant this account a privilege on the whole table (SELECT is enough)")), Is.True,
                "the refusal names the table and the grant; log: " + Errors(result));
            Assert.That(result.Log, Has.None.Contains("CREATE TABLE \"public\".\"tv_hidden\""), "nothing planned as a new table");
            Assert.That(Count("SELECT character_maximum_length FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'tv_hidden' AND column_name = 'note'"),
                Is.EqualTo(50), "the table is left as it is");
        });
    }

    // A run limited to some tables answers for them as a whole-template run does: one it cannot fully see is no "no drift".
    [TestCase("--Drift")]
    [TestCase("--WhatIf")]
    public void ARunLimitedToATableTheAccountCannotFullySee_IsRefusedByName(string mode)
    {
        Arrange("GRANT SELECT (id) ON public.tv_hidden TO ss_table_visibility;");

        var run = RunDrift(mode, new Dictionary<string, string>
        {
            ["KindleTheForge"] = "false", ["Target:Tables:0"] = "tv_hidden", ["Target:User"] = Role, ["Target:Password"] = _password,
        });

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Table public.tv_hidden exists on the target, but this account"), run.Describe());
        });
    }

    // The check read the template's own declarations: on a schema template their schema is still the literal
    // {{SchemaName}}, so it looked up a schema of that name, found nothing, and let a hidden tenant table through.
    [Test]
    public void OnASchemaTemplate_AHiddenTableInTheTenantSchema_StopsTheTarget()
    {
        Exec("CREATE SCHEMA tv_tenant");
        WritePackageWith(", \"SchemaIdentificationScript\": \"SELECT 'tv_tenant'\"", "");
        WriteFile("Tables", "tv_hidden.json", """
            { "Name": "tv_hidden",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "note", "DataType": "varchar(20)", "Nullable": true } ] }
            """);
        Deploy(schemaName: "tv_tenant");
        Exec("ALTER TABLE tv_tenant.tv_hidden ALTER COLUMN note TYPE varchar(50)");
        CreateRole("GRANT USAGE ON SCHEMA tv_tenant TO ss_table_visibility;");

        var result = Deploy(whatIf: true, login: (Role, _password), expectSuccess: false, schemaName: "tv_tenant");

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains("Table tv_tenant.tv_hidden exists on the target, but this account holds no privilege on it")), Is.True,
                "the refusal names the tenant's table; log: " + Errors(result));
            Assert.That(Count("SELECT character_maximum_length FROM information_schema.columns WHERE table_schema = 'tv_tenant' AND table_name = 'tv_hidden' AND column_name = 'note'"),
                Is.EqualTo(50), "the table is left as it is");
        });
    }

    // A table whose ShouldApplyExpression is false on this target is not deployed here; one the account cannot see must
    // not stop a deploy that would never touch it.
    [Test]
    public void AHiddenTableGatedOffOnThisTarget_DoesNotStopTheTarget()
    {
        Arrange("");
        WriteFile("Tables", "public.tv_hidden.json", """
            { "Schema": "public", "Name": "tv_hidden", "ShouldApplyExpression": "SELECT 1 = 0",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "note", "DataType": "varchar(20)", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tv_hidden", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);

        var result = Deploy(whatIf: true, login: (Role, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Log, Has.None.Contains("Table public.tv_hidden exists on the target"), "a table this target does not take was checked");
            Assert.That(result.Failure?.Error, Is.Null, "the preview did not finish: " + Errors(result));
        });
    }

    // With a privilege on the whole table the role sees every column, and the out-of-band change is planned as a modify.
    [Test]
    public void WithAPrivilegeOnTheWholeTable_TheOutOfBandChangeIsPreviewedAsAModify()
    {
        Arrange("GRANT SELECT ON public.tv_hidden TO ss_table_visibility;");

        var result = Deploy(whatIf: true, login: (Role, _password));

        Assert.That(result.Log, Has.Some.Contains("ALTER COLUMN \"note\" SET DATA TYPE varchar(20)"), Errors(result));
    }
}
