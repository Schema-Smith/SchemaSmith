// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using Schema.Domain;

namespace SchemaQuench;

/// <summary>Which record says a run-once script has run, and which scripts one record could not tell apart.</summary>
internal static class RunOnceRecords
{
    /// <summary>
    /// The record under which the script at <paramref name="path"/> has run, or null. A record that differs from the path only
    /// in case is the script's own, respelled, unless the package still has a script of the record's exact spelling.
    /// </summary>
    public static string For(string path, IReadOnlyCollection<string> recorded, IReadOnlySet<string> packagePaths)
    {
        if (recorded.Contains(path, StringComparer.Ordinal)) return path;
        return recorded.FirstOrDefault(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase) && !packagePaths.Contains(r));
    }

    /// <summary>The unique key's length on MySQL and MariaDB (Kindling_CompletedMigrationScripts.json); SQL Server's holds the whole path.</summary>
    public const int MySqlKeyLength = 200;

    private static string InKey(string path, Platform platform) =>
        platform.GetBasePlatform() == Platform.MySQL && path.Length > MySqlKeyLength ? path[..MySqlKeyLength] : path;

    /// <summary>
    /// The scripts of one slot whose paths the record's key reads as one. The second of such a pair could never be
    /// recorded, so it would run on every deploy.
    /// </summary>
    public static List<(string First, string Second, string Collation)> OneRecordForTwo(IDbCommand command, Platform platform, IEnumerable<string> paths)
    {
        var pairs = new List<(string, string, string)>();
        if (platform.GetBasePlatform() == Platform.PostgreSQL) return pairs;
        string collation = null;
        foreach (var alike in paths.Distinct(StringComparer.Ordinal).GroupBy(p => DuplicateDeclarations.BroadKey(InKey(p, platform), platform)).Where(g => g.Count() > 1))
        {
            collation ??= RecordCollation(command, platform);
            var names = alike.OrderBy(p => p, StringComparer.Ordinal).ToList();
            for (var i = 0; i < names.Count; i++)
                pairs.AddRange(names.Skip(i + 1).Where(other => IsOneKey(command, platform, collation, InKey(names[i], platform), InKey(other, platform))).Select(other => (names[i], other, collation)));
        }
        return pairs;
    }

    // The table is not there before the first deploy; the kindle then creates it with the database's collation.
    private static string RecordCollation(IDbCommand command, Platform platform)
    {
        command.Parameters?.Clear();
        command.CommandText = platform.GetBasePlatform() == Platform.SqlServer
            ? "SELECT ISNULL((SELECT collation_name FROM sys.columns WHERE [object_id] = OBJECT_ID(N'SchemaSmith.CompletedMigrationScripts') AND [name] = N'ScriptPath'), "
              + "CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS NVARCHAR(128)))"
            : "SELECT COALESCE((SELECT MAX(COLLATION_NAME) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() "
              + "AND TABLE_NAME = 'SchemaSmith_CompletedMigrationScripts' AND COLUMN_NAME = 'ScriptPath'), @@collation_database)";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool IsOneKey(IDbCommand command, Platform platform, string collation, string first, string second)
    {
        var sqlServer = platform.GetBasePlatform() == Platform.SqlServer;
        string Text(string path) => sqlServer
            ? $"N'{path.Replace("'", "''")}'"
            : $"CONVERT('{path.Replace("\\", "\\\\").Replace("'", "''")}' USING {collation.Split('_')[0]})";
        command.CommandText = $"SELECT CASE WHEN {Text(first)} = {Text(second)} COLLATE {collation} THEN 1 ELSE 0 END";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }
}
