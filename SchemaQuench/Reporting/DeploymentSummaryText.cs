// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Schema.Domain;

namespace SchemaQuench.Reporting;

/// <summary>
/// Pure formatter that renders a <see cref="DeploymentSummary"/> (E2's model) into a
/// human-readable markdown string — the HUMAN channel twin of <see cref="DeploymentSummaryJson"/>'s
/// machine channel. Mirrors the <see cref="PreFlightReporter"/> pattern (a <c>public static
/// class</c>, no side effects, fully unit-testable) except it returns one joined string — built
/// with <c>"\n"</c>, not <c>Environment.NewLine</c>, so output is deterministic across OS — instead
/// of a line list. No wiring, no assembly, no I/O: purely a projection of the model already handed
/// to it.
/// </summary>
public static class DeploymentSummaryText
{
    /// <summary>
    /// Renders the full report. Some sections are unconditional (Targets, Migration Scripts,
    /// Timing, Object Changes always appear, even when empty); others are conditional on the
    /// data actually being present:
    /// <list type="bullet">
    ///   <item>Failures — only when <see cref="DeploymentSummary.Failures"/> is non-empty.</item>
    ///   <item>WhatIf — only when <see cref="DeploymentSummary.WhatIf"/> is non-null (i.e. a
    ///   WhatIf-mode run).</item>
    ///   <item>Bottlenecks (a Timing sub-section) — only when
    ///   <see cref="TimingSummary.Bottlenecks"/> is non-empty.</item>
    ///   <item>Object Changes always renders, but shows the literal <c>(not instrumented)</c>
    ///   marker instead of counts when <see cref="ObjectChangeSummary.Instrumented"/> is false —
    ///   the zeroed counts in that case are placeholders, not measurements, and must not be
    ///   printed as if they were real.</item>
    /// </list>
    /// </summary>
    public static string Render(DeploymentSummary summary)
    {
        var lines = new List<string>();

        RenderHeader(summary, lines);
        RenderTargets(summary, lines);
        RenderMigrationScripts(summary, lines);
        RenderTiming(summary, lines);
        RenderFailures(summary, lines);
        RenderAppliedBeforeTheFailure(summary, lines);
        RenderWhatIf(summary, lines);
        RenderObjectChanges(summary, lines);
        RenderChanges(summary, lines);
        RenderPreventDrop(summary, lines);
        RenderUnsupportedDowngrade(summary, lines);
        RenderDestructive(summary, lines);
        RenderSettings(summary, lines);
        RenderDrift(summary, lines);

        return string.Join("\n", lines);
    }

    // The file ends with a newline, so `cat` of it leaves the shell prompt on a line of its own.
    public static string RenderFile(DeploymentSummary summary) => Render(summary) + "\n";

    private static void RenderHeader(DeploymentSummary summary, List<string> lines)
    {
        var run = summary.Run;
        lines.Add("# Deployment Summary");
        lines.Add("");
        lines.Add($"- Product: {run.Product}");
        lines.Add($"- Platform: {run.Platform}");
        lines.Add($"- Mode: {run.Mode}");
        if (run.TableScope is { Count: > 0 } scope)
            lines.Add($"- Scoped to {scope.Count} table(s): {string.Join(", ", scope)} (no other table, script, view, type or data was checked)");
        lines.Add($"- Outcome: {run.Outcome}");
        lines.Add($"- Exit code: {run.ExitCode}");
        lines.Add($"- Duration: {run.DurationMs}ms");
        lines.Add($"- Started (UTC): {FormatUtc(run.StartedUtc)}");
        lines.Add($"- Finished (UTC): {FormatUtc(run.FinishedUtc)}");
        if (run.Id != null) lines.Add($"- Run: {RunLine(run)}");
        lines.Add("");
    }

    // The host is left out: this file is what gets pasted into pull requests and tickets.
    private static string RunLine(RunInfo run)
    {
        var parts = new List<string> { Short(run.Id.ToString(), 8) };
        if (run.Label != null) parts.Add(run.Label);
        if (run.Source is { } source && (Short(source.Commit, 7) ?? source.Branch) is { } where)
            parts.Add(source.Repository == null ? where : $"{source.Repository}@{where}");
        if (run.Ci?.Pipeline != null) parts.Add(run.Ci.RunId == null ? run.Ci.Pipeline : $"{run.Ci.Pipeline} #{run.Ci.RunId}");
        if (run.ResumesRunId != null) parts.Add($"resumes {Short(run.ResumesRunId.ToString(), 8)}");
        return string.Join(" · ", parts);
    }

    private static string Short(string value, int length) => value == null || value.Length <= length ? value : value[..length];

    private static void RenderTargets(DeploymentSummary summary, List<string> lines)
    {
        var targets = summary.Targets;
        lines.Add($"## Targets ({targets.Count})");
        if (targets.Count == 0)
        {
            lines.Add("- (no targets)");
        }
        else
        {
            foreach (var engine in EngineLines(summary.Run.Platform, targets))
                lines.Add($"- Engine: {engine}");
            foreach (var target in targets)
                lines.Add($"- {FormatScope(target.Server, target.Database, target.Schema)} — {target.Template} — {target.Outcome} — {target.DurationMs}ms");
        }
        lines.Add("");
    }

    // A fleet of hundreds runs on a handful of engines, so it is one line per distinct engine, not one per target.
    private static IEnumerable<string> EngineLines(string platform, IReadOnlyList<TargetSummary> targets)
    {
        var name = Enum.TryParse<Platform>(platform, out var known) ? known.ToDisplayName() : platform;
        return targets.Where(t => t.Engine != null)
            .GroupBy(t => DescribeEngine(name, t.Engine))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}: {g.Count()} target{(g.Count() == 1 ? "" : "s")}");
    }

    private static string DescribeEngine(string name, TargetEngine engine) =>
        $"{name} {engine.Version}{(engine.Edition == null ? "" : $" {engine.Edition}")}"
        + (engine.CompatibilityLevel == null ? "" : $", compatibility {engine.CompatibilityLevel}");

    private static void RenderMigrationScripts(DeploymentSummary summary, List<string> lines)
    {
        var scripts = summary.MigrationScripts;
        lines.Add($"## Migration Scripts ({scripts.Count})");
        foreach (var script in scripts)
            lines.Add($"- {script.Path} — {FormatScope(script.Server, script.Database, script.Schema)}" +
                      (script.Outcome == "Skipped" ? " — skipped (SHOULD NOT APPLY)" : ""));
        lines.Add("");
    }

    private static void RenderTiming(DeploymentSummary summary, List<string> lines)
    {
        var timing = summary.Timing;
        lines.Add("## Timing");
        lines.Add($"- Total: {timing.TotalMs}ms");
        lines.Add("");

        lines.Add("### By Slot");
        foreach (var slot in timing.BySlot)
            lines.Add($"- {slot.Slot}: {slot.TotalMs}ms ({slot.TargetCount} targets)");
        lines.Add("");

        lines.Add("### By Database");
        foreach (var db in timing.ByDatabase)
            lines.Add($"- {db.Database}: {db.TotalMs}ms");
        lines.Add("");

        if (timing.Bottlenecks.Count > 0)
        {
            lines.Add("### Bottlenecks");
            foreach (var bottleneck in timing.Bottlenecks)
                lines.Add($"- {bottleneck.Scope} / {bottleneck.Slot} — {bottleneck.DurationMs}ms");
            lines.Add("");
        }
    }

    // Nothing is rolled back when a run fails, so a failed run says what it had already applied: the scripts that
    // ran, the schema changes made and the data delivered. Resume continues from there.
    private static readonly HashSet<string> NotAChange = new(StringComparer.Ordinal) { "unchanged", "skipped", "downgraded", "dropSuppressed", "waiting" };

    private static void RenderAppliedBeforeTheFailure(DeploymentSummary summary, List<string> lines)
    {
        if (summary.Run.Outcome is not (RunOutcome.PartialFailure or RunOutcome.Aborted)) return;
        var migrations = summary.MigrationScripts.Where(m => m.Outcome == "Ran")
            .Select(m => (Target: FormatScope(m.Server, m.Database, m.Schema) ?? "", Item: $"migration script {CodeSpan(m.Path)} ran"));
        var details = summary.ObjectChanges?.Details ?? [];
        var changes = details
            .Where(d => !d.Action.StartsWith("would", StringComparison.Ordinal) && !NotAChange.Contains(d.Action))
            .Select(d => (Target: FormatScope(d.Server, d.Database, d.Schema) ?? "", Item: DescribeChange(d)));
        var applied = migrations.Concat(changes).ToList();
        lines.Add($"## Applied Before The Failure ({applied.Count})");
        lines.Add("Nothing here was rolled back. `--ResumeQuench` continues from where the run stopped.");
        // Grouped by target, in the order each was first reached: on a fleet run the same change is made in many places,
        // and what matters for recovery is which ones. A change with no recorded target is listed first, ungrouped.
        foreach (var group in applied.GroupBy(a => a.Target).OrderBy(g => g.Key.Length == 0 ? 0 : 1))
        {
            if (group.Key.Length > 0) lines.Add($"### {group.Key}");
            foreach (var item in group)
                lines.Add($"- {item.Item}");
        }
        lines.Add("");
    }

    private static void RenderFailures(DeploymentSummary summary, List<string> lines)
    {
        var failures = summary.Failures;
        if (failures.Count == 0)
            return;

        lines.Add($"## Failures ({failures.Count})");
        foreach (var failure in failures)
            lines.Add($"- {failure.Phase} {failure.ScopeKey}: {failure.Error}");
        lines.Add("");
    }

    private static void RenderWhatIf(DeploymentSummary summary, List<string> lines)
    {
        var whatIf = summary.WhatIf;
        if (whatIf == null)
            return;

        lines.Add("## WhatIf");
        lines.Add($"- Would apply: {whatIf.WouldApply.Count}");
        lines.Add($"- Would skip: {whatIf.WouldSkip.Count}");
        lines.Add($"- Would deliver: {whatIf.WouldDeliver.Count}");
        lines.Add("");
    }

    private static void RenderObjectChanges(DeploymentSummary summary, List<string> lines)
    {
        var objectChanges = summary.ObjectChanges;
        lines.Add("## Object Changes");

        if (!objectChanges.Instrumented)
        {
            var provisioned = objectChanges.Details.Where(d => d.ObjectType is "database" or "schema").ToList();
            if (provisioned.Count == 0) lines.Add("- (not instrumented)");
            foreach (var d in provisioned) lines.Add($"- {DescribeProvisioned(d)}");
            return;
        }

        var created = objectChanges.Created;
        var modified = objectChanges.Modified;
        var dropped = objectChanges.Dropped;
        lines.Add($"- Created: tables={created.Tables}, columns={created.Columns}, indexes={created.Indexes}, constraints={created.Constraints}, foreignKeys={created.ForeignKeys}, procedures={created.Procedures}, views={created.Views}, functions={created.Functions}");
        lines.Add($"- Modified: tables={modified.Tables}, columns={modified.Columns}");
        lines.Add($"- Dropped: tables={dropped.Tables}, columns={dropped.Columns}, indexes={dropped.Indexes}, constraints={dropped.Constraints}, foreignKeys={dropped.ForeignKeys}, other={dropped.Other}");
        lines.Add($"- Ran (object scripts): {objectChanges.ScriptsRan}");
        lines.Add($"- Unchanged (object scripts): {objectChanges.ScriptsUnchanged}");
    }

    private static string DescribeProvisioned(ObjectChangeDetail d)
    {
        var what = d.ObjectType == "schema" ? $"Schema `{d.ObjectName}` in `{d.Database}`" : $"Database `{d.ObjectName}`";
        var where = string.IsNullOrEmpty(d.Server) ? "" : $" on `{d.Server}`";
        return d.Action == "wouldCreate"
            ? $"{what}{where} does not exist yet: it would be created, and every object the package declares would be created in it."
            : $"{what}{where} was created.";
    }

    // A pull-request comment is this file, and a reviewer approves objects, not counts. Capped so a large first deploy
    // stays inside GitHub's comment limit; the JSON report keeps every row.
    private const int ChangeListCap = 200;

    private static void RenderChanges(DeploymentSummary summary, List<string> lines)
    {
        var objectChanges = summary.ObjectChanges;
        if (objectChanges is not { Instrumented: true } || summary.Run.Outcome is RunOutcome.PartialFailure or RunOutcome.Aborted) return;
        var changes = objectChanges.Details.Where(d => !NotAChange.Contains(d.Action)).ToList();
        if (changes.Count == 0) return;

        lines.Add("");
        lines.Add($"## Changes ({changes.Count})");
        // A fleet run makes the same changes on many targets: targets whose lists match share one heading. Targets finish in
        // any order, so they are sorted, and the summary reads the same from one run to the next.
        var groups = GroupByTarget(changes, d => new Target(d.Server ?? "", d.Database ?? "", d.Schema ?? ""),
            items => items.OrderBy(d => ChangeRank(d.Action)).Select(DescribeChange));
        var listed = 0;
        var shown = 0;
        foreach (var (targets, items) in groups.TakeWhile(_ => listed < ChangeListCap))
        {
            if (!targets[0].IsNone) lines.Add($"### {TargetList(targets)}");
            var take = Math.Min(items.Count, ChangeListCap - listed);
            foreach (var item in items.Take(take))
                lines.Add($"- {item}");
            listed += take;
            // A line under several targets is a change on each, so what is left is counted as the heading counts it.
            shown += take * targets.Count;
        }
        var rest = changes.Count - shown;
        if (rest > 0) lines.Add($"- … and {rest} more: `SchemaQuench - Summary.json` lists every one under `objectChanges.details`.");
    }

    private sealed record Target(string Server, string Database, string Schema)
    {
        public bool IsNone => Server.Length == 0 && Database.Length == 0 && Schema.Length == 0;
    }

    // Targets whose lists match share one heading, and the headings are sorted, so a summary reads the same from one run
    // to the next though targets finish in any order. Items with no target come first, under no heading.
    private static List<(List<Target> Targets, List<string> Items)> GroupByTarget<T>(IEnumerable<T> rows, Func<T, Target> targetOf,
        Func<IEnumerable<T>, IEnumerable<string>> describe) =>
        rows.GroupBy(targetOf)
            .Select(g => (Target: g.Key, Items: describe(g).ToList()))
            .GroupBy(g => (g.Target.IsNone, string.Join("\n", g.Items)))
            .Select(same => (Targets: same.Select(g => g.Target).OrderBy(t => t.Server, StringComparer.Ordinal)
                .ThenBy(t => t.Database, StringComparer.Ordinal).ThenBy(t => t.Schema, StringComparer.Ordinal).ToList(), same.First().Items))
            .OrderBy(g => g.Targets[0].IsNone ? 0 : 1)
            .ThenBy(g => FormatScope(g.Targets[0].Server, g.Targets[0].Database, g.Targets[0].Schema), StringComparer.Ordinal)
            .ToList();

    // A server every target shares is named once, before the first.
    private static string TargetList(List<Target> targets)
    {
        var sharedServer = targets.All(t => t.Server == targets[0].Server && t.Database.Length > 0);
        var names = targets.Take(3).Select((t, i) => sharedServer && i > 0
            ? t.Schema.Length == 0 ? t.Database : $"{t.Database} [{t.Schema}]"
            : FormatScope(t.Server, t.Database, t.Schema));
        return string.Join(", ", names) + (targets.Count > 3 ? $" and {targets.Count - 3} more" : "");
    }

    private static int ChangeRank(string action) => Verb(action) switch
    {
        "refuse" => -1,
        "dropped" or "drop" => 0,
        "rebuilt" or "rebuild" => 1,
        "modified" or "modify" or "renamed" or "changed" or "change" => 2,
        "created" or "create" => 3,
        _ => 4
    };

    private static string Verb(string action) =>
        action.StartsWith("would", StringComparison.Ordinal) && action.Length > 5 ? char.ToLowerInvariant(action[5]) + action[6..] : action;

    private static string DescribeChange(ObjectChangeDetail change)
    {
        // In a code span, so a name cannot be read as Markdown or as an @mention where the summary is posted.
        var name = CodeSpan(change.ObjectName);
        var what = change.ObjectType == "dataDelivery" ? $"data {name}" : $"{change.ObjectType} {name}";
        var verb = Verb(change.Action);
        var from = verb == "rename" || change.Action == "renamed" ? (string.IsNullOrEmpty(change.From) ? "" : $" from {CodeSpan(change.From)}") : "";
        if (verb == change.Action) return $"{what} {verb}{from}";
        var participle = verb switch
        {
            "drop" => "dropped",
            "rebuild" => "rebuilt",
            "modify" => "modified",
            "reapply" => "reapplied",
            _ when verb.EndsWith('e') => verb + "d",
            _ => verb + "ed"
        };
        var why = verb == "refuse" && !string.IsNullOrEmpty(change.Reason) ? $": {CodeSpan(change.Reason)}" : "";
        return $"{what} would be {participle}{from}{why}";
    }

    private static string CodeSpan(string text)
    {
        text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
        var fence = new string('`', LongestBacktickRun(text) + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') ? " " : "";
        return $"{fence}{pad}{text}{pad}{fence}";
    }

    private static int LongestBacktickRun(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest;
    }

    private static void RenderPreventDrop(DeploymentSummary summary, List<string> lines)
    {
        var preventDrop = summary.PreventDrop;
        if (preventDrop == null)
            return;

        lines.Add("");
        lines.Add("## PreventDrop (no-drop protection)");
        if (preventDrop.WouldDrop.Count == 0)
        {
            lines.Add("- Protection active — no drops were suppressed this run.");
            return;
        }
        lines.Add($"- Protection active — {preventDrop.WouldDrop.Count} drop(s) suppressed (object removed from product but not dropped):");
        foreach (var entry in preventDrop.WouldDrop)
            lines.Add($"  - {entry.ObjectType}: {entry.ObjectName}");
    }

    private static void RenderUnsupportedDowngrade(DeploymentSummary summary, List<string> lines)
    {
        var downgrade = summary.UnsupportedDowngrade;
        if (downgrade == null)
            return;

        lines.Add("");
        lines.Add("## Unsupported Feature Downgrades");
        lines.Add($"{downgrade.Downgrades.Count} feature(s) declared but unsupported at the target version — emitted without the unsupported aspect:");
        var groups = GroupByTarget(downgrade.Downgrades, e => new Target(e.Server ?? "", e.Database ?? "", e.Schema ?? ""),
            entries => entries.Select(e => $"{e.Feature}: {e.ObjectName}").OrderBy(s => s, StringComparer.Ordinal));
        foreach (var (targets, items) in groups)
        {
            if (!targets[0].IsNone) lines.Add($"### {TargetList(targets)}");
            foreach (var item in items)
                lines.Add($"- {item}");
        }
    }

    private static void RenderDestructive(DeploymentSummary summary, List<string> lines)
    {
        var destructive = summary.Destructive;
        if (destructive == null)
            return;

        lines.Add("");
        lines.Add("## Destructive Changes");
        lines.Add($"- DestructiveChangePolicy: {destructive.Policy}");
        foreach (var change in destructive.Changes)
        {
            var made = change.Outcome is not (DestructiveLog.NotApplied or DestructiveLog.Unknown);
            var what = change.Kind switch
            {
                "tableDrop" => string.IsNullOrEmpty(change.Detail) ? made ? "table dropped" : "table drop" : $"table handed to the drop hook {change.Detail}", "columnDrop" => made ? "column dropped" : "column drop", "policyDrop" => "policy dropped", "typeChange" => "type change", "columnReplaced" => "column replaced",
                _ => change.Kind,
            };
            var rows = change.EstimatedRows is { } n ? $", about {DestructiveLog.Rows(n)}" : "";
            var accepted = change.Accepted ? ", accepted" : "";
            lines.Add($"  - {change.ObjectName}: {what}{rows} -- {change.Outcome}{accepted} ({FormatScope(change.Server, change.Database, null)})");
        }
    }

    private static void RenderSettings(DeploymentSummary summary, List<string> lines)
    {
        if (summary.SettingOutcomes == null) return;
        lines.Add("");
        lines.Add("## Settings");
        foreach (var (label, counts) in new[] { ("Server", summary.SettingOutcomes.Server), ("Database", summary.SettingOutcomes.Database) })
        {
            if (counts == null) continue;
            var parts = new[]
            {
                (counts.Changed, "changed"), (counts.PendingRestart, "waiting for a restart"), (counts.Drift, "drifted (not fixed)"),
                (counts.FixFailed, "fix failed"), (counts.Unfixable, "cannot be fixed"), (counts.WouldChange, "would change")
            }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} {p.Item2}").ToList();
            if (parts.Count > 0) lines.Add($"- {label}: {string.Join(", ", parts)}");
        }
    }

    private static void RenderDrift(DeploymentSummary summary, List<string> lines)
    {
        var drift = summary.Drift;
        if (drift == null)
            return;

        lines.Add("");
        lines.Add("## Drift");
        lines.Add($"- Drifted: {(drift.Drifted ? "yes" : "no")} (tier {summary.Run.DriftTier}; counts {string.Join(", ", drift.FailOn)})");
        foreach (var target in drift.Targets)
            lines.Add($"  - {FormatScope(target.Server, target.Database, NullIfEmpty(target.Schema))}: {target.Status}"
                      + (target.Counted > 0 ? $", {target.Counted} change(s), plan {target.Plan}" : ""));
        foreach (var item in drift.PendingMigrations)
            lines.Add($"  - pending migration: {item.ObjectName} ({FormatScope(item.Server, item.Database, NullIfEmpty(item.Schema))})");
        foreach (var item in drift.Unverifiable)
            lines.Add($"  - cannot be compared: {item.ObjectName} ({FormatScope(item.Server, item.Database, NullIfEmpty(item.Schema))})");
        foreach (var item in drift.Extra)
            lines.Add($"  - kept by PreventDrop: {item.ObjectType} {item.ObjectName} ({FormatScope(item.Server, item.Database, NullIfEmpty(item.Schema))})");
    }

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static string FormatScope(string server, string database, string schema)
    {
        // Product-folder scripts are server-scoped (no database) — collapse to just the server
        // rather than emitting a dangling "server / ".
        var scope = string.IsNullOrEmpty(database) ? server : $"{server} / {database}";
        return string.IsNullOrEmpty(schema) ? scope : $"{scope} [{schema}]";
    }

    private static string FormatUtc(DateTime value)
        => value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
