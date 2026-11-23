// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using Schema.Delivery;
using Schema.Isolators;

namespace Schema.Validation.Checks;

/// <summary>
/// Reports a data delivery whose content file is not in its declared <c>ContentEncoding</c> (<c>SS-DATA-001</c>, Error):
/// XML rows declared as JSON, or a JSON array declared as XML. The engine refuses the content when the deploy reaches
/// that table, after the tables before it have delivered, and a re-extraction in the other encoding or a one-word edit
/// is enough to cause it.
/// </summary>
public sealed class DataDeliveryContentCheck : ISchemaCheck
{
    public const string Code = "SS-DATA-001";
    private const string Category = "DataDelivery";

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var file = ProductFileWrapper.GetFromFactory();
        foreach (var template in ctx.Templates)
        {
            var root = Path.GetDirectoryName(template.FilePath ?? "") ?? "";
            foreach (var table in template.Tables)
                foreach (var delivery in table.DataDeliveries)
                {
                    // A path that names a token is resolved at deploy time; the delivery reports a file it cannot find.
                    if (string.IsNullOrWhiteSpace(delivery.ContentFile) || delivery.ContentFile.Contains("{{")) continue;
                    var path = DataDeliveryProcessor.ResolveContentFilePath(root, delivery.ContentFile);
                    if (path == null || !file.Exists(path)) continue;

                    var holds = Shape(file.ReadAllText(path));
                    var declared = string.Equals(delivery.ContentEncoding, "Xml", StringComparison.OrdinalIgnoreCase) ? "Xml" : "Json";
                    if (holds == null || string.Equals(holds, declared, StringComparison.OrdinalIgnoreCase)) continue;

                    yield return new Finding(Severity.Error, Code, Category, $"Template '{template.Name}' / Table '{table.Name}'",
                        $"ContentEncoding is {declared} but '{delivery.ContentFile}' holds {holds.ToUpperInvariant()}. The deploy refuses " +
                        "the content when it reaches this table, after the tables before it have delivered. Set ContentEncoding to " +
                        $"{holds}, or extract the data again in {declared}.");
                }
        }
    }

    // What the content starts with: a JSON array or object, or XML rows. Empty content is either.
    private static string Shape(string content)
    {
        var text = (content ?? "").TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (text.Length == 0) return null;
        return text[0] switch
        {
            '[' or '{' => "Json",
            '<' => "Xml",
            _ => null
        };
    }
}
