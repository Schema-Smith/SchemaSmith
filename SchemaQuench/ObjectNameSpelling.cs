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
        "created", "modified", "dropped", "rebuilt", "reapplied", "changed", "dropSuppressed",
        "wouldCreate", "wouldModify", "wouldDrop", "wouldRebuild", "wouldReapply", "wouldChange",
    };

    private static readonly HashSet<string> NotObjectPaths = new(StringComparer.OrdinalIgnoreCase) { "database", "schema" };

    // On the MySQL family these are named by themselves; anything else on a table is table.part.
    private static readonly HashSet<string> SingleName = new(StringComparer.OrdinalIgnoreCase)
    {
        "table", "view", "indexedView", "materializedView", "sequence", "event", "procedure", "function", "schemaBoundModule",
        "temporal", "changeDataCapture", "changeTracking", "rule", "policy", "securityPolicy",
    };

    public static ChangeAuditRow ForPackage(Platform platform, ChangeAuditRow row, string database) =>
        row with { ObjectName = ForPackage(platform, row.ObjectType, row.ObjectName, row.Action, database) };

    internal static string ForPackage(Platform platform, string objectType, string objectName, string action, string database)
    {
        if (string.IsNullOrEmpty(objectName) || !ChangeActions.Contains(action ?? "") || NotObjectPaths.Contains(objectType ?? ""))
            return objectName;
        var suffix = Suffixes.FirstOrDefault(s => objectName.EndsWith(s, StringComparison.Ordinal)) ?? "";
        var parts = Identifier.SplitQualifiedParts(objectName[..^suffix.Length], platform);
        return Spell(platform, objectType, parts, database) + suffix;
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
