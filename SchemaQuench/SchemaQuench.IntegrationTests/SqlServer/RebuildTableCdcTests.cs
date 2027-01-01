// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.SqlServer;
using static SchemaQuench.IntegrationTests.SqlServer.RebuildTableTests;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// SchemaSmith.RebuildTable's refusal of a table tracked by Change Data Capture. Apart from <see cref="RebuildTableTests"/>
/// because enabling CDC can deadlock with another test process, so this runs after the engine's other processes.
/// </summary>
[Category("SqlServer")]
[Category("ServerGlobal")]
[NonParallelizable]
public class RebuildTableCdcTests : BaseTableQuenchTests
{
    [Test]
    public void Rebuild_CdcTrackedTable_IsRefused_AndTheErrorNamesTheReasonAndTheTable()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        Exec(cmd, @"
DROP TABLE IF EXISTS dbo.RebuildCdcBlocked;
CREATE TABLE dbo.RebuildCdcBlocked (Id INT NOT NULL PRIMARY KEY, Val NVARCHAR(50) NULL);
INSERT INTO dbo.RebuildCdcBlocked (Id, Val) VALUES (1, 'one'), (2, 'two');");
        CdcTestDatabase.Enable(cmd);
        ExecWithDeadlockRetry(cmd,
            "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'RebuildCdcBlocked', @role_name = NULL");

        try
        {
            Assert.That(Scalar(cmd, "SELECT is_tracked_by_cdc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.RebuildCdcBlocked')"),
                Is.EqualTo(true), "Setup precondition: CDC must actually be on, or the refusal below is not being tested.");

            var json = """
                {
                    "Schema": "[dbo]",
                    "Name": "[RebuildCdcBlocked]",
                    "Columns": [
                        {"Name": "[Id]", "DataType": "INT", "Nullable": false},
                        {"Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true}
                    ]
                }
                """;

            var ex = Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => Rebuild(cmd, json, "RebuildCdcBlocked"));

            // Asserted non-null first so a failure names the missing message rather than reporting a
            // collection mismatch against null.
            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain("Change Data Capture"),
                $"The refusal must name the blocking state. 'This table cannot be rebuilt' leaves the "
                + $"operator no way to know what to disable or migrate. Got: '{ex.Message}'.");
            Assert.That(ex.Message, Does.Contain("the changes it has recorded").And.Contain("Switch it off in a Before script").And.Contain("EnableCDC"),
                "The package switches capture on again, so the message must not say that no re-deploy can.");
            Assert.That(ex.Message, Does.Contain("RebuildCdcBlocked"),
                $"The refusal must name the table, since a deploy touches many. Got: '{ex.Message}'.");

            Assert.That(Int(cmd, "SELECT COUNT(*) FROM dbo.RebuildCdcBlocked"), Is.EqualTo(2),
                "The refusal must fire BEFORE any DDL -- the table and its rows must be exactly as they were.");
            Assert.That(Int(cmd, "SELECT OBJECT_ID('dbo.RebuildCdcBlocked_SchemaSmithRebuild')"), Is.EqualTo(-1),
                "No shadow table may exist after a refusal; a half-built rebuild is worse than none.");

            // A preview that hid the refusal would tell the operator a rebuild is available on a table
            // where it can never be, so the guard has to fire in WhatIf too.
            var whatIfEx = Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => Rebuild(cmd, json, "RebuildCdcBlocked", whatIf: true));
            Assert.That(whatIfEx, Is.Not.Null);
            Assert.That(whatIfEx!.Message, Does.Contain("Change Data Capture"),
                $"WhatIf must surface the impossibility rather than printing a rebuild that could never run. "
                + $"Got: '{whatIfEx.Message}'.");
        }
        finally
        {
            ExecWithDeadlockRetry(cmd,
                "EXEC sys.sp_cdc_disable_table @source_schema = N'dbo', @source_name = N'RebuildCdcBlocked', @capture_instance = N'dbo_RebuildCdcBlocked'");
            Exec(cmd, "DROP TABLE IF EXISTS dbo.RebuildCdcBlocked");
            conn.Close();
        }
    }
}
