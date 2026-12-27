// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Domain;

namespace SchemaQuench;

/// <summary>The settings Product.json and a template can change: one place the deploy resolves them and the log names them from.</summary>
internal static class PackageSettings
{
    private sealed record Setting(string Key, bool Default, Func<Product, bool?> Product, Func<Template, bool?> Template, bool ByAbsence = true);

    private static readonly Setting[] Flags =
    [
        new(SettingsKeys.DropTablesRemovedFromProduct, true, p => p.DropTablesRemovedFromProduct, t => t.DropTablesRemovedFromProduct),
        new(SettingsKeys.DropColumnsRemovedFromProduct, true, p => p.DropColumnsRemovedFromProduct, t => t.DropColumnsRemovedFromProduct),
        new(SettingsKeys.DropForeignKeysRemovedFromProduct, true, p => p.DropForeignKeysRemovedFromProduct, t => t.DropForeignKeysRemovedFromProduct),
        new(SettingsKeys.DropCheckConstraintsRemovedFromProduct, true, p => p.DropCheckConstraintsRemovedFromProduct, t => t.DropCheckConstraintsRemovedFromProduct),
        new(SettingsKeys.DropExcludeConstraintsRemovedFromProduct, true, p => p.DropExcludeConstraintsRemovedFromProduct, t => t.DropExcludeConstraintsRemovedFromProduct),
        new(SettingsKeys.DropStatisticsRemovedFromProduct, true, p => p.DropStatisticsRemovedFromProduct, t => t.DropStatisticsRemovedFromProduct),
        new(SettingsKeys.DropIndexesRemovedFromProduct, true, p => p.DropIndexesRemovedFromProduct, t => t.DropIndexesRemovedFromProduct),
        new(SettingsKeys.DropViewsRemovedFromProduct, true, p => p.DropViewsRemovedFromProduct, t => t.DropViewsRemovedFromProduct),
        new(SettingsKeys.DropUnknownIndexes, false, p => p.DropUnknownIndexes, t => t.DropUnknownIndexes),
        new(SettingsKeys.DropSchemaBoundDependents, false, p => p.DropSchemaBoundDependents, t => t.DropSchemaBoundDependents, ByAbsence: false),
        new(SettingsKeys.PruneObsoleteMigrationTracking, true, p => p.PruneObsoleteMigrationTracking, _ => null, ByAbsence: false)
    ];

    internal static bool Resolve(IConfiguration config, string key, Product product, Template template) =>
        Resolve(config, Flags.Single(f => f.Key == key), product, template);

    private static bool Resolve(IConfiguration config, Setting setting, Product product, Template template) =>
        PolicyCascade.ResolveCascadedFlag(ProductQuench.ConfigBool(config, setting.Key), setting.Product(product), setting.Template(template), setting.Default);

    /// <summary>One line per setting and value the package gives in place of the one the settings list shows; none when it changes nothing.</summary>
    internal static IEnumerable<string> Changes(IConfiguration config, Product product, IReadOnlyList<Template> templates)
    {
        var protectedMode = ProductQuench.ProtectedModeEnabled(config);
        var lines = Flags.Where(f => !(protectedMode && f.ByAbsence))
            .SelectMany(f => Lines(f.Key, ProductQuench.ConfigBool(config, f.Key)?.ToString(), f.Default.ToString(), templates, t =>
            {
                var used = Resolve(config, f, product, t);
                return (used.ToString(), f.Product(product) == used);
            }))
            .Concat(RebuildPolicyLines(config, product, templates)).ToList();
        return lines.Count == 0 ? [] : lines.Prepend("Settings the package changes:");
    }

    private static IEnumerable<string> RebuildPolicyLines(IConfiguration config, Product product, IReadOnlyList<Template> templates)
    {
        var threshold = config[SettingsKeys.RebuildPolicyThreshold];
        if (!string.IsNullOrWhiteSpace(threshold) && !int.TryParse(threshold, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return [];
        var environment = PolicyCascade.ReadEnvRebuildPolicy(config);
        return new (string Key, Func<RebuildPolicy, string> Part)[]
        {
            (SettingsKeys.RebuildPolicyMode, p => (p.Mode ?? "NEVER").ToUpperInvariant()),
            (SettingsKeys.RebuildPolicyThreshold, p => p.Threshold?.ToString(CultureInfo.InvariantCulture) ?? "none"),
            (SettingsKeys.RebuildPolicyOnOrderMismatch, p => p.OnOrderMismatch.ToString())
        }.SelectMany(part => Lines(part.Key, string.IsNullOrWhiteSpace(config[part.Key]) ? null : part.Part(environment), part.Part(new RebuildPolicy()), templates,
            t => (part.Part(PolicyCascade.ResolveCascadedPolicy(environment, product.RebuildPolicy, t.RebuildPolicy, table: null)), t.RebuildPolicy == null)));
    }

    private static IEnumerable<string> Lines(string key, string inSettings, string unset, IReadOnlyList<Template> templates,
        Func<Template, (string Used, bool FromProduct)> resolve)
    {
        var listed = inSettings == null ? $"not in the settings, default {unset}" : $"the settings have {inSettings}";
        return templates.Select(t => (t.Name, Value: resolve(t))).Where(t => t.Value.Used != (inSettings ?? unset)).GroupBy(t => t.Value).Select(group =>
        {
            var names = group.Select(t => $"'{t.Name}'").ToList();
            var (used, fromProduct) = group.Key;
            var scope = fromProduct && names.Count == templates.Count ? "" : $" for template{(names.Count == 1 ? "" : "s")} {string.Join(", ", names)}";
            var source = fromProduct ? "Product.json" : names.Count == 1 ? "its Template.json" : "their Template.json";
            return $"  {key}: {used}{scope}, from {source} ({listed})";
        });
    }
}
