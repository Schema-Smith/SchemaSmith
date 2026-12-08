// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Domain;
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

    // An INFORMATION_SCHEMA read of a table another session's DDL holds waits out lock_wait_timeout twice on MariaDB and
    // MySQL 5.7 (measured on MariaDB 11.4 and MySQL 5.7.44: 11 s at 5), where any other statement waits it once, and
    // MySQL 8.0's does not wait at all. So the engine is given half, rounded up, and no read waits much past the setting.
    public static int EngineSeconds(Platform platform, int seconds) =>
        platform.GetBasePlatform() == Platform.MySQL ? (seconds + 1) / 2 : seconds;

    /// <summary>Sets it on an open extraction connection.</summary>
    public static void Apply(IDbConnection connection, Platform platform, IConfigurationRoot config) =>
        SessionLockTimeout.Apply(connection, platform, EngineSeconds(platform, Seconds(config)));
}
