// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class LockTimeoutDeployTests : LockTimeoutDeploySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "LockTimeoutProduct";

    protected override string TableFileName => "dbo.lk_t.json";
    protected override string SmallType => "INT";
    protected override string BigType => "BIGINT";
    protected override string TableJson(string type) => $$"""
        { "Schema": "[dbo]", "Name": "[lk_t]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "{{type}}", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_lk_t]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string HoldLock => "SELECT * FROM dbo.lk_t WITH (TABLOCKX, HOLDLOCK)";
    protected override string ColumnType() => Scalar("SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'lk_t' AND COLUMN_NAME = 'a'")?.ToString();
    protected override string DropTable => "DROP TABLE IF EXISTS dbo.lk_t";

    private const string DeadlockCleanUp = "IF EXISTS (SELECT 1 FROM sys.triggers WHERE [name] = 'lk_circle') DROP TRIGGER lk_circle ON DATABASE; DROP SEQUENCE IF EXISTS dbo.lk_attempt; DROP TABLE IF EXISTS dbo.lk_other;";

    [TestCase("us_english")]
    [TestCase("French")]
    public void ALostDeadlock_IsRetried_WhateverTheLoginsLanguage(string language)
    {
        Exec(DeadlockCleanUp);
        try
        {
            Exec("CREATE TABLE dbo.lk_other (id INT); CREATE SEQUENCE dbo.lk_attempt AS INT START WITH 1");
            // The first attempt holds lk_t and waits for lk_other, which the other session holds while it asks for lk_t.
            Exec("""
                EXEC(N'CREATE TRIGGER lk_circle ON DATABASE FOR ALTER_TABLE AS
                BEGIN
                  IF EVENTDATA().value(''(/EVENT_INSTANCE/ObjectName)[1]'', ''sysname'') <> ''lk_t'' RETURN
                  DECLARE @n INT = NEXT VALUE FOR dbo.lk_attempt
                  IF @n = 1 SELECT @n = COUNT(*) FROM dbo.lk_other WITH (TABLOCKX)
                END')
                """);
            WriteFile("Tables", TableFileName, TableJson(BigType));

            using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
            connection.Open();
            connection.ChangeDatabase(MainDb);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; INSERT dbo.lk_other WITH (TABLOCKX) VALUES (1)";
            cmd.ExecuteNonQuery();
            var deploy = StartHoldingTheDeployLock(() => Deploy(settings: new Dictionary<string, string> { ["Target:ConnectionProperties:Current Language"] = language }));
            cmd.CommandText = """
                DECLARE @i INT = 0
                WHILE @i < 600 AND NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID)
                BEGIN SET @i += 1; WAITFOR DELAY '00:00:00.100' END
                SELECT COUNT(*) FROM dbo.lk_t WITH (TABLOCKX)
                ROLLBACK
                """;
            cmd.CommandTimeout = 90;
            cmd.ExecuteNonQuery();
            var run = deploy.GetAwaiter().GetResult();

            Assert.Multiple(() =>
            {
                Assert.That(ColumnType(), Is.EqualTo(BigType).IgnoreCase);
                Assert.That(run.LockWaits.Any(w => w.Attempts == 2 && w.Outcome == "succeeded"), Is.True, "the retry is reported");
                Assert.That(run.Log.Where(l => l != null && l.Contains("Msg 1205")), Is.Empty, "a deadlock the retry recovered is not logged as an error");
            });
        }
        finally { Exec(DeadlockCleanUp); }
    }

    [Test]
    public void ALockTimeout_IsNamedAsOne_OnAFrenchLogin()
    {
        WriteFile("Tables", TableFileName, TableJson(BigType));
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        connection.ChangeDatabase(MainDb);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "BEGIN TRANSACTION; " + HoldLock;
        cmd.ExecuteNonQuery();

        var run = Deploy(expectSuccess: false, settings: new Dictionary<string, string>
        {
            ["Target:ConnectionProperties:Current Language"] = "French",
            ["Target:LockTimeoutSeconds"] = "1",
            ["Target:ContentionRetryAttempts"] = "2",
        });
        // A pooled connection keeps an open transaction, and its lock, until it is used again.
        cmd.CommandText = "ROLLBACK";
        cmd.ExecuteNonQuery();

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure?.Kind, Is.EqualTo("lockTimeout"), run.Failure?.Error);
            Assert.That(run.LockWaits.Any(w => w.Attempts == 2 && w.Outcome == "failed"), Is.True, "it is tried again before it stops");
        });
    }

    // CDC's procedures report a lost deadlock inside an error of their own, in the login's language.
    [TestCase("English", "was deadlocked on lock resources")]
    [TestCase("French", "a été choisie comme victime")]
    public void ADeadlockInsideACdcError_IsRetried_WithoutAnErrorLine(string language, string inner)
    {
        const string cleanUp = "IF EXISTS (SELECT 1 FROM sys.triggers WHERE [name] = 'lk_lose_once') DROP TRIGGER lk_lose_once ON DATABASE; DROP SEQUENCE IF EXISTS dbo.lk_attempt;";
        Exec(cleanUp);
        try
        {
            // A sequence keeps its value through the rollback, so only the first attempt loses.
            Exec("CREATE SEQUENCE dbo.lk_attempt AS INT START WITH 1");
            Exec($"""
                EXEC(N'CREATE TRIGGER lk_lose_once ON DATABASE FOR ALTER_TABLE AS
                BEGIN
                  IF EVENTDATA().value(''(/EVENT_INSTANCE/ObjectName)[1]'', ''sysname'') <> ''lk_t'' RETURN
                  DECLARE @n INT = NEXT VALUE FOR dbo.lk_attempt
                  IF @n > 1 RETURN
                  SET LANGUAGE {language}
                  RAISERROR(22832, 16, 1, N''[dbo].[lk_t]'', N''sp_cdc_add_job'', 1205, N''{inner}'')
                  ROLLBACK
                END')
                """);
            WriteFile("Tables", TableFileName, TableJson(BigType));

            var run = Deploy();

            Assert.Multiple(() =>
            {
                Assert.That(ColumnType(), Is.EqualTo(BigType).IgnoreCase);
                Assert.That(run.LockWaits.Any(w => w.Attempts == 2 && w.Outcome == "succeeded"), Is.True, "the retry is reported");
                Assert.That(run.Log.Where(l => l != null && l.Contains("sp_cdc_add_job")), Is.Empty, "a deadlock the retry recovered is not logged as an error");
            });
        }
        finally { Exec(cleanUp); }
    }
}
