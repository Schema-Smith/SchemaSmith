// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Schema.Reporting;
using Schema.Utility;

namespace SchemaQuench.Reporting;

/// <summary>
/// Root of the Deployment Summary Report record graph (#243). This is the frozen v1 JSON
/// contract downstream consumers deserialize — field names, casing, nesting, and enum
/// string values must not change without a schema-version bump. Purely a data model: nothing in
/// this file (or <see cref="DeploymentSummaryJson"/>) wires into the run, populates itself, or
/// scrubs content. A later slice (E4) builds and emits instances; E5 fills in
/// <see cref="ObjectChangeSummary"/> detail.
/// </summary>
public sealed record DeploymentSummary(
    string SchemaVersion,
    string Tool,
    string ToolVersion,
    RunInfo Run,
    IReadOnlyList<TargetSummary> Targets,
    IReadOnlyList<MigrationScriptRecord> MigrationScripts,
    TimingSummary Timing,
    IReadOnlyList<FailureRecord> Failures,
    WhatIfSummary WhatIf,
    ObjectChangeSummary ObjectChanges,
    PreventDropSummary PreventDrop = null,
    UnsupportedDowngradeSummary UnsupportedDowngrade = null,
    // 1.3: every statement that waited on another session's lock, retried or not.
    IReadOnlyList<LockWait> LockWaits = null,
    // 1.3: the changes that removed data, and what the policy did with each; null when there were none.
    DestructiveSummary Destructive = null,
    // 1.3: a drift check's verdict (H1); null for any other run.
    DriftReport Drift = null,
    // 1.3: what the server and database settings steps found, per scope; null when the package declares no settings.
    SettingsSummary SettingOutcomes = null);

/// <summary>One scope's counts, or null when no setting of that scope was reported (a matching setting is never reported).</summary>
public sealed record SettingsSummary(SettingsScopeCounts Server, SettingsScopeCounts Database);

public sealed record SettingsScopeCounts(int Changed, int PendingRestart, int Drift, int FixFailed, int Unfixable, int WouldChange);

public sealed record DestructiveSummary(string Policy, IReadOnlyList<DestructiveChange> Changes);

/// <summary>Outcome: applied, refused, notApplied, unknown, wouldApply, wouldRefuse or wouldNotApply. RowSource: catalog, or unknown when EstimatedRows is null.</summary>
public sealed record DestructiveChange(string Kind, string ObjectName, string Detail, string Server, string Database,
    long? EstimatedRows, string RowSource, bool Accepted, string Outcome);

public sealed record RunInfo(
    string Product,
    string Platform,
    DateTime StartedUtc,
    DateTime FinishedUtc,
    long DurationMs,
    RunMode Mode,
    RunOutcome Outcome,
    int ExitCode,
    bool ResumedFromCheckpoint,
    // 1.3: the timeouts and retry count the run used.
    RunSettings Settings = null,
    // 1.3: how a drift check read the targets -- 0 against helpers already there, 1 in a rolled-back transaction, 2 through a
    // helper database; null for any other run.
    int? DriftTier = null,
    // 1.4: which run this is, which package content it deployed and where it came from.
    Guid? Id = null,
    string Label = null,
    Guid? ResumesRunId = null,
    PackageIdentity Package = null,
    RunSource Source = null,
    CiInfo Ci = null,
    RunHost Host = null,
    // 1.4: the tables a preview was limited to (Target:Tables), as the package declares them; null when it checked every table.
    // A scoped run checks only these tables, so it never says the whole template matches.
    IReadOnlyList<string> TableScope = null);

public sealed record RunSettings(int CommandTimeoutSeconds, int? LockTimeoutSeconds, int ContentionRetryAttempts);

/// <summary>
/// <para><see cref="DatabaseSource"/> and <see cref="SchemaSource"/> are the source-disclosure fields
/// (#243 / TemplateTargets): which axis of this unit came from the discovery script and which from a
/// <c>TemplateTargets</c> override. They live here rather than in the progress log because they are audit
/// data, and the report is the surface that keeps one row per work unit -- the log emitted the same facts
/// once per unit, which at 1000 tenants x 3 templates was 3000 lines of audit trail in a progress stream.</para>
/// </summary>
public sealed record TargetSummary(
    string Server,
    string Database,
    string Schema,
    string Template,
    TargetOutcome Outcome,
    long DurationMs,
    IReadOnlyList<TargetSlotTiming> Slots,
    string DatabaseSource = "",
    string SchemaSource = "",
    // 1.4: the login the engine reported for the session; null when it could not be read.
    string ConnectedAs = null,
    // 1.4: the port the connection used when Target:Port set it apart from Server; null when Server carries it or none
    // was set. Two servers on one host differ only here.
    string Port = null,
    // 1.4: the engine as the target reported it; null when the unit ended before the version was detected.
    TargetEngine Engine = null);

/// <summary>
/// <see cref="VersionComparable"/> is the number the capability registry compares against, and so the key to join on;
/// <see cref="Version"/> is for people. <see cref="Edition"/> is a token (<c>Enterprise</c>, <c>Developer</c>,
/// <c>Evaluation</c>, <c>Standard</c>, <c>Web</c>, <c>Express</c>, <c>AzureSqlDatabase</c>, <c>ManagedInstance</c>,
/// <c>Community</c>), null where the engine has no editions or names none; <see cref="EditionText"/> is the engine's own
/// words. <see cref="PatchComparable"/> is the MySQL family's; <see cref="CompatibilityLevel"/> is SQL Server's.
/// </summary>
public sealed record TargetEngine(
    string Version,
    int VersionComparable,
    long? PatchComparable,
    string Edition,
    string EditionText,
    int? CompatibilityLevel)
{
    public static TargetEngine From(TargetVersionInfo info, ServerEngineFacts facts) => new(
        TargetVersionDetector.VersionText(info, facts), info.ServerComparable,
        VersionHelper.ParsePatchComparable(info.RawVersion, info.Platform), facts?.Edition, facts?.EditionText,
        info.CompatibilityLevel);
}

/// <summary>Per-target slot timing — distinct from E1's aggregate <see cref="SlotTiming"/>.</summary>
public sealed record TargetSlotTiming(string Slot, long DurationMs, int ScriptsRun);

/// <summary>
/// <see cref="Outcome"/> is a plain string (e.g. <c>"Ran"</c>) in Phase 1 — intentionally not an
/// enum yet; do not over-model.
/// </summary>
public sealed record MigrationScriptRecord(
    string Path,
    string Slot,
    string Template,
    string Schema,
    string Server,
    string Database,
    string Outcome);

/// <summary>
/// The three list types (<see cref="SlotTiming"/>, <see cref="DbTiming"/>,
/// <see cref="BottleneckEntry"/>) are E1's existing records from <c>RunTiming.cs</c> — reused
/// verbatim, not redefined or projected.
/// </summary>
public sealed record TimingSummary(
    long TotalMs,
    IReadOnlyList<SlotTiming> BySlot,
    IReadOnlyList<DbTiming> ByDatabase,
    IReadOnlyList<BottleneckEntry> Bottlenecks);

public sealed record WhatIfSummary(
    IReadOnlyList<WhatIfEntry> WouldApply,
    IReadOnlyList<WhatIfEntry> WouldSkip,
    IReadOnlyList<WhatIfEntry> WouldDeliver);

// Reason: why an object script would run (see ModuleRunReason); left out for anything else.
public sealed record WhatIfEntry(string Scope, string Script,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Reason = null);

public sealed record ObjectChangeSummary(
    bool Instrumented,
    CreatedCounts Created,
    ModifiedCounts Modified,
    DroppedCounts Dropped,
    int ScriptsRan,
    IReadOnlyList<ObjectChangeDetail> Details,
    int ScriptsUnchanged = 0);

public sealed record CreatedCounts(
    int Tables,
    int Columns,
    int Indexes,
    int Constraints,
    int ForeignKeys,
    int Procedures,
    int Views,
    int Functions);

public sealed record ModifiedCounts(int Tables, int Columns);

// Other: dropped objects of every type without a count of its own (an event, a view, a statistic).
public sealed record DroppedCounts(int Tables, int Columns, int Indexes, int Constraints, int ForeignKeys, int Other = 0);

// Mode is left out of the report when null, so a deploy without OnlineApply reports exactly what it did before. Server,
// Database and Schema name where the change was made: a fleet run makes the same change in many places.
public sealed record ObjectChangeDetail(string ObjectType, string ObjectName, string Action,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Mode = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Server = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Database = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Schema = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Reason = null,
    // A rename's old name, spelled as ObjectName is.
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string From = null);

/// <summary>
/// No-drop protection tier manifest (#270 Slice E). Present only when the environment-level
/// <c>PreventDrop</c> is enabled; <c>null</c> (omitted) otherwise, so non-protected runs keep the
/// v1 shape. <see cref="WouldDrop"/> itemizes every object that would have been dropped by absence
/// but was suppressed by protection — tables, columns, foreign keys, check and exclude constraints,
/// statistics, and indexes. <see cref="WouldDropEntry.ObjectType"/> names the kind. Transient
/// drop-then-recreate for a declared change is never listed (only by-absence removals are).
/// </summary>
public sealed record PreventDropSummary(
    bool Enabled,
    IReadOnlyList<WouldDropEntry> WouldDrop);

public sealed record WouldDropEntry(string ObjectType, string ObjectName);

/// <summary>
/// Unsupported-feature downgrade manifest (Phase 0, version-adaptive codegen). Present only when at
/// least one model feature was declared that the DETECTED target version could not support and the
/// run's policy is <c>warn</c> (the default) — the object was emitted WITHOUT the unsupported aspect
/// and each such downgrade recorded. <c>null</c> (omitted) when nothing was downgraded, so the
/// common case keeps the v1 shape. Under the <c>fail</c> policy the run aborts before any emit, so
/// this manifest never carries rows for a failed run. <see cref="UnsupportedDowngradeEntry.Feature"/>
/// names the exact feature + the version it needs (e.g. <c>NULLS NOT DISTINCT (PG15)</c>);
/// <see cref="UnsupportedDowngradeEntry.ObjectName"/> names the affected object.
/// </summary>
public sealed record UnsupportedDowngradeSummary(
    IReadOnlyList<UnsupportedDowngradeEntry> Downgrades);

// Server, Database and Schema say on which target the feature was downgraded; a run can reach several.
public sealed record UnsupportedDowngradeEntry(string Feature, string ObjectName,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Server = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Database = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string Schema = null);

public enum RunMode
{
    Quench,
    WhatIf,
    Validate,
    Drift
}

public enum RunOutcome
{
    Success,
    PartialFailure,
    Aborted,
    // Finished, but something the package asked for was not applied (a feature downgraded on this target).
    Incomplete
}

public enum TargetOutcome
{
    Success,
    Failed,
    Skipped,
    // Finished, but a feature was downgraded on it, or something the run needed could not be checked (notChecked).
    Incomplete
}
