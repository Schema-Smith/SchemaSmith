// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A declared table hidden from the deploy account (denied VIEW DEFINITION) reads as absent to OBJECT_ID: a preview planned
/// to create a table that is there, and a drift check counted it as one to create. Such a table is now named and the target
/// stops before anything is compared. Once any right shows a table, every column of it shows, so only a wholly hidden table
/// is looked for.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class DeclaredTableVisibilityTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "DeclaredTableVisibility";

    private const string Login = "ss_table_visibility";
    private readonly string _password = "Tv!" + Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS [dbo].[tv_hidden]");
        Exec($"""
            DECLARE @id INT, @kill NVARCHAR(30);
            DECLARE sessions CURSOR LOCAL FAST_FORWARD FOR SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'{Login}';
            OPEN sessions;
            FETCH NEXT FROM sessions INTO @id;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @kill = N'KILL ' + CAST(@id AS NVARCHAR(10));
                BEGIN TRY EXEC (@kill); END TRY
                BEGIN CATCH IF ERROR_NUMBER() <> 6106 THROW; END CATCH
                FETCH NEXT FROM sessions INTO @id;
            END
            CLOSE sessions;
            DEALLOCATE sessions;
            DECLARE @waits INT = 0;
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'{Login}') AND @waits < 100
            BEGIN
                WAITFOR DELAY '00:00:00.100';
                SET @waits += 1;
            END
            """);
        Exec($"IF USER_ID('{Login}') IS NOT NULL DROP USER [{Login}]");
        Exec($"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
        Exec("DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'DeclaredTableVisibility'");
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    private void Arrange(bool hidden)
    {
        WritePackage("");
        WriteFile("Tables", "tv_hidden.json", """
            { "Name": "[tv_hidden]", "Schema": "[dbo]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_tv_hidden]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        Deploy();
        Exec($"""
            CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF;
            CREATE USER [{Login}] FOR LOGIN [{Login}];
            ALTER ROLE db_datareader ADD MEMBER [{Login}];
            ALTER ROLE db_datawriter ADD MEMBER [{Login}];
            ALTER ROLE db_ddladmin ADD MEMBER [{Login}];
            GRANT VIEW DEFINITION TO [{Login}];
            GRANT EXECUTE TO [{Login}];
            """);
        if (hidden) Exec($"DENY VIEW DEFINITION ON dbo.tv_hidden TO [{Login}]");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ADeclaredTableHiddenFromTheAccount_StopsTheTarget_NamingTheTable(bool whatIf)
    {
        Arrange(hidden: true);

        var result = Deploy(whatIf: whatIf, login: (Login, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains("Table [dbo].[tv_hidden] exists on the target, but this account cannot see it")
                                                 && l.Contains("Grant this account VIEW DEFINITION on it")), Is.True,
                "the refusal names the table and the grant; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.Contains("ERROR"))));
            Assert.That(result.Log, Has.None.Contains("Adding new table [dbo].[tv_hidden]"), "nothing planned as a new table");
            // A refusal logged while the deploy carried on would pass the two checks above.
            Assert.That(result.Failure?.Error ?? "(the target did not stop)", Does.Contain("[dbo].[tv_hidden]"), "the target stops on the refusal");
            Assert.That(Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tv_hidden')"), Is.EqualTo(1), "the table is left as it is");
        });
    }

    // A run limited to some tables answers for them as a whole-template run does: one it cannot fully see is no "no drift".
    [TestCase("--Drift")]
    [TestCase("--WhatIf")]
    public void ARunLimitedToATableTheAccountCannotFullySee_IsRefusedByName(string mode)
    {
        Arrange(hidden: true);

        var run = RunDrift(mode, new Dictionary<string, string>
        {
            ["KindleTheForge"] = "false", ["Target:Tables:0"] = "tv_hidden", ["Target:User"] = Login, ["Target:Password"] = _password,
        });

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Table [dbo].[tv_hidden] exists on the target, but this account"), run.Describe());
        });
    }

    [Test]
    public void ADeclaredTableTheAccountCanSee_Deploys()
    {
        Arrange(hidden: false);

        var result = Deploy(login: (Login, _password));

        Assert.That(result.Log, Has.None.Contains("exists on the target, but this account cannot see"));
    }
}
