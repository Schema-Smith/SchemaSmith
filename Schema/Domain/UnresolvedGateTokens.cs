// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Delivery;
using Schema.Domain.Settings;
using Schema.Utility;

namespace Schema.Domain;

/// <param name="File">The file that holds the expression; null for a template not loaded from disk.</param>
/// <param name="Message">Names the expression's holder, the token and why it has no value.</param>
internal sealed record UnresolvedGateToken(string File, string Token, string Message);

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

    public static IReadOnlyList<UnresolvedGateToken> Find(Product product, IEnumerable<Template> templates) =>
        InProduct(product).Concat(templates.SelectMany(InTemplate)).DistinctBy(t => t.Message).ToList();

    /// <summary>Whether text between {{ and }} is read as a token's name.</summary>
    public static bool IsToken(string name) => TokenName.IsMatch(name);

    private static IEnumerable<UnresolvedGateToken> InProduct(Product product) =>
        product.ScriptFolders.SelectMany(f => Unresolved(f.ShouldApplyExpression, OfAServer, $"folder '{f.FolderPath}'", null, product.FilePath, product.ScriptTokens.Keys))
            .Concat(InSettings(product.ServerSettings, product.ScriptTokens.Keys));

    private static IEnumerable<UnresolvedGateToken> InTemplate(Template template)
    {
        string[] known = template.IsSchemaTemplate ? [.. OfADatabase, "SchemaName"] : OfADatabase;
        var defined = template.NonQueryTokens.Keys.Concat(template.QueryTokens.Keys).ToList();
        // An owner comes before its parts, which carry its gates too: the first to name a token is the one that holds it.
        var objects = PackageDeclarations.InTables(template).Concat(PackageDeclarations.OutsideTables(template)).Where(d => !IsAColumnsCheck(d))
            .SelectMany(d => d.Gates.Select(gate => (Object: d, Gate: gate))).DistinctBy(g => (g.Object.File, g.Object.OwnerLabel ?? Label(g.Object), g.Gate))
            .SelectMany(g => Unresolved(g.Gate, known, Label(g.Object), g.Object.File, Full(g.Object.File), defined));
        var deliveries = template.Tables.OfType<IDeliverableTable>()
            .SelectMany(t => (t.DataDeliveries ?? []).SelectMany(d => Unresolved(d.ShouldApplyExpression, known, $"the data delivery of table {t.Name}", template.FileRelativeToPackage(t), Full(template.FileRelativeToPackage(t)), defined)));
        return template.ScriptFolders.SelectMany(f => Unresolved(f.ShouldApplyExpression, known, $"folder '{f.FolderPath}'", null, template.FilePath, defined))
            .Concat(InSettings(template.DatabaseSettings, defined)).Concat(objects).Concat(deliveries)
            .Select(t => t with { Message = $"Template '{template.Name}': {t.Message}" });

        string Full(string relative) => relative == null ? null : Path.Join(Path.GetDirectoryName(template.Product?.FilePath ?? ""), relative);
    }

    // The check a PostgreSQL column's CheckExpression makes has the column's own gate, which the column is named for.
    private static bool IsAColumnsCheck(DeclaredObject d) => d.File?.Contains(PackageDeclarations.FromCheckExpression, StringComparison.Ordinal) == true;

    // A settings gate is evaluated without the tokens a folder's takes.
    private static IEnumerable<UnresolvedGateToken> InSettings(SettingsFile file, IEnumerable<string> defined) =>
        (file?.Settings ?? []).SelectMany(s => Unresolved(s.ShouldApplyExpression, [], $"setting {s.Display}", null, file.FilePath, defined));

    private static IEnumerable<UnresolvedGateToken> Unresolved(string gate, string[] known, string holder, string named, string file, IEnumerable<string> defined) =>
        TokenHelper.GetTokensFromString(gate).Where(t => IsToken(t) && !known.Contains(t, StringComparer.OrdinalIgnoreCase))
            .Select(t => new UnresolvedGateToken(file, t, $"the ShouldApplyExpression of {holder}{(named == null ? "" : $" ({named})")} uses {{{{{t}}}}}, "
                         + (defined.Contains(t, StringComparer.OrdinalIgnoreCase) ? "which is not replaced in this expression" : "which has no value here")));

    private static string Label(DeclaredObject d) =>
        $"{d.Kind} {(string.IsNullOrEmpty(d.Schema) ? "" : d.Schema + ".")}{d.Name}{(d.OwnerLabel == null ? "" : $" of {d.OwnerLabel}")}";
}
