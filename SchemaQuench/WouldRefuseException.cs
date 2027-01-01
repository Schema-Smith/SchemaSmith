// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;

namespace SchemaQuench;

/// <summary>A preview that found what a deploy would refuse whatever the stored rows are.</summary>
internal sealed class WouldRefuseException(string message, bool destructive) : Schema.Utility.RunFailedException(message)
{
    public const string Action = "wouldRefuse";

    /// <summary>A change stored rows would make the deploy refuse. Only a warning: a script of the package may correct them first.</summary>
    public const string FailsAction = "wouldFail";

    public bool Destructive => destructive;

    /// <summary>The refusals among one target's audit rows, or null when there are none.</summary>
    public static WouldRefuseException Of(IReadOnlyCollection<ChangeAuditRow> rows)
    {
        var destructive = rows.Where(r => r.Action == DestructiveLog.Action && r.Mode == Action).Select(DestructiveLog.Describe).ToList();
        var others = rows.Where(r => r.Action == Action).Select(r => $"{r.ObjectType} {r.ObjectName}: {r.Detail}").Distinct(StringComparer.Ordinal).ToList();
        var parts = new List<string>();
        if (destructive.Count > 0) parts.Add("Destructive change would be refused (DestructiveChangePolicy is fail): " + string.Join("; ", destructive) + ".");
        if (others.Count > 0) parts.Add("The deploy would refuse: " + string.Join("; ", others) + ".");
        return parts.Count == 0 ? null : new WouldRefuseException(string.Join(" ", parts), destructive.Count > 0);
    }
}
