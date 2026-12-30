// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// Reports a data delivery whose content file the deploy cannot use. The deploy reads every content file before it
/// delivers a row and stops the delivery at the first it cannot use, after the template's tables and the templates
/// before it have deployed; a re-extraction in the other encoding, a one-word edit or a mistyped path is enough.
/// <list type="bullet">
/// <item><c>SS-DATA-001</c> (Error): the content is not in its declared <c>ContentEncoding</c>.</item>
/// <item><c>SS-DATA-002</c>: there is no file at the path, or the path leaves the template. An Error, or a Warning
/// when a <c>ShouldApplyExpression</c> gates the delivery, which reads the file only when the gate is true.</item>
/// <item><c>SS-DATA-003</c> (Warning): MySQL and MariaDB, a <c>TIME</c> value whose fraction has a sign of its own, as
/// DataTongs 2.8.0 wrote a negative one.</item>
/// <item><c>SS-DATA-004</c> (Error): the content is in its declared encoding, and is not a list of rows.</item>
/// <item><c>SS-DATA-005</c> (Error): a row has a value for a column whose type a delivery cannot write, or one for a binary column that is not Base64.</item>
/// </list>
/// </summary>
public sealed class DataDeliveryContentCheck : ISchemaCheck
{
    public const string Code = "SS-DATA-001";
    public const string MissingFileCode = "SS-DATA-002";
    public const string SignedFractionCode = "SS-DATA-003";
    public const string ShapeCode = "SS-DATA-004";
    public const string ValueCode = "SS-DATA-005";
    private const string Category = "DataDelivery";

    // A whole value, in a JSON string or an XML cell.
    private static readonly Regex SignedFraction = new(@"(?<=["">])-\d{2,3}:[0-5]\d:[0-5]\d\.-\d{1,6}(?=[""<])", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var file = ProductFileWrapper.GetFromFactory();
        foreach (var template in ctx.Templates)
        {
            var root = Path.GetDirectoryName(template.FilePath ?? "") ?? "";
            foreach (var table in template.Tables)
                foreach (var delivery in table.DataDeliveries)
                {
                    // MergeType None (or none at all) delivers nothing and reads no file.
                    if (string.IsNullOrWhiteSpace(delivery.MergeType) || delivery.MergeType.Equals("None", StringComparison.OrdinalIgnoreCase)) continue;
                    // A path that names a token is resolved at deploy time.
                    if (delivery.ContentFile?.Contains("{{") == true) continue;

                    var location = $"Template '{template.Name}' / Table '{table.Name}'";
                    var path = DataDeliveryProcessor.ResolveContentFilePath(root, delivery.ContentFile);
                    if (path == null || !file.Exists(path))
                    {
                        yield return Missing(location, delivery, path);
                        continue;
                    }

                    var content = file.ReadAllText(path) ?? "";
                    if (ctx.Platform.GetBasePlatform() == Platform.MySQL && SignedFraction.Matches(content) is { Count: > 0 } signed)
                        yield return new Finding(Severity.Warning, SignedFractionCode, Category, location,
                            $"'{delivery.ContentFile}' holds {signed.Count} TIME value{(signed.Count == 1 ? "" : "s")} with a sign in the fraction, such as '{signed[0].Value}'. " +
                            "DataTongs 2.8.0 wrote a negative TIME that way. Extract the data again.");

                    var holds = Shape(content);
                    // An unknown encoding is SS-JSON-001's to report; what the file holds cannot be judged against it.
                    if (!string.IsNullOrWhiteSpace(delivery.ContentEncoding) && !delivery.ContentEncoding.Equals("Json", StringComparison.OrdinalIgnoreCase)
                        && !delivery.ContentEncoding.Equals("Xml", StringComparison.OrdinalIgnoreCase)) continue;
                    var declared = string.Equals(delivery.ContentEncoding, "Xml", StringComparison.OrdinalIgnoreCase) ? "Xml" : "Json";
                    if (holds == null || string.Equals(holds, declared, StringComparison.OrdinalIgnoreCase))
                    {
                        if (DeliveredContent.ShapeProblem(content, declared == "Xml") is { } problem)
                            yield return new Finding(Severity.Error, ShapeCode, Category, location, $"'{delivery.ContentFile}' {problem} The deploy stops before it delivers any table.");
                        else if (DeliveredContent.ValueProblem(content, declared == "Xml", DeliveredTypes.Declared(ctx.Platform, table.Columns)) is { } lost)
                            yield return new Finding(Severity.Error, ValueCode, Category, location, $"'{delivery.ContentFile}' {lost} The deploy stops before it delivers any table.");
                        continue;
                    }

                    yield return new Finding(Severity.Error, Code, Category, location,
                        $"ContentEncoding is {declared} but '{delivery.ContentFile}' holds {holds.ToUpperInvariant()}. The deploy stops " +
                        "before it delivers any table. Set ContentEncoding to " +
                        $"{holds}, or extract the data again in {declared}.");
                }
        }
    }

    private static Finding Missing(string location, DataDelivery delivery, string path)
    {
        var gated = !string.IsNullOrWhiteSpace(delivery.ShouldApplyExpression);
        var what = path == null
            ? $"ContentFile '{delivery.ContentFile ?? ""}' does not name a file inside the template folder."
            : $"ContentFile '{delivery.ContentFile}' was not found at '{path}'.";
        var when = gated ? "When its ShouldApplyExpression is true, the deploy" : "The deploy";
        return new Finding(gated ? Severity.Warning : Severity.Error, MissingFileCode, Category, location,
            $"{what} {when} stops the data delivery here, after the template's tables have deployed. ContentFile is " +
            "relative to the folder that holds Template.json.");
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
