// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Another session's DDL holding a MySQL or MariaDB table, deterministically: an open transaction keeps a shared lock on a
/// partner table, and a RENAME of both is granted the table first (the partner's name sorts after it) and then waits on the
/// partner, holding the table's exclusive lock until it is killed. <see cref="IsHeld"/> is the control: a plain read of
/// the table must time out.
/// </summary>
public sealed class MetadataLockHold : IDisposable
{
    private readonly IDbConnection _holder;
    private readonly IDbConnection _renamer;
    private readonly IDbConnection _watcher;
    private readonly string _database;
    private readonly string _qualifiedTable;
    private readonly long _renamerId;
    private readonly Task _rename;

    public MetadataLockHold(Func<IDbConnection> openConnection, string database, string table, string partner)
    {
        string Q(string name) => $"`{database}`.`{name}`";
        _database = database;
        _qualifiedTable = Q(table);
        _holder = openConnection();
        _renamer = openConnection();
        _watcher = openConnection();
        Exec(_holder, "START TRANSACTION");
        Scalar(_holder, $"SELECT SQL_NO_CACHE COUNT(*) FROM {Q(partner)}");
        _renamerId = Convert.ToInt64(Scalar(_renamer, "SELECT CONNECTION_ID()"));
        var rename = $"RENAME TABLE {Q(table)} TO {Q(table + "_h")}, {Q(partner)} TO {Q(partner + "_h")}";
        _rename = Task.Run(() =>
        {
            using var cmd = _renamer.CreateCommand();
            cmd.CommandTimeout = 0;
            cmd.CommandText = rename;
            cmd.ExecuteNonQuery();
        });
        for (var i = 0; i < 100 && !(Scalar(_watcher, $"SELECT IFNULL(MAX(STATE), '') FROM information_schema.PROCESSLIST WHERE ID = {_renamerId}")?.ToString() ?? "")
                 .Contains("metadata lock", StringComparison.OrdinalIgnoreCase); i++)
            Thread.Sleep(100);
    }

    public bool IsHeld()
    {
        try
        {
            Exec(_watcher, "SET SESSION lock_wait_timeout = 1");
            Scalar(_watcher, $"SELECT SQL_NO_CACHE COUNT(*) FROM {_qualifiedTable}");
            return false;
        }
        catch (DbException e) when (e.Message.Contains("Lock wait timeout", StringComparison.OrdinalIgnoreCase)) { return true; }
    }

    /// <summary>Whether a session of this database's, other than the hold's own RENAME, is waiting on a table's lock.</summary>
    public bool AnotherSessionWaitsOnALock() =>
        Convert.ToInt64(Scalar(_watcher, $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = '{_database}' AND ID <> {_renamerId} AND STATE LIKE '%metadata lock%'")) > 0;

    private bool _released;

    // Safe to call twice: a test may end the hold part-way through and leave the using block to call it again.
    public void Dispose()
    {
        if (_released) return;
        _released = true;
        try { Exec(_watcher, $"KILL QUERY {_renamerId}"); }
        catch (DbException) { /* the rename may already have ended */ }
        try { _rename.Wait(TimeSpan.FromMinutes(1)); }
        catch (AggregateException) { /* the killed RENAME ends in "Query execution was interrupted" */ }
        try { Exec(_holder, "ROLLBACK"); }
        finally
        {
            _holder.Dispose();
            _renamer.Dispose();
            _watcher.Dispose();
        }
    }

    private static void Exec(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 60;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object Scalar(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 60;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
