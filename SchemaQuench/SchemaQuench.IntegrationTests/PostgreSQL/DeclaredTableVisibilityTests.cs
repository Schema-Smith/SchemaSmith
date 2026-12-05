// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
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

    // With a privilege on the whole table the role sees every column, and the out-of-band change is planned as a modify.
    [Test]
    public void WithAPrivilegeOnTheWholeTable_TheOutOfBandChangeIsPreviewedAsAModify()
    {
        Arrange("GRANT SELECT ON public.tv_hidden TO ss_table_visibility;");

        var result = Deploy(whatIf: true, login: (Role, _password));

        Assert.That(result.Log, Has.Some.Contains("ALTER COLUMN \"note\" SET DATA TYPE varchar(20)"), Errors(result));
    }
}
