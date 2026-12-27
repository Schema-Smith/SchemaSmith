// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using Schema.Domain;

namespace SchemaQuench;

/// <summary>
/// End-of-work-unit drain of the session-scoped ChangeAudit table (#243 E5). Runs on the SAME
/// connection the 4 table procs wrote on (tableConnection for SQL Server / PostgreSQL, the single
/// connection for MySQL), so the session filter is exact and uncommitted same-session rows are
/// visible. Returns null for an engine whose procs do not yet emit, or when the audit table is
/// absent (kindling suppressed) — the caller then leaves the run honestly not-instrumented. Deletes
/// its own session's rows after reading (self-cleaning, mirrors StatusMessageMonitor).
/// </summary>
public static class ChangeAuditReader
{
    // The rows were read: an account without DELETE on the audit table leaves them for the next run's watermark to pass
    // over, rather than losing the ones this run wrote.
    private static void TryDelete(IDbCommand command, string deleteSql)
    {
        try
        {
            command.CommandText = deleteSql;
            command.ExecuteNonQuery();
        }
        catch (DbException)
        {
            // Not this run's rows to keep: the next run reads above its own watermark.
        }
    }

    /// <param name="afterId">Only rows above this Id: the table's highest Id when the work unit started (see
    /// <see cref="Watermark"/>), so rows an earlier session left under a recycled session id are not read as this run's.</param>
    /// <param name="drain">False for a drift check: its transaction is rolled back, which removes the rows, and an account
    /// that may only preview needs no DELETE right.</param>
    public static IReadOnlyList<ChangeAuditRow> ReadAndDrain(Platform platform, IDbCommand command, long? afterId = null, bool drain = true) =>
        SessionSql(platform, afterId) is { } sql ? ReadRows(command, sql.Select, drain ? sql.Delete : null) : null;

    /// <summary>Whether the audit table is there and this account may see it.</summary>
    public static bool IsInstalled(Platform platform, IDbCommand command)
    {
        try
        {
            return AuditTable(platform) is { } table && TableIsSeen(platform, command, table);
        }
        catch (DbException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>This session's rows so far, left in place for the drain at the end of the work unit.</summary>
    public static IReadOnlyList<ChangeAuditRow> Peek(Platform platform, IDbCommand command, long? afterId = null) =>
        SessionSql(platform, afterId) is { } sql ? ReadRows(command, sql.Select, null) : null;

    /// <summary>The audit table's highest Id now, or null when it cannot be read (absent before kindling: then nothing in it
    /// is stale). Every row this session writes afterwards has a higher Id.</summary>
    public static long? Watermark(Platform platform, IDbCommand command)
    {
        if (AuditTable(platform) is not { } table) return null;
        try
        {
            // Whether the table is there is asked first, in a statement of its own: before the first kindle it is not, and a
            // read of it is an error SQL Server reports as a message on the connection, which the run logs although nothing failed.
            if (!TableIsSeen(platform, command, table)) return 0;
            command.CommandText = platform.GetBasePlatform() == Platform.PostgreSQL
                ? $"SELECT COALESCE(MAX(\"Id\"), 0) FROM {table}"
                : $"SELECT COALESCE(MAX(Id), 0) FROM {table}";
            var value = command.ExecuteScalar();
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (DbException)
        {
            return null;
        }
    }

    /// <summary>
    /// Discards rows already carrying this connection's session id before the work unit writes any. They belong to an
    /// earlier session that ended without draining -- a deploy that died part-way -- and the engine has since given its
    /// id to this one; read at the end, they would be reported as this deploy's changes. Best-effort, like the drain:
    /// before kindling the table does not exist yet, and then there is nothing stale to discard.
    /// </summary>
    public static void DiscardStale(Platform platform, IDbCommand command) => Schema.DataAccess.ChangeAuditSession.DiscardStale(platform, command);

    /// <summary>What the user does about an audit that could not be read.</summary>
    public static string Remedy(Platform platform, IDbCommand command)
    {
        const string grant = "Grant this account SELECT on SchemaSmith's ChangeAudit table.";
        if (AuditTable(platform) is not { } table) return grant;
        try
        {
            // SQL Server and MySQL hide a table from an account that has no right on it.
            return TableIsSeen(platform, command, table) ? grant
                : "SchemaSmith's ChangeAudit table is missing, or this account may not see it: run a deploy with KindleTheForge on, which creates it, "
                  + "or grant this account SELECT on it.";
        }
        catch (DbException) { return grant; }
        catch (InvalidOperationException) { return grant; }
    }

    private static string AuditTable(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SchemaSmith.ChangeAudit",
        Platform.PostgreSQL => "\"SchemaSmith\".\"ChangeAudit\"",
        Platform.MySQL => "SchemaSmith_ChangeAudit",
        _ => null
    };

    private static bool TableIsSeen(Platform platform, IDbCommand command, string table)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"SELECT CASE WHEN OBJECT_ID(N'{table}', N'U') IS NULL THEN 0 ELSE 1 END",
            Platform.PostgreSQL => $"SELECT CASE WHEN to_regclass('{table}') IS NULL THEN 0 ELSE 1 END",
            // lower_case_table_names stores the name in lower case.
            _ => $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) = LOWER('{table}')",
        };
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    // Detail and EstimatedRows arrived with 2026.12.0; an audit table kindled before them is read without them (see ReadRows).
    private static (string Select, string Delete)? SessionSql(Platform platform, long? afterId) =>
        SessionSql(platform) is { } sql && afterId is { } id
            ? (sql.Select.Replace(" ORDER BY", platform.GetBasePlatform() == Platform.PostgreSQL
                ? $" AND \"Id\" > {id.ToString(CultureInfo.InvariantCulture)} ORDER BY"
                : $" AND Id > {id.ToString(CultureInfo.InvariantCulture)} ORDER BY", StringComparison.Ordinal), sql.Delete)
            : SessionSql(platform);

    private static (string Select, string Delete)? SessionSql(Platform platform) =>
        platform.GetBasePlatform() switch
        {
            Platform.SqlServer => (
                "SELECT ObjectType, ObjectName, ActionType, Mode, Detail, EstimatedRows FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID ORDER BY Id",
                "IF HAS_PERMS_BY_NAME(N'SchemaSmith.ChangeAudit', N'OBJECT', N'DELETE') = 1 DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID"),
            Platform.PostgreSQL => (
                "SELECT \"ObjectType\", \"ObjectName\", \"ActionType\", \"Mode\", \"Detail\", \"EstimatedRows\" FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"SessionId\" = pg_backend_pid() ORDER BY \"Id\"",
                "DELETE FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"SessionId\" = pg_backend_pid()"),
            Platform.MySQL => (
                "SELECT ObjectType, ObjectName, ActionType, Mode, Detail, EstimatedRows FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() ORDER BY Id",
                "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()"),
            _ => null
        };

    private static IReadOnlyList<ChangeAuditRow> ReadRows(IDbCommand command, string selectSql, string deleteSql) =>
        TryReadRows(command, selectSql, deleteSql)
        // An audit table kindled before Detail and EstimatedRows existed (a target whose helpers were not kindled by this
        // version): the four columns it has.
        ?? TryReadRows(command, selectSql.Replace(", Detail, EstimatedRows", "").Replace(", \"Detail\", \"EstimatedRows\"", ""), deleteSql);

    // The procedures record why only where the action alone does not say it: a foreign key left to the deploy that set it aside.
    // The foreign-key pass writes the reason code itself in Detail for a key it put back stronger than a stopped run recorded it.
    internal static string ReasonFor(string action, string detail = null) => action switch
    {
        "waiting" => ModuleRunReason.SetAsideByARunningDeploy,
        "created" or "wouldCreate" when detail == ModuleRunReason.RestoredStrongerThanRecorded => ModuleRunReason.RestoredStrongerThanRecorded,
        _ => null,
    };

    private static IReadOnlyList<ChangeAuditRow> TryReadRows(IDbCommand command, string selectSql, string deleteSql)
    {
        try
        {
            var rows = new List<ChangeAuditRow>();
            command.Parameters.Clear();
            command.CommandText = selectSql;
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    rows.Add(new ChangeAuditRow(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        Detail: reader.FieldCount > 4 && !reader.IsDBNull(4) ? reader.GetString(4) : null,
                        EstimatedRows: reader.FieldCount > 5 && !reader.IsDBNull(5) ? System.Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture) : null,
                        Reason: ReasonFor(reader.GetString(2), reader.FieldCount > 4 && !reader.IsDBNull(4) ? reader.GetString(4) : null)));
            }

            if (deleteSql != null) TryDelete(command, deleteSql);
            return rows;
        }
        catch (DbException)
        {
            // Best-effort drain (see DatabaseQuench.DrainChangeAudit): an audit-read failure must
            // NEVER disrupt the run. Audit table absent / unreadable (kindling suppressed) — treat
            // as not instrumented.
            return null;
        }
        catch (InvalidOperationException)
        {
            // The shared table connection was reset or closed under concurrency ("Connection is not
            // open"; also covers ObjectDisposedException, its subclass) — a deadlock victim or dropped
            // connection surfaces here because the drain is the last op on that connection. Leave the
            // run honestly not-instrumented instead of masking the real quench result in the finally.
            return null;
        }
    }
}
