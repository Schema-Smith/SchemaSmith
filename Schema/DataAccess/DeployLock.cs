// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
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
    // The database as the MySQL and MariaDB lock name carries it. A server that folds names (lower_case_table_names 1 or 2)
    // takes two spellings as one database, so both must name one lock; on one that does not they are two databases, and a
    // shared lock would refuse a deploy to the other.
    private const string MySqlDatabase = "IF(@@lower_case_table_names = 0, DATABASE(), LOWER(DATABASE()))";

    public static string Key(string product, string template, string schema) => $"{product}|{template}|{schema ?? ""}";

    public static bool TryAcquire(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                // An application lock is scoped to the current database by the engine. Session-owned, no wait. Then the work lock,
                // as on PostgreSQL: exclusive for an instant to prove no session of another deploy is still working, then shared.
                command.CommandText = $"DECLARE @r INT, @w INT; EXEC @r = sp_getapplock @Resource = N'{LockName(key)}', @LockMode = 'Exclusive', " +
                                      "@LockOwner = 'Session', @LockTimeout = 0; " +
                                      $"IF @r >= 0 BEGIN EXEC @w = sp_getapplock @Resource = N'{WorkLockName(key)}', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; " +
                                      $"IF @w >= 0 BEGIN EXEC sp_releaseapplock @Resource = N'{WorkLockName(key)}', @LockOwner = 'Session'; " +
                                      $"EXEC @w = sp_getapplock @Resource = N'{WorkLockName(key)}', @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0; END " +
                                      $"ELSE BEGIN EXEC sp_releaseapplock @Resource = N'{LockName(key)}', @LockOwner = 'Session'; SET @r = -1; END END; SELECT @r;";
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) >= 0;
            case Platform.PostgreSQL:
                // The deploy lock, then the work lock exclusively for an instant: a session another deploy left behind still
                // holds the work lock (shared) while its statement runs, so this deploy is refused until it ends. Then the work
                // lock is held shared, as every working session of this deploy holds it (JoinWork). The deploy lock's own
                // statement is unchanged, so an older caller that takes only it still excludes this one.
                // CASE, never AND: PostgreSQL folds "unlock() AND false" to false without calling the unlock, which left the
                // deploy lock on the refused deploy's pooled session.
                command.CommandText = $"SELECT CASE WHEN pg_try_advisory_lock(hashtext(current_database() || ':{LockName(key)}')) THEN "
                                      + $"CASE WHEN pg_try_advisory_lock({WorkLock(key)}) THEN "
                                      + $"CASE WHEN pg_advisory_unlock({WorkLock(key)}) THEN pg_try_advisory_lock_shared({WorkLock(key)}) ELSE false END "
                                      + $"WHEN pg_advisory_unlock(hashtext(current_database() || ':{LockName(key)}')) THEN false ELSE false END ELSE false END";
                return Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            default:
                // A named lock is server-wide on MySQL and MariaDB, and its name is limited to 64 characters, so the database is
                // folded into a hash. SHA2, because MySQL 9.6 removed MD5. A session that already holds it is not given it again:
                // the engine counts each GET_LOCK, so one release at the end would have left the lock on the pooled session.
                var name = $"CONCAT('SSD_', LEFT(SHA2(CONCAT({MySqlDatabase}, ':', '{LockName(key)}'), 256), 32))";
                command.CommandText = $"SELECT IF(IS_USED_LOCK({name}) <=> CONNECTION_ID(), 1, GET_LOCK({name}, 0))";
                return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) == 1;
        }
    }

    public static void Release(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            // Only where this session holds it: a session reopened under the deploy holds nothing, and the release would fail.
            Platform.SqlServer => $"IF APPLOCK_MODE('public', N'{LockName(key)}', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'{LockName(key)}', @LockOwner = 'Session'; " +
                                  $"IF APPLOCK_MODE('public', N'{WorkLockName(key)}', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'{WorkLockName(key)}', @LockOwner = 'Session';",
            Platform.PostgreSQL => $"SELECT pg_advisory_unlock(hashtext(current_database() || ':{LockName(key)}')), pg_advisory_unlock_shared({WorkLock(key)})",
            _ => $"SELECT RELEASE_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT({MySqlDatabase}, ':', '{LockName(key)}'), 256), 32)))"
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
    public static string HolderSession(IDbCommand command, Platform platform, string key, IReadOnlyCollection<long> notThese = null)
    {
        command.Parameters.Clear();
        var basePlatform = platform.GetBasePlatform();
        var excluded = notThese is { Count: > 0 } ? string.Join(", ", notThese.Select(id => id.ToString(CultureInfo.InvariantCulture))) : null;
        command.CommandText = basePlatform switch
        {
            // A session holds an application lock as a lock of its own; reading it needs VIEW SERVER STATE.
            Platform.SqlServer => "SELECT TOP 1 l.request_session_id, s.login_name, s.host_name, DATEDIFF(SECOND, s.last_request_start_time, SYSDATETIME()) "
                                  + "FROM sys.dm_tran_locks l JOIN sys.dm_exec_sessions s ON s.session_id = l.request_session_id "
                                  + "WHERE l.resource_type = 'APPLICATION' AND l.resource_database_id = DB_ID() AND l.request_status = 'GRANT' "
                                  + $"AND l.resource_description LIKE '%[[]{LockName(key)[..32]}]%' AND l.request_session_id <> @@SPID"
                                  + (excluded == null ? "" : $" AND l.request_session_id NOT IN ({excluded})"),
            // One bigint key is stored as classid (high half) and objid (low half).
            Platform.PostgreSQL => "SELECT a.pid, a.usename, COALESCE(host(a.client_addr), 'local'), CAST(EXTRACT(EPOCH FROM now() - COALESCE(a.state_change, a.backend_start)) AS bigint) "
                                   + "FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid "
                                   + "WHERE l.locktype = 'advisory' AND l.granted AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database()) "
                                   + "AND l.objsubid = 1 AND ((l.classid::bigint << 32) | l.objid::bigint) IN "
                                   + $"(hashtext(current_database() || ':{LockName(key)}')::bigint, {WorkLock(key)}::bigint) AND a.pid <> pg_backend_pid() "
                                   + (excluded == null ? "" : $"AND a.pid NOT IN ({excluded}) ")
                                   + $"ORDER BY (((l.classid::bigint << 32) | l.objid::bigint) = hashtext(current_database() || ':{LockName(key)}')::bigint) DESC LIMIT 1",
            // PROCESSLIST shows another account's session only with PROCESS; the id alone is always known.
            _ => $"SELECT h.id, p.USER, p.HOST, p.TIME FROM (SELECT IS_USED_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT({MySqlDatabase}, ':', "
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
               + "that was stopped while it waited. If it has already been ended, the lock clears by itself once the server has finished ending it; "
               + $"if not, ending it releases the lock: {kill}";
    }

    /// <summary>
    /// A deploy's main session, reopened mid-run, taking the deploy lock back. Its own working sessions still hold the work lock
    /// (shared), so the proof <see cref="TryAcquire"/> makes, that no session holds it, cannot hold here: instead every session
    /// holding the deploy lock or the work lock must be one of <paramref name="ownSessions"/>, the deploy's working sessions.
    /// Where the engine will not list the holders (SQL Server without VIEW SERVER STATE), nothing is taken and the answer says so.
    /// MySQL and MariaDB have no work lock: the deploy lock is taken as at the start.
    /// </summary>
    public static RetakeResult Retake(IDbCommand command, Platform platform, string key, IReadOnlyCollection<long> ownSessions)
    {
        var basePlatform = platform.GetBasePlatform();
        if (basePlatform is not (Platform.SqlServer or Platform.PostgreSQL))
            return new RetakeResult(TryAcquire(command, platform, key) ? RetakeOutcome.Retaken : RetakeOutcome.HeldByAnother, null);
        command.Parameters.Clear();
        command.CommandText = basePlatform == Platform.SqlServer
            ? $"DECLARE @r INT; EXEC @r = sp_getapplock @Resource = N'{LockName(key)}', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;"
            : $"SELECT pg_try_advisory_lock(hashtext(current_database() || ':{LockName(key)}'))";
        var taken = basePlatform == Platform.SqlServer
            ? Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) >= 0
            : Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!taken) return new RetakeResult(RetakeOutcome.HeldByAnother, null);
        List<long> holders;
        try
        {
            holders = Holders(command, basePlatform, key);
        }
        catch (DbException)
        {
            holders = null;
        }
        if (holders == null)
        {
            Release(command, platform, key);
            return new RetakeResult(RetakeOutcome.NotChecked, null);
        }
        var other = holders.Where(id => !ownSessions.Contains(id)).Cast<long?>().FirstOrDefault();
        if (other != null)
        {
            Release(command, platform, key);
            return new RetakeResult(RetakeOutcome.HeldByAnother, other);
        }
        JoinWork(command, platform, key);
        return new RetakeResult(RetakeOutcome.Retaken, null);
    }

    // Every other session holding the deploy lock or the work lock. On SQL Server both names begin alike, and the view keeps
    // only 32 characters of a name, so a session holding either is listed.
    private static List<long> Holders(IDbCommand command, Platform basePlatform, string key)
    {
        command.Parameters.Clear();
        command.CommandText = basePlatform == Platform.SqlServer
            ? UnlessDenied("SELECT DISTINCT CAST(l.request_session_id AS BIGINT) FROM sys.dm_tran_locks l WHERE l.resource_type = 'APPLICATION' AND l.resource_database_id = DB_ID() "
              + $"AND l.request_status = 'GRANT' AND l.resource_description LIKE '%[[]{LockName(key)[..32]}]%' AND l.request_session_id <> @@SPID")
            : "SELECT DISTINCT pid FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) "
              + $"AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) IN (hashtext(current_database() || ':{LockName(key)}')::bigint, {WorkLock(key)}::bigint) "
              + "AND pid <> pg_backend_pid()";
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        return ids.Contains(NotReadable) ? null : ids;
    }

    private const long NotReadable = -1;

    // SQL Server: the lock list needs VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE from 2022). A deploy's connection logs
    // each error the server sends as it arrives, so a denied read is caught in the batch and answers -1 instead.
    private static string UnlessDenied(string select) => $"BEGIN TRY {select}; END TRY BEGIN CATCH SELECT CAST({NotReadable} AS BIGINT); END CATCH";

    /// <summary>
    /// PostgreSQL: a working session of the deploy holds the work lock (shared) for as long as it works, and releases it with
    /// <see cref="LeaveWork"/> before it goes back to the pool. A deploy killed while one of those sessions runs a statement
    /// leaves that session running; until its statement ends, the next deploy is refused, naming it. The other engines run a
    /// deploy's work on the session that holds the deploy lock (MySQL, MariaDB) or end a killed client's sessions (SQL Server).
    /// </summary>
    public static void JoinWork(IDbCommand command, Platform platform, string key)
    {
        var basePlatform = platform.GetBasePlatform();
        if (basePlatform is not (Platform.PostgreSQL or Platform.SqlServer)) return;
        command.Parameters.Clear();
        command.CommandText = basePlatform == Platform.PostgreSQL
            ? $"SELECT pg_advisory_lock_shared({WorkLock(key)})"
            : $"DECLARE @w INT; EXEC @w = sp_getapplock @Resource = N'{WorkLockName(key)}', @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0; " +
              "IF @w < 0 RAISERROR('The deploy''s work lock could not be joined', 16, 1);";
        command.ExecuteNonQuery();
    }

    public static void LeaveWork(IDbCommand command, Platform platform, string key)
    {
        var basePlatform = platform.GetBasePlatform();
        if (basePlatform is not (Platform.PostgreSQL or Platform.SqlServer)) return;
        command.Parameters.Clear();
        command.CommandText = basePlatform == Platform.PostgreSQL
            ? $"SELECT pg_advisory_unlock_shared({WorkLock(key)})"
            : $"IF APPLOCK_MODE('public', N'{WorkLockName(key)}', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'{WorkLockName(key)}', @LockOwner = 'Session';";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Whether this session still holds the deploy lock: a main session that was replaced, or ended by someone else, has lost
    /// it while the deploy's other sessions went on working.
    /// </summary>
    public static bool StillHeld(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"SELECT CASE WHEN APPLOCK_MODE('public', N'{LockName(key)}', 'Session') = 'Exclusive' THEN 1 ELSE 0 END",
            Platform.PostgreSQL => "SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND granted AND pid = pg_backend_pid() AND mode = 'ExclusiveLock' "
                                   + $"AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = hashtext(current_database() || ':{LockName(key)}')::bigint) THEN 1 ELSE 0 END",
            _ => $"SELECT CASE WHEN IS_USED_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT({MySqlDatabase}, ':', '{LockName(key)}'), 256), 32))) = CONNECTION_ID() THEN 1 ELSE 0 END"
        };
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>
    /// The session that holds the deploy lock, or null when none does. A working session that had to reopen checks that it
    /// is still its own deploy's main session before it joins the work lock again: if another deploy holds it, its own main
    /// is gone and it must stop rather than work beside the other deploy.
    /// </summary>
    public static long? LockHolder(IDbCommand command, Platform platform, string key)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => UnlessDenied("SELECT TOP 1 CAST(l.request_session_id AS BIGINT) FROM sys.dm_tran_locks l WHERE l.resource_type = 'APPLICATION' AND l.resource_database_id = DB_ID() "
                                  + $"AND l.request_status = 'GRANT' AND l.request_mode = 'X' AND l.resource_description LIKE '%[[]{LockName(key)[..32]}]%'"),
            Platform.PostgreSQL => "SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND granted AND mode = 'ExclusiveLock' AND objsubid = 1 "
                                   + $"AND ((classid::bigint << 32) | objid::bigint) = hashtext(current_database() || ':{LockName(key)}')::bigint LIMIT 1",
            _ => $"SELECT IS_USED_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT({MySqlDatabase}, ':', '{LockName(key)}'), 256), 32)))"
        };
        var value = command.ExecuteScalar();
        if (value is null or DBNull) return null;
        var id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return id == NotReadable ? throw new LockListNotReadableException() : id;
    }

    /// <summary>
    /// MySQL and MariaDB: whether a session is in the server's session list as this account sees it. Without the PROCESS
    /// privilege another account's sessions are not listed, so false means ended, ending, or not visible to this account.
    /// </summary>
    public static bool InSessionList(IDbCommand command, long sessionId)
    {
        command.Parameters.Clear();
        command.CommandText = $"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE ID = {sessionId.ToString(CultureInfo.InvariantCulture)}";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>This session's id, as the engine's lock views name it.</summary>
    public static long SessionId(IDbCommand command, Platform platform)
    {
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "SELECT @@SPID",
            Platform.PostgreSQL => "SELECT pg_backend_pid()",
            _ => "SELECT CONNECTION_ID()"
        };
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string WorkLockName(string key) => LockName(key) + ":work";

    private static string WorkLock(string key) => $"hashtext(current_database() || ':{LockName(key)}:work')";

    /// <summary>The lock's name for a key, before an engine folds in the database. Part of the shared contract.</summary>
    // sp_getapplock takes a resource of up to 255 characters; a hash keeps any key inside it.
    public static string LockName(string key) => "SchemaSmith_Deploy:" + Hash(key);

    // Hex only, so the key needs no escaping in any engine's string literal.
    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
}

public enum RetakeOutcome { Retaken, HeldByAnother, NotChecked }

/// <summary>What a main session's <see cref="DeployLock.Retake"/> found; <see cref="Holder"/> is the other deploy's session, when known.</summary>
public sealed record RetakeResult(RetakeOutcome Outcome, long? Holder);

/// <summary>SQL Server: the account may not read the server's lock list (VIEW SERVER STATE), so who holds a lock is unknown.</summary>
public sealed class LockListNotReadableException() : Exception("This account cannot read the server's list of locks.");
