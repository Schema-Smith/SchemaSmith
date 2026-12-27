// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// A server-object script runs its body only when the object's signature differs from the one it was cast with. Most
/// servers compare text without case, so a change only in case (a job description, an audit path) must still differ.
/// Run against the shared server: the scripts here change nothing.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class ServerObjectSignatureTests
{
    private static System.Data.IDbConnection OpenServer()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master", config["SqlServer:User"], config["SqlServer:Password"],
            config["SqlServer:Port"], ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties"));
        var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(connectionString);
        conn.Open();
        return conn;
    }

    private static object RunIfChanged(string signatureSql, string captured)
    {
        using var conn = OpenServer();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SqlServerServerObjectCaster.IfChanged(signatureSql, "x", captured, "SELECT N'ran';");
        return cmd.ExecuteScalar();
    }

    // msdb attaches the category, operator and shared schedule it has under another case, so the script never saw the job as
    // the one it describes and wrote it again on every deploy.
    [Test]
    public void AJobWhoseCategoryOperatorAndScheduleTheServerSpellsInAnotherCase_IsWrittenOnce()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        using var conn = OpenServer();
        using var cmd = conn.CreateCommand();
        void Exec(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        object Version() { cmd.CommandText = $"SELECT version_number FROM msdb.dbo.sysjobs WHERE name = N'Job_{id}'"; return cmd.ExecuteScalar(); }
        cmd.CommandText = "SELECT CASE WHEN EXISTS (SELECT name COLLATE DATABASE_DEFAULT FROM msdb.dbo.syscategories WHERE name = N'DATA COLLECTOR') THEN 1 ELSE 0 END";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) Assert.Ignore("this server keeps names apart by case, so the other spelling is another category");
        const string timing = "@enabled = 1, @freq_type = 4, @freq_interval = 1, @freq_subday_type = 1, @freq_subday_interval = 0, @freq_relative_interval = 0, @freq_recurrence_factor = 0, @active_start_date = 20250101, @active_end_date = 99991231, @active_start_time = 0, @active_end_time = 235959";
        try
        {
            Exec($"EXEC msdb.dbo.sp_add_category @class = N'JOB', @type = N'LOCAL', @name = N'cat_{id}'; EXEC msdb.dbo.sp_add_operator @name = N'oper_{id}', @email_address = N'a@b.c'; "
                 + $"EXEC msdb.dbo.sp_add_schedule @schedule_name = N'nightly_{id}', {timing}; EXEC msdb.dbo.sp_add_job @job_name = N'Other_{id}'; "
                 + $"EXEC msdb.dbo.sp_attach_schedule @job_name = N'Other_{id}', @schedule_name = N'nightly_{id}'");
            var script = SqlServerServerObjectCaster.JobScript(new System.Collections.Generic.Dictionary<string, string>
            {
                ["name"] = $"Job_{id}", ["enabled"] = "0", ["description"] = "d", ["category"] = $"Cat_{id}", ["owner"] = null, ["notify_level_eventlog"] = "2",
                ["notify_level_email"] = "2", ["notify_level_page"] = "0", ["delete_level"] = "0", ["email_operator"] = $"Oper_{id}", ["page_operator"] = null, ["start_step_id"] = "1"
            }, [], [new System.Collections.Generic.Dictionary<string, string>
            {
                ["name"] = $"Nightly_{id}", ["enabled"] = "1", ["freq_type"] = "4", ["freq_interval"] = "1", ["freq_subday_type"] = "1", ["freq_subday_interval"] = "0", ["freq_relative_interval"] = "0",
                ["freq_recurrence_factor"] = "0", ["active_start_date"] = "20250101", ["active_end_date"] = "99991231", ["active_start_time"] = "0", ["active_end_time"] = "235959"
            }]);

            Exec(script);
            var first = Version();
            Exec(script);

            Assert.That(first, Is.Not.Null, "setup: the job was created");
            Assert.That(Version(), Is.EqualTo(first), "the second run found the job as declared");
        }
        finally
        {
            foreach (var drop in new[] { $"sp_delete_job @job_name = N'Job_{id}'", $"sp_delete_job @job_name = N'Other_{id}'", $"sp_delete_schedule @schedule_name = N'nightly_{id}'",
                         $"sp_delete_operator @name = N'oper_{id}'", $"sp_delete_category @class = N'JOB', @name = N'cat_{id}'" })
                Exec($"BEGIN TRY EXEC msdb.dbo.{drop} END TRY BEGIN CATCH END CATCH");
        }
    }

    [Test]
    public void AChangeOnlyInCase_RunsTheBody_OnACaseInsensitiveServer() =>
        Assert.That(RunIfChanged("SELECT N'two steps' COLLATE SQL_Latin1_General_CP1_CI_AS", "TWO STEPS"), Is.EqualTo("ran"));

    [Test]
    public void TheSameSignature_LeavesTheObjectAlone() =>
        Assert.That(RunIfChanged("SELECT N'two steps' COLLATE SQL_Latin1_General_CP1_CI_AS", "two steps"), Is.Null);
}
