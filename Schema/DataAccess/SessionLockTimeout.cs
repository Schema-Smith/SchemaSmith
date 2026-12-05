// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using System.Globalization;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// How long a session waits for another session's lock before it gives up. MySQL and MariaDB bound a metadata lock (what
/// DDL waits on, and what <see cref="SkippedTableWait"/> waits on) by lock_wait_timeout and a row lock by
/// innodb_lock_wait_timeout; both raise 1205. Unset, a session keeps the server's own value.
/// </summary>
public static class SessionLockTimeout
{
    public static string Statement(Platform platform, int seconds)
    {
        var value = seconds.ToString(CultureInfo.InvariantCulture);
        return platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"SET LOCK_TIMEOUT {(seconds * 1000L).ToString(CultureInfo.InvariantCulture)}",
            Platform.PostgreSQL => $"SET lock_timeout = '{value}s'",
            _ => $"SET SESSION lock_wait_timeout = {value}, SESSION innodb_lock_wait_timeout = {value}",
        };
    }

    /// <summary>Sets the lock timeout on an open connection.</summary>
    public static void Apply(IDbConnection connection, Platform platform, int seconds, int commandTimeoutSeconds = 0)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = commandTimeoutSeconds;
        command.CommandText = Statement(platform, seconds);
        command.ExecuteNonQuery();
    }
}
