// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Tokens no value reaches in a ShouldApplyExpression. In quotes the text "{{Env}}" compares unequal to everything, so the
/// expression is false without an error, and a false one takes its object off the declared list: the deploy drops it.
/// </summary>
internal static class UnresolvedGateTokens
{
    private static readonly string[] OfAServer = ["ServerMajorVersion"];
    private static readonly string[] OfADatabase = [.. OfAServer, "CompatibilityLevel"];

    // PostgreSQL writes an array of arrays as '{{1,2},{3,4}}', which is no token.
    private static readonly Regex TokenName = new("""^[^{},"']*\p{L}[^{},"']*$""", RegexOptions.None, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<string> Find(Product product, IEnumerable<Template> templates) =>
        InProduct(product).Concat(templates.SelectMany(InTemplate)).Distinct().ToList();

    private static IEnumerable<string> InProduct(Product product) =>
        product.ScriptFolders.SelectMany(f => Unresolved(f.ShouldApplyExpression, OfAServer, $"folder '{f.FolderPath}'", null, product.ScriptTokens.Keys))
            .Concat(InSettings(product.ServerSettings, product.ScriptTokens.Keys));

    private static IEnumerable<string> InTemplate(Template template)
    {
        string[] known = template.IsSchemaTemplate ? [.. OfADatabase, "SchemaName"] : OfADatabase;
        var defined = template.NonQueryTokens.Keys.Concat(template.QueryTokens.Keys).ToList();
        // An owner comes before its parts, which carry its gates too: the first to name a token is the one that holds it.
        var objects = PackageDeclarations.InTables(template).Concat(PackageDeclarations.OutsideTables(template))
            .SelectMany(d => d.Gates.Select(gate => (Object: d, Gate: gate))).DistinctBy(g => (g.Object.File, g.Object.OwnerLabel ?? Label(g.Object), g.Gate))
            .SelectMany(g => Unresolved(g.Gate, known, Label(g.Object), g.Object.File, defined));
        var deliveries = template.Tables.OfType<IDeliverableTable>()
            .SelectMany(t => (t.DataDeliveries ?? []).SelectMany(d => Unresolved(d.ShouldApplyExpression, known, $"the data delivery of table {t.Name}", template.FileRelativeToPackage(t), defined)));
        return template.ScriptFolders.SelectMany(f => Unresolved(f.ShouldApplyExpression, known, $"folder '{f.FolderPath}'", null, defined))
            .Concat(InSettings(template.DatabaseSettings, defined)).Concat(objects).Concat(deliveries)
            .Select(m => $"Template '{template.Name}': {m}");
    }

    // A settings gate is evaluated without the tokens a folder's takes.
    private static IEnumerable<string> InSettings(SettingsFile file, IEnumerable<string> defined) =>
        (file?.Settings ?? []).SelectMany(s => Unresolved(s.ShouldApplyExpression, [], $"setting {s.Display}", null, defined));

    private static IEnumerable<string> Unresolved(string gate, string[] known, string holder, string file, IEnumerable<string> defined) =>
        TokenHelper.GetTokensFromString(gate).Where(t => TokenName.IsMatch(t) && !known.Contains(t, StringComparer.OrdinalIgnoreCase))
            .Select(t => $"the ShouldApplyExpression of {holder}{(file == null ? "" : $" ({file})")} uses {{{{{t}}}}}, "
                         + (defined.Contains(t, StringComparer.OrdinalIgnoreCase) ? "which is not replaced in this expression" : "which has no value here"));

    private static string Label(DeclaredObject d) =>
        $"{d.Kind} {(string.IsNullOrEmpty(d.Schema) ? "" : d.Schema + ".")}{d.Name}{(d.OwnerLabel == null ? "" : $" of {d.OwnerLabel}")}";
}
