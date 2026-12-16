// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Linq;
using Schema.Utility;

namespace Schema.DataAccess;

/// <summary>
/// Npgsql 11 removed multiplexing and rejects its two connection string keywords outright, even set to false, so a
/// connection string an earlier release accepted would stop every PostgreSQL connection. The keywords are taken out,
/// with a warning, before any string reaches the driver.
/// </summary>
public static class RemovedPostgreSqlKeywords
{
    // Every spelling Npgsql 10 accepted: these three, in any case, with surrounding spaces.
    public static readonly string[] Keywords = ["Multiplexing", "Write Coalescing Buffer Threshold Bytes", "WriteCoalescingBufferThresholdBytes"];

    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.OrdinalIgnoreCase);

    internal static Action<string> Warn { get; set; } = message => LogFactory.GetLogger("ProgressLog").Warn(message);

    public static bool IsRemoved(string keyword) => Canonical(keyword) != null;

    // The keyword as Npgsql documented it, whatever spelling the string used.
    private static string Canonical(string keyword) =>
        keyword == null ? null : Keywords.FirstOrDefault(k => string.Equals(k, keyword.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The connection string without the removed keywords; unchanged, character for character, when it has none.</summary>
    public static string Strip(string connectionString)
    {
        if (string.IsNullOrEmpty(connectionString)) return connectionString;
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        var removed = builder.Keys.Cast<string>().Where(IsRemoved).ToList();
        if (removed.Count == 0) return connectionString;
        foreach (var keyword in removed)
        {
            builder.Remove(keyword);
            var canonical = Canonical(keyword);
            if (Warned.TryAdd(canonical, true))
                Warn($"PostgreSQL connection property '{canonical}' was ignored: the PostgreSQL driver no longer supports it. Remove it from the connection properties or connection string.");
        }
        return builder.ConnectionString;
    }

    internal static void ResetWarnings() => Warned.Clear();
}
