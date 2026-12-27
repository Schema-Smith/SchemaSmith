// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Utility;

namespace Schema.Configuration;

/// <summary>
/// What a deploy does about a change that removes data -- a table or a column dropped because the package no longer declares
/// it, or a PostgreSQL row-level security policy it does not declare (H3). <c>allow</c> makes it and says so in the log, <c>warn</c> (the default) also warns and lists it in the summary,
/// <c>fail</c> refuses the step before anything in it is dropped, unless the change is named in <see cref="Accepted"/>.
/// Environment scope only: a package travels to every environment, and an acceptance in the package would carry itself into
/// production.
/// </summary>
/// <remarks>
/// Public so an in-process caller builds the policy and the accepted names exactly as a deploy does. <see cref="AcceptedForSql"/>
/// is the form the destructive-change gate matches; a host that wrote it differently would have an acceptance that never
/// matches, so DestructivePolicyTests pins it.
/// </remarks>
public sealed record DestructivePolicy(string Policy, IReadOnlyList<string> Accepted)
{
    public const string Allow = "allow";
    public const string Warn = "warn";
    public const string Fail = "fail";

    public static DestructivePolicy Default { get; } = new(Warn, []);

    public static DestructivePolicy Read(IConfigurationRoot config)
    {
        if (config == null) return From(null, null);
        var section = config.GetSection(SettingsKeys.AcceptDestructive);
        var values = section.GetChildren().Select(c => c.Value).ToList();
        if (values.Count == 0 && !string.IsNullOrWhiteSpace(section.Value)) values.Add(section.Value);
        return From(config[SettingsKeys.DestructiveChangePolicy], values);
    }

    /// <summary>
    /// The policy from its word (allow, warn or fail; empty is warn) and the accepted names, each entry one name or several
    /// separated by ';' or ','. An unknown word throws <see cref="RunFailedException"/>, naming the setting.
    /// </summary>
    public static DestructivePolicy From(string policyWord, IEnumerable<string> accepted)
    {
        var policy = string.IsNullOrWhiteSpace(policyWord) ? Warn : policyWord.Trim().ToLowerInvariant();
        // A typo must not quietly disarm a safety setting, so an unknown value stops the run.
        if (policy is not (Allow or Warn or Fail))
            throw new RunFailedException($"{SettingsKeys.DestructiveChangePolicy} is '{policyWord}'; it must be allow, warn or fail.");
        var names = (accepted ?? []).SelectMany(v => (v ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
            .Select(Normalize)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new DestructivePolicy(policy, names);
    }

    /// <summary>schema.table or schema.table.column without delimiters, in the case it was written: the gate compares it as the target compares names (#925).</summary>
    public static string Normalize(string name) =>
        string.Join(".", name.Trim().Split('.').Select(part => part.Trim().Trim('[', ']', '"', '`').Trim()));

    /// <summary>The accepted names as the procedures match them: <c>;name;name;</c>, no delimiters.</summary>
    public string AcceptedForSql => Accepted.Count == 0 ? "" : ";" + string.Join(";", Accepted) + ";";
}
