// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Tables that two templates of one product declare in one database with different definitions. Each template takes what its
/// own file leaves out as removed from the product, so each would drop the columns and keys only the other declares.
/// </summary>
internal static class TablesDeclaredDifferently
{
    // What says when a table applies, which rows are delivered to it and how a deploy treats it: a difference here loses nothing.
    private static readonly string[] NotTheTable = ["$schema", "Name", "Schema", "OldName", "ShouldApplyExpression", "DataDelivery", "PreventDrop", "RebuildPolicy", "OnlineApply"];
    private static readonly string[] Labels = ["Description", "VariantName"];

    /// <summary>The pairs whose names some server could read as one, for <see cref="DuplicateDeclarations.Messages"/> to settle on the target.</summary>
    public static List<List<DeclaredObject>> Candidates(Template template, string schemaName, IEnumerable<(Template Template, string Schema)> others, Platform platform)
    {
        var own = template.Tables.ToLookup(t => Key(Declared(template, t, schemaName), platform));
        return others
            .SelectMany(o => o.Template.Tables.Select(t => (Table: t, o.Schema, Declared: Declared(o.Template, t, o.Schema))))
            .SelectMany(o => own[Key(o.Declared, platform)]
                .Where(t => Definition(t, schemaName) != Definition(o.Table, o.Schema))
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

    private static string Definition(Table table, string schemaName)
    {
        var definition = JObject.FromObject(table);
        foreach (var property in definition.Properties().Where(p => NotTheTable.Contains(p.Name) || IsDropSetting(p.Name)).ToList()) property.Remove();
        return InSchema(InAnyOrder(definition).ToString(Newtonsoft.Json.Formatting.None), schemaName);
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
