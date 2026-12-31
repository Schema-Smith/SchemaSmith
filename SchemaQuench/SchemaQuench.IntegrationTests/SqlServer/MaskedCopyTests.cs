// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A table or column replaced by a copy of itself, deployed by an account the server shows masked values. The copy then
/// held the masked values, the originals were dropped with the old table or column, and the deploy exited 0.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class MaskedCopyTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "MaskedCopy";

    private readonly string _password = "Mc!" + System.Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        Exec("IF OBJECT_ID('dbo.mc_people') IS NOT NULL DROP TABLE dbo.mc_people");
        Exec("IF USER_ID('mc_deploy') IS NOT NULL DROP USER mc_deploy");
        Exec("""
            DECLARE @s INT, @k NVARCHAR(50), @tries INT = 0
            WHILE SUSER_ID('mc_deploy') IS NOT NULL AND @tries < 20
            BEGIN
              WHILE 1 = 1
              BEGIN
                SET @s = (SELECT MIN(session_id) FROM sys.dm_exec_sessions WHERE login_name = 'mc_deploy')
                IF @s IS NULL BREAK
                SET @k = N'KILL ' + CONVERT(NVARCHAR(10), @s)
                BEGIN TRY EXEC(@k) END TRY BEGIN CATCH END CATCH
                WAITFOR DELAY '00:00:00.2'
              END
              BEGIN TRY DROP LOGIN mc_deploy END TRY BEGIN CATCH WAITFOR DELAY '00:00:00.2' END CATCH
              SET @tries += 1
            END
            """);
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    private void WriteTable(string columns, string more = "") => WriteFile("Tables", "dbo.mc_people.json", $$"""
        { "Schema": "[dbo]", "Name": "[mc_people]", {{more}} "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, {{columns}} ] }
        """);

    private const string Rebuild = """ "RebuildPolicy": { "Mode": "ALWAYS" }, """;
    private const string Email = """{ "Name": "[email]", "DataType": "VARCHAR(40)", "Nullable": true, "DataMaskFunction": "email()" }""";
    private const string Unpadded = """{ "Name": "[email]", "DataType": "VARCHAR(40)", "Nullable": true, "DataMaskFunction": "email()", "AnsiPadding": false }""";
    private const string Longer = """{ "Name": "[email]", "DataType": "VARCHAR(60)", "Nullable": true, "DataMaskFunction": "email()" }""";
    private const string LongerNoMask = """{ "Name": "[email]", "DataType": "VARCHAR(60)", "Nullable": true, "AnsiPadding": false, "DataMaskFunction": "" }""";
    private const string N = """, { "Name": "[n]", "DataType": "INT", "Nullable": true }""";
    private const string WideN = """, { "Name": "[n]", "DataType": "BIGINT", "Nullable": true }""";
    private const string Seq = """{ "Name": "[seq]", "DataType": "INT IDENTITY(1,1)", "Nullable": false, "DataMaskFunction": "default()" }""";
    private const string PlainSeq = """{ "Name": "[seq]", "DataType": "INT", "Nullable": true, "DataMaskFunction": "default()" }""";

    private void DeployThenFill(string columns, string more = "")
    {
        WritePackage("");
        WriteTable(columns, more);
        Deploy();
        Exec(columns.Contains("[seq]") ? "INSERT dbo.mc_people (id) VALUES (1), (2), (3)"
                                       : "INSERT dbo.mc_people (id, email) VALUES (1, 'ann@shop.example'), (2, 'bob@shop.example'), (3, NULL)");
    }

    // CONTROL on a schema carries UNMASK on SQL Server 2022, so the account is given the fixed roles instead.
    private DeployResult DeployAs(string rights, bool expectSuccess, bool whatIf = false)
    {
        Exec($"CREATE LOGIN mc_deploy WITH PASSWORD = '{_password}', DEFAULT_DATABASE = [{MainDb}]; CREATE USER mc_deploy FOR LOGIN mc_deploy; ALTER ROLE db_ddladmin ADD MEMBER mc_deploy; "
             + "ALTER ROLE db_datareader ADD MEMBER mc_deploy; ALTER ROLE db_datawriter ADD MEMBER mc_deploy; GRANT VIEW DEFINITION TO mc_deploy; GRANT EXECUTE TO mc_deploy; "
             + rights);
        return Deploy(login: ("mc_deploy", _password), expectSuccess: expectSuccess, whatIf: whatIf);
    }

    private string Emails() => Scalar("SELECT STUFF((SELECT ',' + ISNULL(email, 'null') FROM dbo.mc_people ORDER BY id FOR XML PATH('')), 1, 1, '')")?.ToString();
    private string Seqs() => Scalar("SELECT STUFF((SELECT ',' + CONVERT(VARCHAR(9), seq) FROM dbo.mc_people ORDER BY id FOR XML PATH('')), 1, 1, '')")?.ToString();
    private string Shape() => Scalar("SELECT STUFF((SELECT ',' + [name] + ' ' + TYPE_NAME(user_type_id) + CONVERT(VARCHAR(9), max_length) + CASE WHEN is_masked = 1 THEN ' masked' ELSE '' END + CASE WHEN is_identity = 1 THEN ' identity' ELSE '' END "
                                     + "FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.mc_people') ORDER BY column_id FOR XML PATH('')), 1, 1, '')")?.ToString();

    private const string AnyMask = "GRANT ALTER ANY MASK TO mc_deploy;";
    private const string Real = "ann@shop.example,bob@shop.example,null";

    [TestCase("", TestName = "ARebuild_WithoutUnmask_IsRefused_AndNothingChanges")]
    [TestCase("GRANT UNMASK TO mc_deploy; DENY UNMASK ON dbo.mc_people(email) TO mc_deploy", TestName = "ARebuild_WhereUnmaskIsDeniedOnTheColumn_IsRefused_AndNothingChanges")]
    [TestCase("GRANT UNMASK TO mc_deploy", TestName = "ARebuild_WithUnmask_KeepsTheValues")]
    [TestCase("GRANT UNMASK ON dbo.mc_people(email) TO mc_deploy", TestName = "ARebuild_WithUnmaskOnTheColumnAlone_KeepsTheValues")]
    public void ARebuild_NeverStoresMaskedValues(string rights)
    {
        var refused = rights.Length == 0 || rights.Contains("DENY");
        if (rights.Contains(" ON dbo") && Count("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))") < 16) Assert.Ignore("UNMASK on one column is SQL Server 2022.");
        DeployThenFill(Email + N, Rebuild);
        WriteTable(Email + WideN, Rebuild);

        var result = DeployAs(rights, expectSuccess: !refused);

        Assert.Multiple(() =>
        {
            Assert.That(Emails(), Is.EqualTo(Real));
            Assert.That(Shape(), Does.Contain("email varchar40 masked").And.Contain(refused ? "n int4" : "n bigint8"));
            if (refused) Assert.That(result.Failure?.Error, Does.Contain("[dbo].[mc_people]").And.Contain("[email]").And.Contain("UNMASK"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AReplacedColumn_NeverStoresMaskedValues(bool unmask)
    {
        DeployThenFill(Unpadded);
        WriteTable(LongerNoMask);

        var result = DeployAs(AnyMask + (unmask ? "GRANT UNMASK TO mc_deploy" : ""), expectSuccess: unmask);

        Assert.Multiple(() =>
        {
            Assert.That(Emails(), Is.EqualTo(Real));
            Assert.That(Shape(), Is.EqualTo(unmask ? "id int4,email varchar60" : "id int4,email varchar40 masked"));
            if (!unmask) Assert.That(result.Failure?.Error, Does.Contain("[dbo].[mc_people].[email]").And.Contain("UNMASK"));
        });
    }

    // The table is made with such a column first, which was a syntax error.
    [TestCase(false)]
    [TestCase(true)]
    public void AMaskedColumnThatLosesIdentity_NeverStoresMaskedValues(bool unmask)
    {
        DeployThenFill(Seq);
        Assert.That(Shape(), Is.EqualTo("id int4,seq int4 masked identity"), "setup");
        WriteTable(PlainSeq);

        var result = DeployAs(AnyMask + (unmask ? "GRANT UNMASK TO mc_deploy" : ""), expectSuccess: unmask);

        Assert.Multiple(() =>
        {
            Assert.That(Seqs(), Is.EqualTo("1,2,3"));
            Assert.That(Shape(), Is.EqualTo(unmask ? "id int4,seq int4 masked" : "id int4,seq int4 masked identity"));
            if (!unmask) Assert.That(result.Failure?.Error, Does.Contain("[dbo].[mc_people].[seq]").And.Contain("UNMASK"));
        });
    }

    [Test]
    public void AMaskedRowGuidColumn_IsCreated()
    {
        WritePackage("");
        WriteTable("""{ "Name": "[g]", "DataType": "UNIQUEIDENTIFIER ROWGUIDCOL", "Nullable": false, "DataMaskFunction": "default()" }""");

        Deploy();

        Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.mc_people') AND [name] = 'g' AND is_masked = 1 AND is_rowguidcol = 1"), Is.EqualTo(1));
    }

    // Changing the type takes the mask off, and an account that could not put it back left the values open to every reader.
    [Test]
    public void AMaskTheAccountCannotPutBack_StaysOn()
    {
        DeployThenFill(Email);
        WriteTable(Longer);

        var result = DeployAs("", expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Shape(), Is.EqualTo("id int4,email varchar40 masked"));
            Assert.That(result.Failure?.Error, Does.Contain("[dbo].[mc_people].[email]").And.Contain("ALTER ANY MASK"));
        });
    }

    [Test]
    public void AMaskedColumnMadeLonger_NeedsNoUnmask_AndKeepsItsMaskAndValues()
    {
        DeployThenFill(Email);
        WriteTable(Longer);

        DeployAs(AnyMask, expectSuccess: true);

        Assert.That((Shape(), Emails()), Is.EqualTo(("id int4,email varchar60 masked", Real)));
    }

    [TestCase(Unpadded, LongerNoMask, AnyMask, "lacks UNMASK")]
    [TestCase(Email, Longer, "", "lacks ALTER ANY MASK")]
    public void APreview_FailsWhereTheAccountLacksTheRight(string before, string after, string rights, string reason)
    {
        DeployThenFill(before);
        WriteTable(after);

        var result = DeployAs(rights, expectSuccess: false, whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.Log, Has.Some.Contains("Would refuse").And.Some.Contains(reason), string.Join("\n", result.Log));
            Assert.That(result.Failure?.Error, Does.Contain("[dbo].[mc_people].[email]").And.Contain(reason));
        });
    }
}
