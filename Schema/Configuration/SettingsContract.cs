// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Configuration;

/// <summary>Which tool a settings key belongs to.</summary>
public enum SettingsTool
{
    SchemaQuench,
    SchemaTongs,
    DataTongs,
    SchemaShears
}

/// <summary>
/// The enumerable shape of each tool's settings surface, and the runtime check that consumes it.
/// <para>A mistyped configuration key is silently inert: <c>Target:Sever</c> binds nothing and the run
/// proceeds as though the setting were absent. That is the same defect 2.4.0 fixed on the command line
/// with <c>CommandLineParser.RefuseUnrecognizedArguments</c> — a switch that goes unread is worse than
/// one that errors — arriving through a different door, so it gets the same treatment: know the
/// accepted set, warn on anything outside it.</para>
/// </summary>
public static class SettingsContract
{
    /// <summary>
    /// Sections whose children are user-defined values rather than settings. Anything beneath one of
    /// these is data the operator chose to supply (a token name, a driver connection property, a
    /// per-template target override), so it can never be "unrecognised".
    /// </summary>
    private static readonly string[] OpenSections =
    [
        SettingsKeys.ScriptTokens,
        SettingsKeys.Target.ConnectionProperties,
        SettingsKeys.Source.ConnectionProperties,
        SettingsKeys.Target.TemplateTargets,
        SettingsKeys.FolderMapping,
        SettingsKeys.LogHygiene
    ];

    /// <summary>
    /// Keys bound positionally from a JSON array (<c>Target:Templates:0</c>, <c>:1</c>, …). The prefix
    /// is the setting; the numeric children are elements, not members.
    /// </summary>
    private static readonly string[] ArrayPrefixes =
    [
        SettingsKeys.Target.Templates,
        SettingsKeys.Target.Databases,
        SettingsKeys.Target.Schemas,
        SettingsKeys.Target.Tables,
        SettingsKeys.Target.SecondaryServers,
        SettingsKeys.TablesToExtract,
        SettingsKeys.AcceptDestructive
    ];

    private static readonly Dictionary<SettingsTool, HashSet<string>> ToolKeys = new()
    {
        [SettingsTool.SchemaQuench] = new(BaseTargetKeys().Concat(
        [
            SettingsKeys.SchemaPackagePath, SettingsKeys.MaxThreads, SettingsKeys.WhatIfOnly,
            SettingsKeys.RunScriptsTwice, SettingsKeys.DropTablesRemovedFromProduct,
            SettingsKeys.DropUnknownIndexes, SettingsKeys.DropColumnsRemovedFromProduct,
            SettingsKeys.DropForeignKeysRemovedFromProduct, SettingsKeys.DropCheckConstraintsRemovedFromProduct,
            SettingsKeys.DropExcludeConstraintsRemovedFromProduct, SettingsKeys.DropStatisticsRemovedFromProduct,
            SettingsKeys.DropIndexesRemovedFromProduct, SettingsKeys.DropViewsRemovedFromProduct, SettingsKeys.DropPeriodsRemovedFromProduct,
            SettingsKeys.DropEventsRemovedFromProduct, SettingsKeys.DropSchemaBoundDependents,
            SettingsKeys.RebuildPolicyMode, SettingsKeys.RebuildPolicyThreshold,
            SettingsKeys.RebuildPolicyOnOrderMismatch, SettingsKeys.SystemVersioningAlterHistory,
            SettingsKeys.OnlineApply, SettingsKeys.OnlineApplyMaxDuration,
            SettingsKeys.PreventDrop, SettingsKeys.UpdateTables, SettingsKeys.SkipUnchangedObjects,
            SettingsKeys.CommandTimeoutSeconds, SettingsKeys.LockTimeoutSeconds, SettingsKeys.ContentionRetryAttempts,
            SettingsKeys.DestructiveChangePolicy, SettingsKeys.AcceptDestructive, SettingsKeys.DriftHelperDatabase, SettingsKeys.Target.Tables,
            SettingsKeys.KindleTheForge, SettingsKeys.ForceReKindle, SettingsKeys.CheckpointDirectory,
            SettingsKeys.DeliverData, SettingsKeys.VerboseLogging, SettingsKeys.FailureContextLines,
            SettingsKeys.BottleneckThresholdMs, SettingsKeys.TrackRunOnceMigrations,
            SettingsKeys.PruneObsoleteMigrationTracking,
            SettingsKeys.ArtifactPath, SettingsKeys.ScrubArtifacts, SettingsKeys.WriteDebugSql, SettingsKeys.ScriptTokens,
            SettingsKeys.LogHygiene, SettingsKeys.ExitNonZeroOnWarning, SettingsKeys.ExitZeroOnDowngrade, SettingsKeys.LogFormat,
            SettingsKeys.DeploymentHistory, SettingsKeys.DeploymentHistoryRetentionDays
        ]).Concat(SettingsKeys.Run.All), StringComparer.OrdinalIgnoreCase),

        [SettingsTool.SchemaTongs] = new(BaseSourceKeys().Concat(ShouldCastKeys(SettingsTool.SchemaTongs)).Concat(
        [
            SettingsKeys.ProductKeys.Name, SettingsKeys.ProductKeys.Path,
            SettingsKeys.ProductKeys.CheckConstraintStyle,
            SettingsKeys.ProductKeys.ObjectOrder, SettingsKeys.ProductKeys.PreserveExistingOrder,
            SettingsKeys.TemplateKeys.Name, SettingsKeys.TemplateKeys.SchemaIdentificationScript,
            SettingsKeys.OrphanHandling.Mode, SettingsKeys.FolderMapping, SettingsKeys.LogHygiene,
            SettingsKeys.ExitNonZeroOnWarning, SettingsKeys.LogFormat
        ]), StringComparer.OrdinalIgnoreCase),

        [SettingsTool.DataTongs] = new(BaseSourceKeys().Concat(ShouldCastKeys(SettingsTool.DataTongs)).Concat(
        [
            SettingsKeys.ContentPath, SettingsKeys.ScriptPath, SettingsKeys.TemplatePath,
            SettingsKeys.TablesToExtract, SettingsKeys.CompatEncoding, SettingsKeys.LogHygiene,
            SettingsKeys.ExitNonZeroOnWarning, SettingsKeys.LogFormat
        ]), StringComparer.OrdinalIgnoreCase),

        [SettingsTool.SchemaShears] = new(
        [
            SettingsKeys.SourcePath, SettingsKeys.ManifestPath, SettingsKeys.AlwaysIncludePath,
            SettingsKeys.OutputPath, SettingsKeys.Zip, SettingsKeys.AllowDrops, SettingsKeys.LogHygiene,
            SettingsKeys.ExitNonZeroOnWarning, SettingsKeys.LogFormat
        ], StringComparer.OrdinalIgnoreCase)
    };

    private static IEnumerable<string> BaseTargetKeys() =>
    [
        SettingsKeys.Target.Server, SettingsKeys.Target.User, SettingsKeys.Target.Password,
        SettingsKeys.Target.Port, SettingsKeys.Target.IntegratedSecurity,
        SettingsKeys.Target.SecondaryServers, SettingsKeys.Target.ConnectionProperties,
        SettingsKeys.Target.Templates, SettingsKeys.Target.Databases, SettingsKeys.Target.Schemas,
        SettingsKeys.Target.TemplateTargets, SettingsKeys.UnsupportedFeaturePolicy,
        SettingsKeys.CompatEncoding
    ];

    private static IEnumerable<string> BaseSourceKeys() =>
    [
        SettingsKeys.Source.Server, SettingsKeys.Source.User, SettingsKeys.Source.Password,
        SettingsKeys.Source.Port, SettingsKeys.Source.Platform, SettingsKeys.Source.Database,
        SettingsKeys.Source.Schema, SettingsKeys.Source.IntegratedSecurity,
        SettingsKeys.Source.ConnectionProperties, SettingsKeys.SourceCompatEncoding, SettingsKeys.SourceCommandTimeoutSeconds,
        SettingsKeys.SourceLockTimeoutSeconds,
        SettingsKeys.Target.Platform,
        // Each Source:* connection key falls back to its Target:* twin when absent.
        SettingsKeys.Target.Server, SettingsKeys.Target.User, SettingsKeys.Target.Password, SettingsKeys.Target.Port,
        SettingsKeys.Target.IntegratedSecurity, SettingsKeys.Target.ConnectionProperties
    ];

    // Only the keys the given tool actually reads. Handing both tools the whole set made the contract
    // over-claim: SchemaTongs accepted ShouldCast:MergeUpdate and DataTongs accepted ShouldCast:Collations,
    // neither of which those tools read, so a real key in the wrong settings file did nothing and said
    // nothing. The reader is recorded on the constant itself (see ReadByAttribute).
    private static IEnumerable<string> ShouldCastKeys(SettingsTool tool) =>
        typeof(SettingsKeys.ShouldCast).GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name != nameof(SettingsKeys.ShouldCast.Section))
            .Where(f => f.GetCustomAttribute<ReadByAttribute>()?.Tool == tool)
            .Select(f => (string)f.GetRawConstantValue());

    /// <summary>Every key the given tool accepts. Ordered for stable display.</summary>
    public static IReadOnlyCollection<string> AcceptedKeys(SettingsTool tool) =>
        ToolKeys[tool].OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Every key any tool accepts — the union used by the drift-guard test.</summary>
    public static IReadOnlyCollection<string> AllAcceptedKeys() =>
        ToolKeys.Values.SelectMany(v => v).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Sections whose children are operator-supplied values rather than setting names. Exposed so a
    /// consumer can reproduce the "is this a real setting?" decision without re-deriving the rule.
    /// </summary>
    public static IReadOnlyCollection<string> OpenSectionNames() => OpenSections.ToList();

    /// <summary>Settings bound positionally from a JSON array.</summary>
    public static IReadOnlyCollection<string> ArrayKeyNames() => ArrayPrefixes.ToList();

    /// <summary>
    /// The contract as JSON, for a consumer that cannot reference this assembly — and as the source of
    /// the committed <c>settings-contract.json</c>, which a test pins to this output so the published
    /// artifact can never describe a surface the code no longer has.
    /// </summary>
    public static string ToJson()
    {
        var doc = new SettingsContractDocument
        {
            Description = "Machine-readable projection of the SchemaSmith settings contract. " +
                          "Generated from Schema.Configuration.SettingsContract — do not hand-edit; " +
                          "a unit test fails if this file and the code disagree.",
            Tools = Enum.GetValues<SettingsTool>()
                .ToDictionary(t => t.ToString(), t => AcceptedKeys(t).ToArray()),
            Open = OpenSectionNames().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            Arrays = ArrayKeyNames().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray()
        };

        return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
    }

    private sealed class SettingsContractDocument
    {
        [JsonPropertyName("description")] public string Description { get; set; }
        [JsonPropertyName("tools")] public Dictionary<string, string[]> Tools { get; set; }
        [JsonPropertyName("openSections")] public string[] Open { get; set; }
        [JsonPropertyName("arrayKeys")] public string[] Arrays { get; set; }
    }

    public static bool IsOpenSection(string key) =>
        OpenSections.Any(s => key.StartsWith(s + ":", StringComparison.OrdinalIgnoreCase) ||
                              key.Equals(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Keys the given tool does not recognise, restricted to sections it demonstrably owns.
    /// <para>Scoping to owned sections is what makes this usable rather than noisy. A settings file may
    /// carry sections belonging to another tool, a test harness, or a future version; reporting those
    /// would bury the one case that matters — a mistyped member of a section the run is clearly using,
    /// like <c>Target:Sever</c>. Unknown top-level sections are therefore left alone.</para>
    /// </summary>
    public static IReadOnlyList<string> UnrecognizedKeys(IConfiguration config, SettingsTool tool)
    {
        if (config == null) return [];

        var accepted = ToolKeys[tool];
        var ownedSections = accepted
            .Where(k => k.Contains(':'))
            .Select(k => k[..k.IndexOf(':')])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Flatten(config)
            .Where(k => k.Contains(':'))
            .Where(k => ownedSections.Contains(k[..k.IndexOf(':')]))
            .Where(k => !accepted.Contains(k))
            .Where(k => !IsOpenSection(k))
            .Where(k => !IsArrayElement(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Logs a warning naming each unrecognised key. Warns rather than fails, matching
    /// <c>CommandLineParser.RefuseUnrecognizedArguments</c>: the key may belong to a newer version or a
    /// deliberately shared file, so the operator decides.
    /// </summary>
    public static void WarnOnUnrecognizedKeys(IConfiguration config, SettingsTool tool, Action<string> warn)
    {
        if (warn == null) return;
        foreach (var key in UnrecognizedKeys(config, tool))
            warn($"Configuration key '{key}' is not read by {tool} and will have no effect. Check for a typo.");
        if (tool == SettingsTool.DataTongs) WarnOnUnreadTableMembers(config, warn);
    }

    // A mistyped Filter or SelectColumns extracts more than was asked for. One given as a switch is WarnOnUnreadSwitches' to name.
    private static void WarnOnUnreadTableMembers(IConfiguration config, Action<string> warn)
    {
        var typed = CommandLineParser.ConfigOverrides.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in config.GetSection(SettingsKeys.TablesToExtract).GetChildren())
        {
            var table = string.IsNullOrWhiteSpace(entry["Name"]) ? $"{entry.Path}, which has no Name," : $"'{entry["Name"]}'";
            foreach (var member in entry.GetChildren().Where(m => !typed.Contains(m.Path)))
            {
                if (!TableMembers.Contains(member.Key, StringComparer.OrdinalIgnoreCase))
                    warn($"The Tables entry for {table} has a member '{member.Key}' that DataTongs does not read, so it has no effect. "
                         + $"Check for a typo; it reads {string.Join(", ", TableMembers)}.");
                else if (member.GetChildren().Any())
                    warn($"The Tables entry for {table} gives '{member.Key}' as a list or an object, so it has no effect: DataTongs reads it as one text value.");
            }
        }
    }

    // The switches a tool reads a value from that are not settings.
    private static readonly string[] CommonValueSwitches = ["LogPath", "ConfigFile", "ConnectionString", "ResumeQuench"];
    private static readonly Dictionary<SettingsTool, string[]> ValueSwitches = new()
    {
        [SettingsTool.SchemaQuench] = ["Tables", "DriftFailOn", "WhatIfDetail", "report", "WriteSummarySchema", "CheckpointDirectory"],
        [SettingsTool.SchemaTongs] = [],
        [SettingsTool.DataTongs] = ["DeliveryEncoding", "TemplatePath"],
        [SettingsTool.SchemaShears] = ["Source", "Manifest", "AlwaysInclude", "Output", "Zip", "AllowDrops"]
    };

    internal static bool ReadsSwitch(SettingsTool tool, string name) =>
        ToolKeys[tool].Contains(name) || CommonValueSwitches.Concat(ValueSwitches[tool]).Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Warns about each <c>--Key=value</c> switch that neither the tool nor its settings read. A mistyped member of a section
    /// the tool owns is <see cref="WarnOnUnrecognizedKeys"/>'s to name.
    /// </summary>
    public static void WarnOnUnreadSwitches(SettingsTool tool, IEnumerable<string> knownArguments, Action<string> warn)
    {
        var flags = CommandLineParser.CommonBareFlags.Concat(knownArguments).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in CommandLineParser.ConfigOverrides.Keys.Where(k => !ReadsSwitch(tool, k) && !flags.Contains(k) && !IsOpenSection(k) && !IsTableMember(tool, k)
                     // --ConnectionString:Server=db is one switch, whose value holds the '='.
                     && (ToolKeys[tool].Contains(k.Split(':')[0]) || !ReadsSwitch(tool, k.Split(':')[0]))
                     && !ToolKeys[tool].Any(a => a.StartsWith(k.Split(':')[0] + ":", StringComparison.OrdinalIgnoreCase))))
            warn($"Configuration key '{key}' is not read by {tool} and will have no effect. Check for a typo.");
    }

    private static readonly string[] TableMembers = ["Name", "KeyColumns", "SelectColumns", "Filter", "MergeType", "VariantName"];

    // --Tables:0:Name=dbo.a gives one member of one table DataTongs extracts.
    private static bool IsTableMember(SettingsTool tool, string key) =>
        tool == SettingsTool.DataTongs && key.Split(':') is [var array, var element, var member] && int.TryParse(element, out _)
        && array.Equals(SettingsKeys.TablesToExtract, StringComparison.OrdinalIgnoreCase) && TableMembers.Contains(member, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Stops the run on a switch that gives a value to a whole section: <c>--Target:DestructiveChangePolicy:fail</c>, whose
    /// value starts at the first ':' when there is no '=', or <c>--Target=x</c>. No tool reads such a value, so the setting
    /// the user asked for kept its default and the run went ahead. The message never repeats the value: it can be a password.
    /// </summary>
    public static void RefuseSectionSwitches(SettingsTool tool)
    {
        var forms = CommandLineParser.ConfigOverrides.Where(o => IsSection(o.Key, tool)).Select(o => $"--{Setting(o.Key, o.Value, tool)}=<value>").ToList();
        if (forms.Count == 0) return;
        throw new RunFailedException($"A switch gives a value to a whole settings section, which {tool} does not read. Nothing was run. "
                                     + $"Name the setting and put '=' before its value: {string.Join(" ", forms)}");
    }

    private static bool IsSection(string key, SettingsTool tool) =>
        ToolKeys[tool].Contains(key)
            ? OpenSections.Contains(key, StringComparer.OrdinalIgnoreCase)
            : ToolKeys[tool].Any(k => k.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));

    // The setting the user most likely meant: the longest start of what was typed that the tool reads.
    private static string Setting(string section, string value, SettingsTool tool)
    {
        var typed = value.Split(':');
        if (typed.Length == 1) return $"{section}:<setting>";
        var names = Enumerable.Range(1, typed.Length - 1).Select(n => $"{section}:{string.Join(':', typed[..n])}").ToList();
        return names.FirstOrDefault(n => (ToolKeys[tool].Contains(n) || IsOpenSection(n)) && !IsSection(n, tool)) ?? names[0];
    }

    // An array element is a numeric child of an array-valued setting (Target:Databases:0).
    private static bool IsArrayElement(string key)
    {
        var lastSeparator = key.LastIndexOf(':');
        if (lastSeparator < 0 || !int.TryParse(key[(lastSeparator + 1)..], out _)) return false;
        var prefix = key[..lastSeparator];
        return ArrayPrefixes.Contains(prefix, StringComparer.OrdinalIgnoreCase);
    }

    // Leaf keys only: a section that merely holds children is not itself a supplied value.
    private static IEnumerable<string> Flatten(IConfiguration config)
    {
        foreach (var child in config.GetChildren())
        {
            var grandChildren = child.GetChildren().ToList();
            if (grandChildren.Count == 0)
                yield return child.Path;
            else
                foreach (var nested in Flatten(child))
                    yield return nested;
        }
    }
}
