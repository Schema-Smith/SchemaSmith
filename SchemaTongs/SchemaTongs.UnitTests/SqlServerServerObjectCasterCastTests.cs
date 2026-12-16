// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using NSubstitute;
using NUnit.Framework;

namespace SchemaTongs.UnitTests;

// The server objects a SQL Server catalog holds, cast into scripts. Most of them (audits on a file, a logon trigger, a session
// with fields) need a server the CI legs do not give the extraction tests, so these read a catalog laid out here and check
// the script each one becomes.
[TestFixture]
public class SqlServerServerObjectCasterCastTests
{
    private const string Captured = "captured-signature";

    private sealed class Catalog
    {
        private readonly List<(string Query, DataTable Rows)> _tables = [];

        public Catalog With(string query, string[] columns, params object[][] rows)
        {
            var table = new DataTable();
            foreach (var column in columns) table.Columns.Add(column, typeof(string));
            foreach (var row in rows) table.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
            _tables.Add((query, table));
            return this;
        }

        public IDbCommand Command()
        {
            var command = Substitute.For<IDbCommand>();
            command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
            command.CreateParameter().Returns(_ => Substitute.For<IDbDataParameter>());
            command.ExecuteReader().Returns(_ =>
                (_tables.FirstOrDefault(t => command.CommandText.Contains(t.Query)).Rows ?? new DataTable()).CreateDataReader());
            command.ExecuteScalar().Returns(Captured);
            return command;
        }
    }

    private static (IReadOnlyList<ServerObjectScript> Scripts, List<string> Warnings) Cast(Catalog catalog, int major = 16)
    {
        var warnings = new List<string>();
        return (SqlServerServerObjectCaster.Cast(catalog.Command(), major, warnings.Add), warnings);
    }

    private static string Script(IReadOnlyList<ServerObjectScript> scripts, string folder, string file) =>
        scripts.Single(s => s.Folder == folder && s.FileName == file).Sql;

    private static readonly string[] TriggerColumns = ["name", "definition", "is_disabled", "ansi_nulls", "quoted_identifier"];

    [Test]
    public void AServerTrigger_IsScriptedAsAStubThenAlter_InItsOwnSettings_AndItsState()
    {
        var (scripts, warnings) = Cast(new Catalog().With("sys.server_triggers t JOIN", TriggerColumns,
            ["ddl_audit", "/* CREATE TRIGGER old_one */\r\nCREATE TRIGGER ddl_audit ON ALL SERVER FOR CREATE_TABLE AS PRINT 1", "1", "1", "0"],
            ["logon_audit", "CREATE TRIGGER logon_audit ON ALL SERVER FOR LOGON AS PRINT 2", "0", "0", "1"]));

        var ddl = Script(scripts, "ServerTriggers", "ddl_audit.sql");
        var logon = Script(scripts, "ServerTriggers", "logon_audit.sql");
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.Empty);
            Assert.That(ddl, Does.StartWith("SET ANSI_NULLS ON\r\nSET QUOTED_IDENTIFIER OFF\r\nGO"));
            Assert.That(ddl, Does.Contain("EXEC(N'CREATE TRIGGER [ddl_audit] ON ALL SERVER FOR DDL_SERVER_LEVEL_EVENTS AS RETURN')"));
            Assert.That(ddl, Does.Contain("/* CREATE TRIGGER old_one */\r\nALTER TRIGGER ddl_audit ON ALL SERVER"), "the commented-out header is left as it is");
            Assert.That(ddl, Does.EndWith("DISABLE TRIGGER [ddl_audit] ON ALL SERVER\r\nGO\r\n"));
            Assert.That(logon, Does.StartWith("SET ANSI_NULLS OFF\r\nSET QUOTED_IDENTIFIER ON"));
            Assert.That(logon, Does.Contain("EXEC(N'CREATE TRIGGER [logon_audit] ON ALL SERVER FOR LOGON AS RETURN')"));
            Assert.That(logon, Does.EndWith("ENABLE TRIGGER [logon_audit] ON ALL SERVER\r\nGO\r\n"));
        });
    }

    [Test]
    public void AnEncryptedServerTrigger_IsLeftOut_AndSaidSo_AndOneWithNoHeaderIsLeftOut()
    {
        var (scripts, warnings) = Cast(new Catalog().With("sys.server_triggers t JOIN", TriggerColumns,
            ["hidden", null, "0", "1", "1"],
            ["headless", "-- CREATE TRIGGER in a comment only", "0", "1", "1"]));

        Assert.Multiple(() =>
        {
            Assert.That(scripts, Is.Empty);
            Assert.That(warnings, Is.EqualTo(new[] { "  Server trigger 'hidden' is encrypted, so its definition cannot be read; it is left out." }));
        });
    }

    [Test]
    public void TwoNamesForOneFile_KeepBothScripts()
    {
        var (scripts, _) = Cast(new Catalog().With("sys.server_triggers t JOIN", TriggerColumns,
            ["a:b", "CREATE TRIGGER [a:b] ON ALL SERVER FOR CREATE_TABLE AS PRINT 1", "0", "1", "1"],
            ["a?b", "CREATE TRIGGER [a?b] ON ALL SERVER FOR CREATE_TABLE AS PRINT 2", "0", "1", "1"]));

        Assert.That(scripts.Select(s => s.FileName), Is.EqualTo(new[] { "a_b.sql", "a_b~2.sql" }));
    }

    [Test]
    public void AnOperator_IsAddedOrUpdated_WithItsValues()
    {
        var (scripts, _) = Cast(new Catalog().With("email_address, pager_address",
            ["name", "enabled", "email_address", "pager_address", "netsend_address", "pager_days", "weekday_pager_start_time", "weekday_pager_end_time",
             "saturday_pager_start_time", "saturday_pager_end_time", "sunday_pager_start_time", "sunday_pager_end_time"],
            ["O'Brien", "1", "dba@example.com", null, null, "62", "80000", "180000", "0", "0", "0", "0"]));

        var sql = Script(scripts, "AgentOperators", "O'Brien.sql");
        const string args = "@name = N'O''Brien', @enabled = 1, @email_address = N'dba@example.com', @pager_address = N'', @netsend_address = N'', @pager_days = 62, " +
                            "@weekday_pager_start_time = 80000, @weekday_pager_end_time = 180000, @saturday_pager_start_time = 0, @saturday_pager_end_time = 0, " +
                            "@sunday_pager_start_time = 0, @sunday_pager_end_time = 0";
        Assert.That(sql, Is.EqualTo(
            "IF NOT EXISTS (SELECT 1 FROM msdb.dbo.sysoperators WHERE name = N'O''Brien')\r\n" +
            $"    EXEC msdb.dbo.sp_add_operator {args};\r\nELSE\r\n    EXEC msdb.dbo.sp_update_operator {args};\r\n"));
    }

    [Test]
    public void AJob_DeclaresItsStepsAndSchedules_AndAStepUnderAProxyIsSaidToLoseIt()
    {
        var (scripts, warnings) = Cast(new Catalog()
            .With("SUSER_SNAME(j.owner_sid)",
                ["job_id", "name", "enabled", "description", "category", "owner", "notify_level_eventlog", "notify_level_email", "notify_level_page",
                 "delete_level", "email_operator", "page_operator", "start_step_id"],
                ["6f9619ff-8b86-d011-b42d-00c04fc964ff", "Nightly", "1", "Backs up", "Maintenance", "sa", "2", "0", "0", "0", null, null, "1"])
            .With("FROM msdb.dbo.sysjobsteps WHERE job_id",
                ["step_id", "step_name", "subsystem", "command", "database_name", "on_success_action", "on_success_step_id", "on_fail_action", "on_fail_step_id",
                 "retry_attempts", "retry_interval", "output_file_name", "flags", "proxy_id", "database_user_name", "cmdexec_success_code"],
                ["1", "backup", "TSQL", "BACKUP DATABASE x TO DISK = 'x.bak'", "master", "1", "0", "2", "0", "0", "0", null, "0", "0", null, "0"],
                ["2", "copy", "CmdExec", "copy x.bak y", null, "1", "0", "2", "0", "1", "5", null, "0", "3", null, "0"])
            .With("WHERE js.job_id = CAST(@job",
                ["name", "enabled", "freq_type", "freq_interval", "freq_subday_type", "freq_subday_interval", "freq_relative_interval", "freq_recurrence_factor",
                 "active_start_date", "active_end_date", "active_start_time", "active_end_time"],
                ["nightly", "1", "4", "1", "1", "0", "0", "0", "20260101", "99991231", "10000", "235959"]));

        var sql = Script(scripts, "AgentJobs", "Nightly.sql");
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.EqualTo(new[] { "  Agent job 'Nightly' step 'copy' runs under a proxy, which holds a credential: the step is cast without it." }));
            Assert.That(sql, Does.Contain("@category SYSNAME = N'Maintenance'").And.Contain("@owner_login SYSNAME = N'sa'"));
            Assert.That(sql, Does.Contain("INSERT @steps VALUES\r\n" +
                                          "    (1, N'backup', N'TSQL', N'BACKUP DATABASE x TO DISK = ''x.bak''', N'master', 1, 0, 2, 0, 0, 0, NULL, 0, NULL, 0),\r\n" +
                                          "    (2, N'copy', N'CmdExec', N'copy x.bak y', NULL, 1, 0, 2, 0, 1, 5, NULL, 0, NULL, 0);\r\n"));
            Assert.That(sql, Does.Contain("INSERT @schedules VALUES\r\n    (N'nightly', 1, 4, 1, 1, 0, 0, 0, 20260101, 99991231, 10000, 235959);\r\n"));
        });
    }

    [Test]
    public void AnAlert_IsAddedOrUpdated_AndSoIsEachOperatorItNotifies()
    {
        var (scripts, _) = Cast(new Catalog()
            .With("FROM msdb.dbo.sysalerts a LEFT JOIN",
                ["id", "name", "event_id", "message_id", "severity", "enabled", "delay_between_responses", "notification_message", "include_event_description",
                 "database_name", "event_description_keyword", "job_name", "performance_condition"],
                ["7", "Severity 17", "1", "0", "17", "1", "60", null, "1", null, null, "Nightly", null])
            .With("WHERE n.alert_id = @id", ["name", "notification_method"], ["O'Brien", "1"]));

        var sql = Script(scripts, "AgentAlerts", "Severity 17.sql");
        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.StartWith("IF NOT EXISTS (SELECT 1 FROM msdb.dbo.sysalerts WHERE name = N'Severity 17')\r\n    EXEC msdb.dbo.sp_add_alert @name = N'Severity 17',"));
            Assert.That(sql, Does.Contain(", @job_name = N'Nightly';\r\nELSE\r\n    EXEC msdb.dbo.sp_update_alert @name = N'Severity 17',"));
            Assert.That(sql, Does.Contain("    EXEC msdb.dbo.sp_add_notification @alert_name = N'Severity 17', @operator_name = N'O''Brien', @notification_method = 1;\r\nELSE\r\n" +
                                          "    EXEC msdb.dbo.sp_update_notification @alert_name = N'Severity 17', @operator_name = N'O''Brien', @notification_method = 1;\r\n"));
        });
    }

    private static readonly string[] AuditColumns =
        ["name", "type", "audit_guid", "on_failure_desc", "queue_delay", "enabled", "predicate", "log_file_path", "max_file_size", "max_rollover_files", "max_files", "reserve_disk_space"];

    private const string Guid1 = "11111111-1111-1111-1111-111111111111";

    [Test]
    public void AnAudit_IsCreatedOrAltered_ToItsTarget_OnlyWhereItDiffersFromTheOneCaptured()
    {
        var (scripts, warnings) = Cast(new Catalog()
            .With("AS audit_guid", AuditColumns,
                ["FileAudit", "FL", Guid1, "FAIL OPERATION", "1000", "1", "server_principal_name = 'app'", "/var/audit/", "0", "2147483647", "0", "1"],
                ["CappedAudit", "FL", Guid1, "SHUTDOWN SERVER INSTANCE", "1000", "0", null, "/var/audit/", "100", "5", "4", "0"],
                ["SecurityAudit", "SL", Guid1, "CONTINUE", "0", "1", null, null, null, null, null, null],
                ["AppAudit", "AL", Guid1, "CONTINUE", "0", "1", null, null, null, null, null, null],
                ["UrlAudit", "UR", Guid1, "CONTINUE", "0", "1", null, null, null, null, null, null])
            .With("SELECT s.server_specification_id", ["server_specification_id", "name", "audit_name", "enabled"], ["3", "Logins", "FileAudit", "1"])
            .With("FROM sys.server_audit_specification_details WHERE", ["audit_action_name"], ["FAILED_LOGIN_GROUP"], ["SUCCESSFUL_LOGIN_GROUP"]));

        var file = Script(scripts, "ServerAudits", "1-FileAudit.sql");
        var capped = Script(scripts, "ServerAudits", "1-CappedAudit.sql");
        var specification = Script(scripts, "ServerAudits", "2-Logins.sql");
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.EqualTo(new[] { "  Server audit 'UrlAudit' writes to a target type UR that is not scripted; it is left out." }));
            Assert.That(scripts.Select(s => s.FileName), Is.EqualTo(new[] { "1-FileAudit.sql", "1-CappedAudit.sql", "1-SecurityAudit.sql", "1-AppAudit.sql", "2-Logins.sql" }));
            Assert.That(file, Does.Contain($"<> N'{Captured}' COLLATE Latin1_General_BIN2"), "applied only where the server's audit differs from the captured one");
            Assert.That(file, Does.Contain($"CREATE SERVER AUDIT [FileAudit] TO FILE (FILEPATH = N''/var/audit/'', MAXSIZE = UNLIMITED, MAX_ROLLOVER_FILES = UNLIMITED, RESERVE_DISK_SPACE = ON) " +
                                           $"WITH (QUEUE_DELAY = 1000, ON_FAILURE = FAIL_OPERATION, AUDIT_GUID = ''{Guid1}'') WHERE server_principal_name = ''app''"));
            Assert.That(file, Does.Contain("EXEC(N'ALTER SERVER AUDIT [FileAudit] WHERE server_principal_name = ''app''');"));
            Assert.That(file, Does.Contain("EXEC(N'ALTER SERVER AUDIT [FileAudit] WITH (STATE = ON)');"));
            Assert.That(capped, Does.Contain("TO FILE (FILEPATH = N''/var/audit/'', MAXSIZE = 100 MB, MAX_FILES = 4, RESERVE_DISK_SPACE = OFF) WITH (QUEUE_DELAY = 1000, ON_FAILURE = SHUTDOWN"));
            Assert.That(capped, Does.Contain("AND predicate IS NOT NULL) EXEC(N'ALTER SERVER AUDIT [CappedAudit] REMOVE WHERE');"), "a filter the server's audit has is taken off");
            Assert.That(capped, Does.Contain("WITH (STATE = OFF)');\r\n"));
            Assert.That(Script(scripts, "ServerAudits", "1-SecurityAudit.sql"), Does.Contain("[SecurityAudit] TO SECURITY_LOG WITH (QUEUE_DELAY = 0, ON_FAILURE = CONTINUE"));
            Assert.That(Script(scripts, "ServerAudits", "1-AppAudit.sql"), Does.Contain("[AppAudit] TO APPLICATION_LOG"));
            Assert.That(specification, Does.Contain("EXEC(N'CREATE SERVER AUDIT SPECIFICATION [Logins] FOR SERVER AUDIT [FileAudit] ADD (FAILED_LOGIN_GROUP), ADD (SUCCESSFUL_LOGIN_GROUP) WITH (STATE = ON)');"));
        });
    }

    // SQL Server 2008 R2 and earlier have no audit filter: the script neither reads one nor takes one off.
    [Test]
    public void OnSqlServer2008R2_AnAuditScript_ReadsNoFilter()
    {
        var (scripts, _) = Cast(new Catalog().With("AS audit_guid", AuditColumns,
            ["SecurityAudit", "SL", Guid1, "CONTINUE", "0", "1", null, null, null, null, null, null]), major: 10);

        var sql = Script(scripts, "ServerAudits", "1-SecurityAudit.sql");
        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("WHERE name = @name AND 1 = 0) EXEC(N'ALTER SERVER AUDIT [SecurityAudit] REMOVE WHERE');"));
            Assert.That(sql, Does.Not.Contain("a.predicate").And.Not.Contain("f.max_files"));
        });
    }

    [Test]
    public void AnEventSession_IsRecreatedWithItsEventsAndTargets_AndStartedAgainIfItWasRunning()
    {
        var (scripts, _) = Cast(new Catalog()
            .With("WHERE name NOT IN (N'system_health'",
                ["event_session_id", "name", "event_retention_mode_desc", "max_dispatch_latency", "max_memory", "max_event_size", "memory_partition_mode_desc",
                 "track_causality", "startup_state"],
                ["65536", "slow", "ALLOW_SINGLE_EVENT_LOSS", "5500", "4096", "0", "NONE", "1", "1"],
                ["65537", "endless", "NO_EVENT_LOSS", "0", "4096", "0", "PER_NODE", "0", "0"])
            .With("SQL_VARIANT_PROPERTY(value, 'BaseType')", ["object_id", "name", "value", "base_type"],
                ["10", "collect_statement", "1", "int"], ["20", "filename", "slow.xel", "nvarchar"])
            .With("FROM sys.server_event_session_events WHERE", ["event_id", "package", "name", "predicate"],
                ["10", "sqlserver", "sql_statement_completed", "[duration]>(100)"])
            .With("FROM sys.server_event_session_actions WHERE", ["package", "name"], ["sqlserver", "sql_text"])
            .With("FROM sys.server_event_session_targets WHERE", ["target_id", "package", "name"], ["20", "package0", "event_file"]));

        var slow = Script(scripts, "EventSessions", "slow.sql");
        var endless = Script(scripts, "EventSessions", "endless.sql");
        Assert.Multiple(() =>
        {
            Assert.That(slow, Does.Contain("EXEC(N'CREATE EVENT SESSION [slow] ON SERVER " +
                                           "ADD EVENT sqlserver.sql_statement_completed (SET collect_statement = 1 ACTION (sqlserver.sql_text) WHERE [duration]>(100)) " +
                                           "ADD TARGET package0.event_file (SET filename = N''slow.xel'') " +
                                           "WITH (MAX_MEMORY = 4096 KB, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = 6 SECONDS, " +
                                           "MAX_EVENT_SIZE = 0 KB, MEMORY_PARTITION_MODE = NONE, TRACK_CAUSALITY = ON, STARTUP_STATE = ON)');"));
            Assert.That(slow, Does.Contain("IF @running = 1 EXEC(N'ALTER EVENT SESSION [slow] ON SERVER STATE = START');"));
            Assert.That(slow, Does.Contain($"<> N'{Captured}' COLLATE Latin1_General_BIN2"));
            Assert.That(endless, Does.Contain("MAX_DISPATCH_LATENCY = INFINITE").And.Contain("TRACK_CAUSALITY = OFF, STARTUP_STATE = OFF"));
        });
    }
}
