// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Schema.DataAccess;
using System.Globalization;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Schema.Checkpointing;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Settings;
using Schema.Isolators;
using Schema.Utility;
using SchemaQuench.Settings;

namespace SchemaQuench;

/// <summary>
/// The names a deploy records its completed steps under. They are read back from checkpoint files written by earlier
/// versions, so a name is never changed or reused for a different step; a new tracked step gets a new name.
/// </summary>
internal static class CheckpointNames
{
    public const string ValidateBaseline = "ValidateBaseline";
    public const string DomainTypeQuench = "DomainTypeQuench";
    public const string EnumTypeQuench = "EnumTypeQuench";
    public const string SequenceQuench = "SequenceQuench";
    public const string ModifiedTables = "ModifiedTables";
    public const string IndexesAndConstraints = "IndexesAndConstraints";
    public const string TableFeatures = "TableFeatures";
    public const string TableDataDelivery = "TableDataDelivery";
    public const string ForeignKeys = "ForeignKeys";
    public const string MaterializedViewQuench = "MaterializedViewQuench";
    public const string EventQuench = "EventQuench";
    public const string IndexedViewQuench = "IndexedViewQuench";
    public const string VersionStamp = "VersionStamp";

    public static readonly IReadOnlyList<string> All =
    [
        ValidateBaseline, EnumTypeQuench, DomainTypeQuench, SequenceQuench, ModifiedTables, IndexesAndConstraints, TableFeatures,
        TableDataDelivery, ForeignKeys, MaterializedViewQuench, EventQuench, IndexedViewQuench, VersionStamp,
    ];
}

/// <summary>What a step does in a preview.</summary>
internal enum StepPreview
{
    /// <summary>The same call: the procedure takes the WhatIf flag and records what it would do.</summary>
    SameCall,
    /// <summary>The step's own preview action, which lists what would run.</summary>
    Log,
    /// <summary>Nothing.</summary>
    Skip,
}

/// <summary>The commands a deploy's steps run on.</summary>
internal sealed class QuenchLanes(IDbCommand main, IDbCommand table, IDbCommand objects, IDbCommand silent)
{
    public IDbCommand Main { get; } = main;
    public IDbCommand Table { get; } = table;
    public IDbCommand Objects { get; } = objects;
    public IDbCommand Silent { get; } = silent;
    // Opened by data delivery only when a table delivers; closed with the others.
    public IDbConnection DeliveryConnection { get; set; }
}

/// <summary>
/// One step of the deploy. <paramref name="CheckpointName"/> is null for a step that always runs, even on resume.
/// </summary>
internal sealed record QuenchStep(string Name, string CheckpointName, Func<bool> Applies, Action Run, StepPreview Preview, Action PreviewAction = null);

public partial class DatabaseQuench
{
    /// <summary>
    /// The deploy order, once, for a real run and a preview alike: a step cannot be added without saying what a
    /// preview does with it. Checkpoints are the run mode's business, not the step's -- a preview runs against
    /// <see cref="NoCheckpointing"/> (A16).
    /// </summary>
    internal List<QuenchStep> QuenchSteps(QuenchLanes lanes)
    {
        var command = lanes.Main;
        var tableCmd = lanes.Table;
        var objectsCmd = lanes.Objects;
        var silentCmd = lanes.Silent;
        bool TablesUpdated() => !_template.IndexOnlyTableQuenches && _updateTables;
        static bool NoTokens(SqlScript s) => s.Batches.All(b => !b.Contains("{{") && !b.Contains("}}"));

        return
        [
            // Not checkpointed: KindleForge is cheap and self-verifying (ForgeKindler compares the in-database stamp and does
            // nothing when it is current), so a database reset out of band and resumed against a stale checkpoint still gets its
            // helpers back, instead of failing later with "SchemaSmith_ParseTableJson does not exist".
            new("KindleForge", null, () => !_suppressKindling, () =>
            {
                SafeProgressLog("  Kindling the forge");
                // SQL Server bakes the detected server version and the resolved unsupported-feature policy into the helper
                // functions at kindle time. Both are no-ops for PostgreSQL and MySQL (PostgreSQL reads a runtime setting).
                var kindlePolicy = ProductQuench.ResolveUnsupportedFeaturePolicy(FactoryContainer.ResolveOrCreate<Microsoft.Extensions.Configuration.IConfigurationRoot>());
                // Retried on contention: the stamp compare makes a second kindle a no-op for what the first one finished.
                // A tier-2 drift check kindles into its helper database, not the target (H1).
                var kindleCmd = _driftKindleCommand ?? silentCmd;
                RetryOnContention(() => ForgeKindler.KindleTheForge(kindleCmd, _product.Platform, _forceReKindle, _ingestEncoding, _sqlServerMajorVersion, kindlePolicy,
                    inTransaction: _driftInTransaction && _driftHelperDatabase == null, lockWaitSeconds: Timeouts.LockTimeoutSeconds,
                    callerRights: _driftKindleCommand != null), kindleCmd.Connection);
            }, StepPreview.SameCall),

            // Without kindling the run uses the helpers already there, so they must be this build's: checked before anything is
            // written, the deployment record's Started row included. Drift (H1, tier 0) words it as a check, a deploy as a refusal.
            new("VerifyForge", null, () => VerifiesHelpersWithoutKindling, () =>
            {
                var policy = ProductQuench.ResolveUnsupportedFeaturePolicy(FactoryContainer.ResolveOrCreate<Microsoft.Extensions.Configuration.IConfigurationRoot>());
                var run = IsDrift ? ForgeKindler.NoKindleRun.Drift : IsWhatIf ? ForgeKindler.NoKindleRun.WhatIf : ForgeKindler.NoKindleRun.Deploy;
                try
                {
                    FactoryContainer.ResolveOrCreate<IHelperVerifier, HelperVerifier>()
                        .Verify(silentCmd, _product.Platform, run, _databaseName, _ingestEncoding, _sqlServerMajorVersion, policy);
                }
                catch (RunFailedException)
                {
                    _helpersRefused = true;
                    throw;
                }
            }, StepPreview.SameCall),

            // The table work runs in temporary tables on MySQL, MariaDB and PostgreSQL: an account that may not create them is
            // told so before anything changes, instead of the engine's bare refusal part-way through the tables.
            new("CheckWorkingTables", null, () => _updateTables && _product.Platform.GetBasePlatform() != Platform.SqlServer,
                () => CheckWorkingTables(tableCmd), StepPreview.SameCall),

            // The deployment record's Started row: after the helpers (its table is one of them), before the first change. ProductQuench
            // gives a unit no record in a read-only mode.
            new("DeploymentRecord", null, () => DeploymentRecord != null, () => StartDeploymentRecord(silentCmd), StepPreview.Skip),

            new("WarnTablesKept", null, () => _warnTablesKept, () => WarnTablesKeptWithoutTableStep(silentCmd), StepPreview.SameCall),

            // H1, tier 2: what the deploy reads back from the target -- ownership, stamps, migrations run, the expression map.
            new("DriftCopyState", null, () => _driftHelperDatabase != null, () =>
            {
                SafeProgressLog($"  Drift: reading this database's SchemaSmith state into {_driftHelperDatabase}");
                DriftHelperDatabase.CopyState(_driftKindleCommand, _databaseName, _driftHelperDatabase);
            }, StepPreview.SameCall),

            // Resolved against per-iteration tokens: the script may reference {{SchemaName}} on a schema template.
            new(CheckpointNames.ValidateBaseline, CheckpointNames.ValidateBaseline, () => !string.IsNullOrWhiteSpace(_iteration.BaselineValidationScript),
                () => ValidateBaseline(command), StepPreview.SameCall),

            // D13: database settings and the like that the objects and later scripts rely on, after the helpers and the baseline
            // check and before the first object. Every deploy, one pass, in order; the first error fails the deploy.
            new("SetupScripts", null, () => _iteration.SetupScripts.Count > 0, () =>
            {
                SafeProgressLog("  Quenching Setup scripts");
                QuenchSetupScripts(command, silentCmd, _iteration.SetupScripts);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Setup scripts:");
                WhatIfLogSetupScripts(command, _iteration.SetupScripts);
            }),

            // D12: the database settings the template declares, after Setup (which may prepare what one relies on) and before the
            // first object. Absent means unmanaged: without DatabaseSettings.json nothing is read. No checkpoint: it re-runs on resume.
            new("DatabaseSettings", null, () => _template.DatabaseSettings != null, () => QuenchDatabaseSettings(command), StepPreview.SameCall),

            new("ObjectScriptsWithoutUnresolvedTokens", null, () => true, () =>
            {
                SafeProgressLog("  Quenching object scripts without unresolved tokens");
                QuenchDatabaseObjectsWithCheckpoint(objectsCmd, _iteration.ObjectScripts.Where(NoTokens).ToList(), false, DatabaseScriptSlot.Object);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Object scripts without unresolved tokens:");
                WhatIfLogScripts(_iteration.ObjectScripts.Where(NoTokens).ToList(), DatabaseScriptSlot.Object, objectsCmd);
            }),

            new("DuplicateDeclarations", null, () => DuplicatesMayDependOnTheFirstScripts,
                () => RefuseDuplicateDeclarations(tableCmd, "The deploy stopped before any declared object was changed."), StepPreview.SameCall),

            // PostgreSQL enums, domains and sequences come before tables: a column can be OF a domain or enum, a default or
            // check can name an enum value the package adds, and a default can call nextval() on a sequence. Enums go first,
            // since a domain can be over an enum, and its check can name one of the enum's values.
            new(CheckpointNames.EnumTypeQuench, CheckpointNames.EnumTypeQuench,
                () => _product.Platform == Platform.PostgreSQL && _template.EnumTypes.Count > 0, () => QuenchEnumTypes(tableCmd), StepPreview.SameCall),
            new(CheckpointNames.DomainTypeQuench, CheckpointNames.DomainTypeQuench,
                () => _product.Platform == Platform.PostgreSQL && _template.DomainTypes.Count > 0, () => QuenchDomainTypes(tableCmd), StepPreview.SameCall),
            new(CheckpointNames.SequenceQuench, CheckpointNames.SequenceQuench,
                () => (_product.Platform == Platform.PostgreSQL && _template.Sequences.Count > 0) || (_product.Platform == Platform.MariaDb && _template.MariaDbSequences.Count > 0)
                      || (_product.Platform == Platform.SqlServer && _template.SqlServerSequences.Count > 0),
                () => QuenchSequences(tableCmd), StepPreview.SameCall),

            // Not checkpointed: it parses the table JSON into the session's temp tables (#Tables, temp_tables,
            // _SchemaSmith_Tables) that the next table steps read, and those do not survive into a resumed run's session.
            // The procedure adds only what is missing, so running it again on resume is safe and cheap.
            // Before anything is compared: a declared table this account cannot fully see would read as missing or empty.
            // A catalog read like any other: a declared table another session's DDL holds is waited for, not failed on.
            new("DeclaredTablesVisible", null, TablesUpdated, () => RetryOnContention(() =>
            {
                // Tier 2: the helper database's routines run with the drift account's rights, so they cannot count what it does not see.
                if (_driftHelperDatabase != null)
                {
                    var unproven = TableVisibilityCheck.IncompleteFromHelperDatabase(tableCmd, _databaseName, TablesThisTargetTakes(tableCmd), out var counted);
                    if (unproven.Count > 0)
                        throw new RunFailedException(counted ? TableVisibilityCheck.Refusal(_product.Platform, unproven) : TableVisibilityCheck.DriftRefusal(_databaseName, unproven));
                    return;
                }
                var incomplete = TableVisibilityCheck.Incomplete(tableCmd, _product.Platform, TablesThisTargetTakes(tableCmd));
                if (incomplete.Count > 0) throw new RunFailedException(TableVisibilityCheck.Refusal(_product.Platform, incomplete));
            }, tableCmd.Connection), StepPreview.SameCall),

            // Before any table step: the modified-table step drops other changed indexes, which only the indexes step puts
            // back, so a limit met there would leave those dropped too. A drift check builds nothing, so it is not asked.
            new("VectorIndexLimits", null, () => _product.Platform == Platform.MariaDb && _updateTables && !IsDrift && _mySqlServerVersionNum >= 1107,
                () => RetryOnContention(() => RefuseVectorIndexesPastTheServersLimit(tableCmd), tableCmd.Connection), StepPreview.SameCall),

            new("MissingTablesAndColumns", null, TablesUpdated, () =>
            {
                // Said before the change, so a column whose existing NULLs refuse it fails with its reason in view.
                foreach (var notice in _template.LoadNotices)
                    lock (_lockObject) _progressLog.Warn($"{LogPrefix} {notice.Message}");
                QuenchMissingTablesAndColumns(tableCmd);
            }, StepPreview.SameCall),

            new("ObjectScriptsWithoutQueryTokens", null, () => true, () =>
            {
                SafeProgressLog("  Quenching object scripts without query tokens");
                QuenchDatabaseObjectsWithCheckpoint(objectsCmd, _iteration.ObjectScripts.Where(NoTokens).ToList(), false, DatabaseScriptSlot.Object);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Object scripts without query tokens:");
                WhatIfLogScripts(_iteration.ObjectScripts.Where(NoTokens).ToList(), DatabaseScriptSlot.Object, objectsCmd);
            }),

            new("ResolveQueryTokens", null, () => true, () => ResolveAndApplyQueryTokens(silentCmd), StepPreview.Log, () =>
            {
                if (_template.QueryTokens.Count > 0) SafeProgressLog("  [WhatIf] Would resolve template query tokens");
            }),

            new("BeforeScripts", null, () => true, () =>
            {
                SafeProgressLog("  Quenching before database scripts");
                QuenchTemplateScriptsWithCheckpoint(command, "Before", _iteration.BeforeScripts, DatabaseScriptSlot.Before);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Before database scripts:");
                WhatIfLogTemplateScripts(command, "Before", _iteration.BeforeScripts, DatabaseScriptSlot.Before);
            }),

            new("DeferredDatabaseToggles", null, () => _product.Platform.GetBasePlatform() == Platform.SqlServer && DeferDatabaseToggles && TablesUpdated(),
                () => QuenchDeferredDatabaseToggles(tableCmd), StepPreview.SameCall),

            // Staged outside the checkpoint: the modules a table change drops are read from it on resume too.
            new("StageDeclaredModules", null, TablesUpdated, () => StageDeclaredModules(tableCmd), StepPreview.SameCall),
            new(CheckpointNames.ModifiedTables, CheckpointNames.ModifiedTables, TablesUpdated, () =>
            {
                ReadTheTriggerOrder(objectsCmd, _iteration.ObjectScripts.Union(_iteration.AfterTablesObjectScripts));
                QuenchModifiedTables(tableCmd);
            }, StepPreview.SameCall),
            new("RequeueDroppedModules", null, TablesUpdated, () => RequeueModulesTheTableQuenchDropped(tableCmd), StepPreview.Log,
                () => PreviewScriptsOfTriggersARebuildDrops(tableCmd)),

            new("AfterTablesObjectScripts", null, () => true, () =>
            {
                SafeProgressLog("  Quenching object scripts");
                QuenchDatabaseObjectsWithCheckpoint(objectsCmd, _iteration.AfterTablesObjectScripts, false, DatabaseScriptSlot.AfterTablesObject);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Object scripts (after tables):");
                WhatIfLogScripts(_iteration.AfterTablesObjectScripts, DatabaseScriptSlot.AfterTablesObject, objectsCmd);
            }),

            new("BetweenTablesAndKeysScripts", null, () => true, () =>
            {
                SafeProgressLog("  Quenching between table and keys scripts");
                QuenchTemplateScriptsWithCheckpoint(command, "Between Table And Keys", _iteration.BetweenTablesAndKeysScripts, DatabaseScriptSlot.BetweenTablesAndKeys);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Between table and keys scripts:");
                WhatIfLogTemplateScripts(command, "Between Table And Keys", _iteration.BetweenTablesAndKeysScripts, DatabaseScriptSlot.BetweenTablesAndKeys);
            }),

            // MariaDB has no ALTER for a VECTOR index's M or DISTANCE, and the options are only in SHOW CREATE TABLE, which a
            // procedure cannot read: a changed one is dropped here, and the indexes step builds it again as declared.
            new("RebuildChangedVectorIndexes", null, () => _product.Platform == Platform.MariaDb && _updateTables && _mySqlServerVersionNum >= 1107,
                () => RebuildChangedVectorIndexes(tableCmd), StepPreview.SameCall),

            new(CheckpointNames.IndexesAndConstraints, CheckpointNames.IndexesAndConstraints, () => _updateTables,
                () => QuenchIndexesAndConstraints(tableCmd), StepPreview.SameCall),

            // Not in index-only mode: those templates do not own the tables.
            new(CheckpointNames.TableFeatures, CheckpointNames.TableFeatures, () => _product.Platform.GetBasePlatform() == Platform.SqlServer && TablesUpdated(),
                () => QuenchSqlServerTableFeatures(tableCmd), StepPreview.SameCall),

            // #242: after the create passes, so an object created on this run is recorded on this run. A preview records
            // nothing and puts back what the #508 scratch-copy check verified.
            // A drift check's transaction is rolled back, taking the map's preview writes with it, so it has nothing to
            // record or undo; a --WhatIf, and a drift check on the helpers already there (no transaction), still call it, to
            // undo what the adopt step wrote for the preview (#508).
            new("RecordExpressionMap", null, () => _updateTables && (!IsDrift || (_driftTransaction == null && _driftHelperConnection == null)),
                () => RecordExpressionMap(tableCmd), StepPreview.SameCall),

            // Before the first of the steps that write the package's rows, which fit the keys as declared.
            new(SetAsideForeignKeysStep, null, () => TablesUpdated() && ForeignKeysComeOffForTheRows, () => SetAsideForeignKeysForDelivery(tableCmd), StepPreview.SameCall),

            new("AfterTableScripts", null, () => true, () =>
            {
                SafeProgressLog("  Quenching after table scripts");
                QuenchTemplateScriptsWithCheckpoint(command, "After Table", _iteration.AfterTableScripts, DatabaseScriptSlot.AfterTable);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] After table scripts:");
                WhatIfLogTemplateScripts(command, "After Table", _iteration.AfterTableScripts, DatabaseScriptSlot.AfterTable);
            }),

            // The final pass picks up an object script that failed earlier on a dependency created since, and reports one that
            // ran but could not have its grants or signatures put back. A preview lists them all.
            new("ObjectScriptsFinalPass", null, () => IsWhatIf || _iteration.ObjectScripts.Union(_iteration.AfterTablesObjectScripts).Any(s => !s.HasBeenQuenched || s.Error is ReapplyFailedException), () =>
            {
                SafeProgressLog("  Quenching object scripts");
                QuenchDatabaseObjectsWithCheckpoint(objectsCmd, _iteration.AfterTablesObjectScripts.ToList(), true, DatabaseScriptSlot.AfterTablesObject);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Object scripts (final pass):");
                WhatIfLogScripts(_iteration.AfterTablesObjectScripts.ToList(), DatabaseScriptSlot.AfterTablesObject, objectsCmd, finalPass: true);
            }),

            // Before the table data, whose rows fire these triggers.
            new("TriggerOrder", null, () => !IsDrift && _product.Platform.GetBasePlatform() == Platform.MySQL,
                () => WarnOfTriggersOutOfPlace(objectsCmd, _iteration.ObjectScripts.Union(_iteration.AfterTablesObjectScripts)), StepPreview.SameCall),

            new(CheckpointNames.TableDataDelivery, CheckpointNames.TableDataDelivery, () => _deliverData, () => DeliverTableData(lanes), StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] Table data delivery:");
                WhatIfLogTableDataScripts(command, _iteration.TableDataScripts.ToList());
                DeliverTableDataPreview(command);
            }),

            // A preview listed these with the delivery, above.
            new("TableDataScripts", null, () => _deliverData && _iteration.ObjectScripts.Union(_iteration.TableDataScripts).Any(s => !s.HasBeenQuenched), () =>
            {
                SafeProgressLog("  Quenching table data scripts");
                QuenchDatabaseObjectsWithCheckpoint(objectsCmd, _iteration.TableDataScripts.ToList(), true, DatabaseScriptSlot.TableData);
            }, StepPreview.Skip),

            // After data delivery, on every engine.
            new(CheckpointNames.ForeignKeys, CheckpointNames.ForeignKeys, TablesUpdated, () => QuenchForeignKeys(tableCmd), StepPreview.SameCall),

            new(CheckpointNames.MaterializedViewQuench, CheckpointNames.MaterializedViewQuench,
                () => _product.Platform == Platform.PostgreSQL && _template.MaterializedViews.Count > 0, () => QuenchMaterializedViews(tableCmd), StepPreview.SameCall),

            // After tables, so an event whose body references a table the same deploy creates does not fail on first run.
            new(CheckpointNames.EventQuench, CheckpointNames.EventQuench,
                () => ShouldQuenchEvents(_product.Platform, _template.Events.Count, DropRemovedEvents), () => QuenchEvents(tableCmd), StepPreview.SameCall),

            new(CheckpointNames.IndexedViewQuench, CheckpointNames.IndexedViewQuench,
                () => _product.Platform == Platform.SqlServer && _template.IndexedViews.Count > 0, () => QuenchIndexedViews(tableCmd), StepPreview.SameCall),
            new("ReapplyIndexedViewPermissions", null, () => _product.Platform == Platform.SqlServer && _template.IndexedViews.Count > 0,
                () => ReapplyStashedIndexedViewPermissions(tableCmd), StepPreview.Skip),

            new("ReapplyModulePermissions", null, () => true, () => ReapplyPreservedModulePermissions(tableCmd), StepPreview.Skip),

            new("AfterScripts", null, () => true, () =>
            {
                SafeProgressLog("  Quenching after database scripts");
                QuenchTemplateScriptsWithCheckpoint(command, "After", _iteration.AfterScripts, DatabaseScriptSlot.After);
            }, StepPreview.Log, () =>
            {
                SafeProgressLog("  [WhatIf] After database scripts:");
                WhatIfLogTemplateScripts(command, "After", _iteration.AfterScripts, DatabaseScriptSlot.After);
            }),

            new(CheckpointNames.VersionStamp, CheckpointNames.VersionStamp, () => !string.IsNullOrWhiteSpace(_iteration.VersionStampScript),
                () => StampVersion(command), StepPreview.Log, () => SafeProgressLog("  [WhatIf] Would stamp version")),
        ];
    }

    /// <summary>
    /// Steps a drift check leaves out (H1): Setup scripts, data delivery and the version stamp act on every deploy by design,
    /// so they say nothing about the target's state.
    /// </summary>
    internal static readonly IReadOnlySet<string> DriftExcludedSteps = new HashSet<string>
    {
        "SetupScripts", SetAsideForeignKeysStep, CheckpointNames.TableDataDelivery, "TableDataScripts", CheckpointNames.VersionStamp,
    };

    /// <summary>
    /// The only steps a preview limited to some tables runs: reading the target, and the table passes over the tables in
    /// scope. Named here rather than excluded, so a step added later stays out of a scoped preview until someone decides
    /// it says something about a table.
    /// </summary>
    internal static readonly IReadOnlySet<string> TableScopeSteps = new HashSet<string>
    {
        "KindleForge", "DeploymentRecord", "DriftCopyState", "VerifyForge", "CheckWorkingTables", CheckpointNames.ValidateBaseline, "ResolveQueryTokens",
        "DeclaredTablesVisible", "VectorIndexLimits", "MissingTablesAndColumns", "StageDeclaredModules", CheckpointNames.ModifiedTables, "RequeueDroppedModules",
        "RebuildChangedVectorIndexes", CheckpointNames.IndexesAndConstraints, CheckpointNames.TableFeatures, "RecordExpressionMap",
        CheckpointNames.ForeignKeys,
    };

    // Which runs without kindling check the helpers first: the ones that use them. A drift check reads through them, and a run
    // that updates tables calls the table helpers, which on another version's can fail partway after earlier steps committed,
    // or preview wrongly. A datafix (UpdateTables off) calls almost none of them, and its least-privilege account cannot read
    // the stamp, so it is left as it was.
    // The declared tables this target takes, as the table steps see them: a schema template's {{SchemaName}} is this
    // iteration's schema, and a table whose ShouldApplyExpression is false here is left out. A gate that cannot be
    // evaluated keeps its table in, as the deploy would try it.
    private IEnumerable<(string Schema, string Name)> TablesThisTargetTakes(IDbCommand command) =>
        _template.Tables.OfType<IDeliverableTable>()
            .Where(t => t is not Table { ShouldApplyExpression: { Length: > 0 } gate } || GateAllows(command, gate))
            .Select(t => (TableVisibilityCheck.Unquote((t.Schema ?? "").Replace("{{SchemaName}}", _schemaName ?? "", StringComparison.OrdinalIgnoreCase)), TableVisibilityCheck.Unquote(t.Name)))
            .ToList();

    private bool GateAllows(IDbCommand command, string gate)
    {
        try
        {
            return FolderGate.ShouldApply(command, ResolveFolderGateExpression(gate));
        }
        catch (System.Data.Common.DbException)
        {
            return true;
        }
    }

    internal bool VerifiesHelpersWithoutKindling =>_suppressKindling && (IsDrift || _updateTables);

    // Set when the helper check refused the target: nothing ran that writes audit rows, and the tables there are another
    // release's, so the end-of-unit drain is skipped and the refusal stays the target's error.
    private bool _helpersRefused;

    private void RunQuenchSteps(QuenchLanes lanes)
    {
        var completed = false;
        try
        {
            RunEachQuenchStep(lanes);
            completed = true;
        }
        finally
        {
            if (!completed && _computedColumnsMayBeOff) PutBackComputedColumnsAfterAFailure(lanes.Table);
            if (!completed && _foreignKeysMayBeOff) PutBackForeignKeysAfterAFailure(lanes.Table);
            if (!completed) PutBackGrantsAfterAFailure(lanes.Table);
        }
    }

    // From the first step that takes foreign keys off (a column change, a table rebuild) until the step that adds them has finished.
    private bool _foreignKeysMayBeOff;

    // From the step that drops a changed computed column until the step that adds it has finished (SQL Server).
    private bool _computedColumnsMayBeOff;

    private void RunEachQuenchStep(QuenchLanes lanes)
    {
        foreach (var step in QuenchSteps(lanes))
        {
            if (!step.Applies() || (IsDrift && DriftExcludedSteps.Contains(step.Name)) || (_tableScoped && !TableScopeSteps.Contains(step.Name))) continue;
            ConfirmDeployLock();
            _currentStep = step.Name;
            if (step.Name is CheckpointNames.ModifiedTables or SetAsideForeignKeysStep or CheckpointNames.ForeignKeys) _foreignKeysMayBeOff = true;
            if (step.Name == CheckpointNames.ModifiedTables) _computedColumnsMayBeOff = _product.Platform.GetBasePlatform() == Platform.SqlServer;
            var sw = Stopwatch.StartNew();
            if (IsWhatIf)
            {
                if (step.Preview == StepPreview.SameCall) step.Run();
                else if (step.Preview == StepPreview.Log) step.PreviewAction?.Invoke();
            }
            else if (step.CheckpointName != null)
            {
                if (_checkpointing.HasCompleted(DbScope, step.CheckpointName))
                    SafeProgressLog($"  Skipping {step.Name} (completed in the run being resumed)");
                _checkpointing.Track(DbScope, step.CheckpointName, step.Run);
            }
            else
                step.Run();
            if (step.Name == CheckpointNames.ForeignKeys) _foreignKeysMayBeOff = false;
            if (step.Name == CheckpointNames.IndexesAndConstraints) _computedColumnsMayBeOff = false;
            // A checkpointed step's time is recorded whenever it ran -- in a preview, only when the preview made the same call.
            if (step.CheckpointName != null && (!IsWhatIf || step.Preview == StepPreview.SameCall))
                RunTiming?.Record(LogPrefix, _databaseName, step.Name, sw.ElapsedMilliseconds, 0, _template.Name);
        }
        ConfirmDeployLock();
    }

    private const string SetAsideForeignKeysStep = "SetAsideForeignKeys";

    // MySQL and MariaDB keep the old key in place while rows are delivered, as they always did.
    private bool ForeignKeysComeOffForTheRows =>
        _product.Platform.GetBasePlatform() is Platform.SqlServer or Platform.PostgreSQL &&
        (_iteration.AfterTableScripts.Any() || (_deliverData && (_iteration.TableDataScripts.Any() || _template.Tables.Cast<IDeliverableTable>().Any(DataDeliveryHelper.HasDeliverable))));

    private void SetAsideForeignKeysForDelivery(IDbCommand tableCommand)
    {
        // Nothing says which tables a script writes to, so with one to run every changed key comes off.
        var anyTable = _iteration.AfterTableScripts.Any() || (_deliverData && _iteration.TableDataScripts.Any());
        var tables = _template.Tables.Cast<IDeliverableTable>().Where(DataDeliveryHelper.HasDeliverable)
            .Select(t => (Schema: DataDeliveryProcessor.GetSchemaOrDb(t, _databaseName, _product.Platform.GetBasePlatform().ToString(), _schemaName),
                          Name: Identifier.Unwrap(t.Name.Trim(), _product.Platform)))
            .Select(t => (Schema: Identifier.Unwrap(t.Schema.Trim(), _product.Platform), t.Name)).ToList();
        if (_product.Platform.GetBasePlatform() == Platform.SqlServer)
        {
            var list = new System.Xml.Linq.XElement("r", tables.Select(t => new System.Xml.Linq.XElement("t",
                new System.Xml.Linq.XAttribute("s", t.Schema), new System.Xml.Linq.XAttribute("n", t.Name)))).ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            tableCommand.CommandText = $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.SetAsideForeignKeysForDelivery @WhatIf = {SqlFlag(_whatIfOnly)}, " +
                                       $"@OnlineApply = '{OnlineApply}', @Delivered = {(anyTable ? "NULL" : $"N'{EscapeSqlLiteral(list)}'")}";
        }
        else
        {
            var list = Newtonsoft.Json.JsonConvert.SerializeObject(tables.Select(t => new[] { PostgreSqlStoredNames.Of(t.Schema), PostgreSqlStoredNames.Of(t.Name) }));
            tableCommand.CommandText = $"CALL \"SchemaSmith\".\"SetAsideForeignKeysForDelivery\"({SqlFlag(_whatIfOnly)}, '{OnlineApply}', {(anyTable ? "NULL" : $"'{EscapeSqlLiteral(list)}'")});";
        }
        _debugFileLocation = LogSqlScript(GetDebugFileName("Take Foreign Keys Off For Table Data"), ReadsTheParsedTables(tableCommand.CommandText));
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    // A deploy that fails between taking a key off and adding it as declared puts the old one back. One whose session is
    // gone cannot: the key stays recorded, and the next deploy adds the declared one or, failing that too, puts the old one back.
    private void PutBackForeignKeysAfterAFailure(IDbCommand tableCommand)
    {
        if (_whatIfOnly || tableCommand is not { Connection.State: ConnectionState.Open }) return;
        try
        {
            tableCommand.CommandText = _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.RestoreSetAsideForeignKeys @WhatIf = 0, @AfterFailure = 1",
                Platform.PostgreSQL => "CALL \"SchemaSmith\".\"RestoreSetAsideForeignKeys\"(FALSE, TRUE);",
                _ => $"CALL SchemaSmith_RestoreSetAsideForeignKeys('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', 0, 0, 1)"
            };
            ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        }
        catch (DbException e) { ReportKeysNotPutBack(e); }
        catch (InvalidOperationException e) { ReportKeysNotPutBack(e); }
        catch (RunFailedException e) { ReportKeysNotPutBack(e); }
    }

    // The new expression may call a function the package creates between the drop and the add, so it cannot be tried before
    // the drop. What the columns were is known to this session only: one that is gone leaves them for the next deploy to add.
    private void PutBackComputedColumnsAfterAFailure(IDbCommand tableCommand)
    {
        if (_whatIfOnly || tableCommand is not { Connection.State: ConnectionState.Open }) return;
        try
        {
            // Through the target's own sp_executesql, so the names are looked up there whatever database the session is in.
            tableCommand.CommandText = $@"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].sys.sp_executesql N'
IF OBJECT_ID(''tempdb..#DroppedComputedColumns'') IS NULL SELECT 0
ELSE SELECT COUNT(*) FROM #DroppedComputedColumns
      WHERE COLUMNPROPERTY(OBJECT_ID([Schema] + ''.'' + [TableName]), SchemaSmith.fn_StripBracketWrapping([ColumnName]), ''ColumnId'') IS NULL'";
            if (tableCommand.ExecuteScalar() is not int missing || missing == 0) return;
            tableCommand.CommandText = $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.PutBackComputedColumns";
            ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
            // A resumed run would skip the finished step, find the old column and keep it.
            _checkpointing.ForgetStep(DbScope, CheckpointNames.ModifiedTables);
        }
        catch (DbException e) { ReportColumnsNotPutBack(e); }
        catch (InvalidOperationException e) { ReportColumnsNotPutBack(e); }
        catch (RunFailedException e) { ReportColumnsNotPutBack(e); }
    }

    private void ReportColumnsNotPutBack(Exception e) =>
        SafeProgressLogError($"    A computed column dropped to change its expression could not be put back; the next deploy that succeeds adds it as declared: {e.Message}");

    private void ReportKeysNotPutBack(Exception e) =>
        SafeProgressLogError($"    A foreign key taken off for a change could not be put back, and stays recorded in SchemaSmith's RebuildSetAsideForeignKeys table for the next deploy: {e.Message}");

    private void QuenchDatabaseSettings(IDbCommand command)
    {
        SafeProgressLog(_whatIfOnly ? "  [WhatIf] Database settings" : "  Database settings");
        // Detected here: the version fields above are only filled on some paths (SQL Server's when kindling runs).
        var comparable = TargetVersionDetector.Detect(command, _product.Platform).ServerComparable;
        var major = SettingDescriptors.MajorVersion(_product.Platform, comparable);
        var step = new SettingsStep(kind => SettingDescriptors.For(_product.Platform, SettingScope.Database, kind, major), null,
            SettingsStep.CatalogRefusal(_product.Platform, SettingScope.Database, comparable));
        var result = step.Run(command, _template.DatabaseSettings, _databaseName, _whatIfOnly, e => FolderGate.ShouldApply(command, e),
            ChangeAudit, AuditTarget, LogSetting);
        if (result.Stopped)
            throw new RunFailedException($"Database settings stopped the deploy to {_databaseName}: {result.StopMessage}");
    }

    private void LogSetting(SettingLevel level, string message)
    {
        switch (level)
        {
            case SettingLevel.Error: SafeProgressLogError("    " + message); break;
            case SettingLevel.Warning: lock (_lockObject) { _progressLog.Warn($"{LogPrefix}     {message}"); FailureCtx.Log(message); } break;
            default: SafeProgressLog("    " + message); break;
        }
    }

    private void ValidateBaseline(IDbCommand command)
    {
        SafeProgressLog("  Validate Baseline");
        command.CommandText = _iteration.BaselineValidationScript;
        RunWritingFailureArtifact(command, "BaselineValidation", () =>
        {
            // On SQL Server the script's own error arrives as a message, leaving a null that read as "no".
            _infoMessageException = null;
            var isValid = Convert.ToBoolean(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (_infoMessageException != null) throw _infoMessageException;
            if (!isValid)
                throw new InvalidOperationException(BaselineRefusal.Message("template", _template.Name, _template.BaselineValidationScriptAsWritten ?? _template.BaselineValidationScript));
        });
    }

    private void StampVersion(IDbCommand command)
    {
        SafeProgressLog("  Stamp version");
        command.CommandText = _iteration.VersionStampScript;
        RunWritingFailureArtifact(command, "VersionStamp", () => ExecuteNonQueryHandlingMessages(command));
    }

    // A failed baseline check or version stamp leaves its resolved SQL behind, then fails the deploy as before. These are
    // what the two can fail with: the server's error, one SQL Server reported as a message, a result that is not a boolean,
    // or a baseline that said no.
    private void RunWritingFailureArtifact(IDbCommand command, string label, Action work)
    {
        try
        {
            work();
        }
        catch (System.Data.Common.DbException ex) { WriteValidationFailureArtifact(command, label, ex); throw; }
        catch (InvalidOperationException ex) { WriteValidationFailureArtifact(command, label, ex); throw; }
        catch (InvalidCastException ex) { WriteValidationFailureArtifact(command, label, ex); throw; }
        catch (FormatException ex) { WriteValidationFailureArtifact(command, label, ex); throw; }
    }

    private void RegisterMergeScriptHelper()
    {
        if (FactoryContainer.Resolve<IMergeScriptHelper>() is not MergeScriptHelperAdapter adapter || adapter.Platform != _product.Platform)
            FactoryContainer.Register<IMergeScriptHelper>(new MergeScriptHelperAdapter(_product.Platform));
    }

    private void DeliverTableData(QuenchLanes lanes)
    {
        // Not the silent connection: the merge counts what an append-only ledger table kept in state-100 messages. Opened only
        // when a table delivers.
        var deliveryCmd = lanes.Main;
        if (_product.Platform.GetBasePlatform() != Platform.MySQL && _template.Tables.Cast<IDeliverableTable>().Any(DataDeliveryHelper.HasDeliverable))
        {
            lanes.DeliveryConnection = GetConnection(fireInfoMessageEventOnUserErrors: false);
            deliveryCmd = Timeouts.NewCommand(lanes.DeliveryConnection);
            JoinDeployWork(deliveryCmd);
        }
        RegisterMergeScriptHelper();

        DataDeliveryProcessor.GetFromFactory().DeliverTables(new DataDeliveryContext
        {
            Tables = _template.Tables.Cast<IDeliverableTable>().ToList(),
            Command = deliveryCmd,
            // MariaDb is delivered as its MySQL base: the delivery subsystem dispatches on this platform string and has no
            // MariaDb-specific behaviour (the enum-typed ScriptHelper still carries the true platform for SQL generation).
            Platform = _product.Platform.GetBasePlatform().ToString(),
            DatabaseName = _databaseName,
            SchemaName = _schemaName,
            // N2: the folder gate's vocabulary, so a DataDelivery.ShouldApplyExpression can gate on {{CompatibilityLevel}} or
            // {{ServerMajorVersion}} as well as {{SchemaName}}.
            VersionTokens = _versionScriptTokens,
            TemplateRootPath = Path.GetDirectoryName(_template.FilePath) ?? "",
            ScriptHelper = FactoryContainer.Resolve<IMergeScriptHelper>(),
            ReadFileContent = path => ProductFileWrapper.GetFromFactory().ReadAllText(path),
            ExecuteScript = (_, script) => { deliveryCmd.CommandText = script; deliveryCmd.ExecuteNonQuery(); },
            ProgressLog = SafeProgressLog,
            ProgressLogError = SafeProgressLogError,
            RecordDowngrade = (type, name) => ChangeAudit?.Record(type, name, "downgraded", target: AuditTarget),
            RecordDelivery = RecordDataDelivery,
            WarningLog = WarnOfDelivery,
            RecordWouldFail = (table, why) => ChangeAudit?.Record("dataDelivery", table, WouldRefuseException.FailsAction, target: AuditTarget, detail: why),
            WhatIf = IsWhatIf,
            PostgreSqlServerVersionNum = _postgreSqlServerVersionNum,
            MySqlServerVersionNum = _mySqlServerVersionNum,
            SqlServerCompatibilityLevel = _sqlServerCompatibilityLevel,
            UnsupportedFeaturePolicy = _unsupportedFeaturePolicy,
            WriteResolvedSqlArtifact = (label, sql) =>
            {
                if (!DebugSql.Enabled)
                {
                    SafeProgressLogError($"    {DebugSql.HowToGetIt(ResolveArtifactDirectory())}");
                    _debugSqlHintLogged = true;
                    return;
                }
                try
                {
                    var path = ResolvedSqlArtifactWriter.WriteFailureArtifact(
                        ResolveArtifactDirectory(), DebugSqlOwner,
                        $"Failed data delivery: {_server}.{_databaseName}" +
                        $"{(string.IsNullOrEmpty(_schemaName) ? "" : $" [Schema: {_schemaName}]")} [{label}]",
                        new List<string> { sql }, failingBatchIndex: 0, label,
                        safeLabel => GetDebugFileName($"Failed DataDelivery {safeLabel}"));
                    SafeProgressLogError($"    Resolved SQL written to: {path}");
                    _dataDeliveryArtifact ??= path;
                }
                catch (IOException artifactEx)
                {
                    SafeProgressLog($"    Could not write resolved-SQL artifact for data delivery '{label}': {artifactEx.Message}");
                }
                catch (UnauthorizedAccessException artifactEx)
                {
                    SafeProgressLog($"    Could not write resolved-SQL artifact for data delivery '{label}': {artifactEx.Message}");
                }
            }
        });
    }

    private void WarnOfDelivery(string message)
    {
        lock (_lockObject) _progressLog.Warn($"{LogPrefix} {message}");
    }

    // A preview builds every delivery script and runs none of them, on the main command.
    private void DeliverTableDataPreview(IDbCommand command)
    {
        RegisterMergeScriptHelper();
        DataDeliveryProcessor.GetFromFactory().DeliverTables(new DataDeliveryContext
        {
            Tables = _template.Tables.Cast<IDeliverableTable>().ToList(),
            Command = command,
            Platform = _product.Platform.GetBasePlatform().ToString(),
            DatabaseName = _databaseName,
            SchemaName = _schemaName,
            VersionTokens = _versionScriptTokens,
            PostgreSqlServerVersionNum = _postgreSqlServerVersionNum,
            MySqlServerVersionNum = _mySqlServerVersionNum,
            SqlServerCompatibilityLevel = _sqlServerCompatibilityLevel,
            UnsupportedFeaturePolicy = _unsupportedFeaturePolicy,
            TemplateRootPath = Path.GetDirectoryName(_template.FilePath) ?? "",
            ScriptHelper = FactoryContainer.Resolve<IMergeScriptHelper>(),
            ReadFileContent = path => ProductFileWrapper.GetFromFactory().ReadAllText(path),
            ExecuteScript = (_, _) => { },
            ProgressLog = SafeProgressLog,
            ProgressLogError = SafeProgressLogError,
            RecordDowngrade = (type, name) => ChangeAudit?.Record(type, name, "downgraded", target: AuditTarget),
            RecordDelivery = RecordDataDelivery,
            WarningLog = WarnOfDelivery,
            RecordWouldFail = (table, why) => ChangeAudit?.Record("dataDelivery", table, WouldRefuseException.FailsAction, target: AuditTarget, detail: why),
            WouldBeDropped = () => [.. (ChangeAudit?.Snapshot() ?? []).Where(r => r.Target == AuditTarget && r.Action == "wouldDrop" && r.ObjectType is "table" or "foreignKey").Select(r => r.ObjectName)],
            WhatIf = true
        });
    }
}
