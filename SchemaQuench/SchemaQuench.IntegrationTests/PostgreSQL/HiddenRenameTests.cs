// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A declared rename (OldName) deployed by a role that holds no privilege on the old table. information_schema hides such
/// a table, so the rename was never planned: the new name was created empty, the deploy exited 0, and the data stayed in
/// a table the package no longer declared. The existence reads now use pg_catalog, which lists every table to every role.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class HiddenRenameTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "HiddenRename";

    private const string Role = "ss_hidden_rename";
    private string _password = NewPassword();

    private static string NewPassword() => "Hr" + Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS public.hr_customer");
        Exec("DROP TABLE IF EXISTS public.hr_client");
        Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Role}') THEN EXECUTE 'DROP OWNED BY {Role}'; EXECUTE 'DROP ROLE {Role}'; END IF; END $$");
        Exec("DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" = 'HiddenRename'");
    }

    [SetUp]
    public void SetUp()
    {
        DropAll();
        _password = NewPassword();
    }

    [TearDown]
    public void TearDown() => DropAll();

    // hr_client with three rows, deployed by the test role; then the package renames it to hr_customer, and the deploy role
    // can create tables and use SchemaSmith's objects but holds nothing on hr_client.
    private void ArrangeTheRename()
    {
        WritePackage("");
        WriteFile("Tables", "public.hr_client.json", """
            { "Schema": "public", "Name": "hr_client",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_hr_client", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy();
        Exec("INSERT INTO public.hr_client VALUES (1), (2), (3)");
        Exec($"""
            CREATE ROLE {Role} LOGIN PASSWORD '{_password}';
            GRANT CONNECT, TEMPORARY ON DATABASE "{MainDb}" TO {Role};
            GRANT USAGE, CREATE ON SCHEMA public TO {Role};
            GRANT USAGE ON SCHEMA "SchemaSmith" TO {Role};
            GRANT ALL ON ALL TABLES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT ALL ON ALL SEQUENCES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL PROCEDURES IN SCHEMA "SchemaSmith" TO {Role};
            """);
        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", "public.hr_client.json"));
        WriteFile("Tables", "public.hr_customer.json", """
            { "Schema": "public", "Name": "hr_customer", "OldName": "hr_client",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_hr_customer", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
    }

    private long Tables(string name) => Count($"SELECT COUNT(*) FROM pg_catalog.pg_tables WHERE schemaname = 'public' AND tablename = '{name}'");

    // The role is now shown the old table, so the rename is planned, and the engine refuses it to a role that does not own
    // the table: a loud failure in place of a silent new table.
    [Test]
    public void ARename_ByARoleWithNoPrivilegeOnTheOldTable_FailsLoudly_AndCreatesNothing()
    {
        ArrangeTheRename();

        var result = Deploy(login: (Role, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Tables("hr_customer"), Is.EqualTo(0), "no empty table under the new name");
            Assert.That(Count("SELECT COUNT(*) FROM public.hr_client"), Is.EqualTo(3), "the data stays where it is");
            Assert.That(result.Log.Any(l => l != null && l.Contains("must be owner of table hr_client")), Is.True,
                "the engine's refusal reaches the log; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
        });
    }

    // The preview by the same role shows the rename it will attempt, not a new table.
    [Test]
    public void ARenamePreview_ByARoleWithNoPrivilegeOnTheOldTable_ShowsTheRename()
    {
        ArrangeTheRename();

        var result = Deploy(whatIf: true, login: (Role, _password));

        Assert.Multiple(() =>
        {
            Assert.That(result.Log, Has.Some.Contains("ALTER TABLE \"public\".\"hr_client\" RENAME TO \"hr_customer\""), string.Join(" | ", result.Log));
            Assert.That(result.Log, Has.None.Contains("Create new table public.hr_customer"));
            Assert.That(Tables("hr_customer"), Is.EqualTo(0));
        });
    }
}
