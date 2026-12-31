// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SchemaQuench;

/// <summary>The log lines for the destructive changes a step recorded (H3).</summary>
internal static class DestructiveLog
{
    public const string Action = "destructive";
    public const string NotApplied = "notApplied";
    public const string WouldNotApply = "wouldNotApply";

    public static string Describe(ChangeAuditRow row)
    {
        var what = row.ObjectType switch
        {
            "table drop" => string.IsNullOrEmpty(row.Detail) ? $"table {row.ObjectName} dropped" : $"table {row.ObjectName} handed to the drop hook {row.Detail}",
            "column drop" => string.IsNullOrEmpty(row.Detail) ? $"column {row.ObjectName} dropped" : $"column {row.ObjectName} dropped together with {row.Detail}",
            "policy drop" => $"policy {row.ObjectName} dropped",
            "column replaced" => $"column {row.ObjectName} replaced ({row.Detail}): dropped and added again without its values",
            "type change" => $"column {row.ObjectName} changed {row.Detail}, which changes its values without an error",
            _ => $"{row.ObjectType} {row.ObjectName}{(string.IsNullOrEmpty(row.Detail) ? "" : " " + row.Detail)}",
        };
        return row.EstimatedRows is { } rows ? $"{what} (about {Rows(rows)})" : what;
    }

    /// <summary>What keeps a refused change's object, after "Name each one in AcceptDestructive to proceed, ". For a policy that is PreventDrop only.</summary>
    public static string OtherWaysOut(IReadOnlyCollection<ChangeAuditRow> refused)
    {
        var policies = refused.Count(r => r.ObjectType == "policy drop");
        if (policies == refused.Count) return "restore it to the package, or keep it with PreventDrop.";
        return "restore it to the package, or keep it with DropColumnsRemovedFromProduct or PreventDrop." + (policies > 0 ? " Of the two, only PreventDrop keeps a policy." : "");
    }

    /// <summary>
    /// The rows of one step. A step with a refused change makes none of them, so one named in AcceptDestructive was not
    /// made either; in a preview, would not be.
    /// </summary>
    public static IReadOnlyList<ChangeAuditRow> OfOneStep(IReadOnlyList<ChangeAuditRow> rows)
    {
        var mode = rows.Any(r => r.Action == Action && r.Mode == "refused") ? NotApplied
            : rows.Any(r => r.Action == Action && r.Mode == "wouldRefuse") ? WouldNotApply : null;
        return mode == null ? rows : rows.Select(r => r.Action == Action && r.Mode == "accepted" ? r with { Mode = mode } : r).ToList();
    }

    /// <summary>"1 row", "1,200 rows".</summary>
    public static string Rows(long rows) => $"{rows.ToString("N0", CultureInfo.InvariantCulture)} {(rows == 1 ? "row" : "rows")}";

    /// <summary>Warnings for the changes made under warn, information lines for the rest; refusals are the step's failure.</summary>
    public static IEnumerable<(bool Warn, string Line)> Lines(string scope, IEnumerable<ChangeAuditRow> rows) =>
        rows.Where(r => r.Action == Action).Select(r => r.Mode switch
        {
            "warned" => (true, $"{scope} Destructive change: {Describe(r)}. Name it in AcceptDestructive to record it as intended."),
            "accepted" => (false, $"  Destructive change (accepted): {Describe(r)}"),
            "allowed" => (false, $"  Destructive change: {Describe(r)}"),
            _ => (false, (string)null),
        }).Where(l => l.Item2 != null);
}
