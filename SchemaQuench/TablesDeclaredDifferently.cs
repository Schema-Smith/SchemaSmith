// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Configuration;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Tables that two templates of one product declare in one database with different definitions. Each template takes what its
/// own file leaves out as removed from the product, so each would drop the columns and keys only the other declares, unless its
/// settings keep them, and would change back what both declare in two ways.
/// </summary>
internal static class TablesDeclaredDifferently
{
    // What says when a table applies, which rows are delivered to it and how a deploy treats it: a difference here loses nothing.
    private static readonly string[] NotTheTable = ["$schema", "Name", "Schema", "OldName", "ShouldApplyExpression", "DataDelivery", "PreventDrop", "RebuildPolicy", "OnlineApply"];
    private static readonly string[] Labels = ["Description", "VariantName"];

    // The setting that keeps a part its file leaves out. A part that is not here has none: it is dropped,
    // but for a policy, which only the environment's PreventDrop keeps.
    private static readonly Dictionary<string, string> KeptBy = new()
    {
        ["Columns"] = SettingsKeys.DropColumnsRemovedFromProduct,
        ["Indexes"] = SettingsKeys.DropIndexesRemovedFromProduct,
        ["XmlIndexes"] = SettingsKeys.DropIndexesRemovedFromProduct,
        ["SpatialIndexes"] = SettingsKeys.DropIndexesRemovedFromProduct,
        ["JsonIndexes"] = SettingsKeys.DropIndexesRemovedFromProduct,
        ["FullTextIndexes"] = SettingsKeys.DropIndexesRemovedFromProduct,
        ["ForeignKeys"] = SettingsKeys.DropForeignKeysRemovedFromProduct,
        ["CheckConstraints"] = SettingsKeys.DropCheckConstraintsRemovedFromProduct,
        ["ExcludeConstraints"] = SettingsKeys.DropExcludeConstraintsRemovedFromProduct,
        ["Statistics"] = SettingsKeys.DropStatisticsRemovedFromProduct,
        ["Periods"] = SettingsKeys.DropPeriodsRemovedFromProduct
    };
    private static readonly string[] IndexOnlyParts = ["Indexes", "XmlIndexes", "SpatialIndexes", "JsonIndexes", "FullTextIndexes", "FullTextIndex", "Statistics"];

    /// <summary>The pairs whose names some server could read as one, for <see cref="DuplicateDeclarations.Messages"/> to settle on the target.</summary>
    public static List<List<DeclaredObject>> Candidates(Template template, string schemaName, IEnumerable<(Template Template, string Schema)> others, Platform platform,
        Func<Template, string, bool> dropSetting)
    {
        var own = template.Tables.ToLookup(t => Key(Declared(template, t, schemaName), platform));
        return others
            .SelectMany(o => o.Template.Tables.Select(t => (o.Template, Table: t, o.Schema, Declared: Declared(o.Template, t, o.Schema))))
            .SelectMany(o => own[Key(o.Declared, platform)]
                .Where(t => OneUndoesTheOther((template, t, schemaName), (o.Template, o.Table, o.Schema), platform, dropSetting))
                .Select(t => new List<DeclaredObject> { Declared(template, t, schemaName), o.Declared }))
            .ToList();
    }

    private static DeclaredObject Declared(Template template, Table table, string schemaName)
    {
        var declared = PackageDeclarations.OfTable(template, table);
        return declared with { Schema = InSchema(declared.Schema, schemaName) };
    }

    private static (string Schema, string Name) Key(DeclaredObject table, Platform platform) =>
        (DuplicateDeclarations.BroadKey(table.Schema, platform), DuplicateDeclarations.BroadKey(table.Name, platform));

    private static bool OneUndoesTheOther((Template Template, Table Table, string Schema) own, (Template Template, Table Table, string Schema) other, Platform platform,
        Func<Template, string, bool> dropSetting)
    {
        var (ownParts, otherParts) = (Definition(own.Table, own.Schema), Definition(other.Table, other.Schema));
        // An index-only template neither reads nor changes the rest of the table.
        var names = own.Template.IndexOnlyTableQuenches || other.Template.IndexOnlyTableQuenches
            ? IndexOnlyParts
            : ownParts.Properties().Concat(otherParts.Properties()).Select(p => p.Name).Distinct();
        return names.Any(name =>
        {
            if (ownParts[name] is not JArray && otherParts[name] is not JArray) return !JToken.DeepEquals(ownParts[name], otherParts[name]);
            var (ownOnes, otherOnes) = (ByName(ownParts[name], platform), ByName(otherParts[name], platform));
            return ownOnes.Any(o => otherOnes.TryGetValue(o.Key, out var twin) ? twin != o.Value : Drops(other, name, dropSetting))
                   || otherOnes.Keys.Any(k => !ownOnes.ContainsKey(k)) && Drops(own, name, dropSetting);
        });
    }

    // A table's own setting can only keep more, but for periods, where it decides.
    private static bool Drops((Template Template, Table Table, string Schema) declaring, string part, Func<Template, string, bool> dropSetting)
    {
        if (part == "Statistics" && declaring.Template.IndexOnlyTableQuenches) return false;
        if (part == "Policies") return dropSetting(declaring.Template, SettingsKeys.PreventDrop);
        if (!KeptBy.TryGetValue(part, out var setting)) return true;
        var tables = (bool?)JObject.FromObject(declaring.Table)[setting];
        return part == "Periods" ? tables ?? dropSetting(declaring.Template, setting) : tables != false && dropSetting(declaring.Template, setting);
    }

    private static Dictionary<string, string> ByName(JToken parts, Platform platform)
    {
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (parts as JArray ?? []).OfType<JObject>())
        {
            var name = Identifier.Unwrap((part["Name"]?.ToString() ?? "").Trim(), platform);
            part["Name"] = name;
            var text = part.ToString(Newtonsoft.Json.Formatting.None);
            byName[name.Length > 0 ? name : text] = text;
        }
        return byName;
    }

    private static JObject Definition(Table table, string schemaName)
    {
        var definition = JObject.FromObject(table);
        foreach (var property in definition.Properties().Where(p => NotTheTable.Contains(p.Name) || IsDropSetting(p.Name)).ToList()) property.Remove();
        return JObject.Parse(InSchema(InAnyOrder(definition).ToString(Newtonsoft.Json.Formatting.None), schemaName));
    }

    private static bool IsDropSetting(string property) =>
        property.StartsWith("Drop", StringComparison.Ordinal) && property.EndsWith("RemovedFromProduct", StringComparison.Ordinal);

    private static JToken InAnyOrder(JToken token) => token switch
    {
        JObject o => new JObject(o.Properties().Where(p => !Labels.Contains(p.Name)).Select(p => new JProperty(p.Name, InAnyOrder(p.Value)))),
        JArray a => new JArray(a.Select(InAnyOrder).OrderBy(i => (i as JObject)?["Name"]?.ToString() ?? "", StringComparer.Ordinal)),
        _ => token
    };

    private static string InSchema(string text, string schemaName) =>
        string.IsNullOrEmpty(schemaName) ? text ?? "" : (text ?? "").Replace(SchemaDefaultResolver.SchemaNameToken, schemaName, StringComparison.Ordinal);
}
