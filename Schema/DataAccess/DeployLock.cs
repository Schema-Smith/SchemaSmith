// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// One deploy at a time per database, product, template and schema. Two that overlap both ran every run-once migration
/// neither had recorded, and the older release could undo the newer one's changes; so the second does not wait, it fails
/// that target. The lock belongs to the session: a deploy whose process dies releases it when its connection closes.
/// </summary>
/// <remarks>
/// SHARED CONTRACT. SchemaQuench and any in-process caller that changes a package's objects take this same lock, so
/// they exclude each other only while <see cref="Key"/> and <see cref="LockName"/> produce identical names on both
/// sides. Changing either format lets an older caller and a newer one run at once. DeployLockContractTests pins both.
/// <para>
/// The lock belongs to the session, and a pooled connection's session outlives <c>Close()</c>: a lock left on it stays held
/// while the connection sits in the pool, on every engine (measured: Npgsql's reset on return does not release an advisory
/// lock). So call <see cref="Release"/> in a <c>finally</c> on the connection that took the lock. If <see cref="Release"/>
/// throws on a connection that is still open, end that session rather than return it: on PostgreSQL clear its pool
/// (<c>NpgsqlConnection.ClearPool</c>); on MySQL and MariaDB run <c>KILL CONNECTION_ID()</c> on it, since clearing a
/// MySqlConnector data source's pool does not reach the session; on SQL Server, where <c>sp_reset_connection</c> runs only
/// on reuse, clear its pool (<c>SqlConnection.ClearPool</c>). Each was measured against the engine. SchemaQuench only warns, because its process ends,
/// and every session with it, when the deploy does.
/// </para>
/// </remarks>
public static class DeployLock
{
    // The run-once record and the deploy's work are both scoped to product, template and schema, so a schema template's
    // iterations inside one deploy never meet each other's lock.
    public static string Key(string product, string template, string schema) => $"{product}|{template}|{schema ?? ""}";

    public static bool TryAcquire(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                // An application lock is scoped to the current database by the engine. Session-owned, no wait.
                command.CommandText = $"DECLARE @r INT; EXEC @r = sp_getapplock @Resource = N'{LockName(key)}', @LockMode = 'Exclusive', " +
                                      "@LockOwner = 'Session', @LockTimeout = 0; SELECT @r;";
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) >= 0;
            case Platform.PostgreSQL:
                command.CommandText = $"SELECT pg_try_advisory_lock(hashtext(current_database() || ':{LockName(key)}'))";
                return Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            default:
                // A named lock is server-wide on MySQL and MariaDB, and its name is limited to 64 characters, so the database is
                // folded into a hash. SHA2, because MySQL 9.6 removed MD5.
                command.CommandText = $"SELECT GET_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', '{LockName(key)}'), 256), 32)), 0)";
                return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) == 1;
        }
    }

    public static void Release(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"EXEC sp_releaseapplock @Resource = N'{LockName(key)}', @LockOwner = 'Session';",
            Platform.PostgreSQL => $"SELECT pg_advisory_unlock(hashtext(current_database() || ':{LockName(key)}'))",
            _ => $"SELECT RELEASE_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', '{LockName(key)}'), 256), 32)))"
        };
        command.ExecuteNonQuery();
    }

    // The product's Before scripts run per server ahead of every database, by design on every deploy, so by the time a database's
    // lock is refused they may have run; the message says what this deploy did not change, and no more.
    public static string RefusalMessage(string database, string product, string template, string schema, string holder, string holderSession = null) =>
        $"Another deploy of product '{product}' (template '{template}'{(string.IsNullOrEmpty(schema) ? "" : $", schema '{schema}'")}) is running " +
        $"against {database}{(holder == null ? "" : $": {holder}")}. This deploy changed nothing in {database}. Two deploys of one product " +
        "to one database at once can run its migration scripts twice and let an older release undo a newer one, so run one at a time." +
        (holderSession == null ? "" : " " + holderSession);

    /// <summary>
    /// The session that holds the lock, and the statement that ends it, for the refusal: a deploy stopped while its statement
    /// waited on a lock (the process killed, the client gone) leaves its server session holding the lock until that wait ends,
    /// so a deploy run straight after is refused by a deploy that no longer exists. Null when the engine will not say
    /// (the account cannot see other sessions, or the lock was released in between).
    /// </summary>
    public static string HolderSession(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        var basePlatform = platform.GetBasePlatform();
        command.CommandText = basePlatform switch
        {
            // A session holds an application lock as a lock of its own; reading it needs VIEW SERVER STATE.
            Platform.SqlServer => "SELECT TOP 1 l.request_session_id, s.login_name, s.host_name, DATEDIFF(SECOND, s.last_request_start_time, SYSDATETIME()) "
                                  + "FROM sys.dm_tran_locks l JOIN sys.dm_exec_sessions s ON s.session_id = l.request_session_id "
                                  + "WHERE l.resource_type = 'APPLICATION' AND l.resource_database_id = DB_ID() AND l.request_status = 'GRANT' "
                                  + $"AND l.resource_description LIKE '%[[]{LockName(key)[..32]}]%' AND l.request_session_id <> @@SPID",
            // One bigint key is stored as classid (high half) and objid (low half).
            Platform.PostgreSQL => "SELECT a.pid, a.usename, COALESCE(host(a.client_addr), 'local'), CAST(EXTRACT(EPOCH FROM now() - COALESCE(a.state_change, a.backend_start)) AS bigint) "
                                   + "FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid "
                                   + "WHERE l.locktype = 'advisory' AND l.granted AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database()) "
                                   + "AND l.objsubid = 1 AND ((l.classid::bigint << 32) | l.objid::bigint) = "
                                   + $"hashtext(current_database() || ':{LockName(key)}')::bigint AND a.pid <> pg_backend_pid() LIMIT 1",
            // PROCESSLIST shows another account's session only with PROCESS; the id alone is always known.
            _ => "SELECT h.id, p.USER, p.HOST, p.TIME FROM (SELECT IS_USED_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', "
                 + $"'{LockName(key)}'), 256), 32))) AS id) h LEFT JOIN information_schema.PROCESSLIST p ON p.ID = h.id WHERE h.id IS NOT NULL"
        };
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0)) return null;
        var id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
        var account = reader.IsDBNull(1) ? null : reader.GetString(1);
        var host = reader.IsDBNull(2) ? null : reader.GetString(2);
        long? seconds = reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
        return HolderDescription(basePlatform, id, account, host, seconds);
    }

    internal static string HolderDescription(Platform basePlatform, long id, string account, string host, long? seconds)
    {
        var who = account == null ? "" : $", {account}{(string.IsNullOrEmpty(host) ? "" : $" from {host}")}";
        var since = seconds == null ? "" : $", in its current state for {seconds} s";
        var kill = basePlatform switch
        {
            Platform.SqlServer => $"KILL {id};",
            Platform.PostgreSQL => $"SELECT pg_terminate_backend({id});",
            _ => $"KILL {id};"
        };
        return $"The lock is held by session {id}{who}{since}. If no deploy of this product is running, that session is left over from one "
               + $"that was stopped while it waited, and ending it releases the lock: {kill}";
    }

    /// <summary>The lock's name for a key, before an engine folds in the database. Part of the shared contract.</summary>
    // sp_getapplock takes a resource of up to 255 characters; a hash keeps any key inside it.
    public static string LockName(string key) => "SchemaSmith_Deploy:" + Hash(key);

    // Hex only, so the key needs no escaping in any engine's string literal.
    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
}
