// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class ConcurrentDeployTests : ConcurrentDeploySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ConcurrentDeployProduct";

    private const string Login = "ss_c1_dbowner";

    // A db_owner login has no VIEW SERVER STATE, so it cannot list who holds the deploy lock. With its main session ended, the
    // deploy cannot tell its own working sessions from another deploy's, so it stops; it says the lock could not be checked,
    // after the script's own error, and names no session to end. The denied read is not logged as an error of its own.
    [Test]
    [NonParallelizable]
    public void AMainSessionEnded_UnderAnAccountThatCannotListLocks_SaysTheLockCouldNotBeChecked_AndNamesNoSession()
    {
        var password = "C1!" + Guid.NewGuid().ToString("N")[..20];
        DropLogin();
        try
        {
            WritePackage("""{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
            DropMarkers("c1_lr_done");
            WriteFile("Before Scripts", "001_first.sql", "SELECT 1;");
            Deploy(); // the helpers, installed by an account that may
            Exec($"CREATE LOGIN [{Login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF; CREATE USER [{Login}] FOR LOGIN [{Login}]; ALTER ROLE db_owner ADD MEMBER [{Login}];");
            WriteFile("Before Scripts", "002_wait.sql", WaitUnless("c1_lr_done"));

            using var watcher = Watcher();
            var deploy = System.Threading.Tasks.Task.Run(() => Deploy(expectSuccess: false, login: (Login, password)));
            EndTheSessionWaitingOn(watcher, "c1_lr_done", deploy);
            var result = deploy.Result;

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Kind, Is.EqualTo("deployLocked"));
                Assert.That(result.Failure?.Error, Does.StartWith("Unable to quench '").And.Contain("002_wait.sql").And.Contain("kill state"),
                    "the script's own error comes first");
                Assert.That(result.Failure?.Error, Does.Contain("Whether another deploy holds it could not be checked: this account cannot read the server's list of locks."));
                Assert.That(result.Failure?.Error, Does.Not.Contain("held by session").And.Not.Contain("KILL "));
                Assert.That(result.Log.Where(l => l != null && l.Contains("KILL ")), Is.Empty, "no session is named to be ended");
                Assert.That(result.Log.Where(l => l != null && l.Contains("permission was denied")), Is.Empty, "the denied read is not logged as an error of its own");
            });
        }
        finally
        {
            DropLogin();
        }
    }

    private void DropLogin()
    {
        // Clearing the pools can itself open a connection under the login while the sessions are being ended (measured on the
        // case-sensitive SQL Server 2025 leg: a session that logged in during the kill and ran nothing). So the login is
        // disabled first, which lets no new session in, and every session still there is ended on each pass until none is left.
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Exec($"""
            IF SUSER_ID('{Login}') IS NOT NULL ALTER LOGIN [{Login}] DISABLE;
            DECLARE @id INT, @kill NVARCHAR(30), @waits INT = 0;
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'{Login}') AND @waits < 300
            BEGIN
                DECLARE sessions CURSOR LOCAL FAST_FORWARD FOR SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'{Login}';
                OPEN sessions;
                FETCH NEXT FROM sessions INTO @id;
                WHILE @@FETCH_STATUS = 0
                BEGIN
                    SET @kill = N'KILL ' + CAST(@id AS NVARCHAR(10));
                    BEGIN TRY EXEC (@kill); END TRY BEGIN CATCH END CATCH
                    FETCH NEXT FROM sessions INTO @id;
                END
                CLOSE sessions;
                DEALLOCATE sessions;
                WAITFOR DELAY '00:00:00.100';
                SET @waits += 1;
            END
            IF USER_ID('{Login}') IS NOT NULL DROP USER [{Login}];
            IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}];
            """);
    }
}
