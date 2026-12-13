// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain.MariaDb;

namespace Schema.Utility;

/// <summary>
/// A MariaDB VECTOR index's <c>M</c> and <c>DISTANCE</c> are in no INFORMATION_SCHEMA table before 13.1, only in
/// <c>SHOW CREATE TABLE</c>, which writes each one only when it was declared. Extraction reads them from that text.
/// </summary>
public static class MariaDbVectorIndexOptions
{
    private static readonly Regex VectorLine = new(
        @"^\s*VECTOR\s+(?:KEY|INDEX)\s+`(?<name>(?:[^`]|``)+)`(?<rest>[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex Option = new(
        @"`?(?<key>M|DISTANCE)`?\s*=\s*'?(?<value>[A-Za-z0-9_]+)'?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    public static Dictionary<string, (int? M, string Distance)> Read(string createTable)
    {
        var options = new Dictionary<string, (int? M, string Distance)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(createTable)) return options;
        foreach (Match line in VectorLine.Matches(createTable))
        {
            // The options follow the column list; a COMMENT before them is quoted and cannot hold the closing paren.
            var rest = line.Groups["rest"].Value;
            var afterColumns = rest[(rest.IndexOf(')') + 1)..];
            afterColumns = Regex.Replace(afterColumns, @"COMMENT\s+'(?:[^']|'')*'", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            int? m = null;
            string distance = null;
            foreach (Match option in Option.Matches(afterColumns))
            {
                if (option.Groups["key"].Value.Equals("M", StringComparison.OrdinalIgnoreCase) && int.TryParse(option.Groups["value"].Value, out var value))
                    m = value;
                else if (option.Groups["key"].Value.Equals("DISTANCE", StringComparison.OrdinalIgnoreCase))
                    distance = option.Groups["value"].Value.ToLowerInvariant();
            }
            options[line.Groups["name"].Value.Replace("``", "`")] = (m, distance);
        }
        return options;
    }

    /// <summary>
    /// Whether a deployed VECTOR index was built with a different <c>M</c> or <c>DISTANCE</c> than it declares, so it has
    /// to be rebuilt: MariaDB has no ALTER for either. An option left undeclared, on either side, is the server's default.
    /// </summary>
    public static bool NeedsRebuild(MariaDbIndex declared, string createTable, int serverDefaultM, string serverDefaultDistance)
    {
        if (!string.Equals(declared.IndexType, "VECTOR", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Read(createTable).TryGetValue(Unquote(declared.Name), out var live)) return false;
        return OptionsDiffer(declared, live, serverDefaultM, serverDefaultDistance);
    }

    /// <summary>A table's live VECTOR index, as INFORMATION_SCHEMA.STATISTICS lists it. <c>Owned</c>: the product's own.</summary>
    public sealed record LiveIndex(string Name, string Column, string Comment, bool Visible, bool Owned);

    /// <summary>
    /// Whether the deploy has to build a declared VECTOR index with an <c>M</c> this server refuses. One built before an
    /// upgrade lowered the limit keeps working, but only for as long as nothing about it changes: a changed option, column,
    /// comment, visibility or letter case in its name drops it and builds it again (RebuildChangedVectorIndexes and the
    /// modified-index steps of ModifiedTableQuench and IndexOnlyQuench). <paramref name="columnOldName"/> is the name its
    /// column has until this deploy renames it; a column, and an index of the product's own, are renamed in place.
    /// </summary>
    public static bool NeedsAnMPastTheLimit(MariaDbIndex declared, LiveIndex live, string createTable, int limit, int serverDefaultM,
        string serverDefaultDistance, string columnOldName = null)
    {
        if (!(declared.M > limit)) return false;
        if (live == null || !Read(createTable).TryGetValue(live.Name, out var options)) return true;
        if (OptionsDiffer(declared, options, serverDefaultM, serverDefaultDistance)) return true;

        var column = Unquote(declared.IndexColumns);
        if (live.Column != column && (string.IsNullOrEmpty(columnOldName) || live.Column != Unquote(columnOldName))) return true;
        if (declared.Unique || declared.UniqueConstraint) return true;

        var name = Unquote(declared.Name);
        if (!string.Equals(live.Name, name, StringComparison.OrdinalIgnoreCase)) return !live.Owned;
        return live.Name != name || live.Visible != declared.Visible || (live.Comment ?? "") != (declared.Description ?? declared.Comment ?? "");
    }

    private static bool OptionsDiffer(MariaDbIndex declared, (int? M, string Distance) live, int serverDefaultM, string serverDefaultDistance) =>
        (declared.M ?? serverDefaultM) != (live.M ?? serverDefaultM)
        || !string.Equals(declared.Distance ?? serverDefaultDistance, live.Distance ?? serverDefaultDistance, StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string name)
    {
        name = name?.Trim();
        return name is { Length: > 1 } && name[0] == '`' && name[^1] == '`' ? name[1..^1].Replace("``", "`") : name ?? "";
    }

    /// <summary>Sets each VECTOR index's <see cref="MariaDbIndex.M"/> and <see cref="MariaDbIndex.Distance"/>.</summary>
    public static void Apply(IEnumerable<Schema.Domain.Index> indexes, string createTable)
    {
        var options = Read(createTable);
        if (options.Count == 0) return;
        foreach (var index in indexes.OfType<MariaDbIndex>())
        {
            if (!options.TryGetValue(Unquote(index.Name), out var found)) continue;
            index.M ??= found.M;
            index.Distance ??= found.Distance;
        }
    }
}
