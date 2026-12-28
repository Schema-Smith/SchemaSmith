// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// IDataDeliveryConfigurator implementation that writes data delivery settings
/// into table JSON files after DataTongs extraction. Uses JObject manipulation
/// to avoid Schema domain type dependencies.
/// </summary>
public class DataDeliveryConfiguratorImpl : IDataDeliveryConfigurator
{
    public static IDataDeliveryConfigurator GetFromFactory()
        => FactoryContainer.ResolveOrCreate<IDataDeliveryConfigurator, DataDeliveryConfiguratorImpl>();

    public bool Configure(DataDeliveryConfiguratorContext context)
    {
        if (context == null) return false;

        var tableJsonFile = FindTableJsonFile(context);
        if (tableJsonFile == null)
        {
            var displayName = string.IsNullOrEmpty(context.TableSchema) ? context.TableName : $"{context.TableSchema}.{context.TableName}";
            context.WarningLog?.Invoke($"    Table.json not found for {displayName} in {Path.Join(context.TemplateRootPath ?? "", "Tables")}. Skipping data delivery configuration.");
            return false;
        }

        var json = FileWrapper.GetFromFactory().ReadAllText(tableJsonFile);
        var table = JsonText.ParseObject(json);

        JObject delivery;
        var isArrayElement = false;

        var deliveryKey = JsonText.Key(table, "DataDelivery");
        if (table[deliveryKey] is JArray array)
        {
            var displayName = string.IsNullOrEmpty(context.TableSchema) ? context.TableName : $"{context.TableSchema}.{context.TableName}";

            if (string.IsNullOrWhiteSpace(context.VariantName))
            {
                context.WarningLog?.Invoke($"    DataDelivery for '{displayName}' is an authored array of gated variants and no VariantName was provided for this extraction, so the array was left untouched.");
                context.ProgressLog?.Invoke($"    Data delivery config for {context.TableName} left untouched (array of gated variants; no target VariantName).");
                return false;
            }

            var matches = array.OfType<JObject>()
                .Where(e => string.Equals((string)e[JsonText.Key(e, "VariantName")], context.VariantName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
            {
                context.WarningLog?.Invoke($"    DataDelivery variant '{context.VariantName}' was not found in the authored array for '{displayName}', so the array was left untouched (extraction never invents an ungated variant).");
                context.ProgressLog?.Invoke($"    Data delivery config for {context.TableName} left untouched (variant '{context.VariantName}' not found).");
                return false;
            }

            if (matches.Count > 1)
            {
                context.WarningLog?.Invoke($"    DataDelivery variant '{context.VariantName}' matches {matches.Count} entries in the authored array for '{displayName}', so the array was left untouched (ambiguous reconciliation target).");
                context.ProgressLog?.Invoke($"    Data delivery config for {context.TableName} left untouched (variant '{context.VariantName}' ambiguous).");
                return false;
            }

            delivery = matches[0];
            isArrayElement = true;
        }
        else
        {
            if (table[deliveryKey] is not JObject single)
            {
                single = new JObject();
                table[deliveryKey] = single;
            }
            delivery = single;
        }

        var changed = false;

        var relativePath = Path.GetRelativePath(context.TemplateRootPath, Path.GetFullPath(context.ContentFilePath)).Replace('\\', '/');
        changed |= SetIfDifferent(delivery, "ContentFile", relativePath, context.WarningLog,
            () => $"    ContentFile for '{context.TableName}' changed from '{delivery["ContentFile"]}' to '{relativePath}'.");

        var mergeType = string.IsNullOrWhiteSpace(context.MergeTypeOverride) ? context.DefaultMergeType : context.MergeTypeOverride;
        changed |= SetIfDifferent(delivery, "MergeType", mergeType, comparison: StringComparison.OrdinalIgnoreCase);

        var matchColumns = string.IsNullOrWhiteSpace(context.KeyColumnsOverride) ? null : context.KeyColumnsOverride;
        changed |= SetIfDifferent(delivery, "MatchColumns", matchColumns);

        var mergeFilter = string.IsNullOrWhiteSpace(context.MergeFilterOverride) ? null : context.MergeFilterOverride;
        changed |= SetIfDifferent(delivery, "MergeFilter", mergeFilter);

        // "Xml" writes ContentEncoding; "Json"/blank removes it (JSON is the default encoding, so we
        // don't clutter the entry with a redundant "ContentEncoding": "Json").
        var contentEncoding = string.Equals(context.ContentEncoding, "Xml", StringComparison.OrdinalIgnoreCase) ? "Xml" : null;
        changed |= SetIfDifferent(delivery, "ContentEncoding", contentEncoding, comparison: StringComparison.OrdinalIgnoreCase);

        changed |= SetIfDifferent(delivery, "Columns", string.IsNullOrWhiteSpace(context.Columns) ? null : context.Columns);

        // The zone the data was extracted in (MySQL family); absent means the target session's zone.
        changed |= SetIfDifferent(delivery, "TimeZone", string.IsNullOrWhiteSpace(context.TimeZone) ? null : context.TimeZone);

        changed |= SetBoolIfDifferent(delivery, "MergeDisableTriggers", context.DisableTriggers);

        if (context.Platform?.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase) == true)
        {
            changed |= SetBoolIfDifferent(delivery, "MergeDisableRules", context.DisableRules);
            changed |= SetBoolIfDifferent(delivery, "MergeUpdateDescendents", context.UpdateDescendents);
        }

        if (!isArrayElement && !delivery.HasValues)
            table.Remove("DataDelivery");

        if (changed)
        {
            FileWrapper.GetFromFactory().WriteAllText(tableJsonFile, table.ToString(Formatting.Indented));
            context.ProgressLog?.Invoke($"    Updated data delivery config for {context.TableName}{(isArrayElement ? $" [variant '{context.VariantName}']" : "")}");
        }
        else
        {
            context.ProgressLog?.Invoke($"    Data delivery config for {context.TableName} is already up to date.");
        }

        return true;
    }

    private enum Declares { AnotherTable, NoTellingWhich, TheTableInAnotherCase, TheTable }

    internal static string FindTableJsonFile(DataDeliveryConfiguratorContext context)
    {
        if (string.IsNullOrEmpty(context.TemplateRootPath) || string.IsNullOrEmpty(context.TableName))
            return null;

        var file = FileWrapper.GetFromFactory();
        var directory = DirectoryWrapper.GetFromFactory();

        var tablesDir = Path.Join(context.TemplateRootPath, "Tables");
        if (!directory.Exists(tablesDir))
            return null;

        // The deploy knows a table by what its file declares, so the file's name only says where to look first.
        string[] names = [$"{context.TableSchema}.{context.TableName}", context.TableName];
        var read = new Dictionary<string, Declares>(StringComparer.Ordinal);
        foreach (var candidate in names.Select(n => Path.Join(tablesDir, $"{n}.json")).Where(file.Exists))
            if ((read[candidate] = WhatItDeclares(file, candidate, context)) == Declares.TheTable)
                return candidate;

        foreach (var path in directory.GetFiles(tablesDir, "*.json", SearchOption.AllDirectories).Where(f => !read.ContainsKey(f)).OrderBy(f => f, StringComparer.Ordinal))
            if ((read[path] = WhatItDeclares(file, path, context)) == Declares.TheTable)
                return path;

        return read.FirstOrDefault(r => r.Value == Declares.TheTableInAnotherCase).Key
               ?? read.FirstOrDefault(r => r.Value == Declares.NoTellingWhich
                                           && names.Contains(Path.GetFileNameWithoutExtension(r.Key), StringComparer.OrdinalIgnoreCase)).Key;
    }

    private static Declares WhatItDeclares(IFile file, string path, DataDeliveryConfiguratorContext context)
    {
        // A name written in its engine's quotes has a quote inside it doubled.
        string Bare(JToken token)
        {
            var written = ((string)token)?.Trim();
            var name = Enum.TryParse<Platform>(context.Platform, true, out var platform) ? Identifier.Unwrap(written, platform) : written;
            return name != written ? name : written?.Trim('[', ']', '"', '`');
        }

        JObject declared;
        try
        {
            declared = JObject.Parse(file.ReadAllText(path));
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return Declares.NoTellingWhich;
        }

        var name = Bare(declared[JsonText.Key(declared, "Name")]);
        var schema = Bare(declared[JsonText.Key(declared, "Schema")]);
        if (string.IsNullOrEmpty(schema))
            schema = context.SchemaTemplate ? context.TableSchema : DataDeliveryHelper.GetDefaultSchema(context.Platform ?? "");
        // MySQL and MariaDB have no schema to declare.
        if (string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(context.TableSchema)) schema = context.TableSchema;
        if (string.IsNullOrEmpty(name) || $"{schema}{name}".Contains("{{", StringComparison.Ordinal)) return Declares.NoTellingWhich;

        bool Same(StringComparison comparison) => string.Equals(name, context.TableName, comparison) && string.Equals(schema, context.TableSchema, comparison);
        if (Same(StringComparison.Ordinal)) return Declares.TheTable;
        // PostgreSQL has a table of each spelling.
        return !string.Equals(context.Platform, "PostgreSQL", StringComparison.OrdinalIgnoreCase) && Same(StringComparison.OrdinalIgnoreCase)
            ? Declares.TheTableInAnotherCase
            : Declares.AnotherTable;
    }

    private static bool SetIfDifferent(JObject obj, string propertyName, string value,
        Action<string> warningLog = null, Func<string> warningMessage = null, StringComparison comparison = StringComparison.Ordinal)
    {
        propertyName = JsonText.Key(obj, propertyName);
        // A path, a column and a filter can each name something else in another case.
        var current = obj[propertyName]?.ToString();
        if (string.Equals(current, value, comparison))
            return false;

        if (warningLog != null && warningMessage != null && !string.IsNullOrEmpty(current))
            warningLog(warningMessage());

        if (string.IsNullOrEmpty(value))
            obj.Remove(propertyName);
        else
            obj[propertyName] = value;

        return true;
    }

    private static bool SetBoolIfDifferent(JObject obj, string propertyName, bool value)
    {
        propertyName = JsonText.Key(obj, propertyName);
        var current = obj[propertyName]?.Value<bool>() ?? false;
        if (current == value)
            return false;

        if (value)
            obj[propertyName] = value;
        else
            obj.Remove(propertyName);

        return true;
    }
}
