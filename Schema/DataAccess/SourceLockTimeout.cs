// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.DataAccess;

/// <summary>
/// Source:LockTimeoutSeconds: how long an extraction session waits for a table another session's DDL holds. Extraction
/// commands have no time limit by default (Source:CommandTimeoutSeconds), so without it such a read waits as long as the
/// server's own lock wait, a year unless it was changed.
/// </summary>
public static class SourceLockTimeout
{
    public const int DefaultSeconds = 30;

    public static int Seconds(IConfigurationRoot config)
    {
        var raw = config?[SettingsKeys.SourceLockTimeoutSeconds];
        if (string.IsNullOrWhiteSpace(raw)) return DefaultSeconds;
        if (int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 86400) return seconds;
        throw new RunFailedException($"{SettingsKeys.SourceLockTimeoutSeconds} is '{raw}'; it must be a whole number of seconds from 1 to 86400.");
    }

    /// <summary>
    /// Sets it on an open extraction connection. An INFORMATION_SCHEMA read of a table another session's DDL holds waits out
    /// lock_wait_timeout twice on MariaDB and MySQL 5.7 (measured on MariaDB 11.4 and MySQL 5.7.44: 11 s at 5), so those are
    /// given half, rounded up; a read that waits once there runs inside <see cref="WaitWhole"/>.
    /// </summary>
    public static void Apply(IDbConnection connection, Platform platform, IConfigurationRoot config)
    {
        var seconds = Seconds(config);
        SessionLockTimeout.Apply(connection, platform, CatalogReadsWaitTwice(connection, platform) ? Half(seconds) : seconds);
    }

    /// <summary>
    /// Gives the reads inside the scope, which wait for a table once, the whole setting. Null where the session has it already.
    /// </summary>
    public static IDisposable WaitWhole(IDbCommand command, Platform platform, IConfigurationRoot config = null)
    {
        var connection = command.Connection;
        if (!CatalogReadsWaitTwice(connection, platform)) return null;
        var seconds = Seconds(config ?? FactoryContainer.ResolveOrCreate<IConfigurationRoot>());
        SessionLockTimeout.Apply(connection, platform, seconds);
        return new HalfAgain(connection, platform, Half(seconds));
    }

    private static int Half(int seconds) => (seconds + 1) / 2;

    private static bool CatalogReadsWaitTwice(IDbConnection connection, Platform platform) =>
        platform.GetBasePlatform() == Platform.MySQL && connection is DbConnection { ServerVersion: { } version }
        && (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) || version.StartsWith("5.", StringComparison.Ordinal));

    private sealed class HalfAgain(IDbConnection connection, Platform platform, int seconds) : IDisposable
    {
        public void Dispose()
        {
            // A read that failed can have closed the connection, and its own error is the one to report.
            if (connection.State == ConnectionState.Open) SessionLockTimeout.Apply(connection, platform, seconds);
        }
    }
}
