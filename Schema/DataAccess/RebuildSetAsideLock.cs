// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// A deploy that sets foreign keys aside holds a session-owned lock (shared on SQL Server and PostgreSQL, one named after its session on MySQL and MariaDB) from
/// before it records them until its foreign-key pass ends, and another deploy's foreign-key pass leaves its records to it
/// while it does (RebuildTable and ForeignKeyQuench). The foreign-key pass releases it. A deploy that fails before that pass
/// releases it here, so the lock does not stay on a pooled session after the deploy has ended: a lock held by a session
/// sitting in the pool would keep every other deploy from putting back the records a stopped run left.
/// </summary>
public static class RebuildSetAsideLock
{
    public static void Release(IDbCommand command, Platform platform)
    {
        command.Parameters.Clear();
        command.CommandText = ReleaseSql(platform);
        command.ExecuteNonQuery();
    }

    // Each acquisition counts, so each is released; nothing is held, nothing is done.
    public static string ReleaseSql(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "DECLARE @n INT = 0; WHILE APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') <> 'NoLock' AND @n < 100 " +
                              "BEGIN EXEC sp_releaseapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockOwner = 'Session'; SET @n += 1; END",
        Platform.PostgreSQL => "DO $release$ BEGIN " +
                               "WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ExclusiveLock' " +
                               "AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP " +
                               "PERFORM pg_advisory_unlock(hashtext('SchemaSmith:RebuildSetAside'), 0); END LOOP; " +
                               "WHILE EXISTS (SELECT 1 FROM pg_catalog.pg_locks l WHERE l.locktype = 'advisory' AND l.pid = pg_backend_pid() AND l.mode = 'ShareLock' " +
                               "AND l.objsubid = 2 AND l.classid::int = hashtext('SchemaSmith:RebuildSetAside') AND l.objid::int = 0) LOOP " +
                               "PERFORM pg_advisory_unlock_shared(hashtext('SchemaSmith:RebuildSetAside'), 0); END LOOP; END $release$;",
        _ => "DO RELEASE_LOCK(CONCAT('ss_rbrun_', CONNECTION_ID()))"
    };
}
