// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using log4net;
using Microsoft.Extensions.Configuration;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Checkpointing;
using Schema.Isolators;
using Schema.Utility;
using Schema.Validation.Checks;
using SchemaQuench.Settings;
using Schema.Domain.Settings;
using Schema.Settings;
using Schema.Reporting;
using SchemaQuench.Reporting;
using Schema.Configuration;

namespace SchemaQuench;

public class ProductQuench
{
    private readonly IConfigurationRoot _config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
    private readonly LogHygieneOptions _logHygiene;
    private readonly ILog _errorLog = LogFactory.GetLogger("ErrorLog");
    private readonly ILog _progressLog = LogFactory.GetLogger("ProgressLog");
    private readonly Product _product = LoadPackage(() => Product.Load());

    private readonly bool _whatIfOnly;
    private readonly int _maxThreads;
    private readonly string _primaryServer;
    private readonly List<string> _secondaryServers = [];
    private readonly bool _runScriptsTwice;
    private readonly bool _skipKindling;
    private readonly bool _exitZeroOnDowngrade;
    private readonly bool _forceReKindle;
    private readonly bool _updateTables;
    private readonly bool _deliverData;
    private readonly bool _trackRunOnceMigrations;
    private readonly bool _protectedMode;
    private readonly IReadOnlyList<string> _targetTemplates;
    private readonly IReadOnlyList<string> _targetDatabases;
    private readonly IReadOnlyList<string> _targetSchemas;
    private readonly IReadOnlyDictionary<string, TemplateTarget> _templateTargets;
    private readonly ICheckpointing _checkpointing;
    private readonly SessionTimeouts _timeouts = SessionTimeouts.Default;
    private int _warnedOverrideWithoutUserVariables;
    private readonly Dictionary<string, TargetVersionInfo> _detectedVersions = new(StringComparer.OrdinalIgnoreCase);
    // Read once per server and handed to each of its units; units run in parallel.
    private readonly ConcurrentDictionary<string, ServerEngineFacts> _serverEngineFacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ContentionLog _contention = new();
    private readonly DestructivePolicy _destructive = DestructivePolicy.Default;
    private bool _updateFailed;

    // Run-level timing collector (#243 Deployment Summary Report, slice 1). Started/stopped around
    // the whole run and handed to each DatabaseQuench work unit (see the object-initializer at the
    // DatabaseQuench construction site) so per-slot Record calls land in one shared collector for a
    // later slice to assemble into the report.
    private readonly RunTiming _runTiming = new();

    // Thread-safe collection of every migration script that actually ran this run, across both
    // template-scoped scripts (handed down to each DatabaseQuench, see the object-initializer at
    // the DatabaseQuench construction site) and product-folder scripts run directly below (#243
    // Deployment Summary Report, E4b). A later slice (E4d) maps this into the report's
    // migrationScripts[].
    private readonly MigrationScriptCapture _migrationScripts = new();

    // Thread-safe collection of every WhatIf-mode would-apply/skip/deliver entry across the run
    // (handed down to each DatabaseQuench, see the object-initializer at the DatabaseQuench
    // construction site) (#243 Deployment Summary Report, E4c). A later slice (E4d) maps this into
    // the report's whatIf section for WhatIf-mode runs.
    private readonly WhatIfCapture _whatIf = new();

    // Object-change audit collector (#243 E5). Handed to each DatabaseQuench work unit; the 4 table
    // procs write session-scoped audit rows that DatabaseQuench drains at end of work unit, and
    // object-script "ran" rows are recorded C#-side. Assembled into the report's objectChanges.
    private readonly ChangeAuditCapture _changeAudit = new();

    // H1: a drift check -- a preview whose answer is whether the deploy would change anything.
    private readonly bool _drift;
    private readonly DriftFailOn _driftFailOn;
    private readonly TableScope _tableScope;
    // By template name: the tables a table scope left out, still declared, so no template's deploy reads them as removed.
    internal Dictionary<string, List<Table>> TablesLeftOut { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly DriftCapture _driftCapture = new();
    private readonly int _driftTier = -1;
    internal bool IsDrift => _drift;
    internal int DriftTier => _driftTier;
    internal DriftReport DriftReport { get; private set; }
    private static readonly ConcurrentDictionary<string, object> DriftDatabaseLocks = new();

    // Thread-safe collection of every scope failure (tenant work units today; product/server
    // phases as their capture is added), rendered once into the end-of-run roll-up.
    private readonly ConcurrentBag<FailureRecord> _failureRecords = new();
    private bool _rollupEmitted;
    private bool _anyFailure;

    // Deployment summary report (#243, E4e). _startedUtc marks the run's wall-clock start
    // (captured first thing in the QuenchProduct wrapper); _summaryWritten guards
    // WriteDeploymentSummary so an abort-path write can never double-fire alongside the
    // normal-completion write.
    private DateTime _startedUtc;
    // The same id is on every structured log line of the run (RunContext, started by Main).
    private readonly Guid _runId = RunContext.Id;
    private Task<PackageIdentity> _packageIdentity;
    private DeploymentRecordRun _deploymentRecord;
    private bool _summaryWritten;
    // Captured pre-run (before this run marks any of its own steps complete) so the report
    // reflects whether the run RESUMED — reading the checkpoint at emit time would see this
    // run's own in-progress completions and report true for nearly every run.

    // Thread-safe collection of every work unit's outcome + duration (#243 Deployment Summary
    // Report, slice E4a). Passive capture only — a later slice (E4d) assembles this into the
    // report's targets[]; nothing reads it yet.
    private readonly ConcurrentBag<TargetResult> _targetResults = new();

    /// <summary>Snapshot of every work unit's captured outcome so far. Used by a later slice (E4d).</summary>
    internal IReadOnlyCollection<TargetResult> TargetResults => _targetResults.ToArray();
    internal IReadOnlyCollection<FailureRecord> FailureRecords => _failureRecords.ToArray();

    internal MigrationScriptCapture MigrationScripts => _migrationScripts;

    internal WhatIfCapture WhatIf => _whatIf;

    internal ChangeAuditCapture ChangeAudit => _changeAudit;

    /// <summary>
    /// True when any template or product-level step reported a fatal failure during
    /// QuenchProduct. Callers can inspect this after QuenchProduct returns to decide
    /// whether to preserve checkpoint files — a failed run must preserve checkpoints
    /// so the next invocation can resume.
    /// </summary>
    public bool Failed => _anyFailure;

    /// <summary>
    /// True when the run finished but left something the package asked for unapplied: a feature downgraded on a target
    /// that lacks it, including a data delivery the target cannot take. Exit code 1.
    /// </summary>
    public bool Incomplete => !Failed && _changeAudit.Snapshot().Any(r => r.Action is "downgraded" or "notChecked");

    /// <summary>
    /// True when a preview could not check something the deploy would (a foreign key of a table another session's DDL
    /// held, read only by waiting without PROCESS). Never a clean result, whatever ExitZeroOnDowngrade says.
    /// </summary>
    public bool NotChecked => !Failed && _changeAudit.Snapshot().Any(r => r.Action == "notChecked");

    public ProductQuench()
    {
        ConfigurationLogger.LogUnusedTokenOverrides(_product, _progressLog.Info);
        if (_product.Platform == Platform.Unknown)
            throw new RunFailedException($"Product '{_product.Name}' does not have a Platform assigned. Use SchemaTongs or edit the product.json file to assign a platform before quenching.");

        _logHygiene = LogHygieneOptions.FromConfiguration(_config);

        var maxThreadsSetting = _config[SettingsKeys.MaxThreads];
        if (!int.TryParse(maxThreadsSetting, out _maxThreads) || _maxThreads < 1 || _maxThreads > 20)
        {
            if (!string.IsNullOrWhiteSpace(maxThreadsSetting))
                _progressLog.Warn($"MaxThreads '{maxThreadsSetting}' is not a whole number from 1 to 20; using 10.");
            _maxThreads = 10;
        }
        // --WhatIf is the switch people reach for; it is the same dry run as the WhatIfONLY setting.
        var whatIfSwitch = CommandLineParser.SwitchIsOn("WhatIf");
        _whatIfOnly = whatIfSwitch || _config[SettingsKeys.WhatIfOnly]?.ToLowerInvariant() == "true";
        _drift = CommandLineParser.SwitchIsOn("Drift");
        if (_drift)
        {
            if (IsWhatIfOnly)
                throw new RunFailedException("--Drift and --WhatIf (or WhatIfONLY) ask different questions: --Drift answers whether each target "
                                             + "matches the package, --WhatIf lists what a deploy would do. Use one.");
            _driftFailOn = DriftFailOn.Parse(CommandLineParser.ValueOfSwitch("DriftFailOn"));
            _whatIfOnly = true;
        }
        _tableScope = new TableScope(ReadTableScope(), _product.Platform);
        if (_tableScope.IsScoped && !IsWhatIfOnly)
            throw new RunFailedException("Target:Tables (--Tables) limits a preview to some tables, so it is read only with --Drift or --WhatIf. "
                                         + "A deploy always applies the whole template; remove the setting to deploy.");
        _runScriptsTwice = _config[SettingsKeys.RunScriptsTwice]?.ToLowerInvariant() == "true";
        _primaryServer = PrimaryServer(_config);
        _skipKindling = _config[SettingsKeys.KindleTheForge]?.ToLowerInvariant() == "false";
        _exitZeroOnDowngrade = ExitZeroOnDowngradeOn(_config);
        if (_drift) _driftTier = DriftTiers.Choose(_product.Platform, _skipKindling, _config[SettingsKeys.DriftHelperDatabase]);
        // CLI-overridable (unlike the other kindling flags): ForceReKindle is an ad-hoc operational
        // gesture run on demand, not a sticky pipeline default, so a command-line switch is the natural UX.
        _forceReKindle = CommandLineParser.ContainsSwitch("ForceReKindle") || _config[SettingsKeys.ForceReKindle]?.ToLowerInvariant() == "true";
        _updateTables = _config[SettingsKeys.UpdateTables]?.ToLowerInvariant() != "false";
        _deliverData = _config[SettingsKeys.DeliverData]?.ToLowerInvariant() != "false";
        _trackRunOnceMigrations = _config[SettingsKeys.TrackRunOnceMigrations]?.ToLowerInvariant() != "false";
        _protectedMode = ProtectedModeEnabled(_config);
        _targetTemplates = ReadFilterArray(SettingsKeys.Target.Templates);
        _targetDatabases = ReadFilterArray(SettingsKeys.Target.Databases);
        _targetSchemas = ReadFilterArray(SettingsKeys.Target.Schemas);
        _templateTargets = ReadTemplateTargets(_config);
        // Read here so a bad value stops the run before anything connects, naming the setting.
        _timeouts = SessionTimeouts.Read(_config);
        _destructive = DestructivePolicy.Read(_config);
        RefuseNonBooleanDropSettings(_config);
        RefuseUnknownUnsupportedFeaturePolicy(_config);
        // A tier-1 drift check holds its kindle's locks until it rolls back; another session must wait a bounded time, not forever.
        if (_drift && _driftTier == 1 && _timeouts.LockTimeoutSeconds == null) _timeouts = _timeouts with { LockTimeoutSeconds = 10 };
        // A preview neither records progress nor reads or discards a failed deploy's resume point (A16).
        _checkpointing = IsWhatIfOnly ? NoCheckpointing.Instance : FileCheckpointManager.GetFromFactory();

        // Secondary servers are SqlServer-only (Availability Groups)
        if (_product.Platform == Platform.SqlServer)
        {
            _secondaryServers.AddRange(ReadSecondaryServers(_config));
        }
    }

    // Visible for testing
    internal Product LoadedProduct => _product;

    /// <summary>
    /// Reads a <c>Target.*</c> filter array from configuration. .NET configuration represents
    /// JSON arrays as keys of the form <c>Target:Templates:0</c>, <c>Target:Templates:1</c>;
    /// <c>GetSection().GetChildren()</c> enumerates those values in declaration order. Null or
    /// whitespace-only values are filtered so a stray <c>"Target:Templates:5": null</c> (carried
    /// over from a test resetting array slots) doesn't sneak into the filter. Surviving values
    /// are <c>Trim()</c>med so a user-supplied <c>" tenant_acme"</c> matches <c>"tenant_acme"</c>
    /// instead of surfacing as an unknown-name error.
    /// </summary>
    internal static IReadOnlyList<string> ReadFilterArray(IConfiguration config, string sectionKey)
    {
        var section = config.GetSection(sectionKey);
        return section.GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .ToList();
    }

    private IReadOnlyList<string> ReadFilterArray(string sectionKey) => ReadFilterArray(_config, sectionKey);

    // SQL Server names a server on another port `host,port`. An array item is one server whole; in the comma-separated
    // string, an all-digit item is the port of the server before it.
    // The port a target's connection used when Target:Port supplied it (ConnectionString.Build applies it to every server,
    // except a SQL Server name that carries its own after a comma), so two servers on one host differ in the summary.
    private string PortFor(string server) => PortFor(_config[SettingsKeys.Target.Port], _product.Platform, server);

    internal static string PortFor(string configuredPort, Platform platform, string server)
    {
        var port = configuredPort?.Trim();
        if (string.IsNullOrEmpty(port)) return null;
        return platform.GetBasePlatform() == Platform.SqlServer && (server ?? "").Contains(',') ? null : port;
    }

    internal static List<string> ReadSecondaryServers(IConfiguration config)
    {
        var listed = ReadFilterArray(config, SettingsKeys.Target.SecondaryServers);
        if (listed.Count > 0) return listed.ToList();

        var servers = new List<string>();
        foreach (var item in (config[SettingsKeys.Target.SecondaryServers] ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (servers.Count > 0 && item.All(char.IsAsciiDigit))
                servers[^1] += "," + item;
            else
                servers.Add(item);
        }
        return servers;
    }

    // Drop settings read with ConfigBool. Most default to true, so a value that is neither true nor false must not read as
    // unset: "flase" meant as false would fall through to dropping.
    private static readonly string[] DropSettings =
    [
        SettingsKeys.DropTablesRemovedFromProduct, SettingsKeys.DropColumnsRemovedFromProduct, SettingsKeys.DropForeignKeysRemovedFromProduct,
        SettingsKeys.DropCheckConstraintsRemovedFromProduct, SettingsKeys.DropExcludeConstraintsRemovedFromProduct,
        SettingsKeys.DropStatisticsRemovedFromProduct, SettingsKeys.DropIndexesRemovedFromProduct, SettingsKeys.DropViewsRemovedFromProduct,
        SettingsKeys.DropPeriodsRemovedFromProduct,
        SettingsKeys.DropEventsRemovedFromProduct, SettingsKeys.DropUnknownIndexes, SettingsKeys.DropSchemaBoundDependents
    ];

    internal static void RefuseNonBooleanDropSettings(IConfiguration config)
    {
        foreach (var key in DropSettings)
            if (!string.IsNullOrWhiteSpace(config[key]) && ConfigBool(config, key) == null)
                throw new RunFailedException($"{key} is '{config[key]}', which is not true or false. Set it to true or false, or leave it out to use the package's setting.");
        // The safety switch: a typo must stop the run, not leave the environment unprotected.
        if (!string.IsNullOrWhiteSpace(config[SettingsKeys.PreventDrop]) && ConfigBool(config, SettingsKeys.PreventDrop) == null)
            throw new RunFailedException($"PreventDrop is '{config[SettingsKeys.PreventDrop]}', which is not true or false. Set it to true or false; left out, it is off.");
    }

    // Target:UnsupportedFeaturePolicy is warn (the default) or fail. Every reader goes through this, so a value the refusal
    // below accepts means the same thing everywhere.
    internal static string ResolveUnsupportedFeaturePolicy(IConfiguration config) =>
        string.Equals(config[SettingsKeys.UnsupportedFeaturePolicy]?.Trim(), "fail", StringComparison.OrdinalIgnoreCase) ? "fail" : "warn";

    internal static void RefuseUnknownUnsupportedFeaturePolicy(IConfiguration config)
    {
        var raw = config[SettingsKeys.UnsupportedFeaturePolicy];
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("warn", StringComparison.OrdinalIgnoreCase)
            || raw.Trim().Equals("fail", StringComparison.OrdinalIgnoreCase)) return;
        throw new RunFailedException($"{SettingsKeys.UnsupportedFeaturePolicy} is '{raw}', which is not warn or fail. Set it to warn or fail; left out, it is warn.");
    }

    // The command line wins over a settings file, so --ExitZeroOnDowngrade:false is off whatever the file says.
    internal static bool ExitZeroOnDowngradeOn(IConfiguration config) =>
        CommandLineParser.ContainsSwitch(SettingsKeys.ExitZeroOnDowngrade)
            ? CommandLineParser.SwitchIsOn(SettingsKeys.ExitZeroOnDowngrade)
            : ConfigBool(config, SettingsKeys.ExitZeroOnDowngrade) == true;

    internal static bool? ConfigBool(IConfiguration config, string key)
    {
        var raw = config[key];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return bool.TryParse(raw, out var parsed) ? parsed : (bool?)null;
    }

    // Env-level no-drop protection tier (#270 Slice E). When PreventDrop is true the environment
    // never drops an object BY ABSENCE: every Drop…RemovedFromProduct pass (plus DropUnknownIndexes)
    // is suppressed, each skipped drop is recorded to the ChangeAudit seam and surfaced as a
    // PreventDropSummary manifest, and the run completes normally (exit 0). Transient drop-then-
    // recreate that is part of applying a declared change is unaffected — protected mode touches
    // only the by-absence lever.
    internal static bool ProtectedModeEnabled(IConfiguration config) => ConfigBool(config, SettingsKeys.PreventDrop) == true;

    /// <summary>
    /// Reads <c>Target.TemplateTargets</c> from configuration into the per-template override map.
    /// Each template name becomes a dictionary key (case-insensitive) carrying the parsed
    /// <see cref="TemplateTarget.Databases"/> / <see cref="TemplateTarget.Schemas"/> lists and
    /// the <see cref="TemplateTarget.CreateIfMissing"/> flag. Missing section returns an empty
    /// dictionary so callers can do an unconditional lookup without null-guarding. Whitespace-only
    /// values inside the Databases / Schemas arrays are dropped and surviving values are trimmed
    /// (mirrors the discipline applied by <see cref="ReadFilterArray(IConfiguration, string)"/>).
    /// </summary>
    internal static IReadOnlyDictionary<string, TemplateTarget> ReadTemplateTargets(IConfiguration config)
    {
        var result = new Dictionary<string, TemplateTarget>(StringComparer.OrdinalIgnoreCase);
        var section = config.GetSection(SettingsKeys.Target.TemplateTargets);
        foreach (var child in section.GetChildren())
        {
            var templateName = child.Key;
            var createIfMissingSection = child.GetSection(SettingsKeys.TemplateTarget.CreateIfMissing);
            var createIfMissingRaw = createIfMissingSection.Value;
            var target = new TemplateTarget
            {
                Databases = child.GetSection(SettingsKeys.TemplateTarget.Databases).GetChildren()
                    .Select(c => c.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => v!.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                Schemas = child.GetSection(SettingsKeys.TemplateTarget.Schemas).GetChildren()
                    .Select(c => c.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => v!.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                CreateIfMissing = bool.TryParse(createIfMissingRaw, out var c) && c
            };
            // Skip entries that are entirely empty AND have no explicit CreateIfMissing key.
            // .NET configuration providers retain a previously-set key path even after the
            // values are nulled (the in-memory provider used by Microsoft.Extensions.Configuration
            // can leave phantom entries after a test fixture clears state), so iteration may
            // surface a `Foo: {}` after cleanup. Detect "key genuinely absent" — distinct from
            // "key present with empty value" — so a user-authored `CreateIfMissing: ""` reaches
            // the validator and trips rule 3 instead of being silently swallowed by this skip.
            var createIfMissingKeyPresent =
                createIfMissingSection.Value != null || createIfMissingSection.GetChildren().Any();
            if (target.HasNoTargets && !createIfMissingKeyPresent)
                continue;
            result[templateName] = target;
        }
        return result;
    }

    /// <summary>
    /// Returns the init database name used for server-level connections per platform.
    /// </summary>
    internal static string GetInitDatabase(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "master",
        Platform.PostgreSQL => "postgres",
        Platform.MySQL => "information_schema",
        _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, $"Unsupported platform: {platform}")
    };

    /// <summary>
    /// Returns the server identification query per platform.
    /// </summary>
    internal static string GetServerIdQuery(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SELECT @@SERVERNAME",
        Platform.PostgreSQL => "SELECT inet_server_addr();",
        Platform.MySQL => "SELECT @@hostname",
        _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, $"Unsupported platform: {platform}")
    };

    /// <summary>
    /// Formats boolean flags per platform convention.
    /// SqlServer/MySQL use "1"/"0"; PostgreSQL uses "true"/"false".
    /// </summary>
    internal string FormatBooleanFlag(bool value) => _product.Platform switch
    {
        Platform.PostgreSQL => value ? "true" : "false",
        _ => value ? "1" : "0"
    };

    /// <summary>
    /// Converts a scalar result to boolean.
    /// MySQL returns Int64 (0/1) from EXISTS(), SQL Server returns bool, PostgreSQL returns bool.
    /// Delegates to the shared <see cref="Schema.Delivery.GateEvaluator"/>.
    /// </summary>
    internal static bool ScalarToBool(object result) => Schema.Delivery.GateEvaluator.ScalarToBool(result);

    internal static List<string> BuildMinimumVersionFailures(
        IEnumerable<(string Server, TargetVersionInfo Info)> detected,
        int requiredComparable,
        string declaredMinimum)
    {
        return detected
            .Where(d => !VersionHelper.MeetsDeclaredVersion(d.Info, declaredMinimum, requiredComparable))
            .Select(d => $"  {d.Server}: detected version {VersionHelper.DisplayVersion(d.Info)} is below the product's declared MinimumVersion {declaredMinimum}")
            .ToList();
    }

    /// <summary>
    /// Enforces SchemaSmith's intrinsic per-engine version floor on every target server, independent
    /// of the opt-in <c>Product.MinimumVersion</c> guardrail, and logs each server's detected version.
    /// Fails fast with a clear "unsupported version" message before any kindling — so a below-floor
    /// server (e.g. SQL Server 2012, where the engine scripts' STRING_AGG would otherwise die with a
    /// raw "not a recognized built-in function" error) is caught up front.
    /// </summary>
    internal void ValidateServerVersionFloor()
    {
        _progressLog.Info("Validate server version floor");
        foreach (var server in _secondaryServers.Union([_primaryServer]))
        {
            var info = DetectedVersion(server);
            _progressLog.Info($"  {server}: detected {info.Platform} version {VersionHelper.DisplayVersion(info)}");
            PreFlightVersionGuard.CheckOrThrow(info, server);
        }
    }

    // Read at the first table pass, a mistyped OnlineApply failed the deploy after the product's Before scripts and
    // everything ahead of that pass had run. Checked here, it fails before anything is touched.
    internal void ValidateOnlineApply()
    {
        try
        {
            DatabaseQuench.ResolveOnlineApply(_config[SettingsKeys.OnlineApply]);
            DatabaseQuench.ResolveOnlineApplyMaxDuration(_config[SettingsKeys.OnlineApplyMaxDuration]);
        }
        catch (InvalidOperationException e)
        {
            throw new RunFailedException(e.Message);
        }
    }

    internal void ValidateProductBaseline(IDbCommand command)
    {
        if (string.IsNullOrWhiteSpace(_product.BaselineValidationScript)) return;
        _progressLog.Info("Validate Baseline");
        command.CommandText = _product.BaselineValidationScript;
        if (ScalarToBool(command.ExecuteScalar())) return;
        var message = BaselineRefusal.Message("product", _product.Name, _product.BaselineValidationScriptAsWritten ?? _product.BaselineValidationScript);
        _failureRecords.Add(new FailureRecord("Validate", "Product", message, Array.Empty<string>(), null));
        EmitFailureRollup();
        throw new RunFailedException(message);
    }

    // A failed read is not kept, so the server's next unit asks again.
    internal ServerEngineFacts ServerFactsFor(string server, IDbCommand command) =>
        _serverEngineFacts.GetOrAdd(server, _ => TargetVersionDetector.DetectServerFacts(command, _product.Platform));

    // The connection test reads each server's version on the connection it opens; a check run on its own opens one.
    private TargetVersionInfo DetectedVersion(string server)
    {
        if (_detectedVersions.TryGetValue(server, out var known)) return known;
        using var command = GetCommand(server);
        try
        {
            return _detectedVersions[server] = TargetVersionDetector.Detect(command, _product.Platform);
        }
        finally
        {
            command.Connection?.Close();
            command.Connection?.Dispose();
        }
    }

    internal void ValidateMinimumVersion()
    {
        if (string.IsNullOrWhiteSpace(_product.MinimumVersion))
            return;

        var required = VersionHelper.ParseDeclaredVersion(_product.MinimumVersion, _product.Platform);
        if (required == null)
            throw new RunFailedException($"Product MinimumVersion '{_product.MinimumVersion}' is not a valid {_product.Platform.ToDisplayName()} version.");

        _progressLog.Info("Validate Minimum Version");
        var detected = new List<(string Server, TargetVersionInfo Info)>();
        foreach (var server in _secondaryServers.Union([_primaryServer]))
            detected.Add((server, DetectedVersion(server)));

        var failures = BuildMinimumVersionFailures(detected, required.Value, _product.MinimumVersion);
        if (failures.Count > 0)
            throw new RunFailedException(
                "One or more target servers are below the product's declared MinimumVersion; aborting before any deployment:"
                + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// Filters product folders by their <c>ShouldApplyExpression</c> evaluated against the server.
    /// Blank expressions always apply; a false expression drops the folder (logged). Evaluation
    /// errors propagate so the run fails closed rather than silently skipping a folder.
    /// Product-folder gates run before any database is selected (the third gate site, B6b, aligned
    /// with the folder/delivery gates' N2 fix) — <see cref="ResolveProductScopeGateTokens"/> resolves
    /// only what is meaningful at that scope.
    /// </summary>
    internal List<ProductFolder> GateProductFolders(IDbCommand command, IEnumerable<ProductFolder> folders, string server = null)
    {
        var folderList = folders as IReadOnlyCollection<ProductFolder> ?? folders.ToList();
        var tokens = ResolveProductScopeGateTokens(command, folderList);

        var survivors = new List<ProductFolder>();
        foreach (var folder in folderList)
        {
            var expression = tokens.Count == 0
                ? folder.ShouldApplyExpression
                : SqlScript.TokenReplace(folder.ShouldApplyExpression, tokens, _product.Platform);
            try
            {
                if (!FolderGate.ShouldApply(command, expression))
                {
                    _progressLog.Info($"  Skipping folder '{folder.FolderPath}'{ServerSuffix(server)} — ShouldApplyExpression evaluated false");
                    continue;
                }
            }
            catch (Exception e)
            {
                var message = $"Folder '{folder.FolderPath}'{ServerSuffix(server)} ShouldApplyExpression failed: {e.Message}";
                _progressLog.Error($"  {message}");
                _errorLog.Error(message, e);
                throw new RunFailedException(message, e);
            }

            survivors.Add(folder);
        }

        return survivors;
    }

    // {{ServerMajorVersion}} placeholder text, matched the same way DatabaseQuench's ContainsVersionToken
    // checks for a version token before paying to resolve it.
    private const string ServerMajorVersionPlaceholder = "{{ServerMajorVersion}}";

    /// <summary>
    /// Product-folder gates run before any database is selected, so <c>{{ServerMajorVersion}}</c> is the
    /// only gate token resolvable here (the server connection is already open); <c>{{CompatibilityLevel}}</c>
    /// and <c>{{SchemaName}}</c> stay out of scope — see <see cref="TokenHelper.AssembleProductScopeGateTokens"/>.
    /// Detects the version only when some folder's expression actually references it, so a run with no
    /// version-gated product folder pays no extra round trip beyond the gate evaluations it was already doing.
    /// </summary>
    private List<KeyValuePair<string, string>> ResolveProductScopeGateTokens(IDbCommand command, IReadOnlyCollection<ProductFolder> folders)
    {
        var needsVersion = folders.Any(f =>
            !string.IsNullOrWhiteSpace(f.ShouldApplyExpression) &&
            f.ShouldApplyExpression.Contains(ServerMajorVersionPlaceholder, StringComparison.OrdinalIgnoreCase));
        if (!needsVersion) return [];

        var versionInfo = TargetVersionDetector.Detect(command, _product.Platform);
        return TokenHelper.AssembleProductScopeGateTokens(versionInfo.ServerComparable);
    }

    private static string ServerSuffix(string server) => string.IsNullOrEmpty(server) ? "" : $" on {server}";

    /// <summary>
    /// Returns the active WhatIfOnly value (for testing visibility).
    /// </summary>
    internal bool IsWhatIfOnly => _whatIfOnly;

    // The engine is named because a package run with another engine's settings fails here, and "unable to connect"
    // alone reads as a server that is down.
    internal static string ConnectFailure(Platform platform, string server, string detail, string user, string reason = null) =>
        $"Unable to connect to {platform.ToDisplayName()} at {server}{detail}{(string.IsNullOrWhiteSpace(user) ? "" : $" with user {user}")}" +
        (string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}");

    // --ConnectionString reaches every server: as given on the primary, and with the server substituted on a secondary,
    // which shares the primary's credentials and port settings.
    // The server a run with no Target:Server deploys to; DatabaseQuench tells the primary from a secondary by it.
    internal static string PrimaryServer(IConfiguration config) => config[SettingsKeys.Target.Server] ?? "localhost";

    // A run started without its settings goes to this machine's server, which nothing else in the log says.
    internal static string DefaultServerNote(IConfiguration config) =>
        ConfigHelper.ReadNoSettingsFile(config as IConfigurationRoot) && string.IsNullOrWhiteSpace(config[SettingsKeys.Target.Server])
        && string.IsNullOrWhiteSpace(CommandLineParser.ValueOfSwitch("ConnectionString", null))
            ? $"No settings file was read and Target:Server is not set: the server is {PrimaryServer(config)}" : null;

    private string ConnectionStringOverrideFor(string server)
    {
        var connectionStringOverride = CommandLineParser.ValueOfSwitch("ConnectionString", null);
        if (string.IsNullOrEmpty(connectionStringOverride)) return connectionStringOverride;
        if (_product.Platform.GetBasePlatform() == Platform.MySQL
            && !connectionStringOverride.Contains("AllowUserVariables", StringComparison.OrdinalIgnoreCase)
            && System.Threading.Interlocked.Exchange(ref _warnedOverrideWithoutUserVariables, 1) == 0)
            _progressLog.Warn("Connection string override for MySQL does not contain AllowUserVariables=true. " +
                              "This is required for SchemaSmith stored procedures that use PREPARE/EXECUTE.");
        if (string.Equals(server, _primaryServer, StringComparison.OrdinalIgnoreCase)) return connectionStringOverride;
        return ConnectionString.RetargetServer(connectionStringOverride, server, _product.Platform);
    }

    // Every connection the run opens, whatever database it targets. A failure to connect names the server (and the
    // database when it is not the init one), which a raw driver message does not.
    private IDbCommand OpenCommand(string server, string connectionString, string target = "", string logMessagesFor = null)
    {
        var connection = DbConnectionFactory.ForPlatform(_product.Platform).GetDbConnection(connectionString);
        if (logMessagesFor != null) LogServerMessagesOf(connection, server, logMessagesFor);
        try
        {
            connection.Open();
        }
        // prepush-allow: generic-catch -- any failure to connect is reported with the server it was for
        catch (Exception e)
        {
            // SqlClient replays a failed login to every open on that pool for up to a minute, so a database an earlier
            // template creates could not be reached by a later one that had looked for it before it existed.
            if (connection is Microsoft.Data.SqlClient.SqlConnection sqlConnection)
                Microsoft.Data.SqlClient.SqlConnection.ClearPool(sqlConnection);
            connection.Dispose();
            throw new RunFailedException(ConnectFailure(_product.Platform, server, target, _config[SettingsKeys.Target.User], e.Message), e);
        }
        _timeouts.ApplyLockTimeout(connection, _product.Platform);
        return _timeouts.NewCommand(connection);
    }

    private void LogServerMessagesOf(IDbConnection connection, string server, string database)
    {
        if (connection is Microsoft.Data.SqlClient.SqlConnection sqlConnection)
            sqlConnection.InfoMessage += (_, e) => LogServerMessages(server, database, e.Errors);
        else if (connection is Npgsql.NpgsqlConnection pgConnection)
            pgConnection.Notice += (_, e) =>
            {
                if (DatabaseQuench.ShouldLogPostgreSqlNotice(e.Notice.MessageText, e.Notice.Where, VerboseLogging))
                    LogServerMessage(server, database, e.Notice.MessageText);
            };
    }

    internal virtual IDbCommand GetCommand(string server)
    {
        var initDb = GetInitDatabase(_product.Platform);
        var connectionStringOverride = ConnectionStringOverrideFor(server);
        var connectionString = !string.IsNullOrEmpty(connectionStringOverride)
            ? connectionStringOverride
            : TargetConnectionString.Build(_product.Platform, server, initDb, _config);
        return OpenCommand(server, connectionString, logMessagesFor: initDb);
    }

    // A product script's messages are logged as a template script's are: on SQL Server those raised with state 100, on
    // PostgreSQL SchemaSmith's own notices, every one of either under VerboseLogging, and a WARNING: line as a warning.
    private void LogServerMessages(string server, string database, Microsoft.Data.SqlClient.SqlErrorCollection errors)
    {
        foreach (Microsoft.Data.SqlClient.SqlError message in errors)
            if (message.Class <= 10 && (VerboseLogging || message.State == 100))
                LogServerMessage(server, database, message.Message);
    }

    private void LogServerMessage(string server, string database, string message)
    {
        var line = $"[{server}].[{database}]      ";
        if (DatabaseQuench.IsServerWarning(message)) _progressLog.Warn(line + LevelPrefixConverter.WithoutWarningPrefix(message));
        else _progressLog.Info(line + message);
    }

    private bool VerboseLogging => _config[SettingsKeys.VerboseLogging]?.ToLowerInvariant() == "true";

    /// <summary>
    /// Resolves <see cref="Template.IdentificationDatabase"/> through the product + template
    /// non-query token set (so a <c>{{ControlDb}}</c>-style token gives per-environment control),
    /// returning null/empty when unset (⇒ enumeration uses the platform init database).
    /// </summary>
    internal string ResolveIdentificationDatabase(Template template)
    {
        if (string.IsNullOrWhiteSpace(template.IdentificationDatabase)) return null;
        // Template FIRST: TokenReplace keeps the first entry for a name, and a token defined in both must resolve
        // to the template's value here exactly as it does for the template's scripts (Template.Load merges with
        // "template takes precedence"). Product-first made the enumeration read a different database from the
        // one the template's own scripts see under the same token.
        var tokens = template.NonQueryTokens.Concat(_product.NonQueryTokens).ToList();
        return SqlScript.TokenReplace(template.IdentificationDatabase, tokens, _product.Platform);
    }

    /// <summary>
    /// Opens the command used to run <see cref="Template.DatabaseIdentificationScript"/> for
    /// enumeration. When the template sets <see cref="Template.IdentificationDatabase"/>, the
    /// connection targets that database (e.g. a control-plane registry DB) instead of the platform
    /// init database — the only way a PostgreSQL fleet can read a registry table at enumeration
    /// time. A <c>--ConnectionString</c> override on the primary server is re-targeted to the
    /// identification database (mirroring <see cref="ComposeAdminDbConnectionString"/>). When unset,
    /// this is exactly <see cref="GetCommand"/> (init DB) — today's behavior. Provisioning and
    /// existence checks are NOT affected; they stay on the init database via
    /// <see cref="GetCommandForAdminDb"/>.
    /// </summary>
    internal virtual IDbCommand GetCommandForIdentification(string server, Template template)
    {
        if (string.IsNullOrWhiteSpace(ResolveIdentificationDatabase(template)))
            return GetCommand(server);

        return OpenCommand(server, ComposeIdentificationConnectionString(server, template),
            $" [IdentificationDatabase: {ResolveIdentificationDatabase(template)}]");
    }

    /// <summary>
    /// Composes the connection string for the enumeration command when
    /// <see cref="Template.IdentificationDatabase"/> is set — targeting that (token-resolved)
    /// database. A <c>--ConnectionString</c> override on the primary server is re-targeted to it via
    /// <see cref="ConnectionString.RetargetDatabase"/>; otherwise the string is built from
    /// <c>Target:*</c> config with the identification database substituted for the init database.
    /// Extracted as a seam so the composition is unit-testable without opening a connection.
    /// </summary>
    internal virtual string ComposeIdentificationConnectionString(string server, Template template)
    {
        var identificationDb = ResolveIdentificationDatabase(template);
        var connectionStringOverride = ConnectionStringOverrideFor(server);
        if (!string.IsNullOrEmpty(connectionStringOverride))
            return ConnectionString.RetargetDatabase(connectionStringOverride, identificationDb, _product.Platform);

        return TargetConnectionString.Build(_product.Platform, server, identificationDb, _config);
    }

    /// <summary>
    /// Opens an admin-database command against <paramref name="server"/> for DB-axis provisioning.
    /// When a <c>--ConnectionString</c> override is in effect AND the server is the primary server,
    /// the override is re-targeted to the platform's init database
    /// (<c>master</c> / <c>postgres</c> / <c>information_schema</c>) via
    /// <see cref="ConnectionString.RetargetDatabase"/> — distinct from <see cref="GetCommand"/>,
    /// which honors the override's <c>Database=</c> verbatim. This matters because
    /// <see cref="DatabaseExistsOnServer"/> and <see cref="ProvisionDatabaseViaAdminConnection"/>
    /// MUST run against the admin DB: PostgreSQL's <c>CREATE DATABASE</c> cannot run inside a
    /// transaction AND cannot target a non-admin DB; SQL Server / MySQL happen to tolerate the
    /// override's target DB but the admin-DB target is the correct contract across all engines.
    /// </summary>
    internal virtual IDbCommand GetCommandForAdminDb(string server) => OpenCommand(server, ComposeAdminDbConnectionString(server));

    /// <summary>
    /// Composes the admin-database connection string used by <see cref="GetCommandForAdminDb"/>.
    /// Split out as an internal virtual seam so tests can verify the re-target logic — the
    /// <c>--ConnectionString</c> override path AND the configured-target path — without standing
    /// up a live DB connection.
    /// </summary>
    internal virtual string ComposeAdminDbConnectionString(string server)
    {
        var initDb = GetInitDatabase(_product.Platform);
        var connectionStringOverride = ConnectionStringOverrideFor(server);
        if (!string.IsNullOrEmpty(connectionStringOverride))
            return ConnectionString.RetargetDatabase(connectionStringOverride, initDb, _product.Platform);
        return TargetConnectionString.Build(_product.Platform, server, initDb, _config);
    }

    public bool RunPreFlight(bool previewTargets)
    {
        _progressLog.Info($"Pre-flight diagnostics for {_product.Name} ({(previewTargets ? "--PreviewTargets" : "--TestConnection")})");
        try
        {
            TestServerConnections();      // throws on failure
            ValidateServerVersionFloor(); // intrinsic engine floor — throws below floor
            ValidateMinimumVersion();     // opt-in product floor — throws on failure
        }
        catch (Exception e)
        {
            _progressLog.Error($"Pre-flight FAILED: {e.Message}");
            _anyFailure = true;
            return false;
        }

        if (!previewTargets)
        {
            _progressLog.Info("RESULT: PASS (connections and minimum version validated)");
            return true;
        }

        return PreviewTargets();   // implemented in Task 3
    }

    private bool PreviewTargets()
    {
        var templates = LoadTemplates();
        TemplateTargetValidator.Validate(_templateTargets, templates, _targetTemplates);
        if (!TryFilterTemplatesByTarget(templates, out var inScope)) return false;

        var previews = new List<TemplatePreview>();
        foreach (var template in inScope)
        {
            if (string.IsNullOrWhiteSpace(template.DatabaseIdentificationScript)) continue;
            var units = EnumerateWorkUnitsForTemplate(template, previewOnly: true);
            try
            {
                units = ApplyPerTemplateTargetFilter(template, units);
            }
            catch (RunFailedException ex)
            {
                _progressLog.Error($"Target filter rejection for template '{template.Name}': {ex.Message}");
                _errorLog.Error($"Target filter rejection for template '{template.Name}': {ex.Message}");
                _anyFailure = true;
                previews.Add(new TemplatePreview(template.Name, template.RequireAtLeastOneTarget, Array.Empty<WorkUnit>(), matchedNothing: true));
                continue;
            }
            var matchedNothing = template.RequireAtLeastOneTarget && units.Count == 0;
            previews.Add(new TemplatePreview(template.Name, template.RequireAtLeastOneTarget, units, matchedNothing));
        }

        foreach (var line in PreFlightReporter.Render(previews)) _progressLog.Info(line);

        var anyRequiredMissed = previews.Any(p => p.matchedNothing);
        if (anyRequiredMissed)
        {
            _anyFailure = true;
            _progressLog.Error("RESULT: FAIL (one or more required templates matched nothing)");
            return false;
        }
        _progressLog.Info("RESULT: PASS");
        return true;
    }

    // Every template in scope is checked before anything deploys, so a later template's collision cannot leave the
    // earlier templates, or the Before scripts, applied.
    private bool RefuseFoldedTableNameCollisions(IEnumerable<Template> templates)
    {
        if (_product.Platform.GetBasePlatform() != Platform.MySQL) return false;
        var messages = templates
            .Select(t => (Template: t, Collisions: FoldedTableNameCollisions.Find(t)))
            .Where(c => c.Collisions.Count > 0)
            .Select(c => $"Template '{c.Template.Name}' declares tables whose names differ only in case ({string.Join("; ", c.Collisions)}). " +
                         "The target server folds table names (lower_case_table_names >= 1), so each pair would be one table. " +
                         "Rename one of each pair, or deploy to a server with lower_case_table_names = 0.")
            .ToList();
        return messages.Count > 0 && ServerFoldsNames() && RefuseBeforeAnyChange(messages);
    }

    private bool RefuseTablesWithoutColumns(IEnumerable<Template> templates)
    {
        var messages = templates.SelectMany(t => CoherenceCheck.TablesWithoutColumns(t).Select(table => $"Template '{t.Name}': table {table.Name} declares no columns")).ToList();
        return messages.Count > 0 && RefuseBeforeAnyChange([.. messages, $"Nothing was changed. {CoherenceCheck.NoColumnsRemedy}"]);
    }

    private bool RefuseUnresolvedGateTokens(IEnumerable<Template> templates)
    {
        var messages = UnresolvedGateTokens.Find(_product, templates).Select(t => t.Message).ToList();
        return messages.Count > 0
               && RefuseBeforeAnyChange([.. messages, "Nothing was changed. Define each token named above, or correct the expression: left as text it would be compared as text."]);
    }

    private bool RefuseBeforeAnyChange(IReadOnlyList<string> messages)
    {
        foreach (var message in messages)
        {
            _progressLog.Error(message);
            _errorLog.Error(message);
        }
        _updateFailed = true;
        _anyFailure = true;
        EmitFailureRollup();
        WriteDeploymentSummary(RunOutcome.Aborted, 2);
        LogBackup.BackupLogsAndExit("SchemaQuench", 2);
        return true;
    }

    private bool? _serverFoldsNames;

    // MySQL and MariaDB with lower_case_table_names >= 1 store database and table names in lowercase: Target.Databases
    // has to match case-insensitively there, and two tables differing only in case are one table. On SQL Server the server's
    // collation says whether two database names differing only in case are one. Read once, from the
    // primary server, which is the only one these engines deploy to.
    internal virtual bool ServerFoldsNames()
    {
        if (_serverFoldsNames.HasValue) return _serverFoldsNames.Value;
        if (_product.Platform.GetBasePlatform() == Platform.PostgreSQL)
        {
            _serverFoldsNames = false;
            return false;
        }

        using var command = GetCommand(_primaryServer);
        try
        {
            command.CommandText = _product.Platform.GetBasePlatform() == Platform.MySQL
                ? "SELECT @@lower_case_table_names"
                : "SELECT CAST(COLLATIONPROPERTY(CAST(SERVERPROPERTY('Collation') AS NVARCHAR(128)), 'ComparisonStyle') AS INT) & 1";
            var value = command.ExecuteScalar();
            _serverFoldsNames = value is not null and not DBNull && Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0;
            return _serverFoldsNames.Value;
        }
        finally
        {
            command.Connection?.Close();
            command.Connection?.Dispose();
        }
    }

    /// <summary>
    /// Applies the <c>Target.Databases</c> / <c>Target.Schemas</c> per-template filter to
    /// <paramref name="units"/>. Returns the filtered list unchanged when the filter is empty
    /// or the input is empty. Throws <see cref="InvalidOperationException"/> on rejection
    /// (unknown filter value or zero-result intersection) — callers handle the exception
    /// differently: <see cref="QuenchTemplate"/> logs + exits; <see cref="PreviewTargets"/>
    /// logs + continues so remaining templates are still reported.
    /// </summary>
    private List<WorkUnit> ApplyPerTemplateTargetFilter(Template template, List<WorkUnit> units)
    {
        if (units.Count == 0 || (_targetDatabases.Count == 0 && _targetSchemas.Count == 0))
            return units;

        var perTemplateFilter = new WorkUnitFilter([], _targetDatabases, _targetSchemas, ServerFoldsNames(), _product.Platform == Platform.SqlServer);
        var filtered = perTemplateFilter.Apply(units, _progressLog.Warn);
        _progressLog.Info($"[Target] Resolved {filtered.Count} work unit(s) after filtering {units.Count} discovered unit(s) for template '{template.Name}'.");
        return filtered;
    }

    public void QuenchProduct(bool suppressKindlingForTesting = false)
    {
        // A stop ends the process; one set by an earlier run in this process (an in-process caller) does not carry over.
        Schema.DataAccess.LiveDeploySessions.BeginRun();
        _startedUtc = DateTime.UtcNow;
        _checkpointing.StampRunId(_runId);
        // A package with table data can be large; the hash is only needed when the summary is written.
        _packageIdentity = Task.Run(ComputePackageIdentity);

        _runTiming.Start();
        try
        {
            // Inside the try: whatever reading the run's identity throws ends in an Aborted summary, not a bare crash.
            _deploymentRecord = BuildDeploymentRecord();
            QuenchProductCore(suppressKindlingForTesting);
        }
        catch (RunFailedException)
        {
            // A failed validation, product script or version check, or a refused target: a failure the user can act
            // on. Main reports it and exits 2.
            _runTiming.Stop();
            WriteDeploymentSummary(RunOutcome.Aborted, 2);
            throw;
        }
        catch
        {
            // An exception escaping Core (e.g. a baseline/validate/after-product-script failure that
            // throws rather than routing through a hard-abort site) heads for the unhandled-exception
            // handler, which backs up logs and exits 3. Emit a best-effort Aborted summary first so
            // even these failure exits produce a report, then rethrow to preserve existing behavior.
            _runTiming.Stop();
            WriteDeploymentSummary(RunOutcome.Aborted, 3);
            throw;
        }
        _runTiming.Stop();

        if (_drift) DecideDrift();

        // Normal Success / continue-mode PartialFailure. (Hard-abort sites inside Core already wrote
        // their Aborted summary and Exit()ed before control could return here.)
        WriteDeploymentSummary(
            Failed ? RunOutcome.PartialFailure : Incomplete ? RunOutcome.Incomplete : RunOutcome.Success,
            ExitCode);
    }

    /// <summary>2 a target failed; under --Drift 5 when a target drifted; 1 finished with something left unapplied; 0.</summary>
    public int ExitCode => _drift ? DriftVerdict.ExitCode(Failed, DriftReport?.Drifted == true, Incomplete) : RunExitCode(Failed, Incomplete, _exitZeroOnDowngrade && !NotChecked);

    // 1 for a run that finished with a downgrade, unless the pipeline expects downgrades (ExitZeroOnDowngrade, #616): the
    // summary still says Incomplete and lists each one. ExitNonZeroOnWarning is applied after this, so it still wins.
    internal static int RunExitCode(bool failed, bool incomplete, bool exitZeroOnDowngrade) =>
        failed ? 2 : incomplete && !exitZeroOnDowngrade ? 1 : 0;

    private void DecideDrift()
    {
        var units = _targetResults
            .Select(t => new DriftUnit(t.Server, t.Database, t.Schema, t.Template, t.Outcome == TargetOutcome.Failed, t.Outcome == TargetOutcome.Skipped))
            .OrderBy(u => u.Display, StringComparer.Ordinal)
            .ToList();
        DriftReport = DriftVerdict.Decide(units, _changeAudit.Snapshot(), _driftCapture, _driftFailOn);
        foreach (var (warn, line) in DriftVerdict.ConsoleLines(DriftReport))
            if (warn) _progressLog.Warn(line);
            else _progressLog.Info(line);
    }

    private void QuenchProductCore(bool suppressKindlingForTesting)
    {
        _progressLog.Info($"Begin Quench of {_product.Name}");
        _progressLog.Info($"Run {_runId}");

        if (_protectedMode)
            _progressLog.Info("PreventDrop is ENABLED — this environment will skip every drop-by-absence and report the suppressed drops (no objects are dropped for being absent from the product).");

        LogProductInfo();
        if (_drift) _progressLog.Info(DriftTiers.Explain(_driftTier));

        ValidateOnlineApply();

        TestServerConnections();

        ValidateServerVersionFloor();

        ValidateMinimumVersion();

        RemoveOldTableQuenchScripts();

        if (CommandLineParser.ContainsSwitch("ResumeQuench"))
        {
            if (IsWhatIfOnly)
                _progressLog.Warn("--WhatIf previews the whole deploy: --ResumeQuench is ignored, and the checkpoints are left for the real run");
            else
                _progressLog.Info("Resuming: each database continues from its own checkpoint, and product scripts run again");
        }

        using var command = GetCommand(_primaryServer);

        try
        {
            if (!string.IsNullOrWhiteSpace(_product.ValidationScript))
            {
                _progressLog.Info("Validate Server");
                command.CommandText = _product.ValidationScript;
                if (!ScalarToBool(command.ExecuteScalar()))
                {
                    _failureRecords.Add(new FailureRecord("Validate", "Product",
                        "Invalid server for this product", Array.Empty<string>(), null));
                    EmitFailureRollup();
                    throw new RunFailedException("Invalid server for this product");
                }
            }

            ValidateProductBaseline(command);

            if (_product.QueryTokens.Count > 0)
            {
                _progressLog.Info("Resolving Product Level Query Tokens");
                TokenHelper.ResolveQueryTokens(_product.QueryTokens, _product.NonQueryTokens.ToList(), command, _product.Platform);
                foreach (var script in _product.ScriptFolders.SelectMany(p => p.Scripts))
                    script.ReplaceQueryTokens(_product.QueryTokens.ToList());
            }

            // Loading and checking the templates touches no database, so a package or target error stops the run
            // here, before the Before scripts change anything.
            var templates = LoadTemplates();
            _packageTables = templates.SelectMany(t => t.Tables).OfType<Schema.Delivery.IDeliverableTable>()
                .Select(t => (AsStored(TableVisibilityCheck.Unquote(t.Schema)), AsStored(TableVisibilityCheck.Unquote(t.Name)?.Trim('`')))).ToHashSet();
            _packageTemplates = templates.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var suppressKindling = suppressKindlingForTesting || _skipKindling;

            // TemplateTargets pre-flight: validate Target.TemplateTargets against the loaded
            // template list AND the active Target.Templates filter BEFORE any identification
            // scripts run. Rule 2 (filter-excluded template) is checked against the RAW
            // _targetTemplates filter list — not the filtered set — so a config that targets a
            // template the filter would exclude surfaces a precise diagnostic instead of a
            // misleading "unknown template" later. Throwing here aborts the run with the
            // user-facing message bubbled up; the existing finally clause around QuenchProduct's
            // command disposes the primary-server connection.
            TemplateTargetValidator.Validate(_templateTargets, templates, _targetTemplates);

            // Slice-5 selective execution (§9.3): filter the templates list by Target.Templates
            // before enumeration; the excluded templates' DatabaseIdentificationScripts never run
            // (no point validating against a universe we're not touching). Filter-value validation
            // for Target.Templates runs against the loaded template list — typos surface here.
            if (!TryFilterTemplatesByTarget(templates, out var templatesInScope))
                return;
            foreach (var line in PackageSettings.Changes(_config, _product, templatesInScope))
                _progressLog.Info(line);
            // Before the table scope: what a deploy would refuse is refused in a scoped preview too.
            if (RefuseTablesWithoutColumns(templatesInScope) || RefuseUnresolvedGateTokens(templatesInScope) || RefuseFoldedTableNameCollisions(templatesInScope)) return;

            if (!TryApplyTableScope(templatesInScope, out templatesInScope))
                return;

            // A preview limited to some tables reads nothing but those tables.
            if (!_tableScope.IsScoped)
            {
                QuenchServerSettings();
                QuenchProductScripts(_product.BeforeFolders, "Before Product", true);
            }
            MapTemplateDatabases(templates);

            var first = true;
            foreach (var template in templatesInScope)
            {
                if (!first) MapUnmappedTemplatesAgain();
                first = false;
                // A template is not checkpointed: each of its databases resumes from its own checkpoint.
                QuenchTemplate(template, suppressKindling);
                if (_updateFailed && ShouldAbortOnFailure(template))
                {
                    // Abort mode: BackupLogsAndExit(2) was called. In production, the process
                    // terminates. In tests (mocked exit), we break here to preserve the
                    // "subsequent templates do not run" guarantee. Must mirror the abort-gate
                    // logic in QuenchTemplate so the two sites stay in sync.
                    break;
                }
            }
            WarnOfTemplatesNeverMapped();

            // ContinueOnDatabaseFailure keeps the other templates deploying; it does not make a failed deploy complete.
            // After Product scripts finish a product whose templates are all in place, and the version stamp tells
            // the next run this version is deployed, so neither runs after a failure. Neither is checkpointed, so a
            // --ResumeQuench that completes the failed templates runs them then.
            if (_anyFailure)
            {
                // A drift check runs neither, so there is nothing to say it skipped.
                if (!_drift)
                    _progressLog.Error("Skipped the After Product scripts and the product version stamp: one or more templates failed.");
            }
            else if (!_tableScope.IsScoped)
            {
                QuenchProductScripts(_product.AfterFolders, "After Product", false);

                var hasStamp = !string.IsNullOrWhiteSpace(_product.VersionStampScript);
                // A drift check leaves the stamp out, as it does the template's (DriftExcludedSteps).
                if (hasStamp && _whatIfOnly && !_drift)
                    _progressLog.Info("[WhatIf] Would stamp product version");
                if (hasStamp && !_whatIfOnly)
                {
                    _progressLog.Info("Stamp product version");
                    command.CommandText = _product.VersionStampScript;
                    command.ExecuteNonQuery();
                }
            }
        }
        finally
        {
            command.Connection?.Close();
            command.Connection?.Dispose();
        }

        _progressLog.Info($"Completed quench of {_product.Name}");
        EmitFailureRollup();
    }

    /// <summary>
    /// Renders the collected <see cref="FailureRecord"/>s into the phase-grouped end-of-run roll-up
    /// and writes it to the FailureLog logger (<c>SchemaQuench - Failures.log</c>) + echoes it to the
    /// progress console. Idempotent and a no-op on a clean run (empty render — zero added noise).
    /// Called at normal completion and immediately before each abort-path log backup + exit.
    /// </summary>
    internal void EmitFailureRollup()
    {
        if (_rollupEmitted) return;
        _rollupEmitted = true;
        var report = FailureReportWriter.Render(_failureRecords.ToArray());
        if (string.IsNullOrEmpty(report)) return;
        // Roll-up goes to the FailureLog logger (SchemaQuench - Failures.log + its own console
        // appender) — NOT through _progressLog — so it reaches the console once at end of run without
        // duplicating error content into the progress stream that exact-count assertions depend on.
        LogFactory.GetLogger("FailureLog").Info(report);
    }

    /// <summary>
    /// Assembles and writes the deployment summary report (#243, E4e) — the run's normal
    /// Success/PartialFailure completion AND all three hard-abort sites funnel through here.
    /// <see cref="_summaryWritten"/> makes this idempotent (an abort path writes once, then
    /// <c>LogBackup.BackupLogsAndExit</c> terminates the process) and the try/catch makes it
    /// strictly best-effort: a failure to assemble or write the report is logged as a warning
    /// and swallowed — it must never disrupt the run's real logging, exit code, or control flow.
    /// </summary>
    private void WriteDeploymentSummary(RunOutcome outcome, int exitCode)
    {
        if (_summaryWritten) return;
        _summaryWritten = true;
        try
        {
            var mode = _drift ? RunMode.Drift : IsWhatIfOnly ? RunMode.WhatIf : RunMode.Quench;
            var resumed = _checkpointing.ResumedAny;
            var summary = DeploymentSummaryAssembler.Assemble(
                _product.Name, _product.Platform.ToString(), CommandLineParser.ToolVersion(),
                _startedUtc, DateTime.UtcNow, mode, outcome, LogBackup.EffectiveExitCode(exitCode), resumed,
                _targetResults.Select(t => t with { Port = PortFor(t.Server) }).ToArray(), _runTiming, _migrationScripts.Snapshot(),
                _whatIf.Snapshot(), _failureRecords.ToArray(), BottleneckThresholdMs(), _changeAudit,
                protectedModeEnabled: _protectedMode, lockWaits: _contention.Snapshot(), settings: _timeouts,
                destructivePolicy: _destructive.Policy, drift: DriftReport, driftTier: _drift ? _driftTier : null,
                identity: BuildRunIdentity(), tableScope: TableScopeMatched);
            var reportSwitch = CommandLineParser.ValueOfSwitch("report", null);
            var (jsonPath, mdPath) = ResolveReportPaths(reportSwitch, ConfigHelper.ResolveLogPath(), "SchemaQuench", ConfigHelper.LogSuffix);
            EnsureReportDirectory(jsonPath);
            var file = FileWrapper.GetFromFactory();
            file.WriteAllText(jsonPath, DeploymentSummaryJson.Serialize(summary));
            file.WriteAllText(mdPath, DeploymentSummaryText.RenderFile(summary));
            if (string.IsNullOrWhiteSpace(reportSwitch)) LogBackup.SummaryFiles = [jsonPath, mdPath];
            _progressLog.Info($"Deployment summary written: {ReportDisplayPath(jsonPath, AppContext.BaseDirectory, Directory.GetCurrentDirectory())}");
        }
        catch (Exception ex)
        {
            // Best-effort: a summary-write failure must never disrupt the run's real logging or exit.
            _progressLog.Warn($"Could not write deployment summary: {ex.Message}");
        }
    }

    /// <summary>
    /// Unit-testable path resolution: <c>--report &lt;path&gt;</c> redirects both report files to
    /// <c>&lt;path&gt;.json</c> / <c>&lt;path&gt;.md</c>; otherwise both default alongside the logs
    /// in <paramref name="logDir"/> as <c>{appName} - Summary.json</c> / <c>.md</c>, with the run's log suffix before the
    /// extension when another run holds the usual log names.
    /// </summary>
    /// Creates the parent directory of a resolved report path if it doesn't exist, so a
    /// <c>--report &lt;path&gt;</c> pointing at a not-yet-created directory writes the summary
    /// instead of silently failing (the default log-dir path already exists). A no-op when the
    /// path has no directory component (bare filename) or the directory is already present.
    internal static void EnsureReportDirectory(string reportFilePath)
    {
        var dir = Path.GetDirectoryName(reportFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    // The tool's folder is under the user profile for a per-user install, and this line lands in CI logs and recordings.
    internal static string ReportDisplayPath(string path, string toolDir, string currentDir)
    {
        if (!Path.IsPathRooted(path)) return path;
        var full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (IsInside(full, currentDir, comparison)) return Path.GetRelativePath(Path.GetFullPath(currentDir), full);
        var folder = Path.GetDirectoryName(full);
        return string.Equals(folder, TrimSeparators(Path.GetFullPath(toolDir)), comparison)
            ? $"{Path.GetFileName(full)}, in the tool's folder"
            : full;
    }

    private static bool IsInside(string fullPath, string dir, StringComparison comparison) =>
        fullPath.StartsWith(TrimSeparators(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar, comparison);

    private static string TrimSeparators(string dir) => dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static (string JsonPath, string MdPath) ResolveReportPaths(string reportSwitch, string logDir, string appName, string runSuffix = "") =>
        string.IsNullOrWhiteSpace(reportSwitch)
            ? (Path.Join(logDir, $"{appName} - Summary{runSuffix}.json"), Path.Join(logDir, $"{appName} - Summary{runSuffix}.md"))
            : (reportSwitch + ".json", reportSwitch + ".md");

    // Relativizes a product-folder script's on-disk path against the product root for the
    // deployment summary, so product scripts read like "Jobs/Job 1.sql" rather than a full
    // absolute path — matching the relative form DatabaseQuench.GetRelativeScriptPath produces
    // for template scripts.
    internal static string MakeScriptPathRelative(string filePath, string baseDir)
    {
        var path = LongPathSupport.StripLongPathPrefix(filePath).Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = (baseDir ?? "").Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).TrimEnd(Path.AltDirectorySeparatorChar);
        // Only in front: the root can occur inside the rest of the path, and "." occurs in nearly every file name.
        if (root.Length > 0 && path.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            path = path[(root.Length + 1)..];
        return path.TrimStart(Path.AltDirectorySeparatorChar);
    }

    private int BottleneckThresholdMs() =>
        int.TryParse(_config[SettingsKeys.BottleneckThresholdMs], out var ms) && ms >= 0 ? ms : 30000;

    // Mirrors CommandLineParser.ShowVersionAndExit's reflection so the deployment summary
    // reports the same tool version the CLI's --version switch shows.
    private bool IsZipPackage => ZipFileWrapper.IsValidZipFile(_config[SettingsKeys.SchemaPackagePath]);

    // A zipped package is read through its own archive: the shared one is in use by the load on another thread.
    private PackageIdentity ComputePackageIdentity()
    {
        PackageIdentity identity;
        if (IsZipPackage)
        {
            using var archive = ZipFile.OpenRead(_config[SettingsKeys.SchemaPackagePath]!);
            identity = PackageContentHash.ForZip(archive.Entries.Select(e => (IZipEntry)new ZipEntryWrapper(e)));
        }
        else
        {
            identity = PackageContentHash.ForFolder(Path.GetDirectoryName(_product.FilePath), ConfigHelper.ResolveLogPath());
        }
        if (identity == null) _progressLog.Warn("Could not hash the package's content; the deployment summary will not name it.");
        else _progressLog.Info($"Package {identity.ContentHash} ({identity.FileCount} files)");
        return identity;
    }

    private DeploymentRecordRun BuildDeploymentRecord()
    {
        if (IsWhatIfOnly || _drift) return null;
        var setting = _config[SettingsKeys.DeploymentHistory]?.Trim();
        if (string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(setting, "false", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(setting) && !string.Equals(setting, "on", StringComparison.OrdinalIgnoreCase) && !string.Equals(setting, "true", StringComparison.OrdinalIgnoreCase))
            _progressLog.Warn($"DeploymentHistory '{setting}' is not on or off; the deployment record is written.");
        var retentionSetting = _config[SettingsKeys.DeploymentHistoryRetentionDays]?.Trim();
        var retention = 400;
        if (!string.IsNullOrEmpty(retentionSetting) && (!int.TryParse(retentionSetting, out retention) || retention < 0))
        {
            _progressLog.Warn($"DeploymentHistoryRetentionDays '{retentionSetting}' is not a whole number of days, 0 or more; 400 is used.");
            retention = 400;
        }
        var identity = RunIdentity.Build(_runId, key => _config[key], EnvironmentWrapper.GetFromFactory(), PackageGitSource(), null, RunHost.Current());
        return new DeploymentRecordRun(_runId, _product.Name, CommandLineParser.ToolVersion(), identity.Source?.Commit, identity.Source?.Branch, identity.Label,
            identity.Ci?.Url, identity.Ci?.Actor ?? identity.Host?.User, retention,
            wait => wait ? WaitForPackageIdentity()?.ContentHash : _packageIdentity is { IsCompletedSuccessfully: true } done ? done.Result?.ContentHash : null,
            () => _checkpointing.ResumedRunId);
    }

    private GitSource PackageGitSource() => IsZipPackage ? null : GitSourceReader.Read(Path.GetDirectoryName(Path.GetFullPath(_product.FilePath)));

    // A hash that failed costs the summary its package, never the summary.
    private PackageIdentity WaitForPackageIdentity() =>
        _packageIdentity?.ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null).GetAwaiter().GetResult();

    private RunIdentity BuildRunIdentity()
    {
        return RunIdentity.Build(_runId, key => _config[key], EnvironmentWrapper.GetFromFactory(), PackageGitSource(), WaitForPackageIdentity(), RunHost.Current())
            .WithResume(_checkpointing.ResumedRunId);
    }

    internal static readonly string[] SpecialTokenTags = ["TableSchema_", "ObjectScripts_", "QueryTokens_", "MaterializedViewSchema_", "IndexedViewSchema_",
        "TableXml_", "MaterializedViewXml_", "IndexedViewXml_"];

    /// <summary>
    /// Cross-template placeholder for the per-iteration <c>{{SchemaName}}</c> token (audit I8).
    /// Snapshots of a schema template's TableSchema / MaterializedViewSchema / IndexedViewSchema
    /// surface in OTHER templates as <c>{{TableSchema_&lt;SchemaTemplate&gt;}}</c> tokens. Those
    /// consuming templates don't re-run per-iteration substitution, so a literal
    /// <c>{{SchemaName}}</c> would leak into the consumer's runtime SQL. Replacing it with this
    /// visible placeholder preserves introspection (users see "this is iteration-dependent")
    /// while avoiding the corruption. Documented in
    /// <c>docs/end-user/reference/script-tokens.md</c>.
    /// </summary>
    internal const string CrossTemplateSchemaPlaceholder = "<per-iteration>";

    internal static Dictionary<string, string> BuildSpecialTokens(Template template)
    {
        // Schema-template content carries the {{SchemaName}} token until iteration time.
        // When a regular (or other) template embeds this snapshot via {{TableSchema_<Name>}},
        // the literal token would never be resolved at runtime — replace it with a visible
        // placeholder so the cross-template surface is iteration-aware.
        var tableSchema = ScrubSchemaNameToken(template.TableSchema);
        var matViewSchema = ScrubSchemaNameToken(template.MaterializedViewSchema);
        var indexedViewSchema = ScrubSchemaNameToken(template.IndexedViewSchema);

        // Values are stored RAW (not single-quote-escaped). Escaping happens at substitution time,
        // context-aware, in SqlScript.TokenReplace — which doubles quotes only when the token lands
        // inside a SQL string literal. Pre-escaping here too double-escaped a cross-template token
        // embedded in a literal (e.g. '{{TableSchema_App}}' -> '''' ... ''''), producing invalid SQL
        // (#301). The current-template tokens (Template.cs) use a non-escaping substitution and so
        // pre-escape there; these go through TokenReplace, so they must not.
        var tokens = new Dictionary<string, string>
        {
            { $"TableSchema_{template.Name}", tableSchema },
            { $"ObjectScripts_{template.Name}", JsonHelper.Serialize(template.ObjectScripts.Concat(template.AfterTablesObjectScripts)) },
            { $"QueryTokens_{template.Name}", JsonHelper.Serialize(template.QueryTokens) },
            { $"MaterializedViewSchema_{template.Name}", matViewSchema },
            { $"IndexedViewSchema_{template.Name}", indexedViewSchema },
            // A2: cross-template XML twins. Stored RAW (not single-quote-escaped) exactly like their
            // JSON siblings above — escaping happens context-aware in SqlScript.TokenReplace, and
            // pre-escaping here would double-escape a token embedded in a literal (#301).
            { $"TableXml_{template.Name}", ModelXmlSerializer.ToIngestXml(EmptyArrayIfBlank(tableSchema), "Tables", "Table") },
            { $"MaterializedViewXml_{template.Name}", ModelXmlSerializer.ToIngestXml(EmptyArrayIfBlank(matViewSchema), "MaterializedViews", "MaterializedView") },
            { $"IndexedViewXml_{template.Name}", ModelXmlSerializer.ToIngestXml(EmptyArrayIfBlank(indexedViewSchema), "IndexedViews", "IndexedView") }
        };
        return tokens;
    }

    // ToIngestXml needs a JSON array; a template that declared no tables/views leaves the *Schema
    // snapshot blank, so normalize it to an empty array before conversion.
    private static string EmptyArrayIfBlank(string json) => string.IsNullOrWhiteSpace(json) ? "[]" : json;

    internal static bool ReferencesSpecialToken(SqlScript script) =>
        script.RemainingTokens.Any(token => SpecialTokenTags.Any(token.StartsWithIgnoringCase));

    private static string ScrubSchemaNameToken(string snapshot) =>
        string.IsNullOrEmpty(snapshot)
            ? snapshot
            : snapshot.Replace(Schema.Domain.SchemaDefaultResolver.SchemaNameToken, CrossTemplateSchemaPlaceholder);

    // A package that cannot be loaded (a missing path, malformed JSON, an invalid template setting) is the author's to
    // fix, so it is a failed run rather than a defect in the tool.
    internal static T LoadPackage<T>(Func<T> load)
    {
        try
        {
            return load();
        }
        catch (PackageException e)
        {
            throw new RunFailedException(e.Message, e);
        }
        // A table file's parse error arrives wrapped already, naming the file.
        catch (RunFailedException e) when (e.InnerException is Newtonsoft.Json.JsonException)
        {
            throw new RunFailedException(Schema.Validation.PackageLoader.LoadMessage(e.Message), e);
        }
        catch (Newtonsoft.Json.JsonException e)
        {
            // Worded as --Validate words it: the key as the file has it, not the serializer's internal type.
            throw new RunFailedException(Schema.Validation.PackageLoader.LoadMessage(e.Message), e);
        }
        catch (System.IO.IOException e)
        {
            throw new RunFailedException(e.Message, e);
        }
    }

    // A file the user wrote that is not applied is a warning; one that is read under another spelling is only told.
    internal static void LogSpellings(ILog log, IEnumerable<LoadNotice> notices)
    {
        foreach (var notice in notices)
            if (notice.NotApplied) log.Warn(notice.Message);
            else log.Info(notice.Message);
    }

    internal static void RefuseARepeatedTemplate(Product product)
    {
        var repeated = product.TemplateOrder.Where(t => !string.IsNullOrWhiteSpace(t)).GroupBy(t => t.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => string.Join(", ", g.Select(t => $"'{t}'"))).ToList();
        if (repeated.Count > 0)
            throw new RunFailedException($"TemplateOrder of product '{product.Name}' lists a template more than once: {string.Join("; ", repeated)}. List each template once.");
    }

    private List<Template> LoadTemplates()
    {
        var templates = new List<Template>();
        var specialTokens = new Dictionary<string, string>();
        LogSpellings(_progressLog, _product.SpellingNotices);
        RefuseARepeatedTemplate(_product);
        foreach (var templateName in _product.TemplateOrder.Where(templateName => !string.IsNullOrWhiteSpace(templateName)))
        {
            _progressLog.Info($"Load Template Schema: {templateName}");
            var template = LoadPackage(() => Template.Load(templateName, _product));
            LogSpellings(_progressLog, template.SpellingNotices);
            foreach (var kvp in BuildSpecialTokens(template))
                specialTokens.Add(kvp.Key, kvp.Value);
            templates.Add(template);
        }

        _progressLog.Info("Check for Template Special Script Tokens");
        var scriptsWithSchemaTokens = templates.SelectMany(t => t.ScriptFolders).SelectMany(f => f.Scripts)
            .Where(ReferencesSpecialToken).ToList();
        if (scriptsWithSchemaTokens.Count > 0)
        {
            _progressLog.Info("Process Template Special Script Tokens");
            var tokenList = specialTokens.ToList();
            foreach (var script in scriptsWithSchemaTokens)
                script.ReplaceQueryTokens(tokenList);
        }

        return templates;
    }

    // D12: the server settings the package declares, on every server the product deploys to (configuration is per instance,
    // so a secondary gets them too), before the Before scripts. Absent means unmanaged: without ServerSettings.json no server
    // is contacted. No checkpoint: it re-runs on resume.
    internal void QuenchServerSettings()
    {
        if (_product.ServerSettings == null) return;
        var servers = _product.Platform == Platform.SqlServer ? _secondaryServers.Prepend(_primaryServer).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [_primaryServer];
        string stop = null;
        foreach (var server in servers)
        {
            _progressLog.Info(IsWhatIfOnly ? $"[WhatIf] Server settings on {server}" : $"Server settings on {server}");
            using var command = GetCommand(server);
            try
            {
                var comparable = TargetVersionDetector.Detect(command, _product.Platform).ServerComparable;
                var major = SettingDescriptors.MajorVersion(_product.Platform, comparable);
                var step = new SettingsStep(kind => SettingDescriptors.For(_product.Platform, SettingScope.Server, kind, major), null,
                    SettingsStep.CatalogRefusal(_product.Platform, SettingScope.Server, comparable));
                var result = step.Run(command, _product.ServerSettings, null, IsWhatIfOnly, e => FolderGate.ShouldApply(command, e), _changeAudit,
                    new ChangeTarget(server, null), (level, message) => LogServerSetting(level, $"  {message}"));
                if (result.Stopped) stop ??= $"{server}: {result.StopMessage}";
            }
            finally
            {
                command.Connection?.Close();
                command.Connection?.Dispose();
            }
        }
        if (stop == null) return;
        _anyFailure = true;
        throw new RunFailedException($"Server settings stopped the deploy on {stop}");
    }

    private void LogServerSetting(SettingLevel level, string message)
    {
        switch (level)
        {
            case SettingLevel.Error: _progressLog.Error(message); break;
            case SettingLevel.Warning: _progressLog.Warn(message); break;
            default: _progressLog.Info(message); break;
        }
    }

    internal void QuenchProductScripts(List<ProductFolder> folders, string msg, bool isBefore)
    {
        _updateFailed = false;
        // #576: the previous run's debug files for the product's own scripts go, as each target's do in DatabaseQuench.
        if (isBefore)
        {
            var initDb = GetInitDatabase(_product.Platform);
            var servers = _secondaryServers.Append(_primaryServer).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ResolvedSqlArtifactWriter.DeleteOwned(ResolveArtifactDirectory(), o =>
                o.Product == _product.Name && servers.Contains(o.Server) && o.Database == initDb && o.Schema == "" && o.Run != ResolvedSqlArtifactWriter.RunId);
        }

        if (_product.Platform == Platform.SqlServer && _secondaryServers.Count > 0)
        {
            // SQL Server: quench to primary and secondary servers in parallel, filtering by ServerToQuench
            var serverQueue = new TaskQueueManager<string>(_maxThreads);
            _secondaryServers.Union([_primaryServer]).Distinct().ToList()
                .ForEach(server => serverQueue.AddToQueue(server, s => QuenchProductScriptsOnServer(s, msg,
                    folders.Where(f => s.Equals(_primaryServer, StringComparison.Ordinal) ? f.QuenchOnPrimary : f.QuenchOnSecondary).ToList(),
                    isBefore)));
            serverQueue.WaitForAll();
        }
        else
        {
            // PostgreSQL/MySQL: single server only. A SQL Server folder meant for secondaries has nowhere to run without them.
            var onPrimary = folders;
            if (_product.Platform == Platform.SqlServer)
            {
                foreach (var folder in folders.Where(f => !f.QuenchOnPrimary))
                    _progressLog.Info($"  Skipping folder '{folder.FolderPath}' — ServerToQuench is Secondary and no SecondaryServers are configured");
                onPrimary = folders.Where(f => f.QuenchOnPrimary).ToList();
            }
            QuenchProductScriptsOnServer(_primaryServer, msg, onPrimary, isBefore);
        }

        if (_updateFailed)
        {
            _anyFailure = true;
            EmitFailureRollup();
            throw new RunFailedException("Product script quench FAILED");
        }
    }

    private void LogProductInfo()
    {
        _progressLog.Info($"ProductName: {_product.Name}, Platform: {_product.Platform}, TemplateOrder: [{string.Join(",", _product.TemplateOrder)}], ValidationScript: {_product.ValidationScript}");
        if (_product.ScriptTokens.Count == 0) return;

        LogScriptTokens("  Product Script Tokens:", _product.ScriptTokens);

        _progressLog.Info("");
    }

    /// <summary>
    /// Logs a token dictionary with sensitive values scrubbed (<see cref="LogScrubber"/>). When the
    /// operator sets <c>LogHygiene.LogTokens=false</c> the whole section is replaced by a single
    /// suppression notice — no token names and no values are emitted.
    /// </summary>
    private void LogScriptTokens(string header, IReadOnlyDictionary<string, string> tokens)
    {
        if (!_logHygiene.LogTokens)
        {
            _progressLog.Info($"{header} (suppressed via LogHygiene.LogTokens=false)");
            return;
        }

        _progressLog.Info(header);
        foreach (var token in tokens)
            _progressLog.Info($"    {token.Key}: {LogScrubber.ScrubTokenValue(token.Key, token.Value, _logHygiene)}");
    }

    private void TestServerConnections()
    {
        var shouldFail = false;
        var serverNames = new Dictionary<string, string>();
        if (DefaultServerNote(_config) is { } note) _progressLog.Info(note);
        _progressLog.Info("Testing connection to configured servers");
        var allServers = _secondaryServers.Union([_primaryServer]).ToList();

        // Union has already merged an address listed twice; the same server under two addresses is caught below.
        foreach (var server in allServers)
        {
            try
            {
                using var cmd = GetCommand(server);

                try
                {
                    cmd.CommandText = GetServerIdQuery(_product.Platform);
                    var serverName = cmd.ExecuteScalar()?.ToString() ?? "UNKNOWN";
                    serverNames.Add(server, serverName);
                    _detectedVersions[server] = TargetVersionDetector.Detect(cmd, _product.Platform);

                    _progressLog.Info($"  {server} ({serverName}) connection succeeded");
                }
                finally
                {
                    cmd.Connection?.Close();
                    cmd.Connection?.Dispose();
                }
            }
            catch (Exception e)
            {
                _progressLog.Error($"  {server}: {e.Message} **CONNECTION FAILED**");
                _errorLog.Error($"Unable to connect to {server}:\r\n{e}");
                _failureRecords.Add(new FailureRecord("Validate", server, e.Message, Array.Empty<string>(), null));
                shouldFail = true;
            }
        }

        if (serverNames.Values.Distinct().Count() != serverNames.Count)
        {
            _progressLog.Error("  Duplicate server names detected while validating the configured server list");
            _errorLog.Error("Duplicate server names detected while validating the configured server list");
            shouldFail = true;
        }

        if (shouldFail)
        {
            EmitFailureRollup();
            throw new RunFailedException("Error validating configured servers");
        }

        _progressLog.Info("");
        _progressLog.Info("");
    }

    private void QuenchProductScriptsOnServer(string server, string message, IEnumerable<ProductFolder> folders, bool isBefore)
    {
        _progressLog.Info($"Quenching {message} Scripts to {server}");
        using var productScriptCommand = GetCommand(server);
        try
        {
            // Folder-level ShouldApplyExpression (#260): gate folders against this server before
            // flattening their scripts. Evaluated on the same server command the scripts run against.
            var scriptsToQuench = GateProductFolders(productScriptCommand, folders, server)
                .SelectMany(f => f.Scripts).Select(j => j.Clone()).ToList();
            // A template script's {{ServerMajorVersion}} is its server's; a product script's is too, each clone per server.
            if (scriptsToQuench.Any(s => s.Batches.Any(b => b.Contains(ServerMajorVersionPlaceholder, StringComparison.OrdinalIgnoreCase))))
            {
                var versionTokens = TokenHelper.AssembleProductScopeGateTokens(DetectedVersion(server).ServerComparable);
                foreach (var script in scriptsToQuench)
                    script.ReplaceQueryTokens(versionTokens);
            }
            QuenchProductScriptList(productScriptCommand, scriptsToQuench, server, isBefore);
        }
        catch (RunFailedException)
        {
            // Logged where it failed (the failing scripts, a folder gate); anything else is a defect and surfaces.
            _updateFailed = true;
        }
        finally
        {
            productScriptCommand.Connection?.Close();
            productScriptCommand.Connection?.Dispose();
        }
    }

    private static void RemoveOldTableQuenchScripts()
    {
        var dir = DirectoryInfoFactory.GetFromFactory().GetDirectoryInfoWrapper(".");
        foreach (var file in dir.GetFiles("SchemaQuench - Quench Tables*.sql", SearchOption.TopDirectoryOnly))
            file.Delete();
    }

    internal bool HasDatabasesToIdentify(Template template)
    {
        if (!string.IsNullOrWhiteSpace(template.DatabaseIdentificationScript)) return true;
        _progressLog.Warn($"Template {template.Name} has no DatabaseIdentificationScript, so it names no database to deploy to — skipped.");
        return false;
    }

    private void QuenchTemplate(Template template, bool suppressKindling)
    {
        if (!HasDatabasesToIdentify(template)) return;

        _progressLog.Info($"Quenching Template: {template.Name}");
        LogSchemaTemplateFieldsIfSet(template);
        if (template.LoggableTokens.Any())
            LogScriptTokens("Template Script Tokens:", template.LoggableTokens);

        _updateFailed = false;

        // Slice-3 fan-out: enumerate the flat work-unit list across all eligible servers, then
        // dispatch to a single MaxThreads-bounded pool. SQL Server's per-server ServerToQuench
        // selection is applied at enumeration; PostgreSQL/MySQL run against the primary server only.
        var workUnits = EnumerateWorkUnitsForTemplate(template);
        WarnOfReferencesIntoOtherTenants(template, workUnits);

        // Slice-5 selective execution (§9.3, §9.4): apply Target.Databases / Target.Schemas to
        // the per-template enumerated set, validating filter values against this template's
        // discovered universe. Target.Templates already filtered the template list upstream
        // before we got here, so we skip it on the per-template filter to avoid validating a
        // value already known to be in scope.
        //
        // Skip the filter entirely when this template already discovered zero work units —
        // e.g., a non-RequireAtLeastOneTarget template whose DatabaseIdentificationScript matched
        // nothing (the Initialize template in the TenantCRM demo after the database already
        // exists). Running an empty input through the filter would surface a misleading "filter
        // produced zero results" diagnostic, blaming the user's Target.* values for what is
        // actually an expected pass-through.
        try
        {
            workUnits = ApplyPerTemplateTargetFilter(template, workUnits);
        }
        catch (RunFailedException ex)
        {
            _progressLog.Error($"Target filter rejection for template '{template.Name}': {ex.Message}");
            _errorLog.Error($"Target filter rejection for template '{template.Name}': {ex.Message}");
            _updateFailed = true;
            _anyFailure = true;
            EmitFailureRollup();
            WriteDeploymentSummary(RunOutcome.Aborted, 2);
            LogBackup.BackupLogsAndExit("SchemaQuench", 2);
            return;
        }

        if (template.RequireAtLeastOneTarget && workUnits.Count == 0)
        {
            var targetKind = template.IsSchemaTemplate ? "(database, schema)" : "database";
            _progressLog.Error(
                $"No {targetKind} targets discovered for template '{template.Name}' " +
                $"(RequireAtLeastOneTarget: true)");
            _updateFailed = true;
        }

        if (workUnits.Count > 0)
        {
            DispatchWorkUnits(template, workUnits, suppressKindling);
        }

        if (!_updateFailed) return;

        _anyFailure = true;
        _progressLog.Error("One or more database quenches FAILED");

        // Per-template-scope failure routing: a template's TYPE determines which ContinueOn...
        // setting governs its failures. Schema templates respect ContinueOnSchemaFailure for
        // ANY failure inside their processing (discovery, reserved-name rejection, per-iteration
        // script failure, CREATE SCHEMA failure, deadlock surfaced via dispatcher exception).
        // Regular templates respect ContinueOnDatabaseFailure for ANY failure inside theirs.
        // This collapses the prior layered _dbFailure/_schemaFailure bits — one bad tenant
        // name no longer aborts an entire product run under ContinueOnDatabaseFailure: false
        // just because its rejection happened during discovery.
        if (!ShouldAbortOnFailure(template)) return;

        EmitFailureRollup();
        WriteDeploymentSummary(RunOutcome.Aborted, 2);
        LogBackup.BackupLogsAndExit("SchemaQuench", 2);
    }

    // Read from the tenants the enumeration already discovered (or TemplateTargets supplied), before any Target filter, so
    // it costs no query. A unit with no schema is a database not created yet, whose tenants are unknown.
    private void WarnOfReferencesIntoOtherTenants(Template template, List<WorkUnit> workUnits)
    {
        if (!template.IsSchemaTemplate) return;
        foreach (var database in workUnits.Where(u => !string.IsNullOrEmpty(u.SchemaName)).GroupBy(u => (u.Server, u.DatabaseName)))
            foreach (var warning in CrossTenantReferences.Warnings(template, database.Select(u => u.SchemaName).ToList()))
                _progressLog.Warn($"[{database.Key.Server}].[{database.Key.DatabaseName}] {warning}");
    }

    /// <summary>
    /// Returns whether a failure inside this template's processing should abort the product
    /// run. The relevant ContinueOn... setting is determined by template type: schema templates
    /// honor <see cref="Template.ContinueOnSchemaFailure"/>; regular templates honor
    /// <see cref="Template.ContinueOnDatabaseFailure"/>. The other setting is ignored for
    /// that template type — setting ContinueOnDatabaseFailure on a schema template (or vice
    /// versa) has no effect on the abort decision.
    /// </summary>
    private static bool ShouldAbortOnFailure(Template template) =>
        template.IsSchemaTemplate
            ? !template.ContinueOnSchemaFailure
            : !template.ContinueOnDatabaseFailure;

    /// <summary>
    /// Slice-5 selective execution: filters the loaded template list by <c>Target.Templates</c>
    /// (design §9.3). Returns <c>true</c> when the in-scope template list is non-empty and ready
    /// to iterate; <c>false</c> when the filter produced zero or rejected an unknown name —
    /// callers should return early. Logs the filter values and resolved unit-count summary so
    /// the user can verify their intent at a glance (§9.11).
    /// </summary>
    private bool TryFilterTemplatesByTarget(List<Template> templates, out List<Template> inScope)
    {
        inScope = templates;
        var anyFilter = _targetTemplates.Count > 0 || _targetDatabases.Count > 0 || _targetSchemas.Count > 0;
        if (anyFilter)
        {
            _progressLog.Info($"[Target] Templates: {WorkUnitFilter.FormatList(_targetTemplates)}");
            _progressLog.Info($"[Target] Databases: {WorkUnitFilter.FormatList(_targetDatabases)}");
            _progressLog.Info($"[Target] Schemas:   {WorkUnitFilter.FormatList(_targetSchemas)}");
        }

        if (_targetTemplates.Count == 0) return true;

        var loadedNames = templates.Select(t => t.Name).ToList();
        // Template-name matching is case-insensitive across the trio (validator,
        // TryFilterTemplatesByTarget, WorkUnitFilter). Template names are .NET-style identifiers
        // from Product.json and live independent of the engine's own database/schema casing
        // rules, so OrdinalIgnoreCase is the right choice here.
        var missing = _targetTemplates
            .Where(t => !loadedNames.Contains(t, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (missing.Count > 0)
        {
            var message = UnknownTargetTemplates(missing, loadedNames);
            _progressLog.Error(message);
            _errorLog.Error(message);
            _anyFailure = true;
            EmitFailureRollup();
            WriteDeploymentSummary(RunOutcome.Aborted, 2);
            LogBackup.BackupLogsAndExit("SchemaQuench", 2);
            return false;
        }

        inScope = templates.Where(t => _targetTemplates.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        _progressLog.Info($"[Target] Resolved {inScope.Count} of {templates.Count} loaded template(s) in scope.");
        return true;
    }

    // Sorted so the listing reads the same whatever order the templates were loaded in.
    internal static string UnknownTargetTemplates(IEnumerable<string> missing, IEnumerable<string> loadedNames) =>
        $"Target.Templates value(s) not present in the loaded template list: " +
        $"[{string.Join(",", missing)}]. Available: [{string.Join(",", loadedNames.Order(StringComparer.Ordinal))}].";

    /// <summary>
    /// Limits a preview to the tables <c>Target:Tables</c> names. An entry that names no table stops the run before any
    /// database is compared, as an unknown <c>Target:Templates</c> value does, so a typo never reads as a clean check of the whole template.
    /// A template left with no table is not run.
    /// </summary>
    private bool TryApplyTableScope(List<Template> templates, out List<Template> inScope)
    {
        inScope = templates;
        if (!_tableScope.IsScoped) return true;

        _progressLog.Info($"[Target] Tables:    {WorkUnitFilter.FormatList(_tableScope.Entries)}");
        var unmatched = _tableScope.Apply(templates, out var leftOut);
        TablesLeftOut = leftOut;
        if (unmatched.Count > 0)
        {
            var message = $"Target:Tables value(s) that name no table in the template(s) in scope: [{string.Join(",", unmatched)}]. "
                          + "Name a table as the package declares it, Name or Schema.Name ({{SchemaName}}.Name in a schema template).";
            _progressLog.Error(message);
            _errorLog.Error(message);
            _anyFailure = true;
            EmitFailureRollup();
            WriteDeploymentSummary(RunOutcome.Aborted, 2);
            LogBackup.BackupLogsAndExit("SchemaQuench", 2);
            return false;
        }

        inScope = templates.Where(t => t.Tables.Count > 0).ToList();
        foreach (var skipped in templates.Where(t => t.Tables.Count == 0))
            _progressLog.Info($"[Target] Template {skipped.Name} has no table in scope; not run.");
        _progressLog.Info($"[Target] Scoped to {_tableScope.Matched.Count} table(s): {string.Join(", ", _tableScope.Matched)}. "
                          + "Only these tables are checked; scripts, data, views, types and the other tables are not.");
        return true;
    }

    // --Tables replaces the setting. The setting is an array, or one string holding a comma list (as an environment variable
    // gives it), never silently ignored; an array, from any source, wins over a string.
    private IReadOnlyList<string> ReadTableScope()
    {
        if (TableScope.FromCommandLine(_product.Platform) is { } given) return given;
        var array = ReadFilterArray(SettingsKeys.Target.Tables);
        var scalar = _config[SettingsKeys.Target.Tables];
        return array.Count > 0 || string.IsNullOrWhiteSpace(scalar) ? array : TableScope.SplitList(scalar, _product.Platform);
    }

    internal IReadOnlyList<string> TableScopeMatched =>
        !_tableScope.IsScoped ? null : _tableScope.Matched.Count > 0 ? _tableScope.Matched : _tableScope.Entries;

    /// <summary>
    /// Per design §3.6: surfaces template-shape configuration through the startup log so a reader
    /// can confirm at-a-glance how the engine will treat this template. Schema templates echo their
    /// fan-out config (<c>SchemaIdentificationScript</c>, <c>CreateSchemaIfMissing</c>,
    /// <c>AllowParallel</c>, <c>ContinueOnSchemaFailure</c>) <b>unconditionally</b> — every schema
    /// template gets the four-line echo so ops can see the active settings without spelunking the
    /// template file. Regular templates skip those four lines entirely (no fan-out config to echo).
    /// <see cref="Template.ContinueOnDatabaseFailure"/> applies to all templates and is echoed only
    /// when set non-default (false); the default-true case stays silent for the 99% regular-template
    /// path. The deliberate verbosity for schema templates is the ops-friendly trade: echoing config
    /// that drives behavior is more informative than suppressing it.
    /// </summary>
    private void LogSchemaTemplateFieldsIfSet(Template template)
    {
        if (!template.IsSchemaTemplate && template.ContinueOnDatabaseFailure)
            return;

        if (template.IsSchemaTemplate)
        {
            _progressLog.Info($"  SchemaIdentificationScript: (set)");
            _progressLog.Info($"  CreateSchemaIfMissing: {template.CreateSchemaIfMissing}");
            _progressLog.Info($"  AllowParallel: {template.AllowParallel}");
            _progressLog.Info($"  ContinueOnSchemaFailure: {template.ContinueOnSchemaFailure}");
        }

        if (!template.ContinueOnDatabaseFailure)
            _progressLog.Info($"  ContinueOnDatabaseFailure: {template.ContinueOnDatabaseFailure}");
    }

    /// <summary>
    /// Builds the flat list of work units for this template across every eligible server.
    /// SQL Server respects <see cref="SqlServerTemplate.ServerToQuench"/> (Primary / Secondary / Both);
    /// PostgreSQL and MySQL run against the primary server only. For schema templates, each
    /// (server, database) pair invokes <see cref="SchemaDiscovery.Discover"/> on a live connection
    /// before producing one work unit per discovered schema. <para>
    /// Internal+virtual so tests can override and bypass live DB connections without re-implementing
    /// the SQL-Server-vs-other-platforms server-selection logic. The default implementation is what
    /// production code runs.</para>
    /// </summary>
    // #753: a template's deploy drops a table by absence only when no other template of the product declares it in that
    // database. Every template is mapped, the ones a Target.Templates filter leaves out included, after the Before
    // Product scripts (which may create a database) and before any template deploys.
    private readonly Dictionary<string, List<(string Template, string Schema)>> _templatesByDatabase = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Template> _templatesByName = new(StringComparer.Ordinal);
    private IReadOnlyCollection<(string Schema, string Name)> _packageTables = [];
    private IReadOnlyCollection<string> _packageTemplates = [];
    internal ICheckpointing Checkpointing => _checkpointing;
    private readonly Dictionary<string, string> _unmappedTemplates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tablesKeptForUnmapped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _viewsKeptForUnmapped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _eventsKeptForUnmapped = new(StringComparer.Ordinal);
    // By template: what a deploy found of it in a database, for the ones that may match nothing without failing the run.
    private readonly Dictionary<string, SortedSet<string>> _foundForUnmatched = new(StringComparer.Ordinal);
    private bool _quietEnumeration;

    private ILog EnumerationProgress => _quietEnumeration ? SilentLog.Instance : _progressLog;
    private ILog EnumerationErrors => _quietEnumeration ? SilentLog.Instance : _errorLog;

    private static string DatabaseKey(string server, string database) => $"{server?.ToLowerInvariant()}\u001f{database}";

    // Two spellings of one name are one database only where the server ignores case, which is asked only when there are two.
    private IEnumerable<(string Template, string Schema)> TemplatesIn(string server, string database)
    {
        var key = DatabaseKey(server, database);
        var spelled = _templatesByDatabase.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (spelled.Exists(k => k != key) && !ServerFoldsNames()) spelled.RemoveAll(k => k != key);
        return spelled.SelectMany(k => _templatesByDatabase[k]);
    }

    internal void MapTemplateDatabases(IReadOnlyCollection<Template> templates)
    {
        _templatesByDatabase.Clear();
        _templatesByName.Clear();
        _unmappedTemplates.Clear();
        _tablesKeptForUnmapped.Clear();
        _viewsKeptForUnmapped.Clear();
        _eventsKeptForUnmapped.Clear();
        _foundForUnmatched.Clear();
        // Only a template with tables drops a table, so tables need two such templates. One that declares nothing still
        // drops the product's events, so for events a single template that declares some is enough.
        var tablesMatter = templates.Count(DeclaresTables) > 1;
        // As tables: only a template with views drops a view.
        var viewsMatter = templates.Count(DeclaresViews) > 1;
        var eventsMatter = DropsRemovedEvents && templates.Count > 1;
        // A rebuild may drop a trigger that a later template's script creates again.
        var identified = templates.Where(NamesDatabases).ToList();
        var firstWithTables = identified.FindIndex(DeclaresTables);
        bool TriggersMatter(Template t) => firstWithTables >= 0 && identified.IndexOf(t) > firstWithTables && CreatesTriggers(t);

        foreach (var template in templates.Where(t => (tablesMatter && DeclaresTables(t)) || (viewsMatter && DeclaresViews(t)) || (eventsMatter && t.Events.Count > 0) || TriggersMatter(t)))
        {
            _templatesByName[template.Name] = template;
            MapTemplate(template);
        }
    }

    private static bool NamesDatabases(Template template) => !string.IsNullOrWhiteSpace(template.DatabaseIdentificationScript);

    // A template a table scope left with no table still declares the ones it left out.
    private bool DeclaresTables(Template template) =>
        template.Tables.Count > 0 || TablesLeftOut.GetValueOrDefault(template.Name) is { Count: > 0 };

    private bool CreatesTriggers(Template template) => template.AfterTablesObjectScripts.Any(s => TableTrigger.CreatedBy(s, _product.Platform).Count > 0);

    private static bool DeclaresViews(Template template) => template.MaterializedViews.Count > 0 || template.IndexedViews.Count > 0;

    // An event is a template-scoped object with no setting of its own, so the environment decides alone. Off under PreventDrop,
    // as every drop by absence is.
    private bool DropsRemovedEvents => !_protectedMode && (ConfigBool(_config, SettingsKeys.DropEventsRemovedFromProduct) ?? false);

    // A template's databases may be named in a database, or in data, that an earlier template creates in this deploy, so
    // one that could not be listed before is listed again once another template has deployed.
    internal void MapUnmappedTemplatesAgain()
    {
        foreach (var name in _unmappedTemplates.Keys.ToList())
            MapTemplate(_templatesByName[name]);
    }

    // Said only of a template whose tables, views or events were kept for it and that still has no database at the end.
    internal void WarnOfTemplatesNeverMapped()
    {
        foreach (var (name, reason) in _unmappedTemplates)
        {
            if (MayMatchNothing(name))
            {
                if (_foundForUnmatched.TryGetValue(name, out var found))
                    _progressLog.Warn($"Template {name}: {reason}, so the other templates kept what it declares: {string.Join(", ", found)}. "
                                      + $"To have {(found.Count == 1 ? "it dropped, take its file" : "them dropped, take their files")} out of the package.");
                continue;
            }
            var kept = new[] { ("tables", _tablesKeptForUnmapped), ("views", _viewsKeptForUnmapped), ("events", _eventsKeptForUnmapped) }
                .Where(k => k.Item2.Contains(name)).Select(k => k.Item1).ToList();
            if (kept.Count > 0)
                _progressLog.Warn($"Template {name}: {reason}, so the other templates kept its {string.Join(kept.Count > 2 ? ", " : " and ", kept)} in every database they deployed to.");
        }
        // The file also declares the table in the schemas the template does find, so taking it out would drop those too.
        foreach (var (name, found) in _foundForUnmatched.Where(f => !_unmappedTemplates.ContainsKey(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
            _progressLog.Warn($"Template {name}: it did not match every schema the other templates deploy to, so they kept what it declares: {string.Join(", ", found)}. "
                              + $"To have {(found.Count == 1 ? "it dropped, drop it" : "them dropped, drop them")} by hand.");
    }

    // Such a template fails no run, and one whose tenants do not exist yet is there on every deploy.
    private bool MayMatchNothing(string name) =>
        _unmappedTemplates.GetValueOrDefault(name) is MatchedNoDatabase or MatchedNoSchema && (!_templatesByName[name].RequireAtLeastOneTarget || !NamesDatabases(_templatesByName[name]));

    private const string MatchedNoDatabase = "it matched no database";
    private const string MatchedNoSchema = "it matched no schema";

    internal void FoundForUnmatched(string template, string what)
    {
        lock (_foundForUnmatched)
        {
            if (!_foundForUnmatched.TryGetValue(template, out var found)) _foundForUnmatched[template] = found = new SortedSet<string>(StringComparer.Ordinal);
            found.Add(what);
        }
    }

    // The tables and events that stay in this database only because a template that matches none declares them.
    internal IReadOnlyList<UnmatchedDeclaration> DeclaredByUnmatchedOnly(Template template, WorkUnit unit)
    {
        var comparer = _product.Platform == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var here = TemplatesIn(unit.Server, unit.DatabaseName).Where(e => e.Template != template.Name).Append((Template: template.Name, Schema: unit.SchemaName ?? "")).Distinct().ToList();
        string Bare(string name) => AsStored(TableVisibilityCheck.Unquote(name ?? "").Trim('`'));
        IEnumerable<string> TableKeys(Template t, string schema) => t.Tables.Concat(TablesLeftOut.GetValueOrDefault(t.Name) ?? [])
            .Select(table => Bare(TableScope.SchemaOf(table).Replace(SchemaDefaultResolver.SchemaNameToken, schema)) + "\n" + Bare(table.Name));
        var tablesHere = here.SelectMany(e => TableKeys(e.Template == template.Name ? template : _templatesByName[e.Template], e.Schema)).ToHashSet(comparer);
        var eventsHere = here.SelectMany(e => (e.Template == template.Name ? template : _templatesByName[e.Template]).Events).Select(e => Bare(e.Name)).ToHashSet(comparer);
        var only = new List<UnmatchedDeclaration>();
        foreach (var name in _unmappedTemplates.Keys.Where(n => n != template.Name && MayMatchNothing(n)))
        {
            var unmatched = _templatesByName[name];
            if (DeclaresTables(template))
                only.AddRange(unmatched.Tables.Where(t => !IsPerSchema(t))
                    .Select(t => new UnmatchedDeclaration(name, "TABLE", Bare(TableScope.SchemaOf(t)), Bare(t.Name)))
                    .Where(d => !tablesHere.Contains(d.Schema + "\n" + d.Name)));
            if (DropsRemovedEvents)
                only.AddRange(unmatched.Events.Select(e => new UnmatchedDeclaration(name, "EVENT", "", Bare(e.Name))).Where(d => !eventsHere.Contains(d.Name)));
        }
        // A schema template's table in a schema it does not match now, whether it matches others or none.
        if (DeclaresTables(template))
            only.AddRange(_templatesByName.Values.Where(t => t.Name != template.Name && (!_unmappedTemplates.ContainsKey(t.Name) || MayMatchNothing(t.Name)))
                .SelectMany(t => t.Tables.Where(IsPerSchema).SelectMany(table => SchemasReachedBy(template, unit).Select(s => new UnmatchedDeclaration(t.Name, "TABLE", Bare(s), Bare(table.Name)))))
                .Where(d => !tablesHere.Contains(d.Schema + "\n" + d.Name)).Distinct());
        return only;
    }

    private static bool IsPerSchema(Table table) => TableScope.SchemaOf(table).Contains(SchemaDefaultResolver.SchemaNameToken);

    // Where a template's drop pass looks: the schema it deploys to, or every schema it declares a table in.
    private static IEnumerable<string> SchemasReachedBy(Template template, WorkUnit unit) =>
        string.IsNullOrEmpty(unit.SchemaName) ? template.Tables.Where(t => !IsPerSchema(t)).Select(TableScope.SchemaOf).Distinct() : [unit.SchemaName];

    private void MapTemplate(Template template)
    {
        foreach (var here in _templatesByDatabase.Values) here.RemoveAll(e => e.Template == template.Name);
        var updateFailed = _updateFailed;
        _quietEnumeration = true;
        try
        {
            // Enumeration reports a database it could not identify, or schemas it could not discover, through
            // _updateFailed rather than by throwing.
            _updateFailed = false;
            var units = NamesDatabases(template) ? EnumerateWorkUnitsForTemplate(template, previewOnly: true) : [];
            // The package still declares what a template that matches none deployed before, so the others do not drop it.
            if (_updateFailed || units.Count == 0) _unmappedTemplates[template.Name] = _updateFailed ? "its databases could not be listed" : template.IsSchemaTemplate && NamesDatabases(template) ? MatchedNoSchema : MatchedNoDatabase;
            else _unmappedTemplates.Remove(template.Name);
            foreach (var unit in units)
            {
                var key = DatabaseKey(unit.Server, unit.DatabaseName);
                if (!_templatesByDatabase.TryGetValue(key, out var here)) _templatesByDatabase[key] = here = [];
                here.Add((template.Name, unit.SchemaName ?? ""));
            }
        }
        finally
        {
            _quietEnumeration = false;
            _updateFailed = updateFailed;
        }
    }

    // The ownership rows and the catalog hold a name as PostgreSQL cut it.
    private string AsStored(string name) => _product.Platform == Platform.PostgreSQL ? PostgreSqlStoredNames.OfIdentifier(name) : name;

    internal IReadOnlyList<(string Schema, string Name)> TablesDeclaredElsewhere(Template template, WorkUnit unit)
    {
        var declared = new List<(string Schema, string Name)>();
        void Add(Template sibling, string iterationSchema, bool skipIterationTables)
        {
            foreach (var table in sibling.Tables.Concat(TablesLeftOut.GetValueOrDefault(sibling.Name) ?? []))
            {
                var schema = TableScope.SchemaOf(table);
                var perSchema = schema.Contains(SchemaDefaultResolver.SchemaNameToken);
                if (perSchema && (skipIterationTables || string.IsNullOrEmpty(iterationSchema))) continue;
                declared.Add((AsStored(schema.Replace(SchemaDefaultResolver.SchemaNameToken, iterationSchema)), AsStored(table.Name)));
            }
        }

        foreach (var (name, schema) in TemplatesIn(unit.Server, unit.DatabaseName).Where(e => e.Template != template.Name).Distinct())
            Add(_templatesByName[name], schema, skipIterationTables: false);
        foreach (var name in _unmappedTemplates.Keys.Where(n => n != template.Name && DeclaresTables(_templatesByName[n])))
        {
            _tablesKeptForUnmapped.Add(name);
            Add(_templatesByName[name], "", skipIterationTables: true);
        }
        // A schema template that no longer finds a schema still declares its tables there.
        foreach (var sibling in _templatesByName.Values.Where(t => t.Name != template.Name))
            foreach (var schema in SchemasReachedBy(template, unit))
                declared.AddRange(sibling.Tables.Concat(TablesLeftOut.GetValueOrDefault(sibling.Name) ?? []).Where(IsPerSchema)
                    .Select(t => (AsStored(TableScope.SchemaOf(t).Replace(SchemaDefaultResolver.SchemaNameToken, schema)), AsStored(t.Name))));
        // A table scope's left-out tables are this template's too: the deploy must neither change nor drop them.
        foreach (var table in TablesLeftOut.GetValueOrDefault(template.Name) ?? [])
            declared.Add((TableScope.SchemaOf(table).Replace(SchemaDefaultResolver.SchemaNameToken, unit.SchemaName ?? ""), table.Name));
        return declared.Distinct().ToList();
    }

    internal IReadOnlyList<(string Schema, string Name)> ViewsDeclaredElsewhere(Template template, WorkUnit unit)
    {
        // A template with no view runs no view step, so it keeps none for another template either.
        if (!DeclaresViews(template)) return [];
        var unmapped = _unmappedTemplates.Keys.Where(n => n != template.Name && DeclaresViews(_templatesByName[n])).ToList();
        _viewsKeptForUnmapped.UnionWith(unmapped);
        return TemplatesIn(unit.Server, unit.DatabaseName).Where(e => e.Template != template.Name).Concat(unmapped.Select(n => (Template: n, Schema: "")))
            .SelectMany(e => ViewsOf(_templatesByName[e.Template])
                .Where(v => e.Schema != "" || !v.Schema.Contains(SchemaDefaultResolver.SchemaNameToken))
                .Select(v => (AsStored(v.Schema.Replace(SchemaDefaultResolver.SchemaNameToken, e.Schema)), AsStored(v.Name))))
            .Distinct().ToList();
    }

    private static IEnumerable<(string Schema, string Name)> ViewsOf(Template template) =>
        template.MaterializedViews.Select(v => (v.Schema ?? "", v.Name)).Concat(template.IndexedViews.Select(v => (v.Schema ?? "", v.Name)));

    internal IReadOnlyList<(Template Template, string Schema)> TemplatesSharingTheDatabaseOf(Template template, WorkUnit unit) =>
        TemplatesIn(unit.Server, unit.DatabaseName).Where(e => e.Template != template.Name).Distinct().Select(e => (_templatesByName[e.Template], e.Schema)).ToList();

    internal IReadOnlyList<string> EventsDeclaredElsewhere(Template template, WorkUnit unit)
    {
        if (!DropsRemovedEvents) return [];
        var unmapped = _unmappedTemplates.Keys.Where(n => n != template.Name && _templatesByName[n].Events.Count > 0).ToList();
        _eventsKeptForUnmapped.UnionWith(unmapped);
        return TemplatesIn(unit.Server, unit.DatabaseName).Select(e => e.Template).Where(n => n != template.Name).Concat(unmapped)
            .Distinct().SelectMany(n => _templatesByName[n].Events).Select(e => e.Name).Distinct().ToList();
    }

    internal virtual List<WorkUnit> EnumerateWorkUnitsForTemplate(Template template, bool previewOnly = false)
    {
        var serverList = DetermineServerListForTemplate(template);
        var workUnits = new List<WorkUnit>();
        foreach (var server in serverList)
        {
            // False only when the template's failure setting says to stop.
            if (!EnumerateAndProvisionWorkUnitsForServer(template, server, workUnits, previewOnly))
                break;
        }
        return workUnits;
    }

    /// <summary>
    /// Returns the deduplicated server list a template runs against. SQL Server templates may
    /// override the default Primary-only behavior via <see cref="SqlServerTemplate.ServerToQuench"/>;
    /// PostgreSQL/MySQL templates always run against the primary server only.
    /// </summary>
    private List<string> DetermineServerListForTemplate(Template template)
    {
        if (_product.Platform != Platform.SqlServer)
            return new List<string> { _primaryServer };

        var serverToQuench = ServerToQuench.Primary;
        if (template is SqlServerTemplate sqlTemplate)
            serverToQuench = sqlTemplate.ServerToQuench;

        var list = new List<string>();
        if (serverToQuench is ServerToQuench.Primary or ServerToQuench.Both)
            list.Add(_primaryServer);
        if (serverToQuench is ServerToQuench.Secondary or ServerToQuench.Both)
            list.AddRange(_secondaryServers);
        return list.Distinct().ToList();
    }

    /// <summary>
    /// Runs <c>template.DatabaseIdentificationScript</c> on the given server, and for each returned
    /// database (a) opens a connection to enumerate schemas if the template is a schema template,
    /// (b) appends one or more work units to <paramref name="workUnits"/>. Failure routing:
    /// enumeration failure (server-level connection, identification script, schema-discovery script,
    /// server-level connection failures, bad <c>DatabaseIdentificationScript</c>, and per-DB
    /// schema-discovery failures are all classified as DB-level failures governed by
    /// <see cref="Template.ContinueOnDatabaseFailure"/>. When false, a failure sets
    /// <c>_updateFailed = true</c> and returns <c>false</c> — the caller breaks out of the
    /// server loop. When true, the failure is logged and <c>_updateFailed = true</c> is set,
    /// but enumeration continues to the next DB (for per-DB failures) or returns with
    /// whatever work units were already appended (for server-level failures). Returns
    /// <c>true</c> when enumeration completed for this server; <c>false</c> when a failure
    /// occurred and <c>ContinueOnDatabaseFailure</c> is false.</para>
    /// <para>
    /// DB-axis side-effect contract: when a <c>TemplateTargets</c> entry with
    /// <c>CreateIfMissing: true</c> references a missing database, this method invokes
    /// <see cref="SchemaProvisioner.EnsureDatabaseExists"/> against the admin connection
    /// (composed via <see cref="GetCommandForAdminDb"/>) BEFORE enqueueing any work units for
    /// that database. When <c>CreateIfMissing: false</c> and the database is missing, all
    /// work units targeting it are dropped from the queue and an info log line names the
    /// skipped database. The name reflects this dual responsibility (enumerate + provision).
    /// </para>
    /// </summary>
    private bool EnumerateAndProvisionWorkUnitsForServer(Template template, string server, List<WorkUnit> workUnits, bool previewOnly = false)
    {
        // TemplateTargets override: when an entry exists for this template, the matching
        // axis (Databases / Schemas) REPLACES the corresponding identification-script result. Each
        // axis decides independently — an entry may override one axis and leave the other to
        // discovery. The override is applied at this enumeration boundary so downstream dispatch /
        // checkpointing / per-iteration substitution treat override-sourced units identically to
        // discovery-sourced ones.
        _templateTargets.TryGetValue(template.Name, out var overrideEntry);
        var databasesOverride = overrideEntry is { Databases.Count: > 0 };
        var schemasOverride = overrideEntry is { Schemas.Count: > 0 };

        List<string> databases;
        string databaseSource;
        if (databasesOverride)
        {
            databases = new List<string>(overrideEntry!.Databases);
            databaseSource = $"TemplateTargets:{template.Name}:Databases";
            EnumerationProgress.Info(
                $"[{server}] Template '{template.Name}' Databases sourced from " +
                $"TemplateTargets ({databases.Count} entr{(databases.Count == 1 ? "y" : "ies")}); " +
                $"DatabaseIdentificationScript bypassed.");
        }
        else
        {
            EnumerationProgress.Info($"Locate Databases To Quench ({server})");
            try
            {
                using var command = GetCommandForIdentification(server, template);
                try
                {
                    command.CommandText = template.DatabaseIdentificationScript;
                    databases = new List<string>();
                    using var reader = command.ExecuteReader();
                    var blank = 0;
                    while (reader.Read())
                    {
                        var name = reader[0] is DBNull ? null : reader[0]?.ToString();
                        // A blank name would deploy into whatever database the connection lands in.
                        if (string.IsNullOrWhiteSpace(name)) { blank++; continue; }
                        databases.Add(name);
                    }
                    if (blank > 0)
                        EnumerationProgress.Warn($"DatabaseIdentificationScript for template '{template.Name}' on {server} returned {blank} blank database name{(blank == 1 ? "" : "s")}; skipped.");
                }
                finally
                {
                    command.Connection?.Close();
                    command.Connection?.Dispose();
                }
            }
            catch (Exception e)
            {
                // Database enumeration failure (unreachable host, bad DatabaseIdentificationScript).
                // Failure scope follows the template's type: schema templates honor
                // ContinueOnSchemaFailure, regular templates honor ContinueOnDatabaseFailure.
                // When the relevant continue flag is true, log + trip _updateFailed + return true so
                // the caller continues to the next server (no work units were added for this server).
                // Schema templates carry an additional "[Schema: <enumeration>]" tag so a user
                // grepping the logs for "[Schema:" — the per-iteration scope marker — also catches
                // enumeration-phase failures that prevented any iteration from running. Regular
                // templates keep the bare "[server]" shape (no schema dimension).
                var schemaTemplateTag = template.IsSchemaTemplate ? " [Schema: <enumeration>]" : "";
                EnumerationProgress.Error($"[{server}]{schemaTemplateTag} Database enumeration FAILED for template '{template.Name}': {e.Message}");
                EnumerationErrors.Error($"[{server}]{schemaTemplateTag} Database enumeration failed (template '{template.Name}'):\r\n{e}");
                _updateFailed = true;
                return !ShouldAbortOnFailure(template);
            }
            databaseSource = "DatabaseIdentificationScript";
        }

        var schemaOverrideSource = $"TemplateTargets:{template.Name}:Schemas";

        foreach (var db in databases)
        {
            // DB-axis provisioning + skip-missing pre-dispatch pass: when the DB came from a
            // TemplateTargets:<T>:Databases override, check whether the database exists on the
            // server BEFORE running schema discovery (which assumes the DB exists) or enqueueing
            // any work units. CreateIfMissing: true → provision via admin connection (idempotent);
            // CreateIfMissing: false → emit skip log; DO NOT add work units for this (server, db).
            // Discovery-sourced DBs bypass this entirely.
            bool wouldCreateThisDb = false;
            if (databasesOverride)
            {
                var gate = DatabaseAxisProvisioningGate(server, db, template, overrideEntry!, previewOnly);
                if (!gate.Proceed) continue;
                wouldCreateThisDb = gate.WouldCreate;
            }

            // A preview too: the database does not exist yet, so there is nothing to discover schemas in.
            if (template.IsSchemaTemplate && wouldCreateThisDb && !schemasOverride)
            {
                EnumerationProgress.Info($"[{server}].[{db}] {(previewOnly ? "" : "[WhatIf] ")}Schemas are discovered once the database exists; template '{template.Name}' would deploy to each.");
                workUnits.Add(new WorkUnit(server, db, template.Name, "")
                {
                    DatabaseSource = databaseSource,
                    SchemaSource = "SchemaIdentificationScript",
                    DatabaseFromOverride = databasesOverride,
                    ProvisionDatabaseIfMissing = true,
                    WouldCreateDatabase = true
                });
            }
            else if (template.IsSchemaTemplate)
            {
                List<string> schemas;
                string schemaSource;
                if (schemasOverride)
                {
                    schemas = new List<string>(overrideEntry!.Schemas);
                    schemaSource = schemaOverrideSource;
                }
                else
                {
                    try
                    {
                        schemas = DiscoverSchemas(server, db, template);
                    }
                    catch (Exception e)
                    {
                        // Per-DB schema-discovery failure inside a schema template (reserved-name
                        // guard, character-validation guard, bad SchemaIdentificationScript,
                        // connection failure to this DB). This is a SCHEMA-scope failure because
                        // it happened inside a schema template's processing — ContinueOnSchemaFailure
                        // governs whether to abort or continue to the next DB on this server.
                        // Tagged "[Schema: <enumeration>]" so the same grep that finds per-iteration
                        // log lines also catches enumeration failures that aborted before any
                        // tenant schema could be identified.
                        EnumerationProgress.Error($"[{server}].[{db}] [Schema: <enumeration>] Schema discovery FAILED for template '{template.Name}': {e.Message}");
                        EnumerationErrors.Error($"[{server}].[{db}] [Schema: <enumeration>] Schema discovery failed (template '{template.Name}'):\r\n{e}");
                        _updateFailed = true;
                        if (ShouldAbortOnFailure(template))
                            return false;
                        continue;
                    }
                    schemaSource = "SchemaIdentificationScript";
                }

                foreach (var schema in schemas)
                    workUnits.Add(new WorkUnit(server, db, template.Name, schema)
                    {
                        DatabaseSource = databaseSource,
                        SchemaSource = schemaSource,
                        // Carry the override origin + provisioning flag onto the unit so per-
                        // iteration deployment can branch on override-vs-discovery and on
                        // CreateIfMissing for the skip-missing path. ProvisionDatabaseIfMissing
                        // is informational at the unit level — the actual provisioning happened
                        // in DatabaseAxisProvisioningGate above; the flag surfaces in logs and
                        // tests to disambiguate override-driven units from discovery-sourced ones.
                        SchemaFromOverride = schemasOverride,
                        ProvisionSchemaIfMissing = schemasOverride && overrideEntry!.CreateIfMissing,
                        DatabaseFromOverride = databasesOverride,
                        ProvisionDatabaseIfMissing = databasesOverride && overrideEntry!.CreateIfMissing,
                        WouldCreateDatabase = wouldCreateThisDb
                    });
            }
            else
            {
                workUnits.Add(new WorkUnit(server, db, template.Name, "")
                {
                    DatabaseSource = databaseSource,
                    SchemaSource = "(regular template)",
                    DatabaseFromOverride = databasesOverride,
                    ProvisionDatabaseIfMissing = databasesOverride && overrideEntry!.CreateIfMissing,
                    WouldCreateDatabase = wouldCreateThisDb
                });
            }
        }

        return true;
    }

    /// <summary>
    /// Result of <see cref="DatabaseAxisProvisioningGate"/>: whether to proceed with
    /// enumerating work units for this (server, db) pair, and whether preview mode determined
    /// the database would be created on a real run.
    /// </summary>
    internal readonly record struct DbAxisGate(bool Proceed, bool WouldCreate);

    /// <summary>
    /// DB-axis provisioning gate. Called once per (server, db) pair when the DB came from a
    /// <c>TemplateTargets:&lt;T&gt;:Databases</c> override. Checks whether the database exists
    /// on <paramref name="server"/>; if missing, branches on <c>CreateIfMissing</c>:
    /// <list type="bullet">
    ///   <item><term>true</term><description>Provisions the DB via admin connection (idempotent)
    ///   unless <paramref name="previewOnly"/> is <c>true</c>, in which case logs "would create"
    ///   and proceeds without issuing any DDL.</description></item>
    ///   <item><term>false</term><description>Emits a skip log and returns <c>Proceed=false</c>
    ///   so the caller short-circuits without adding any work units for this DB.</description></item>
    /// </list>
    /// Returns <see cref="DbAxisGate.Proceed"/> = <c>true</c> when the caller should proceed
    /// with schema discovery / work-unit enqueueing; <c>false</c> when the DB is missing and
    /// skip-missing applies. <see cref="DbAxisGate.WouldCreate"/> is <c>true</c> only in
    /// preview mode when a missing-but-CreateIfMissing DB was identified without provisioning.
    /// <para>
    /// Internal+virtual so tests can override the entire decision flow without standing up a
    /// live admin connection. Production code uses the default implementation here, which
    /// composes the admin connection via <see cref="GetCommandForAdminDb"/> (which itself
    /// re-targets a <c>--ConnectionString</c> override through
    /// <see cref="ConnectionString.RetargetDatabase"/> when active) and delegates to
    /// <see cref="SchemaProvisioner.EnsureDatabaseExists"/>.
    /// </para>
    /// </summary>
    internal virtual DbAxisGate DatabaseAxisProvisioningGate(string server, string databaseName,
        Template template, TemplateTarget overrideEntry, bool previewOnly = false)
    {
        bool exists;
        try
        {
            exists = DatabaseExistsOnServer(server, databaseName);
        }
        catch (Exception e)
        {
            // Admin-connection failure here is a server-level failure (e.g., login denied to
            // master/postgres/information_schema). Surface a clear diagnostic and route through
            // the DB-failure path — the template's continue policy decides whether to abort.
            EnumerationProgress.Error(
                $"[{server}] Database existence check FAILED for '{databaseName}' (template '{template.Name}'): {e.Message}");
            EnumerationErrors.Error(
                $"[{server}] Database existence check failed for '{databaseName}' (template '{template.Name}'):\r\n{e}");
            _updateFailed = true;
            RecordDatabaseGateFailure(server, databaseName, template, "Database existence check failed", e.Message);
            return new DbAxisGate(false, false);
        }

        if (exists) return new DbAxisGate(true, false);

        if (overrideEntry.CreateIfMissing)
        {
            if (previewOnly)
            {
                EnumerationProgress.Info($"[{server}] Database '{databaseName}' does not exist — would be created (CreateIfMissing: true).");
                return new DbAxisGate(true, true);   // proceed for reporting; nothing provisioned
            }

            // Per-create log line surfaces from the provisioner (slice 3 / slice 4 contract:
            // ONE log line per create, branched by WhatIf inside the provisioner). The gate
            // owns ONLY the skip-missing and existence-check-failure logs — no pre-provision
            // chatter that would double-log every real CREATE DATABASE.
            try
            {
                ProvisionDatabaseViaAdminConnection(server, databaseName);
                _changeAudit.Record("database", databaseName, IsWhatIfOnly ? "wouldCreate" : "created", target: new ChangeTarget(server, databaseName));
            }
            catch (Exception ex)
            {
                // Catch-all is intentional. The most likely failure is a
                // TemplateTargetProvisioningException wrapping a CREATE DATABASE permission denial,
                // but admin-connection blips (login denied to master, transient network failure)
                // surface directly from GetCommandForAdminDb without going through the provisioner's
                // wrapper. Both shapes are "treat as continue-on-failure" events — consistent with
                // how the per-DB iteration loop handles failures under ContinueOnDatabaseFailure.
                // The underlying engine exception is preserved as ex (and as InnerException when
                // the wrapper applies).
                EnumerationProgress.Error(
                    $"[{server}] Database provisioning FAILED for '{databaseName}' (template '{template.Name}'): {ex.Message}");
                EnumerationErrors.Error(
                    $"[{server}] Database provisioning failed for '{databaseName}' (template '{template.Name}'):\r\n{ex}");
                _updateFailed = true;
                RecordDatabaseGateFailure(server, databaseName, template, "Database provisioning failed", ex.Message);
                return new DbAxisGate(false, false);
            }
            // #550: under WhatIf the database was only reported, so it does not exist for the unit to open.
            return new DbAxisGate(true, IsWhatIfOnly);
        }

        // Skip-missing on the DB axis. Mirror the schema-axis log shape so a grep for
        // "CreateIfMissing is false" catches both axes. The "[server]" prefix already names
        // the server identity, so the message body says "this database" rather than repeating
        // the server name.
        EnumerationProgress.Info(
            $"[{server}] Database '{databaseName}' does not exist and " +
            $"TemplateTargets CreateIfMissing is false — skipping all iterations for this server-database pair.");
        // No work unit is created for it, so the summary's target row is written here, or the skip leaves no trace there.
        if (!previewOnly)
            _targetResults.Add(new TargetResult($"[{server}].[{databaseName}]", server, databaseName, "", template.Name,
                TargetOutcome.Skipped, 0, $"TemplateTargets:{template.Name}:Databases"));
        return new DbAxisGate(false, false);
    }

    // #562: a database that could not be checked or created has no work unit, so it reached neither the summary's targets
    // and failures nor the console's failure manifest -- a PartialFailure with no failing target. Both are written here.
    private void RecordDatabaseGateFailure(string server, string databaseName, Template template, string what, string error)
    {
        var scope = $"[{server}].[{databaseName}]";
        _failureRecords.Add(new FailureRecord($"Template:{template.Name}", scope, error,
            new[] { $"{what} for '{databaseName}' (template '{template.Name}')" }, null));
        _targetResults.Add(new TargetResult(scope, server, databaseName, "", template.Name, TargetOutcome.Failed, 0,
            $"TemplateTargets:{template.Name}:Databases"));
    }

    /// <summary>
    /// Checks whether <paramref name="databaseName"/> exists on <paramref name="server"/> via an
    /// admin-database connection (per-engine: <c>master</c> / <c>postgres</c> /
    /// <c>information_schema</c>). Internal+virtual so tests can stub the existence answer
    /// without standing up a live connection. Production code routes through
    /// <see cref="GetCommandForAdminDb"/>, which uses
    /// <see cref="ConnectionString.RetargetDatabase"/> to compose the admin connection when a
    /// <c>--ConnectionString</c> override is active. PostgreSQL in particular
    /// REQUIRES the admin DB as the connection target — its <c>CREATE DATABASE</c> cannot run
    /// against a non-admin DB.
    /// </summary>
    internal virtual bool DatabaseExistsOnServer(string server, string databaseName)
    {
        using var command = GetCommandForAdminDb(server);  // targets the platform's init DB even with --ConnectionString override
        try
        {
            command.Parameters.Clear();
            command.CommandText = _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => "SELECT COUNT(*) FROM sys.databases WHERE name = @name",
                Platform.PostgreSQL => "SELECT COUNT(*) FROM pg_database WHERE datname = @name",
                Platform.MySQL => "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @name",
                _ => throw new ArgumentOutOfRangeException(nameof(databaseName))
            };
            var param = command.CreateParameter();
            param.ParameterName = "@name";
            param.Value = _product.Platform == Platform.PostgreSQL ? PostgreSqlStoredNames.Of(databaseName) : databaseName;
            param.DbType = DbType.String;
            command.Parameters.Add(param);
            var result = command.ExecuteScalar();
            command.Parameters.Clear();
            return ScalarToBool(result);
        }
        finally
        {
            command.Connection?.Close();
            command.Connection?.Dispose();
        }
    }

    /// <summary>
    /// Provisions <paramref name="databaseName"/> on <paramref name="server"/> via an
    /// admin-database connection. The admin DB is the engine's init DB (<c>master</c> /
    /// <c>postgres</c> / <c>information_schema</c>); <see cref="GetCommandForAdminDb"/> composes
    /// the connection via <see cref="ConnectionString.RetargetDatabase"/> when a
    /// <c>--ConnectionString</c> override is in effect so the admin DB is the connection target
    /// regardless of where the override pointed. The DDL itself is delegated to
    /// <see cref="SchemaProvisioner.EnsureDatabaseExists"/> so the per-engine quoting / escaping /
    /// IF-NOT-EXISTS gates stay testable in isolation. Internal+virtual so tests can override
    /// the provisioning step.
    /// </summary>
    internal virtual void ProvisionDatabaseViaAdminConnection(string server, string databaseName)
    {
        using var command = GetCommandForAdminDb(server);
        try
        {
            new SchemaProvisioner().EnsureDatabaseExists(command, databaseName, _product.Platform,
                IsWhatIfOnly, _progressLog.Info);
        }
        finally
        {
            command.Connection?.Close();
            command.Connection?.Dispose();
        }
    }

    /// <summary>
    /// Opens a per-DB connection and runs <see cref="SchemaDiscovery.Discover"/>. Factored out so
    /// tests can override schema discovery without standing up a live connection.
    /// </summary>
    internal virtual List<string> DiscoverSchemas(string server, string databaseName, Template template)
    {
        using var dbCommand = GetCommandForDatabase(server, databaseName);
        try
        {
            return SchemaDiscovery.Discover(dbCommand, template);
        }
        finally
        {
            dbCommand.Connection?.Close();
            dbCommand.Connection?.Dispose();
        }
    }

    /// <summary>
    /// Opens a command against a specific database on a server (vs. the platform-default init DB
    /// used by <see cref="GetCommand"/>). Used by schema discovery, which needs to query schemas
    /// in the actual target DB. Test override pattern same as <see cref="GetCommand"/>.
    /// </summary>
    internal virtual IDbCommand GetCommandForDatabase(string server, string databaseName)
    {
        var connectionStringOverride = ConnectionStringOverrideFor(server);
        var connectionString = !string.IsNullOrEmpty(connectionStringOverride)
            ? ConnectionString.RetargetDatabase(connectionStringOverride, databaseName, _product.Platform)
            : TargetConnectionString.Build(_product.Platform, server, databaseName, _config);
        return OpenCommand(server, connectionString, $" [Database: {databaseName}]");
    }

    /// <summary>
    /// Dispatches the enumerated work units through <see cref="WorkUnitDispatcher"/>. Each work
    /// unit's callback constructs a fresh <see cref="DatabaseQuench"/> and invokes
    /// <see cref="DatabaseQuench.Execute"/>; if <see cref="DatabaseQuench.QuenchSuccessful"/> is
    /// false, the callback throws to engage the dispatcher's failure path.
    /// <para>The dispatcher's <c>continueOnFailure</c> mode follows the template's scope-aware
    /// policy: a schema template honors <see cref="Template.ContinueOnSchemaFailure"/>, a
    /// regular template honors <see cref="Template.ContinueOnDatabaseFailure"/>. If the
    /// dispatcher surfaces an <see cref="AggregateException"/>, <c>_updateFailed</c> is set
    /// to true so the exit-code path engages regardless of which mode was active. Per-policy
    /// routing (abort vs continue at the product level) is decided downstream in
    /// <see cref="QuenchTemplate"/> via <see cref="ShouldAbortOnFailure"/>.</para>
    /// <para>Internal+virtual so tests can intercept the dispatch step.</para>
    /// </summary>
    internal virtual void DispatchWorkUnits(Template template, List<WorkUnit> workUnits, bool suppressKindling)
    {
        LogWorkUnitSources(workUnits);

        var allowParallel = new Dictionary<string, bool> { [template.Name] = template.AllowParallel };
        var dispatcher = new WorkUnitDispatcher(workUnits, _maxThreads, allowParallel,
            unit => RunOneWorkUnit(unit, template, suppressKindling),
            continueOnFailure: !ShouldAbortOnFailure(template));
        try
        {
            dispatcher.Run();
        }
        catch (AggregateException ae)
        {
            // AggregateException surfaces from both continue mode (all units attempted, some failed)
            // and abort mode (in-flight drained, remaining skipped). In both cases, trip _updateFailed
            // so QuenchTemplate can apply the correct exit / continue routing.
            _updateFailed = true;
            _progressLog.Error($"Template '{template.Name}' had {ae.InnerExceptions.Count} failed work unit(s)");
        }
    }

    /// <summary>
    /// Source disclosure: which axis of each work unit came from the discovery script and which from a
    /// <c>TemplateTargets</c> override.
    /// <para>This used to emit one line per unit. At the scale TemplateTargets exists for -- a
    /// thousand tenants across three templates -- that is ~3000 lines of audit trail in a progress
    /// stream, which raises the noise floor for exactly the use case the feature targets. The per-unit
    /// disclosure now lives in the deployment summary report (<c>TargetSummary.DatabaseSource</c> /
    /// <c>SchemaSource</c>), which already keeps one row per unit and is the right surface for audit
    /// data. The log keeps the coarse question -- "did an override participate in this run at all?" --
    /// answerable at a glance.</para>
    /// <para>The rollup does NOT flatten the interesting case. When units within one template disagree
    /// about their sources, the deviating ones are named individually: "999 from the script and 1 from
    /// an override" is precisely what a summary must not hide behind a count.</para>
    /// <para>Factored out of <see cref="DispatchWorkUnits"/> so the format stays testable without
    /// spinning up the dispatcher.</para>
    /// </summary>
    internal void LogWorkUnitSources(IReadOnlyList<WorkUnit> workUnits)
    {
        if (workUnits.Count == 0) return;

        foreach (var group in workUnits.GroupBy(u => u.TemplateName))
        {
            var units = group.ToList();
            var pairs = units
                .Select(u => (u.DatabaseSource, u.SchemaSource))
                .Distinct()
                .ToList();

            if (pairs.Count == 1)
            {
                _progressLog.Info(
                    $"Template '{group.Key}': {units.Count} unit{(units.Count == 1 ? "" : "s")} — " +
                    $"db: {pairs[0].DatabaseSource}; schema: {pairs[0].SchemaSource}");
                continue;
            }

            // Mixed sources within one template. Report the majority pair as the baseline and name every
            // unit that departs from it, so a single overridden tenant among a thousand is visible rather
            // than averaged away.
            var baseline = units
                .GroupBy(u => (u.DatabaseSource, u.SchemaSource))
                .OrderByDescending(g => g.Count())
                .First().Key;
            var deviating = units
                .Where(u => u.DatabaseSource != baseline.DatabaseSource || u.SchemaSource != baseline.SchemaSource)
                .ToList();

            _progressLog.Info(
                $"Template '{group.Key}': {units.Count} units — " +
                $"db: {baseline.DatabaseSource}; schema: {baseline.SchemaSource} " +
                $"({deviating.Count} from a different source, named below)");
            foreach (var unit in deviating)
                _progressLog.Info(
                    $"  [{unit.Server}].[{unit.DatabaseName}]" +
                    $"{(string.IsNullOrEmpty(unit.SchemaName) ? "" : $" [Schema: {unit.SchemaName}]")} " +
                    $"— db: {unit.DatabaseSource}; schema: {unit.SchemaSource}");
        }
    }

    /// <summary>
    /// The dispatcher callback: build a <see cref="DatabaseQuench"/> for the work unit and run it.
    /// Throws on failure so the dispatcher's failure path (continue or abort, per
    /// <see cref="Template.ContinueOnSchemaFailure"/>) is engaged.
    /// </summary>
    private void RunOneWorkUnit(WorkUnit unit, Template template, bool suppressKindling)
    {
        // #550: a database WhatIf would create does not exist, so there is nothing to open or compare. Every object in the
        // template would be created in it, which is the preview; the unit succeeds, as the real run would.
        if (IsWhatIfOnly && unit.WouldCreateDatabase)
        {
            // The same scope a deploying unit reports (DatabaseQuench.LogPrefix), so a target has one name in the summary.
            var scope = $"[{unit.Server}].[{unit.DatabaseName}]" + (string.IsNullOrEmpty(unit.SchemaName) ? "" : $" [Schema: {unit.SchemaName}]");
            _progressLog.Info($"{scope} [WhatIf] Would deploy template '{template.Name}' into the new, empty database '{unit.DatabaseName}': every object it declares would be created.");
            _targetResults.Add(new TargetResult(scope, unit.Server, unit.DatabaseName, unit.SchemaName ?? "", unit.TemplateName,
                TargetOutcome.Success, 0, unit.DatabaseSource, unit.SchemaSource));
            return;
        }

        var dropRemovedTables = PackageSettings.Resolve(_config, SettingsKeys.DropTablesRemovedFromProduct, _product, template);
        var dropRemovedColumns = PackageSettings.Resolve(_config, SettingsKeys.DropColumnsRemovedFromProduct, _product, template);
        var dropRemovedForeignKeys = PackageSettings.Resolve(_config, SettingsKeys.DropForeignKeysRemovedFromProduct, _product, template);
        var dropRemovedCheckConstraints = PackageSettings.Resolve(_config, SettingsKeys.DropCheckConstraintsRemovedFromProduct, _product, template);
        var dropRemovedExcludeConstraints = PackageSettings.Resolve(_config, SettingsKeys.DropExcludeConstraintsRemovedFromProduct, _product, template);
        var dropRemovedStatistics = PackageSettings.Resolve(_config, SettingsKeys.DropStatisticsRemovedFromProduct, _product, template);
        var dropRemovedIndexes = PackageSettings.Resolve(_config, SettingsKeys.DropIndexesRemovedFromProduct, _product, template);
        var dropRemovedViews = PackageSettings.Resolve(_config, SettingsKeys.DropViewsRemovedFromProduct, _product, template);
        // Environment tier only. The table tier lives on MariaDbTable and is resolved inside the proc,
        // because putting it on the shared Table type would publish a MariaDB-only setting into the
        // SQL Server, PostgreSQL and MySQL schemas -- the exact leak MariaDbTable exists to prevent.
        // Default FALSE, unlike every sibling above: a package that cannot declare its periods must not
        // have them dropped for not declaring them.
        var dropRemovedPeriods = ConfigBool(_config, SettingsKeys.DropPeriodsRemovedFromProduct) ?? false;
        var dropUnknownIndexes = PackageSettings.Resolve(_config, SettingsKeys.DropUnknownIndexes, _product, template);
        // No-drop protection tier (#270 Slice E): a protected environment never drops an object BY
        // ABSENCE. Force every Drop…RemovedFromProduct lever (and DropUnknownIndexes) false so the
        // by-absence passes are suppressed; the procs still record what they skipped for the manifest.
        // Transient/for-change drop-then-recreate is gated by change detection, not these flags, so it
        // is unaffected (verified across all three engines).
        if (_protectedMode)
        {
            dropRemovedTables = dropRemovedColumns = dropRemovedForeignKeys = dropRemovedCheckConstraints = false;
            dropRemovedExcludeConstraints = dropRemovedStatistics = dropRemovedIndexes = dropRemovedViews = false;
            dropUnknownIndexes = false;
            dropRemovedPeriods = false;
        }
        // The three UPPER tiers, collapsed here to one whole policy. The table tier is deliberately not
        // resolved here: it lives in the parsed working set inside the database, alongside the sentinel
        // that says whether the table declared a policy at all, so the proc picks between this policy and
        // the table's own — whole, never field by field.
        var rebuildPolicy = PolicyCascade.ResolveCascadedPolicy(
            PolicyCascade.ReadEnvRebuildPolicy(_config), _product.RebuildPolicy, template.RebuildPolicy, table: null);
        var quench = new DatabaseQuench(_product, template, new DatabaseQuenchOptions
        {
            Server = unit.Server,
            Port = PortFor(unit.Server),
            DatabaseName = unit.DatabaseName,
            SchemaName = unit.SchemaName,
            SuppressKindling = suppressKindling,
            WhatIf = IsWhatIfOnly,
            Drift = _drift,
            TableScoped = _tableScope.IsScoped,
            DriftInTransaction = _drift && _driftTier == 1,
            DriftHelperDatabase = _drift && _driftTier == 2 ? _config[SettingsKeys.DriftHelperDatabase] : null,
            RunScriptsTwice = _runScriptsTwice,
            UpdateTables = _updateTables && template.Tables.Count > 0,
            WarnTablesKeptWithoutTableStep = _updateTables && template.Tables.Count == 0 && dropRemovedTables && !_drift && !_tableScope.IsScoped,
            PackageTables = _packageTables,
            PackageTemplates = _packageTemplates,
            DataFix = suppressKindling && !_updateTables,
            DeliverData = _deliverData,
            TrackRunOnceMigrations = _trackRunOnceMigrations,
            // A patch carries only some of the product's migrations, so pruning by absence would erase the rest's history.
            PruneObsoleteMigrationTracking = PackageSettings.Resolve(_config, SettingsKeys.PruneObsoleteMigrationTracking, _product, template),
            ForceReKindle = _forceReKindle,
            Destructive = _destructive,
            Drops = new DropPolicy(dropRemovedTables, dropRemovedColumns, dropRemovedForeignKeys, dropRemovedCheckConstraints,
                dropRemovedExcludeConstraints, dropRemovedStatistics, dropRemovedIndexes, dropUnknownIndexes, dropRemovedViews),
        }, _checkpointing)
        {
            // Carry the override-origin signals through so EnsureSchemaExists can branch on
            // TemplateTargets-driven provisioning + skip-missing. Defaults preserve existing
            // behavior for discovery-sourced units.
            SchemaFromOverride = unit.SchemaFromOverride,
            Timeouts = _timeouts,
            Contention = _contention,
            ProvisionSchemaIfMissing = unit.ProvisionSchemaIfMissing,
            RunTiming = _runTiming,
            MigrationScripts = _migrationScripts,
            WhatIf = _whatIf,
            DriftCapture = _drift ? _driftCapture : null,
            ChangeAudit = _changeAudit,
            ReadsChangeAudit = _updateTables,
            CaptureWouldDrop = _protectedMode,
            TablesDeclaredElsewhere = TablesDeclaredElsewhere(template, unit),
            ViewsDeclaredElsewhere = ViewsDeclaredElsewhere(template, unit),
            EventsDeclaredElsewhere = EventsDeclaredElsewhere(template, unit),
            DeclaredByUnmatchedOnly = _updateTables && !_drift ? DeclaredByUnmatchedOnly(template, unit) : [],
            FoundForUnmatched = FoundForUnmatched,
            TemplatesSharingTheDatabase = TemplatesSharingTheDatabaseOf(template, unit),
            DropSettingOf = (t, setting) => !_protectedMode && (setting == SettingsKeys.PreventDrop || (setting == SettingsKeys.DropPeriodsRemovedFromProduct
                ? ConfigBool(_config, setting) ?? false
                : PackageSettings.Resolve(_config, setting, _product, t))),
            CascadedRebuildPolicy = rebuildPolicy,
            DropPeriodsRemovedFromProduct = dropRemovedPeriods,
            DropSchemaBoundDependents = PackageSettings.Resolve(_config, SettingsKeys.DropSchemaBoundDependents, _product, template),
            DropRemovedEvents = DropsRemovedEvents,
            DeploymentRecord = _deploymentRecord,
            ServerFacts = command => ServerFactsFor(unit.Server, command)
        };
        var workUnitStopwatch = Stopwatch.StartNew();
        // A tier-1 drift check's uncommitted kindle holds locks on the helpers every other unit of the database needs.
        // A tier-2 check replaces the helper database's state with each target's, so units sharing it take turns.
        if (_drift && _driftTier is 1 or 2)
        {
            var lockDatabase = _driftTier == 1 ? unit.DatabaseName : _config[SettingsKeys.DriftHelperDatabase];
            lock (DriftDatabaseLocks.GetOrAdd($"{unit.Server}\u0001{lockDatabase}".ToLowerInvariant(), _ => new object()))
                quench.Execute();
        }
        else
            quench.Execute();
        workUnitStopwatch.Stop();
        _targetResults.Add(new TargetResult(
            quench.LogPrefix, unit.Server, unit.DatabaseName, unit.SchemaName ?? "", unit.TemplateName,
            TargetResult.DeriveOutcome(quench.QuenchSuccessful, quench.WasSkipped, quench.EndedIncomplete), workUnitStopwatch.ElapsedMilliseconds,
            // Source disclosure rides the record that already has one row per work unit, so the report
            // carries the audit trail the progress log used to repeat per unit.
            unit.DatabaseSource, unit.SchemaSource, quench.ConnectedAs,
            Engine: quench.Engine));
        if (!quench.QuenchSuccessful)
        {
            if (quench.LastFailure != null) _failureRecords.Add(quench.LastFailure);
            // Throw so the dispatcher records this failure. In continue mode the dispatcher
            // proceeds to the next unit; in abort mode it drains in-flight units and stops.
            var schemaSuffix = string.IsNullOrEmpty(unit.SchemaName) ? "" : $" [Schema: {unit.SchemaName}]";
            throw new Exception($"Work unit failed: {unit.Server}.{unit.DatabaseName}{schemaSuffix} (template {unit.TemplateName})");
        }
    }

    internal void QuenchProductScriptList(IDbCommand destCmd, List<SqlScript> scriptList, string server, bool isBefore)
    {
        var initDb = GetInitDatabase(_product.Platform);
        var serverMsg = string.IsNullOrWhiteSpace(server) ? "" : $"[{server}].";
        var slot = isBefore ? "Before" : "After";
        var failingBatchIndexes = new Dictionary<SqlScript, int>();
        var openTransaction = new OpenTransaction(_product.Platform);
        void WarnOf(IReadOnlyList<string> warnings) { foreach (var warning in warnings) _progressLog.Warn($"{serverMsg}[{initDb}]    {warning}"); }

        foreach (var script in scriptList)
        {
            if (IsWhatIfOnly)
            {
                // The deploy refuses this script and fails; left not done, it is reported below as the deploy reports it.
                try { if (!IsDrift) WarnOf(DataScript.Check(destCmd, _product.Platform, script.LogPath, script.Batches, preview: true)); }
                catch (DataException ex) { script.Error = ex; continue; }
                catch (InvalidOperationException ex) { script.Error = ex; continue; }
                _progressLog.Info($"{serverMsg}[{initDb}]    Would Quench {script.LogPath}");
                _whatIf.Record(WhatIfCategory.Apply, $"{serverMsg}[{initDb}]", MakeScriptPathRelative(script.LogPath, Path.GetDirectoryName(_product.FilePath) ?? ""));
                script.HasBeenQuenched = true;
                continue;
            }

            _progressLog.Info($"{serverMsg}[{initDb}]    Quenching {script.LogPath}");
            var needDBReset = false;
            var refused = false;
            var currentBatchIndex = -1;
            try
            {
                script.CheckForUnresolvedTokens(initDb, serverMsg, _progressLog.Warn);
                WarnOf(DataScript.Check(destCmd, _product.Platform, script.LogPath, script.Batches));
                for (var i = 0; i < (_runScriptsTwice ? 2 : 1); i++)
                {
                    for (var batchIndex = 0; batchIndex < script.Batches.Count; batchIndex++)
                    {
                        currentBatchIndex = batchIndex;
                        var batch = DataScript.BatchFor(destCmd, _product.Platform, script.Batches[batchIndex]);
                        needDBReset = needDBReset || ScriptDatabaseSwitch.MayChangeDatabase(batch, _product.Platform);
                        // A new session is in the connection string's database; product scripts take no deploy lock.
                        if (ScriptStatement.Execute(destCmd, batch, w => _progressLog.Warn($"{serverMsg}[{initDb}]    {script.LogPath}: {w}")))
                        {
                            RenewLockTimeout(destCmd);
                            ResetDb(destCmd);
                        }
                    }
                }

                script.HasBeenQuenched = true;
                script.Error = null;
                openTransaction.AfterApplied(destCmd, script);
                _migrationScripts.Record(server, "", "", "", slot, MakeScriptPathRelative(script.LogPath, Path.GetDirectoryName(_product.FilePath) ?? ""));
            }
            // As in a template's script folders: the script says it does not apply, and is recorded as done.
            catch (DbException ex) when (SentinelClassifier.IsShouldNotApply(ex))
            {
                script.HasBeenQuenched = true;
                script.Error = null;
                script.Outcome = ScriptOutcome.Skipped;
                DataScript.EndFailed(destCmd, _product.Platform, script.Batches);
                _progressLog.Info($"{serverMsg}[{initDb}]    Skipped (ShouldNotApply): {script.LogPath}");
                _migrationScripts.Record(server, "", "", "", slot, MakeScriptPathRelative(script.LogPath, Path.GetDirectoryName(_product.FilePath) ?? ""), "Skipped");
                refused = openTransaction.AfterStopped(destCmd, script, skipped: true, l => _progressLog.Info($"{serverMsg}[{initDb}]{l}"));
            }
            catch (Exception ex)
            {
                script.Error = ex;
                // Stopping a MySQL script at the limit opens the connection afresh, in the connection string's database.
                if (ex is ScriptTimeoutException)
                {
                    needDBReset = true;
                    RenewLockTimeout(destCmd);
                }
                else DataScript.EndFailed(destCmd, _product.Platform, script.Batches);
                refused = openTransaction.AfterStopped(destCmd, script, skipped: false, l => _progressLog.Info($"{serverMsg}[{initDb}]{l}"));
                // currentBatchIndex is the batch that was executing when the exception was thrown;
                // -1 (never entered the batch loop, e.g. token-check threw first) falls back to the last batch.
                failingBatchIndexes[script] = currentBatchIndex >= 0 ? currentBatchIndex : script.Batches.Count - 1;
            }
            finally
            {
                if (needDBReset) ResetDb(destCmd);
            }
            if (refused) break;
        }

        // The scripts after the one that failed in it did not run; without an error of their own they are not reported.
        SqlScript culprit = null;
        if (openTransaction.IsLeftOpen(destCmd)) culprit = openTransaction.Refuse(destCmd);

        if (scriptList.Any(x => !x.HasBeenQuenched))
        {
            var directory = ResolveArtifactDirectory();

            foreach (var sqlScript in scriptList.Where(s => !s.HasBeenQuenched && (culprit == null || s.Error != null)))
            {
                // A mid-script server drop (restart/crash/OOM) lands in sqlScript.Error as a raw
                // provider disconnect. Lead with the purpose-built message naming THIS server (the
                // per-server product-script loop covers secondaries too); keep the full stack in the
                // error log. Otherwise surface the raw error as before.
                var connectionLost = ConnectionLostClassifier.IsConnectionLost(sqlScript.Error);
                // A timeout names the setting that set it, as a template script's does; the driver's text goes to the error log.
                var timeoutKind = sqlScript.Error == null ? null
                    : DeadlockClassifier.IsLockTimeout(sqlScript.Error) ? "lockTimeout"
                    : DeadlockClassifier.IsCommandTimeout(sqlScript.Error) ? "commandTimeout" : null;
                var scriptError = connectionLost
                    ? ConnectionLostMessage.Build(server, isBefore ? "BeforeScripts" : "AfterScripts")
                    : timeoutKind != null ? ScriptTimeoutMessage(timeoutKind)
                    : sqlScript.Error?.Message ?? $"Unable to quench '{sqlScript.LogPath}'";

                if (connectionLost)
                {
                    _progressLog.Error($"{serverMsg}[{initDb}] {scriptError}");
                    _errorLog.Error($"{serverMsg}[{initDb}] Lost connection quenching '{sqlScript.LogPath}'", sqlScript.Error);
                }
                else
                {
                    // The message for the reader; the type and stack trace for the error log.
                    _progressLog.Error($"{serverMsg}[{initDb}] Unable to quench '{sqlScript.LogPath}': {scriptError}");
                    _errorLog.Error($"{serverMsg}[{initDb}] Unable to quench '{sqlScript.LogPath}'", sqlScript.Error);
                }

                string artifactPath = null;
                try
                {
                    var header = $"Failed: {serverMsg}[{initDb}] [{sqlScript.LogPath}] — {sqlScript.Error?.Message}";
                    var fileName = GetProductDebugFileName($"Failed {Path.GetFileNameWithoutExtension(sqlScript.Name)}", server);
                    var failingBatchIndex = failingBatchIndexes.GetValueOrDefault(sqlScript, sqlScript.Batches.Count - 1);
                    if (DebugSql.Enabled)
                    {
                        artifactPath = ResolvedSqlArtifactWriter.WriteFailureArtifact(directory,
                            ResolvedSqlArtifactWriter.OwnerLine(_product.Name, server, initDb, ""), header, sqlScript.Batches,
                            failingBatchIndex, fileName);
                        _progressLog.Error($"{serverMsg}[{initDb}]    Resolved SQL written to: {artifactPath}");
                    }
                    else
                        _progressLog.Error($"{serverMsg}[{initDb}]    {DebugSql.HowToGetIt(directory)}");
                }
                catch (Exception artifactEx)
                {
                    // Degrade gracefully: the original script error is already logged above; losing the
                    // artifact must not mask it.
                    _progressLog.Error($"{serverMsg}[{initDb}]    Could not write resolved-SQL artifact for '{sqlScript.LogPath}': {artifactEx.Message}");
                }

                // Server-scope failure capture (Before/After product scripts) → end-of-run roll-up.
                _failureRecords.Add(new FailureRecord(
                    isBefore ? "BeforeScripts" : "AfterScripts", $"[{server}]",
                    scriptError,
                    new[] { $"Unable to quench '{MakeScriptPathRelative(sqlScript.LogPath, Path.GetDirectoryName(_product.FilePath) ?? "")}'" }, artifactPath,
                    timeoutKind ?? "other"));
            }

            throw new RunFailedException($"{serverMsg}[{initDb}] Unable to quench one or more scripts");
        }
    }

    // A new session has the server's lock wait, not Target:LockTimeoutSeconds.
    private void RenewLockTimeout(IDbCommand command)
    {
        try
        {
            if (command.Connection is { State: ConnectionState.Open } connection) _timeouts.ApplyLockTimeout(connection, _product.Platform);
        }
        catch (DbException e)
        {
            _progressLog.Warn($"Could not set Target:LockTimeoutSeconds on the new session ({e.Message}); the server's lock wait applies to the scripts after it.");
        }
    }

    private string ScriptTimeoutMessage(string kind) => kind == "commandTimeout"
        ? $"stopped a command that ran longer than {_timeouts.CommandTimeoutSeconds} s (Target:CommandTimeoutSeconds). Raise the setting (0 = no limit) and run again."
        : $"gave up waiting for a lock{(_timeouts.LockTimeoutSeconds is { } seconds ? $" after {seconds} s (Target:LockTimeoutSeconds)" : "")}. "
          + "Another session holds a lock on what the script changes; run again when it is free.";

    /// <summary>
    /// Config resolution for the product-level resolved-SQL artifact surface (#327 S4.3), mirroring
    /// <c>DatabaseQuench.ResolveArtifactDirectory</c>.
    /// ProductQuench cannot call those (internal to DatabaseQuench, a different class) so it resolves
    /// config itself. Product-scoped only: template tokens don't apply to product-level Before/After scripts.
    /// </summary>
    private string ResolveArtifactDirectory()
    {
        var configured = _config[SettingsKeys.ArtifactPath];
        return string.IsNullOrWhiteSpace(configured) ? Directory.GetCurrentDirectory() : configured;
    }

    /// <summary>
    /// Debug filename for a product-level script failure artifact. There is no database/schema scope
    /// at this level (product Before/After scripts run before/around per-database template work), so
    /// the product name + server stand in for the scope DatabaseQuench.GetDebugFileName uses.
    /// </summary>
    private string GetProductDebugFileName(string label, string server) => ProductDebugFileName(label, server, _product.Name);

    internal static string ProductDebugFileName(string label, string server, string productName)
    {
        var serverSuffix = string.IsNullOrEmpty(server) ? "" : $" {FileNameEncoder.Encode(server)}";
        return $"SchemaQuench - {label}{serverSuffix} {FileNameEncoder.Encode(productName)}.sql";
    }

    private void ResetDb(IDbCommand destCmd)
    {
        try
        {
            var initDb = GetInitDatabase(_product.Platform);
            destCmd.CommandText = _product.Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"USE [{initDb}]",
                Platform.PostgreSQL => initDb, // PostgreSQL uses ChangeDatabase
                Platform.MySQL => $"USE `{initDb}`",
                _ => throw new ArgumentOutOfRangeException()
            };

            if (_product.Platform == Platform.PostgreSQL)
                destCmd.Connection.ChangeDatabase(initDb);
            else
                destCmd.ExecuteNonQuery();
        }
        catch
        {
            // ignore error resetting db
        }
    }
}
