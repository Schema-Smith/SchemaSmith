// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Settings;

/// <summary>
/// The character set and collation a MySQL-family server is built with. The server itself does not say: whatever sets
/// <c>character_set_server</c> or <c>collation_server</c>, an option file or the command line, MySQL reports it as compiled
/// in, and MariaDB reports the value that was set as the default. Read from each version with
/// <c>mysqld --no-defaults --verbose --help</c>; a version between two rows was not, and has none.
/// </summary>
public static class BuiltInCharacterSet
{
    private static readonly List<(Platform Platform, int From, int Before, string CharacterSet, string Collation)> Rows =
    [
        (Platform.MySQL, 800, 908, "utf8mb4", "utf8mb4_0900_ai_ci"),
        (Platform.MySQL, 2600, 2700, "utf8mb4", "utf8mb4_0900_ai_ci"),
        (Platform.MariaDb, 1002, 1105, "latin1", "latin1_swedish_ci"),
        (Platform.MariaDb, 1108, 1400, "utf8mb4", "utf8mb4_uca1400_ai_ci")
    ];

    /// <returns>Null for a version whose build is not known here.</returns>
    public static (string CharacterSet, string Collation)? Of(Platform platform, string serverVersion) =>
        VersionHelper.ParseDetectedVersion(serverVersion, platform) is { } version
            ? Rows.Where(r => r.Platform == platform && version >= r.From && version < r.Before).Select(r => ((string, string)?)(r.CharacterSet, r.Collation)).FirstOrDefault()
            : null;

    /// <summary>What SchemaTongs says of a server whose build is not known here; null where there is nothing to say.</summary>
    public static string NoteOnAnUnknownBuild(Platform platform, string serverVersion) =>
        // MySQL 5.7 does not say of any variable that it was changed, which has a note of its own.
        Of(platform, serverVersion) != null || (platform == Platform.MySQL && (serverVersion ?? "").StartsWith("5.", System.StringComparison.Ordinal))
            ? null
            : $"This release does not know the default character set of {platform} {serverVersion}: character_set_server and collation_server are left out if an " +
              "option file or the command line set them. Name them in ShouldCast:SettingsAllowlist to capture them.";
}
