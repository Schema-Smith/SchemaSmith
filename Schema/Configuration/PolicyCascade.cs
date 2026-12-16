// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Configuration;

/// <summary>
/// How a deploy resolves a setting declared at several levels (environment, product, template, table). Public so an
/// in-process caller resolves them exactly as SchemaQuench does rather than keeping its own copy.
/// </summary>
public static class PolicyCascade
{
    public static bool ResolveCascadedFlag(bool? env, bool? product, bool? template, bool defaultValue)
    {
        var effective = defaultValue;
        var locked = false;
        foreach (var level in new[] { env, product, template })
        {
            if (!level.HasValue) continue;
            if (!level.Value) { effective = false; locked = true; }
            else if (!locked) { effective = true; }
        }
        return effective;
    }

    // ResolveCascadedFlag (above) and ResolveCascadedPolicy (below) resolve their cascades by DIFFERENT
    // rules on purpose. Neither is a bug in the other; do not "fix" one to match.
    //
    //   ResolveCascadedFlag  — veto / AND. A false at ANY level locks the result false and the levels
    //                          COMBINE into a single answer.
    //   ResolveCascadedPolicy — most-specific-wins on the WHOLE object. The nearest non-null level is
    //                          returned entire and no other level is consulted at all.
    //
    // So a table declaring only `Mode: ALWAYS` does NOT pick up the product's `Threshold` — it gets its
    // own policy, whole. Blending the levels field-by-field would hand a partially-specified table a
    // trigger its author never wrote, which is the opposite of what a per-table override is for.
    public static RebuildPolicy ResolveCascadedPolicy(RebuildPolicy env, RebuildPolicy product, RebuildPolicy template, RebuildPolicy table) =>
        table ?? template ?? product ?? env ?? new RebuildPolicy();

    /// <summary>
    /// Composes the environment tier's <see cref="RebuildPolicy"/> from its three flat settings keys.
    /// Returns null when none of them is set, so an unconfigured environment stays absent from the
    /// cascade rather than shadowing a product/template policy with an all-defaults object.
    /// </summary>
    public static RebuildPolicy ReadEnvRebuildPolicy(IConfiguration config)
    {
        var mode = config[SettingsKeys.RebuildPolicyMode];
        var threshold = config[SettingsKeys.RebuildPolicyThreshold];
        var onOrderMismatch = ConfigBool(config[SettingsKeys.RebuildPolicyOnOrderMismatch]);

        if (string.IsNullOrWhiteSpace(mode) && string.IsNullOrWhiteSpace(threshold) && !onOrderMismatch.HasValue)
            return null;

        var policy = new RebuildPolicy { OnOrderMismatch = onOrderMismatch == true };
        if (!string.IsNullOrWhiteSpace(mode)) policy.Mode = mode.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(threshold))
        {
            if (!int.TryParse(threshold, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedThreshold))
                throw new RunFailedException($"{SettingsKeys.RebuildPolicyThreshold} is '{threshold}', which is not a whole number. "
                                             + "Set it to a number of changes, or leave it out to use the package's setting.");
            policy.Threshold = parsedThreshold;
        }
        return policy;
    }

    private static bool? ConfigBool(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : bool.TryParse(raw, out var parsed) ? parsed : null;
}
