// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.Configuration;

namespace SchemaQuench.Reporting;

/// <summary>
/// Pure mapping from the run-fact captures (#243, E1 <see cref="RunTiming"/>, E4a
/// <see cref="TargetResult"/>, E4b <see cref="MigrationScriptRun"/>, E4c <see cref="WhatIfRun"/>,
/// Group D <see cref="FailureRecord"/>) into the frozen v1 <see cref="DeploymentSummary"/> object
/// graph. No I/O, no clock, no config — every input (including timestamps) is a parameter. Wiring
/// this into the actual run and writing the report to disk is a later slice (E4e); this class only
/// assembles the object graph.
/// </summary>
public static class DeploymentSummaryAssembler
{
    /// <summary>The contract version: a change to the summary's shape is a new version, and a new published schema file.</summary>
    public const string SchemaVersion = "1.5";

    public static DeploymentSummary Assemble(
        string product,
        string platform,
        string toolVersion,
        DateTime startedUtc,
        DateTime finishedUtc,
        RunMode mode,
        RunOutcome outcome,
        int exitCode,
        bool resumedFromCheckpoint,
        IReadOnlyCollection<TargetResult> targets,
        RunTiming timing,
        IReadOnlyList<MigrationScriptRun> migrationScripts,
        IReadOnlyList<WhatIfRun> whatIfEntries,
        IReadOnlyList<FailureRecord> failures,
        long bottleneckThresholdMs,
        ChangeAuditCapture changeAudit,
        bool protectedModeEnabled = false,
        IReadOnlyList<LockWait> lockWaits = null,
        SessionTimeouts settings = null,
        string destructivePolicy = null,
        DriftReport drift = null,
        int? driftTier = null,
        RunIdentity identity = null,
        IReadOnlyList<string> tableScope = null)
    {
        var run = new RunInfo(
            Product: product,
            Platform: platform,
            StartedUtc: startedUtc,
            FinishedUtc: finishedUtc,
            DurationMs: timing.TotalMs,
            Mode: mode,
            Outcome: outcome,
            ExitCode: exitCode,
            ResumedFromCheckpoint: resumedFromCheckpoint,
            Settings: settings is null ? null : new RunSettings(settings.CommandTimeoutSeconds, settings.LockTimeoutSeconds, settings.ContentionRetryAttempts),
            DriftTier: mode == RunMode.Drift ? driftTier : null,
            Id: identity?.Id,
            Label: identity?.Label,
            ResumesRunId: identity?.ResumesRunId,
            Package: identity?.Package,
            Source: identity?.Source,
            Ci: identity?.Ci,
            Host: identity?.Host,
            TableScope: tableScope is { Count: > 0 } ? tableScope : null);

        var mappedTargets = targets
            .Select(tr => new TargetSummary(
                Server: tr.Server,
                Database: tr.Database,
                Schema: NullIfEmpty(tr.Schema),
                Template: tr.Template,
                Outcome: tr.Outcome,
                DurationMs: tr.DurationMs,
                Slots: timing.SlotsForScope(tr.ScopeKey, tr.Template),
                DatabaseSource: tr.DatabaseSource,
                SchemaSource: tr.SchemaSource,
                ConnectedAs: tr.ConnectedAs,
                Port: tr.Port,
                Engine: tr.Engine))
            .ToList();

        var mappedMigrationScripts = migrationScripts
            .Select(m => new MigrationScriptRecord(
                Path: m.Path,
                Slot: m.Slot,
                Template: m.Template,
                Schema: NullIfEmpty(m.Schema),
                Server: m.Server,
                Database: NullIfEmpty(m.Database),
                Outcome: m.Outcome))
            .ToList();

        var timingSummary = new TimingSummary(
            TotalMs: timing.TotalMs,
            BySlot: timing.BySlot(),
            ByDatabase: timing.ByDatabase(),
            Bottlenecks: timing.Bottlenecks(bottleneckThresholdMs));

        var whatIf = mode is RunMode.WhatIf or RunMode.Drift ? BuildWhatIfSummary(whatIfEntries) : null;

        var objectChanges = BuildObjectChanges(changeAudit, preview: mode is RunMode.WhatIf or RunMode.Drift);

        var preventDrop = protectedModeEnabled ? BuildPreventDrop(changeAudit) : null;

        var unsupportedDowngrade = BuildUnsupportedDowngrade(changeAudit);

        return new DeploymentSummary(
            SchemaVersion: SchemaVersion,
            Tool: "SchemaQuench",
            ToolVersion: toolVersion,
            Run: run,
            Targets: mappedTargets,
            MigrationScripts: mappedMigrationScripts,
            Timing: timingSummary,
            Failures: failures,
            WhatIf: whatIf,
            ObjectChanges: objectChanges,
            PreventDrop: preventDrop,
            UnsupportedDowngrade: unsupportedDowngrade,
            LockWaits: lockWaits ?? [],
            Destructive: BuildDestructive(changeAudit, destructivePolicy, mode),
            Drift: mode == RunMode.Drift ? drift : null,
            SettingOutcomes: BuildSettings(changeAudit));
    }

    private static SettingsSummary BuildSettings(ChangeAuditCapture changeAudit)
    {
        var rows = changeAudit?.Snapshot().Where(r => r.ObjectType is "ServerSetting" or "DatabaseSetting").ToList();
        if (rows == null || rows.Count == 0) return null;

        SettingsScopeCounts Counts(string type)
        {
            var scope = rows.Where(r => r.ObjectType == type).ToList();
            if (scope.Count == 0) return null;
            int N(string action) => scope.Count(r => r.Action == action);
            return new SettingsScopeCounts(N("changed"), N("pendingRestart"), N("drift"), N("fixFailed"), N("unfixable"), N("wouldChange"));
        }
        return new SettingsSummary(Counts("ServerSetting"), Counts("DatabaseSetting"));
    }

    /// <summary>
    /// Unsupported-feature downgrade manifest (Phase 0). Itemizes the objects a version-gated emit
    /// site downgraded because the DETECTED target version could not support a declared feature —
    /// audit rows carry the feature+version descriptor in <c>ObjectType</c> (e.g.
    /// <c>NULLS NOT DISTINCT (PG15)</c>) and the object in <c>ObjectName</c>, under the
    /// <c>downgraded</c> action. Returns <c>null</c> (omitted from the report) unless at least one
    /// downgrade was recorded, so runs that hit no below-floor feature keep the v1 shape. Not gated
    /// on protected mode — a downgrade is orthogonal to no-drop protection.
    /// </summary>
    private static UnsupportedDowngradeSummary BuildUnsupportedDowngrade(ChangeAuditCapture changeAudit)
    {
        // Not gated on Instrumented: a delivery downgrade is recorded in C#, on runs that never drain the table audit.
        if (changeAudit == null)
            return null;

        var downgrades = changeAudit.Snapshot()
            .Where(r => r.Action == "downgraded")
            .Select(r => new UnsupportedDowngradeEntry(r.ObjectType, r.ObjectName, r.Target?.Server, r.Target?.Database, r.Target?.Schema))
            .ToArray();

        return downgrades.Length == 0 ? null : new UnsupportedDowngradeSummary(downgrades);
    }

    /// <summary>
    /// The changes that removed data (H3): each table, column or PostgreSQL policy dropped because the package does not declare it, with
    /// the table's rows from the catalog and what the policy did. Null when there were none, so a run that removed nothing
    /// keeps the shape it had.
    /// </summary>
    private static DestructiveSummary BuildDestructive(ChangeAuditCapture changeAudit, string policy, RunMode mode)
    {
        if (changeAudit == null) return null;
        var changes = changeAudit.Snapshot()
            .Where(r => r.Action == DestructiveLog.Action)
            .Select(r => new DestructiveChange(
                Kind: r.ObjectType switch
                {
                    "table drop" => "tableDrop", "column drop" => "columnDrop", "policy drop" => "policyDrop", "column replaced" => "columnReplaced",
                    "type change" => "typeChange", _ => r.ObjectType,
                },
                ObjectName: r.ObjectName,
                Detail: r.Detail,
                Server: r.Target?.Server,
                Database: r.Target?.Database,
                EstimatedRows: r.EstimatedRows,
                RowSource: r.EstimatedRows is null ? "unknown" : "catalog",
                Accepted: r.Mode is "accepted" or DestructiveLog.NotApplied or DestructiveLog.WouldNotApply,
                Outcome: r.Mode switch
                {
                    "refused" => "refused",
                    "wouldRefuse" => "wouldRefuse",
                    DestructiveLog.NotApplied or DestructiveLog.WouldNotApply or DestructiveLog.Unknown => r.Mode,
                    DestructiveLog.StillThere => DestructiveLog.NotApplied,
                    _ => mode is RunMode.WhatIf or RunMode.Drift ? "wouldApply" : "applied",
                }))
            .ToList();
        return changes.Count == 0 ? null : new DestructiveSummary(policy ?? DestructivePolicy.Warn, changes);
    }

    /// <summary>
    /// No-drop protection tier manifest (#270 Slice E). Itemizes the objects the procs reported as
    /// <c>wouldDrop</c> — dropped by absence but suppressed because the environment is protected.
    /// Emitted only when protected mode is enabled; empty <see cref="PreventDropSummary.WouldDrop"/>
    /// means protection was on but nothing was suppressed this run.
    /// </summary>
    private static PreventDropSummary BuildPreventDrop(ChangeAuditCapture changeAudit)
    {
        var wouldDrop = changeAudit is { Instrumented: true }
            ? changeAudit.Snapshot()
                .Where(r => r.Action == "dropSuppressed")
                .Select(r => new WouldDropEntry(r.ObjectType, r.ObjectName))
                .ToArray()
            : Array.Empty<WouldDropEntry>();
        return new PreventDropSummary(Enabled: true, WouldDrop: wouldDrop);
    }

    /// <summary>
    /// Aggregates the object-change audit (#243 E5) into the report's objectChanges block. The block
    /// is <c>instrumented:false</c> (all zeros) unless the run's engine produced a real audit read —
    /// see <see cref="ChangeAuditCapture.Instrumented"/>. created/modified/dropped counts are
    /// verified change from the 4 table procs (object types table/column/index/constraint/foreignKey);
    /// object scripts (procedures/views/functions) never "created" — they "ran" (scriptsRan).
    /// </summary>
    private static ObjectChangeSummary BuildObjectChanges(ChangeAuditCapture changeAudit, bool preview)
    {
        // A database or schema CreateIfMissing creates is recorded before any audit is read, and a WhatIf into a new
        // database reads none, so that row is the whole of its preview.
        if (changeAudit is not { Instrumented: true })
            return new ObjectChangeSummary(
                Instrumented: false,
                Created: new CreatedCounts(0, 0, 0, 0, 0, 0, 0, 0),
                Modified: new ModifiedCounts(0, 0),
                Dropped: new DroppedCounts(0, 0, 0, 0, 0),
                ScriptsRan: 0,
                Details: (changeAudit?.Snapshot() ?? []).Where(r => r.ObjectType is "database" or "schema").Select(ToDetail).ToArray());

        var rows = changeAudit.Snapshot();

        // WhatIf preview actions (#363) map into the same buckets as their executed counterparts:
        // wouldCreate -> created, wouldModify -> modified, wouldDrop -> dropped. The run's mode field
        // tells a reader whether these are previews or executed changes.
        // A real run records 'wouldDrop' for a drop the engine cannot make (a PostgreSQL enum value), so Other leaves it out there.
        // Objects, not rows: a table can carry one row per option that changed.
        int Count2(string type, params string[] actions) =>
            rows.Where(r => r.ObjectType == type && actions.Contains(r.Action))
                .Select(r => (r.Target, r.ObjectName)).Distinct().Count();
        // XML and full-text indexes are recorded under their own types, but each is an index the deploy made or removed.
        int Indexes(params string[] actions) =>
            Count2("index", actions) + Count2("xmlIndex", actions) + Count2("fullTextIndex", actions);

        var created = new CreatedCounts(
            Tables: Count2("table", "created", "wouldCreate"),
            Columns: Count2("column", "created", "wouldCreate"),
            Indexes: Indexes("created", "wouldCreate"),
            Constraints: Count2("constraint", "created", "wouldCreate"),
            ForeignKeys: Count2("foreignKey", "created", "wouldCreate"),
            Procedures: 0,
            Views: 0,
            Functions: 0);

        var modified = new ModifiedCounts(
            Tables: Count2("table", "modified", "wouldModify", "renamed", "wouldRename"),
            Columns: Count2("column", "modified", "wouldModify", "renamed", "wouldRename"));

        var dropped = new DroppedCounts(
            Tables: Count2("table", "dropped", "wouldDrop"),
            Columns: Count2("column", "dropped", "wouldDrop"),
            Indexes: Indexes("dropped", "wouldDrop"),
            Constraints: Count2("constraint", "dropped", "wouldDrop"),
            ForeignKeys: Count2("foreignKey", "dropped", "wouldDrop"),
            Other: rows.Where(r => !DropsWithTheirOwnCount.Contains(r.ObjectType) && (r.Action == "dropped" || (preview && r.Action == "wouldDrop")))
                .Select(r => (r.Target, r.ObjectType, r.ObjectName)).Distinct().Count());

        var scriptsRan = rows.Count(r => r.Action == "ran");
        var scriptsUnchanged = rows.Count(r => r.Action == "unchanged");
        // 'dropSuppressed' rows are protection-suppressed drops, not changes that would occur — they
        // belong to the PreventDropSummary manifest, not the object-change detail. 'downgraded' rows
        // likewise belong to the UnsupportedDowngradeSummary manifest, not the detail. WhatIf 'would*'
        // rows ARE previewed changes and stay in the detail.
        var details = rows
            .Where(r => r.Action != "dropSuppressed" && r.Action != "downgraded" && r.Action != DestructiveLog.Action)
            .Select(ToDetail)
            .ToArray();

        return new ObjectChangeSummary(true, created, modified, dropped, scriptsRan, details, scriptsUnchanged);
    }

    private static readonly HashSet<string> DropsWithTheirOwnCount = new(StringComparer.Ordinal)
        { "table", "column", "index", "xmlIndex", "fullTextIndex", "constraint", "foreignKey" };

    private static ObjectChangeDetail ToDetail(ChangeAuditRow r) =>
        new(r.ObjectType, r.ObjectName, r.Action, r.Mode, r.Target?.Server, r.Target?.Database, r.Target?.Schema,
            r.Action is WouldRefuseException.Action or WouldRefuseException.FailsAction ? r.Detail : r.Reason,
            r.Action is "renamed" or "wouldRename" ? r.Detail : null);

    /// <summary>
    /// Object-script WhatIf logging (<c>WhatIfLogScripts</c> in <see cref="DatabaseQuench"/>) runs
    /// once per dependency-resolution pass with no checkpoint gate — unlike the real run, where
    /// <c>QuenchDatabaseObjectsWithCheckpoint</c> only records a script as "ran" the first time its
    /// <c>HasBeenQuenched</c> flips true and excludes it from every later pass. So the same
    /// (scope, script) pair can land in <paramref name="whatIfEntries"/> multiple times for one
    /// scope. Dedupe on first occurrence, preserving encounter order, for all three categories —
    /// not just Apply — so there is one dedup rule instead of a category-specific special case
    /// that could drift.
    /// </summary>
    private static WhatIfSummary BuildWhatIfSummary(IReadOnlyList<WhatIfRun> whatIfEntries)
    {
        IReadOnlyList<WhatIfEntry> ForCategory(WhatIfCategory category)
        {
            var seen = new HashSet<(string Scope, string Script)>();
            var result = new List<WhatIfEntry>();
            foreach (var w in whatIfEntries)
            {
                if (w.Category != category || !seen.Add((w.Scope, w.Script)))
                    continue;
                result.Add(new WhatIfEntry(w.Scope, w.Script, w.Reason));
            }
            return result;
        }

        return new WhatIfSummary(
            WouldApply: ForCategory(WhatIfCategory.Apply),
            WouldSkip: ForCategory(WhatIfCategory.Skip),
            WouldDeliver: ForCategory(WhatIfCategory.Deliver));
    }

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
