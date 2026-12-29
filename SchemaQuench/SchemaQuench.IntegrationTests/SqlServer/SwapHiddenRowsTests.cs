// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A column replaced by a copy of itself, on a table whose security policy hides rows from the deploy account. The copy is
/// an UPDATE the policy filters, so the hidden rows' values were dropped with the old column, and the deploy exited 0.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class SwapHiddenRowsTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "SwapHidden";

    private const string Identity = """{ "Name": "[seq]", "DataType": "INT IDENTITY(1,1)", "Nullable": false }""";

    private void DropAll()
    {
        Exec("IF OBJECT_ID('dbo.sh_by_tenant') IS NOT NULL EXEC('DROP SECURITY POLICY dbo.sh_by_tenant')");
        Exec("IF OBJECT_ID('sh_sec.sh_by_tenant') IS NOT NULL EXEC('DROP SECURITY POLICY sh_sec.sh_by_tenant')");
        Exec("IF SCHEMA_ID('sh_sec') IS NOT NULL DROP SCHEMA sh_sec");
        Exec("DECLARE @kill NVARCHAR(MAX) = N''; SELECT @kill += CONCAT(N'KILL ', session_id, N'; ') FROM sys.dm_exec_sessions WHERE login_name = N'sh_deploy'; EXEC(@kill); DECLARE @tries INT = 0; WHILE @tries < 100 AND EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'sh_deploy') BEGIN SET @tries += 1; WAITFOR DELAY '00:00:00.1' END");
        Exec("IF USER_ID('sh_deploy') IS NOT NULL DROP USER sh_deploy");
        Exec("IF SUSER_ID('sh_deploy') IS NOT NULL DROP LOGIN sh_deploy");
        Exec("IF OBJECT_ID('dbo.sh_orders') IS NOT NULL DROP TABLE dbo.sh_orders");
        Exec("IF OBJECT_ID('dbo.sh_tenant') IS NOT NULL DROP FUNCTION dbo.sh_tenant");
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    private void WriteTable(string column) => WriteFile("Tables", "dbo.sh_orders.json", $$"""
        { "Schema": "[dbo]", "Name": "[sh_orders]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[tenant]", "DataType": "CHAR(2)", "Nullable": false }, {{column}} ] }
        """);

    // Six rows, three to each tenant. The policy's predicate reads no column that changes.
    private void ArrangeTheTable(string column, string insert, string visibleTenant, string schemaBinding)
    {
        WritePackage("");
        WriteTable(column);
        Deploy();
        Exec(insert);
        Exec("CREATE FUNCTION dbo.sh_tenant(@t CHAR(2)) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @t = '" + visibleTenant + "'");
        Exec($"CREATE SECURITY POLICY dbo.sh_by_tenant ADD FILTER PREDICATE dbo.sh_tenant(tenant) ON dbo.sh_orders WITH (STATE = ON, SCHEMABINDING = {schemaBinding})");
    }

    private string Stored(string expression)
    {
        Exec("ALTER SECURITY POLICY dbo.sh_by_tenant WITH (STATE = OFF)");
        return Scalar($"SELECT STUFF((SELECT ',' + {expression} FROM dbo.sh_orders ORDER BY id FOR XML PATH('')), 1, 1, '')")?.ToString();
    }

    private long PolicyIsOn() => Count("SELECT COUNT(*) FROM sys.security_policies WHERE [name] = 'sh_by_tenant' AND is_enabled = 1");

    [TestCase("t9", "OFF", "true", TestName = "ASwappedColumn_KeepsItsValues_WhenEveryRowIsHidden")]
    [TestCase("t1", "OFF", "true", TestName = "ASwappedColumn_KeepsItsValues_WhenHalfTheRowsAreHidden")]
    [TestCase("t9", "ON", "true", TestName = "ASwappedColumn_KeepsItsValues_UnderASchemaBoundPolicyOnAnotherColumn")]
    [TestCase("t9", "OFF", "false", TestName = "ASwappedColumnThatStaysNotNull_IsSwapped_WhenEveryRowIsHidden")]
    public void AColumnThatLosesIdentity_KeepsItsValues(string visibleTenant, string schemaBinding, string nullable)
    {
        ArrangeTheTable(Identity, "INSERT dbo.sh_orders (id, tenant) VALUES (1,'t1'), (2,'t2'), (3,'t1'), (4,'t2'), (5,'t1'), (6,'t2')", visibleTenant, schemaBinding);
        WriteTable($$"""{ "Name": "[seq]", "DataType": "INT", "Nullable": {{nullable}} }""");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(PolicyIsOn(), Is.EqualTo(1));
            Assert.That(Stored("ISNULL(CONVERT(VARCHAR(9), seq), 'lost')"), Is.EqualTo("1,2,3,4,5,6"));
            Assert.That(Count("SELECT COUNT(*) FROM sys.identity_columns WHERE [object_id] = OBJECT_ID('dbo.sh_orders')"), Is.EqualTo(0), "the column was swapped");
        });
    }

    // Added with a temporary empty default, so a row the copy did not reach would hold '' and break nothing.
    [Test]
    public void AnUnpaddedColumn_KeepsItsValues_WhenEveryRowIsHidden()
    {
        ArrangeTheTable("""{ "Name": "[code]", "DataType": "VARCHAR(10)", "Nullable": false, "AnsiPadding": false }""",
                        "INSERT dbo.sh_orders (id, tenant, code) VALUES (1,'t1','a'), (2,'t2','b'), (3,'t1','c')", "t9", "OFF");
        WriteTable("""{ "Name": "[code]", "DataType": "VARCHAR(20)", "Nullable": false, "AnsiPadding": false }""");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(PolicyIsOn(), Is.EqualTo(1));
            Assert.That(Stored("code"), Is.EqualTo("a,b,c"));
        });
    }

    // An account with rights on the schemas alone is shown no policy at all, and one in db_ddladmin sees a policy it may not alter.
    [TestCase("GRANT CONTROL ON SCHEMA::dbo TO sh_deploy", "a security policy hides them", TestName = "AnAccountThatCannotSeeThePolicy_IsRefused_AndNothingChanges")]
    [TestCase("ALTER ROLE db_ddladmin ADD MEMBER sh_deploy; GRANT CONTROL ON SCHEMA::dbo TO sh_deploy", "sh_by_tenant", TestName = "AnAccountThatCannotAlterThePolicy_IsRefused_AndNothingChanges")]
    public void AnAccountWithoutTheRights_ChangesNothing(string grants, string says)
    {
        ArrangeTheTable(Identity, "INSERT dbo.sh_orders (id, tenant) VALUES (1,'t1'), (2,'t2')", "t9", "OFF");
        Exec("CREATE SCHEMA sh_sec");
        Exec("DROP SECURITY POLICY dbo.sh_by_tenant");
        Exec("CREATE SECURITY POLICY sh_sec.sh_by_tenant ADD FILTER PREDICATE dbo.sh_tenant(tenant) ON dbo.sh_orders WITH (STATE = ON, SCHEMABINDING = OFF)");
        var password = "Sh!" + System.Guid.NewGuid().ToString("N")[..20];
        Exec($"CREATE LOGIN sh_deploy WITH PASSWORD = '{password}', DEFAULT_DATABASE = [{MainDb}]; CREATE USER sh_deploy FOR LOGIN sh_deploy; GRANT CREATE TABLE TO sh_deploy; GRANT SELECT ON sys.sql_expression_dependencies TO sh_deploy; GRANT CONTROL ON SCHEMA::SchemaSmith TO sh_deploy; IF SCHEMA_ID('cdc') IS NOT NULL GRANT SELECT ON SCHEMA::cdc TO sh_deploy; {grants}");
        WriteTable("""{ "Name": "[seq]", "DataType": "INT", "Nullable": true }""");

        var result = Deploy(login: ("sh_deploy", password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error ?? "the deploy went ahead", Does.Contain(says));
            Assert.That(PolicyIsOn(), Is.EqualTo(1));
            Assert.That(Scalar("SELECT STUFF((SELECT ',' + [name] FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.sh_orders') ORDER BY column_id FOR XML PATH('')), 1, 1, '')"),
                        Is.EqualTo("id,tenant,seq"), "no half-made column is left behind");
            Exec("ALTER SECURITY POLICY sh_sec.sh_by_tenant WITH (STATE = OFF)");
            Assert.That(Count("SELECT COUNT(seq) FROM dbo.sh_orders"), Is.EqualTo(2));
        });
    }
}
