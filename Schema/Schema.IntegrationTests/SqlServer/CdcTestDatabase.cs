// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// Turns Change Data Capture on for a test database and makes its two SQL Agent jobs, starting neither. Without them the
/// first tracked table makes them and starts the capture job, which costs several seconds and leaves a session in the
/// database that holds locks a sibling's DROP DATABASE waits for. Works without SQL Server Agent.
/// </summary>
public static class CdcTestDatabase
{
    /// <summary>Safe to run again, so a caller that retries a deadlock can retry the whole batch.</summary>
    public const string EnableWithJobs = """
        IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 0) EXEC sys.sp_cdc_enable_db;
        DECLARE @v_Jobs TABLE (job_type NVARCHAR(20));
        IF OBJECT_ID('msdb.dbo.cdc_jobs') IS NOT NULL INSERT @v_Jobs EXEC('SELECT job_type FROM msdb.dbo.cdc_jobs WHERE database_id = DB_ID()');
        IF NOT EXISTS (SELECT 1 FROM @v_Jobs WHERE job_type = N'capture') EXEC sys.sp_cdc_add_job @job_type = N'capture', @start_job = 0;
        IF NOT EXISTS (SELECT 1 FROM @v_Jobs WHERE job_type = N'cleanup') EXEC sys.sp_cdc_add_job @job_type = N'cleanup', @start_job = 0;
        """;

    public static void Enable(IDbCommand cmd) => SqlServerDeadlockRetry.Execute(cmd, EnableWithJobs);

    /// <summary>The current database's CDC jobs, "capture" before "cleanup".</summary>
    public static IReadOnlyList<string> Jobs(IDbCommand cmd) =>
        Read(cmd, "SELECT job_type FROM msdb.dbo.cdc_jobs WHERE database_id = DB_ID() ORDER BY job_type");

    /// <summary>Those of them SQL Server Agent has run or is running. Its activity table can lack a job it is running, so the
    /// Agent's own session, which carries the job's id in its program name, is looked for as well.</summary>
    public static IReadOnlyList<string> StartedJobs(IDbCommand cmd) =>
        Read(cmd, """
            SELECT j.job_type FROM msdb.dbo.cdc_jobs j
             WHERE j.database_id = DB_ID()
               AND (EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity a WHERE a.job_id = j.job_id
                               AND (a.run_requested_date IS NOT NULL OR a.start_execution_date IS NOT NULL))
                 OR EXISTS (SELECT 1 FROM sys.dm_exec_sessions s
                             WHERE s.program_name LIKE '%' + CONVERT(VARCHAR(40), CONVERT(BINARY(16), j.job_id), 1) + '%'))
             ORDER BY j.job_type
            """);

    // msdb has no cdc_jobs table until the server's first CDC job is made.
    private static List<string> Read(IDbCommand cmd, string sql)
    {
        cmd.CommandText = "SELECT CASE WHEN OBJECT_ID('msdb.dbo.cdc_jobs') IS NULL THEN 0 ELSE 1 END";
        var types = new List<string>();
        if ((int)cmd.ExecuteScalar()! == 0) return types;
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) types.Add(reader.GetString(0));
        return types;
    }
}
