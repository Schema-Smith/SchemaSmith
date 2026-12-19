// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;

namespace SchemaTongs;

/// <summary>
/// MySQL and MariaDB: a table rebuild works through two tables named by the first 45 characters of the table's name and a
/// suffix (SchemaSmith_RebuildTable): the shadow, filled before the swap, and the parked copy, the table as it was, after
/// it. A rebuild stopped between leaves one of them. Which tables in a list are such leftovers, and of which table. A shadow
/// carries the comment the rebuild gives it, naming its table; a table with the name and not the comment is the user's (or a
/// copy from a release that did not mark it).
/// </summary>
internal static class RebuildLeftovers
{
    internal const string ShadowSuffix = "_SchemaSmithRebuild";
    internal const string ParkedSuffix = "_SchemaSmithOld";
    internal const string ShadowCommentPrefix = "SchemaSmith rebuild working copy of ";
    private const int KeptLength = 45;

    internal enum Kind { Shadow, Parked, UnmarkedShadow }

    /// <param name="BaseTable">The table whose rebuild names it, or null when no table does, or more than one could.</param>
    internal sealed record Leftover(string Name, Kind Kind, string BaseTable);

    /// <param name="namesIgnoreCase">
    /// Whether the server compares table names without case (lower_case_table_names 1 or 2), as the rebuild then does: a
    /// rebuild names its working tables from the name the package declares, which under 2 may differ in case from the
    /// table's stored name.
    /// </param>
    /// <param name="commentOf">A table's comment, by its name as listed.</param>
    internal static IReadOnlyDictionary<string, Leftover> Find(IEnumerable<string> tableNames, Func<string, string> commentOf,
        bool namesIgnoreCase = false)
    {
        var compare = namesIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var names = tableNames.ToList();
        // Looked up by names from other catalog columns (a trigger's table, a key's referenced table), which such a server
        // may report in another case.
        var found = new Dictionary<string, Leftover>(namesIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in names)
        {
            var kind = name.EndsWith(ShadowSuffix, StringComparison.OrdinalIgnoreCase) ? Kind.Shadow
                : name.EndsWith(ParkedSuffix, StringComparison.OrdinalIgnoreCase) ? Kind.Parked
                : (Kind?)null;
            if (kind == null) continue;
            var prefix = name[..^(kind == Kind.Shadow ? ShadowSuffix.Length : ParkedSuffix.Length)];
            if (prefix.Length == 0 || prefix.Length > KeptLength) continue;
            var bases = names.Where(t => !IsSuffixed(t) && WorkingPrefix(t).Equals(prefix, compare)).Take(2).ToList();
            if (kind == Kind.Shadow)
            {
                var comment = commentOf(name) ?? "";
                if (!comment.StartsWith(ShadowCommentPrefix, StringComparison.Ordinal))
                {
                    found[name] = new Leftover(name, Kind.UnmarkedShadow, bases.Count == 1 ? bases[0] : null);
                    continue;
                }
                var named = comment[ShadowCommentPrefix.Length..];
                bases = names.Where(t => !IsSuffixed(t) && t.Equals(named, compare) && WorkingPrefix(t).Equals(prefix, compare)).ToList();
            }
            found[name] = new Leftover(name, kind.Value, bases.Count == 1 ? bases[0] : null);
        }
        return found;
    }

    /// <summary>
    /// For a foreign key's related table: the table a parked copy belongs to, quoted as the key quoted the copy, or null
    /// when the key does not reference a parked copy of a table that is there.
    /// </summary>
    internal static string ParkedCopyBase(IReadOnlyDictionary<string, Leftover> leftovers, string relatedTable)
    {
        if (string.IsNullOrEmpty(relatedTable)) return null;
        var quoted = relatedTable.Length > 1 && relatedTable[0] == '`' && relatedTable[^1] == '`';
        var bare = quoted ? relatedTable[1..^1] : relatedTable;
        if (!leftovers.TryGetValue(bare, out var leftover) || leftover.Kind != Kind.Parked || leftover.BaseTable == null) return null;
        return quoted ? $"`{leftover.BaseTable}`" : leftover.BaseTable;
    }

    /// <summary>Whether a foreign key names a database other than this one, compared as the server compares names.</summary>
    internal static bool InAnotherDatabase(string relatedSchema, string thisDatabase, bool namesIgnoreCase)
    {
        var schema = relatedSchema?.Trim('`');
        return !string.IsNullOrEmpty(schema)
            && !schema.Equals(thisDatabase, namesIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool IsSuffixed(string name) =>
        name.EndsWith(ShadowSuffix, StringComparison.OrdinalIgnoreCase) || name.EndsWith(ParkedSuffix, StringComparison.OrdinalIgnoreCase);

    private static string WorkingPrefix(string name) => name.Length > KeptLength ? name[..KeptLength] : name;
}
