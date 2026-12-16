// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A datafix deploy (UpdateTables false) as the documented least-privilege login. The run recorded the expression map
/// and read the change audit regardless, so the login's missing rights on SchemaSmith's own objects were logged as
/// errors on every run although the fix applied.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class DatafixLeastPrivilegeTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "DatafixLeastPrivilege";

    private const string Login = "ss_datafix_lp";
    private readonly string _password = "Df!" + Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        // The deploys leave the login's pooled connections open, and a connected login cannot be dropped.
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS [dbo].[df_price]");
        Exec($"IF SCHEMA_ID('df_lp') IS NOT NULL DROP SCHEMA [df_lp]");
        // Clearing the pool closes the connections, but the server can still hold the session when the DROP LOGIN arrives.
        // A session can also end between the SELECT and its KILL (error 6106), which is the outcome we wanted.
        Exec($"""
            DECLARE @id INT, @kill NVARCHAR(30), @error NVARCHAR(4000);
            DECLARE sessions CURSOR LOCAL FAST_FORWARD FOR
                SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'{Login}';
            OPEN sessions;
            FETCH NEXT FROM sessions INTO @id;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @kill = N'KILL ' + CAST(@id AS NVARCHAR(10));
                BEGIN TRY
                    EXEC (@kill);
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() <> 6106
                    BEGIN
                        SET @error = ERROR_MESSAGE();
                        RAISERROR(N'%s', 16, 1, @error);
                    END
                END CATCH
                FETCH NEXT FROM sessions INTO @id;
            END
            CLOSE sessions;
            DEALLOCATE sessions;
            -- KILL returns before the session has gone, and DROP LOGIN refuses a login still connected (15434).
            DECLARE @waits INT = 0;
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'{Login}') AND @waits < 100
            BEGIN
                WAITFOR DELAY '00:00:00.100';
                SET @waits += 1;
            END
            """);
        Exec($"IF USER_ID('{Login}') IS NOT NULL DROP USER [{Login}]");
        Exec($"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
        Exec("DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'DatafixLeastPrivilege'");
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    private void ArrangeTheDatafix(bool withTrackingGrants)
    {
        WritePackage("""{ "FolderPath": "Before", "QuenchSlot": "Before" }""", "Before");
        WriteFile("Tables", "df_price.json", """
            { "Name": "[df_price]", "Schema": "[dbo]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[price]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_df_price]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        Deploy();
        Exec("INSERT INTO dbo.df_price VALUES (1, 10)");
        Exec($"""
            CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF;
            CREATE USER [{Login}] FOR LOGIN [{Login}];
            EXEC('CREATE SCHEMA [df_lp] AUTHORIZATION [{Login}]');
            GRANT SELECT, INSERT, UPDATE ON SCHEMA::dbo TO [{Login}];
            GRANT CREATE TABLE TO [{Login}];
            GRANT EXECUTE ON SCHEMA::dbo TO [{Login}];
            """);
        if (withTrackingGrants)
            Exec($"GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts TO [{Login}]");
        WriteFile("Before", "fix-price.sql", "UPDATE dbo.df_price SET price = price + 1 WHERE id = 1");
    }

    [Test]
    public void ADatafixDeploy_AsTheDocumentedAccount_AppliesTheFixOnce_AndLogsNoBookkeepingErrors()
    {
        ArrangeTheDatafix(withTrackingGrants: true);

        var result = Deploy(updateTables: false, login: (Login, _password));
        var again = Deploy(updateTables: false, login: (Login, _password));

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT price FROM dbo.df_price WHERE id = 1"), Is.EqualTo(11), "the fix applied, once: the second deploy found it recorded");
            Assert.That(result.Log.Concat(again.Log).Where(IsBookkeepingError), Is.Empty, "a run that updates no tables does not touch SchemaSmith's other tables");
        });
    }

    // Without rights on the run-once record the read failed silently, so every deploy ran the fix again.
    [Test]
    public void ADatafixDeploy_ThatCannotReadTheRunOnceRecord_StopsBeforeRunningTheFix()
    {
        ArrangeTheDatafix(withTrackingGrants: false);

        var result = Deploy(updateTables: false, login: (Login, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT price FROM dbo.df_price WHERE id = 1"), Is.EqualTo(10), "the fix did not run, so it cannot run twice");
            Assert.That(result.Log.Any(l => l != null && l.Contains("CompletedMigrationScripts") && l.Contains("would run again")), Is.True,
                "the stop names the table and why; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
        });
    }

    // A preview runs no script and records nothing, so reading the run-once record is enough: it was refused for want of
    // INSERT, as a deploy is.
    [Test]
    public void APreview_ThatMayOnlyReadTheRunOnceRecord_RunsAndAppliesNothing()
    {
        ArrangeTheDatafix(withTrackingGrants: false);
        Exec($"GRANT SELECT ON SchemaSmith.CompletedMigrationScripts TO [{Login}]");

        var preview = Deploy(whatIf: true, updateTables: false, login: (Login, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure?.Error, Is.Null, "the preview was refused although it may read the record: "
                + string.Join(" | ", preview.Log.Where(l => l != null && l.StartsWith("ERROR"))));
            Assert.That(Count("SELECT price FROM dbo.df_price WHERE id = 1"), Is.EqualTo(10), "a preview applied the fix");
        });
    }

    // A table preview by the documented preview account (db_datareader, VIEW DEFINITION, EXECUTE) reads the change audit
    // and may not delete from it. SQL Server reports a refused DELETE as an error message, which the run logged as an
    // ERROR although nothing failed.
    [Test]
    public void ATablePreview_ByTheDocumentedPreviewAccount_LogsNoRefusedCleanup()
    {
        ArrangeTheDatafix(withTrackingGrants: false);
        Exec($"ALTER ROLE db_datareader ADD MEMBER [{Login}]; GRANT VIEW DEFINITION TO [{Login}]; GRANT EXECUTE TO [{Login}];");

        var preview = Deploy(whatIf: true, updateTables: true, login: (Login, _password), expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log.Where(l => l != null && l.Contains("DELETE permission was denied", StringComparison.Ordinal)), Is.Empty,
                "a DELETE the login may not run was sent, and logged as an error");
            Assert.That(preview.Log.Any(l => l != null && l.Contains("Quenching modified tables")), Is.True,
                "setup: the preview reached the table work; log: " + string.Join(" | ", preview.Log.Where(l => l != null && l.StartsWith("ERROR"))));
        });
    }

    [Test]
    public void APreview_ThatCannotReadTheRunOnceRecord_SaysItCannotTellWhichWouldRun()
    {
        ArrangeTheDatafix(withTrackingGrants: false);

        var preview = Deploy(whatIf: true, updateTables: false, login: (Login, _password), expectSuccess: false);

        Assert.That(preview.Log.Any(l => l != null && l.Contains("so the preview cannot say which would run") && l.Contains("Grant the login SELECT on SchemaSmith.CompletedMigrationScripts")),
            Is.True, "the preview's refusal does not say what it needs; log: " + string.Join(" | ", preview.Log.Where(l => l != null && l.StartsWith("ERROR"))));
    }

    // Through the product, as SchemaQuench runs it, so the deployment record is written: Deploy() above writes none, which
    // hid that the documented account could not write it.
    private DriftRun RunTheDatafix() => RunDrift("--ExitNonZeroOnWarning", new System.Collections.Generic.Dictionary<string, string>
    {
        ["KindleTheForge"] = "false", ["UpdateTables"] = "false", ["TrackRunOnceMigrations"] = "true",
        ["Target:User"] = Login, ["Target:Password"] = _password
    });

    [Test]
    public void ADatafixRun_AsTheDocumentedAccount_KeepsADeploymentRecord()
    {
        ArrangeTheDatafix(withTrackingGrants: true);
        Exec($"GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith.DeploymentHistory TO [{Login}]");
        Exec("DELETE FROM SchemaSmith.DeploymentHistory WHERE Product = 'DatafixLeastPrivilege'");

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Log, Has.None.Contains("deployment record could not be").And.None.Contains("could not be removed"), run.Describe());
            Assert.That(Count("SELECT COUNT(*) FROM SchemaSmith.DeploymentHistory WHERE Product = 'DatafixLeastPrivilege' AND Outcome = 'Success'"), Is.EqualTo(1), "the record was kept");
        });
    }

    // Without DELETE the retention prune fails after the row is finished: the row is kept, and the line says so rather than
    // that the row stays Started.
    [Test]
    public void ADatafixRun_ThatCannotPrune_KeepsItsFinishedRow_AndSaysSo()
    {
        ArrangeTheDatafix(withTrackingGrants: true);
        Exec($"GRANT SELECT, INSERT, UPDATE ON SchemaSmith.DeploymentHistory TO [{Login}]");
        Exec("DELETE FROM SchemaSmith.DeploymentHistory WHERE Product = 'DatafixLeastPrivilege'");

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("older than the retention could not be removed").And.None.Contains("stays Started"), run.Describe());
            Assert.That(Count("SELECT COUNT(*) FROM SchemaSmith.DeploymentHistory WHERE Product = 'DatafixLeastPrivilege' AND Outcome = 'Success'"), Is.EqualTo(1), "the row was finished");
        });
    }

    // Without the record's grant the fix still runs; the record it could not write is said at Info, so warnings failing the
    // run do not fail a data fix for bookkeeping.
    [Test]
    public void ADatafixRun_WithoutTheRecordGrant_SaysSoAtInfo_AndExitsZero()
    {
        ArrangeTheDatafix(withTrackingGrants: true);

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), "--ExitNonZeroOnWarning: " + run.Describe());
            Assert.That(run.Log, Has.Some.Contains("The deployment record could not be started"), run.Describe());
            Assert.That(run.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, run.Describe());
            Assert.That(Count("SELECT price FROM dbo.df_price WHERE id = 1"), Is.EqualTo(11), "the fix applied");
        });
    }

    private static bool IsBookkeepingError(string l) => l != null && (l.Contains("Could not record") || l.Contains("permission was denied") || l.Contains("denied on"));
}
