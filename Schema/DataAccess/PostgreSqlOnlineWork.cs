// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;

namespace Schema.DataAccess;

/// <summary>
/// OnlineApply on PostgreSQL. A CONCURRENTLY statement cannot run inside a transaction block, and every quench
/// procedure is one, so the procedures queue them (<c>SchemaSmith.DeferOnlineWork</c>) and this runs the queue on the
/// same session once the procedure has returned: each statement alone, then its follow-up. A build that fails leaves
/// its index behind, invalid, so that index is dropped and the build tried once more; a second failure is the deploy's,
/// with the invalid index dropped first so the next deploy starts clean. A build that fails without leaving an invalid
/// index (the name is taken by a valid index on another table) fails at once, and that index is left alone. A statement
/// that fails for good runs its OnFailure first, which takes away the scratch check or key a refused validation leaves.
/// </summary>
/// <remarks>
/// Public because whoever calls a table procedure with OnlineApply on must run the queue afterwards on the same session,
/// or the online builds are queued and never run. SchemaQuench does it after every pass; an in-process caller does the
/// same. Nothing queued is a no-op.
/// </remarks>
public static class PostgreSqlOnlineWork
{
    internal sealed record Item(string Description, string Statement, string CleanupIndex, string FollowUp, string OnFailure);

    private const string QueueTable = "pg_temp.temp_deferred_online_work";

    /// <summary>Runs whatever the last procedure queued on this session; <paramref name="logStatement"/> sees each statement.</summary>
    public static void Run(IDbCommand command, Action<string> log, Action<string> logStatement)
    {
        command.Parameters.Clear();
        var items = Read(command);
        foreach (var item in items)
            RunOne(command, item, log, logStatement);
        if (items.Count > 0)
            Execute(command, $"DROP TABLE IF EXISTS {QueueTable}");
    }

    internal static List<Item> Read(IDbCommand command)
    {
        var items = new List<Item>();
        command.CommandText = $"SELECT to_regclass('{QueueTable}') IS NOT NULL";
        if (!Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture))
            return items;

        command.CommandText = $"SELECT \"Description\", \"Statement\", \"CleanupIndex\", \"FollowUp\", \"OnFailure\" FROM {QueueTable} ORDER BY \"Seq\"";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            items.Add(new Item(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        return items;
    }

    private static void RunOne(IDbCommand command, Item item, Action<string> log, Action<string> logStatement)
    {
        log($"    {item.Description}");
        logStatement(item.Statement);
        try
        {
            RunStatement(command, item, log);
        }
        catch (DbException) when (!string.IsNullOrWhiteSpace(item.OnFailure))
        {
            TryUndo(command, item.OnFailure, log, logStatement);
            throw;
        }

        if (!string.IsNullOrWhiteSpace(item.FollowUp))
        {
            logStatement(item.FollowUp);
            Execute(command, item.FollowUp);
        }
    }

    private static void RunStatement(IDbCommand command, Item item, Action<string> log)
    {
        try
        {
            Execute(command, item.Statement);
        }
        catch (DbException) when (item.CleanupIndex != null && IsInvalidIndex(command, item.CleanupIndex))
        {
            // Named by the line above as every other line names it, not by the quoted name the cleanup statement uses.
            log("    The build stopped and left the index invalid; dropping it and building once more");
            if (!TryDropInvalidIndex(command, item.CleanupIndex, log)) throw;
            try
            {
                Execute(command, item.Statement);
            }
            catch (DbException)
            {
                if (IsInvalidIndex(command, item.CleanupIndex))
                    TryDropInvalidIndex(command, item.CleanupIndex, log);
                throw;
            }
        }
    }

    // The statement's own failure is what the deploy reports; an undo that fails too is logged, and the next deploy's keys
    // step drops a scratch constraint it finds.
    private static void TryUndo(IDbCommand command, string undo, Action<string> log, Action<string> logStatement)
    {
        logStatement(undo);
        try
        {
            Execute(command, undo);
        }
        catch (DbException e)
        {
            log($"    Could not take away what the failed step added ({e.Message.Split('\n')[0].Trim()}); the next deploy does");
        }
    }

    private static bool IsInvalidIndex(IDbCommand command, string index)
    {
        command.CommandText = $"SELECT EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('{index.Replace("'", "''")}') AND NOT indisvalid)";
        return Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The drop waits for the same sessions the build did, so under a lock timeout it can fail for the same reason. The index
    // is then left invalid -- unused by queries -- and the next deploy finds it invalid and builds it again; the build's own
    // failure is what the deploy reports.
    private static bool TryDropInvalidIndex(IDbCommand command, string index, Action<string> log)
    {
        try
        {
            Execute(command, $"DROP INDEX CONCURRENTLY IF EXISTS {index}");
            return true;
        }
        catch (DbException e)
        {
            log($"    Could not drop the invalid index while another session holds the table ({e.Message.Split('\n')[0].Trim()}); the next deploy builds it again");
            return false;
        }
    }

    private static void Execute(IDbCommand command, string sql)
    {
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
