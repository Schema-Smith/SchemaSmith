// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// The objectName every section of the deployment summary and the drift report uses: the package's own spelling, so a
/// row can be matched to what the package declares. The engines' audit rows spelled it several ways (SQL Server bracketed
/// some parts and not others; the MySQL family put the database in front of some names). On SQL Server every part is
/// bracketed; on PostgreSQL and the MySQL family no part is quoted, and the MySQL family names no database, which the
/// row's target already does.
/// </summary>
internal static class ObjectNameSpelling
{
    // A row that records a change to an object. Downgrades, refusals and destructive changes keep their own text: a
    // destructive change is named as AcceptDestructive takes it.
    private static readonly HashSet<string> ChangeActions = new(StringComparer.Ordinal)
    {
        "created", "modified", "dropped", "renamed", "rebuilt", "reapplied", "changed", "dropSuppressed", "waiting",
        "wouldCreate", "wouldModify", "wouldDrop", "wouldRename", "wouldRebuild", "wouldReapply", "wouldChange", "wouldKeep",
    };

    private static readonly HashSet<string> NotObjectPaths = new(StringComparer.OrdinalIgnoreCase) { "database", "schema" };

    // On the MySQL family these are named by themselves; anything else on a table is table.part.
    private static readonly HashSet<string> SingleName = new(StringComparer.OrdinalIgnoreCase)
    {
        "table", "view", "indexedView", "materializedView", "sequence", "event", "procedure", "function", "package", "schemaBoundModule",
        "temporal", "changeDataCapture", "changeTracking", "rule", "policy", "securityPolicy",
    };

    // A rename carries its old name in Detail, spelled the same way.
    public static ChangeAuditRow ForPackage(Platform platform, ChangeAuditRow row, string database) =>
        row with
        {
            ObjectName = ForPackage(platform, row.ObjectType, row.ObjectName, row.Action, database),
            Detail = row.Action is "renamed" or "wouldRename" ? ForPackage(platform, row.ObjectType, row.Detail, row.Action, database) : row.Detail,
        };

    internal static string ForPackage(Platform platform, string objectType, string objectName, string action, string database)
    {
        if (string.IsNullOrEmpty(objectName) || !ChangeActions.Contains(action ?? "") || NotObjectPaths.Contains(objectType ?? ""))
            return objectName;
        var suffix = Suffixes.FirstOrDefault(s => objectName.EndsWith(s, StringComparison.Ordinal)) ?? "";
        var parts = Identifier.SplitQualifiedParts(objectName[..^suffix.Length], platform);
        return Spell(platform, objectType, parts, database) + suffix;
    }

    // #781: a preview only prints a rename, so a later step can still name the object, or what belongs to it, by its old
    // name, where the deploy that made the rename names the new one. The preview's rows are respelled to match it: table
    // renames first, since a column rename names its table by the new name. Rows already spelled by ForPackage.
    public static List<ChangeAuditRow> WithPreviewRenames(Platform platform, List<ChangeAuditRow> rows)
    {
        if (!rows.Any(IsRename)) return rows;
        var comparer = platform.GetBasePlatform() == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        // Longest first: one freed name can start with another.
        var freed = rows.Where(IsRename).Select(r => Identifier.SplitQualifiedParts(r.Detail, platform)[^1])
            .SelectMany(n => new[] { n, Identifier.EscapeDelimited(n, platform) }).Distinct().OrderByDescending(n => n.Length).ToList();

        // A column renamed in a renamed table can be recorded under the table's old name, so it takes the table rename too.
        var tables = RenameMap(platform, rows.Where(r => IsRename(r) && r.ObjectType == "table"));
        rows = rows.Select(r => !IsPreviewChange(r) || (IsRename(r) && r.ObjectType == "table") ? r
            : IsRename(r) ? r with { ObjectName = Renamed(platform, r.ObjectType, r.ObjectName, tables, comparer), Detail = Renamed(platform, r.ObjectType, r.Detail, tables, comparer) }
            : r with { ObjectName = Renamed(platform, r.ObjectType, r.ObjectName, tables, comparer) }).ToList();

        // Below the table a name has no children, so a rename names one object: the same kind, exactly. An index can share
        // its column's name, and the column's own unnamed default and check carry its name with a suffix.
        var others = rows.Where(r => IsRename(r) && r.ObjectType != "table").ToList();
        rows = rows.Select(r =>
        {
            if (!IsPreviewChange(r) || IsRename(r)) return r;
            var applicable = RenameMap(platform, others.Where(o => SameKind(o.ObjectType, r)))
                .Where(m => m.Old.Count == PartCount(platform, r.ObjectName)).ToList();
            return applicable.Count == 0 ? r : r with { ObjectName = Renamed(platform, r.ObjectType, r.ObjectName, applicable, comparer) };
        }).ToList();

        return rows.Select(r => r with { ObjectName = WithoutReusedMark(r.ObjectName, freed), Detail = WithoutReusedMark(r.Detail, freed) }).ToList();
    }

    // A name a rename frees and the package declares again is two objects to a preview, so the engines' scripts put this in
    // front of the new one's.
    internal const string ReusedMark = "new:";

    internal static string WithoutReusedMark(string text, List<string> freed) =>
        string.IsNullOrEmpty(text) ? text : freed.Aggregate(text, (t, name) => t.Replace(ReusedMark + name, name));

    private static readonly HashSet<string> IndexKinds = new(StringComparer.Ordinal) { "index", "constraint", "xmlIndex", "fullTextIndex" };

    private static bool SameKind(string renamedType, ChangeAuditRow row) =>
        renamedType == row.ObjectType
        || (renamedType == "column" && Suffixes.Any(s => row.ObjectName.EndsWith(s, StringComparison.Ordinal)))
        || (renamedType != "column" && IndexKinds.Contains(renamedType) && IndexKinds.Contains(row.ObjectType ?? ""));

    private static int PartCount(Platform platform, string objectName)
    {
        var suffix = Suffixes.FirstOrDefault(s => objectName.EndsWith(s, StringComparison.Ordinal)) ?? "";
        return Identifier.SplitQualifiedParts(objectName[..^suffix.Length], platform).Count;
    }

    private static bool IsRename(ChangeAuditRow r) => r.Action == "wouldRename" && !string.IsNullOrEmpty(r.Detail) && !string.IsNullOrEmpty(r.ObjectName);

    private static bool IsPreviewChange(ChangeAuditRow r) =>
        r.Action is { } a && a.StartsWith("would", StringComparison.Ordinal) && ChangeActions.Contains(a)
        && !string.IsNullOrEmpty(r.ObjectName) && !NotObjectPaths.Contains(r.ObjectType ?? "");

    private static List<(List<string> Old, List<string> New)> RenameMap(Platform platform, IEnumerable<ChangeAuditRow> renames) =>
        renames.Select(r => (Old: Identifier.SplitQualifiedParts(r.Detail, platform), New: Identifier.SplitQualifiedParts(r.ObjectName, platform))).ToList();

    private static string Renamed(Platform platform, string objectType, string objectName, List<(List<string> Old, List<string> New)> renames, StringComparer comparer)
    {
        var suffix = Suffixes.FirstOrDefault(s => objectName.EndsWith(s, StringComparison.Ordinal)) ?? "";
        var parts = Identifier.SplitQualifiedParts(objectName[..^suffix.Length], platform);
        var changed = false;
        foreach (var (old, @new) in renames)
        {
            if (parts.Count < old.Count || !old.Select((p, i) => comparer.Equals(p, parts[i])).All(x => x)) continue;
            parts = @new.Concat(parts.Skip(old.Count)).ToList();
            changed = true;
            // In a chain the new name is another rename's old one.
            break;
        }
        return changed ? Spell(platform, objectType, parts, null) + suffix : objectName;
    }

    // What an audit row appends to the name of the object a column's unnamed check or default, or a temporal table's
    // retention, belongs to.
    private static readonly string[] Suffixes = [" (check)", " (default)", " (retention)"];

    private static string Spell(Platform platform, string objectType, List<string> parts, string database)
    {
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                return string.Join(".", parts.Select(p => $"[{Identifier.EscapeDelimited(p, Platform.SqlServer)}]"));
            case Platform.MySQL:
                var expected = SingleName.Contains(objectType ?? "") ? 1 : 2;
                if (parts.Count > expected && string.Equals(parts[0], database, StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
                return string.Join(".", parts);
            default:
                return string.Join(".", parts);
        }
    }
}
