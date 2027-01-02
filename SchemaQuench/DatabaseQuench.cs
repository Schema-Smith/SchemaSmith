// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using log4net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Newtonsoft.Json.Linq;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Checkpointing;
using Schema.Delivery;
using Schema.Isolators;
using Schema.Utility;
using Schema.Configuration;

namespace SchemaQuench;

/// <summary>
/// Quenches a single database for a template. Platform-aware: dispatches connection setup,
/// identifier quoting, and SQL commands based on Product.Platform.
/// </summary>
public partial class DatabaseQuench
{
    public bool QuenchSuccessful { get; private set; }

    /// <summary>
    /// True when <see cref="Execute"/> short-circuited via the benign
    /// <see cref="SchemaPresence.MissingSkipped"/> path — distinguishes a skipped iteration from a
    /// real success for the deployment summary report (#243), since both leave
    /// <see cref="QuenchSuccessful"/> true. Default false.
    /// </summary>
    public bool WasSkipped { get; private set; }

    /// <summary>
    /// Set to a non-null <see cref="FailureRecord"/> when <see cref="Execute"/> fails, so the
    /// dispatching <c>ProductQuench.RunOneWorkUnit</c> can collect this tenant's failure (with its
    /// captured context tail) into the end-of-run roll-up. Null on success.
    /// </summary>
    public FailureRecord LastFailure { get; private set; }

    /// <summary>
    /// Override-origin signal. True when this iteration's schema came from a
    /// <c>TemplateTargets:&lt;Template&gt;:Schemas</c> override. Drives the
    /// skip-missing branch in <see cref="EnsureSchemaExists(System.Data.IDbCommand)"/>:
    /// override-sourced units honor the work-unit-level <see cref="ProvisionSchemaIfMissing"/>
    /// flag, with missing schemas SKIPPED (no error) when that flag is false. Discovery-sourced
    /// units (default <c>false</c>) preserve today's strict <c>Template.CreateSchemaIfMissing</c>
    /// behavior — a missing schema fails the iteration with the three-onboarding-paths message.
    /// </summary>
    public bool SchemaFromOverride { get; init; }

    /// <summary>
    /// Work-unit-level provisioning flag, mirrored from
    /// <c>TemplateTargets.&lt;Template&gt;.CreateIfMissing</c>. When true on an
    /// override-sourced unit, a missing schema is provisioned via
    /// <see cref="SchemaProvisioner.EnsureSchemaExists"/>; when false, a missing schema is
    /// SKIPPED with an info log. On discovery-sourced units this flag is ignored —
    /// <see cref="Template.CreateSchemaIfMissing"/> remains the authority.
    /// </summary>
    public bool ProvisionSchemaIfMissing { get; init; }

    /// <summary>
    /// Shared run-level timing collector, set via the object initializer at the
    /// <c>ProductQuench</c> construction site. Null on any DatabaseQuench built without one
    /// (e.g. existing unit tests) — every timing call site null-guards with <c>RunTiming?.Record</c>
    /// so timing is purely additive instrumentation, never a behavior dependency.
    /// </summary>
    public RunTiming RunTiming { get; init; }

    /// <summary>
    /// Shared run-level migration-script capture, set via the object initializer at the
    /// <c>ProductQuench</c> construction site (#243 Deployment Summary Report, E4b). Null on any
    /// DatabaseQuench built without one (e.g. existing unit tests) — the hook call site
    /// null-guards with <c>MigrationScripts?.Record</c> so capture is purely additive
    /// instrumentation, never a behavior dependency for script execution or checkpoint tracking.
    /// </summary>
    public MigrationScriptCapture MigrationScripts { get; init; }

    /// <summary>
    /// Shared run-level WhatIf capture, set via the object initializer at the
    /// <c>ProductQuench</c> construction site (#243 Deployment Summary Report, E4c). Null on any
    /// DatabaseQuench built without one (e.g. existing unit tests) — the hook call sites in the
    /// <c>WhatIfLog*</c> methods null-guard with <c>WhatIf?.Record</c> so capture is purely
    /// additive instrumentation alongside the existing progress-log entries, never a behavior
    /// dependency.
    /// </summary>
    public WhatIfCapture WhatIf { get; init; }

    /// <summary>The modules and run-once migrations a drift check found; the change audit carries the rest.</summary>
    public DriftCapture DriftCapture { get; init; }

    /// <summary>
    /// Shared run-level object-change audit capture, set via the object initializer at the
    /// <c>ProductQuench</c> construction site (#243 E5). Null on any DatabaseQuench built without one
    /// (e.g. existing unit tests) — all hook call sites null-guard so capture is purely additive
    /// instrumentation, never a behavior dependency. The 4 table procs write session-scoped rows
    /// that <see cref="ChangeAuditReader"/> drains in <c>Execute()</c>'s finally; object scripts are
    /// recorded here as Action "ran".
    /// </summary>
    public ChangeAuditCapture ChangeAudit { get; init; }

    // Where this unit's changes are made, carried on every row it records.
    private ChangeTarget AuditTarget => new(_server, _databaseName, string.IsNullOrEmpty(_schemaName) ? null : _schemaName);

    /// <summary>
    /// No-drop protection tier (#270 Slice E): when true, the ModifiedTableQuench proc records the
    /// tables it would have dropped by absence (but is suppressing) to the ChangeAudit seam as
    /// <c>wouldDrop</c> rows, so the run can surface a PreventDropSummary manifest. Set alongside the
    /// forced-false drop flags in protected mode.
    /// </summary>
    public bool CaptureWouldDrop { get; init; }

    // #753: tables the product's other templates declare in this database. Drop-by-absence leaves them alone.
    public IReadOnlyList<(string Schema, string Name)> TablesDeclaredElsewhere { get; init; } = [];

    /// <summary>The materialized or indexed views the product's other templates declare in this database, which drop-by-absence leaves alone.</summary>
    public IReadOnlyList<(string Schema, string Name)> ViewsDeclaredElsewhere { get; init; } = [];

    /// <summary>
    /// The upper-tier <see cref="RebuildPolicy"/> for this work unit — environment, product and template
    /// already collapsed to ONE whole policy by <c>PolicyCascade.ResolveCascadedPolicy</c>. Forwarded to
    /// each engine's <c>ModifiedTableQuench</c>, which applies it only to tables that declared no policy
    /// of their own (a table that declared one takes ITS policy entire — the resolution is
    /// most-specific-wins on the whole object, never a per-field blend).
    ///
    /// Set through the object initializer, like <see cref="CaptureWouldDrop"/>, rather than as another
    /// positional constructor parameter: the four constructor overloads already carry nineteen of those,
    /// and a null here is exactly what "no tier declared a policy" means — so a DatabaseQuench built
    /// without one (every existing test) behaves as it did and can never elect a rebuild.
    /// </summary>
    public RebuildPolicy CascadedRebuildPolicy { get; init; }

    /// <summary>
    /// Whether an application-time period present on the table but absent from the package is dropped
    /// (MariaDB). Defaults to FALSE unlike every sibling drop flag, because a package that predates
    /// periods -- or was extracted below 11.4, where the catalog cannot report them -- carries none even
    /// when the table has one, and dropping on that absence removes a declaration the package never had
    /// the chance to make.
    /// </summary>
    public bool DropPeriodsRemovedFromProduct { get; init; }

    // #323 opt-in. SQL Server only -- SCHEMABINDING has no equivalent on the other engines, so the
    // parameter is appended to the SQL Server call alone rather than added to every proc signature.
    public bool DropSchemaBoundDependents { get; init; }

    /// <summary>
    /// Drop-by-absence for DECLARED scheduled events. Defaults false, and the default matters more here
    /// than for most drop flags: events were scripted objects that were never removed by absence, so
    /// turning this on by default would start deleting events on the first deploy after upgrading.
    /// </summary>
    public bool DropRemovedEvents { get; init; }

    /// <summary>The events the product's other templates declare in this database, which the drop by absence leaves alone.</summary>
    public IReadOnlyList<string> EventsDeclaredElsewhere { get; init; } = [];

    public IReadOnlyList<UnmatchedDeclaration> DeclaredByUnmatchedOnly { get; init; } = [];

    /// <summary>Told the template and what of it was found in this database.</summary>
    public Action<string, string> FoundForUnmatched { get; init; }

    /// <summary>The product's other templates that deploy to this database, each with its iteration schema or "".</summary>
    public IReadOnlyList<(Template Template, string Schema)> TemplatesSharingTheDatabase { get; init; } = [];
    /// <summary>Whether a template's settings drop what its files leave out, by the setting's name; before a table's own setting.</summary>
    public Func<Template, string, bool> DropSettingOf { get; init; } = (_, _) => true;

    // #417. NULL is the unmanaged contract, so an unset default is the SQL literal, never '' -- an empty string
    // names a filegroup that does not exist and would fail every CDC table in the template.
    private string TemplateCdcFilegroup =>
        string.IsNullOrWhiteSpace(_template?.CdcFilegroup) ? "NULL" : $"N'{EscapeSqlLiteral(_template.CdcFilegroup.Trim())}'";

    // #426. NULL keeps the unset contract (off for a new table, unchanged on rotation).
    private string TemplateCdcSupportsNetChanges =>
        _template?.CdcSupportsNetChanges is { } v ? (v ? "1" : "0") : "NULL";

    /// <summary>OFF, PREFER or REQUIRE; a table's own OnlineApply overrides it in the procedures.</summary>
    internal static string ResolveOnlineApply(string configured)
    {
        var value = (configured ?? "").Trim();
        if (value.Length == 0) return "OFF";
        return value.ToUpperInvariant() switch
        {
            "OFF" or "PREFER" or "REQUIRE" => value.ToUpperInvariant(),
            _ => throw new InvalidOperationException($"OnlineApply must be Off, Prefer or Require, not '{value}'.")
        };
    }

    /// <summary>The SQL literal NULL when unset: no resumable build.</summary>
    internal static string ResolveOnlineApplyMaxDuration(string configured)
    {
        var value = (configured ?? "").Trim();
        if (value.Length == 0) return "NULL";
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes is >= 1 and <= 10080)
            return minutes.ToString(CultureInfo.InvariantCulture);
        throw new InvalidOperationException($"OnlineApplyMaxDuration must be a whole number of minutes from 1 to 10080, not '{value}'.");
    }

    private string OnlineApply =>
        ResolveOnlineApply(FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.OnlineApply]);

    private string OnlineApplyMaxDuration =>
        ResolveOnlineApplyMaxDuration(FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.OnlineApplyMaxDuration]);

    /// <summary>NEVER when no tier declared a policy — the domain object's own default.</summary>
    private string RebuildPolicyMode =>
        EscapeSqlLiteral((CascadedRebuildPolicy?.Mode ?? "NEVER").Trim().ToUpperInvariant());

    /// <summary>
    /// The SQL literal NULL when unset, which is what each proc's "no threshold" branch tests for. Never
    /// substituted with a number: a THRESHOLD policy with no Threshold must elect nothing, not rebuild at
    /// some invented count.
    /// </summary>
    private string RebuildPolicyThreshold =>
        CascadedRebuildPolicy?.Threshold?.ToString(CultureInfo.InvariantCulture) ?? "NULL";

    private string RebuildPolicyOnOrderMismatch =>
        SqlFlag(CascadedRebuildPolicy?.OnOrderMismatch == true);

    private readonly ILog _progressLog = LogFactory.GetLogger("ProgressLog");
    private readonly ILog _errorLog = LogFactory.GetLogger("ErrorLog");

    private readonly string _server;
    private readonly string _port;
    private readonly Product _product;
    private readonly Template _template;
    private readonly string _databaseName;
    private readonly string _schemaName;
    private readonly bool _suppressKindling;
    private readonly System.Collections.Generic.IReadOnlyCollection<string> _packageTemplates;
    // SQL Server model-ingest encoding for this database, resolved from the detected compatibility level +
    // Target:CompatEncoding during Execute (below the OPENJSON compat cliff, or CompatEncoding=legacy -> Xml).
    // Defaults to Json; stays Json for PostgreSQL/MySQL and when kindling is suppressed (helpers are then
    // presumed already kindled with the JSON encoding against a compat-130+ database).
    private IngestEncoding _ingestEncoding = IngestEncoding.Json;
    // SQL Server: the detected server major version (10=2008 … 16=2022; 0 until detected / non-SQL-Server).
    // Baked into SchemaSmith.fn_ServerMajorVersion at kindle time so the version-gated helpers work on a
    // genuine pre-2016 binary where SESSION_CONTEXT (the former transport) does not exist.
    private int _sqlServerMajorVersion;
    private readonly bool _whatIfOnly;
    private readonly bool _drift;
    private readonly bool _driftInTransaction;
    private DriftTransaction _driftTransaction;
    private readonly bool _tableScoped;
    private readonly string _driftHelperDatabase;
    // Tier 2: the connection to the helper database, which kindling runs on.
    private IDbConnection _driftHelperConnection;
    private IDbCommand _driftKindleCommand;
    // Kindling's messages are not the deploy's; a tier-1 drift check kindles on the shared connection with them muted.
    private bool _muteServerMessages;
    private List<string> _reusedNames;
    // A drift check whose change audit could not be read cannot say "no drift" (H1).
    private bool _auditUnread;
    private bool _modifiedTablesUnfinished;
    private string _auditRemedy;
    // The audit's highest Id when the work unit started: this run's rows are the ones above it in its own session.
    private long? _auditWatermark;
    private readonly bool _runScriptsTwice;
    private readonly bool _dropRemovedTables;
    private readonly bool _dropRemovedColumns;
    private readonly bool _dropRemovedForeignKeys;
    private readonly bool _dropRemovedCheckConstraints;
    private readonly bool _dropRemovedExcludeConstraints;
    private readonly bool _dropRemovedStatistics;
    private readonly bool _dropRemovedIndexes;
    private readonly bool _dropRemovedViews;
    private readonly bool _updateTables;
    private readonly bool _warnTablesKept;
    private readonly IReadOnlyCollection<(string Schema, string Name)> _packageTables;
    private readonly bool _dataFix;

    /// <summary>
    /// Whether this unit reads back and records what the database reported changing. Set from the UpdateTables setting
    /// rather than from whether the template declares tables: a template of sequences or other objects writes the
    /// manifest too. Defaults to the constructor's updateTables.
    /// </summary>
    internal bool? ReadsChangeAudit { get; init; }

    private bool AuditIsRead => ReadsChangeAudit ?? _updateTables;
    private readonly bool _deliverData;
    private readonly ICheckpointing _checkpointing;
    private readonly bool _dropUnknownIndexes;
    private readonly bool _trackRunOnceMigrations;
    private readonly bool _pruneObsoleteMigrationTracking;
    private readonly bool _forceReKindle;

    private string _debugFileLocation = "";
    private Exception _infoMessageException;
    private StatusMessageMonitor _statusMonitor;
    private readonly Lock _lockObject = new();

    // Per-tenant failure-capture buffer (lazily built on the first logged line so it binds the
    // stable LogPrefix/template scope). Every tenant log line funnels through the Safe* wrappers,
    // so appending there captures the lead-up context for a failure with engine parity for free.
    private FailureContext _failureContext;
    private FailureContext FailureCtx => _failureContext ??= new FailureContext(
        $"Template:{_template?.Name}", LogPrefix,
        FailureContext.ResolveCapacity(FactoryContainer.Resolve<IConfigurationRoot>()));
    private int _postgreSqlServerVersionNum; // 0 until detected; only meaningful when Platform == PostgreSQL
    private int _mySqlServerVersionNum; // 0 until detected (major*100+minor); only meaningful for MySQL/MariaDb
    private int _sqlServerCompatibilityLevel; // 0 until detected; SQL-Server-only; gates JSON data delivery below 130 (B1 slice 2)
    private bool _skipUnchangedObjects = true; // Target:SkipUnchangedObjects (default true)
    private readonly HashSet<string> _tablesChangedThisRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _tablesChangedGate = new();
    // Ordinary columns the package makes computed that still hold their values: the server refused the expression, which may
    // call a function a later script creates, so the indexes step replaces them.
    private List<(string Table, string Column, string Expression)> _columnsStillToReplace = [];
    // The object scripts that ran before this run added its missing tables and columns.
    private HashSet<SqlScript> _ranBeforeColumnsWereAdded = [];
    private readonly HashSet<SqlScript> _heldForAColumn = [];
    private bool _stampWriteFailureLogged;
    private string _unsupportedFeaturePolicy; // Target:UnsupportedFeaturePolicy (warn | fail, default warn); general all-engine policy, not just the MySQL data-delivery gate

    // A1: the per-target version script tokens ({{ServerMajorVersion}} / {{CompatibilityLevel}}),
    // built from the detected TargetVersionInfo in Phase B (post-connection) and applied wherever
    // script tokens resolve — folder/component/sentinel ShouldApplyExpression and script bodies. Null
    // until PrepareVersionScriptTokens runs (test-only entry points that bypass Execute).
    private List<KeyValuePair<string, string>> _versionScriptTokens;

    // Per-iteration content built by PrepareIterationContent at the start of Execute(). Every iteration
    // gets its own clones of the script collections, because a script's HasBeenQuenched and its
    // token-substituted batches belong to one database: shared across the databases a regular template
    // fans out to, a script applied in one was skipped in the rest, and the first database's query-token
    // values reached them all (#475). Schema-template iterations also carry the substituted schema in the
    // table / view JSON; for regular templates those strings stay null so the accessor properties below
    // fall back to _template.<field>, which also lets test-only entry points that call the Quench*
    // methods directly (bypassing Execute → PrepareIterationContent) keep working.
    private readonly IterationContent _iteration = new();

    // The scripts of folders skipped by a ShouldApplyExpression this iteration. A
    // gated-off folder's script is still declared in the package (just not applicable to this
    // target), so its run-once migration tracking row must NOT be pruned as obsolete — mirrors how
    // an active Target filter narrows pruning scope and how a gated-out object isn't dropped.
    private readonly List<SqlScript> _gatedOffScripts = [];

    private sealed class IterationContent
    {
        public List<SqlScript> SetupScripts { get; set; } = [];
        public List<SqlScript> BeforeScripts { get; set; } = [];
        public List<SqlScript> ObjectScripts { get; set; } = [];
        public List<SqlScript> AfterTablesObjectScripts { get; set; } = [];
        public List<SqlScript> BetweenTablesAndKeysScripts { get; set; } = [];
        public List<SqlScript> AfterTableScripts { get; set; } = [];
        public List<SqlScript> TableDataScripts { get; set; } = [];
        public List<SqlScript> AfterScripts { get; set; } = [];
        public string BaselineValidationScript { get; set; }
        public string VersionStampScript { get; set; }
        public string TableSchema { get; set; }
        public string MaterializedViewSchema { get; set; }
        public string IndexedViewSchema { get; set; }
        public string EventSchema { get; set; }
        public string DomainTypeSchema { get; set; }
        public string EnumTypeSchema { get; set; }
        public string SequenceSchema { get; set; }

        public IEnumerable<SqlScript> AllScripts =>
            new[] { SetupScripts, BeforeScripts, ObjectScripts, AfterTablesObjectScripts, BetweenTablesAndKeysScripts, AfterTableScripts, TableDataScripts, AfterScripts }
                .SelectMany(s => s ?? []);
    }
    // Visible for testing — per-iteration slot scripts after folder gating.
    internal List<SqlScript> IterationSetupScripts => _iteration.SetupScripts;
    internal List<SqlScript> IterationBeforeScripts => _iteration.BeforeScripts;
    internal List<SqlScript> IterationObjectScripts => _iteration.ObjectScripts;
    internal List<SqlScript> IterationAfterTablesObjectScripts => _iteration.AfterTablesObjectScripts;

    /// <summary>
    /// Evaluates each template folder's <c>ShouldApplyExpression</c> against this iteration's target
    /// and drops the scripts of any folder whose expression is false from the iteration's slot lists.
    /// No-op (and no queries) when no folder carries an expression, so the common case is unchanged
    /// bit-for-bit. Evaluation errors propagate — a broken gate fails the iteration rather than
    /// silently skipping a folder.
    /// </summary>
    internal void ApplyFolderGates(IDbCommand command)
    {
        var gated = _template.ScriptFolders.Where(f => !string.IsNullOrWhiteSpace(f.ShouldApplyExpression)).ToList();
        if (gated.Count == 0) return;

        var skip = new HashSet<TemplateFolder>();
        foreach (var folder in gated)
        {
            var expression = ResolveFolderGateExpression(folder.ShouldApplyExpression);
            try
            {
                if (FolderGate.ShouldApply(command, expression)) continue;
            }
            catch (Exception e)
            {
                var message = $"Folder '{folder.FolderPath}' ShouldApplyExpression failed on {DbScope}: {e.Message}";
                SafeProgressLog($"  {message}");
                _errorLog.Error(message, e);
                throw;
            }

            skip.Add(folder);
            _gatedOffScripts.AddRange(folder.Scripts);
            SafeProgressLog($"  Skipping folder '{folder.FolderPath}' on {DbScope} — ShouldApplyExpression evaluated false");
        }

        if (skip.Count > 0) RebuildIterationScripts(skip);
    }

    /// <summary>
    /// A tracking row is obsolete when its script is no longer among the current slot's scripts AND
    /// it was not skipped by a folder gate this iteration. Gated-off scripts are still declared in
    /// the package, so their run-once tracking rows are protected from pruning, under any spelling a later run would find.
    /// </summary>
    internal bool IsObsoleteTrackingEntry(string trackedRelativePath, List<SqlScript> currentScripts) =>
        currentScripts.All(s => GetRelativeScriptPath(s.LogPath) != trackedRelativePath && GetPreZipFixScriptPath(s.LogPath) != trackedRelativePath)
        && _gatedOffScripts.All(s => RecordOf(s, [trackedRelativePath]) == null);

    private string ResolveFolderGateExpression(string expression)
    {
        // Version tokens apply to ALL templates (regular + schema) — gating a folder on the target
        // version is the primary use case; {{SchemaName}} only exists on schema-template iterations.
        // TokenHelper.AssembleGateTokens is the single source of gate vocabulary — DataDeliveryProcessor's
        // gate resolver builds its token list the same way (N2).
        var tokens = TokenHelper.AssembleGateTokens(_schemaName, _versionScriptTokens);
        return tokens.Count == 0 ? expression : SqlScript.TokenReplace(expression, tokens, _product.Platform);
    }

    private void RebuildIterationScripts(HashSet<TemplateFolder> skip)
    {
        bool Survives(TemplateFolder f) => !skip.Contains(f);
        List<SqlScript> Scripts(IEnumerable<TemplateFolder> folders) => folders.Where(Survives).SelectMany(f => f.Scripts).ToList();

        // Gating runs before any script does, so re-copying from the template loses no progress.
        var copy = IterationCopier(string.IsNullOrEmpty(_schemaName)
            ? []
            : new List<KeyValuePair<string, string>> { new("SchemaName", _schemaName) });
        _iteration.SetupScripts = copy(Scripts(_template.SetupFolders));
        _iteration.BeforeScripts = copy(Scripts(_template.BeforeFolders));
        _iteration.ObjectScripts = copy(Scripts(_template.ObjectFolders));
        _iteration.AfterTablesObjectScripts = copy(Scripts(_template.AfterTablesObjectFolders));
        _iteration.BetweenTablesAndKeysScripts = copy(Scripts(_template.BetweenTablesAndKeysFolders));
        _iteration.AfterTableScripts = copy(Scripts(_template.AfterTableFolders));
        _iteration.TableDataScripts = copy(Scripts(_template.TableDataFolders));
        _iteration.AfterScripts = copy(Scripts(_template.AfterFolders));
    }

    internal string IterationTableSchema => _iteration.TableSchema ?? _template.TableSchema ?? "";
    internal string IterationMaterializedViewSchema => _iteration.MaterializedViewSchema ?? _template.MaterializedViewSchema ?? "";

    internal string IterationEventSchema => _iteration.EventSchema ?? _template.EventSchema ?? "";

    internal string IterationDomainTypeSchema => _iteration.DomainTypeSchema ?? _template.DomainTypeSchema ?? "";

    internal string IterationEnumTypeSchema => _iteration.EnumTypeSchema ?? _template.EnumTypeSchema ?? "";

    internal string IterationSequenceSchema => _iteration.SequenceSchema ?? _template.SequenceSchema ?? "";
    // I10: Mirror the iteration-schema pattern for indexed views. QuenchIndexedViews used to
    // rebuild the JSON inline per call; routing through this field puts the substitution alongside
    // the table / materialized-view substitution in PrepareIterationContent. Per-call ShouldApply
    // filtering still happens inside QuenchIndexedViews (the filter is per-view and can't be done
    // once at iteration-prepare time without losing the filter on regular templates that bypass
    // PrepareIterationContent through the constructor → QuenchIndexedViews test entry points).
    internal string IterationIndexedViewSchema => _iteration.IndexedViewSchema ?? _template.IndexedViewSchema ?? "";

    // XML transports for the legacy (Xml) ingest encoding: convert the iteration's JSON model array to the
    // ingest XML the below-cliff parse/quench procs shred. An empty/absent schema maps to an empty array so
    // ToIngestXml produces a well-formed empty root (mirrors the JSON path tolerating an empty @TableDefinitions).
    private string IterationTableXml =>
        ModelXmlSerializer.ToIngestXml(string.IsNullOrWhiteSpace(IterationTableSchema) ? "[]" : IterationTableSchema, "Tables", "Table");
    private string IterationIndexedViewXml =>
        ModelXmlSerializer.ToIngestXml(string.IsNullOrWhiteSpace(IterationIndexedViewSchema) ? "[]" : IterationIndexedViewSchema, "IndexedViews", "IndexedView");

    public DatabaseQuench(Product product, Template template, DatabaseQuenchOptions options, ICheckpointing checkpointing)
    {
        _server = options.Server;
        _port = options.Port;
        _product = product;
        _template = template;
        _databaseName = options.DatabaseName;
        _schemaName = options.SchemaName ?? "";
        _suppressKindling = options.SuppressKindling;
        _dataFix = options.DataFix;
        _whatIfOnly = options.WhatIf || options.Drift;
        _drift = options.Drift;
        _tableScoped = _whatIfOnly && options.TableScoped;
        _driftInTransaction = options.Drift && options.DriftInTransaction;
        _driftHelperDatabase = options.Drift && !string.IsNullOrWhiteSpace(options.DriftHelperDatabase) ? options.DriftHelperDatabase.Trim() : null;
        _runScriptsTwice = options.RunScriptsTwice;
        _dropRemovedTables = options.Drops.Tables;
        _dropRemovedColumns = options.Drops.Columns;
        _dropRemovedForeignKeys = options.Drops.ForeignKeys;
        _dropRemovedCheckConstraints = options.Drops.CheckConstraints;
        _dropRemovedExcludeConstraints = options.Drops.ExcludeConstraints;
        _dropRemovedStatistics = options.Drops.Statistics;
        _dropRemovedIndexes = options.Drops.Indexes;
        _dropRemovedViews = options.Drops.Views;
        _dropUnknownIndexes = options.Drops.UnknownIndexes;
        _updateTables = options.UpdateTables;
        _warnTablesKept = options.WarnTablesKeptWithoutTableStep;
        _packageTables = options.PackageTables;
        _packageTemplates = options.PackageTemplates;
        _deliverData = options.DeliverData;
        // A preview never reads, writes or deletes a checkpoint (A16).
        _checkpointing = _whatIfOnly ? NoCheckpointing.Instance : checkpointing ?? NoCheckpointing.Instance;
        _trackRunOnceMigrations = options.TrackRunOnceMigrations;
        _pruneObsoleteMigrationTracking = options.PruneObsoleteMigrationTracking;
        _forceReKindle = options.ForceReKindle;
        _destructive = options.Destructive;
    }

    private readonly DestructivePolicy _destructive;

    internal Platform Platform => _product.Platform;

    /// <summary>The deploy's command and lock timeouts; read from the settings when the caller passes none.</summary>
    internal SessionTimeouts Timeouts
    {
        get => _timeouts ??= SessionTimeouts.Read(FactoryContainer.ResolveOrCreate<IConfigurationRoot>());
        init => _timeouts = value;
    }
    private SessionTimeouts _timeouts;
    internal string ProductName => _product.Name;

    /// <summary>
    /// The iteration schema for this database quench. Empty string for regular (non-schema) templates,
    /// which surfaces through <see cref="TrackingScope.SchemaName"/> consistently with the persisted
    /// tracking-table convention (slice 2). Exposed for tests; production code reads through DbScope.
    /// </summary>
    internal string SchemaName => _schemaName ?? "";

    private TrackingScope DbScope => new TrackingScope
    {
        ProductName = _product.Name,
        TemplateName = _template.Name,
        Server = _server,
        Port = _port,
        DatabaseName = _databaseName,
        SchemaName = _schemaName ?? ""
    };

    /// <summary>The login the engine reported for this target's session; null when it could not be read.</summary>
    public string ConnectedAs { get; private set; }

    /// <summary>The engine as the target reported it, for the summary and the deployment record; null until detection.</summary>
    public Reporting.TargetEngine Engine { get; private set; }

    /// <summary>The server's edition and version text, read once per server by the caller; read here when it gives none.</summary>
    internal Func<IDbCommand, ServerEngineFacts> ServerFacts { get; set; }

    // A report detail, so facts the engine will not give are left out rather than failing the deploy.
    private ServerEngineFacts ReadServerFacts(IDbCommand command)
    {
        try
        {
            return ServerFacts?.Invoke(command) ?? TargetVersionDetector.DetectServerFacts(command, _product.Platform);
        }
        catch (DbException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The run's fields for this target's deployment record; null when no record is written (off, or a read-only mode).</summary>
    internal DeploymentRecordRun DeploymentRecord { get; set; }

    private long? _deploymentRecordId;
    private bool _resumedFromCheckpoint;

    public void Execute()
    {
        // Structured log lines carry the target as fields; the scope ends with the unit, so no other unit inherits it.
        using var logScope = LogScope.Begin(_server, _databaseName, _schemaName, _template?.Name, LogPrefix);
        try
        {
            ExecuteUnit();
        }
        finally
        {
            FinishDeploymentRecord();
        }
    }

    // On its own connection, committed at once: a run that dies a moment later leaves the Started row.
    // On the silent connection, which is open already and throws an engine error rather than logging it as the deploy's: a
    // connection of its own here would raise the most the deploy holds at once by one.
    private void StartDeploymentRecord(IDbCommand command)
    {
        try
        {
            _deploymentRecordId = DeploymentHistory.Start(command, _product.Platform, DeploymentRecord, _template?.Name, _schemaName, ConnectedAs,
                ResumedRunIdForThisTarget(), DateTime.UtcNow, Engine);
        }
        catch (DbException e) { RecordWarning("started", e); }
        catch (RunFailedException e) { RecordWarning("started", e); }
        catch (InvalidOperationException e) { RecordWarning("started", e); }
        catch (TimeoutException e) { RecordWarning("started", e); }
    }

    // The finish's own connection, opened once the deploy's are closed: an engine error throws instead of reaching the deploy's
    // message handler (which logs it as the deploy's error), and no step-message monitor is started for it, since nothing would stop one.
    private IDbConnection OpenRecordConnection() =>
        GetConnection(fireInfoMessageEventOnUserErrors: false, ignoreInfoMessages: true, startStatusMonitor: false);

    // A connect failure reaches the record wrapped as RunFailedException; a pool that cannot hand out a connection throws
    // InvalidOperationException. None of them is a reason to fail the deploy.
    private void RecordWarning(string what, Exception e)
    {
        var line = what switch
        {
            "started" => $"The deployment record could not be started ({e.Message}); the deploy goes on without it.",
            "pruned" => $"The deployment record's rows older than the retention could not be removed ({e.Message}); this deployment's row is kept.",
            _ => $"The deployment record could not be finished ({e.Message}); its row stays Started."
        };
        // A data fix (kindling and table updates off) runs on the helpers and grants the last full release left: an earlier
        // release's have no record table, and the least-privilege account may have no rights on it. Not worth a warning
        // that --ExitNonZeroOnWarning would turn into a failed fix; any other run still warns.
        if (IsDataFix) SafeProgressLog(line);
        else SafeProgressLogWarn(line);
    }

    private bool IsDataFix => _dataFix;

    // Only a target that took up its own checkpoint continues the earlier run; one that started fresh in a resumed run does not.
    private Guid? ResumedRunIdForThisTarget() => _resumedFromCheckpoint ? DeploymentRecord.ResumedFromRunId?.Invoke() : null;

    // A fresh connection, so a target whose working connection broke still records how it ended; if even that fails, the
    // row stays Started, which is still true. The record is evidence, never a reason to fail the deploy.
    // A feature downgraded on this target, or something its run needed that could not be checked: the run's exit is 1, so
    // the target's outcome, in the summary and in its deployment record, says the same.
    internal bool EndedIncomplete => ChangeAudit?.Snapshot().Any(r => r.Target == AuditTarget && r.Action is "downgraded" or "notChecked") == true;

    private void FinishDeploymentRecord()
    {
        if (_deploymentRecordId is not { } id) return;
        var audit = ChangeAudit?.Snapshot().Where(r => r.Target == AuditTarget).ToList();
        var outcome = !QuenchSuccessful ? "Failed" : EndedIncomplete ? "Incomplete" : "Success";
        try
        {
            using var connection = OpenRecordConnection();
            using var command = Timeouts.NewCommand(connection);
            var now = DateTime.UtcNow;
            DeploymentHistory.Finish(command, _product.Platform, id, outcome, audit?.Count(r => DeploymentHistory.ExecutedActions.Contains(r.Action)),
                now, DeploymentRecord.PackageHash?.Invoke(true), ResumedRunIdForThisTarget());
            // The row is finished by now: a prune that fails (no DELETE on the table) says that, not that the row stays Started.
            try { DeploymentHistory.Prune(command, _product.Platform, DeploymentRecord.Product, DeploymentRecord.RetentionDays, now); }
            catch (DbException e) { RecordWarning("pruned", e); }
            catch (InvalidOperationException e) { RecordWarning("pruned", e); }
            catch (TimeoutException e) { RecordWarning("pruned", e); }
        }
        catch (DbException e) { RecordWarning("finished", e); }
        catch (RunFailedException e) { RecordWarning("finished", e); }
        catch (InvalidOperationException e) { RecordWarning("finished", e); }
        catch (TimeoutException e) { RecordWarning("finished", e); }
    }

    private string DeployLockKey => DeployLock.Key(_product.Name, _template.Name, _schemaName);

    // Names the run that holds the lock from the deployment record, where there is one; a record that cannot be read leaves it unnamed.
    private string DeployLockHolder(IDbCommand command)
    {
        try
        {
            return DeploymentHistory.RunningHolder(command, _product.Platform, _product.Name, _template.Name, _schemaName);
        }
        catch (DbException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    // Which session holds the lock, so a user whose earlier deploy was stopped mid-wait can end the session it left behind.
    private string DeployLockHolderSession(IDbCommand command, IReadOnlyCollection<long> notThese = null)
    {
        try
        {
            return DeployLock.HolderSession(command, _product.Platform, DeployLockKey, notThese);
        }
        catch (DbException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private readonly List<(IDbCommand Command, IDisposable Tracked)> _workSessions = [];

    // PostgreSQL: a working session of this deploy holds the work lock while it works, so one left running after the
    // deploy is killed keeps the next deploy out until its statement ends (DeployLock.JoinWork); and it is ended if the
    // deploy is stopped.
    private void JoinDeployWork(IDbCommand command)
    {
        if (command == null || _whatIfOnly || _product.Platform.GetBasePlatform() is not (Platform.PostgreSQL or Platform.SqlServer)) return;
        DeployLock.JoinWork(command, _product.Platform, DeployLockKey);
        _workSessions.Add((command, LiveDeploySessions.Track(command.Connection)));
        RecordOwnSession(command);
    }

    // The server session of each of this deploy's working sessions, by connection: a main session that takes the deploy lock
    // back tells these from another deploy's. A working session that reopens records its new session in place of the old.
    private readonly Dictionary<IDbConnection, long> _ownSessionIds = new(ReferenceEqualityComparer.Instance);

    private void RecordOwnSession(IDbCommand command)
    {
        var id = DeployLock.SessionId(command, _product.Platform);
        lock (_ownSessionIds) _ownSessionIds[command.Connection] = id;
    }

    internal IReadOnlyCollection<long> OwnSessionIds()
    {
        lock (_ownSessionIds) return _ownSessionIds.Values.ToList();
    }

    // Before the sessions go back to the pool, where a lock held on one would outlive this deploy. One that cannot be released
    // is not returned to the pool at all.
    private void LeaveDeployWork()
    {
        foreach (var (command, tracked) in _workSessions)
        {
            tracked?.Dispose();
            try
            {
                DeployLock.LeaveWork(command, _product.Platform, DeployLockKey);
            }
            catch (DbException) { DropFromPool(command.Connection); }
            catch (InvalidOperationException) { DropFromPool(command.Connection); }
        }
        _workSessions.Clear();
        lock (_ownSessionIds) _ownSessionIds.Clear();
    }

    // A session whose work lock could not be released is not handed back to the pool, where it would keep the lock.
    private static void DropFromPool(IDbConnection connection)
    {
        if (connection is Npgsql.NpgsqlConnection npgsql) Npgsql.NpgsqlConnection.ClearPool(npgsql);
        else if (connection is Microsoft.Data.SqlClient.SqlConnection sql) Microsoft.Data.SqlClient.SqlConnection.ClearPool(sql);
    }

    // A session that could not release it is not handed back to the pool, where it would keep every other deploy from putting
    // back what a stopped run set aside. A connection already gone took the lock with it.
    private void ReleaseRebuildSetAsideLock(IDbCommand tableCommand)
    {
        if (tableCommand is not { Connection: { State: ConnectionState.Open } connection }) return;
        try
        {
            RebuildSetAsideLock.Release(tableCommand, _product.Platform);
        }
        catch (DbException) { DropFromPool(connection); }
        catch (InvalidOperationException) { DropFromPool(connection); }
    }

    // Released before the connection is pooled, so the next unit that borrows it does not inherit it. A connection already gone
    // took the lock with it.
    private void ReleaseDeployLock(IDbCommand command)
    {
        try
        {
            DeployLock.Release(command, _product.Platform, DeployLockKey);
        }
        // A failed release must not replace the error that ended the unit (an aborted PostgreSQL transaction refuses every
        // statement); the lock ends with the session in any case, so it is reported and left.
        catch (DbException e) { WarnLockNotReleased(command, e); }
        catch (InvalidOperationException e) { WarnLockNotReleased(command, e); }
    }

    private void WarnLockNotReleased(IDbCommand command, Exception e)
    {
        if (command.Connection?.State != ConnectionState.Open) return; // the session, and its lock, are gone
        lock (_lockObject) _progressLog.Warn($"{LogPrefix} The deploy lock could not be released explicitly ({e.Message}); it is released when this connection's session ends, at the latest when SchemaQuench exits.");
    }

    private void ExecuteUnit()
    {
        SafeProgressLog("Begin Quench");
        // #576: the previous run's debug files for this target go, so only the current failure's are there.
        ResolvedSqlArtifactWriter.DeleteOwned(ResolveArtifactDirectory(), o =>
            o.Product == _product.Name && o.Server == _server && o.Database == _databaseName
            && o.Schema == (_schemaName ?? "") && o.Run != ResolvedSqlArtifactWriter.RunId);

        // Schema templates clone their script collections per iteration so {{SchemaName}}-substituted
        // batches don't pollute sibling iterations of the same template that share the in-memory
        // Template instance. Regular templates point straight at _template's collections (no clone) —
        // preserves today's behavior bit-for-bit on the regular-template path.
        PrepareIterationContent();

        try
        {
            using var connection = GetConnection();
            using var mainCommand = CheckServerErrors(Timeouts.NewCommand(connection));
            // Ended if the deploy is stopped, so its session does not go on holding the deploy lock (Program's cancel handler).
            using var tracked = LiveDeploySessions.Track(connection);
            var command = _driftHelperDatabase == null ? mainCommand : new HelperQualifyingCommand(mainCommand, _driftHelperDatabase);
            ConnectedAs = SessionLogin.Read(mainCommand, _product.Platform, _server, m => _progressLog.Warn(m));

            // SkipIfReadOnly: the target still resolved and counted toward RequireAtLeastOneTarget,
            // so the template validates normally — it just does not apply here. A read-only target
            // (Availability Group secondary, hot standby, replica) cannot take DDL, and skipping is
            // the intended outcome rather than a failure. Checked before the extra connections are
            // opened so a skipped unit costs one connection, not four.
            if ((_template.SkipIfReadOnly || IsDrift) && ReadOnlyTargetDetector.IsReadOnly(command, _product.Platform))
            {
                // Skipping would read as "no drift".
                if (IsDrift)
                    throw new RunFailedException($"[{_server}].[{_databaseName}] is read-only: drift cannot be checked on a read-only target in this version.");
                _progressLog.Info($"[{_server}].[{_databaseName}] is read-only; skipping template '{_template.Name}' (SkipIfReadOnly)");
                QuenchSuccessful = true;
                WasSkipped = true;
                return;
            }

            // SQL Server and PostgreSQL use multiple connections for parallel operations
            IDbConnection tableConnection = null;
            IDbCommand tableCommand = null;
            IDbConnection objectsConnection = null;
            IDbCommand objectsCommand = null;
            IDbConnection silentConnection = null;
            IDbCommand silentCommand = null;
            QuenchLanes lanes = null;
            var deployLockHeld = false;

            try
            {
                // One deploy of this product, template and schema per database at a time; a preview changes nothing and takes none.
                if (!_whatIfOnly)
                {
                    if (!DeployLock.TryAcquire(mainCommand, _product.Platform, DeployLockKey))
                        throw new DeployLockedException(DeployLock.RefusalMessage(_databaseName, _product.Name, _template.Name, _schemaName, DeployLockHolder(mainCommand), DeployLockHolderSession(mainCommand)));
                    deployLockHeld = true;
                    _deployLockCommand = mainCommand;
                    MainSessionId = DeployLock.SessionId(mainCommand, _product.Platform);
                }

                // Read once the lock is held: a run that is not resuming starts its checkpoint fresh by deleting the file, and
                // a deploy the lock refuses must not delete the checkpoint of the one that holds it.
                var checkpointSummary = _checkpointing.GetDatabaseCheckpointSummary(DbScope) ?? DatabaseCheckpointSummary.Empty;
                _resumedFromCheckpoint = checkpointSummary.HasAnyCompleted;
                if (checkpointSummary.HasAnyCompleted)
                    SafeProgressLog($"  Resuming from checkpoint (Completed Steps: {checkpointSummary.CompletedSteps}, Completed Scripts: {checkpointSummary.TotalCompletedScripts})");

                // Opened inside the try, so the finally closes whatever opened before one that failed.
                if (_driftHelperDatabase != null)
                {
                    if (string.Equals(_driftHelperDatabase, _databaseName, StringComparison.OrdinalIgnoreCase)
                        && (_driftHelperDatabase == _databaseName || MySqlGrants.LowerCaseTableNames(mainCommand) > 0))
                        throw new RunFailedException($"Target:DriftHelperDatabase is the target itself ({_databaseName}); name a separate database, so the target is left untouched.");
                    try
                    {
                        _driftHelperConnection = GetConnection(ignoreInfoMessages: true, database: _driftHelperDatabase);
                    }
                    catch (DbException e)
                    {
                        throw HelperDatabaseUnusable(e);
                    }
                    catch (RunFailedException e)
                    {
                        throw HelperDatabaseUnusable(e);
                    }
                    _driftKindleCommand = Timeouts.NewCommand(_driftHelperConnection);
                }

                if (_driftInTransaction)
                {
                    var sqlServer = _product.Platform.GetBasePlatform() == Platform.SqlServer;
                    _driftTransaction = new DriftTransaction(connection, savepointEachStatement: !sqlServer);
                    _driftTransaction.Control(DriftTransaction.BeginStatement(sqlServer));
                    (command, tableCommand, objectsCommand, silentCommand) = DriftLanes(connection, mainCommand, sqlServer);
                }
                else if (_product.Platform.GetBasePlatform() != Platform.MySQL)
                {
                    tableConnection = GetConnection();
                    tableCommand = CheckServerErrors(Timeouts.NewCommand(tableConnection));
                    objectsConnection = GetConnection(fireInfoMessageEventOnUserErrors: false);
                    objectsCommand = Timeouts.NewCommand(objectsConnection);
                    silentConnection = GetConnection(ignoreInfoMessages: true);
                    silentCommand = Timeouts.NewCommand(silentConnection);
                    if (deployLockHeld)
                    {
                        JoinDeployWork(tableCommand);
                        JoinDeployWork(objectsCommand);
                        JoinDeployWork(silentCommand);
                    }
                }

                // Schema-template existence check: run before slot 1 (kindling) so a missing
                // schema fails fast with a clear error before any DDL is attempted. MySQL schema
                // templates are rejected at load time (no namespace-inside-database concept);
                // the empty-schemaName guard handles MySQL and regular templates both.
                // Skip-missing short-circuit: when an override-sourced iteration's schema is
                // missing and CreateIfMissing is false, EnsureSchemaExists logs the skip and
                // returns MissingSkipped. Mark the unit successful and bail — the dispatcher
                // records a benign skip rather than running deployment work against a
                // non-existent target.
                if (EnsureSchemaExists(command) == SchemaPresence.MissingSkipped)
                {
                    QuenchSuccessful = true;
                    WasSkipped = true;
                    return;
                }

                var effectiveTableCmd = tableCommand ?? command;
                var effectiveObjectsCmd = objectsCommand ?? command;
                var effectiveSilentCmd = silentCommand ?? command;
                // The table work is what writes the audit; a run that updates no tables (the datafix profile) need not have
                // rights on SchemaSmith's own tables, so it neither reads them nor records the expression map.
                // A drift check deletes nothing (its transaction is rolled back): rows an earlier session left under this
                // session's id are passed over by the watermark instead.
                if (ChangeAudit != null && AuditIsRead)
                {
                    _auditWatermark = ChangeAuditReader.Watermark(_product.Platform, effectiveTableCmd);
                    if (!IsDrift) ChangeAuditReader.DiscardStale(_product.Platform, effectiveTableCmd);
                }

                // Detect the target version ONCE, up front (the connection is open) and BEFORE folder gates,
                // since a folder ShouldApplyExpression may reference the version tokens (A1). One unified
                // detection for all engines: ServerComparable is set on all four; CompatibilityLevel is
                // SQL-Server-only. For SQL Server this also enforces the compat floor and selects the model-
                // ingest encoding (compat >= 130 -> JSON/OPENJSON, below -> XML) and bakes the major version
                // into SchemaSmith.fn_ServerMajorVersion at kindle time.
                using (var versionCmdRaw = CheckServerErrors(Timeouts.NewCommand(connection)))
                {
                    var versionCmd = _driftTransaction is { SavepointEachStatement: true } ? new DriftLaneCommand(versionCmdRaw, _driftTransaction) : versionCmdRaw;
                    var versionInfo = TargetVersionDetector.Detect(versionCmd, _product.Platform, _databaseName);
                    // Captured for every engine (CompatibilityLevel is null => 0 on non-SQL-Server). SQL Server's
                    // JSON data delivery gates on compat < 130 (B1 slice 2); the policy governs that and the
                    // MySQL < 8.0 data-delivery gate. Resolved up front so both the deliver and WhatIf contexts
                    // below see them regardless of the per-engine switch.
                    _sqlServerCompatibilityLevel = versionInfo.CompatibilityLevel ?? 0;
                    Engine = Reporting.TargetEngine.From(versionInfo, ReadServerFacts(versionCmd));
                    _unsupportedFeaturePolicy = ProductQuench.ResolveUnsupportedFeaturePolicy(FactoryContainer.ResolveOrCreate<IConfigurationRoot>());
                    _skipUnchangedObjects = !string.Equals(FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.SkipUnchangedObjects], "false", StringComparison.OrdinalIgnoreCase);
                    switch (_product.Platform.GetBasePlatform())
                    {
                        case Platform.PostgreSQL:
                            _postgreSqlServerVersionNum = versionInfo.ServerComparable;
                            break;
                        // MySQL/MariaDb: the version drives the data-delivery version-adaptive JSON-array shred
                        // (JSON_TABLE on MySQL 8.0+/MariaDB 10.6+, a recursive CTE on MariaDB 10.2-10.5, gated
                        // manual scripts below MySQL 8.0); the policy governs the below-floor gate.
                        case Platform.MySQL:
                            _mySqlServerVersionNum = versionInfo.ServerComparable;
                            break;
                        // A run without kindling that checks the helpers still needs the version and encoding: they decide which
                        // helpers it expects, and which payload the table helpers it calls are given.
                        case Platform.SqlServer when !_suppressKindling || VerifiesHelpersWithoutKindling:
                            SafeProgressLog($"  detected SQL Server version {VersionHelper.DisplayVersion(versionInfo)}" +
                                            (versionInfo.CompatibilityLevel is { } lvl ? $" (compatibility level {lvl})" : ""));
                            PreFlightVersionGuard.CheckOrThrow(versionInfo, _server, _databaseName);
                            _sqlServerMajorVersion = versionInfo.ServerComparable;
                            var compatEncodingOverride = FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.CompatEncoding];
                            _ingestEncoding = CompatEncoding.Select(compatEncodingOverride, versionInfo.CompatibilityLevel, versionInfo.ServerComparable);
                            // Say which encoding was chosen and whether a setting forced it. SchemaTongs
                            // names the encoding per object as it extracts; the deploy side resolved it
                            // silently, so an operator who set Target:CompatEncoding had no confirmation it
                            // took effect -- and the encoding determines which helper set gets kindled.
                            if (CompatEncoding.IsUnrecognized(compatEncodingOverride))
                                SafeProgressLogWarn($"  {SettingsKeys.CompatEncoding} is '{compatEncodingOverride}', not auto, legacy or modern, and is ignored.");
                            SafeProgressLog($"  model ingest encoding: {_ingestEncoding}" +
                                            CompatEncoding.HowChosen(SettingsKeys.CompatEncoding, compatEncodingOverride));
                            break;
                    }

                    // A1: expose the detected version as {{ServerMajorVersion}} / {{CompatibilityLevel}} script
                    // tokens. Built BEFORE folder gating (folder ShouldApplyExpressions may reference them);
                    // applied to script bodies + model payloads AFTER (a gated-off folder rebuilds the slot lists).
                    PrepareVersionScriptTokens(versionInfo.ServerComparable, versionInfo.CompatibilityLevel);
                }

                // Folder-level ShouldApplyExpression (#260): drop gated-off folders' scripts from
                // this iteration before any slot runs. Evaluated per target; read-only under WhatIf.
                ApplyFolderGates(command);
                ApplyVersionScriptTokens();
                DeclareNamesAsPostgreSqlStoresThem();
                RefuseDuplicateDeclarations(command, "Nothing in this database was changed.");
                RefuseTriggersThisServerLoses(command);
                RefuseRunOnceScriptsOneRecordCannotTellApart(command);
                if (_product.Platform.GetBasePlatform() == Platform.SqlServer) WarnOfNamesTheCodePageChanges(command);

                lanes = new QuenchLanes(command, effectiveTableCmd, effectiveObjectsCmd, effectiveSilentCmd);
                RunQuenchSteps(lanes);
            }
            finally
            {
                _statusMonitor?.Dispose();
                _statusMonitor = null;
                // The drain reads rows and logs them; whatever fails there, the locks below are released and the
                // connections closed.
                try
                {
                    // A unit refused before its first step may be on a database without the helpers yet.
                    if (AuditIsRead && !_helpersRefused && (lanes != null || ChangeAuditReader.IsInstalled(_product.Platform, tableCommand ?? command)))
                        DrainChangeAudit(tableCommand ?? command);
                }
                finally
                {
                    // After the audit is read: its rows are in the transaction too.
                    if (_driftTransaction != null) RollBackDrift();
                    // MySQL parses the table JSON into session-scoped temp tables that every table step
                    // consumes, so the drop belongs AFTER the last consumer -- foreign keys -- not between
                    // two of them. It used to run right after the index quench, which meant ForeignKeys
                    // found the tables gone and re-parsed the whole payload: measured as a second
                    // `CALL SchemaSmith_ParseTableJson` costing ~2.4s on an 11-table demo package, to feed a
                    // ForeignKeyQuench that then took 3ms. Cleaning up here instead is also the stronger
                    // guarantee -- it runs exactly once per work unit, on the exception path too, so a
                    // pooled connection can never carry one unit's model into the next.
                    if (_product.Platform.GetBasePlatform() == Platform.MySQL)
                        CleanupMySqlTempTables(command);
                    // The foreign-key pass releases it; a unit that ended before that pass must not leave it on a pooled session.
                    if (!_whatIfOnly && (tableConnection != null || _product.Platform.GetBasePlatform() == Platform.MySQL)) ReleaseRebuildSetAsideLock(tableCommand ?? command);
                    LeaveDeployWork();
                    if (deployLockHeld) ReleaseDeployLock(mainCommand);
                    connection.Close();
                    _driftHelperConnection?.Dispose();
                    tableConnection?.Dispose();
                    objectsConnection?.Dispose();
                    silentConnection?.Dispose();
                    lanes?.DeliveryConnection?.Dispose();
                }
            }

            if (IsDrift && _auditUnread)
                throw new RunFailedException("The change audit could not be read, so whether this target drifted is unknown. " + _auditRemedy);
            // What a preview would change, refuse or downgrade is read from the audit, so one that cannot read it says nothing.
            if (IsWhatIf && _auditUnread)
                throw new RunFailedException("The change audit could not be read, so this preview cannot say what the deploy would change, refuse or "
                                             + "downgrade. " + _auditRemedy);
            // A deploy's downgrades are read from the audit, so one that cannot read it is not known to be complete.
            if (_auditUnread)
            {
                lock (_lockObject) _progressLog.Warn($"{LogPrefix} The change audit could not be read, so whether a feature this target lacks was downgraded is unknown. {_auditRemedy}");
                ChangeAudit?.Record("change audit", _databaseName, "notChecked", target: AuditTarget);
            }

            // A preview lists everything first and then fails the target for what the deploy would refuse whatever the rows hold,
            // so a WhatIf run is a CI gate that changes nothing. A drift check counts the change instead.
            if (!IsDrift && ChangeAudit?.Snapshot().Where(r => r.Target == AuditTarget).ToList() is { } previewed && WouldRefuseException.Of(previewed) is { } refusals)
                throw refusals;

            SafeProgressLog(IsDrift ? "Successfully Checked for Drift" : IsWhatIf ? "Successfully Previewed" : "Successfully Quenched");
            QuenchSuccessful = true;
        }
        catch (Exception e)
        {
            // A target-server drop mid-deploy (restart / crash / OOM) surfaces here as a raw
            // provider disconnect (e.g. SocketException) that is indistinguishable from a schema
            // error without classification. Lead with a purpose-built message; the full stack is
            // preserved in the error log. Initial-connect failures are handled earlier by the
            // pre-flight connection test, so at this point a lost connection is a mid-run drop.
            RecordDestructiveFromRefusal(e);
            var refusedChanges = ChangeAudit?.Snapshot().Where(r => r.Action == DestructiveLog.Action && r.Mode == "refused" && r.Target == AuditTarget).ToList();
            if (refusedChanges is { Count: > 0 })
            {
                var refusal = "Destructive change refused (DestructiveChangePolicy is fail): " + string.Join("; ", refusedChanges.Select(DestructiveLog.Describe))
                              + ". Nothing in this step was dropped or altered; tables and columns already added or renamed stay. Name each one in AcceptDestructive to proceed, "
                              + DestructiveLog.OtherWaysOut(refusedChanges);
                _errorLog.Error(refusal, e);
                SafeProgressLogError(refusal);
                LastFailure = FailureCtx.ToRecord(refusal, null, "destructive");
                LogTargetFailed();
                return;
            }
            // A user script's error arrives wrapped, one per script; the first failure is the one the run reports.
            if (e is ScriptQuenchException { Failures.Count: > 0 } wrapped && TimeoutKind(wrapped.Failures[0].Exception) is { } scriptTimeoutKind)
            {
                var script = wrapped.Failures[0];
                var extra = wrapped.Failures.Count > 1 ? $" (+{wrapped.Failures.Count - 1} more)" : "";
                var reason = $"Unable to quench '{script.LogPath}': {UnretriedTimeoutMessage(scriptTimeoutKind, "the script")}{extra}";
                _errorLog.Error($"{LogPrefix} {reason}", script.Exception);
                // The one line the user reads for it; the engine's own text is in the error log.
                SafeProgressLogError(reason);
                // The record names the script by its path in the package, as the summary's other records do.
                LastFailure = FailureCtx.ToRecord($"Unable to quench '{GetPackageScriptPath(script.LogPath)}': {UnretriedTimeoutMessage(scriptTimeoutKind, "the script")}{extra}",
                    string.IsNullOrWhiteSpace(script.ArtifactPath) ? null : script.ArtifactPath, scriptTimeoutKind);
                LogTargetFailed();
                return;
            }
            // Data delivery is not retried either; its aggregate carries the first failed table's own error.
            if (FindInChain<Schema.Delivery.DataDeliveryFailedException>(e) is { InnerException: { } deliveryRoot } delivery
                && TimeoutKind(deliveryRoot) is { } deliveryTimeoutKind)
            {
                var reason = $"{delivery.Message}: {UnretriedTimeoutMessage(deliveryTimeoutKind, "data delivery")}";
                _errorLog.Error($"{LogPrefix} {reason}", deliveryRoot);
                // The engine's own text is already on the "Error delivering" line above it.
                SafeProgressLogError(reason);
                LastFailure = FailureCtx.ToRecord(reason, _dataDeliveryArtifact, deliveryTimeoutKind);
                LogTargetFailed();
                return;
            }
            var timeoutKind = TimeoutKind(e);
            if (timeoutKind != null)
            {
                var reason = TimeoutFailureMessage(timeoutKind);
                var stopped = $"{LogPrefix} {reason}";
                _errorLog.Error(stopped, e);
                SafeProgressLogError(reason);
                SafeProgressLogError($"  {e.Message}");
                LastFailure = FailureCtx.ToRecord(stopped, string.IsNullOrWhiteSpace(_debugFileLocation) ? null : _debugFileLocation, timeoutKind);
                LogTargetFailed();
                return;
            }

            // Ahead of the lost-connection check, which reads the message: a lock message quotes the failed script's error, and
            // a session ended under the deploy reads as a lost connection.
            if (e is DeployLockedException locked)
            {
                _errorLog.Error($"{LogPrefix} {locked.Message}");
                SafeProgressLogError(locked.Message);
                LastFailure = FailureCtx.ToRecord(locked.Message, null, "deployLocked");
                LogTargetFailed();
                return;
            }

            if (ConnectionLostClassifier.IsConnectionLost(e))
            {
                var phase = _template?.Name is { } tn ? $"Template:{tn}" : null;
                var lost = ConnectionLostMessage.Build(_server, phase);
                _errorLog.Error($"Lost connection during {phase ?? "deployment"}", e);
                SafeProgressLogError(lost);
                LastFailure = FailureCtx.ToRecord(lost, null);
                LogTargetFailed();
                return;
            }

            // With kindling off the helpers must already be there; the engine's own "invalid object" says nothing about why.
            if (_suppressKindling && !IsDrift && MissingHelper(e) is { } missing)
            {
                var reason = $"KindleTheForge is false, but {_databaseName} has never been kindled ({missing.Message.Trim()}). A deploy runs on "
                             + "SchemaSmith's helpers, and kindling is what installs them: deploy to this database once with KindleTheForge on.";
                _errorLog.Error($"{LogPrefix} {reason}", e);
                SafeProgressLogError(reason);
                LastFailure = FailureCtx.ToRecord(reason, null);
                LogTargetFailed();
                return;
            }

            SafeProgressLogError($"FAILED to quench:\r\n{e.Message}");
            if (!string.IsNullOrWhiteSpace(_debugFileLocation))
                SafeProgressLogError($"Resolved SQL written to: {_debugFileLocation}");
            else if (!DebugSql.Enabled && e is not ScriptQuenchException && !_debugSqlHintLogged)
                SafeProgressLogError(DebugSql.HowToGetIt(ResolveArtifactDirectory()));

            // #338 refinement: for a user-script failure, surface the specific per-script error +
            // artifact on the roll-up's Error:/Debug SQL: lines (parity with mechanical failures)
            // instead of the generic "Unable to quench all scripts" wrapper + n/a.
            if (e is ScriptQuenchException { Failures.Count: > 0 } scriptFailure)
            {
                var first = scriptFailure.Failures[0];
                var extra = scriptFailure.Failures.Count > 1 ? $" (+{scriptFailure.Failures.Count - 1} more)" : "";
                LastFailure = FailureCtx.ToRecord($"Unable to quench '{GetPackageScriptPath(first.LogPath)}': {first.Error}{extra}",
                    string.IsNullOrWhiteSpace(first.ArtifactPath) ? null : first.ArtifactPath);
            }
            else
            {
                LastFailure = FailureCtx.ToRecord(e.Message,
                    string.IsNullOrWhiteSpace(_debugFileLocation) ? _dataDeliveryArtifact : _debugFileLocation,
                    e is WouldRefuseException { Destructive: true } ? "destructive" : "other");
            }
            // Terse greppable scope marker; the error text is on the inline "FAILED to quench" line
            // above and in the end-of-run roll-up, so it is not restated here (avoids duplicating
            // error content into the progress stream, which exact-count log assertions rely on).
            LogTargetFailed();
        }
    }

    // After the line that says why the target failed, so the first ERROR is still its cause.
    private void LogTargetFailed()
    {
        ReportOutstandingRefusals();
        SafeProgressLogError($"*** FAILED [Template:{_template?.Name}] ***");
    }

    // H3: PostgreSQL's ModifiedTableQuench is one transaction, so a destructive-change refusal rolls back the audit rows it
    // wrote; the gate sends them in the exception's HINT instead (Npgsql redacts DETAIL), as JSON after a marker.
    private const string DestructiveDetailMarker = "SchemaSmith.Destructive:";

    private void RecordDestructiveFromRefusal(Exception e)
    {
        if (ChangeAudit == null) return;
        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is not PostgresException { Hint: { } detail } || !detail.StartsWith(DestructiveDetailMarker, StringComparison.Ordinal)) continue;
            var rows = JArray.Parse(detail[DestructiveDetailMarker.Length..]).Select(row => new ChangeAuditRow((string)row["kind"], (string)row["name"],
                DestructiveLog.Action, (string)row["mode"], Detail: (string)row["detail"], EstimatedRows: (long?)row["rows"])).ToList();
            foreach (var row in DestructiveLog.OfOneStep(rows)) ChangeAudit.Record(row, AuditTarget);
            return;
        }
    }

    // H2: a timeout that ends a unit names the setting that set it, the step it stopped, and what to do.
    private static string TimeoutKind(Exception e) =>
        e == null ? null : DeadlockClassifier.IsLockTimeout(e) ? "lockTimeout" : DeadlockClassifier.IsCommandTimeout(e) ? "commandTimeout" : null;

    private static T FindInChain<T>(Exception e) where T : Exception
    {
        for (var current = e; current != null; current = current.InnerException)
            if (current is T found) return found;
        return null;
    }

    // A user script and data delivery are not retried, so they report no attempt count, and each is its own step.
    // A drift check changes nothing of the user's and has nothing to resume, so it is simply run again.
    private string RunAgain => IsDrift ? "re-run the drift check" : "re-run with --ResumeQuench";

    private string UnretriedTimeoutMessage(string kind, string what)
    {
        if (kind == "commandTimeout")
            return $"stopped a command that ran longer than {Timeouts.CommandTimeoutSeconds} s (Target:CommandTimeoutSeconds). "
                   + $"Raise the setting (0 = no limit) and {RunAgain}.";
        var after = Timeouts.LockTimeoutSeconds is { } seconds ? $" after {seconds} s (Target:LockTimeoutSeconds)" : "";
        return $"gave up waiting for a lock{after}. Another session holds a lock on what {what} changes, and {what} is "
               + $"not retried; {RunAgain} when it is free.";
    }

    private string TimeoutFailureMessage(string kind)
    {
        var step = string.IsNullOrEmpty(_currentStep) ? "" : $" in step {_currentStep}";
        if (kind == "commandTimeout")
            return $"stopped a command that ran longer than {Timeouts.CommandTimeoutSeconds} s (Target:CommandTimeoutSeconds){step}. "
                   + $"Raise the setting (0 = no limit) and {RunAgain}.";
        var after = Timeouts.LockTimeoutSeconds is { } seconds ? $" after {seconds} s (Target:LockTimeoutSeconds)" : "";
        var held = IsDrift ? "a SchemaSmith object this check reads or kindles" : "the object being changed";
        return $"gave up waiting for a lock{after}{step}, after {_lastAttempts} {(_lastAttempts == 1 ? "attempt" : "attempts")}. "
               + $"Another session holds a lock on {held}; {RunAgain} when it is free.";
    }

    #region Per-Iteration Content (Schema Templates)

    /// <summary>
    /// Populates the per-iteration script collections and validation-script strings.
    /// <para>
    /// For <b>regular templates</b>: every script collection is cloned, with no
    /// substitution, so each database the template fans out to has its own
    /// <c>HasBeenQuenched</c> state and its own query-token values (#475).
    /// </para>
    /// <para>
    /// For <b>schema templates</b>: every script collection is deep-cloned so that
    /// the per-iteration <c>{{SchemaName}}</c> substitution applied below cannot
    /// pollute sibling iterations that share the same in-memory <see cref="Template"/>.
    /// <c>{{SchemaName}}</c> is then substituted into every batch of every cloned
    /// script and into the <see cref="Template.BaselineValidationScript"/> /
    /// <see cref="Template.VersionStampScript"/> strings. Iteration-scoped query
    /// tokens are NOT resolved here — they need a live connection and run inside
    /// <see cref="ResolveAndApplyQueryTokens"/>.
    /// </para>
    /// </summary>
    internal void PrepareIterationContent()
    {
        if (string.IsNullOrEmpty(_schemaName))
        {
            // Regular templates copy too: each database a template fans out to runs every script, with
            // its own query-token values (#475). Nothing to substitute here.
            var own = IterationCopier([]);
            _iteration.SetupScripts = own(_template.SetupScripts);
            _iteration.BeforeScripts = own(_template.BeforeScripts);
            _iteration.ObjectScripts = own(_template.ObjectScripts);
            _iteration.AfterTablesObjectScripts = own(_template.AfterTablesObjectScripts);
            _iteration.BetweenTablesAndKeysScripts = own(_template.BetweenTablesAndKeysScripts);
            _iteration.AfterTableScripts = own(_template.AfterTableScripts);
            _iteration.TableDataScripts = own(_template.TableDataScripts);
            _iteration.AfterScripts = own(_template.AfterScripts);
            _iteration.BaselineValidationScript = _template.BaselineValidationScript;
            _iteration.VersionStampScript = _template.VersionStampScript;
            // _iteration.TableSchema / _iteration.MaterializedViewSchema deliberately left null —
            // the IterationTableSchema / IterationMaterializedViewSchema properties fall back to
            // _template.<field>, so regular templates and bypass-Execute test entry points both
            // observe the existing string verbatim.
            return;
        }

        // Schema-template iteration: deep-clone every script collection so {{SchemaName}}
        // substitution (and later, query-token substitution) operates on this iteration's
        // own copies and never mutates the shared Template instance.
        var schemaNameTokens = new List<KeyValuePair<string, string>>
        {
            new("SchemaName", _schemaName)
        };

        var copy = IterationCopier(schemaNameTokens);
        _iteration.SetupScripts = copy(_template.SetupScripts);
        _iteration.BeforeScripts = copy(_template.BeforeScripts);
        _iteration.ObjectScripts = copy(_template.ObjectScripts);
        _iteration.AfterTablesObjectScripts = copy(_template.AfterTablesObjectScripts);
        _iteration.BetweenTablesAndKeysScripts = copy(_template.BetweenTablesAndKeysScripts);
        _iteration.AfterTableScripts = copy(_template.AfterTableScripts);
        _iteration.TableDataScripts = copy(_template.TableDataScripts);
        _iteration.AfterScripts = copy(_template.AfterScripts);

        _iteration.BaselineValidationScript = SqlScript.TokenReplace(
            _template.BaselineValidationScript ?? "", schemaNameTokens, _product.Platform);
        _iteration.VersionStampScript = SqlScript.TokenReplace(
            _template.VersionStampScript ?? "", schemaNameTokens, _product.Platform);

        // Engine-generated DDL (MissingTableAndColumnQuench, IndexOnlyQuench, MaterializedViewQuench)
        // consumes the serialized table-definition JSON literally. Slice 1's SchemaDefaultResolver
        // defaults schema-template tables / views to "{{SchemaName}}", which means the JSON carries
        // the token verbatim — substitute here so each iteration sees a fully-qualified DDL payload.
        //
        // EVERY MODEL PAYLOAD BELONGS IN THIS LIST -- it must stay in step with the version-token
        // block in ApplyVersionTokens, which already covers all seven. A payload resolved to the
        // token and never substituted is WORSE than one never resolved: instead of a null Schema
        // that each quench COALESCEs to the platform default, the engine is handed the literal
        // "{{SchemaName}}" as a schema name. Domain types were missing here, which is exactly that,
        // and it went unnoticed because the five neighbours were right.
        _iteration.TableSchema = (_template.TableSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.MaterializedViewSchema = (_template.MaterializedViewSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.IndexedViewSchema = (_template.IndexedViewSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.EventSchema = (_template.EventSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.DomainTypeSchema = (_template.DomainTypeSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.EnumTypeSchema = (_template.EnumTypeSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
        _iteration.SequenceSchema = (_template.SequenceSchema ?? "").Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
    }

    // This iteration's own copy of each template script, made once and shared by every slot list the script is in.
    // The Objects folders are also in AfterTablesObjectFolders, and the after-tables pass re-runs only what the first
    // pass did not apply -- copied per list, every object script ran twice.
    private static Func<List<SqlScript>, List<SqlScript>> IterationCopier(List<KeyValuePair<string, string>> tokens)
    {
        var copies = new Dictionary<SqlScript, SqlScript>();
        return source => source.Select(script =>
        {
            if (copies.TryGetValue(script, out var copy)) return copy;
            copy = script.Clone();
            copy.ReplaceQueryTokens(tokens);
            copies[script] = copy;
            return copy;
        }).ToList();
    }

    /// <summary>
    /// A1: build the per-target version script tokens from the detected version. Called in Phase B
    /// (post-connection) before folder gates run, since folder <c>ShouldApplyExpression</c>s may
    /// reference them. <paramref name="compatibilityLevel"/> is SQL-Server-only; off SQL Server it is
    /// null and <c>{{CompatibilityLevel}}</c> falls back to the server version so one expression shape
    /// stays portable across per-platform packages. Exposed internal for unit tests that bypass Execute.
    /// </summary>
    internal void PrepareVersionScriptTokens(int serverMajorVersion, int? compatibilityLevel)
    {
        _versionScriptTokens =
        [
            new("ServerMajorVersion", serverMajorVersion.ToString(CultureInfo.InvariantCulture)),
            new("CompatibilityLevel", (compatibilityLevel ?? serverMajorVersion).ToString(CultureInfo.InvariantCulture)),
        ];
    }

    /// <summary>
    /// A1: substitute the version script tokens into this iteration's script bodies and model payloads.
    /// Runs AFTER folder gating (a gated-off folder triggers RebuildIterationScripts, which reassigns the
    /// slot lists) so the substitution isn't wiped. Script bodies are cloned only when a batch actually
    /// contains a version token, so the tokenless common case keeps aliasing the shared SqlScript instances
    /// (preserving the regular-template cross-DB HasBeenQuenched dedup bit-for-bit).
    /// </summary>
    internal void ApplyVersionScriptTokens()
    {
        if (_versionScriptTokens == null || _versionScriptTokens.Count == 0) return;

        _iteration.SetupScripts = SubstituteVersionTokens(_iteration.SetupScripts);
        _iteration.BeforeScripts = SubstituteVersionTokens(_iteration.BeforeScripts);
        _iteration.ObjectScripts = SubstituteVersionTokens(_iteration.ObjectScripts);
        _iteration.AfterTablesObjectScripts = SubstituteVersionTokens(_iteration.AfterTablesObjectScripts);
        _iteration.BetweenTablesAndKeysScripts = SubstituteVersionTokens(_iteration.BetweenTablesAndKeysScripts);
        _iteration.AfterTableScripts = SubstituteVersionTokens(_iteration.AfterTableScripts);
        _iteration.TableDataScripts = SubstituteVersionTokens(_iteration.TableDataScripts);
        _iteration.AfterScripts = SubstituteVersionTokens(_iteration.AfterScripts);

        _iteration.BaselineValidationScript = SubstituteVersionTokens(_iteration.BaselineValidationScript ?? _template.BaselineValidationScript);
        _iteration.VersionStampScript = SubstituteVersionTokens(_iteration.VersionStampScript ?? _template.VersionStampScript);

        // Model payloads carry component-level ShouldApplyExpression / Default / CheckExpression.
        _iteration.TableSchema = SubstituteVersionTokens(IterationTableSchema);
        _iteration.IndexedViewSchema = SubstituteVersionTokens(IterationIndexedViewSchema);
        _iteration.MaterializedViewSchema = SubstituteVersionTokens(IterationMaterializedViewSchema);
        _iteration.EventSchema = SubstituteVersionTokens(IterationEventSchema);
        _iteration.DomainTypeSchema = SubstituteVersionTokens(IterationDomainTypeSchema);
        _iteration.EnumTypeSchema = SubstituteVersionTokens(IterationEnumTypeSchema);
        _iteration.SequenceSchema = SubstituteVersionTokens(IterationSequenceSchema);
    }

    // PostgreSQL cuts a name over 63 bytes with a notice only, so the next deploy did not find what the first one made.
    internal void DeclareNamesAsPostgreSqlStoresThem()
    {
        if (_product.Platform != Platform.PostgreSQL) return;
        var cut = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string Stored(string model) => PostgreSqlStoredNames.InModel(model, (declared, stored) => cut[declared] = stored);
        _iteration.TableSchema = Stored(IterationTableSchema);
        _iteration.MaterializedViewSchema = Stored(IterationMaterializedViewSchema);
        _iteration.DomainTypeSchema = Stored(IterationDomainTypeSchema);
        _iteration.EnumTypeSchema = Stored(IterationEnumTypeSchema);
        _iteration.SequenceSchema = Stored(IterationSequenceSchema);
        foreach (var (declared, stored) in cut)
            SafeProgressLog($"  PostgreSQL keeps the first {PostgreSqlStoredNames.MaxBytes} bytes of a name: '{declared}' is deployed as '{stored}'");
    }

    private List<SqlScript> SubstituteVersionTokens(List<SqlScript> scripts)
    {
        // The iteration's scripts are its own copies (IterationCopier), so substitute in place: a copy made here
        // per list would split a script that is in two slot lists.
        if (scripts == null || !scripts.Any(s => s.Batches.Any(ContainsVersionToken)))
            return scripts;
        foreach (var script in scripts)
            script.ReplaceQueryTokens(_versionScriptTokens);
        return scripts;
    }

    private string SubstituteVersionTokens(string payload) =>
        string.IsNullOrEmpty(payload) || !ContainsVersionToken(payload)
            ? payload
            : SqlScript.TokenReplace(payload, _versionScriptTokens, _product.Platform);

    private bool ContainsVersionToken(string text) =>
        !string.IsNullOrEmpty(text) &&
        _versionScriptTokens.Any(t => text.IndexOf($"{{{{{t.Key}}}}}", StringComparison.OrdinalIgnoreCase) >= 0);

    // Creating the schema is a change too, and comes before the version is read for the tokens a gate may use.
    private void RefuseDuplicateDeclarationsBeforeTheSchemaIsCreated(IDbCommand command)
    {
        if (DuplicateCandidates.Count == 0 && TablesOthersDeclareDifferently.Count == 0) return;
        var version = TargetVersionDetector.Detect(command, _product.Platform, _databaseName);
        PrepareVersionScriptTokens(version.ServerComparable, version.CompatibilityLevel);
        RefuseDuplicateDeclarations(command, "Nothing in this database was changed.");
    }

    private void RefuseTriggersThisServerLoses(IDbCommand command)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return;
        var pairs = DuplicateDeclarations.TriggersOneWillLose(command, _product.Platform, DetectedServerVersion, _iteration.AllScripts, s => GetPackageScriptPath(s.LogPath));
        if (pairs.Count == 0) return;
        throw new RunFailedException($"Template '{_template.Name}': {string.Join("; ", pairs)}. This {(_product.Platform == Platform.MySQL ? "MySQL server" : "MariaDB server (lower_case_table_names 1 or 2)")} "
                                     + "cannot hold both. Rename one. Nothing in this database was changed.");
    }

    private List<List<DeclaredObject>> _duplicateCandidates;

    // Of the kinds this run deploys: a datafix leaves the tables alone, and an index-only template has only their indexes.
    private List<List<DeclaredObject>> DuplicateCandidates => _duplicateCandidates ??= DuplicateDeclarations.Candidates(
        (_updateTables ? PackageDeclarations.InTables(_template) : [])
            .Where(d => !_template.IndexOnlyTableQuenches || PackageDeclarations.TableIndexKinds.Contains(d.Kind))
            .Concat(PackageDeclarations.OutsideTables(_template)), _product.Platform);

    // A gate may read what the deploy's first scripts create or change, so candidates with one are asked again before the
    // first step that works on declared objects.
    private bool DuplicatesMayDependOnTheFirstScripts => DuplicateCandidates.Concat(TablesOthersDeclareDifferently).Any(c => c.Any(d => d.Gates.Count > 0));

    private List<List<DeclaredObject>> _tablesOthersDeclareDifferently;

    private List<List<DeclaredObject>> TablesOthersDeclareDifferently => _tablesOthersDeclareDifferently ??=
        _updateTables ? TablesDeclaredDifferently.Candidates(_template, _schemaName, TemplatesSharingTheDatabase, _product.Platform, DropSettingOf) : [];

    private int DetectedServerVersion => int.Parse(_versionScriptTokens.First(t => t.Key == "ServerMajorVersion").Value, CultureInfo.InvariantCulture);

    private void RefuseDuplicateDeclarations(IDbCommand command, string whatChanged)
    {
        if (DuplicateCandidates.Count == 0 && TablesOthersDeclareDifferently.Count == 0) return;
        var version = DetectedServerVersion;
        var tables = DuplicateDeclarations.Messages(command, _product.Platform, version, TablesOthersDeclareDifferently, ResolveFolderGateExpression);
        if (tables.Count > 0)
            throw new RunFailedException($"Template '{_template.Name}' and another template of the product declare the same table differently in this database: "
                                         + $"{string.Join("; ", tables)}. Each would drop what only the other declares, or change back what both declare. Declare the table in one "
                                         + $"template, give both files the same definition, or make their ShouldApplyExpressions exclusive. {whatChanged}");
        var messages = DuplicateDeclarations.Messages(command, _product.Platform, version, DuplicateCandidates, ResolveFolderGateExpression);
        if (messages.Count == 0) return;
        throw new RunFailedException($"Template '{_template.Name}' declares an object more than once for this target: {string.Join("; ", messages)}. "
                                     + $"Declare each object once, or make their ShouldApplyExpressions exclusive. {whatChanged}");
    }

    /// <summary>
    /// Outcome of <see cref="EnsureSchemaExists(System.Data.IDbCommand)"/>. <see cref="Execute"/>
    /// short-circuits the iteration as a benign skip on <see cref="MissingSkipped"/>; every other
    /// value means "schema situation is fine, proceed with the iteration".
    /// </summary>
    private enum SchemaPresence
    {
        NotApplicable,  // regular template or MySQL — no schema iteration
        AlreadyExists,  // schema was already present on the target
        Provisioned,    // schema was created this run (override-provision or CreateSchemaIfMissing)
        MissingSkipped  // override-sourced, missing, CreateIfMissing:false — skip the iteration
    }

    /// <summary>
    /// Schema-template existence check (design §5.3 step 3). Called before slot 1 (kindling)
    /// on every schema-template iteration. For regular templates and MySQL, <see cref="_schemaName"/>
    /// is empty and this method returns immediately. For schema templates:
    /// <list type="bullet">
    ///   <item><description>Schema exists → return (no-op).</description></item>
    ///   <item><description>Schema missing + <c>CreateSchemaIfMissing: true</c> → emit
    ///   <c>CREATE SCHEMA</c> and proceed.</description></item>
    ///   <item><description>Schema missing + <c>CreateSchemaIfMissing: false</c> (default) →
    ///   throw with a clear error pointing at the three onboarding paths.</description></item>
    /// </list>
    /// Schema names are safe to interpolate directly: <see cref="SchemaDiscovery.Discover"/>
    /// already rejects any name containing bracket / quote / brace characters (slice-3 audit I6),
    /// so <c>[{_schemaName}]</c> / <c>"{_schemaName}"</c> interpolation cannot be injected.
    /// </summary>
    private SchemaPresence EnsureSchemaExists(IDbCommand command)
    {
        if (string.IsNullOrEmpty(_schemaName)) return SchemaPresence.NotApplicable;  // regular template or MySQL — no schema iteration

        if (SchemaExists(command))
            return SchemaPresence.AlreadyExists;

        // Override-sourced units honor the work-unit-level provisioning flag. CreateIfMissing: true
        // → provision via SchemaProvisioner (idempotent IF-NOT-EXISTS DDL). CreateIfMissing: false
        // (default) → SKIP the iteration silently with an info log: return MissingSkipped so Execute()
        // short-circuits cleanly and the dispatcher records a benign skip rather than treating an
        // explicitly-declared "deploy to this list if present" as a hard failure. Discovery-sourced
        // units bypass this branch and keep the strict CreateSchemaIfMissing contract below.
        if (SchemaFromOverride)
        {
            if (ProvisionSchemaIfMissing)
            {
                RefuseDuplicateDeclarationsBeforeTheSchemaIsCreated(command);
                ProvisionSchemaViaProvisioner(command);
                return SchemaPresence.Provisioned;
            }
            SafeProgressLog(
                $"  Schema '{_schemaName}' does not exist in database '{_databaseName}' and " +
                $"TemplateTargets CreateIfMissing is false — skipping this iteration.");
            return SchemaPresence.MissingSkipped;
        }

        if (!_template.CreateSchemaIfMissing)
            throw new Exception(
                $"Schema '{_schemaName}' does not exist in database '{_databaseName}'. " +
                "Onboarding options: (1) Set CreateSchemaIfMissing: true on the template " +
                "(accepts typo risk in discovery output). (2) Pre-create the schema manually. " +
                "(3) Call a Shared-template helper procedure (e.g., dbo.OnboardTenant) " +
                "that runs CREATE SCHEMA + INSERT atomically — see the TenantCRM demo.");

        RefuseDuplicateDeclarationsBeforeTheSchemaIsCreated(command);
        ProvisionSchemaViaProvisioner(command);
        return SchemaPresence.Provisioned;
    }

    /// <summary>
    /// Delegates idempotent CREATE SCHEMA DDL to <see cref="SchemaProvisioner"/>. Used by both
    /// the TemplateTargets override path (<c>SchemaFromOverride</c> + <c>ProvisionSchemaIfMissing</c>)
    /// and the legacy <c>Template.CreateSchemaIfMissing: true</c> path so both share one DDL surface
    /// and one WhatIf branch. Under WhatIf the DDL renders through the progress log without touching
    /// the database.
    /// </summary>
    private void ProvisionSchemaViaProvisioner(IDbCommand command)
    {
        command.Parameters.Clear();
        try
        {
            new SchemaProvisioner().EnsureSchemaExists(command, _schemaName, _product.Platform,
                IsWhatIf, SafeProgressLog);
            ChangeAudit?.Record("schema", _schemaName, IsWhatIf ? "wouldCreate" : "created", target: AuditTarget);
        }
        catch (Exception ex)
        {
            SafeProgressLogError(
                $"  CREATE SCHEMA failed for [{_schemaName}] (CreateIfMissing: true) " +
                $"— possible permission or race condition: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Returns true if <see cref="_schemaName"/> already exists on the target platform.
    /// Uses a parameter to pass the schema name so no string interpolation into the WHERE clause.
    /// </summary>
    private bool SchemaExists(IDbCommand command)
    {
        command.Parameters.Clear();
        command.CommandText = _product.Platform == Platform.SqlServer
            ? "SELECT COUNT(*) FROM sys.schemas WHERE name = @name"
            : "SELECT COUNT(*) FROM pg_namespace WHERE nspname = @name";
        var param = command.CreateParameter();
        param.ParameterName = "@name";
        param.Value = _product.Platform == Platform.PostgreSQL ? PostgreSqlStoredNames.Of(_schemaName) : _schemaName;
        param.DbType = DbType.String;
        command.Parameters.Add(param);
        var result = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        command.Parameters.Clear();
        return result > 0;
    }

    /// <summary>
    /// Resolves the template's <c>&lt;*Query*&gt;</c> tokens against the live silent command and
    /// applies the resolved values to every script in this iteration. <para>
    /// Query tokens are resolved into a per-iteration dictionary (NOT the shared
    /// <c>_template.QueryTokens</c>) and applied to this iteration's own cloned scripts, so each
    /// database a regular template fans out to gets its own values (#475).
    /// </para>
    /// <para>
    /// Schema templates additionally have iteration-scoped tokens
    /// (those whose body references <c>{{SchemaName}}</c> directly or transitively per
    /// <see cref="Template.IsIterationScoped"/>) having <c>{{SchemaName}}</c> substituted in
    /// their bodies first. The resolved per-iteration map is then applied to the cloned
    /// scripts owned by this iteration.
    /// </para>
    /// </summary>
    private void ResolveAndApplyQueryTokens(IDbCommand silentCmd)
    {
        if (_template.QueryTokens.Count == 0) return;

        var isSchemaIteration = !string.IsNullOrEmpty(_schemaName);
        SafeProgressLog(isSchemaIteration ? "  Resolving template query tokens (per-iteration)" : "  Resolving template query tokens");
        var tokenList = ResolveIterationQueryTokens(silentCmd, _ => true, useCache: true);

        // Apply resolved values to this iteration's cloned scripts. Setup scripts have run by now; each resolved its own
        // tokens just before it ran (QuenchSetupScripts).
        ApplyToIteration(_iteration.BeforeScripts, tokenList);
        ApplyToIteration(_iteration.ObjectScripts, tokenList);
        ApplyToIteration(_iteration.AfterTablesObjectScripts, tokenList);
        ApplyToIteration(_iteration.BetweenTablesAndKeysScripts, tokenList);
        ApplyToIteration(_iteration.AfterTableScripts, tokenList);
        ApplyToIteration(_iteration.TableDataScripts, tokenList);
        ApplyToIteration(_iteration.AfterScripts, tokenList);
    }

    // A Setup script runs before the query tokens are resolved for the rest of the deploy, and may create what a later
    // token reads, so it resolves only the tokens it names, against the database as it stands when it runs. The values
    // are not cached: the later slots read the database after Setup has changed it.
    private void ResolveOwnQueryTokens(IDbCommand silentCmd, SqlScript script)
    {
        if (_template.QueryTokens.Count == 0) return;
        var named = new HashSet<string>(script.Batches.SelectMany(TokenHelper.GetTokensFromString), StringComparer.OrdinalIgnoreCase);
        if (!_template.QueryTokens.Keys.Any(named.Contains)) return;
        script.ReplaceQueryTokens(ResolveIterationQueryTokens(silentCmd, named.Contains, useCache: false));
    }

    private List<KeyValuePair<string, string>> ResolveIterationQueryTokens(IDbCommand silentCmd, Func<string, bool> include, bool useCache)
    {
        // Resolve into a per-iteration copy so every iteration of the template -- each database of a regular
        // template, each schema of a schema template -- starts from the template's pristine <*Query*> bodies.
        // Resolving into the shared dictionary gave every later database the first one's values (#475).
        var isSchemaIteration = !string.IsNullOrEmpty(_schemaName);

        // 1. Build the per-iteration NonQueryTokens list — any iteration-scoped non-query token
        //    body (one containing {{SchemaName}} directly or transitively) needs the substitution
        //    applied BEFORE it's fed into ResolveQueryTokens (where it's inlined into <*Query*>
        //    bodies). Other non-query tokens pass through unchanged.
        var iterationNonQueryTokens = _template.NonQueryTokens
            .Select(kv =>
            {
                if (isSchemaIteration && _template.IsIterationScoped(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                {
                    return new KeyValuePair<string, string>(kv.Key,
                        kv.Value.Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase));
                }
                return kv;
            })
            .ToList();

        // 2. Build the per-iteration QueryTokens dict, substituting {{SchemaName}} into the
        //    bodies of iteration-scoped tokens BEFORE the query runs. Per-DB query tokens
        //    pass through unchanged — their resolved value does not depend on the iteration
        //    schema, so it can be cached across iterations (step 3 below).
        var iterationQueryTokens = new Dictionary<string, string>(_template.QueryTokens.Count);
        foreach (var kv in _template.QueryTokens.Where(t => include(t.Key)))
        {
            var body = kv.Value;
            if (isSchemaIteration && _template.IsIterationScoped(kv.Key) && !string.IsNullOrEmpty(body))
                body = body.Replace("{{SchemaName}}", _schemaName, StringComparison.OrdinalIgnoreCase);
            iterationQueryTokens[kv.Key] = body;
        }

        // 3. Per-DB query token cache (post-slice-8 perf, Commit B): consult the Template's
        //    per-(server, database) cache and pre-fill any per-DB token whose value has already
        //    been resolved against this target database in a prior iteration. We pull the
        //    cached entries OUT of iterationQueryTokens before handing it to ResolveQueryTokens
        //    because that resolver runs the connection round-trip for every token in the dict;
        //    leaving cached tokens in would defeat the cache. After resolution, any per-DB
        //    token that we just resolved (i.e., not already in the cache) is deposited back so
        //    sibling iterations can reuse it.
        //
        //    The cache reduces query-token connection round-trips from O(tokens × tenants) to
        //    O(tokens + tenants) for the per-DB subset. Iteration-scoped tokens still resolve
        //    every iteration as before — their resolved value differs per iteration by design.
        var perDbCache = useCache ? _template.GetOrCreatePerDbTokenCache(_server, _databaseName) : null;
        var cachedResolvedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (perDbCache != null)
        {
            // Snapshot the keys before iterating — we mutate iterationQueryTokens inside the loop.
            foreach (var tokenName in iterationQueryTokens.Keys.ToList())
            {
                if (!_template.IsPerDb(tokenName)) continue;
                if (!perDbCache.TryGetValue(tokenName, out var cachedValue)) continue;
                cachedResolvedValues[tokenName] = cachedValue;
                iterationQueryTokens.Remove(tokenName);
            }
        }

        // 4. Resolve all REMAINING query tokens against the live connection. ResolveQueryTokens
        //    mutates the supplied dictionary in place, so we hand it our iteration-scoped
        //    copy and leave _template.QueryTokens untouched for the next iteration.
        TokenHelper.ResolveQueryTokens(iterationQueryTokens, iterationNonQueryTokens,
            silentCmd, _product.Platform);

        // 5. Deposit newly-resolved per-DB token values into the cache so sibling iterations
        //    against the same (server, database) skip their round-trips.
        if (perDbCache != null)
        {
            foreach (var kv in iterationQueryTokens)
            {
                if (_template.IsPerDb(kv.Key))
                    perDbCache[kv.Key] = kv.Value;
            }
        }

        // 6. Merge cached + freshly-resolved values into a single list for downstream substitution.
        foreach (var kv in cachedResolvedValues)
            iterationQueryTokens[kv.Key] = kv.Value;

        return iterationQueryTokens.ToList();
    }

    private static void ApplyToIteration(
        List<SqlScript> scripts, List<KeyValuePair<string, string>> tokens)
    {
        if (scripts == null || scripts.Count == 0 || tokens.Count == 0) return;
        foreach (var script in scripts)
            script.ReplaceQueryTokens(tokens);
    }

    #endregion

    #region Platform Dispatch Helpers

    /// <summary>
    /// Returns true if the current run is WhatIf-only.
    /// SqlServer/MySQL use "1"; PostgreSQL uses "true".
    /// </summary>
    internal bool IsWhatIf => _whatIfOnly;
    internal bool IsDrift => _drift;

    /// <summary>
    /// Formats a boolean value for platform-specific SQL parameters.
    /// </summary>
    internal string SqlFlag(bool value) => _product.Platform switch
    {
        Platform.PostgreSQL => value ? "true" : "false",
        _ => value ? "1" : "0"
    };

    /// <summary>
    /// Quotes a database name for USE statement per platform.
    /// </summary>
    internal static string QuoteUseDatabase(string dbName, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"USE [{Identifier.EscapeDelimited(dbName, platform)}]",
        Platform.PostgreSQL => dbName, // PostgreSQL uses ChangeDatabase API
        Platform.MySQL => $"USE `{Identifier.EscapeDelimited(dbName, platform)}`",
        _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null)
    };

    private string QuoteUseDatabase(string dbName) => QuoteUseDatabase(dbName, _product.Platform);

    /// <summary>
    /// Quotes an identifier per platform.
    /// </summary>
    internal static string QuoteIdentifier(string name, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"[{Identifier.EscapeDelimited(name, platform)}]",
        Platform.PostgreSQL => $"\"{Identifier.EscapeDelimited(name, platform)}\"",
        Platform.MySQL => $"`{Identifier.EscapeDelimited(name, platform)}`",
        _ => name
    };

    internal static string EscapeSqlLiteral(string value) => value?.Replace("'", "''") ?? "";

    // A value written into a migration-tracking statement, as the platform reads a literal: N'' so SQL Server keeps a
    // character outside the database code page, and backslashes doubled on MySQL, where they are escapes.
    internal string Literal(string value) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"N'{EscapeSqlLiteral(value)}'",
        Platform.MySQL => $"'{EscapeMySqlLiteral(value)}'",
        _ => $"'{EscapeSqlLiteral(value)}'"
    };

    /// <summary>
    /// Gets the delete SQL for CompletedMigrationScripts per platform. Strict equality on
    /// BOTH template_name and schema_name so a prune in one (template, schema) iteration
    /// can never delete rows owned by a different iteration — including legacy blank-template
    /// rows that may be shared across multiple templates in the same product. (Reads also accept
    /// those legacy rows, see <see cref="GetSelectCompletedScriptsSql"/>; writes/deletes are strict.)
    /// </summary>
    internal string GetDeleteCompletedScriptSql(string productName, string slot, string obsoleteScript, string templateName, string schemaName, bool exactSpelling = true) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"DELETE SchemaSmith.CompletedMigrationScripts WHERE [ProductName] = {ExactLiteral(productName)} AND [QuenchSlot] = {Literal(slot)} AND [ScriptPath] = {(exactSpelling ? ExactLiteral(obsoleteScript) : Literal(obsoleteScript))} AND [template_name] = {ExactLiteral(templateName)} AND [schema_name] = {Literal(schemaName)}",
        Platform.PostgreSQL => $"DELETE FROM \"SchemaSmith\".\"CompletedMigrationScripts\" WHERE \"ProductName\" = {Literal(productName)} AND \"QuenchSlot\" = {Literal(slot)} AND \"ScriptPath\" = {Literal(obsoleteScript)} AND template_name = {Literal(templateName)} AND schema_name = {Literal(schemaName)}",
        Platform.MySQL => $"DELETE FROM `SchemaSmith_CompletedMigrationScripts` WHERE `ProductName` = {ExactLiteral(productName)} AND `QuenchSlot` = {Literal(slot)} AND {(exactSpelling ? $"`ScriptPath` = {ExactLiteral(obsoleteScript)}" : $"LEFT(`ScriptPath`, {RunOnceRecords.MySqlKeyLength}) = LEFT({Literal(obsoleteScript)}, {RunOnceRecords.MySqlKeyLength})")} AND `template_name` = {ExactLiteral(templateName)} AND `schema_name` = {Literal(schemaName)}",
        _ => throw new ArgumentOutOfRangeException()
    };

    /// <summary>
    /// Gets the SELECT SQL for completed migration scripts per platform. Scoped to the active (template, schema) — a run-once
    /// script is complete for the template that ran it, not for every template sharing its name — plus the rows written
    /// before template_name and schema_name existed (v1.x and v2.0.0), which the kindle that added the columns left blank.
    /// Those ran once for the product, so they count for every template; without them, upgrading straight from those
    /// releases ran every recorded migration again. Nothing writes a blank name now, so this matches only those rows.
    /// </summary>
    internal string GetSelectCompletedScriptsSql(string productName, string slot, string templateName, string schemaName, string templateCollation) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"SELECT [ScriptPath], [template_name], [ProductName] FROM SchemaSmith.CompletedMigrationScripts WITH (NOLOCK) WHERE [ProductName] = {Literal(productName)} AND [QuenchSlot] = {Literal(slot)} AND [template_name] COLLATE {templateCollation} IN (N'', {Literal(templateName)}) AND [schema_name] IN (N'', {Literal(schemaName)})",
        Platform.PostgreSQL => $"SELECT \"ScriptPath\", template_name, \"ProductName\" FROM \"SchemaSmith\".\"CompletedMigrationScripts\" WHERE \"ProductName\" = {Literal(productName)} AND \"QuenchSlot\" = {Literal(slot)} AND template_name IN ('', {Literal(templateName)}) AND schema_name IN ('', {Literal(schemaName)})",
        Platform.MySQL => $"SELECT `ScriptPath`, `template_name`, `ProductName` FROM `SchemaSmith_CompletedMigrationScripts` WHERE `ProductName` = {Literal(productName)} AND `QuenchSlot` = {Literal(slot)} AND CONVERT(`template_name` USING utf8mb4) COLLATE {templateCollation} IN ('', {Literal(templateName)}) AND `schema_name` IN ('', {Literal(schemaName)})",
        _ => throw new ArgumentOutOfRangeException()
    };

    // Compares by the letters, whatever the column's collation. PostgreSQL's equality always does.
    private string ExactLiteral(string value) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"{Literal(value)} COLLATE Latin1_General_BIN2",
        Platform.MySQL => $"CONVERT({Literal(value)} USING utf8mb4) COLLATE utf8mb4_bin",
        _ => Literal(value)
    };

    /// <summary>
    /// Gets the INSERT SQL for completed migration scripts per platform. Always writes the
    /// actual template_name + schema_name values from the active scope (legacy blank rows
    /// only arrive from pre-extension databases; new writes always have real values).
    /// </summary>
    internal string GetInsertCompletedScriptSql(string scriptPath, string productName, string slot, string templateName, string schemaName) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"INSERT SchemaSmith.CompletedMigrationScripts ([ScriptPath], [ProductName], [QuenchSlot], [template_name], [schema_name]) VALUES({Literal(scriptPath)}, {Literal(productName)}, {Literal(slot)}, {Literal(templateName)}, {Literal(schemaName)})",
        Platform.PostgreSQL => $"INSERT INTO \"SchemaSmith\".\"CompletedMigrationScripts\" (\"ScriptPath\", \"ProductName\", \"QuenchSlot\", template_name, schema_name) VALUES({Literal(scriptPath)}, {Literal(productName)}, {Literal(slot)}, {Literal(templateName)}, {Literal(schemaName)})",
        Platform.MySQL => $"INSERT INTO `SchemaSmith_CompletedMigrationScripts` (`ScriptPath`, `ProductName`, `QuenchSlot`, `template_name`, `schema_name`) VALUES({Literal(scriptPath)}, {Literal(productName)}, {Literal(slot)}, {Literal(templateName)}, {Literal(schemaName)})",
        _ => throw new ArgumentOutOfRangeException()
    };

    internal string ResolveArtifactDirectory()
    {
        var configured = FactoryContainer.Resolve<IConfigurationRoot>()?[SettingsKeys.ArtifactPath];
        return string.IsNullOrWhiteSpace(configured) ? Directory.GetCurrentDirectory() : configured;
    }

    private string DebugSqlOwner => ResolvedSqlArtifactWriter.OwnerLine(_product.Name, _server, _databaseName, _schemaName);

    #endregion

    #region Platform-Specific Table Quench SQL

    internal void QuenchMissingTablesAndColumns(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() == Platform.MySQL && _template.Tables.Count == 0)
            return;

        SafeProgressLog("  Quenching missing tables and columns");
        _ranBeforeColumnsWereAdded = _iteration.ObjectScripts.Where(s => s.HasBeenQuenched).ToHashSet();
        using var timestampDefaults = PinExplicitTimestampDefaults(tableCommand);

        switch (_product.Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
            {
                var updateFillFactor = _template.UpdateFillFactor ? "1" : "0";
                if (_ingestEncoding == IngestEncoding.Xml)
                {
                    // The XML twin still builds its working set with SELECT ... INTO, so it has no point
                    // at which the temp tables exist but are empty and cannot be split. It keeps the
                    // inlined payload. See the header of ParseTableXmlIntoTempTables.sql.
                    tableCommand.CommandText = $@"
DECLARE @TableDefinitions XML = '{EscapeSqlLiteral(IterationTableXml)}',
        @UpdateFillFactor BIT = {updateFillFactor}
{ForgeKindler.GetParseTableXmlScript(Platform.SqlServer)}
{SqlServerCdcRotateTable}
{SqlServerExpressionMapAdoptUndoTable}
{SqlServerPreflight}
{SqlServerExpressionMapAdopt}EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.MissingTableAndColumnQuench @WhatIf = {SqlFlag(_whatIfOnly)}";
                    break;
                }

                PrepareSqlServerTableIngest(tableCommand, updateFillFactor);
                break;
            }
            case Platform.PostgreSQL:
            {
                // The shred lives in a procedure so the model can be an argument. As an anonymous DO
                // block it had to be escaped into the statement text, which made a large product send
                // tens of megabytes of JSON for PostgreSQL to parse as SQL on every work unit. The temp
                // tables it builds are session-scoped either way, so every later step still reads them.
                // Set here and not with the session, so a script's RESET ALL cannot take it away: KeepUndeclaredProtections reads it.
                tableCommand.CommandText = $"SET schemasmith.prevent_drop = '{(CaptureWouldDrop ? "on" : "off")}'";
                tableCommand.ExecuteNonQuery();
                PrepareParameterizedTableJson(tableCommand,
                    $@"CALL ""SchemaSmith"".""ParseTableJson""(@tableJson, {_template.UpdateFillFactor.ToString().ToLowerInvariant()});",
                    IterationTableSchema, "Parse Table Json");

                // Ownership first, so a refusal leaves another product's table as it was. #508: adoption before any table
                // or column is created, so only what already exists is checked on a scratch copy.
                tableCommand.CommandText = $@"CALL ""SchemaSmith"".""ValidateTableOwnership""(p_ProductName := '{EscapeSqlLiteral(_product.Name)}', p_WhatIf := {SqlFlag(_whatIfOnly)}, p_TemplateName := '{EscapeSqlLiteral(_template.Name)}', p_SchemaName := '{EscapeSqlLiteral(_schemaName)}');
CALL ""SchemaSmith"".""ExpressionMapAdopt""(p_WhatIf := {SqlFlag(_whatIfOnly)}); CALL ""SchemaSmith"".""PartitionVerify""(p_WhatIf := {SqlFlag(_whatIfOnly)}); CALL ""SchemaSmith"".""MissingTableAndColumnQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)}, p_OnlineApply := '{OnlineApply}')";
                break;
            }
            case Platform.MySQL:
            {
                ParseMySqlTableJson(tableCommand);
                SetMySqlOnlineApply(tableCommand);
                var whatIf = _whatIfOnly ? 1 : 0;
                // Ownership first, so a refusal leaves another product's table as it was. #508: adoption before any table or
                // column is created (skipped under WhatIf inside the procedure: its copy is a real table).
                tableCommand.CommandText = $"CALL SchemaSmith_ValidateTableOwnership('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}'); CALL SchemaSmith_ExpressionMapAdopt('{EscapeMySqlLiteral(_databaseName)}', {whatIf}); CALL SchemaSmith_MissingTableAndColumnQuench('{EscapeMySqlLiteral(_databaseName)}', {whatIf})";
                break;
            }
        }

        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Missing Tables And Columns"), ReadsTheParsedTables(tableCommand.CommandText));
        try
        {
            ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        }
        finally
        {
            // The SQL Server JSON path leaves the payload bound here; the command is pooled and reused by
            // every step after this one, so a leftover parameter would follow it around -- including down
            // the error path, where the next thing to touch the command is the failure handling.
            ClearParameters(tableCommand);
        }
        _debugFileLocation = "";
    }

    internal void QuenchModifiedTables(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() == Platform.MySQL && _template.Tables.Count == 0)
            return;

        SafeProgressLog("  Quenching modified tables");
        using var timestampDefaults = PinExplicitTimestampDefaults(tableCommand);

        switch (_product.Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                tableCommand.CommandText = $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.ModifiedTableQuench @ProductName = '{EscapeSqlLiteral(_product.Name)}', @DropUnknownIndexes = {SqlFlag(_dropUnknownIndexes)}, @WhatIf = {SqlFlag(_whatIfOnly)}, @DropTablesRemovedFromProduct = {SqlFlag(_dropRemovedTables)}, @DropColumnsRemovedFromProduct = {SqlFlag(_dropRemovedColumns)}, @DropForeignKeysRemovedFromProduct = {SqlFlag(_dropRemovedForeignKeys)}, @DropCheckConstraintsRemovedFromProduct = {SqlFlag(_dropRemovedCheckConstraints)}, @DropExcludeConstraintsRemovedFromProduct = {SqlFlag(_dropRemovedExcludeConstraints)}, @DropStatisticsRemovedFromProduct = {SqlFlag(_dropRemovedStatistics)}, @DropIndexesRemovedFromProduct = {SqlFlag(_dropRemovedIndexes)}, @CaptureWouldDrop = {SqlFlag(CaptureWouldDrop)}, @RebuildPolicyMode = '{RebuildPolicyMode}', @RebuildPolicyThreshold = {RebuildPolicyThreshold}, @RebuildPolicyOnOrderMismatch = {RebuildPolicyOnOrderMismatch}, @DropSchemaBoundDependents = {(DropSchemaBoundDependents ? 1 : 0)}, @OnlineApply = '{OnlineApply}', @OnlineApplyMaxDuration = {OnlineApplyMaxDuration}, @DestructiveChangePolicy = '{_destructive.Policy}', @AcceptDestructive = N'{EscapeSqlLiteral(_destructive.AcceptedForSql)}'{TablesDeclaredElsewhereArgument()}";
                break;
            case Platform.PostgreSQL:
                tableCommand.CommandText = $@"
CALL ""SchemaSmith"".""ModifiedTableQuench""(p_DropUnknownIndexes := {SqlFlag(_dropUnknownIndexes)}, p_WhatIf := {SqlFlag(_whatIfOnly)}, p_DropTablesRemovedFromProduct := {SqlFlag(_dropRemovedTables)}, p_DropColumnsRemovedFromProduct := {SqlFlag(_dropRemovedColumns)}, p_DropForeignKeysRemovedFromProduct := {SqlFlag(_dropRemovedForeignKeys)}, p_DropCheckConstraintsRemovedFromProduct := {SqlFlag(_dropRemovedCheckConstraints)}, p_DropExcludeConstraintsRemovedFromProduct := {SqlFlag(_dropRemovedExcludeConstraints)}, p_DropStatisticsRemovedFromProduct := {SqlFlag(_dropRemovedStatistics)}, p_DropIndexesRemovedFromProduct := {SqlFlag(_dropRemovedIndexes)}, p_CaptureWouldDrop := {SqlFlag(CaptureWouldDrop)}, p_RebuildPolicyMode := '{RebuildPolicyMode}', p_RebuildPolicyThreshold := {RebuildPolicyThreshold}, p_RebuildPolicyOnOrderMismatch := {RebuildPolicyOnOrderMismatch}, p_OnlineApply := '{OnlineApply}', p_DestructiveChangePolicy := '{_destructive.Policy}', p_AcceptDestructive := '{EscapeSqlLiteral(_destructive.AcceptedForSql)}'{TablesDeclaredElsewhereArgument()});";
                break;
            case Platform.MySQL:
            {
                if (!MySqlTempTablesExist(tableCommand))
                    ParseMySqlTableJson(tableCommand);
                SetMySqlTablesDeclaredElsewhere(tableCommand);
                CaptureLivePlacement(tableCommand);
                // The #270 index no-drop-protection capture moved into ModifiedTableQuench with STEP 8,
                // and it gates on the @ss_capture_would_drop SESSION variable rather than a parameter
                // (it was written for a proc that had none). This branch never set it, so after the move
                // it would read whatever the pooled connection happened to carry -- NULL on a fresh one,
                // or a stale value from a previous template. Set it here as QuenchIndexesAndConstraints
                // and QuenchForeignKeys already do. Must precede the CommandText assignment below,
                // because SetMySqlCaptureFlag reuses the same command.
                SetMySqlCaptureFlag(tableCommand);
                SetMySqlOnlineApply(tableCommand);
                var whatIf = _whatIfOnly ? 1 : 0;
                var dropRemoved = _dropRemovedTables ? 1 : 0;
                var dropRemovedCols = _dropRemovedColumns ? 1 : 0;
                var dropRemovedChecks = _dropRemovedCheckConstraints ? 1 : 0;
                var dropRemovedExcludes = _dropRemovedExcludeConstraints ? 1 : 0;
                var dropRemovedStats = _dropRemovedStatistics ? 1 : 0;
                var captureWouldDrop = CaptureWouldDrop ? 1 : 0;
                var dropUnknown = _dropUnknownIndexes ? 1 : 0;
                var dropRemovedIndexes = _dropRemovedIndexes ? 1 : 0;
                // H3's destructive policy rides with the rebuild policy: every session variable the procedure reads, set at once.
                SetMySqlRebuildPolicy(tableCommand);
                tableCommand.CommandText = $"CALL SchemaSmith_ModifiedTableQuench('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', {whatIf}, {dropRemoved}, {dropRemovedCols}, {dropRemovedChecks}, {dropRemovedExcludes}, {dropRemovedStats}, {captureWouldDrop}, {dropUnknown}, {dropRemovedIndexes})";
                break;
            }
        }

        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Modified Tables"), ReadsTheParsedTables(tableCommand.CommandText));
        // While it is set, the drain asks the catalog which of the recorded drops were made.
        _modifiedTablesUnfinished = !_whatIfOnly;
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _modifiedTablesUnfinished = false;
        _debugFileLocation = "";
        RunDeferredOnlineWork(tableCommand);
    }

    // #242. The mapping is an optimisation over a working comparison: failing to record must never fail a deploy
    // whose changes are already applied, so this logs and carries on. A missing row costs one more comparison
    // next run, which is exactly today's behaviour.
    // Owned by the session, not by ModifiedTableQuench: that procedure decides the CDC rotations, and CdcQuench applies
    // them later, once every column exists (#420). A temp table created inside a procedure dies when it returns.
    private const string SqlServerCdcRotateTable = "IF OBJECT_ID('tempdb..#CdcRotate') IS NOT NULL DROP TABLE #CdcRotate\n"
                                                   + ForgeKindler.SqlServerCdcRotateTable
                                                   + "\nIF OBJECT_ID('tempdb..#DroppedComputedColumns') IS NOT NULL DROP TABLE #DroppedComputedColumns\n"
                                                   + ForgeKindler.SqlServerDroppedComputedColumnsTable;

    // #508: what ExpressionMapAdopt writes under WhatIf, so ExpressionMapRecord can put the map back at the end of the run.
    // Session-scoped like #CdcRotate, for the same reason: a temp table created inside a procedure dies when it returns.
    private const string SqlServerExpressionMapAdoptUndoTable =
        "IF OBJECT_ID('tempdb..#ExpressionMapAdoptUndo') IS NOT NULL DROP TABLE #ExpressionMapAdoptUndo\n" +
        "CREATE TABLE #ExpressionMapAdoptUndo (ObjectSchema NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL, ObjectTable NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL, " +
        "ObjectKind VARCHAR(32) COLLATE DATABASE_DEFAULT NOT NULL, ObjectName NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL, Slot VARCHAR(32) COLLATE DATABASE_DEFAULT NOT NULL, " +
        "WasPresent BIT NOT NULL, AuthoredText NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL, CanonicalText NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL, " +
        "PlatformName VARCHAR(20) COLLATE DATABASE_DEFAULT NULL, EngineVersion VARCHAR(200) COLLATE DATABASE_DEFAULT NULL, CompatLevel INT NULL, UpdatedUtc DATETIME2(3) NULL)\n";

    // #508: before any table or column is created, so only what already exists is checked on a scratch copy.
    private string SqlServerExpressionMapAdopt => $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.ExpressionMapAdopt @WhatIf = {SqlFlag(_whatIfOnly)}\n";

    // Runs before anything is created, on every run including a resumed one: neutralizes (or, under 'fail', refuses) what
    // the detected version cannot support (#425), then resolves the template's CDC defaults and refuses a change the
    // capture-instance limit would block (#427). A RAISERROR does not end a batch, and this connection surfaces errors as
    // messages, so a refusal the batch merely reported would still let MissingTableAndColumnQuench create the tables.
    // The CATCH re-raises and ends the batch.
    // A Before script can enable CDC or Change Tracking on the database, and the Before slot runs after this preflight,
    // so with Before scripts present those two are judged after that slot instead (#432).
    internal bool DeferDatabaseToggles => _iteration.BeforeScripts is { Count: > 0 };

    internal void QuenchDeferredDatabaseToggles(IDbCommand tableCommand)
    {
        ClearParameters(tableCommand);
        tableCommand.CommandText = $@"BEGIN TRY
  EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.DegradeDatabaseToggles
END TRY
BEGIN CATCH
  DECLARE @v_DegradeRefusal NVARCHAR(4000) = ERROR_MESSAGE()
  RAISERROR('%s', 16, 1, @v_DegradeRefusal)
  RETURN
END CATCH";
        ExecuteNonQueryHandlingMessages(tableCommand);
    }

    internal string SqlServerPreflight => $@"BEGIN TRY
  EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.ValidateTableOwnership @ProductName = '{EscapeSqlLiteral(_product.Name)}', @WhatIf = {SqlFlag(_whatIfOnly)}
  EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.DegradeUnsupportedFeatures @DeferDatabaseToggles = {(DeferDatabaseToggles ? 1 : 0)}
  EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.CdcPreflight @CdcFilegroup = {TemplateCdcFilegroup}, @CdcSupportsNetChanges = {TemplateCdcSupportsNetChanges}
END TRY
BEGIN CATCH
  DECLARE @v_DegradeRefusal NVARCHAR(4000) = ERROR_MESSAGE()
  RAISERROR('%s', 16, 1, @v_DegradeRefusal)
  RETURN
END CATCH";

    /// <summary>
    /// SQL Server's table-level features that run after indexes and constraints: a declared Disabled state needs its
    /// index, a FILESTREAM column needs its ROWGUIDCOL constraint, CDC must see every column (computed and FILESTREAM
    /// included), and Change Tracking needs the primary key. Same order as the <c>SchemaSmith.TableQuench</c> wrapper.
    /// </summary>
    // A step whose inputs are all empty is skipped and says so: the package declares nothing it acts on, and the database
    // holds nothing of its kind it would converge. Its procedure is then never compiled, which on a fresh database is most
    // of what the step would have cost.
    private string SqlServerIndexStateStep(string db) => $"""
        IF EXISTS (SELECT 1 FROM #Indexes WITH (NOLOCK) WHERE [Disabled] = 1)
             OR EXISTS (SELECT 1 FROM #Indexes i WITH (NOLOCK) JOIN [{db}].sys.indexes si ON si.[object_id] = OBJECT_ID(N'[{db}].' + i.[Schema] + N'.' + i.[TableName]) WHERE si.is_disabled = 1)
          EXEC [{db}].SchemaSmith.IndexStateQuench @WhatIf = {SqlFlag(_whatIfOnly)}
        ELSE RAISERROR('Skipping index disabled state: no index is declared disabled and none is disabled', 10, 100) WITH NOWAIT
        """;

    private string SqlServerConstraintFollowUps(string db) => $"""
        IF [{db}].SchemaSmith.fn_ServerMajorVersion() >= 15
          IF EXISTS (SELECT 1 FROM #EdgeConstraints WITH (NOLOCK))
               OR EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) JOIN [{db}].sys.objects o ON o.parent_object_id = OBJECT_ID(N'[{db}].' + t.[Schema] + N'.' + t.[Name]) WHERE o.[type] = 'EC')
            EXEC [{db}].SchemaSmith.EdgeConstraintQuench @WhatIf = {SqlFlag(_whatIfOnly)}, @DropForeignKeysRemovedFromProduct = {SqlFlag(_dropRemovedForeignKeys)}, @CaptureWouldDrop = {SqlFlag(CaptureWouldDrop)}
          ELSE RAISERROR('Skipping edge constraints: none declared and none on a declared table', 10, 100) WITH NOWAIT
        IF EXISTS (SELECT 1 FROM #ForeignKeys WITH (NOLOCK) WHERE [Enforced] IS NOT NULL OR [Validated] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #CheckConstraints WITH (NOLOCK) WHERE [Enforced] IS NOT NULL OR [Validated] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM [{db}].SchemaSmith.ExpressionMap WITH (NOLOCK) WHERE [ObjectKind] = 'CONSTRAINT' AND [Slot] = 'validation')
          EXEC [{db}].SchemaSmith.ConstraintStateQuench @WhatIf = {SqlFlag(_whatIfOnly)}
        ELSE RAISERROR('Skipping constraint enforcement and validation: no foreign key or check constraint declares it', 10, 100) WITH NOWAIT
        IF EXISTS (SELECT 1 FROM #Tables WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #Columns WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #Indexes WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #XmlIndexes WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #SpatialIndexes WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #JsonIndexes WITH (NOLOCK) WHERE [Description] IS NOT NULL)
             OR EXISTS (SELECT 1 FROM #ExtendedProperties WITH (NOLOCK))
          EXEC [{db}].SchemaSmith.ExtendedPropertyQuench @WhatIf = {SqlFlag(_whatIfOnly)}
        ELSE RAISERROR('Skipping extended properties: none declared', 10, 100) WITH NOWAIT
        """;

    internal void QuenchSqlServerTableFeatures(IDbCommand tableCommand)
    {
        SafeProgressLog("  Quenching index state, FILESTREAM columns, CDC and Change Tracking");
        var db = Identifier.EscapeDelimited(_databaseName, _product.Platform);
        tableCommand.CommandText = $@"{SqlServerIndexStateStep(db)}
EXEC [{db}].SchemaSmith.FileStreamColumnQuench @WhatIf = {SqlFlag(_whatIfOnly)}
EXEC [{db}].SchemaSmith.CdcQuench @WhatIf = {SqlFlag(_whatIfOnly)}
EXEC [{db}].SchemaSmith.ChangeTrackingQuench @WhatIf = {SqlFlag(_whatIfOnly)}";
        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Table Features"), ReadsTheParsedTables(tableCommand.CommandText));
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    private void CheckWorkingTables(IDbCommand tableCommand)
    {
        var mySql = _product.Platform.GetBasePlatform() == Platform.MySQL;
        try
        {
            tableCommand.CommandText = mySql
                ? "CREATE TEMPORARY TABLE _SchemaSmith_WorkingTableCheck (x INT PRIMARY KEY) ENGINE=InnoDB ROW_FORMAT=DYNAMIC; DROP TEMPORARY TABLE _SchemaSmith_WorkingTableCheck"
                : "CREATE TEMPORARY TABLE schemasmith_working_table_check (x int); DROP TABLE schemasmith_working_table_check";
            tableCommand.ExecuteNonQuery();
        }
        catch (DbException e) when (mySql ? e is MySqlConnector.MySqlException { Number: 1044 } : e is PostgresException { SqlState: "42501" })
        {
            var right = mySql ? $"CREATE TEMPORARY TABLES on {_databaseName}" : $"TEMPORARY on database {_databaseName}";
            throw new RunFailedException($"SchemaSmith works in temporary tables while it compares and changes tables, and this account may not create them: "
                                         + $"{e.Message.Trim().TrimEnd('.')}. Grant this account {right}.", e);
        }
        if (mySql && !_whatIfOnly) SchemaSmithTableRights.Check(tableCommand, _databaseName);
    }

    private void RecordExpressionMap(IDbCommand tableCommand)
    {
        try
        {
            tableCommand.CommandText = _product.Platform.GetBasePlatform() == Platform.MySQL
                ? $"CALL SchemaSmith_ExpressionMapRecord('{EscapeMySqlLiteral(_databaseName)}', {SqlFlag(_whatIfOnly)})"
                : _product.Platform == Platform.PostgreSQL
                ? $"CALL \"SchemaSmith\".\"ExpressionMapRecord\"(p_WhatIf := {SqlFlag(_whatIfOnly)})"
                : $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.ExpressionMapRecord @WhatIf = {SqlFlag(_whatIfOnly)}";
            Quietly(() => tableCommand.ExecuteNonQuery());
        }
        catch (DbException e)
        {
            SafeProgressLog($"  Could not record the expression map ({e.Message}). Expression comparison falls back to text on the next run.");
        }
    }

    // The most M takes fell from 200 to 127 within a release line (11.8.10, 12.3.4), so the server is asked: an index's M and
    // mhnsw_default_m share one limit. An index already built with a larger M keeps working, so only one to be built counts.
    private void RefuseVectorIndexesPastTheServersLimit(IDbCommand cmd)
    {
        var declared = _template.Tables
            .SelectMany(t => t.Indexes.OfType<Schema.Domain.MariaDb.MariaDbIndex>()
                .Where(i => i.M != null && string.Equals(i.IndexType, "VECTOR", StringComparison.OrdinalIgnoreCase))
                .Select(i => (Table: t, Index: i)))
            .ToList();
        if (declared.Count == 0) return;

        cmd.CommandText = "SELECT NUMERIC_MAX_VALUE FROM INFORMATION_SCHEMA.SYSTEM_VARIABLES WHERE VARIABLE_NAME = 'MHNSW_DEFAULT_M'";
        if (!int.TryParse(Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit)) return;
        declared = declared.Where(d => d.Index.M > limit).ToList();
        if (declared.Count == 0) return;

        var (defaultM, defaultDistance) = VectorIndexDefaults(cmd);
        var refused = declared.Where(d => Applies(d.Table.ShouldApplyExpression) && Applies(d.Index.ShouldApplyExpression) && HasToBeBuilt(d.Table, d.Index))
            .Select(d => $"`{Unquote(d.Table.Name)}`.`{Unquote(d.Index.Name)}` declares M {d.Index.M}")
            .ToList();
        if (refused.Count > 0)
            throw new RunFailedException($"This server builds a VECTOR index with M up to {limit}: {string.Join("; ", refused)}. "
                                         + $"Declare {limit} or less. The deploy stopped before its table steps.");
        return;

        bool Applies(string gate) => string.IsNullOrEmpty(gate) || GateAllows(cmd, gate);

        bool HasToBeBuilt(Table table, Schema.Domain.MariaDb.MariaDbIndex index)
        {
            var columnOldName = table.Columns
                .FirstOrDefault(c => string.Equals(Unquote(c.Name), Unquote(index.IndexColumns), StringComparison.OrdinalIgnoreCase))?.OldName;
            var (live, createTable) = LiveVectorIndex(table);
            return MariaDbVectorIndexOptions.NeedsAnMPastTheLimit(index, live, createTable, limit, defaultM, defaultDistance, columnOldName);
        }

        // A table takes one vector index. A table this deploy renames is still under its old name here.
        (MariaDbVectorIndexOptions.LiveIndex Index, string CreateTable) LiveVectorIndex(Table table)
        {
            foreach (var name in new[] { Unquote(table.Name), Unquote(table.OldName) }.Where(n => n.Length > 0))
            {
                MariaDbVectorIndexOptions.LiveIndex live = null;
                cmd.CommandText = "SELECT s.INDEX_NAME, s.COLUMN_NAME, s.INDEX_COMMENT, s.IGNORED, EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po "
                                  + $"WHERE po.ProductName = '{EscapeMySqlLiteral(_product.Name)}' AND po.ObjectSchema = DATABASE() AND po.ObjectType = 'INDEX' "
                                  + "AND po.ObjectName = CONCAT(s.TABLE_NAME, '.', s.INDEX_NAME)) FROM INFORMATION_SCHEMA.STATISTICS s "
                                  + $"WHERE s.TABLE_SCHEMA = DATABASE() AND s.TABLE_NAME = '{EscapeMySqlLiteral(name)}' AND s.INDEX_TYPE = 'VECTOR'";
                using (var reader = cmd.ExecuteReader())
                    if (reader.Read())
                        live = new MariaDbVectorIndexOptions.LiveIndex(reader.GetString(0), reader.GetString(1), reader.GetValue(2)?.ToString(),
                            !string.Equals(reader.GetValue(3)?.ToString(), "YES", StringComparison.OrdinalIgnoreCase),
                            Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) == 1);
                if (live == null) continue;
                cmd.CommandText = $"SHOW CREATE TABLE `{name.Replace("`", "``")}`";
                using var definition = cmd.ExecuteReader();
                return (live, definition.Read() ? definition.GetString(1) : "");
            }
            return (null, "");
        }

        static string Unquote(string name)
        {
            name = name?.Trim() ?? "";
            return name.Length > 1 && name[0] == '`' && name[^1] == '`' ? name[1..^1].Replace("``", "`") : name;
        }
    }

    private static (int M, string Distance) VectorIndexDefaults(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT @@mhnsw_default_m, @@mhnsw_default_distance";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetValue(1)?.ToString());
    }

    private void RebuildChangedVectorIndexes(IDbCommand cmd)
    {
        var declared = _template.Tables
            .SelectMany(t => t.Indexes.OfType<Schema.Domain.MariaDb.MariaDbIndex>()
                .Where(i => string.Equals(i.IndexType, "VECTOR", StringComparison.OrdinalIgnoreCase))
                .Select(i => (Table: Unquote(t.Name), Index: i)))
            .ToList();
        if (declared.Count == 0) return;

        // Only what applies to this target: the parse has already removed the tables and indexes whose
        // ShouldApplyExpression is false, and the index step skips them, so one dropped here would stay dropped.
        if (!MySqlTempTablesExist(cmd))
            ParseMySqlTableJson(cmd);
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText = "SELECT TableName, IndexName FROM _SchemaSmith_Indexes WHERE UPPER(IndexType) = 'VECTOR'";
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) applied.Add($"{Unquote(reader.GetString(0))}.{Unquote(reader.GetString(1))}");
        declared = declared.Where(d => applied.Contains($"{d.Table}.{Unquote(d.Index.Name)}")).ToList();
        if (declared.Count == 0) return;

        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText = "SELECT TABLE_NAME, INDEX_NAME FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND INDEX_TYPE = 'VECTOR'";
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) live.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        if (live.Count == 0) return;

        var (defaultM, defaultDistance) = VectorIndexDefaults(cmd);

        foreach (var table in declared.GroupBy(d => d.Table, StringComparer.OrdinalIgnoreCase))
        {
            var candidates = table.Where(d => live.Contains($"{table.Key}.{Unquote(d.Index.Name)}")).ToList();
            if (candidates.Count == 0) continue;
            cmd.CommandText = $"SHOW CREATE TABLE `{table.Key.Replace("`", "``")}`";
            string createTable;
            using (var reader = cmd.ExecuteReader())
                createTable = reader.Read() ? reader.GetString(1) : "";
            foreach (var (_, index) in candidates.Where(c => MariaDbVectorIndexOptions.NeedsRebuild(c.Index, createTable, defaultM, defaultDistance)))
            {
                var name = Unquote(index.Name);
                var auditName = $"{table.Key}.{name}";
                if (IsWhatIf)
                {
                    SafeProgressLog($"  [WhatIf] Would rebuild VECTOR index `{table.Key}`.`{name}`: its M or DISTANCE changed");
                    ChangeAudit?.Record("index", auditName, "wouldRebuild", target: AuditTarget);
                    continue;
                }
                SafeProgressLog($"  Rebuilding VECTOR index `{table.Key}`.`{name}`: its M or DISTANCE changed");
                cmd.CommandText = $"ALTER TABLE `{table.Key.Replace("`", "``")}` DROP INDEX `{name.Replace("`", "``")}`";
                cmd.ExecuteNonQuery();
                ChangeAudit?.Record("index", auditName, "dropped", target: AuditTarget);
            }
        }

        static string Unquote(string name)
        {
            name = name?.Trim() ?? "";
            return name.Length > 1 && name[0] == '`' && name[^1] == '`' ? name[1..^1].Replace("``", "`") : name;
        }
    }

    internal void QuenchIndexesAndConstraints(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() == Platform.MySQL && _template.Tables.Count == 0)
            return;

        SafeProgressLog($"  Quenching indexes{(_template.IndexOnlyTableQuenches ? "" : " and constraints")}");

        switch (_product.Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
            {
                var updateFillFactor = _template.UpdateFillFactor ? "1" : "0";
                var indexOnlyTableDefs = _ingestEncoding == IngestEncoding.Xml ? IterationTableXml : IterationTableSchema;
                tableCommand.CommandText = _template.IndexOnlyTableQuenches
                    ? $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.IndexOnlyQuench @ProductName = '{EscapeSqlLiteral(_product.Name)}', @TableDefinitions = '{EscapeSqlLiteral(indexOnlyTableDefs)}', @DropUnknownIndexes = {SqlFlag(_dropUnknownIndexes)}, @DropIndexesRemovedFromProduct = {SqlFlag(_dropRemovedIndexes)}, @UpdateFillFactor = {updateFillFactor}, @WhatIf = {SqlFlag(_whatIfOnly)}, @CaptureWouldDrop = {SqlFlag(CaptureWouldDrop)}, @OnlineApply = '{OnlineApply}', @OnlineApplyMaxDuration = {OnlineApplyMaxDuration}"
                    : $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.MissingIndexesAndConstraintsQuench @ProductName = '{EscapeSqlLiteral(_product.Name)}', @WhatIf = {SqlFlag(_whatIfOnly)}, @OnlineApply = '{OnlineApply}', @OnlineApplyMaxDuration = {OnlineApplyMaxDuration}";
                break;
            }
            case Platform.PostgreSQL:
                tableCommand.CommandText = _template.IndexOnlyTableQuenches
                    ? $@"
CALL ""SchemaSmith"".""IndexOnlyQuench""(p_ProductName := '{EscapeSqlLiteral(_product.Name)}', p_TableDefinitions := '{EscapeSqlLiteral(IterationTableSchema)}', p_DropUnknownIndexes := {SqlFlag(_dropUnknownIndexes)}, p_DropIndexesRemovedFromProduct := {SqlFlag(_dropRemovedIndexes)}, p_WhatIf := {SqlFlag(_whatIfOnly)}, p_UpdateFillFactor := {_template.UpdateFillFactor.ToString().ToLowerInvariant()}, p_CaptureWouldDrop := {SqlFlag(CaptureWouldDrop)}, p_OnlineApply := '{OnlineApply}');
CALL ""SchemaSmith"".""ReplicaIdentityQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)});
CALL ""SchemaSmith"".""FixupIndexOwnership""(p_ProductName := '{EscapeSqlLiteral(_product.Name)}', p_WhatIf := {SqlFlag(_whatIfOnly)}, p_TemplateName := '{EscapeSqlLiteral(_template.Name)}', p_SchemaName := '{EscapeSqlLiteral(_schemaName)}');
"
                    : $@"
CALL ""SchemaSmith"".""MissingIndexesAndConstraintsQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)}, p_OnlineApply := '{OnlineApply}');
CALL ""SchemaSmith"".""DescriptionQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)});
CALL ""SchemaSmith"".""ReplicaIdentityQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)});
CALL ""SchemaSmith"".""FixupTableOwnership""(p_ProductName := '{EscapeSqlLiteral(_product.Name)}', p_WhatIf := {SqlFlag(_whatIfOnly)}, p_TemplateName := '{EscapeSqlLiteral(_template.Name)}', p_SchemaName := '{EscapeSqlLiteral(_schemaName)}');
CALL ""SchemaSmith"".""FixupIndexOwnership""(p_ProductName := '{EscapeSqlLiteral(_product.Name)}', p_WhatIf := {SqlFlag(_whatIfOnly)}, p_TemplateName := '{EscapeSqlLiteral(_template.Name)}', p_SchemaName := '{EscapeSqlLiteral(_schemaName)}');
";
                break;
            case Platform.MySQL:
            {
                if (!MySqlTempTablesExist(tableCommand))
                    ParseMySqlTableJson(tableCommand);
                SetMySqlCaptureFlag(tableCommand);
                SetMySqlOnlineApply(tableCommand);
                var whatIf = _whatIfOnly ? 1 : 0;
                var dropUnknown = _dropUnknownIndexes ? 1 : 0;
                var dropRemovedChecks = _dropRemovedCheckConstraints ? 1 : 0;
                // On MySQL/MariaDB the index REMOVAL happens inside ModifiedTableQuench, matching SQL
                // Server and PostgreSQL; MissingIndexesAndConstraintsQuench is add-only for indexes and
                // no longer takes the two index-drop flags. IndexOnlyQuench still owns both of them --
                // do not infer from a signature that an engine cannot do the thing.
                var dropRemovedIndexes = _dropRemovedIndexes ? 1 : 0;
                tableCommand.CommandText = _template.IndexOnlyTableQuenches
                    ? $"CALL SchemaSmith_IndexOnlyQuench('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', {whatIf}, {dropUnknown}, {dropRemovedIndexes})"
                    : $"CALL SchemaSmith_MissingIndexesAndConstraintsQuench('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', {whatIf}, {dropRemovedChecks})";
                break;
            }
        }

        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Indexes"), ReadsTheParsedTables(tableCommand.CommandText));
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
        RunDeferredOnlineWork(tableCommand);
    }

    // MySQL threads the no-drop-protection capture signal via a connection session variable rather
    // than a proc parameter — its FK / index / check quench procs have too many direct call sites to
    // add a parameter cleanly. Set it explicitly (0/1) before each such proc so a pooled connection
    // never carries a stale value; the procs read `COALESCE(@ss_capture_would_drop, 0)`.
    // #753: the tables the product's other templates declare in this database, as each engine's ModifiedTableQuench reads
    // them. Empty adds nothing, so the call is unchanged for a single-template product.
    internal string TablesDeclaredElsewhereArgument()
    {
        if (TablesDeclaredElsewhere.Count == 0) return "";
        return _product.Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $", @TablesDeclaredElsewhere = N'{NamesAsXml(TablesDeclaredElsewhere)}'",
            Platform.PostgreSQL => $", p_TablesDeclaredElsewhere := '{NamesAsJson(TablesDeclaredElsewhere)}'",
            _ => ""
        };
    }

    // Both escaped for the single-quoted literal they go into.
    private static string NamesAsXml(IEnumerable<(string Schema, string Name)> names) => EscapeSqlLiteral(string.Concat(names.Select(t =>
        $"<t s=\"{System.Security.SecurityElement.Escape(t.Schema)}\" n=\"{System.Security.SecurityElement.Escape(t.Name)}\"/>")));

    private static string NamesAsJson(IEnumerable<(string Schema, string Name)> names) =>
        EscapeSqlLiteral(Newtonsoft.Json.JsonConvert.SerializeObject(names.Select(t => new { s = t.Schema, n = t.Name })));

    // The MySQL family cannot default a procedure parameter, so the list arrives in a session temp table, refilled before
    // every pass so a pooled connection never carries another template's list.
    private void SetMySqlTablesDeclaredElsewhere(IDbCommand tableCommand)
    {
        tableCommand.CommandText = "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TablesDeclaredElsewhere; " +
                                   "CREATE TEMPORARY TABLE _SchemaSmith_TablesDeclaredElsewhere (RowId INT AUTO_INCREMENT PRIMARY KEY, TableName VARCHAR(256) NOT NULL) " +
                                   "ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci";
        tableCommand.ExecuteNonQuery();
        if (TablesDeclaredElsewhere.Count == 0) return;
        tableCommand.CommandText = "INSERT INTO _SchemaSmith_TablesDeclaredElsewhere (TableName) VALUES " +
                                   string.Join(", ", TablesDeclaredElsewhere.Select(t => $"('{EscapeMySqlLiteral(t.Name)}')"));
        tableCommand.ExecuteNonQuery();
    }

    // As the tables' list above. A name may hold a version token, which the deploy that declares the event resolves too.
    private void SetEventsDeclaredElsewhere(IDbCommand tableCommand)
    {
        tableCommand.CommandText = "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_EventsDeclaredElsewhere; " +
                                   "CREATE TEMPORARY TABLE _SchemaSmith_EventsDeclaredElsewhere (RowId INT AUTO_INCREMENT PRIMARY KEY, Name VARCHAR(256) NOT NULL) " +
                                   "ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci";
        tableCommand.ExecuteNonQuery();
        if (EventsDeclaredElsewhere.Count == 0) return;
        tableCommand.CommandText = "INSERT INTO _SchemaSmith_EventsDeclaredElsewhere (Name) VALUES " +
                                   string.Join(", ", EventsDeclaredElsewhere.Select(n => $"('{EscapeMySqlLiteral(SubstituteVersionTokens(n))}')"));
        tableCommand.ExecuteNonQuery();
    }

    // MySQL: where each existing declared table lives, for the placement helpers to answer from (see MySqlLivePlacement).
    internal void CaptureLivePlacement(IDbCommand tableCommand)
    {
        if (_product.Platform != Platform.MySQL) return;
        // A table to be renamed is read under its current name and recorded under the declared one too: the rebuild after
        // the rename asks for it by the new name.
        var declared = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _template.Tables)
        {
            var name = t.Name.Trim('`');
            foreach (var live in new[] { name, t.OldName?.Trim('`') }.Where(n => !string.IsNullOrEmpty(n)))
            {
                if (!declared.TryGetValue(live, out var recordAs)) declared[live] = recordAs = [];
                if (!recordAs.Contains(name, StringComparer.OrdinalIgnoreCase)) recordAs.Add(name);
                if (!recordAs.Contains(live, StringComparer.OrdinalIgnoreCase)) recordAs.Add(live);
            }
        }
        var existing = new List<string>();
        tableCommand.CommandText = "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE' "
                                   + "AND (@ss_exempt_held IS NULL OR FIND_IN_SET(CAST(TABLE_NAME AS BINARY), @ss_exempt_held) = 0)";
        using (var reader = tableCommand.ExecuteReader())
            while (reader.Read())
                if (declared.ContainsKey(reader.GetString(0))) existing.Add(reader.GetString(0));
        if (existing.Count == 0) return;
        MySqlLivePlacement.Record(tableCommand, existing.Select(t => (t, (IReadOnlyCollection<string>)declared[t])));
    }

    private void SetMySqlCaptureFlag(IDbCommand tableCommand)
    {
        tableCommand.CommandText = $"SET @ss_capture_would_drop = {(CaptureWouldDrop ? 1 : 0)}";
        tableCommand.ExecuteNonQuery();
    }

    // OnlineApply reaches the MySQL-family procedures the same way, as a session variable (SchemaSmith_StageOnlineApply
    // reads it), set before every pass so a pooled connection never carries another deploy's value.
    private void SetMySqlOnlineApply(IDbCommand tableCommand)
    {
        tableCommand.CommandText = $"SET @ss_online_apply = '{OnlineApply}'";
        tableCommand.ExecuteNonQuery();
    }

    // The resolved upper-tier RebuildPolicy reaches MySQL's ModifiedTableQuench the same way the no-drop
    // capture signal does, and for the same reason: MySQL has no default parameter values, so adding one
    // is a breaking change for every direct call site (~30 of them here). Set all three explicitly before
    // each call so a pooled connection never carries a previous template's policy into this one — a stale
    // ALWAYS would rebuild tables that never asked for it. The proc reads them through COALESCE, so an
    // unset variable means NEVER.
    // Built by MySqlQuenchSession, which an in-process caller uses too, so both set every variable the same way.
    private void SetMySqlRebuildPolicy(IDbCommand tableCommand) =>
        new MySqlQuenchSession
        {
            RebuildPolicy = CascadedRebuildPolicy,
            OnlineApply = OnlineApply,
            Destructive = _destructive,
            CaptureWouldDrop = CaptureWouldDrop,
            DriftCheck = IsDrift,
            DropPeriodsRemovedFromProduct = DropPeriodsRemovedFromProduct,
            DropForeignKeysRemovedFromProduct = _dropRemovedForeignKeys,
            SystemVersioningAlterHistory = FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.SystemVersioningAlterHistory] ?? "",
            UnsupportedFeaturePolicy = _unsupportedFeaturePolicy ?? "warn",
        }.Apply(tableCommand);

    internal void QuenchForeignKeys(IDbCommand tableCommand)
    {
        if (_template.Tables.Count == 0)
            return;

        SafeProgressLog("  Quenching foreign keys");

        switch (_product.Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                // One batch, which a severity-16 error does not end: the TRY stops it at a key that fails, as PostgreSQL does.
                tableCommand.CommandText = $"BEGIN TRY\nEXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.ForeignKeyQuench @ProductName = '{EscapeSqlLiteral(_product.Name)}', @WhatIf = {SqlFlag(_whatIfOnly)}, @OnlineApply = '{OnlineApply}'\n{SqlServerConstraintFollowUps(Identifier.EscapeDelimited(_databaseName, _product.Platform))}\nEND TRY\nBEGIN CATCH\nDECLARE @v_Error NVARCHAR(2047) = ERROR_MESSAGE()\nRAISERROR('%s', 16, 1, @v_Error)\nEND CATCH";
                break;
            case Platform.PostgreSQL:
                tableCommand.CommandText = $@"CALL ""SchemaSmith"".""ForeignKeyQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)}, p_OnlineApply := '{OnlineApply}');
CALL ""SchemaSmith"".""ConstraintStateQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)}, p_OnlineApply := '{OnlineApply}');
CALL ""SchemaSmith"".""ConstraintDescriptionQuench""(p_WhatIf := {SqlFlag(_whatIfOnly)});";
                break;
            case Platform.MySQL:
            {
                if (!MySqlTempTablesExist(tableCommand))
                    ParseMySqlTableJson(tableCommand);
                SetMySqlCaptureFlag(tableCommand);
                var whatIf = _whatIfOnly ? 1 : 0;
                var dropUnknown = _dropUnknownIndexes ? 1 : 0;
                var dropRemovedFks = _dropRemovedForeignKeys ? 1 : 0;
                tableCommand.CommandText = $"CALL SchemaSmith_ForeignKeyQuench('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', {whatIf}, {dropUnknown}, {dropRemovedFks})";
                break;
            }
        }

        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Foreign Keys"), ReadsTheParsedTables(tableCommand.CommandText));
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
        RunDeferredOnlineWork(tableCommand);
    }

    private void WarnOfStoredRowsInTheWay(IDbCommand tableCommand)
    {
        if (ChangeAuditReader.Peek(_product.Platform, tableCommand, _auditWatermark) is not { Count: > 0 } audit) return;
        var delivered = _deliverData
            ? _template.Tables.Cast<IDeliverableTable>().Where(DataDeliveryHelper.HasDeliverable).Select(t => Identifier.Unwrap(t.Name.Trim(), _product.Platform)).ToList() : [];
        // Nothing says which tables a script writes to.
        var anyTable = _iteration.AfterTableScripts.Any() || (_deliverData && _iteration.TableDataScripts.Any());
        List<StoredRowsPreview.Finding> findings = null;
        // On this connection SQL Server reports an error as a message, which the run would log as an error of its own.
        Quietly(() => findings = new StoredRowsPreview(_product.Platform, tableCommand, _databaseName, audit,
            (_, table) => anyTable || delivered.Contains(table, StringComparer.OrdinalIgnoreCase), _template.IndexOnlyTableQuenches ? IterationTableSchema : null).Run());
        foreach (var finding in findings)
        {
            var kind = finding.ObjectType == "foreignKey" ? "foreign key" : finding.ObjectType;
            if (finding.Unchecked != null)
            {
                SafeProgressLog($"  Whether the stored rows allow {kind} {finding.ObjectName} was not checked: {finding.Unchecked}");
                continue;
            }
            SafeProgressLogWarn($"  Would refuse {kind} {finding.ObjectName} as declared: {finding.Detail}");
            ChangeAudit?.Record(finding.ObjectType, finding.ObjectName, finding.Refused ? WouldRefuseException.Action : WouldRefuseException.FailsAction, target: AuditTarget, detail: finding.Detail);
        }
    }

    // PostgreSQL OnlineApply: what the pass just queued runs now, outside its transaction (PostgreSqlOnlineWork). Skipped
    // when neither the environment nor any table asks for it, so an Off deploy sends exactly what it always did.
    private void RunDeferredOnlineWork(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() != Platform.PostgreSQL || _whatIfOnly ||
            (OnlineApply == "OFF" && !_template.Tables.Exists(t => !string.IsNullOrWhiteSpace(t.OnlineApply) &&
                                                                   !t.OnlineApply.Trim().Equals("Off", StringComparison.OrdinalIgnoreCase))))
            return;

        PostgreSqlOnlineWork.Run(tableCommand, SafeProgressLog,
            sql => _debugFileLocation = LogSqlScript(GetDebugFileName("Online Work"), sql));
        _debugFileLocation = "";
    }

    // Materialized-view DDL against sibling tenant schemas in the SAME database races on the
    // PostgreSQL relation cache under parallel schema-template fan-out ("could not open relation with
    // OID"), and under enough contention the race can break the connection — which the
    // transient-contention retry can't recover, because the materialized-view procs depend on
    // session-scoped temp tables and the connection can't be reopened without losing them. Serialize
    // the materialized-view phase per target database (keyed on server + database) so no two
    // iterations run materialized-view DDL against the same database at once; iterations against
    // different databases, and every other quench phase, stay fully parallel. The retry stays as a
    // backstop for any residual transient contention.
    private static readonly ConcurrentDictionary<string, object> MaterializedViewPhaseLocks = new();

    private object MaterializedViewPhaseLock() =>
        MaterializedViewPhaseLocks.GetOrAdd($"{_server}\0{_databaseName}", _ => new object());

    internal void QuenchMaterializedViews(IDbCommand tableCommand)
    {
        SafeProgressLog("  Quenching materialized views");

        var updateFillFactor = _template.UpdateFillFactor.ToString().ToLowerInvariant();
        tableCommand.CommandText = $@"CALL ""SchemaSmith"".""MaterializedViewQuench""('{EscapeSqlLiteral(_product.Name)}', '{EscapeSqlLiteral(IterationMaterializedViewSchema)}', {SqlFlag(_whatIfOnly)}, {updateFillFactor}, '{EscapeSqlLiteral(_template.Name)}', '{EscapeSqlLiteral(_schemaName)}', {SqlFlag(_dropRemovedViews)}, {SqlFlag(_dropRemovedIndexes)}, {SqlFlag(_dropUnknownIndexes)}, {SqlFlag(CaptureWouldDrop)}, '{NamesAsJson(ViewsDeclaredElsewhere)}');";

        lock (MaterializedViewPhaseLock())
        {
            _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Materialized Views"), tableCommand.CommandText);
            ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
            _debugFileLocation = "";
        }
    }

    /// <summary>
    /// Whether the scheduled-event step runs at all.
    /// <para><b>An empty declaration still qualifies when by-absence removal is on</b>, and that is the
    /// whole point of this predicate. A product that used to own events and now declares none needs the
    /// pass to run against an empty declared set -- <see cref="QuenchEvents"/> falls through with a
    /// canonical <c>"[]"</c> for exactly that case. Gating the step on <c>Events.Count &gt; 0</c> made
    /// that fall-through unreachable, so removing the LAST declared event was a silent no-op: exit 0,
    /// nothing logged, and a live scheduled job still running in production. Removing one of TWO
    /// declared events always worked, which is what hid it.</para>
    /// <para>With the flag off and nothing declared this is still false, so the overwhelmingly common
    /// package -- which declares no events and does not set the flag -- pays no round trip.</para>
    /// </summary>
    internal static bool ShouldQuenchEvents(Platform platform, int declaredEventCount, bool dropRemovedEvents)
        => platform.GetBasePlatform() == Platform.MySQL && (declaredEventCount > 0 || dropRemovedEvents);

    /// <summary>
    /// Converges DECLARED scheduled events (MySQL/MariaDB). Scripted events in the same Events/ folder
    /// still run through the Objects slot untouched, so this is purely additive for existing packages.
    /// <para><b>This is the only quench that executes DDL from C# rather than inside the procedure, and
    /// it is not a style choice.</b> MySQL before 9.0 cannot PREPARE event DDL — both CREATE EVENT and DROP
    /// EVENT fail with 1295, "This command is not supported in the prepared statement protocol yet" —
    /// so a stored procedure cannot create an event on 8.4 and below. MariaDB and MySQL 9.0+ can, but writing to
    /// the lowest common denominator keeps ONE implementation for every supported version.</para>
    /// <para>All the decision-making still lives in SQL: the procedure compares, decides, and returns an
    /// ORDERED list of statements. This method is a dumb executor. The ownership and audit writes are
    /// part of that list, so if a CREATE fails execution stops and no ownership row is left claiming an
    /// event that does not exist.</para>
    /// </summary>
    internal void QuenchEvents(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return;
        var events = IterationEventSchema;
        // An empty/absent list is overwhelmingly the common case -- skip the round trip UNLESS we are
        // dropping events by absence, in which case a product that used to own events and now declares
        // none still needs the drop-by-absence pass to run against an empty declared set. Fall through
        // with a canonical "[]" so EventQuench drops the previously-owned events rather than silently
        // leaving them behind.
        if (string.IsNullOrWhiteSpace(events) || events.Trim() == "[]")
        {
            if (!DropRemovedEvents) return;
            events = "[]";
        }

        SafeProgressLog("  Quenching scheduled events");
        // The calls' literals are written for the default reading of a backslash. The events' own statements set the mode each event takes.
        using var sqlMode = MySqlSessionSettings.UseParseNeutralSqlMode(tableCommand);
        tableCommand.CommandText = "SET @ss_ev_session_mode = " + (sqlMode.Mode == sqlMode.Original ? "NULL" : $"'{sqlMode.Original}'");
        tableCommand.ExecuteNonQuery();
        if (DropRemovedEvents) SetEventsDeclaredElsewhere(tableCommand);
        events = MySqlEventBody.Capture(tableCommand, _databaseName, events, gate => GateAllows(tableCommand, gate), SafeProgressLogWarn);
        var whatIf = _whatIfOnly ? 1 : 0;
        var dropRemoved = DropRemovedEvents ? 1 : 0;
        tableCommand.CommandText =
            $"CALL SchemaSmith_EventQuench('{EscapeMySqlLiteral(_product.Name)}', '{EscapeMySqlLiteral(_databaseName)}', "
            + $"'{EscapeMySqlLiteral(events)}', {whatIf}, {dropRemoved}, '{EscapeMySqlLiteral(_template.Name)}')";
        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Events"), tableCommand.CommandText);

        // Read the whole list BEFORE executing any of it: the reader holds the connection, and the
        // statements below run on that same connection.
        var statements = new List<(string Statement, string TrialOf)>();
        using (var reader = tableCommand.ExecuteReader())
        {
            while (reader.Read())
                if (!reader.IsDBNull(0)) statements.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        foreach (var (statement, trialOf) in statements)
        {
            tableCommand.CommandText = statement;
            try
            {
                ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
            }
            catch (MySqlConnector.MySqlException e) when (e.Number == 1227 && statement.StartsWith("DROP EVENT", StringComparison.Ordinal))
            {
                throw new RunFailedException($"The server refused {statement}: {e.Message.Trim().TrimEnd('.')}. MySQL lets only an account with SYSTEM_USER "
                                             + "drop an event whose definer holds it. The event is unchanged. Deploy with an account that holds SYSTEM_USER, "
                                             + "or drop the event with one and deploy again.", e);
            }
            catch (MySqlConnector.MySqlException e) when (trialOf != null)
            {
                Quietly(() =>
                {
                    tableCommand.CommandText = "DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType = 'EVENT CHECK'";
                    tableCommand.ExecuteNonQuery();
                });
                throw new RunFailedException($"The server refused the new definition of event `{trialOf}`: {e.Message.Trim().TrimEnd('.')}. The event is unchanged.", e);
            }
        }
        _debugFileLocation = "";
    }

    /// <summary>
    /// Converges DECLARED domain types (PostgreSQL). Runs before tables: a column can be OF a domain.
    /// <para>Everything but the base type converges in place, without dropping the domain or touching a
    /// dependent column. A base-type change is refused by name inside the procedure — there is no
    /// <c>ALTER DOMAIN … TYPE</c>, so delivering it would mean dropping every column that uses it.</para>
    /// </summary>
    internal void QuenchDomainTypes(IDbCommand tableCommand)
    {
        if (_product.Platform != Platform.PostgreSQL) return;
        var types = IterationDomainTypeSchema;
        if (string.IsNullOrWhiteSpace(types) || types.Trim() == "[]") return;

        SafeProgressLog("  Quenching domain types");
        tableCommand.CommandText =
            $@"CALL ""SchemaSmith"".""DomainTypeQuench""('{EscapeSqlLiteral(_product.Name)}', '{EscapeSqlLiteral(types)}', {SqlFlag(_whatIfOnly)}, {SqlFlag(CaptureWouldDrop)});";
        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Domain Types"), tableCommand.CommandText);
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    /// <summary>
    /// Converges DECLARED enum types (PostgreSQL). Runs BEFORE tables: a column can be of an enum type,
    /// so the type has to exist first, and a value the package adds has to be there before a column
    /// default or check references it.
    /// </summary>
    internal void QuenchEnumTypes(IDbCommand tableCommand)
    {
        if (_product.Platform != Platform.PostgreSQL) return;
        var types = IterationEnumTypeSchema;
        if (string.IsNullOrWhiteSpace(types) || types.Trim() == "[]") return;

        SafeProgressLog("  Quenching enum types");
        tableCommand.CommandText =
            $@"CALL ""SchemaSmith"".""EnumTypeQuench""('{EscapeSqlLiteral(_product.Name)}', '{EscapeSqlLiteral(types)}', {SqlFlag(_whatIfOnly)});";
        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Enum Types"), tableCommand.CommandText);
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    /// <summary>
    /// Converges DECLARED sequences (PostgreSQL, MariaDB and SQL Server). Runs beside enum types, before tables: a column
    /// DEFAULT can draw from one, so the sequence has to exist before the table that references it.
    /// </summary>
    internal void QuenchSequences(IDbCommand tableCommand)
    {
        if (_product.Platform != Platform.PostgreSQL && _product.Platform != Platform.MariaDb && _product.Platform != Platform.SqlServer) return;
        var sequences = IterationSequenceSchema;
        if (string.IsNullOrWhiteSpace(sequences) || sequences.Trim() == "[]") return;

        SafeProgressLog("  Quenching sequences");
        if (_product.Platform == Platform.SqlServer)
        {
            // Always XML: sequences start at SQL Server 2012, and 2012-2016 cannot read JSON.
            var xml = ModelXmlSerializer.ToIngestXml(sequences, "Sequences", "Sequence");
            tableCommand.CommandText = $@"EXEC [SchemaSmith].[SequenceQuench] @ProductName = N'{EscapeSqlLiteral(_product.Name)}', @Sequences = N'{EscapeSqlLiteral(xml)}', @WhatIf = {SqlFlag(_whatIfOnly)};";
            _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Sequences"), tableCommand.CommandText);
            ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
            _debugFileLocation = "";
            return;
        }
        if (_product.Platform == Platform.MariaDb)
        {
            tableCommand.CommandText = $"CALL SchemaSmith_SequenceQuench('{EscapeMySqlLiteral(_databaseName)}', '{EscapeMySqlLiteral(sequences)}', {SqlFlag(_whatIfOnly)})";
            _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Sequences"), tableCommand.CommandText);
            ExecuteNonQueryHandlingMessages(tableCommand);
            _debugFileLocation = "";
            return;
        }
        tableCommand.CommandText =
            $@"CALL ""SchemaSmith"".""SequenceQuench""('{EscapeSqlLiteral(_product.Name)}', '{EscapeSqlLiteral(sequences)}', {SqlFlag(_whatIfOnly)});";
        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Sequences"), tableCommand.CommandText);
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    internal void QuenchIndexedViews(IDbCommand tableCommand)
    {
        // Note: Cross-product conflict detection (view owned by a different product) is handled
        // inside IndexedViewQuench.sql via THROW, mirroring PostgreSQL's ValidateMaterializedViewOwnership.
        // The standalone ValidateIndexedViewOwnership.sql and FixupIndexedViewOwnership.sql procedures
        // serve a different purpose: they find/adopt *untagged* indexed views (created outside SchemaSmith).
        // They are deployed to the database by ForgeKindler for manual/diagnostic use but are not called
        // during the quench flow — untagged views are simply left alone (the quench creates new views
        // rather than adopting existing ones).
        SafeProgressLog("  Quenching indexed views");

        // Validate required clustered index before attempting quench
        foreach (var iv in _template.IndexedViews)
        {
            if (!iv.Indexes.Any(i => i.Clustered && i.Unique))
                throw new Exception($"Indexed view {iv.Schema}.{iv.Name} requires a unique clustered index");
        }

        // Pass ALL indexed views to the proc; ShouldApplyExpression is evaluated per-target
        // server-side (mirroring PostgreSQL materialized views), so no C# pre-filtering.
        // Route through the iteration-aware schema string so {{SchemaName}} substitution
        // (schema templates) is already applied; for regular templates it's the full set verbatim.
        var viewSchema = _ingestEncoding == IngestEncoding.Xml ? IterationIndexedViewXml : IterationIndexedViewSchema;
        var updateFillFactor = _template.UpdateFillFactor.ToString().ToLowerInvariant();
        // B5 fix: thread @TemplateName + @SchemaName so the existing-views lookup in the proc
        // is scoped to the iteration's schema. Regular templates pass @SchemaName = '' and the
        // proc falls through to today's all-schemas behavior.
        tableCommand.CommandText = $@"EXEC [SchemaSmith].[IndexedViewQuench] @ProductName = '{EscapeSqlLiteral(_product.Name)}', @IndexedViewSchema = '{EscapeSqlLiteral(viewSchema)}', @WhatIf = {SqlFlag(_whatIfOnly)}, @UpdateFillFactor = {updateFillFactor}, @TemplateName = N'{EscapeSqlLiteral(_template.Name)}', @SchemaName = N'{EscapeSqlLiteral(_schemaName)}', @DropViewsRemovedFromProduct = {SqlFlag(_dropRemovedViews)}, @DropIndexesRemovedFromProduct = {SqlFlag(_dropRemovedIndexes)}, @DropUnknownIndexes = {SqlFlag(_dropUnknownIndexes)}, @CaptureWouldDrop = {SqlFlag(CaptureWouldDrop)}{(ViewsDeclaredElsewhere.Count == 0 ? "" : $", @ViewsDeclaredElsewhere = N'{NamesAsXml(ViewsDeclaredElsewhere)}'")};";

        _debugFileLocation = LogSqlScript(GetDebugFileName("Quench Indexed Views"), tableCommand.CommandText);
        ExecuteNonQueryHandlingMessages(tableCommand, retryOnDeadlock: true);
        _debugFileLocation = "";
    }

    /// <summary>
    /// Build the SQL Server table working set in two phases so the model travels as a parameter rather
    /// than as a string literal inside the batch.
    /// <para>
    /// A large product ships tens of megabytes of table JSON. Inlined, SQL Server had to lex and parse
    /// all of it as part of the batch on every work unit, and cache a plan keyed by the entire text.
    /// Sent as a parameter it is data: the batch is the script alone, and the same script text is reused
    /// across databases instead of producing one cache entry per payload.
    /// </para>
    /// <para>
    /// The split is what makes that legal. Any parameterized command goes through sp_executesql, and a
    /// temp table created inside that nested scope dies when it returns — the working set would vanish
    /// before MissingTableAndColumnQuench ever saw it. So phase A creates the tables in an
    /// unparameterized batch, putting them in the session scope, and phase B, parameterized, only ever
    /// INSERTs into tables that already exist.
    /// </para>
    /// </summary>
    private void PrepareSqlServerTableIngest(IDbCommand command, string updateFillFactor)
    {
        var (createTables, fillTables) = ForgeKindler.GetParseTableJsonPhases(Platform.SqlServer);
        var tableJson = IterationTableSchema;
        var quench = SqlServerExpressionMapAdopt + $"EXEC [{Identifier.EscapeDelimited(_databaseName, _product.Platform)}].SchemaSmith.MissingTableAndColumnQuench @WhatIf = {SqlFlag(_whatIfOnly)}";

        // The debug artifact stays replayable, which means it stays whole: the undivided script with the
        // payload inlined, exactly the text this path used to execute. Splitting the execution should not
        // cost anyone the ability to paste the failing run into a query window. Written before either
        // phase runs, so a failure in the first one still leaves the artifact that explains it.
        _debugFileLocation = LogSqlScript(GetDebugFileName("Parse Table Json"), $@"
DECLARE @TableDefinitions VARCHAR(MAX)= '{EscapeSqlLiteral(tableJson)}',
        @UpdateFillFactor BIT = {updateFillFactor}
{ForgeKindler.GetParseTableJsonScript(Platform.SqlServer)}
{SqlServerCdcRotateTable}
{SqlServerExpressionMapAdoptUndoTable}
{SqlServerPreflight}
{quench}");

        ClearParameters(command);
        command.CommandText = createTables + Environment.NewLine + SqlServerCdcRotateTable + SqlServerExpressionMapAdoptUndoTable;
        // Retried like every other step: these reads and creates now contend with concurrent DDL for
        // real locks, where the dirty read they replaced waited for nothing.
        ExecuteNonQueryHandlingMessages(command, retryOnDeadlock: true);


        // @v_SQL is re-declared because variables, unlike temp tables, do not cross a batch boundary.
        command.CommandText = $@"
DECLARE @v_SQL NVARCHAR(MAX) = ''
SET NOCOUNT ON
{fillTables}
{SqlServerPreflight}
{quench}";

        // AnsiString with Size -1 is VARCHAR(MAX) -- the type the inlined literal had. Left to infer,
        // the provider would size it at 8000 and silently truncate every model bigger than that.
        var payload = command.CreateParameter();
        payload.ParameterName = "@TableDefinitions";
        payload.Value = tableJson;
        payload.DbType = DbType.AnsiString;
        payload.Size = -1;
        command.Parameters.Add(payload);

        var fillFactor = command.CreateParameter();
        fillFactor.ParameterName = "@UpdateFillFactor";
        fillFactor.Value = _template.UpdateFillFactor;
        fillFactor.DbType = DbType.Boolean;
        command.Parameters.Add(fillFactor);
    }

    #endregion

    #region MySQL Temp Tables

    internal string WithPayloadInlined(string commandText, string tableJson) => commandText.Replace("@tableJson", Literal(tableJson));

    private void ParseMySqlTableJson(IDbCommand command)
    {
        // The iteration's payload: it carries the engine tokens ({{ServerMajorVersion}}) as well as the user's.
        var tableJson = !string.IsNullOrEmpty(IterationTableSchema)
            ? IterationTableSchema
            : JsonHelper.SerializeAll(_template.Tables);
        // The scope tells the catalog reads what this deploy declares, so a table another session's DDL holds that the
        // deploy cannot act on is left out instead of waited for (SchemaSmith_FirstRelevantSkip). Only this caller sets it.
        PrepareParameterizedTableJson(command,
            $"SET @ss_skip_scope_product = '{EscapeMySqlLiteral(_product.Name)}', @ss_skip_scope_db = '{EscapeMySqlLiteral(_databaseName)}'; "
            + $"CALL SchemaSmith_ParseTableJson('{EscapeMySqlLiteral(_databaseName)}', @tableJson)",
            tableJson, "Parse Table Json");
    }

    /// <summary>
    /// Run a shred whose payload is bound as a parameter rather than escaped into the statement text.
    /// <para>
    /// The debug artifact is written with the payload inlined, so it stays replayable: a parameterized
    /// statement pasted into a query window without its arguments is not much use to whoever is chasing
    /// the failure the artifact exists to explain.
    /// </para>
    /// </summary>
    private void PrepareParameterizedTableJson(IDbCommand command, string commandText, string tableJson, string debugName)
    {
        command.CommandText = commandText;
        _debugFileLocation = LogSqlScript(GetDebugFileName(debugName),
            WithPayloadInlined(commandText, tableJson));

        ClearParameters(command);
        AddJsonParameter(command, "@tableJson", tableJson);
        try
        {
            ExecuteNonQueryHandlingMessages(command, retryOnDeadlock: true);
        }
        finally
        {
            // The command is pooled and every later step reuses it, so the payload must not outlive this
            // call -- including down the error path, where the next thing to touch it is failure handling.
            ClearParameters(command);
        }
    }

    private static bool MySqlTempTablesExist(IDbCommand command)
    {
        try
        {
            command.CommandText = "SELECT COUNT(*) FROM _SchemaSmith_Tables";
            command.ExecuteScalar();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void CleanupMySqlTempTables(IDbCommand command)
    {
        try
        {
            command.CommandText = @"
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Tables;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Columns;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Indexes;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ForeignKeys;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CheckConstraints;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_DeferredSkips;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_KnownRelevantSkips;
                DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LivePlacement;
                SET @ss_skip_scope_product = NULL, @ss_skip_scope_db = NULL, @ss_exempt_held = NULL;";
            command.ExecuteNonQuery();
            // The same end the combined SchemaSmith_TableQuench gives its scope, so the two paths cannot drift apart.
            command.CommandText = "CALL SchemaSmith_ClearSkipScope()";
            command.ExecuteNonQuery();
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static void AddJsonParameter(IDbCommand command, string name, string json)
    {
        var param = command.CreateParameter();
        param.ParameterName = name;
        param.Value = json;
        param.DbType = DbType.String;
        command.Parameters.Add(param);
    }

    private static void ClearParameters(IDbCommand command)
    {
        command.Parameters.Clear();
    }

    #endregion

    #region Connection and Execution

    // A table step reads the temp tables the parse step built on the same connection, so its file alone fails on a missing
    // temp table; the file says what has to run first.
    internal const string ParsedTablesNote = "-- Reads the temp tables the Parse Table Json step builds: run that step's file first, in the same session.";

    private static string ReadsTheParsedTables(string sql) => ParsedTablesNote + Environment.NewLine + sql;

    // A connect that stalled said only "The operation has timed out", under "Begin Quench", naming neither the target nor
    // that it was the connect.
    internal static string ConnectFailure(Platform platform, string server, string database, string user, string reason) =>
        ProductQuench.ConnectFailure(platform, server, $" [Database: {database}]", user, reason);

    // Not wrapped: the lost-connection classifier walks inner exceptions and would call a failed connect a mid-run drop.
    private RunFailedException ConnectFailed(IDbConnection connection, Exception e, IConfigurationRoot config)
    {
        connection.Dispose();
        _errorLog.Error($"Could not connect to {_databaseName} on {_server}", e);
        return new RunFailedException(ConnectFailure(_product.Platform, _server, _databaseName, config[SettingsKeys.Target.User], e.Message));
    }

    // Commands on a connection that reports SQL Server user errors as messages: an error must still fail the statement.
    /// <summary>
    /// The four lanes of a tier-1 drift check, on the one connection: each behaves as its own connection would have -- the
    /// object lane and kindling take SQL Server errors as errors rather than messages, and kindling's messages are muted.
    /// </summary>
    private (IDbCommand Main, IDbCommand Table, IDbCommand Objects, IDbCommand Silent) DriftLanes(IDbConnection connection, IDbCommand mainCommand,
        bool sqlServer)
    {
        var tx = _driftTransaction;
        if (sqlServer && connection is SqlConnection sql)
            return (mainCommand,
                CheckServerErrors(Timeouts.NewCommand(connection)),
                new DriftLaneCommand(Timeouts.NewCommand(connection), tx,
                    () => sql.FireInfoMessageEventOnUserErrors = false, () => sql.FireInfoMessageEventOnUserErrors = true),
                new DriftLaneCommand(Timeouts.NewCommand(connection), tx,
                    () => { sql.FireInfoMessageEventOnUserErrors = false; _muteServerMessages = true; },
                    () => { sql.FireInfoMessageEventOnUserErrors = true; _muteServerMessages = false; }));
        return (new DriftLaneCommand(mainCommand, tx),
            new DriftLaneCommand(Timeouts.NewCommand(connection), tx),
            new DriftLaneCommand(Timeouts.NewCommand(connection), tx),
            new DriftLaneCommand(Timeouts.NewCommand(connection), tx, () => _muteServerMessages = true, () => _muteServerMessages = false));
    }

    private RunFailedException HelperDatabaseUnusable(Exception e) =>
        new($"Target:DriftHelperDatabase '{_driftHelperDatabase}' cannot be used: {e.Message} It must be an existing database the drift account owns; "
            + "SchemaQuench does not create it.");

    private void RollBackDrift()
    {
        try
        {
            _driftTransaction.Control(DriftTransaction.RollbackStatement(_product.Platform.GetBasePlatform() == Platform.SqlServer));
        }
        catch (DbException e)
        {
            // The connection's end rolls it back anyway; say so rather than hide it.
            lock (_lockObject) _progressLog.Warn($"{LogPrefix} The drift check's transaction could not be rolled back explicitly ({e.Message}); closing the connection rolls it back.");
        }
        _driftTransaction = null;
    }

    private IDbCommand CheckServerErrors(IDbCommand command) =>
        _product.Platform.GetBasePlatform() == Platform.SqlServer ? new ServerErrorCheckingCommand(command, TakeCapturedServerError) : command;

    private Exception TakeCapturedServerError()
    {
        var error = _infoMessageException;
        _infoMessageException = null;
        return error;
    }

    private IDbConnection GetConnection(bool fireInfoMessageEventOnUserErrors = true, bool ignoreInfoMessages = false, string database = null,
        bool startStatusMonitor = true)
    {
        var databaseName = database ?? _databaseName;
        var config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
        var connectionStringOverride = CommandLineParser.ValueOfSwitch("ConnectionString", null);
        // A secondary server takes the override with its own server name (B18): as given, it deployed the secondary's
        // databases on the primary.
        if (!string.IsNullOrEmpty(connectionStringOverride)
            && !string.Equals(_server, ProductQuench.PrimaryServer(config), StringComparison.OrdinalIgnoreCase))
            connectionStringOverride = ConnectionString.RetargetServer(connectionStringOverride, _server, _product.Platform);
        var connectionString = string.IsNullOrEmpty(connectionStringOverride)
            ? TargetConnectionString.Build(_product.Platform, _server, databaseName, config)
            : ConnectionString.RetargetDatabase(connectionStringOverride, databaseName, _product.Platform);
        var factory = DbConnectionFactory.ForPlatform(_product.Platform);
        var connection = factory.GetDbConnection(connectionString);

        // Platform-specific message handling
        if (!ignoreInfoMessages)
        {
            switch (_product.Platform.GetBasePlatform())
            {
                case Platform.SqlServer when connection is SqlConnection sqlConnection:
                    sqlConnection.InfoMessage += OnSqlServerInfoMessage;
                    sqlConnection.FireInfoMessageEventOnUserErrors = fireInfoMessageEventOnUserErrors;
                    break;
                case Platform.PostgreSQL when connection is NpgsqlConnection pgConnection:
                    pgConnection.Notice += OnPostgreSqlNotice;
                    break;
            }
        }

        try
        {
            connection.Open();
        }
        catch (DbException e)
        {
            throw ConnectFailed(connection, e, config);
        }
        catch (TimeoutException e)
        {
            throw ConnectFailed(connection, e, config);
        }
        catch (InvalidOperationException e)
        {
            throw ConnectFailed(connection, e, config);
        }

        PrepareSession(connection, connectionString, config, startStatusMonitor);
        return connection;
    }

    // What a session holds and a new one lacks: the lock timeout, the unsupported-feature policy, and the step-message
    // monitor that reads by session id. Run when a connection opens, and again when a MySQL-family script leaves the deploy
    // on a new session (stopped at the limit, or reconnected after 4031).
    private void PrepareSession(IDbConnection connection, string connectionString, IConfigurationRoot config, bool startStatusMonitor)
    {
        // Before anything else runs on the connection, so it bounds the procedures as well as the scripts (H2).
        Timeouts.ApplyLockTimeout(connection, _product.Platform);

        // PostgreSQL: set the unsupported-feature policy on every convergence connection (built directly to
        // the target database, so no ChangeDatabase resets the session) via a GUC that works on every PG
        // version; version-gated emit sites read it via SchemaSmith.UnsupportedFeaturePolicy() to choose
        // degrade-with-warning (default) vs abort. SQL Server bakes the same policy into the helper function
        // at kindle time instead (dropping the 2016+ sp_set_session_context transport, unavailable on a
        // genuine old binary) — see the KindleTheForge call in Execute. MySQL/MariaDB use a session
        // variable that works on every version (mirroring @schemasmith_version_override).
        // The SQL helper defaults to 'warn', so only an explicit 'fail' matters.
        if (_product.Platform.GetBasePlatform() == Platform.PostgreSQL)
        {
            var policy = ProductQuench.ResolveUnsupportedFeaturePolicy(config);
            using var policyCmd = Timeouts.NewCommand(connection);
            policyCmd.CommandText = $"SET schemasmith.unsupported_policy = '{policy}'";
            policyCmd.ExecuteNonQuery();
        }
        else if (_product.Platform.GetBasePlatform() == Platform.MySQL)
        {
            var policy = ProductQuench.ResolveUnsupportedFeaturePolicy(config);
            using var policyCmd = Timeouts.NewCommand(connection);
            policyCmd.CommandText = $"SET @schemasmith_unsupported_policy = '{policy}'";
            policyCmd.ExecuteNonQuery();
        }

        // MySQL: start status message monitor
        if (startStatusMonitor && _product.Platform.GetBasePlatform() == Platform.MySQL && _statusMonitor == null)
        {
            try
            {
                using var sessionCmd = Timeouts.NewCommand(connection);
                sessionCmd.CommandText = "SELECT CONNECTION_ID()";
                var sessionId = Convert.ToInt64(sessionCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                _statusMonitorConnectionString = connectionString;
                _statusMonitor = new StatusMessageMonitor(connectionString, sessionId, msg => LogServerMessage($"    {msg}"),
                    sessionConnection: connection, warn: msg => _progressLog.Warn(msg),
                    table: _driftHelperDatabase == null ? "SchemaSmith_StatusMessages" : DriftHelperDatabase.Qualify("SchemaSmith_StatusMessages", _driftHelperDatabase),
                    commandTimeoutSeconds: Timeouts.CommandTimeoutSeconds);
            }
            catch (DbException e)
            {
                _progressLog.Warn($"The database's step messages cannot be read ({e.Message}); this run's log has none of them.");
            }
        }

    }

    private string _statusMonitorConnectionString;

    private void RenewSession(IDbCommand command)
    {
        if (command.Connection is not { State: ConnectionState.Open } connection) return;
        var hadMonitor = _statusMonitor != null;
        if (hadMonitor)
        {
            _statusMonitor.Flush();
            _statusMonitor.Dispose();
            _statusMonitor = null;
        }
        PrepareSession(connection, _statusMonitorConnectionString, FactoryContainer.ResolveOrCreate<IConfigurationRoot>(), hadMonitor);
        LiveDeploySessions.Refresh(connection);
    }

    // Bounded retry policy for deadlock victims — defense-in-depth. Internal (not const) so tests
    // can shrink the delay/attempts. The PostgreSQL convergence-proc deadlock that originally
    // motivated this is now prevented at the SQL level (MissingIndexesAndConstraintsQuench reads
    // pg_catalog instead of materialising information_schema.columns); retry remains to cover
    // residual cross-iteration contention such as SQL Server IndexedViewQuench. The convergence
    // procs are idempotent (recompute desired-vs-existing every run), so a victim re-converges cleanly.
    // How many times a statement that lost a deadlock or timed out waiting for a lock is tried (Target:ContentionRetryAttempts).
    internal int ContentionRetryAttempts
    {
        get => _contentionRetryAttempts ?? Timeouts.ContentionRetryAttempts;
        set => _contentionRetryAttempts = value;
    }
    private int? _contentionRetryAttempts;
    internal int DeadlockRetryBaseMs = 100;

    /// <param name="retryOnDeadlock">
    /// When <c>true</c>, a deadlock-victim failure is retried (bounded, with backoff). Only pass
    /// <c>true</c> for idempotent convergence procs (table/index/constraint/FK/view quenches) —
    /// never for run-once migrations or arbitrary user scripts, whose re-execution isn't safe.
    /// </param>
    internal void ExecuteNonQueryHandlingMessages(IDbCommand command, bool retryOnDeadlock = false)
    {
        if (retryOnDeadlock) RetryOnContention(() => ExecuteNonQueryOnce(command), command.Connection);
        else
        {
            _lastAttempts = 1;
            ExecuteNonQueryOnce(command);
        }
    }

    /// <summary>
    /// Runs idempotent work again when it lost a deadlock or timed out waiting for another session's lock, up to
    /// <see cref="ContentionRetryAttempts"/> times with backoff. A statement that had to wait is recorded for the summary.
    /// On MySQL and MariaDB a catalog read that skipped a table another session's DDL holds (1684) is answered by waiting
    /// on that table's lock on <paramref name="connection"/>, as long as a lock wait lasts, and does not use up an attempt.
    /// </summary>
    internal void RetryOnContention(Action work, IDbConnection connection = null)
    {
        var outer = _retryingContention;
        _retryingContention = true;
        try { RetryOnContentionCore(work, connection); }
        finally { _retryingContention = outer; }
    }

    private bool _retryingContention;

    private void RetryOnContentionCore(Action work, IDbConnection connection)
    {
        var attempt = 0;
        var skippedTableWaits = 0;
        var opened = connection is { State: ConnectionState.Open } ? connection : null;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            attempt++;
            _lastAttempts = attempt;
            try
            {
                work();
                if (attempt > 1 || skippedTableWaits > 0) RecordLockWait(attempt + skippedTableWaits, waited.ElapsedMilliseconds, "succeeded");
                return;
            }
            // Contention arrives as the provider's error, or on SQL Server as an error message on the connection.
            catch (DbException ex) when (DeadlockClassifier.IsRetryableContention(ex))
            {
                // Npgsql closes the connection on some errors; a second attempt would hide the error behind "Connection is not open".
                if (opened is { State: not ConnectionState.Open }) throw;
                if (WaitOutSkippedTable(ex, connection, ref skippedTableWaits, attempt, waited))
                {
                    attempt--;
                    continue;
                }
                if (!WaitBeforeRetry(attempt, waited)) throw;
            }
        }
    }

    // True when the error was a skipped table that is now free to read again. A skip that cannot be traced to a table, or
    // whose wait lost a deadlock, falls back to the ordinary bounded retry. The attempt limit still caps how many skips
    // in a row are waited out, so a stream of DDL on one table after another cannot keep the step going for ever.
    private bool WaitOutSkippedTable(DbException ex, IDbConnection connection, ref int skippedTableWaits, int attempt, Stopwatch waited)
    {
        if (connection == null || _product.Platform.GetBasePlatform() != Platform.MySQL || !SkippedTableWait.IsSkippedTable(ex)) return false;
        var table = SkippedTableWait.Identify(connection, ex, _databaseName);
        if (table == null) return false;
        if (skippedTableWaits >= ContentionRetryAttempts)
        {
            RecordLockWait(attempt + skippedTableWaits, waited.ElapsedMilliseconds, "failed");
            throw new SkippedTableKeptChangingException(table, skippedTableWaits, ex);
        }
        // A table that cannot be opened reads like a skipped one: it is looked at before any wait is announced.
        var probe = SkippedTableWait.Probe(connection, table);
        switch (probe.Outcome)
        {
            case SkippedTableProbeOutcome.Unopenable:
                SetAsideUnopenable(connection, table, probe.Error);
                return true;
            case SkippedTableProbeOutcome.Deadlock:
                return false;
            case SkippedTableProbeOutcome.Free:
            case SkippedTableProbeOutcome.Gone:
                skippedTableWaits++;
                return true;
        }
        skippedTableWaits++;
        SafeProgressLog($"    {table.Database}.{table.Table} is being changed by another session; waiting for it before reading the catalog again " +
                        $"(for up to {SkippedTableWait.SessionLockWaitSeconds(connection).ToString(CultureInfo.InvariantCulture)} seconds, this session's lock wait" +
                        $"{(Timeouts.CommandTimeoutSeconds > 0 ? $", or the {Timeouts.CommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}-second command timeout if that ends first" : "")})");
        try
        {
            if (SkippedTableWait.WaitForTable(connection, table, Timeouts.CommandTimeoutSeconds) == SkippedTableWaitOutcome.Deadlock) return false;
        }
        catch (SkippedTableWaitTimeoutException)
        {
            RecordLockWait(attempt, waited.ElapsedMilliseconds, "failed");
            throw;
        }
        return true;
    }

    private readonly HashSet<string> _unopenableSetAside = new(StringComparer.OrdinalIgnoreCase);

    // A table that cannot be opened is never answered as absent. The deploy stops when it would act on it; otherwise the
    // kindled catalog reads leave it out for the rest of the session, as released versions read past it, and one warning
    // names it. A step that raises for it again is reading it, so that stops the deploy too.
    private void SetAsideUnopenable(IDbConnection connection, SkippedTable table, DbException error)
    {
        var engine = error?.Message.TrimEnd('.') ?? "the engine gave no reason";
        var needs = WhyThisDeployNeeds(connection, table.Table);
        if (needs != null || !_unopenableSetAside.Add(table.Table))
            throw new RunFailedException($"{table.Database}.{table.Table} cannot be opened: {engine}. {needs ?? "A step of this deploy reads it"}, so the "
                                         + "deploy cannot go on without it. Repair or drop the table, then deploy again.");
        SkippedTableWait.RecordUnopenable(connection, table);
        lock (_lockObject) _progressLog.Warn($"{LogPrefix} {table.Database}.{table.Table} cannot be opened ({engine}). This deploy does not act on it, so it goes on without reading it.");
    }

    private string WhyThisDeployNeeds(IDbConnection connection, string table)
    {
        bool Names(string declared) => !string.IsNullOrEmpty(declared) && string.Equals(TableVisibilityCheck.Unquote(declared), table, StringComparison.OrdinalIgnoreCase);
        if (_template.Tables.Any(t => Names(t.Name))) return "The package declares it";
        if (_template.Tables.Any(t => Names(t.OldName))) return "The package renames a table from it";
        if (_template.Tables.Any(t => t.DataDeliveries.Any(d => (d.MergeType ?? "").Contains("Delete", StringComparison.OrdinalIgnoreCase))))
            return "The package delivers data with a MergeType that deletes, and it could hold a foreign key into a delivered table";
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SchemaSmith_ProductOwnership WHERE ObjectType = 'TABLE' AND ProductName = @product "
                              + "AND SchemaSmith_IdentifierKey(ObjectName) = SchemaSmith_IdentifierKey(@table) AND SchemaSmith_IdentifierKey(ObjectSchema) = SchemaSmith_IdentifierKey(@database)";
        AddParameter(command, "@product", _product.Name);
        AddParameter(command, "@table", table);
        AddParameter(command, "@database", _databaseName);
        try
        {
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0 ? "This product deployed it, so a release that removes it acts on it" : null;
        }
        catch (DbException)
        {
            return "Whether this product owns it could not be read";
        }
    }

    // A template with no table runs no table step, so the tables this product deployed here and no template declares any more
    // stay. One line names them; a package that never held tables here says nothing.
    internal void WarnTablesKeptWithoutTableStep(IDbCommand command)
    {
        var kept = ProductObjectsHere(command, "TABLE")
            .Where(t => !IsDeclaredByATemplate(t.Schema, t.Name))
            .Select(t => _product.Platform.GetBasePlatform() == Platform.SqlServer ? $"[{t.Schema}].[{t.Name}]" : $"{t.Schema}.{t.Name}")
            .ToList();
        if (kept.Count == 0) return;
        lock (_lockObject)
            _progressLog.Warn($"{LogPrefix} Template {_template.Name} declares no table, so it runs no table step and drops none: "
                              + $"{string.Join(", ", kept)} {(kept.Count == 1 ? "stays" : "stay")}, although this product deployed "
                              + $"{(kept.Count == 1 ? "it" : "them")} and no template declares {(kept.Count == 1 ? "it" : "them")}. "
                              + "Drop by hand what is meant to go, or remove a table while the template still declares another.");
    }

    // Only what the drop by absence would have reached: with its setting off, or in a schema this template declares no table in, a
    // table stays whatever the other template matches.
    internal void ReportWhatStaysForUnmatched(IDbCommand command)
    {
        var platform = _product.Platform.GetBasePlatform();
        var comparison = platform == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var schemas = _template.Tables.Select(t => TableVisibilityCheck.Unquote(TableScope.SchemaOf(t).Replace(SchemaDefaultResolver.SchemaNameToken, _schemaName ?? ""))).ToList();
        foreach (var kind in DeclaredByUnmatchedOnly.GroupBy(d => d.Kind).Where(k => k.Key == "TABLE" ? _dropRemovedTables : DropRemovedEvents))
        {
            foreach (var (schema, name) in ProductObjectsHere(command, kind.Key))
            {
                if (kind.Key == "TABLE" && platform != Platform.MySQL && !schemas.Exists(s => string.Equals(s, schema, comparison))) continue;
                var declared = kind.FirstOrDefault(d => string.Equals(SubstituteVersionTokens(d.Name), name, comparison) && (platform == Platform.MySQL || string.Equals(d.Schema, schema, comparison)));
                if (declared == null) continue;
                var shown = platform switch { Platform.SqlServer => $"[{schema}].[{name}]", Platform.MySQL => name, _ => $"{schema}.{name}" };
                FoundForUnmatched?.Invoke(declared.Template, $"{kind.Key.ToLowerInvariant()} {shown} in database {_databaseName}");
            }
        }
    }

    // A schema template's table lands in each tenant's schema, and MySQL's tables name none, so there the name alone decides.
    private bool IsDeclaredByATemplate(string schema, string name)
    {
        var comparison = _product.Platform == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return _packageTables.Any(p => string.Equals(p.Name, name, comparison)
                                       && (string.IsNullOrEmpty(p.Schema) || p.Schema.Contains("{{") || _product.Platform.GetBasePlatform() == Platform.MySQL
                                           || string.Equals(p.Schema, schema, comparison)));
    }

    private List<(string Schema, string Name)> ProductObjectsHere(IDbCommand command, string kind)
    {
        var db = Identifier.EscapeDelimited(_databaseName, _product.Platform);
        command.Parameters.Clear();
        command.CommandText = _product.Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $@"SELECT s.name, t.name FROM [{db}].sys.tables t JOIN [{db}].sys.schemas s ON s.schema_id = t.schema_id
JOIN [{db}].sys.extended_properties ep ON ep.class = 1 AND ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = 'ProductName'
WHERE CAST(CAST(ep.value AS NVARCHAR(4000)) AS VARBINARY(8000)) = CAST(@product AS VARBINARY(8000)) AND t.name NOT LIKE 'MSSQL[_]DroppedLedger%'
  AND NOT EXISTS (SELECT 1 FROM [{db}].sys.extended_properties px WHERE px.class = 1 AND px.major_id = t.object_id AND px.minor_id = 0
                   AND px.name = 'PreventDrop' AND CAST(px.value AS NVARCHAR(100)) = 'true')
ORDER BY s.name, t.name",
            Platform.PostgreSQL => @"SELECT po.""Schema"", po.""TableName"" FROM ""SchemaSmith"".""ProductOwnership"" po
JOIN pg_catalog.pg_namespace n ON n.nspname = po.""Schema""
JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = po.""TableName"" AND c.relkind IN ('r', 'p')
WHERE to_regclass('""SchemaSmith"".""ProductOwnership""') IS NOT NULL AND po.""IndexName"" IS NULL AND po.""ProductName"" = @product
  AND NOT COALESCE(po.""PreventDrop"", FALSE)
ORDER BY 1, 2",
            _ => $@"SELECT po.ObjectSchema, po.ObjectName FROM SchemaSmith_ProductOwnership po
WHERE po.ObjectType = '{kind}' AND CAST(po.ProductName AS BINARY) = CAST(@product AS BINARY) AND COALESCE(po.PreventDrop, 0) = 0
  AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(DATABASE())
  AND EXISTS ({(kind == "EVENT"
    ? "SELECT 1 FROM information_schema.EVENTS t WHERE t.EVENT_SCHEMA = DATABASE() AND SchemaSmith_IdentifierKey(t.EVENT_NAME)"
    : "SELECT 1 FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = DATABASE() AND t.TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED') AND SchemaSmith_IdentifierKey(t.TABLE_NAME)")} = SchemaSmith_IdentifierKey(po.ObjectName))
ORDER BY po.ObjectName"
        };
        AddParameter(command, "@product", _product.Name);
        var tables = new List<(string, string)>();
        if (!HelperTableExists(command)) return tables;
        using var reader = command.ExecuteReader();
        while (reader.Read()) tables.Add((reader.GetString(0), reader.GetString(1)));
        return tables;
    }

    // Ownership lives in a kindled table outside SQL Server; a database this product never deployed to has none.
    private bool HelperTableExists(IDbCommand command)
    {
        if (_product.Platform.GetBasePlatform() == Platform.SqlServer) return true;
        using var probe = command.Connection.CreateCommand();
        probe.Transaction = command.Transaction;
        probe.CommandText = _product.Platform.GetBasePlatform() == Platform.PostgreSQL
            ? @"SELECT COUNT(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'SchemaSmith' AND c.relname = 'ProductOwnership'"
            : "SELECT COUNT(*) FROM information_schema.ROUTINES r WHERE r.ROUTINE_SCHEMA = DATABASE() AND r.ROUTINE_NAME = 'SchemaSmith_IdentifierKey' "
              + "AND EXISTS (SELECT 1 FROM information_schema.TABLES t WHERE t.TABLE_SCHEMA = DATABASE() AND t.TABLE_NAME = 'SchemaSmith_ProductOwnership')";
        return Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static void AddParameter(IDbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // False when the attempts are spent: the wait is recorded as failed and the caller rethrows.
    private bool WaitBeforeRetry(int attempt, Stopwatch waited)
    {
        // SQL Server rolls a deadlock victim's whole transaction back, so inside tier-1 --Drift's a retry would run outside it.
        if (_driftInTransaction && _product.Platform.GetBasePlatform() == Platform.SqlServer) return false;
        if (attempt >= ContentionRetryAttempts)
        {
            RecordLockWait(attempt, waited.ElapsedMilliseconds, "failed");
            return false;
        }
        var delayMs = DeadlockBackoffMs(attempt);
        SafeProgressLog(
            $"    Waiting on another session (deadlock or lock timeout); retrying " +
            $"(attempt {attempt + 1} of {ContentionRetryAttempts}){(delayMs > 0 ? $" after {delayMs} ms" : "")}");
        if (delayMs > 0) Thread.Sleep(delayMs);
        return true;
    }

    private void RecordLockWait(int attempts, long waitedMs, string outcome) =>
        Contention?.Record(new LockWait(LogPrefix, _currentStep ?? "", attempts, waitedMs, outcome));

    /// <summary>The run's record of statements that waited on another session; reported in the summary.</summary>
    internal ContentionLog Contention { get; init; }

    // The step running now, and how many attempts its last contention-retried statement took: the failure message names both.
    private string _currentStep;
    private int _lastAttempts = 1;

    // "Full jitter" exponential backoff (sleep uniformly in [0, capped-exponential]). If several
    // iterations do deadlock at once, full jitter de-synchronises them far better than
    // fixed-delay-plus-small-jitter, so retries don't re-collide in lockstep.
    private int DeadlockBackoffMs(int attempt)
    {
        if (DeadlockRetryBaseMs <= 0) return 0;
        var capped = Math.Min(DeadlockRetryBaseMs * (1 << Math.Min(attempt - 1, 5)), 2000);
        return Random.Shared.Next(0, capped + 1);
    }

    private void ExecuteNonQueryOnce(IDbCommand command)
    {
        _infoMessageException = null;

        if (_product.Platform.GetBasePlatform() == Platform.MySQL)
        {
            try
            {
                command.ExecuteNonQuery();
                _statusMonitor?.Flush();
            }
            catch
            {
                _statusMonitor?.Flush();
                throw;
            }
        }
        else
        {
            command.ExecuteNonQuery();
            if (_infoMessageException != null) throw _infoMessageException;
        }
    }

    // #576: only with WriteDebugSql. This ran before every generated step of every deploy, so every run left a file per
    // step in ArtifactPath, the working folder by default.
    private string LogSqlScript(string name, string sql)
    {
        if (!DebugSql.Enabled) return "";
        try
        {
            var dir = ResolveArtifactDirectory();
            DirectoryWrapper.GetFromFactory().CreateDirectory(dir);
            var path = Path.Combine(dir, name);
            FileWrapper.GetFromFactory().WriteAllText(path, ResolvedSqlArtifactWriter.WithOwner(DebugSqlOwner, sql));
            return path;
        }
        catch (Exception ex)
        {
            SafeProgressLog($"    Could not write debug SQL artifact '{name}': {ex.Message}");
            return "";
        }
    }

    #endregion

    #region Script Quenching

    internal void QuenchDatabaseObjectsWithCheckpoint(IDbCommand destCmd, List<SqlScript> templateObjects, bool showErrors, DatabaseScriptSlot slot)
    {
        var lastQuenchCount = 0;
        var held = new HashSet<SqlScript>();
        FollowTransactionsOf(slot);
        if (_product.Platform.GetBasePlatform() == Platform.MySQL && destCmd != null) DefinitionCheck.DropWhatAStoppedDeployLeft(destCmd);
        while (lastQuenchCount != templateObjects.Count(s => !s.HasBeenQuenched) && templateObjects.Any(s => !s.HasBeenQuenched))
        {
            lastQuenchCount = templateObjects.Count(s => !s.HasBeenQuenched);
            foreach (var script in templateObjects.Where(s => !s.HasBeenQuenched))
            {
                if (_checkpointing.HasCompletedScript(DbScope, slot.ToString(), script.LogPath))
                {
                    SafeProgressLog($"    Skipping (previously quenched per checkpoint) {script.LogPath}");
                    script.HasBeenQuenched = true;
                    continue;
                }

                // Created now it would hold on to the old column, or describe it. The final pass creates it over the new one.
                if (!showErrors && slot == DatabaseScriptSlot.AfterTablesObject
                    && (ColumnsStillToReplace.IsReadBy(script, _product.Platform, _columnsStillToReplace, out var column) || _heldForAColumn.Contains(script)))
                {
                    if (held.Add(script)) SafeProgressLog($"    Left for the final pass, because {column ?? "a column it reads"} is still to be replaced: {script.LogPath}");
                    continue;
                }

                var stamp = ProbeScriptStamp(destCmd, script, slot);
                if (stamp is { Unchanged: true })
                {
                    script.HasBeenQuenched = true;
                    script.Error = null;
                    script.Outcome = ScriptOutcome.Unchanged;
                    SafeProgressLog($"    Unchanged, not re-run: {script.LogPath}");
                    _checkpointing.MarkScriptCompleted(DbScope, slot.ToString(), script.LogPath);
                    ChangeAudit?.Record(ObjectScriptClassifier.Classify(script.LogPath), GetPackageScriptPath(script.LogPath), "unchanged", target: AuditTarget);
                    continue;
                }

                // A refusal from an earlier pass is read again: a read that failed for a passing reason may work now.
                if (script.Error is CaptureUnreadableException) script.Error = null;
                var captured = CaptureModulePermissions(destCmd, script);
                var signatures = CaptureModuleSignatures(destCmd, script);
                // A capture that could not read what the script would take away keeps the script from running at all.
                if (script.Error is CaptureUnreadableException) continue;
                QuenchOneScript(destCmd, script, _runScriptsTwice, showErrors, checkDefinition: true);
                if (script.Error != null && _definitionCheck != null && destCmd.Connection is { State: ConnectionState.Open }) _definitionCheck.DropWhatAStoppedDeployLeft(destCmd);
                if (script.Error != null && showErrors) SayWhatTheScriptTookAway(destCmd, script);
                if (script.Error != null && TryClearSchemaBoundDependents(destCmd, script, out var droppedModuleScripts, out var policyGuard))
                {
                    _inTheRunsOwnTransaction = policyGuard != null;
                    QuenchOneScript(destCmd, script, _runScriptsTwice, showErrors);
                    if (script.Error == null) RecreateDroppedModules(destCmd, droppedModuleScripts, showErrors);
                    _inTheRunsOwnTransaction = false;
                    if (policyGuard != null) EndPolicyGuard(destCmd, script, droppedModuleScripts, policyGuard);
                }
                if (captured != null && script.HasBeenQuenched && script.Error == null && script.Outcome == ScriptOutcome.Applied)
                    ReapplyModulePermissions(destCmd, script, captured);
                if (signatures != null && script.HasBeenQuenched && script.Error is null or ReapplyFailedException && script.Outcome == ScriptOutcome.Applied)
                    ReapplyModuleSignatures(destCmd, script, signatures);
                // Not recorded as done (checkpoint, stamp) when what it took away could not be put back: a resume or the next run runs it again.
                if (script.HasBeenQuenched && script.Error is not ReapplyFailedException)
                {
                    _checkpointing.MarkScriptCompleted(DbScope, slot.ToString(), script.LogPath);
                    if (slot is DatabaseScriptSlot.Object or DatabaseScriptSlot.AfterTablesObject)
                        ChangeAudit?.RecordRan(ObjectScriptClassifier.Classify(script.LogPath), GetPackageScriptPath(script.LogPath), AuditTarget, RunReason(script, slot, stamp));
                    if (stamp != null && script.Outcome == ScriptOutcome.Applied) RecordScriptStamp(destCmd, stamp);
                }
            }
        }

        _definitionCheck?.Finish();
        RefuseATransactionLeftOpen(destCmd, slot);
        _debugFileLocation = "";
        if (showErrors) LogScriptErrors(templateObjects);
    }

    /// <summary>
    /// Drains this work unit's session-scoped ChangeAudit rows into the run-level capture and marks
    /// the run instrumented (#243 E5). Runs on the connection the 4 table procs wrote on so the
    /// session filter is exact. Best-effort: an audit-read failure must never disrupt the run — a
    /// null return (engine not yet emitting, or the audit table absent) leaves the run honestly
    /// not-instrumented.
    /// </summary>
    private void DrainChangeAudit(IDbCommand auditCmd)
    {
        if (ChangeAudit == null || auditCmd == null) return;
        // Best-effort: ChangeAuditReader swallows DB errors (absent audit table, unreadable) and
        // returns null, leaving the run honestly not-instrumented; the record/mark steps can't throw.
        var read = ChangeAuditReader.ReadAndDrain(_product.Platform, auditCmd, _auditWatermark, drain: !IsDrift);
        if (read == null)
        {
            // A run that does not read the audit after its table work (a data fix) reads it here only for a re-apply's
            // record, which downgrades nothing: failing to read it leaves that object out of the summary, nothing more.
            if (AuditIsRead)
            {
                _auditUnread = true;
                _auditRemedy = ChangeAuditReader.Remedy(_product.Platform, auditCmd);
            }
            return;
        }
        // One spelling of objectName in every section, the package's, whichever procedure wrote the row.
        var rows = DestructiveLog.OfOneStep(ObjectNameSpelling.WithPreviewRenames(_product.Platform,
            read.Select(r => ObjectNameSpelling.ForPackage(_product.Platform, r, _databaseName)).ToList()));
        if (_modifiedTablesUnfinished)
            rows = DestructiveLog.OfAFailedStep(_product.Platform, _databaseName, rows, new DroppedObjectCheck(auditCmd, _product.Platform).StillThere);
        foreach (var r in rows) ChangeAudit.Record(r, AuditTarget);
        foreach (var line in DowngradeLog.Lines(_product.Platform, rows)) SafeProgressLog(line);
        foreach (var (warn, line) in DestructiveLog.Lines(LogPrefix, rows))
        {
            if (warn) lock (_lockObject) _progressLog.Warn(line);
            else SafeProgressLog(line);
        }
        ChangeAudit.MarkInstrumented();
    }

    // The deploy would refuse this script and fail the target, so the preview does the same after it has listed the others.
    private bool RefusedInPreview(IDbCommand command, SqlScript script)
    {
        try { WarnOf(script, DataScript.Check(command, _product.Platform, script.LogPath, script.Batches, preview: true)); }
        catch (DataException ex) { script.Error = ex; }
        catch (InvalidOperationException ex) { script.Error = ex; }
        return script.Error != null;
    }

    private void WarnOf(SqlScript script, IReadOnlyList<string> warnings)
    {
        foreach (var warning in warnings) lock (_lockObject) _progressLog.Warn($"{LogPrefix}     {script.LogPath}: {warning}");
    }

    /// <summary>For a test: called while the check's own object exists, and when the check is over.</summary>
    internal Action DuringDefinitionCheck { get; set; }
    internal Action AfterDefinitionCheck { get; set; }

    private NewDefinitionCheck _definitionCheck;
    private bool _definitionCheckLostTheSession;
    // Modules that were there when their script first ran, for a script that drops its module and then fails.
    private readonly Dictionary<SqlScript, ModuleScriptIdentity> _liveBeforeItsScript = new();

    private NewDefinitionCheck DefinitionCheck => _definitionCheck ??= new NewDefinitionCheck(_product.Platform, _databaseName, (command, statement) =>
    {
        if (!ScriptStatement.Execute(command, statement, SafeProgressLogWarn)) return;
        _definitionCheckLostTheSession = true;
        RenewSession(command);
        ResetDb(command);
    }, SafeProgressLog, SafeProgressLogWarn) { During = DuringDefinitionCheck };

    // Returns true when the check left the command on a new session.
    private bool CheckTheNewDefinition(IDbCommand destCmd, SqlScript script)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return false;
        bool? live = null;
        if (!_liveBeforeItsScript.ContainsKey(script) && ModuleScriptIdentity.DropsModule(script.Batches, _product.Platform)
            && ModuleScriptIdentity.Parse(script.Batches, _product.Platform) is { Kind: not ModuleKind.View } module)
        {
            live = DefinitionCheck.WasLive(destCmd, module);
            if (live == true) _liveBeforeItsScript[script] = module;
        }
        _definitionCheckLostTheSession = false;
        try { DefinitionCheck.Run(destCmd, script.Batches, live); }
        finally { AfterDefinitionCheck?.Invoke(); }
        return _definitionCheckLostTheSession;
    }

    // Kept for a script that drops its trigger, fails and is tried again: by then the trigger is not there to ask about.
    private readonly Dictionary<SqlScript, TriggerPlace> _triggerPlaces = new();

    // A table rebuild takes the triggers of its table along, and their scripts run after it.
    private TriggerPlace.Firing _triggersBeforeTheTables;

    internal void ReadTheTriggerOrder(IDbCommand command, IEnumerable<SqlScript> scripts)
    {
        if (!_whatIfOnly && scripts.Any(s => TriggerPlace.LeavesOneOpen(_product.Platform, s.Batches))) _triggersBeforeTheTables = TriggerPlace.Firing.Read(command, _databaseName);
    }

    private TriggerPlace PlaceOfItsTriggers(IDbCommand destCmd, SqlScript script)
    {
        if (_triggerPlaces.TryGetValue(script, out var place)) return place;
        place = TriggerPlace.Of(destCmd, _product.Platform, script.Batches, _triggersBeforeTheTables);
        if (place != null) _triggerPlaces[script] = place;
        return place;
    }

    internal void WarnOfTriggersOutOfPlace(IDbCommand destCmd, IEnumerable<SqlScript> scripts)
    {
        foreach (var script in scripts.Where(s => s.Error == null))
            foreach (var line in TriggerPlace.OutOfPlace(destCmd, _product.Platform, script.Batches)) SafeProgressLogWarn($"    {script.LogPath}: {line}");
    }

    private void SayWhatTheScriptTookAway(IDbCommand destCmd, SqlScript script)
    {
        if (!_liveBeforeItsScript.TryGetValue(script, out var module) || destCmd.Connection is not { State: ConnectionState.Open }) return;
        if (NewDefinitionCheck.IsLive(destCmd, module)) return;
        SafeProgressLogError($"    The {NewDefinitionCheck.Said(module.Kind)} `{module.Name}` is gone from {_databaseName}: {script.LogPath} dropped it, and the server refused the new one. "
                             + "Correct the script and deploy again.");
    }

    private OpenTransaction _openTransaction;
    private DatabaseScriptSlot _scriptSlot;
    // The run's own, around a change that takes a security policy off its table for a moment.
    private bool _inTheRunsOwnTransaction;

    private void FollowTransactionsOf(DatabaseScriptSlot slot) => (_openTransaction, _scriptSlot) = (new OpenTransaction(_product.Platform), slot);

    // Called at the end of each list of scripts, while the next step has not yet run in the transaction or waited for it.
    private void RefuseATransactionLeftOpen(IDbCommand destCmd, DatabaseScriptSlot slot)
    {
        if (_openTransaction.IsLeftOpen(destCmd)) RefuseTheOpenTransaction(destCmd, slot);
    }

    private void RefuseTheOpenTransaction(IDbCommand destCmd, DatabaseScriptSlot slot, SqlScript failedInIt = null)
    {
        var culprit = _openTransaction.Refuse(destCmd);
        // Which of them did its work in the transaction is not known, and running one again is what a resumed run may do.
        foreach (var ran in _openTransaction.Ran) _checkpointing.ForgetScript(DbScope, slot.ToString(), ran.LogPath);
        _debugFileLocation = "";
        LogScriptErrors(failedInIt?.Error == null ? [culprit] : [culprit, failedInIt]);
    }

    internal void QuenchOneScript(IDbCommand destCmd, SqlScript script, bool runTwice, bool showErrors = true, bool checkDefinition = false)
    {
        // The script's own file is not resolved SQL: its artifact, when one is written, is reported with the failure.
        _debugFileLocation = "";

        if (showErrors) SafeProgressLog($"    Quenching {script.LogPath}");
        var needDBReset = false;
        var newSession = false;
        var lockLost = false;
        var refused = false;
        _runningScript = true;
        try
        {
            script.CheckForUnresolvedTokens(_databaseName, "", _progressLog.Warn);
            WarnOf(script, DataScript.Check(destCmd, _product.Platform, script.LogPath, script.Batches));
            script.FailedBatchIndex = null;
            if (checkDefinition && CheckTheNewDefinition(destCmd, script))
            {
                newSession = true;
                lockLost = !RetookDeployLock(destCmd);
            }
            var place = PlaceOfItsTriggers(destCmd, script);
            for (var i = 1; i <= (runTwice ? 2 : 1) && !lockLost; i++)
                for (var batchIndex = 0; batchIndex < script.Batches.Count && !lockLost; batchIndex++)
                {
                    var batch = DataScript.BatchFor(destCmd, _product.Platform, place?.Batch(destCmd, script.Batches[batchIndex]) ?? script.Batches[batchIndex]);
                    script.FailedBatchIndex = batchIndex;
                    needDBReset = needDBReset || ScriptDatabaseSwitch.MayChangeDatabase(batch, _product.Platform);
                    _infoMessageException = null;
                    if (ScriptStatement.Execute(destCmd, batch, w => { lock (_lockObject) _progressLog.Warn($"{LogPrefix}     {script.LogPath}: {w}"); }))
                    {
                        newSession = true;
                        RenewSession(destCmd);
                        ResetDb(destCmd);
                        lockLost = !RetookDeployLock(destCmd);
                    }
                    if (_infoMessageException != null) throw _infoMessageException;
                }

            if (!lockLost)
            {
                foreach (var moved in place?.Moved(destCmd) ?? []) SafeProgressLogWarn($"    {script.LogPath}: {moved}");
                script.FailedBatchIndex = null;
                script.HasBeenQuenched = true;
                script.Error = null;
                if (!showErrors) SafeProgressLog($"    Quenched {script.LogPath}");
                if (!_inTheRunsOwnTransaction) _openTransaction?.AfterApplied(destCmd, script);
            }
        }
        catch (Exception ex) when (SentinelClassifier.IsShouldNotApply(ex))
        {
            script.HasBeenQuenched = true;
            script.Error = null;
            script.Outcome = ScriptOutcome.Skipped;
            DataScript.EndFailed(destCmd, _product.Platform, script.Batches);
            SafeProgressLog($"    Skipped (ShouldNotApply): {script.LogPath}");
            refused = StoppedInATransaction(destCmd, script, skipped: true);
        }
        catch (Exception ex)
        {
            script.Error = ex;
            // A failed script can leave the driver's session marked broken although the server kept it: MariaDB reports
            // "referenced trigger does not exist" (a FOLLOWS whose predecessor is a later file) as error 4031, the
            // number MySqlConnector reserves for "disconnected by the server". The retry pass needs a live connection.
            if (destCmd.Connection is { State: not ConnectionState.Open } connection) newSession = Reopen(connection);
            // Stopping a MySQL script at the limit opens the connection afresh, in the connection string's database.
            else if (ex is ScriptTimeoutException) newSession = true;
            else DataScript.EndFailed(destCmd, _product.Platform, script.Batches);
            refused = StoppedInATransaction(destCmd, script, skipped: false);
        }
        finally
        {
            _runningScript = false;
            if (newSession && script.Error != null) RenewSession(destCmd);
            if (needDBReset || newSession) ResetDb(destCmd);
        }
        if (refused) RefuseTheOpenTransaction(destCmd, _scriptSlot, script);
        // Outside the try, so a lock another deploy took in the gap stops the target rather than becoming this script's error.
        if (lockLost || (newSession && script.Error != null && !RetookDeployLock(destCmd)))
            throw new DeployLockedException(script.Error is ScriptTimeoutException { StoppedAtTheClientOnly: true }
                // The server may still be running the session the client gave up on, and it holds the lock.
                ? $"This deploy's own earlier session still holds the deploy lock on {_databaseName}: the server is still running the script "
                  + $"'{script.LogPath}', which the client stopped waiting for at the limit (Target:CommandTimeoutSeconds). Wait for that session to end, then re-run with --ResumeQuench."
                : LockLostMidRunMessage(destCmd, script));
    }

    private bool StoppedInATransaction(IDbCommand destCmd, SqlScript script, bool skipped) =>
        !_inTheRunsOwnTransaction && _openTransaction?.AfterStopped(destCmd, script, skipped, SafeProgressLog) == true;

    // On MySQL and MariaDB the deploy lock belongs to the one session the deploy runs on, so a new session has none: the
    // target goes on only once it holds the lock again, and stops if another deploy took it in the gap.
    private IDbCommand _deployLockCommand;

    /// <summary>The server session that holds this deploy's deploy lock.</summary>
    internal long MainSessionId { get; set; }

    // A reopened session takes back what it held before it sends anything. The main session retakes the deploy lock. A
    // working session (SQL Server, PostgreSQL) joins the work lock again only while its own deploy's main session still holds
    // the deploy lock: with the main gone, another deploy may hold it, and joining would work beside that one.
    private bool RetookDeployLock(IDbCommand command)
    {
        if (_whatIfOnly) return true;
        if (LiveDeploySessions.CancelRequested) return false;
        if (_product.Platform.GetBasePlatform() == Platform.MySQL) return RetookMySqlFamilyDeployLock(command);
        if (_deployLockCommand == null) return true;
        if (ReferenceEquals(command.Connection, _deployLockCommand.Connection))
        {
            _lastRetake = DeployLock.Retake(_deployLockCommand, _product.Platform, DeployLockKey, OwnSessionIds());
            if (_lastRetake.Outcome != RetakeOutcome.Retaken) return false;
            MainSessionId = DeployLock.SessionId(_deployLockCommand, _product.Platform);
            return true;
        }
        long? holder;
        try
        {
            holder = DeployLock.LockHolder(command, _product.Platform, DeployLockKey);
        }
        catch (DbException)
        {
            return NotChecked();
        }
        catch (LockListNotReadableException)
        {
            return NotChecked();
        }
        if (holder != MainSessionId)
        {
            _lastRetake = new RetakeResult(RetakeOutcome.HeldByAnother, holder);
            return false;
        }
        DeployLock.JoinWork(command, _product.Platform, DeployLockKey);
        RecordOwnSession(command);
        return true;
    }

    // What the last failed retake found, for the message: another deploy's session, or that the holders could not be read.
    private RetakeResult _lastRetake;

    // MySQL and MariaDB: the session that still held the deploy lock when a retake gave up, whether the server still listed it,
    // whether it was this deploy's own main session that the failed script ended, and how long the retake waited for it.
    private (long Id, bool Listed, bool Own, long WaitedMs)? _mySqlRetakeHolder;

    /// <summary>How long a retake waits for a holder that is no longer in the session list, or that is this deploy's own ended main session, to let the lock go.</summary>
    internal TimeSpan EndingSessionWait { get; set; } = TimeSpan.FromSeconds(2);

    // MySQL and MariaDB. The session a failed statement broke can still hold the lock for a moment while the server ends it, so
    // a holder no longer in the session list is waited out, briefly, and so is this deploy's own old main session, which the
    // server can still list while it ends it. Any other holder still listed is another deploy, and the target stops at once.
    // When the holder or the list cannot be read, it stops at once, as before.
    private bool RetookMySqlFamilyDeployLock(IDbCommand command)
    {
        _mySqlRetakeHolder = null;
        var ended = MainSessionId;
        if (DeployLock.TryAcquire(command, _product.Platform, DeployLockKey)) return TookTheLockBack(command);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            long? holder;
            bool listed;
            try
            {
                holder = DeployLock.LockHolder(command, _product.Platform, DeployLockKey);
                listed = holder is { } id && DeployLock.InSessionList(command, id);
            }
            catch (DbException)
            {
                return false;
            }
            var own = ended != 0 && holder == ended;
            if (holder is { } h && ((listed && !own) || waited.Elapsed >= EndingSessionWait))
            {
                _mySqlRetakeHolder = (h, listed, own, waited.ElapsedMilliseconds);
                return false;
            }
            if (holder != null) Thread.Sleep(100);
            if (DeployLock.TryAcquire(command, _product.Platform, DeployLockKey))
            {
                SafeProgressLog($"  Took the deploy lock back after {waited.ElapsedMilliseconds} ms: the session that held it had ended");
                return TookTheLockBack(command);
            }
            if (waited.Elapsed < EndingSessionWait) continue;
            if (holder is { } last) _mySqlRetakeHolder = (last, listed, own, waited.ElapsedMilliseconds);
            return false;
        }
    }

    // The session that took the lock back is the deploy's main session from now on, so a later failure that ends it is
    // recognised as this deploy's own.
    private bool TookTheLockBack(IDbCommand command)
    {
        try
        {
            MainSessionId = DeployLock.SessionId(command, _product.Platform);
        }
        catch (DbException)
        {
            MainSessionId = 0;
        }
        return true;
    }

    private string MySqlRetakeHolderText() => _mySqlRetakeHolder switch
    {
        { Own: true, Listed: true } held => $"The lock is still held by session {held.Id}, the session the failed script ended, which the server still listed after {held.WaitedMs} ms.",
        { Listed: true } held => $"The lock is held by session {held.Id}, which is still connected.",
        { } held => $"The lock was held by session {held.Id}, which is not in the session list this account can see, and it still held it after {held.WaitedMs} ms.",
        _ => null
    };

    private bool NotChecked()
    {
        _lastRetake = new RetakeResult(RetakeOutcome.NotChecked, null);
        return false;
    }

    // At each step and once the steps are done: a main session that was replaced or ended mid-run has lost the deploy lock
    // while the other sessions went on. It takes the lock back, or the target stops; it is never reported successful unchecked.
    private void ConfirmDeployLock()
    {
        if (LiveDeploySessions.CancelRequested) throw new RunFailedException("The deploy was stopped (Ctrl-C); nothing more was sent.");
        if (_deployLockCommand == null || _whatIfOnly) return;
        if (DeployLock.StillHeld(_deployLockCommand, _product.Platform, DeployLockKey)) return;
        if (RetookDeployLock(_deployLockCommand))
        {
            SafeProgressLog("  Took the deploy lock back: this deploy's main session had lost it");
            return;
        }
        throw new DeployLockedException(LockLostMidRunMessage(_deployLockCommand));
    }

    // The failed script's own error comes first when there is one: it is what went wrong, and the lock is what stopped the
    // target after it. A session of this deploy is never named as the holder, and none is named when the holders could not
    // be read.
    private string LockLostMidRunMessage(IDbCommand command, SqlScript failedScript = null)
    {
        var first = failedScript is { Error: { } error }
            ? $"Unable to quench '{failedScript.LogPath}': {error.Message.TrimEnd()} Its session ended with it, and the deploy lock went with that session. "
            : "";
        var lost = first.Length == 0
            ? $"This deploy lost its deploy lock on {_databaseName} part-way through (its main session was replaced or ended) and could not take it back, so it stopped. "
            : $"This deploy could not take its deploy lock on {_databaseName} back, so it stopped. ";
        var notChecked = _lastRetake is { Outcome: RetakeOutcome.NotChecked };
        var why = notChecked ? "Whether another deploy holds it could not be checked: this account cannot read the server's list of locks. " : "";
        var holder = notChecked ? null : MySqlRetakeHolderText() ?? DeployLockHolderSession(command, OwnSessionIds());
        return first + lost + why
               + "What it had already applied stays applied; the deployment summary lists it. Re-run with --ResumeQuench once no other deploy is running."
               + (holder == null ? "" : " " + holder);
    }

    private bool Reopen(IDbConnection connection)
    {
        // Stopped with Ctrl-C: nothing more is sent on a session of its own.
        if (LiveDeploySessions.CancelRequested) return false;
        try
        {
            connection.Close();
            connection.Open();
            SafeProgressLog("    Reopened the connection the failed script left broken");
            return true;
        }
        catch (System.Data.Common.DbException ex)
        {
            SafeProgressLog($"    Could not reopen the connection: {ex.Message}");
            return false;
        }
    }

    #region Schema-bound dependents of a changed module

    // SQL Server refuses to alter a module that a schema-bound object references (3729). The catalog lists the
    // dependents and the package says which are its own; those are dropped so the change can apply, and the run puts
    // them back -- a scripted module right after the change, a constraint, column or indexed view by the pass that
    // owns it. One the package does not declare stops the deploy by name, before anything is dropped.
    // SQL Server only: SCHEMABINDING has no counterpart on PostgreSQL or MySQL.
    private readonly List<(string ObjectName, string Script)> _indexedViewPermissions = new();
    private readonly List<PreservedModulePermissions> _droppedDependentPermissions = new();

    private static bool IsBlockedBySchemaBinding(Exception error) => error switch
    {
        SqlServerErrorException { Number: 3729 } => true,
        SqlException { Number: 3729 } => true,
        _ => false
    };

    private SchemaBoundPlan SchemaBoundPlanFor(IDbCommand destCmd, SqlScript script)
    {
        if (destCmd == null || _product.Platform.GetBasePlatform() != Platform.SqlServer) return null;
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
        if (identity == null || identity.Kind is not (ModuleKind.Function or ModuleKind.View)) return null;
        List<SchemaBoundDependent> dependents;
        StringComparer names;
        try
        {
            dependents = SchemaBoundDependents.Read(destCmd, identity.Schema, identity.Name);
            if (dependents.Count == 0) return null;
            names = SchemaBoundDependents.NameComparer(destCmd);
        }
        catch (System.Data.Common.DbException)
        {
            return null;
        }
        return SchemaBoundDependents.Plan(dependents, DeclaredObjectsOfIteration(names));
    }

    private bool TryClearSchemaBoundDependents(IDbCommand destCmd, SqlScript script, out List<SqlScript> droppedModuleScripts, out string policyGuard)
    {
        droppedModuleScripts = [];
        policyGuard = null;
        if (!IsBlockedBySchemaBinding(script.Error)) return false;
        var plan = SchemaBoundPlanFor(destCmd, script);
        if (plan == null) return false;
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
        if (!plan.CanProceed)
        {
            script.Error = new Exception(SchemaBoundDependents.BlockedMessage(identity.Schema, identity.Name, plan), script.Error);
            return false;
        }
        // A dropped security policy leaves its table with no row-level security until it is back, so the drops, the change
        // and the re-creates are one transaction: EndPolicyGuard commits them together, or rolls them back.
        var policy = plan.Drops.FirstOrDefault(d => d.Dependent.Kind == SchemaBoundDependentKind.SecurityPolicy);
        if (policy != null)
        {
            policyGuard = policy.Dependent.Display;
            destCmd.CommandText = "BEGIN TRANSACTION";
            destCmd.ExecuteNonQuery();
        }
        try
        {
            foreach (var drop in plan.Drops)
            {
                SafeProgressLog($"    Dropping {drop.Dependent.Display}: it is bound to {identity.Schema}.{identity.Name}, which {script.LogPath} changes; the run puts it back");
                if (drop.Dependent.Kind == SchemaBoundDependentKind.IndexedView) StashIndexedViewPermissions(destCmd, drop.Dependent);
                if (drop.Dependent.Kind == SchemaBoundDependentKind.Module) StashDependentModulePermissions(destCmd, drop.Dependent);
                foreach (var statement in drop.Statements)
                {
                    destCmd.CommandText = statement;
                    destCmd.ExecuteNonQuery();
                }
                ChangeAudit?.Record(drop.AuditType, drop.AuditName, "dropped", target: AuditTarget);
                if (drop.Dependent.Kind == SchemaBoundDependentKind.Module)
                    droppedModuleScripts.AddRange(ScriptsCreating(drop.Dependent.Schema, drop.Dependent.Name));
                if (drop.Dependent.Kind == SchemaBoundDependentKind.SecurityPolicy)
                    droppedModuleScripts.AddRange(ScriptsCreatingSecurityPolicy(drop.Dependent.Schema, drop.Dependent.Name));
            }
        }
        catch (System.Data.Common.DbException ex)
        {
            if (policyGuard != null) RollBackOpenTransaction(destCmd);
            policyGuard = null;
            script.Error = new Exception($"Could not drop a schema-bound dependent of {identity.Schema}.{identity.Name}: {ex.Message}", ex);
            return false;
        }
        script.Error = null;
        return true;
    }

    // Commits the change and the dependents put back with it when all of them applied; otherwise rolls every one of them
    // back, so the security policy keeps protecting its table, and fails the script naming the policy.
    private void EndPolicyGuard(IDbCommand destCmd, SqlScript script, List<SqlScript> recreated, string policy)
    {
        var failure = script.Error ?? recreated.Select(r => r.Error).FirstOrDefault(e => e != null);
        destCmd.CommandText = "SELECT @@TRANCOUNT";
        var open = Convert.ToInt32(destCmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        if (failure == null && open)
        {
            destCmd.CommandText = "COMMIT TRANSACTION";
            destCmd.ExecuteNonQuery();
            return;
        }
        if (failure == null) return;
        if (open) RollBackOpenTransaction(destCmd);
        SafeProgressLog($"    Rolled back {script.LogPath} and the objects dropped for it: {policy} could not be put back, so it stays as it was");
        script.HasBeenQuenched = false;
        script.Error = new Exception($"{GetPackageScriptPath(script.LogPath)} was rolled back so that {policy} keeps protecting its table: {failure.Message}", failure);
    }

    private static void RollBackOpenTransaction(IDbCommand destCmd)
    {
        destCmd.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION";
        destCmd.ExecuteNonQuery();
    }

    // Deepest-first was the drop order, so the scripts come back innermost-first. A script that already ran in this
    // run keeps its quenched state; one from a later slot runs again there and finds the module unchanged.
    private void RecreateDroppedModules(IDbCommand destCmd, List<SqlScript> scripts, bool showErrors)
    {
        foreach (var dependent in Enumerable.Reverse(scripts))
        {
            var wasQuenched = dependent.HasBeenQuenched;
            var skippedAsUnchanged = dependent.Outcome == ScriptOutcome.Unchanged;
            QuenchOneScript(destCmd, dependent, _runScriptsTwice, showErrors);
            if (dependent.Error != null) continue;
            dependent.HasBeenQuenched = wasQuenched;
            dependent.Outcome = ScriptOutcome.Applied;
            // Its "unchanged" was logged before this run dropped it; what the summary counts is that it ran.
            if (skippedAsUnchanged)
            {
                var objectType = ObjectScriptClassifier.Classify(dependent.LogPath);
                ChangeAudit?.Retract(objectType, GetPackageScriptPath(dependent.LogPath), "unchanged", AuditTarget);
                ChangeAudit?.RecordRan(objectType, GetPackageScriptPath(dependent.LogPath), AuditTarget, ModuleRunReason.DependencyDropped);
            }
            if (ProbeScriptStamp(destCmd, dependent, DatabaseScriptSlot.AfterTablesObject) is { } stamp) RecordScriptStamp(destCmd, stamp);
        }
        // One whose script failed here is created by a later pass: its grants wait for ReapplyPreservedModulePermissions.
        ReapplyCapturedPermissions(destCmd, _droppedDependentPermissions, onlyWhereItExists: true);
    }

    // What ModifiedTableQuench may drop and expect this run to put back: the views and routines the package scripts, and
    // on PostgreSQL the materialized views it declares. A dependent of a changing column that is not here stops the
    // deploy by name before anything is dropped (PostgreSQL #533, SQL Server #542). The grants a drop takes off the ones
    // that are here are captured beside them, for ReapplyPreservedModulePermissions.
    private bool _modulePermissionsStaged;

    private void StageDeclaredModules(IDbCommand tableCommand)
    {
        StageTriggersCreatedAfterARebuild(tableCommand);
        var basePlatform = _product.Platform.GetBasePlatform();
        if (basePlatform is not (Platform.SqlServer or Platform.PostgreSQL)) return;
        static string Literal(string s) => "'" + (s ?? "").Replace("'", "''") + "'";
        var declared = new HashSet<(string Schema, string Name)>();
        var granting = new HashSet<(string Schema, string Name)>();
        foreach (var script in _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts))
            if (ModuleScriptIdentity.Parse(script.Batches, _product.Platform) is { Name: not null } id)
            {
                var module = basePlatform == Platform.SqlServer
                    ? (DeclaredObjects.Bare(id.Schema ?? "dbo"), DeclaredObjects.Bare(id.Name))
                    : (id.Schema ?? "public", id.Name);
                declared.Add(module);
                if (GrantsSomething(script)) granting.Add(module);
            }
        if (basePlatform == Platform.PostgreSQL)
            foreach (var view in JsonObjects(IterationMaterializedViewSchema))
                declared.Add((view["Schema"]?.ToString() ?? "public", view["Name"]?.ToString() ?? ""));
        ClearParameters(tableCommand);
        var sql = new System.Text.StringBuilder();
        if (basePlatform == Platform.SqlServer)
        {
            sql.Append("IF OBJECT_ID('tempdb..#DeclaredModules') IS NOT NULL DROP TABLE #DeclaredModules; ")
               .Append("CREATE TABLE #DeclaredModules ([Schema] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT); ")
               .Append("IF OBJECT_ID('tempdb..#PreservedModulePermissions') IS NULL ")
               .Append("CREATE TABLE #PreservedModulePermissions ([ObjectType] NVARCHAR(64) COLLATE DATABASE_DEFAULT, [Schema] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [Script] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT);");
            // A table value constructor takes at most 1000 rows.
            foreach (var chunk in declared.Chunk(900))
                sql.Append(" INSERT INTO #DeclaredModules VALUES ").Append(string.Join(", ", chunk.Select(d => $"(N{Literal(d.Schema)}, N{Literal(d.Name)})"))).Append(';');
        }
        else
        {
            sql.Append("DROP TABLE IF EXISTS temp_declared_modules; CREATE TEMPORARY TABLE temp_declared_modules (\"Schema\" TEXT, \"Name\" TEXT, \"Grants\" BOOLEAN); ")
               .Append("CREATE TEMPORARY TABLE IF NOT EXISTS temp_preserved_module_permissions (\"ObjectType\" TEXT, \"Schema\" TEXT, \"Name\" TEXT, \"Script\" TEXT);");
            if (declared.Count > 0)
                sql.Append(" INSERT INTO temp_declared_modules VALUES ").Append(string.Join(", ", declared.Select(d => $"({Literal(d.Schema)}, {Literal(d.Name)}, {SqlFlag(granting.Contains(d))})"))).Append(';');
            var attachments = _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts).SelectMany(s => PostgreSqlAttachment.In(s.Batches)).Distinct().ToList();
            sql.Append(" DROP TABLE IF EXISTS temp_declared_attachments; CREATE TEMPORARY TABLE temp_declared_attachments (\"Kind\" TEXT, \"Schema\" TEXT, \"OnTable\" TEXT, \"Name\" TEXT);");
            if (attachments.Count > 0)
                sql.Append(" INSERT INTO temp_declared_attachments VALUES ").Append(string.Join(", ", attachments.Select(a => $"({Literal(a.Kind)}, {Literal(a.Schema)}, {Literal(a.Table)}, {Literal(a.Name)})"))).Append(';');
            // The materialized views this template deployed and no longer declares, and whether the deploy drops them.
            sql.Append(" DROP TABLE IF EXISTS temp_undeclared_matviews; CREATE TEMPORARY TABLE temp_undeclared_matviews AS ")
               .Append(CultureInfo.InvariantCulture, $"SELECT po.\"Schema\", po.\"TableName\" AS \"Name\", {SqlFlag(_dropRemovedViews)} AS \"Drops\" FROM \"SchemaSmith\".\"ProductOwnership\" po ")
               .Append(CultureInfo.InvariantCulture, $"JOIN pg_class c ON c.oid = to_regclass(quote_ident(po.\"Schema\") || '.' || quote_ident(po.\"TableName\")) AND c.relkind = 'm' WHERE po.\"IndexName\" IS NULL AND po.\"ProductName\" = {Literal(_product.Name)} AND po.template_name = {Literal(_template.Name)} ")
               .Append(CultureInfo.InvariantCulture, $"AND ({Literal(_schemaName)} = '' OR po.\"Schema\" = {Literal(_schemaName)}) AND NOT EXISTS (SELECT 1 FROM temp_declared_modules m WHERE m.\"Schema\" = po.\"Schema\" AND m.\"Name\" = po.\"TableName\");");
        }
        tableCommand.CommandText = sql.ToString();
        tableCommand.ExecuteNonQuery();
        _modulePermissionsStaged = true;
    }

    private sealed record PreservedModulePermissions(string ObjectType, string Schema, string Name, string Script);

    // The grants ModifiedTableQuench captured off the modules it dropped for a column change, put back once the run has
    // re-created them: the after-tables object pass, and on PostgreSQL the materialized-view pass.
    private void ReapplyPreservedModulePermissions(IDbCommand tableCommand)
    {
        ReapplyCapturedPermissions(tableCommand, _droppedDependentPermissions);
        if (!_modulePermissionsStaged) return;
        var basePlatform = _product.Platform.GetBasePlatform();
        ClearParameters(tableCommand);
        var preserved = ReadPreservedModulePermissions(tableCommand);
        if (preserved.Count == 0) return;
        ReapplyCapturedPermissions(tableCommand, preserved);
        tableCommand.CommandText = basePlatform == Platform.SqlServer ? "DELETE FROM #PreservedModulePermissions" : "DELETE FROM temp_preserved_module_permissions";
        tableCommand.ExecuteNonQuery();
    }

    private List<PreservedModulePermissions> ReadPreservedModulePermissions(IDbCommand tableCommand)
    {
        var basePlatform = _product.Platform.GetBasePlatform();
        var preserved = new List<PreservedModulePermissions>();
        tableCommand.CommandText = basePlatform == Platform.SqlServer
            ? "SELECT [ObjectType], [Schema], [Name], [Script] FROM #PreservedModulePermissions"
            : "SELECT \"ObjectType\", \"Schema\", \"Name\", \"Script\" FROM temp_preserved_module_permissions";
        using (var reader = tableCommand.ExecuteReader())
            while (reader.Read())
                preserved.Add(new PreservedModulePermissions(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return preserved;
    }

    // A deploy that stops after it dropped a module puts the grants back on the one it created again. Only this session
    // holds them, so for a module that is still missing the log gets the statements.
    private void PutBackGrantsAfterAFailure(IDbCommand tableCommand)
    {
        if (_whatIfOnly || tableCommand is not { Connection.State: ConnectionState.Open }) return;
        try
        {
            if (_modulePermissionsStaged) _droppedDependentPermissions.AddRange(ReadPreservedModulePermissions(tableCommand));
            ReapplyCapturedPermissions(tableCommand, _droppedDependentPermissions, onlyWhereItExists: true);
        }
        catch (System.Data.Common.DbException e) { SafeProgressLogError($"    The grants of an object dropped for a change could not be put back: {e.Message}"); }
        catch (InvalidOperationException e) { SafeProgressLogError($"    The grants of an object dropped for a change could not be put back: {e.Message}"); }
        catch (RunFailedException e) { SafeProgressLogError($"    The grants of an object dropped for a change could not be put back: {e.Message}"); }
        foreach (var item in _droppedDependentPermissions)
            SafeProgressLogError($"    {item.Schema}.{item.Name} was dropped for a change and is without its grants. The next deploy creates it without them. Run this once it is back:\n{item.Script.TrimEnd()}");
    }

    // The items put back leave the list.
    private void ReapplyCapturedPermissions(IDbCommand command, List<PreservedModulePermissions> preserved, bool onlyWhereItExists = false)
    {
        var sqlServer = _product.Platform.GetBasePlatform() == Platform.SqlServer;
        foreach (var item in preserved.ToList())
        {
            var objectName = sqlServer ? $"[{item.Schema.Replace("]", "]]")}].[{item.Name.Replace("]", "]]")}]" : QuoteIdent(item.Schema) + "." + QuoteIdent(item.Name);
            command.CommandText = sqlServer
                ? $"SELECT CASE WHEN OBJECT_ID(N'{EscapeSqlLiteral(objectName)}') IS NULL THEN 0 ELSE 1 END"
                : $"SELECT CASE WHEN to_regclass('{EscapeSqlLiteral(objectName)}') IS NOT NULL OR EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = '{EscapeSqlLiteral(item.Schema)}' AND p.proname = '{EscapeSqlLiteral(item.Name)}') THEN 1 ELSE 0 END";
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            {
                if (onlyWhereItExists) continue;
                preserved.Remove(item);
                _progressLog.Warn($"{objectName} was dropped for a column change and this run did not re-create it, so its grants were not put back.");
                continue;
            }
            command.CommandText = sqlServer
                ? $"EXEC SchemaSmith.ReapplyPermissions @Script = N'{EscapeSqlLiteral(item.Script)}', @ObjectType = N'{item.ObjectType}', @ObjectName = N'{EscapeSqlLiteral(objectName)}', @WhatIf = 0"
                : $"CALL \"SchemaSmith\".\"ReapplyPermissions\"('{EscapeSqlLiteral(item.Script)}', '{item.ObjectType}', '{EscapeSqlLiteral(objectName)}', FALSE)";
            ExecuteNonQueryHandlingMessages(command);
            preserved.Remove(item);
        }
    }

    // A column type change drops the views and SQL-standard routines that depend on the column (PostgreSQL), and the
    // first object pass has already applied their scripts, so nothing in this run would create them again: they were
    // missing until the next deploy. The procedure records each drop; the scripts that create those objects go back to
    // the after-tables pass.
    private void RequeueModulesTheTableQuenchDropped(IDbCommand tableCommand)
    {
        var rows = ChangeAuditReader.Peek(_product.Platform, tableCommand, _auditWatermark);
        if (rows == null) return;
        foreach (var row in rows.Where(r => r.Action == "dropped" && r.ObjectType is "view" or "function" or "procedure"))
        {
            // A schema or a module may have a dot in its name, so each dot may be the one between them.
            var name = row.ObjectName;
            foreach (var script in Enumerable.Range(1, Math.Max(0, name.Length - 1)).Where(i => name[i] == '.').SelectMany(dot => ScriptsCreating(name[..dot], name[(dot + 1)..])))
            {
                RetractOutcome(script);
                script.HasBeenQuenched = false;
                script.Outcome = ScriptOutcome.Applied;
            }
        }
        RequeueScriptsOfDroppedAttachments(rows);
        RequeueScriptsOfTriggersARebuildDropped(rows);
        _columnsStillToReplace = ReadColumnsStillToReplace(tableCommand);
        HoldModulesOverColumnsStillToReplace(tableCommand);
        RequeueViewsOverChangedTables(tableCommand, rows);
    }

    // The triggers, and on PostgreSQL the rules, that a script of this run creates after the table step. A rebuild takes the
    // table's triggers with the old table, so it is refused for any other. In a later template of the same database only the
    // object scripts count: which of its run-once scripts are still to run is not known here.
    private void StageTriggersCreatedAfterARebuild(IDbCommand tableCommand)
    {
        var platform = _product.Platform;
        bool CreatesTriggers(SqlScript script) => TableTrigger.CreatedBy(script, platform).Count > 0;
        var early = _iteration.ObjectScripts.ToHashSet();
        var scripts = _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts).Distinct()
            .Where(s => !early.Contains(s) || (!_whatIfOnly && !s.HasBeenQuenched) || TableTrigger.CanRunAgain(s, platform)).ToList();
        foreach (var (slot, later) in new[] { ("Between Table And Keys", _iteration.BetweenTablesAndKeysScripts), ("After Table", _iteration.AfterTableScripts), ("After", _iteration.AfterScripts) })
        {
            var creating = later.Where(CreatesTriggers).ToList();
            if (creating.Count > 0) scripts.AddRange(StillToRun(tableCommand, slot, creating));
        }
        var triggers = scripts.SelectMany(s => TableTrigger.CreatedBy(s, platform)).ToHashSet();
        var order = _product.TemplateOrder;
        foreach (var (template, schema) in TemplatesSharingTheDatabase.Where(t => order.IndexOf(t.Template.Name) > order.IndexOf(_template.Name)))
            triggers.UnionWith(template.AfterTablesObjectScripts.SelectMany(s => TableTrigger.CreatedBy(s, platform))
                .Select(t => t with { Schema = t.Schema?.Replace("{{SchemaName}}", schema ?? "", StringComparison.OrdinalIgnoreCase) }));

        ClearParameters(tableCommand);
        tableCommand.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "IF OBJECT_ID('tempdb..#TriggersCreatedLater') IS NOT NULL DROP TABLE #TriggersCreatedLater; "
                                  + "CREATE TABLE #TriggersCreatedLater ([Schema] NVARCHAR(128) COLLATE DATABASE_DEFAULT, [Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT);"
                                  + string.Concat(triggers.Chunk(900).Select(c => " INSERT INTO #TriggersCreatedLater VALUES " + string.Join(", ", c.Select(t => $"(N'{EscapeSqlLiteral(t.Schema)}', N'{EscapeSqlLiteral(t.Name)}')")) + ";")),
            Platform.PostgreSQL => "DROP TABLE IF EXISTS temp_triggers_created_later; CREATE TEMPORARY TABLE temp_triggers_created_later (\"Kind\" TEXT, \"Schema\" TEXT, \"OnTable\" TEXT, \"Name\" TEXT);"
                                   + (triggers.Count == 0 ? "" : " INSERT INTO temp_triggers_created_later VALUES " + string.Join(", ", triggers.Select(t => $"('{t.Kind}', '{EscapeSqlLiteral(t.Schema)}', '{EscapeSqlLiteral(t.Table)}', '{EscapeSqlLiteral(t.Name)}')")) + ";"),
            _ => "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_TriggersCreatedLater; "
                 + "CREATE TEMPORARY TABLE _SchemaSmith_TriggersCreatedLater (RowId INT AUTO_INCREMENT PRIMARY KEY, Name VARCHAR(256) NOT NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;"
                 + (triggers.Count == 0 ? "" : " INSERT INTO _SchemaSmith_TriggersCreatedLater (Name) VALUES " + string.Join(", ", triggers.Select(t => $"('{EscapeMySqlLiteral(t.Name)}')")) + ";")
        };
        tableCommand.ExecuteNonQuery();
    }

    // The scripts of a run-once slot that this run has not run and no record keeps from running.
    private List<SqlScript> StillToRun(IDbCommand command, string slot, List<SqlScript> scripts)
    {
        var history = _trackRunOnceMigrations ? GetCompletedEntriesBySlot(command, slot) : RunOnceHistory.Empty;
        var heldBy = history.OtherProducts.Concat(history.KeepsTemplatesApart || !_suppressKindling ? [] : history.OtherTemplates).Select(r => r.Path).ToList();
        return scripts.Where(s => RunOnceRecordOf(s, history.Paths) == null && (ShouldAlwaysRun(s.Name) || RecordOf(s, heldBy) == null)).ToList();
    }

    // The scripts that ran before the tables and created a trigger that a rebuild then took with the old table.
    private List<(SqlScript Script, List<TableTrigger> Triggers)> ScriptsOfTriggersARebuildDrops(IReadOnlyList<ChangeAuditRow> rows)
    {
        var rebuilt = rows.Where(r => r.ObjectType == "table" && r.Action is "rebuilt" or "wouldRebuild").Select(r => r.ObjectName).ToList();
        if (rebuilt.Count == 0) return [];
        return _iteration.ObjectScripts.Where(s => s.HasBeenQuenched)
            .Select(s => (Script: s, Triggers: TableTrigger.CreatedBy(s, _product.Platform).Where(t => rebuilt.Any(r => t.IsOn(r, _product.Platform))).ToList()))
            .Where(s => s.Triggers.Count > 0).ToList();
    }

    private void RequeueScriptsOfTriggersARebuildDropped(IReadOnlyList<ChangeAuditRow> rows)
    {
        foreach (var (script, triggers) in ScriptsOfTriggersARebuildDrops(rows))
        {
            SafeProgressLog($"    {script.LogPath} runs again: the rebuild dropped {Described(triggers)}");
            RetractOutcome(script);
            script.HasBeenQuenched = false;
            script.Outcome = ScriptOutcome.Applied;
        }
    }

    private void PreviewScriptsOfTriggersARebuildDrops(IDbCommand tableCommand)
    {
        if (ChangeAuditReader.Peek(_product.Platform, tableCommand, _auditWatermark) is not { } rows) return;
        foreach (var (script, triggers) in ScriptsOfTriggersARebuildDrops(rows))
            SafeProgressLog($"    {script.LogPath} would run again: the rebuild drops {Described(triggers)}");
    }

    private static string Described(IEnumerable<TableTrigger> triggers) => string.Join(", ", triggers.Select(t => $"{t.Kind} {t.Name}"));

    // A trigger, rule or publication entry over a column the package removed cannot go back as it was, so the script that
    // creates it runs again.
    private void RequeueScriptsOfDroppedAttachments(IReadOnlyList<ChangeAuditRow> rows)
    {
        if (_product.Platform.GetBasePlatform() != Platform.PostgreSQL) return;
        var back = rows.Where(r => r.Action == "created").Select(r => (r.ObjectType, r.ObjectName)).ToHashSet();
        var gone = rows.Where(r => r.Action == "dropped" && r.ObjectType is "trigger" or "rule" or "publication" && !back.Contains((r.ObjectType, r.ObjectName)))
            .Select(r => (r.ObjectType, r.ObjectName)).ToHashSet();
        if (gone.Count == 0) return;
        foreach (var script in _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts)
                     .Where(s => PostgreSqlAttachment.In(s.Batches).Any(a => gone.Any(g => a.IsNamed(g.ObjectType, g.ObjectName)))))
        {
            RetractOutcome(script);
            script.HasBeenQuenched = false;
            script.Outcome = ScriptOutcome.Applied;
        }
    }

    // A script that goes back to the queue is reported once, for the run that counts.
    private void RetractOutcome(SqlScript script)
    {
        if (!script.HasBeenQuenched) return;
        ChangeAudit?.Retract(ObjectScriptClassifier.Classify(script.LogPath), GetPackageScriptPath(script.LogPath), script.Outcome == ScriptOutcome.Unchanged ? "unchanged" : "ran", AuditTarget);
    }

    // On PostgreSQL the indexes step drops what reads such a column, directly or through another view or routine, and then the
    // column. The scripts that create those objects wait for the final pass, which creates them again.
    private void HoldModulesOverColumnsStillToReplace(IDbCommand command)
    {
        if (_columnsStillToReplace.Count == 0 || _product.Platform.GetBasePlatform() != Platform.PostgreSQL) return;
        var readers = new List<(string Schema, string Name)>();
        command.CommandText = ColumnsStillToReplace.PostgreSqlReaders;
        using (var reader = command.ExecuteReader())
            while (reader.Read()) readers.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var script in readers.SelectMany(r => ScriptsCreating(r.Schema, r.Name)))
        {
            RetractOutcome(script);
            script.HasBeenQuenched = false;
            script.Outcome = ScriptOutcome.Applied;
            _heldForAColumn.Add(script);
        }
    }

    private List<(string Table, string Column, string Expression)> ReadColumnsStillToReplace(IDbCommand command)
    {
        var columns = new List<(string, string, string)>();
        // MySQL and MariaDB replace every such column in one statement, and their expressions call no stored function.
        if (_product.Platform.GetBasePlatform() == Platform.MySQL) return columns;
        command.CommandText = _product.Platform.GetBasePlatform() == Platform.SqlServer ? ColumnsStillToReplace.SqlServer : ColumnsStillToReplace.PostgreSql;
        using var reader = command.ExecuteReader();
        while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return columns;
    }

    // A view takes its table's columns when it is created (SELECT * is expanded then, or its metadata fixed), so after a
    // table change its text and its rendering can both match the stamp while it still describes the old table. A view
    // skipped as unchanged whose text names a table this run changed, or names such a view, goes back to the
    // after-tables pass, and none is skipped from here on. So does one that ran before the change, which then took the old
    // columns (or, on PostgreSQL, went with one that was dropped). They go to the end of their list with each after the views
    // it reads, since a view re-created ahead of the one it reads would take that one's old shape.
    private void RequeueViewsOverChangedTables(IDbCommand command, IReadOnlyList<ChangeAuditRow> rows)
    {
        var hasSchema = _product.Platform.GetBasePlatform() != Platform.MySQL;
        var changed = rows.Where(r => r.ObjectType is "table" or "column" && r.Action is "created" or "modified" or "dropped" or "renamed" or "rebuilt")
            .SelectMany(r => TableNamesIn(r.ObjectType, r.ObjectName, hasSchema))
            .Concat(_columnsStillToReplace.Select(c => c.Table)).ToList();
        if (changed.Count == 0) return;
        // A table or column only added was there already for the views that ran after that step.
        var changedSinceViewsRan = rows.Where(r => r.ObjectType is "table" or "column" && r.Action is "modified" or "dropped" or "rebuilt")
            .SelectMany(r => TableNamesIn(r.ObjectType, r.ObjectName, hasSchema))
            .Concat(_columnsStillToReplace.Select(c => c.Table)).ToHashSet(_tablesChangedThisRun.Comparer);
        lock (_tablesChangedGate)
        {
            _tablesChangedThisRun.UnionWith(changed);
            var views = _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts).Distinct()
                .Where(s => s.HasBeenQuenched && s.Error == null)
                .Select(s => (Script: s, Identity: ModuleScriptIdentity.Parse(s.Batches, _product.Platform)))
                .Where(v => v.Identity is { Kind: ModuleKind.View }).ToList();
            var skippedViews = views.Where(v => v.Script.Outcome == ScriptOutcome.Unchanged).ToList();
            var ranViews = views.Where(v => v.Script.Outcome == ScriptOutcome.Applied).ToList();
            var requeued = new List<(SqlScript Script, ModuleScriptIdentity Identity)>();
            List<(SqlScript Script, ModuleScriptIdentity Identity)> found;
            do
            {
                found = ranViews.Where(v => changedSinceViewsRan.Concat(_ranBeforeColumnsWereAdded.Contains(v.Script) ? changed : [])
                    .Any(name => Mentions(string.Join("\n", v.Script.Batches), name))).ToList();
                foreach (var view in found)
                {
                    ranViews.Remove(view);
                    changedSinceViewsRan.Add(view.Identity.Name);
                    if (!CanRunOverItself(view.Script) && ModuleDefinitionReader.Read(command, _product.Platform, view.Identity) != null)
                    {
                        lock (_lockObject) _progressLog.Warn($"{LogPrefix} {view.Script.LogPath} ran before a table it reads changed, and it cannot run twice, so its view may keep the old columns. Write it as {(_product.Platform.GetBasePlatform() == Platform.SqlServer ? "CREATE OR ALTER VIEW" : "CREATE OR REPLACE VIEW")}.");
                        continue;
                    }
                    view.Script.HasBeenQuenched = false;
                    ChangeAudit?.Retract(ObjectScriptClassifier.Classify(view.Script.LogPath), GetPackageScriptPath(view.Script.LogPath), "ran", AuditTarget);
                    _tablesChangedThisRun.Add(view.Identity.Name);
                    requeued.Add(view);
                }
            } while (found.Count > 0);
            do
            {
                found = skippedViews.Where(v => v.Script.Outcome == ScriptOutcome.Unchanged && NamesAChangedTable(v.Script)).ToList();
                foreach (var view in found)
                {
                    view.Script.HasBeenQuenched = false;
                    view.Script.Outcome = ScriptOutcome.Applied;
                    ChangeAudit?.Retract(ObjectScriptClassifier.Classify(view.Script.LogPath), GetPackageScriptPath(view.Script.LogPath), "unchanged", AuditTarget);
                    _tablesChangedThisRun.Add(view.Identity.Name);
                    requeued.Add(view);
                }
            } while (found.Count > 0);

            foreach (var view in ReadersLast(requeued))
                foreach (var list in new[] { _iteration.ObjectScripts, _iteration.AfterTablesObjectScripts }.Where(l => l.Remove(view)))
                    list.Add(view);
        }
    }

    private static bool CanRunOverItself(SqlScript script) => script.Batches.Any(b => RunsOverItself.IsMatch(b));

    private static readonly Regex RunsOverItself = new(@"\b(OR\s+(ALTER|REPLACE)|(DROP|ALTER)\s+VIEW)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static List<SqlScript> ReadersLast(List<(SqlScript Script, ModuleScriptIdentity Identity)> views)
    {
        var ordered = new List<SqlScript>();
        var remaining = views.ToList();
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(v => !remaining.Any(other => other != v && Mentions(string.Join("\n", v.Script.Batches), other.Identity.Name)));
            if (next.Script == null) next = remaining[0];
            ordered.Add(next.Script);
            remaining.Remove(next);
        }
        return ordered;
    }

    internal static bool Mentions(string text, string name) =>
        Regex.IsMatch(text, $@"(?<![\w$#@]){Regex.Escape(name)}(?![\w$#@])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A table row names [schema.]table, a column row [schema.]table.column. A name with a dot of its own can be read in more
    // than one way, and then every reading counts: running a view once too often leaves it as it was.
    internal static IEnumerable<string> TableNamesIn(string objectType, string objectName, bool hasSchema)
    {
        var parts = Regex.Replace(objectName, @"[\[\]""`]", "").Split('.');
        var end = objectType == "column" ? parts.Length - 1 : parts.Length;
        var first = hasSchema && end > 1 ? 1 : 0;
        for (var start = first; start < end; start++)
            for (var stop = objectType == "column" ? start + 1 : end; stop <= end; stop++)
                yield return string.Join('.', parts[start..stop]);
    }

    private bool NamesAChangedTable(SqlScript script)
    {
        lock (_tablesChangedGate)
        {
            if (_tablesChangedThisRun.Count == 0) return false;
            var text = string.Join("\n", script.Batches);
            return _tablesChangedThisRun.Any(name => Mentions(text, name));
        }
    }

    private List<SqlScript> ScriptsCreatingSecurityPolicy(string schema, string name)
    {
        var key = DeclaredObjects.Key(schema, name);
        return _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts)
            .Where(s => DeclaredObjects.SecurityPoliciesCreatedBy(s.Batches).Contains(key, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    private List<SqlScript> ScriptsCreating(string schema, string name)
    {
        var key = DeclaredObjects.Key(schema, name);
        return _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts)
            .Where(s => ModuleScriptIdentity.Parse(s.Batches, _product.Platform) is { } id && DeclaredObjects.Key(id.Schema, id.Name).Equals(key, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // What this iteration declares, read from the resolved JSON so a schema template's substituted names count.
    private DeclaredObjects DeclaredObjectsOfIteration(StringComparer names)
    {
        var modules = new HashSet<string>(names);
        foreach (var script in _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts))
            if (ModuleScriptIdentity.Parse(script.Batches, _product.Platform) is { } id) modules.Add(DeclaredObjects.Key(id.Schema, id.Name));
        var indexedViews = new HashSet<string>(names);
        foreach (var view in JsonObjects(IterationIndexedViewSchema))
            indexedViews.Add(DeclaredObjects.Key(view["Schema"]?.ToString() ?? "dbo", view["Name"]?.ToString()));
        var tables = new Dictionary<string, DeclaredTable>(names);
        foreach (var table in JsonObjects(IterationTableSchema))
        {
            tables[DeclaredObjects.Key(table["Schema"]?.ToString() ?? "dbo", table["Name"]?.ToString())] = new DeclaredTable(
                new HashSet<string>((table["CheckConstraints"] as JArray ?? []).Select(c => DeclaredObjects.Bare(c["Name"]?.ToString())), names),
                new HashSet<string>((table["Columns"] as JArray ?? []).Where(c => !string.IsNullOrWhiteSpace(c["ComputedExpression"]?.ToString())).Select(c => DeclaredObjects.Bare(c["Name"]?.ToString())), names),
                new HashSet<string>((table["Indexes"] as JArray ?? []).Select(i => DeclaredObjects.Bare(i["Name"]?.ToString())), names));
        }
        var securityPolicies = new HashSet<string>(
            _iteration.ObjectScripts.Concat(_iteration.AfterTablesObjectScripts).SelectMany(s => DeclaredObjects.SecurityPoliciesCreatedBy(s.Batches)),
            names);
        return new DeclaredObjects(modules, indexedViews, tables, securityPolicies);
    }

    private static IEnumerable<JObject> JsonObjects(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        var token = JToken.Parse(json);
        return token is JArray array ? array.OfType<JObject>() : token is JObject single ? [single] : [];
    }

    private void StashDependentModulePermissions(IDbCommand destCmd, SchemaBoundDependent module)
    {
        destCmd.CommandText = $"DECLARE @s NVARCHAR(MAX); EXEC SchemaSmith.CapturePermissions @Schema = N'{EscapeSqlLiteral(module.Schema)}', @Name = N'{EscapeSqlLiteral(module.Name)}', @Script = @s OUTPUT; SELECT @s;";
        if (destCmd.ExecuteScalar() is string script && script.Length > 0)
            _droppedDependentPermissions.Add(new PreservedModulePermissions(module.TypeDescription == "view" ? "view" : "function", module.Schema, module.Name, script));
    }

    private void StashIndexedViewPermissions(IDbCommand destCmd, SchemaBoundDependent view)
    {
        destCmd.CommandText = $"DECLARE @s NVARCHAR(MAX); EXEC SchemaSmith.CapturePermissions @Schema = N'{EscapeSqlLiteral(view.Schema)}', @Name = N'{EscapeSqlLiteral(view.Name)}', @Script = @s OUTPUT; SELECT @s;";
        if (destCmd.ExecuteScalar() is string script && script.Length > 0) _indexedViewPermissions.Add(($"[{view.Schema}].[{view.Name}]", script));
    }

    private void ReapplyStashedIndexedViewPermissions(IDbCommand tableCommand)
    {
        foreach (var (name, script) in _indexedViewPermissions)
        {
            tableCommand.CommandText = $"EXEC SchemaSmith.ReapplyPermissions @Script = N'{EscapeSqlLiteral(script)}', @ObjectType = N'view', @ObjectName = N'{EscapeSqlLiteral(name)}', @WhatIf = 0";
            tableCommand.ExecuteNonQuery();
        }
        _indexedViewPermissions.Clear();
    }

    #endregion

    #region Signatures of a changed module

    // ALTER strips a module's signatures, and the private key behind them cannot be scripted. Before a SQL Server module
    // script runs, the signatures a master-key-protected certificate or asymmetric key can make again are captured;
    // after the change applies they are made again, and the ones no key the server holds can make are warned about.
    private sealed record ModuleSignatures(string Script, string Unsignable);

    private ModuleSignatures CaptureModuleSignatures(IDbCommand destCmd, SqlScript script)
    {
        if (destCmd == null || _product.Platform.GetBasePlatform() != Platform.SqlServer) return null;
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
        if (identity == null) return null;
        try
        {
            ModuleSignatures result = null;
            Quietly(() =>
            {
                destCmd.CommandText = $"DECLARE @s NVARCHAR(MAX), @u NVARCHAR(MAX); EXEC SchemaSmith.CaptureSignatures @Schema = N'{EscapeSqlLiteral(identity.Schema)}', @Name = N'{EscapeSqlLiteral(identity.Name)}', @Script = @s OUTPUT, @Unsignable = @u OUTPUT; SELECT @s, @u;";
                using var reader = destCmd.ExecuteReader();
                if (!reader.Read()) return;
                var captured = reader.IsDBNull(0) ? null : reader.GetString(0);
                var unsignable = reader.IsDBNull(1) ? null : reader.GetString(1);
                result = captured == null && unsignable == null ? null : new ModuleSignatures(captured, unsignable);
            });
            return result;
        }
        catch (System.Data.Common.DbException ex)
        {
            CaptureFailed(script, ModuleAuditName(identity), "signatures", "before its script changed it", "would come back unsigned", ex, inPlaceAvoidsIt: false);
            return null;
        }
    }

    private sealed class CaptureUnreadableException(string message, Exception inner, string reason, string remedy) : Exception(message, inner)
    {
        public string Reason => reason;
        public string Remedy => remedy;
    }

    private sealed class ReapplyFailedException(string message, Exception inner) : Exception(message, inner);

    private void CaptureFailed(SqlScript script, string objectName, string what, string when, string consequence, Exception ex, bool inPlaceAvoidsIt,
        string remedy = null)
    {
        remedy ??= MissingHelper(ex) != null
            ? $"SchemaSmith's helpers are not in {_databaseName}: deploy once with KindleTheForge on."
            : _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"Grant the deploy login EXECUTE on SchemaSmith's routines and VIEW DEFINITION on {objectName}.",
                Platform.PostgreSQL => "Grant the deploy login USAGE on the \"SchemaSmith\" schema.",
                _ => $"Grant the deploy login EXECUTE on the procedures SchemaSmith_CapturePermissions and SchemaSmith_ReapplyPermissions in {_databaseName}."
            };
        var reason = $"Could not read the {what} on {objectName} {when} ({ex.Message.Trim()}), so the script was not run: {objectName} {consequence}.";
        // Only the grants are taken by a DROP; an in-place change still strips a SQL Server module's signatures.
        var message = $"{reason} {remedy}".TrimEnd() + (inPlaceAvoidsIt ? $" Or change the script so it alters {objectName} in place instead of dropping it." : "");
        // Running the script would take away what could not be read, so it is refused.
        script.HasBeenQuenched = false;
        // On SQL Server both reads run. When both fail, both reasons are said, a remedy they share once, and not the
        // in-place way round, which does not avoid the signatures read.
        if (script.Error is CaptureUnreadableException grants)
        {
            var reasons = $"{grants.Reason} {reason}";
            var remedies = grants.Remedy == remedy ? remedy : $"{grants.Remedy} {remedy}";
            script.Error = new CaptureUnreadableException($"{reasons} {remedies}", new AggregateException(grants.InnerException, ex), reasons, remedies);
        }
        else
            script.Error = new CaptureUnreadableException(message, ex, reason, remedy);
        _refused.Add(script);
    }

    private void ReapplyModuleSignatures(IDbCommand destCmd, SqlScript script, ModuleSignatures signatures)
    {
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
        var objectName = ModuleAuditName(identity);
        if (signatures.Unsignable != null) WarnUnsignable(objectName, signatures.Unsignable);
        if (signatures.Script == null) return;
        try
        {
            destCmd.CommandText = $"EXEC SchemaSmith.ReapplySignatures @Script = N'{EscapeSqlLiteral(signatures.Script)}', @ObjectType = N'{identity.Kind.ToString().ToLowerInvariant()}', @ObjectName = N'{EscapeSqlLiteral(objectName)}', @WhatIf = 0";
            destCmd.ExecuteNonQuery();
            DrainChangeAudit(destCmd);
        }
        catch (System.Data.Common.DbException ex)
        {
            // Left done, so no later pass runs it again (and reads the module it already recreated); reported by its error type.
            // After a failed grants put-back too, so both are said; the signatures are listed, since nothing else records them.
            var earlier = script.Error is ReapplyFailedException grants ? grants.Message + " " : "";
            script.Error = new ReapplyFailedException($"{earlier}The script applied, but {objectName} could not be signed again: {ex.Message.Trim().TrimEnd('.')}. Sign it by hand:{Environment.NewLine}{signatures.Script}", ex);
        }
    }

    private void WarnUnsignable(string objectName, string keys) =>
        _progressLog.Warn($"{objectName} was signed by {keys}, whose private key is not encrypted by the database master key, so SchemaQuench cannot sign it again after the change. Sign it by hand.");

    #endregion

    #region Permissions around a dropped module

    // A script that drops its module takes the module's grants with it (and, on SQL Server, its extended properties).
    // They are captured before the script runs and put back after it; under WhatIf the capture is only reported. The
    // first capture is kept per script, because a retry pass after a failed attempt may find the module already gone.
    private readonly Dictionary<SqlScript, string> _capturedModulePermissions = new();
    // A MariaDB package whose halves are in two scripts: the specification's DROP takes the body's grants, which wait here,
    // by the package's name, for the script that creates the body.
    private readonly Dictionary<string, string> _packageBodyPermissions = new(StringComparer.OrdinalIgnoreCase);

    private string CaptureModulePermissions(IDbCommand destCmd, SqlScript script)
    {
        if (destCmd == null) return null;
        if (_capturedModulePermissions.TryGetValue(script, out var kept)) return kept;
        if (ModuleScriptIdentity.Parse(script.Batches, _product.Platform) is not { } identity) return null;
        if (identity.Kind == ModuleKind.PackageBody && _packageBodyPermissions.TryGetValue(identity.Name, out var waiting)) return waiting;
        if (!ModuleScriptIdentity.DropsModule(script.Batches, _product.Platform)) return null;
        if (identity.Kind is not (ModuleKind.Procedure or ModuleKind.Function or ModuleKind.View or ModuleKind.Package or ModuleKind.PackageBody)) return null;
        var basePlatform = _product.Platform.GetBasePlatform();
        // MySQL keys a view's grants by name, so a dropped view keeps them with no help.
        if (basePlatform == Platform.MySQL && identity.Kind == ModuleKind.View) return null;
        try
        {
            var captured = CapturedPermissions(destCmd, identity, identity.Kind, GrantsSomething(script));
            if (identity.Kind == ModuleKind.Package && CapturedPermissions(destCmd, identity, ModuleKind.PackageBody, GrantsSomething(script)) is { } ofTheBody)
            {
                if (identity.CreatesPackageBody) captured = DeniesFirst(captured, ofTheBody);
                else _packageBodyPermissions[identity.Name] = ofTheBody;
            }
            if (captured != null) _capturedModulePermissions[script] = captured;
            return captured;
        }
        catch (System.Data.Common.DbException ex)
        {
            var name = ModuleAuditName(identity);
            // MariaDB 13.1: the capture refuses when it cannot carry the routine's denies (SchemaSmith_CapturePermissions).
            if (ex.Message.Contains("SELECT on mysql.global_priv is needed", StringComparison.Ordinal))
                CaptureFailed(script, name, "denies", "before its script dropped it", "would come back without them", ex, inPlaceAvoidsIt: true,
                    remedy: $"Grant SELECT on mysql.global_priv to the account that installed SchemaSmith's helpers in {_databaseName}; that table also holds every account's password hash, so grant it only where that is acceptable.");
            else if (ex.Message.Contains("cannot put back", StringComparison.Ordinal) || ex.Message.Contains("Cannot read the denies", StringComparison.Ordinal))
                CaptureFailed(script, name, "denies", "before its script dropped it", "would come back without them", ex, inPlaceAvoidsIt: true, remedy: "");
            else
                CaptureFailed(script, name, "grants", "before its script dropped it", "would come back without them", ex, inPlaceAvoidsIt: true);
            return null;
        }
    }

    private static bool GrantsSomething(SqlScript script) =>
        script.Batches.Any(b => System.Text.RegularExpressions.Regex.IsMatch(b, @"\bGRANT\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));

    private string CapturedPermissions(IDbCommand destCmd, ModuleScriptIdentity identity, ModuleKind kind, bool scriptGrants)
    {
        object value = null;
        Quietly(() =>
        {
            destCmd.CommandText = _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"DECLARE @s NVARCHAR(MAX); EXEC SchemaSmith.CapturePermissions @Schema = N'{EscapeSqlLiteral(identity.Schema)}', @Name = N'{EscapeSqlLiteral(identity.Name)}', @Script = @s OUTPUT; SELECT @s;",
                Platform.PostgreSQL => $"SELECT \"SchemaSmith\".\"CapturePermissions\"('{EscapeSqlLiteral(identity.Schema)}', '{EscapeSqlLiteral(identity.Name)}', '{ModuleKindWord(kind)}')",
                _ => $"CALL SchemaSmith_CapturePermissions('{EscapeMySqlLiteral(_databaseName)}', '{EscapeMySqlLiteral(identity.Name)}', '{ModuleKindWord(kind)}')"
            };
            value = destCmd.ExecuteScalar();
            if (scriptGrants || _product.Platform.GetBasePlatform() != Platform.PostgreSQL) return;
            // A run without kindling may meet the helpers of an earlier version, which lack this one.
            destCmd.CommandText = "SELECT to_regproc('\"SchemaSmith\".\"ModuleDefaultPrivilegeChanges\"') IS NOT NULL";
            if (destCmd.ExecuteScalar() is not true) return;
            destCmd.CommandText = $"SELECT \"SchemaSmith\".\"ModuleDefaultPrivilegeChanges\"('{EscapeSqlLiteral(identity.Schema)}', '{EscapeSqlLiteral(identity.Name)}')";
            if (destCmd.ExecuteScalar() is string changes) value = (value as string) + changes;
        });
        return value == null || value is DBNull ? null : value.ToString();
    }

    // The put-back runs the statements in order, so no half is granted before the other's deny is back.
    private static string DeniesFirst(string specification, string body) =>
        string.Join("\n", $"{specification}\n{body}".Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(s => s.StartsWith("DENY ", StringComparison.Ordinal) ? 0 : 1));

    private static string AuditObjectType(ModuleKind kind) =>
        kind == ModuleKind.PackageBody ? "package" : kind.ToString().ToLowerInvariant();

    private void ReapplyModulePermissions(IDbCommand destCmd, SqlScript script, string captured)
    {
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
        var objectType = AuditObjectType(identity.Kind);
        var objectName = ModuleAuditName(identity);
        try
        {
            destCmd.CommandText = _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"EXEC SchemaSmith.ReapplyPermissions @Script = N'{EscapeSqlLiteral(captured)}', @ObjectType = N'{objectType}', @ObjectName = N'{EscapeSqlLiteral(objectName)}', @WhatIf = 0",
                Platform.PostgreSQL => $"CALL \"SchemaSmith\".\"ReapplyPermissions\"('{EscapeSqlLiteral(captured)}', '{objectType}', '{EscapeSqlLiteral(objectName)}', FALSE)",
                _ => $"CALL SchemaSmith_ReapplyPermissions('{EscapeMySqlLiteral(captured)}', '{objectType}', '{EscapeMySqlLiteral(objectName)}', 0)"
            };
            destCmd.ExecuteNonQuery();
            _capturedModulePermissions.Remove(script);
            if (identity.Kind == ModuleKind.PackageBody) _packageBodyPermissions.Remove(identity.Name);
            // The procedure records 'reapplied' on this session, which is not the one the table work is drained from.
            DrainChangeAudit(destCmd);
        }
        catch (System.Data.Common.DbException ex)
        {
            // Left done, so no later pass runs it again (and drops the module a second time); reported by its error type.
            // The grants are listed: they were read only into this run's memory, and the next run finds the module without them.
            script.Error = new ReapplyFailedException($"The script applied, but the grants its DROP took off {objectName} could not be put back: {ex.Message.Trim().TrimEnd('.')}. {CreatorWithoutRights(destCmd)}Put them back by hand:{Environment.NewLine}{captured}", ex);
        }
    }

    // MySQL 5.7.16 to 5.7.22 and MariaDB 10.2.13 to 10.2.16 leave out the creator's rights, and say so only in a server warning.
    private string CreatorWithoutRights(IDbCommand destCmd)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return "";
        try
        {
            destCmd.CommandText = "SELECT VERSION()";
            return VersionHelper.RoutineCreatorGetsNoRights(destCmd.ExecuteScalar()?.ToString(), _product.Platform)
                ? "This version of the server gives the account that creates a routine no right on it, so the deploying account has none to pass on. "
                  + "Run the statements below as an account that holds the rights, or give the deploying account ALTER ROUTINE and EXECUTE on the database before the run. "
                : "";
        }
        catch (System.Data.Common.DbException)
        {
            return "";
        }
    }

    private string ModuleAuditName(ModuleScriptIdentity identity) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"[{identity.Schema}].[{identity.Name}]",
        Platform.PostgreSQL => QuoteIdent(identity.Schema) + "." + QuoteIdent(identity.Name),
        _ => identity.Name
    };

    // quote_ident's rule: a plain lower-case identifier stays bare.
    private static string QuoteIdent(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name ?? "", "^[a-z_][a-z0-9_]*$") ? name : "\"" + (name ?? "").Replace("\"", "\"\"") + "\"";

    private static string ModuleKindWord(ModuleKind kind) => kind switch
    {
        ModuleKind.Procedure => "PROCEDURE",
        ModuleKind.Function => "FUNCTION",
        ModuleKind.Package => "PACKAGE",
        ModuleKind.PackageBody => "PACKAGE BODY",
        _ => "VIEW"
    };

    // A MySQL literal reads a backslash as an escape unless NO_BACKSLASH_ESCAPES is on.
    private static string EscapeMySqlLiteral(string value) => (value ?? "").Replace("\\", "\\\\").Replace("'", "''");

    #endregion

    #region Unchanged-module stamps

    // An object script is not re-run when the text the deploy would run and the module the server renders are both
    // as they were after the last apply. The two hashes are kept per script in SchemaSmith's ScriptStamp table; a
    // hand change on the server changes the rendering, so the script runs. A script with no single recognisable
    // CREATE, a script from a folder declared without an ObjectType, an [ALWAYS] script, a '-- SchemaSmith: AlwaysRun'
    // sentinel, a RunScriptsTwice run, or the setting turned off never stamps. A WhatIf run reads stamps and writes none.
    private sealed record ScriptStampProbe(string PathHash, string ScriptPath, string TextHash, ModuleScriptIdentity Identity, bool Unchanged,
        bool Stamped = true, string Reason = null);

    private static readonly Regex AlwaysRunSentinel = new(@"--\s*SchemaSmith:\s*AlwaysRun\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A script no deploy can stamp, because it runs every time or creates no single module the stamp can name.
    private bool NeverStamped(SqlScript script, DatabaseScriptSlot slot) =>
        ShouldAlwaysRun(script.Name) || HasAlwaysRunSentinel(script)
        || slot is not (DatabaseScriptSlot.Object or DatabaseScriptSlot.AfterTablesObject) || script.ObjectType == ScriptObjectType.None
        // One half of a package runs whenever the other does, since a specification that is created again drops the body.
        || ModuleScriptIdentity.Parse(script.Batches, _product.Platform) is null or { Kind: ModuleKind.PackageBody } or { Kind: ModuleKind.Package, CreatesPackageBody: false };

    internal static bool HasAlwaysRunSentinel(SqlScript script) => script.Batches.Any(b => AlwaysRunSentinel.IsMatch(b));

    private ScriptStampProbe ProbeScriptStamp(IDbCommand destCmd, SqlScript script, DatabaseScriptSlot slot)
    {
        if (destCmd == null || !_skipUnchangedObjects || _runScriptsTwice || NeverStamped(script, slot)) return null;
        var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);

        var scriptPath = GetRelativeScriptPath(script.LogPath);
        var pathHash = StampPathHash(scriptPath, _schemaName);
        var textHash = Sha256(string.Join("\n", script.Batches));
        var unchanged = false;
        var stamped = false;
        try
        {
            destCmd.CommandText = $"SELECT {Q("TextHash")}, {Q("DefinitionHash")} FROM {ScriptStampTable} {StampFilter(pathHash)}";
            string storedText = null, storedDefinition = null;
            using (var reader = destCmd.ExecuteReader())
            {
                if (reader.Read()) { storedText = reader.GetString(0); storedDefinition = reader.GetString(1); stamped = true; }
            }
            string reason;
            if (!stamped)
                reason = ModuleDefinitionReader.ReadAll(destCmd, _product.Platform, identity) == null ? ModuleRunReason.Missing : ModuleRunReason.NotStamped;
            else if (storedText != textHash)
                reason = script.Batches.Any(b => TokenHelper.GetTokensFromString(b).Count > 0) ? ModuleRunReason.UnresolvedToken : ModuleRunReason.ScriptChanged;
            else if (identity.Kind == ModuleKind.View && NamesAChangedTable(script))
                reason = ModuleRunReason.TableChanged;
            else
            {
                var rendering = ModuleDefinitionReader.ReadAll(destCmd, _product.Platform, identity);
                unchanged = rendering != null && Sha256(rendering) == storedDefinition;
                reason = unchanged ? null : rendering == null ? ModuleRunReason.Missing : ModuleRunReason.ServerChanged;
                // A release up to 2026.12.0 stamped the first module of a batch only, which says nothing about the others.
                if (reason == ModuleRunReason.ServerChanged && identity.Later.Count > 0
                    && Sha256(ModuleDefinitionReader.Read(destCmd, _product.Platform, identity) ?? "") == storedDefinition)
                    (stamped, reason) = (false, ModuleRunReason.NotStamped);
            }
            return new ScriptStampProbe(pathHash, scriptPath, textHash, identity, unchanged, stamped, reason);
        }
        catch (System.Data.Common.DbException e)
        {
            // The script runs as if never stamped; said once, so an unreadable stamp is not read as one never written.
            if (Interlocked.CompareExchange(ref _stampReadError, e.Message, null) == null)
            {
                var line = $"The script stamps could not be read ({e.Message.TrimEnd('.')}), so whether an object script changed cannot be said: each runs as if never stamped. Grant this account SELECT on SchemaSmith's ScriptStamp table.";
                // A data fix loses nothing but the skip, so --ExitNonZeroOnWarning does not fail it; a preview or drift check
                // reports every script as changed, which is worth the warning.
                if (IsDataFix && !IsWhatIf && !IsDrift) SafeProgressLog(line);
                else SafeProgressLogWarn(line);
            }
            return null;
        }
    }

    private string _stampReadError;

    /// <summary>Why an object script runs: its probe's answer, or, with no probe, why it has none.</summary>
    private string RunReason(SqlScript script, DatabaseScriptSlot slot, ScriptStampProbe probe)
    {
        if (probe != null) return probe.Reason;
        if (ShouldAlwaysRun(script.Name)) return ModuleRunReason.AlwaysName;
        if (HasAlwaysRunSentinel(script)) return ModuleRunReason.AlwaysRunComment;
        if (NeverStamped(script, slot)) return ModuleRunReason.NotAModule;
        if (!_skipUnchangedObjects) return ModuleRunReason.SkipUnchangedOff;
        if (_runScriptsTwice) return ModuleRunReason.RunScriptsTwice;
        return _stampReadError != null ? ModuleRunReason.StampUnreadable : ModuleRunReason.NotStamped;
    }

    private void RecordScriptStamp(IDbCommand destCmd, ScriptStampProbe stamp)
    {
        try
        {
            var rendering = ModuleDefinitionReader.ReadAll(destCmd, _product.Platform, stamp.Identity);
            destCmd.CommandText = $"DELETE FROM {ScriptStampTable} {StampFilter(stamp.PathHash)}";
            destCmd.ExecuteNonQuery();
            if (rendering == null) return;
            destCmd.CommandText = $"INSERT INTO {ScriptStampTable} ({Q("ProductName")}, {Q("TemplateName")}, {Q("PathHash")}, {Q("ScriptPath")}, {Q("TextHash")}, {Q("DefinitionHash")}) " +
                                  $"VALUES ({Literal(_product.Name)}, {Literal(_template.Name)}, '{stamp.PathHash}', {Literal(stamp.ScriptPath)}, '{stamp.TextHash}', '{Sha256(rendering)}')";
            destCmd.ExecuteNonQuery();
        }
        catch (System.Data.Common.DbException ex)
        {
            if (_stampWriteFailureLogged) return;
            _stampWriteFailureLogged = true;
            SafeProgressLog($"    Could not record the script stamp, so object scripts will run again next time: {ex.Message}");
        }
    }

    internal string StampFilter(string pathHash) =>
        $"WHERE {Q("ProductName")} = {ExactLiteral(_product.Name)} AND {Q("TemplateName")} = {ExactLiteral(_template.Name)} AND {Q("PathHash")} = '{pathHash}'";

    private string ScriptStampTable => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "[SchemaSmith].[ScriptStamp]",
        Platform.PostgreSQL => "\"SchemaSmith\".\"ScriptStamp\"",
        _ => "SchemaSmith_ScriptStamp"
    };

    private string Q(string column) => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"[{column}]",
        Platform.PostgreSQL => $"\"{column}\"",
        _ => column
    };

    // Each tenant of a schema template has its own modules, so its own stamp: sharing one, the tenants overwrote each
    // other's and none of them ever read as unchanged. A template without a schema keeps the key it always had.
    internal static string StampPathHash(string scriptPath, string schemaName) =>
        Sha256(string.IsNullOrEmpty(schemaName) ? scriptPath : scriptPath + "|" + schemaName);

    private static string Sha256(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant();

    #endregion

    private void ResetDb(IDbCommand destCmd)
    {
        try
        {
            // A PostgreSQL connection stays in its database, and Npgsql's ChangeDatabase reopens it on another session, which
            // loses the deploy lock and the session settings the connection was opened with.
            if (_product.Platform.GetBasePlatform() == Platform.PostgreSQL) return;
            destCmd.CommandText = QuoteUseDatabase(_databaseName);
            destCmd.ExecuteNonQuery();
        }
        catch
        {
            // ignore error resetting db
        }
    }

    private void QuenchTemplateScriptsWithCheckpoint(IDbCommand destCmd, string slot, List<SqlScript> scripts, DatabaseScriptSlot checkpointSlot)
    {
        FollowTransactionsOf(checkpointSlot);
        var history = _trackRunOnceMigrations ? GetCompletedEntriesBySlot(destCmd, slot) : RunOnceHistory.Empty;
        var heldBack = ScriptsRecordedForAnother(slot, scripts.Where(s => !s.HasBeenQuenched), history);
        foreach (var script in scripts.Where(s => !s.HasBeenQuenched))
        {
            var record = RunOnceRecordOf(script, history.Paths);
            if (record == null && heldBack.Contains(script))
            {
                script.HasBeenQuenched = true;
                SafeProgressLog($"    Skipping (previously quenched) {script.LogPath}");
            }
            else if (record == null)
            {
                if (_checkpointing.HasCompletedScript(DbScope, checkpointSlot.ToString(), script.LogPath))
                {
                    script.HasBeenQuenched = true;
                    SafeProgressLog($"    Skipping (previously quenched per checkpoint) {script.LogPath}");
                    continue;
                }

                QuenchOneScript(destCmd, script, _runScriptsTwice && ShouldAlwaysRun(script.Name));
                if (script.HasBeenQuenched)
                {
                    _checkpointing.MarkScriptCompleted(DbScope, checkpointSlot.ToString(), script.LogPath);
                    MigrationScripts?.Record(_server, _databaseName, _schemaName ?? "", _template.Name, checkpointSlot.ToString(), GetRelativeScriptPath(script.LogPath),
                        script.Outcome == ScriptOutcome.Skipped ? "Skipped" : "Ran");
                    if (_trackRunOnceMigrations && !ShouldAlwaysRun(script.Name))
                        MarkScriptCompleted(destCmd, script, slot);
                }
            }
            else
            {
                script.HasBeenQuenched = true;
                SafeProgressLog($"    Skipping (previously quenched) {script.LogPath}");
                LogRespelledRecord(script, record);
                if (record != GetRelativeScriptPath(script.LogPath))
                    MarkScriptCompleted(destCmd, script, slot);
            }
        }

        RefuseATransactionLeftOpen(destCmd, checkpointSlot);
        if (_trackRunOnceMigrations && _pruneObsoleteMigrationTracking)
            RemoveObsoleteCompletedScriptEntries(destCmd, slot, scripts, history.Mine);

        _debugFileLocation = "";
        LogScriptErrors(scripts);
    }

    // The record that says a run-once script has run: its path, the path respelled in case, or the key a zip once recorded.
    private string RunOnceRecordOf(SqlScript script, IReadOnlyList<string> alreadyRan) => ShouldAlwaysRun(script.Name) ? null : RecordOf(script, alreadyRan);

    /// <summary>
    /// Warns of the scripts that only another product's or template's record names, and returns those that stay not run.
    /// Up to 2026.12.0 the lookup went by the database's rules, so any such record counted as the script's own.
    /// </summary>
    private HashSet<SqlScript> ScriptsRecordedForAnother(string slot, IEnumerable<SqlScript> scripts, RunOnceHistory history)
    {
        HashSet<SqlScript> heldBack = [];
        if (history.OtherProducts.Count == 0 && history.OtherTemplates.Count == 0) return heldBack;
        var pending = scripts.Where(s => !ShouldAlwaysRun(s.Name) && RunOnceRecordOf(s, history.Paths) == null).ToList();

        // Whether that product is another one or this one's earlier spelling cannot be told, so nothing runs that did not run before.
        foreach (var product in history.OtherProducts.GroupBy(r => r.Product, StringComparer.Ordinal))
        {
            var paths = product.Select(r => r.Path).ToList();
            var named = pending.Where(s => !heldBack.Contains(s) && RecordOf(s, paths) != null).ToList();
            if (named.Count == 0) continue;
            heldBack.UnionWith(named);
            RunOnceWarning($"{slot} scripts not run, because {TrackingTableName()} records them for product '{product.Key}', which the database reads as '{_product.Name}': {PathsOf(named)}. "
                           + $"If '{product.Key}' is another product, give each script a file name it does not use, and it runs. If it is this product's earlier name, set ProductName to '{_product.Name}' in those records.");
        }

        // The table's key takes the two for one until a kindle has changed it: run now, the script could not be recorded and would run on every deploy.
        var runs = history.KeepsTemplatesApart || !_suppressKindling;
        foreach (var template in history.OtherTemplates.GroupBy(r => r.Template, StringComparer.Ordinal))
        {
            var paths = template.Where(r => !RecordedInThisRun(r)).Select(r => r.Path).ToList();
            var allPaths = template.Select(r => r.Path).ToList();
            var named = pending.Where(s => !heldBack.Contains(s) && RecordOf(s, runs ? paths : allPaths) != null).ToList();
            if (named.Count == 0) continue;
            if (!runs) heldBack.UnionWith(named);
            RunOnceWarning(runs
                ? $"{slot} scripts of template '{_template.Name}' {(_whatIfOnly ? "would run" : "run")} now, because they are not recorded for this template: {PathsOf(named)}. Up to 2026.12.0 the record of template '{template.Key}' was taken for this template's, so they may never have run here."
                : $"{slot} scripts of template '{_template.Name}' not run: {PathsOf(named)}. {TrackingTableName()} records them for template '{template.Key}' and, as an earlier release made it, cannot hold a record for each. Deploy once with KindleTheForge on; the scripts run then.");
        }
        return heldBack;
    }

    private string PathsOf(IEnumerable<SqlScript> scripts) => string.Join(", ", scripts.Select(s => $"'{GetRelativeScriptPath(s.LogPath)}'"));

    private bool RecordedInThisRun(RunOnceRecord record) =>
        MigrationScripts?.Snapshot().Any(r => r.Server == _server && r.Database == _databaseName && r.Template == record.Template && r.Path == record.Path) == true;

    private void RunOnceWarning(string message)
    {
        lock (_lockObject) _progressLog.Warn($"{LogPrefix} {message}");
    }

    private string RecordOf(SqlScript script, IReadOnlyList<string> alreadyRan)
    {
        var record = RunOnceRecords.For(GetRelativeScriptPath(script.LogPath), alreadyRan, PackageScriptPaths);
        if (record != null) return record;
        var preZipFixKey = GetPreZipFixScriptPath(script.LogPath);
        return preZipFixKey != null && alreadyRan.Contains(preZipFixKey) ? preZipFixKey : null;
    }

    private HashSet<string> _packageScriptPaths;

    private HashSet<string> PackageScriptPaths => _packageScriptPaths ??=
        _template.ScriptFolders.SelectMany(f => f.Scripts).Select(s => GetRelativeScriptPath(s.LogPath)).ToHashSet(StringComparer.Ordinal);

    private void LogRespelledRecord(SqlScript script, string record)
    {
        var path = GetRelativeScriptPath(script.LogPath);
        if (record != path && string.Equals(record, path, StringComparison.OrdinalIgnoreCase))
            SafeProgressLog($"    '{path}' has already run, recorded as '{record}': the two differ only in case, so it is not run again");
    }

    private void RefuseRunOnceScriptsOneRecordCannotTellApart(IDbCommand command)
    {
        if (!_trackRunOnceMigrations) return;
        foreach (var (slot, scripts) in new[]
                 {
                     ("Before", _template.BeforeScripts), ("Between Table And Keys", _template.BetweenTablesAndKeysScripts),
                     ("After Table", _template.AfterTableScripts), ("After", _template.AfterScripts)
                 })
        {
            var pairs = RunOnceRecords.OneRecordForTwo(command, _product.Platform, scripts.Where(s => !ShouldAlwaysRun(s.Name)).Select(s => GetRelativeScriptPath(s.LogPath)));
            if (pairs.Count == 0) continue;
            throw new RunFailedException($"Template '{_template.Name}': the {slot} scripts "
                                         + string.Join("; ", pairs.Select(p => $"'{p.First}' and '{p.Second}'"))
                                         + $" are one name to {TrackingTableName()} (collation {pairs[0].Collation}{(_product.Platform.GetBasePlatform() == Platform.MySQL ? $", first {RunOnceRecords.MySqlKeyLength} characters" : "")}), which records what has run, so one of the two would run again on every deploy. "
                                         + "Rename one. Nothing in this database was changed.");
        }
    }

    private void RemoveObsoleteCompletedScriptEntries(IDbCommand destCmd, string slot, List<SqlScript> scripts, IReadOnlyList<RunOnceRecord> mine)
    {
        foreach (var obsolete in mine.Where(r => IsObsoleteTrackingEntry(r.Path, scripts)))
        {
            destCmd.CommandText = GetDeleteCompletedScriptSql(
                _product.Name, slot, obsolete.Path, _template.Name, DbScope.SchemaName ?? "");
            try
            {
                destCmd.ExecuteNonQuery();
            }
            catch (DbException ex) when (!IsMissingTable(ex))
            {
                throw new RunFailedException(RunOncePruneFailure(slot, TrackingTableName(), TrackingTableGrants(), ex.Message));
            }
        }
    }

    internal static string RunOncePruneFailure(string slot, string trackingTable, string grantsNeeded, string engineError) =>
        $"The {slot} scripts ran and were recorded, but the run-once records of scripts no longer in the package could not be "
        + $"removed from {trackingTable}. Grant the deploy login SELECT, INSERT and DELETE on {grantsNeeded}.{Environment.NewLine}"
        + $"  {engineError.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)}";

    // D13: always run, so no run-once tracking; a resumed run skips the scripts that succeeded in it. Stops at the first
    // failure and reports that script alone -- the scripts after it did not run, and did not fail.
    private void QuenchSetupScripts(IDbCommand destCmd, IDbCommand silentCmd, List<SqlScript> scripts)
    {
        FollowTransactionsOf(DatabaseScriptSlot.Setup);
        foreach (var script in scripts.Where(s => !s.HasBeenQuenched))
        {
            if (_checkpointing.HasCompletedScript(DbScope, DatabaseScriptSlot.Setup.ToString(), script.LogPath))
            {
                script.HasBeenQuenched = true;
                SafeProgressLog($"    Skipping (previously quenched per checkpoint) {script.LogPath}");
                continue;
            }

            ResolveOwnQueryTokens(silentCmd, script);
            QuenchOneScript(destCmd, script, _runScriptsTwice);
            if (!script.HasBeenQuenched)
            {
                _debugFileLocation = "";
                LogScriptErrors([script]);
            }
            _checkpointing.MarkScriptCompleted(DbScope, DatabaseScriptSlot.Setup.ToString(), script.LogPath);
            MigrationScripts?.Record(_server, _databaseName, _schemaName ?? "", _template.Name, DatabaseScriptSlot.Setup.ToString(),
                GetRelativeScriptPath(script.LogPath), script.Outcome == ScriptOutcome.Skipped ? "Skipped" : "Ran");
        }
        RefuseATransactionLeftOpen(destCmd, DatabaseScriptSlot.Setup);
    }

    internal void WhatIfLogSetupScripts(IDbCommand destCmd, List<SqlScript> scripts)
    {
        var entries = new List<WhatIfConsoleEntry>();
        var refused = new List<SqlScript>();
        foreach (var script in scripts)
        {
            if (RefusedInPreview(destCmd, script)) { refused.Add(script); continue; }
            entries.Add(new WhatIfConsoleEntry("apply", "APPLY", script.LogPath));
            WhatIf?.Record(WhatIfCategory.Apply, LogPrefix, GetPackageScriptPath(script.LogPath));
        }
        foreach (var line in WhatIfConsoleFormatter.Render(entries, WhatIfConsoleDetail))
            SafeProgressLog(line);
        LogScriptErrors(refused);
    }

    internal static bool ShouldAlwaysRun(string scriptName) => AlwaysMarker.RunsEveryTime(scriptName);

    // Only an absent tracking table reads as "nothing has run yet". Any other failure -- the deploy login cannot read the
    // table -- would make every run-once script run again, so the run stops before running one.
    private RunOnceHistory GetCompletedEntriesBySlot(IDbCommand destCmd, string slot)
    {
        var entries = new List<RunOnceRecord>();
        // SQL Server reports a denied SELECT as a message on this connection rather than an exception, and hides a table
        // the login has no rights on, so it is asked directly.
        if (_product.Platform.GetBasePlatform() == Platform.SqlServer)
        {
            // A preview (--WhatIf, --Drift) runs no script, so it records nothing and needs only to read the table.
            destCmd.CommandText = "SELECT ISNULL(HAS_PERMS_BY_NAME(N'SchemaSmith.CompletedMigrationScripts', N'OBJECT', N'SELECT'), 0)"
                                  + (_whatIfOnly ? "" : " & ISNULL(HAS_PERMS_BY_NAME(N'SchemaSmith.CompletedMigrationScripts', N'OBJECT', N'INSERT'), 0)");
            if (Convert.ToInt32(destCmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                throw new RunFailedException(_whatIfOnly
                    ? $"Cannot read which {slot} scripts have already run: the login has no SELECT on {TrackingTableName()}, so the preview "
                      + $"cannot say which would run. Grant the login SELECT on {TrackingTableName()}."
                    : $"Cannot read or record which {slot} scripts have already run: the deploy login has no SELECT and INSERT on "
                      + $"{TrackingTableName()}. Nothing in the slot was run, because a run-once script would run again. "
                      + $"Grant the deploy login SELECT, INSERT and DELETE on {TrackingTableName()}.");
        }
        try
        {
            var collation = _product.Platform.GetBasePlatform() == Platform.PostgreSQL ? null : RunOnceRecords.TemplateNameCollation(destCmd, _product.Platform);
            var keepsTemplatesApart = RunOnceRecords.KeepsTemplatesApart(destCmd, _product.Platform);
            destCmd.CommandText = GetSelectCompletedScriptsSql(
                _product.Name, slot, _template.Name, DbScope.SchemaName ?? "", collation);
            using var reader = destCmd.ExecuteReader();
            while (reader.Read())
                entries.Add(new RunOnceRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            return RunOnceHistory.Of(entries, _product.Name, _template.Name, _packageTemplates, keepsTemplatesApart);
        }
        catch (DbException ex) when (IsMissingTable(ex))
        {
            return RunOnceHistory.Empty;
        }
        catch (DbException ex)
        {
            throw new RunFailedException(RunOnceReadFailure(slot, TrackingTableName(), TrackingTableGrants(), ex.Message));
        }
    }

    // The engine's own text follows the sentence rather than sitting inside it: PostgreSQL's carries a blank line and a
    // POSITION detail, which split the instruction across three log lines.
    internal static string RunOnceReadFailure(string slot, string trackingTable, string grantsNeeded, string engineError) =>
        $"Cannot read which {slot} scripts have already run from {trackingTable}. Nothing in the slot was run, because a run-once "
        + $"script would run again. Grant the deploy login SELECT, INSERT and DELETE on {grantsNeeded}.{Environment.NewLine}"
        + $"  {engineError.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)}";

    private void MarkScriptCompleted(IDbCommand destCmd, SqlScript script, string slot)
    {
        try
        {
            destCmd.CommandText = GetInsertCompletedScriptSql(
                GetRelativeScriptPath(script.LogPath), _product.Name, slot,
                _template.Name, DbScope.SchemaName ?? "");
            destCmd.ExecuteNonQuery();
        }
        catch (DbException ex) when (IsMissingTable(ex))
        {
            // Never kindled.
        }
        catch (DbException ex) when (IsDuplicateKey(ex))
        {
            ReplaceRecordOfTheSameKey(destCmd, script, slot);
        }
        catch (DbException ex)
        {
            script.HasBeenQuenched = false;
            script.Error = new Exception($"The script applied, but could not be recorded as run, so the next deploy would run it again: {ex.Message}. "
                                         + $"Grant the deploy login SELECT, INSERT and DELETE on {TrackingTableGrants()}.", ex);
        }
    }

    // The key can ignore case, so what is in the way is the script's record under another spelling, or its own. Left as it is,
    // the script would not be found recorded and would run again. In one transaction: a lost record is a second run.
    private void ReplaceRecordOfTheSameKey(IDbCommand destCmd, SqlScript script, string slot)
    {
        void Run(string sql)
        {
            destCmd.CommandText = sql;
            destCmd.ExecuteNonQuery();
        }

        var path = GetRelativeScriptPath(script.LogPath);
        try
        {
            Run(_product.Platform.GetBasePlatform() == Platform.SqlServer ? "BEGIN TRANSACTION" : "START TRANSACTION");
            Run(GetDeleteCompletedScriptSql(_product.Name, slot, path, _template.Name, DbScope.SchemaName ?? "", exactSpelling: false));
            Run(GetInsertCompletedScriptSql(path, _product.Name, slot, _template.Name, DbScope.SchemaName ?? ""));
            Run("COMMIT");
        }
        catch (DbException ex)
        {
            try { Run(_product.Platform.GetBasePlatform() == Platform.SqlServer ? "IF @@TRANCOUNT > 0 ROLLBACK" : "ROLLBACK"); }
            catch (DbException) { /* the first error is the one to report */ }
            script.HasBeenQuenched = false;
            script.Error = new Exception($"The script has run, but its record could not be written under its present path, so the next deploy could run it again: {ex.Message}. "
                                         + $"Grant the deploy login SELECT, INSERT and DELETE on {TrackingTableGrants()}.", ex);
        }
    }

    private string TrackingTableName() => _product.Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SchemaSmith.CompletedMigrationScripts",
        Platform.PostgreSQL => "\"SchemaSmith\".\"CompletedMigrationScripts\"",
        _ => "SchemaSmith_CompletedMigrationScripts"
    };

    private string TrackingTableGrants() => _product.Platform.GetBasePlatform() == Platform.PostgreSQL
        ? $"{TrackingTableName()} (and USAGE on the schema)"
        : TrackingTableName();

    private static bool IsMissingTable(DbException ex) => ex switch
    {
        SqlException { Number: 208 } or SqlServerErrorException { Number: 208 } => true,
        Npgsql.PostgresException { SqlState: "42P01" or "3F000" } => true,
        MySqlConnector.MySqlException { Number: 1146 } => true,
        _ => false
    };

    // A SchemaSmith helper the run needed is not in the database: a table, a procedure or function, or (PostgreSQL) the schema.
    // The table-quench connection on SQL Server reports errors as SqlServerErrorException, keeping the number.
    internal static Exception MissingHelper(Exception e)
    {
        for (var ex = e; ex != null; ex = ex.InnerException)
        {
            if (!ex.Message.Contains("SchemaSmith", StringComparison.OrdinalIgnoreCase)) continue;
            if (ex is SqlServerErrorException { Number: 208 or 2812 }) return ex;
            if (ex is DbException db && (IsMissingTable(db) || db is SqlException { Number: 2812 }
                    or Npgsql.PostgresException { SqlState: "42883" } or MySqlConnector.MySqlException { Number: 1305 }))
                return db;
        }
        return null;
    }

    private static bool IsDuplicateKey(DbException ex) => ex switch
    {
        SqlException { Number: 2627 or 2601 } or SqlServerErrorException { Number: 2627 or 2601 } => true,
        Npgsql.PostgresException { SqlState: "23505" } => true,
        MySqlConnector.MySqlException { Number: 1062 } => true,
        _ => false
    };

    // The summary, drift report and preview list are shared and compared between runs, so a script is named by its path in
    // the package, not by where this machine keeps the package (which can carry a user name).
    internal string GetPackageScriptPath(string filePath) =>
        ProductQuench.MakeScriptPathRelative(filePath, Path.GetDirectoryName(LongPathSupport.StripLongPathPrefix(_product.FilePath ?? "")) ?? "");

    // Both sides in one separator before the template folder comes off: a zipped package's entries use '/' on every OS,
    // and on Windows Path.GetDirectoryName turns the template's into '', so the folder was never stripped and a zip
    // recorded a different key from the same package deployed as a folder.
    internal string GetRelativeScriptPath(string filePath)
    {
        var stripped = LongPathSupport.StripLongPathPrefix(filePath).Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var templateDir = string.IsNullOrEmpty(_template.FilePath)
            ? ""
            : (Path.GetDirectoryName(_template.LogPath) ?? "").Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (templateDir.Length > 0) stripped = stripped.Replace(templateDir, "");
        return stripped.TrimStart(Path.AltDirectorySeparatorChar);
    }

    // TRANSITIONAL (2026.12.0 zip run-once keys; roadmap "Transitional code"): the key a zipped package recorded on Windows
    // before 2026.12.0, or null where it is the same as today's. A script recorded under it has run; the next run re-keys it.
    internal string GetPreZipFixScriptPath(string filePath)
    {
        if (string.IsNullOrEmpty(_template.FilePath)) return null;
        var stripped = LongPathSupport.StripLongPathPrefix(filePath);
        var templateDir = Path.GetDirectoryName(_template.LogPath) ?? "";
        if (templateDir.Length > 0) stripped = stripped.Replace(templateDir, "");
        var legacy = stripped.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).TrimStart(Path.AltDirectorySeparatorChar);
        return legacy == GetRelativeScriptPath(filePath) ? null : legacy;
    }

    #endregion

    #region Error Logging

    private void LogScriptErrors(List<SqlScript> scripts)
    {
        // A script that applied but whose grants or signatures could not be put back is done, yet failed.
        if (scripts.All(x => x.HasBeenQuenched && x.Error is not ReapplyFailedException)) return;

        var directory = ResolveArtifactDirectory();
        var failures = new List<ScriptFailure>();
        foreach (var sqlScript in scripts.Where(s => !s.HasBeenQuenched || s.Error is ReapplyFailedException))
        {
            sqlScript.Outcome = ScriptOutcome.Failed;

            string artifactPath = null;
            try
            {
                var header = $"Failed: {_server}.{_databaseName}" +
                             $"{(string.IsNullOrEmpty(_schemaName) ? "" : $" [Schema: {_schemaName}]")}" +
                             $" [{sqlScript.LogPath}] — {sqlScript.Error?.Message}";
                var fileName = GetDebugFileName($"Failed {Path.GetFileNameWithoutExtension(sqlScript.Name)}");
                if (DebugSql.Enabled)
                {
                    artifactPath = ResolvedSqlArtifactWriter.WriteFailureArtifact(directory, DebugSqlOwner, header,
                        sqlScript.Batches, FailingBatchIndex(sqlScript), fileName);
                    SafeProgressLogError($"    Resolved SQL written to: {artifactPath}");
                    SafeErrorLogError($"Unable to quench '{sqlScript.LogPath}': {sqlScript.Error?.Message} — resolved SQL: {artifactPath}");
                }
                else
                    SafeProgressLogError($"    {DebugSql.HowToGetIt(directory)}");
            }
            catch (Exception artifactEx)
            {
                SafeProgressLog($"    Could not write resolved-SQL artifact for '{sqlScript.LogPath}': {artifactEx.Message}");
            }

            // A command stopped by a timeout setting is reported once, by the line that names the setting; the driver's own
            // text for it ("Execution Timeout Expired", "Exception while reading from stream") goes to the error log alone.
            if (TimeoutKind(sqlScript.Error) == null)
                SafeProgressLogError($"Unable to quench '{sqlScript.LogPath}': {sqlScript.Error?.Message}");
            else
                SafeErrorLogError($"Unable to quench '{sqlScript.LogPath}': {sqlScript.Error?.Message}");
            _reportedFailed.Add(sqlScript);
            failures.Add(new ScriptFailure(sqlScript.LogPath, sqlScript.Error?.Message, artifactPath, sqlScript.Error));
        }

        // #338 refinement: carry the per-script specifics so the failure roll-up surfaces the
        // specific error + artifact (parity with mechanical failures) instead of a generic message.
        throw new ScriptQuenchException(failures);
    }

    // The batch that raised the error; the last one only when the error came before any batch ran.
    internal static int FailingBatchIndex(SqlScript script) => script.FailedBatchIndex ?? script.Batches.Count - 1;

    /// <summary>
    /// Shared artifact-on-failure wrap for the two single-statement validation scripts
    /// (BaselineValidationScript, VersionStampScript). Mirrors <see cref="LogScriptErrors"/>'s
    /// header/artifact-write shape but operates on a single already-resolved <c>command.CommandText</c>
    /// rather than a <see cref="SqlScript"/> batch list — an artifact-write failure is swallowed (soft
    /// log only) so it never masks the original exception being rethrown by the caller.
    /// </summary>
    private void WriteValidationFailureArtifact(IDbCommand command, string label, Exception error)
    {
        try
        {
            var header = $"Failed: {_server}.{_databaseName}" +
                         $"{(string.IsNullOrEmpty(_schemaName) ? "" : $" [Schema: {_schemaName}]")}" +
                         $" [{label}] — {error.Message}";
            if (!DebugSql.Enabled)
            {
                SafeProgressLogError($"    {DebugSql.HowToGetIt(ResolveArtifactDirectory())}");
                _debugSqlHintLogged = true;
                return;
            }
            var fileName = GetDebugFileName($"Failed {label}");
            var path = ResolvedSqlArtifactWriter.WriteFailureArtifact(ResolveArtifactDirectory(), DebugSqlOwner, header,
                new[] { command.CommandText }, 0, fileName);
            SafeProgressLogError($"    Resolved SQL written to: {path}");
        }
        catch (Exception artifactEx)
        {
            SafeProgressLog($"    Could not write resolved-SQL artifact for '{label}': {artifactEx.Message}");
        }
    }

    /// <summary>
    /// Per-tenant log discipline (design §5.8): when this is a schema-template iteration, every log
    /// line carries a <c>[Schema: &lt;name&gt;]</c> prefix so a 100-iteration deploy log is still
    /// greppable per tenant. Empty schema name (regular template) skips the prefix entirely.
    /// <para>Visible to tests (matches the existing <c>internal Platform Platform</c> /
    /// <c>internal string ProductName</c> / <c>internal string SchemaName</c> pattern) so tests can
    /// assert the prefix shape without reflection.</para>
    /// </summary>
    internal string LogPrefix => string.IsNullOrEmpty(_schemaName)
        ? $"[{_server}].[{_databaseName}]"
        : $"[{_server}].[{_databaseName}] [Schema: {_schemaName}]";

    /// <summary>
    /// Builds the debug script filename used by <see cref="LogSqlScript"/>. For schema-template
    /// iterations the schema name is appended as a suffix so parallel iterations of the same
    /// database write to distinct files — without it, sibling iterations collide on a single
    /// path and hit a Win32 file-sharing violation that throws before the SQL batch executes
    /// (slice-3 audit bug B2). Regular templates leave <c>_schemaName</c> empty, so the
    /// suffix is omitted and the pre-slice-3 filename shape is preserved.
    /// </summary>
    internal string GetDebugFileName(string label)
    {
        var schemaSuffix = string.IsNullOrEmpty(_schemaName) ? "" : $".{FileNameEncoder.Encode(_schemaName)}";
        return $"SchemaQuench - {label} {FileNameEncoder.Encode(_server)}.{FileNameEncoder.Encode(_databaseName)}{schemaSuffix}.sql";
    }

    private bool _explicitTimestampDefaultsReadOnlyReported;

    // A failed data delivery writes its own file and says how to get it; the work unit's failure line and roll-up use them.
    private string _dataDeliveryArtifact;
    private bool _debugSqlHintLogged;

    // A TIMESTAMP column must be created with the default it declares. With explicit_defaults_for_timestamp off the
    // engine invents one, so the table steps run with it on and give the session its own value back afterwards. User
    // scripts on the same connection keep the server's setting.
    private IDisposable PinExplicitTimestampDefaults(IDbCommand tableCommand)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return null;
        return MySqlSessionSettings.UseExplicitTimestampDefaults(tableCommand, () =>
        {
            if (_explicitTimestampDefaultsReadOnlyReported || !DeclaresATimestampTheServerWouldDefault(_template.Tables)) return;
            _explicitTimestampDefaultsReadOnlyReported = true;
            SafeProgressLog("  explicit_defaults_for_timestamp is OFF and this server or account does not let a session change it, so a " +
                            "TIMESTAMP NOT NULL column declared without a default gets one the server chooses. Declare the " +
                            "default, or turn the variable ON in the server configuration.");
        });
    }

    // The note is about a TIMESTAMP NOT NULL declared without a default; a package with none has nothing to be told.
    internal static bool DeclaresATimestampTheServerWouldDefault(IEnumerable<Table> tables) =>
        tables.SelectMany(t => t.Columns).Any(c => !c.Nullable && string.IsNullOrWhiteSpace(c.Default)
            && (c.DataType ?? "").TrimStart().StartsWith("TIMESTAMP", StringComparison.OrdinalIgnoreCase));

    private void SafeProgressLog(string msg)
    {
        lock (_lockObject)
        {
            _progressLog.Info($"{LogPrefix} {msg}");
            FailureCtx.Log(msg);
        }
    }

    // SQL Server stores a name in the code page of the database's collation unless the collation is UTF-8, so a declared name
    // with a letter the page cannot hold is stored changed. The deploy says so, one line per stored form, and deploys exactly as
    // it would have. Names of ASCII letters alone are not sent, so most deploys make no query; a check the account cannot run
    // is skipped with a line saying so.
    /// <summary>The query that reads how this database stores the declared names; a test points it elsewhere to make it fail.</summary>
    internal Func<string, IReadOnlyList<string>, string> CodePageQuery { get; set; } = CodePageNames.Query;

    private void WarnOfNamesTheCodePageChanges(IDbCommand command)
    {
        var names = CodePageNames.NeedingCheck(CodePageNames.DeclaredNames(_product.Name, IterationTableSchema));
        if (names.Count == 0) return;
        var folded = new List<(string Declared, string Stored)>();
        try
        {
            // On this connection SQL Server reports an error as a message, which the deploy would log as an error of its own.
            Quietly(() =>
            {
                command.Parameters.Clear();
                command.CommandText = CodePageQuery(_databaseName, names);
                using var reader = command.ExecuteReader();
                while (reader.Read()) folded.Add((reader.GetString(0), reader.GetString(1)));
            });
        }
        catch (DbException e)
        {
            SafeProgressLog($"  Whether this database's code page keeps every declared name could not be checked: {e.Message}");
            return;
        }
        foreach (var line in CodePageNames.Warnings(folded)) SafeProgressLogWarn(line);
    }

    private void SafeProgressLogWarn(string msg)
    {
        lock (_lockObject)
        {
            _progressLog.Warn($"{LogPrefix} {msg}");
            FailureCtx.Log(msg);
        }
    }

    private void SafeProgressLogError(string msg)
    {
        lock (_lockObject)
        {
            _progressLog.Error($"{LogPrefix} {msg}");
            FailureCtx.Log(msg);
        }
    }

    private void SafeErrorLogError(string msg)
    {
        lock (_lockObject) _errorLog.Error($"{LogPrefix} {msg}");
    }

    #endregion

    #region Platform Message Handlers

    private void OnSqlServerInfoMessage(object sender, SqlInfoMessageEventArgs e)
    {
        if (_muteServerMessages) return;
        foreach (SqlError err in e.Errors)
        {
            if (err.Class > 10)
            {
                // Preserve the error number so deadlock detection (1205) keys on the code, not
                // the locale-dependent message. Errors surfaced here (severity ≤ 16) are never
                // thrown as SqlException on this connection (FireInfoMessageEventOnUserErrors).
                var error = new SqlServerErrorException(err.Number, err.Message);
                if (_runningScript && SentinelClassifier.IsShouldNotApply(error))
                {
                    // The script calls itself off: not an error to log. One it raised before that still fails it.
                    _infoMessageException ??= error;
                    continue;
                }
                _infoMessageException = error;

                // Deadlock victims (1205) are recoverable: ExecuteNonQueryHandlingMessages retries
                // the idempotent convergence proc. Don't hard-log them here — otherwise a deadlock
                // that the retry *recovers* still surfaces as a scary error (and unlike PostgreSQL,
                // where the deadlock is thrown and caught silently by the retry loop, SQL Server
                // delivers it through this InfoMessage handler before the retry loop sees it). If
                // retries exhaust, the propagated exception is logged by the caller's per-iteration
                // failure handling; the retry loop logs an Info note on each recoverable attempt.
                if (DeadlockClassifier.IsSqlServerDeadlock(err.Number, err.Message)) continue;
                // Likewise a lock timeout while a contention retry is running: the retry loop logs the wait, and the
                // timeout that ends the step is logged by the failure handling.
                if (_retryingContention && DeadlockClassifier.IsLockTimeout(_infoMessageException)) continue;
                // A best-effort step reports its own failure, once, at the level the run treats it; the error is still
                // captured above, so the command still throws it to that step.
                if (_quietServerErrors) continue;

                SafeProgressLogError(err.Message);
                if (!string.IsNullOrWhiteSpace(_debugFileLocation))
                {
                    SafeProgressLogError("");
                    SafeProgressLogError($"Resolved SQL written to: {_debugFileLocation}");
                }

                SafeErrorLogError("");
                SafeErrorLogError(err.Message);
                SafeErrorLogError($"  at Line: {err.LineNumber}");
                SafeErrorLogError("");
            }
            else if (_product != null)
            {
                if (VerboseLogging || err.State == 100)
                    LogServerMessage($"      {err.Message}");
            }
        }
    }

    private bool _quietServerErrors;

    // A package script is running: the one place the sentinel is a skip and not an error.
    private bool _runningScript;

    // Runs a best-effort step with SQL Server's error lines left to the step: unlike muting, the error is still captured,
    // so the step's own handler sees it and says what it means for the run.
    private void Quietly(Action step)
    {
        var was = _quietServerErrors;
        _quietServerErrors = true;
        try { step(); }
        finally { _quietServerErrors = was; }
    }

    private void OnPostgreSqlNotice(object sender, NpgsqlNoticeEventArgs e)
    {
        if (_muteServerMessages) return;
        if (ShouldLogPostgreSqlNotice(e.Notice.MessageText, e.Notice.Where, VerboseLogging))
            LogServerMessage($"      {e.Notice.MessageText}");
    }

    // Read once per deploy, on the first server message, not once per message.
    private bool? _verboseLogging;
    private bool VerboseLogging => _verboseLogging ??=
        FactoryContainer.ResolveOrCreate<IConfigurationRoot>()[SettingsKeys.VerboseLogging]?.ToLowerInvariant() == "true";

    // SchemaSmith's own routines report progress through RAISE NOTICE, so those always log, as SQL Server's state-100
    // messages do. Most are raised from a block the routine builds and EXECUTEs, and the context names the innermost
    // frame first -- PL/pgSQL function inline_code_block line N at RAISE -- with the routine further down the chain, so
    // it is looked for anywhere in it. A notice raised by anything else -- a user script's DO block or function -- has
    // no SchemaSmith frame and logs only with VerboseLogging.
    internal static bool ShouldLogPostgreSqlNotice(string messageText, string where, bool verboseLogging)
    {
        if (messageText.EndsWith("does not exist, skipping", StringComparison.Ordinal) || messageText.EndsWith("already exists, skipping", StringComparison.Ordinal)) return false;
        return verboseLogging || (where?.Contains("PL/pgSQL function \"SchemaSmith\".", StringComparison.Ordinal) ?? false);
    }

    // A message a SchemaSmith routine raises with a WARNING: prefix names a declared change the deploy did not apply,
    // or a state the next deploy will not fix. It is logged as a warning so ExitNonZeroOnWarning sees it; every other
    // server message is progress.
    internal static bool IsServerWarning(string message) =>
        message != null && message.TrimStart().StartsWith("WARNING:", StringComparison.Ordinal);

    // A preview's working name for an object declared under a name that a rename frees; the log shows the declared one.
    private string WithDeclaredNames(string msg)
    {
        if (!_whatIfOnly || msg == null || !msg.Contains(ObjectNameSpelling.ReusedMark, StringComparison.Ordinal)) return msg;
        _reusedNames ??= NamesDeclaredAgain();
        return ObjectNameSpelling.WithoutReusedMark(msg, _reusedNames);
    }

    private List<string> NamesDeclaredAgain()
    {
        var names = _template.Tables.Select(t => (t.Name, t.OldName)).Concat(_template.Tables.SelectMany(t => t.Columns).Select(c => (c.Name, c.OldName)))
            .Select(n => (Name: StringHelper.StripIdentifierWrapper(n.Name), OldName: StringHelper.StripIdentifierWrapper(n.OldName))).ToList();
        var old = names.Where(n => n.OldName != "").Select(n => n.OldName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Select(n => n.Name).Where(old.Contains).Distinct(StringComparer.Ordinal).ToList();
    }

    internal void LogServerMessage(string msg)
    {
        msg = WithDeclaredNames(msg);
        if (!IsServerWarning(msg))
        {
            SafeProgressLog(msg);
            return;
        }
        lock (_lockObject)
        {
            _progressLog.Warn($"{LogPrefix} {LevelPrefixConverter.WithoutWarningPrefix(msg)}");
            FailureCtx.Log(msg);
        }
    }

    #endregion

    #region WhatIf Logging

    // Console verbosity for the WhatIf per-script lines (--WhatIfDetail). Default 'normal' preserves
    // the one-line-per-script output; 'concise' collapses each section to per-category counts. The
    // WhatIf?.Record(...) calls below are unconditional — the summary file is never affected by this.
    private static WhatIfDetail WhatIfConsoleDetail =>
        WhatIfConsoleFormatter.ParseDetail(CommandLineParser.ValueOfSwitch("WhatIfDetail", "normal"));

    // Callers pass overlapping lists across the two Object/AfterTablesObject WhatIf calls per
    // scope (mirroring the real path's two QuenchDatabaseObjectsWithCheckpoint passes), so this
    // gates on HasBeenQuenched exactly as the real path does — a script already logged here in an
    // earlier call is skipped, and each script is flagged once it's logged.
    internal void WhatIfLogScripts(List<SqlScript> scripts, DatabaseScriptSlot slot, IDbCommand destCmd = null, bool finalPass = false)
    {
        var entries = new List<WhatIfConsoleEntry>();
        var refused = new List<SqlScript>();
        foreach (var script in scripts.Where(s => !s.HasBeenQuenched))
        {
            script.HasBeenQuenched = true;
            var probe = ProbeScriptStamp(destCmd, script, slot);
            // Once per script: a refused script stays not done and comes through each later preview step again.
            if (IsDrift && _driftRecorded.Add(script)) RecordDriftModule(destCmd, script, slot, probe);
            if (probe is { Unchanged: true })
            {
                script.Outcome = ScriptOutcome.Unchanged;
                entries.Add(new WhatIfConsoleEntry("skip (unchanged)", "SKIP (unchanged)", script.LogPath));
                WhatIf?.Record(WhatIfCategory.Skip, LogPrefix, GetPackageScriptPath(script.LogPath));
                ChangeAudit?.Record(ObjectScriptClassifier.Classify(script.LogPath), GetPackageScriptPath(script.LogPath), "unchanged", target: AuditTarget);
                continue;
            }
            if (script.Error is CaptureUnreadableException) script.Error = null;
            var capturedGrants = CaptureModulePermissions(destCmd, script);
            var capturedSignatures = CaptureModuleSignatures(destCmd, script);
            // The deploy would refuse this script, so it is not shown as applied; left not done, it is read again by each later
            // preview step and, as in the deploy, fails the target at the final pass, after the table changes are shown.
            if (script.Error is CaptureUnreadableException) { refused.Add(script); continue; }
            entries.Add(new WhatIfConsoleEntry("apply", "APPLY", script.LogPath));
            WhatIf?.Record(WhatIfCategory.Apply, LogPrefix, GetPackageScriptPath(script.LogPath), RunReason(script, slot, probe));
            if (capturedGrants != null)
            {
                var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
                var name = ModuleAuditName(identity);
                // A MariaDB deny is captured first, so the script's first line says whether there is one.
                var what = capturedGrants.StartsWith("DENY ", StringComparison.Ordinal) ? "grants and denies" : "grants";
                SafeProgressLog($"    Would re-apply the {what} on {name} after {script.LogPath}");
                ChangeAudit?.Record(AuditObjectType(identity.Kind), name, "wouldReapply", target: AuditTarget);
            }
            if (capturedSignatures is { } signatures)
            {
                var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
                var name = ModuleAuditName(identity);
                if (signatures.Script != null)
                {
                    SafeProgressLog($"    Would sign {name} again after {script.LogPath}");
                    ChangeAudit?.Record(identity.Kind.ToString().ToLowerInvariant(), name, "wouldResign", target: AuditTarget);
                }
                if (signatures.Unsignable != null) WarnUnsignable(name, signatures.Unsignable);
            }
            if (SchemaBoundPlanFor(destCmd, script) is { } plan)
            {
                var identity = ModuleScriptIdentity.Parse(script.Batches, _product.Platform);
                if (!plan.CanProceed)
                {
                    var why = SchemaBoundDependents.BlockedMessage(identity.Schema, identity.Name, plan);
                    _progressLog.Warn("    The real run would stop at " + script.LogPath + ": " + why);
                    ChangeAudit?.Record(ObjectScriptClassifier.Classify(script.LogPath), GetPackageScriptPath(script.LogPath), WouldRefuseException.Action, target: AuditTarget, detail: why);
                }
                foreach (var drop in plan.Drops)
                {
                    SafeProgressLog($"    Would drop {drop.Dependent.Display} before re-applying {script.LogPath}; the run would put it back");
                    ChangeAudit?.Record(drop.AuditType, drop.AuditName, "wouldDrop", target: AuditTarget);
                }
            }
        }
        foreach (var line in WhatIfConsoleFormatter.Render(entries, WhatIfConsoleDetail))
            SafeProgressLog(line);
        if (!IsDrift && !_saidDefinitionsAreNotTried && entries.Any(e => e.Category == "apply"))
        {
            _saidDefinitionsAreNotTried = true;
            SafeProgressLog("    A preview does not send object scripts to the server: an error in a definition shows only when it is deployed");
        }
        if (finalPass && refused.Count > 0) LogScriptErrors(refused);
    }

    private void RecordDataDelivery(string label)
    {
        if (IsWhatIf)
        {
            WhatIf?.Record(WhatIfCategory.Deliver, LogPrefix, label);
            ChangeAudit?.Record("dataDelivery", label, "wouldDeliver", target: AuditTarget);
        }
        else
            ChangeAudit?.Record("dataDelivery", label, "delivered", target: AuditTarget);
    }

    internal void WhatIfLogTableDataScripts(IDbCommand destCmd, List<SqlScript> scripts)
    {
        var entries = new List<WhatIfConsoleEntry>();
        var refused = new List<SqlScript>();
        foreach (var script in scripts)
        {
            if (RefusedInPreview(destCmd, script)) { refused.Add(script); continue; }
            entries.Add(new WhatIfConsoleEntry("deliver", "DELIVER", Path.GetFileNameWithoutExtension(script.LogPath)));
            WhatIf?.Record(WhatIfCategory.Deliver, LogPrefix, GetPackageScriptPath(script.LogPath));
        }
        foreach (var line in WhatIfConsoleFormatter.Render(entries, WhatIfConsoleDetail))
            SafeProgressLog(line);
        LogScriptErrors(refused);
    }

    private bool _saidDefinitionsAreNotTried;
    private readonly HashSet<SqlScript> _driftRecorded = [];
    private readonly HashSet<SqlScript> _refused = [];
    private readonly HashSet<SqlScript> _reportedFailed = [];

    // A refused script is reported with the final object pass's failures, which a target that fails at an earlier step never
    // reaches; a refusal still standing then is said here. One that a later read cleared leaves nothing behind.
    internal void ReportOutstandingRefusals()
    {
        foreach (var script in _refused.Where(s => !s.HasBeenQuenched && s.Error is CaptureUnreadableException && !_reportedFailed.Contains(s)))
            SafeProgressLogError($"Unable to quench '{script.LogPath}': {script.Error.Message}");
    }

    /// <summary>
    /// H1: whether a module script is drift. Its stamp answers when there is one; with none, a module the server does not have
    /// is missing, and one it has cannot be compared -- it always "would apply" -- so it is unverifiable, never counted. A
    /// script no deploy can stamp runs every deploy, and is left out as those are.
    /// </summary>
    private void RecordDriftModule(IDbCommand destCmd, SqlScript script, DatabaseScriptSlot slot, ScriptStampProbe probe)
    {
        if (DriftCapture == null || probe is { Unchanged: true }) return;
        if (probe == null && NeverStamped(script, slot)) return;
        var state = probe == null ? DriftModuleState.Unverifiable
            : probe.Stamped ? DriftModuleState.WouldApply
            : ModuleDefinitionReader.ReadAll(destCmd, _product.Platform, probe.Identity) == null ? DriftModuleState.Missing
            : DriftModuleState.Unverifiable;
        DriftCapture.RecordModule(AuditTarget, GetPackageScriptPath(script.LogPath), state, RunReason(script, slot, probe));
    }

    internal void WhatIfLogTemplateScripts(IDbCommand destCmd, string slot, List<SqlScript> scripts, DatabaseScriptSlot checkpointSlot)
    {
        var history = _trackRunOnceMigrations ? GetCompletedEntriesBySlot(destCmd, slot) : RunOnceHistory.Empty;
        var heldBack = ScriptsRecordedForAnother(slot, scripts, history);
        var entries = new List<WhatIfConsoleEntry>();
        var refused = new List<SqlScript>();
        foreach (var script in scripts)
        {
            var record = RunOnceRecordOf(script, history.Paths);
            if (record != null || heldBack.Contains(script))
            {
                if (record != null) LogRespelledRecord(script, record);
                entries.Add(new WhatIfConsoleEntry("skip", "SKIP (previously quenched)", script.LogPath));
                WhatIf?.Record(WhatIfCategory.Skip, LogPrefix, GetPackageScriptPath(script.LogPath));
            }
            else if (!IsDrift && RefusedInPreview(destCmd, script)) refused.Add(script);   // a drift check asks only whether it was deployed
            else
            {
                entries.Add(new WhatIfConsoleEntry("apply", "APPLY", script.LogPath));
                WhatIf?.Record(WhatIfCategory.Apply, LogPrefix, GetPackageScriptPath(script.LogPath));
                // A script that runs every deploy says nothing about whether this one is deployed.
                if (IsDrift && _trackRunOnceMigrations && !ShouldAlwaysRun(script.Name))
                    DriftCapture?.RecordMigration(AuditTarget, GetPackageScriptPath(script.LogPath), slot);
            }
        }
        foreach (var line in WhatIfConsoleFormatter.Render(entries, WhatIfConsoleDetail))
            SafeProgressLog(line);
        LogScriptErrors(refused);
    }

#endregion
}
