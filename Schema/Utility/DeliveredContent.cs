// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using Schema.Delivery;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// What a content file has to hold before any of it is delivered. The engines read another shape as no rows, or as a row
/// of NULLs, each in its own way and without an error, and a deleting delivery then emptied the table.
/// </summary>
internal static class DeliveredContent
{
    private const string JsonRule = "an array of objects, one for each row. A table without rows is written as [].";
    private const string XmlRule = "the root <rows>, without a namespace, and in it only <row> elements that hold <c n=\"column\"> elements. " +
                                   "A table without rows is written as <rows></rows>.";

    /// <summary>What is wrong with the content's shape, to follow the file's name in a sentence; null when it is a list of rows.</summary>
    /// <param name="inScript">The content is written in a script, so there is no content file to speak of.</param>
    internal static string ShapeProblem(string content, bool isXml, bool inScript = false)
    {
        var text = (content ?? "").TrimStart('\uFEFF').Trim();
        var found = text.Length == 0 ? "is empty" : isXml ? XmlProblem(text) : JsonProblem(text);
        return found == null ? null
            : $"{found}; {(inScript ? "it" : isXml ? "an Xml content file" : "a Json content file")} {(inScript ? "has to " : "")}" +
              (isXml ? $"{(inScript ? "have" : "has")} {XmlRule}" : $"{(inScript ? "be" : "is")} {JsonRule}");
    }

    /// <summary>The first null for one of the columns, as <see cref="ShapeProblem"/> says it, or null when there is none.</summary>
    /// <param name="json">Content that is a list of rows.</param>
    internal static string NullProblem(string json, IReadOnlySet<string> columns)
    {
        var row = 0;
        foreach (var values in JsonText.ParseArray(json.TrimStart('\uFEFF').Trim()).Cast<JObject>())
        {
            row++;
            if (values.Properties().FirstOrDefault(p => p.Value.Type == JTokenType.Null && columns.Contains(p.Name)) is { } found)
                return $"has a null for column '{found.Name}', in row {row}";
        }
        return null;
    }

    /// <summary>
    /// The first value that would not reach the table as it is written, as <see cref="ShapeProblem"/> says it: one for a column a
    /// delivery cannot write, or one for a binary column that is not Base64. Null when there is none.
    /// </summary>
    /// <param name="content">Content that is a list of rows.</param>
    internal static string ValueProblem(string content, bool isXml, DeliveredTypes types, bool inScript = false)
    {
        if (types.Unwritable.Count == 0 && types.Binary.Count == 0) return null;
        var row = 0;
        var wrong = (Column: (string)null, Row: 0, More: 0);
        foreach (var values in Values(content.TrimStart('\uFEFF').Trim(), isXml))
        {
            row++;
            foreach (var (column, text) in values)
            {
                if (types.Unwritable.TryGetValue(column, out var type))
                    return $"has a value for column '{column}', whose type {type} a delivery cannot write, in row {row}. " +
                           $"Remove the value from the {(inScript ? "data" : "file")} and set the column in {(inScript ? "another" : "a")} script.";
                if (!types.Binary.Contains(column) || (wrong.Column != null && wrong.Column != column) || IsBase64(text)) continue;
                wrong = wrong.Column == null ? (column, row, 0) : wrong with { More = wrong.More + 1 };
            }
        }
        return wrong.Column == null ? null
            : $"has a value for the binary column '{wrong.Column}' that is not Base64, in row {wrong.Row}{(wrong.More == 0 ? "" : $" and in {wrong.More} more")}. " +
              "Binary values are written as Base64, not as 0x and hexadecimal digits.";
    }

    /// <summary>
    /// What is wrong with the rows for the table they go to, as <see cref="ShapeProblem"/> says it: rows without a column, or a row without a
    /// value for a column it is found by. Null when there is nothing.
    /// </summary>
    /// <param name="content">Content that is a list of rows.</param>
    internal static string RowProblem(string content, bool isXml, Platform platform, RowNeeds needs, bool inScript = false)
    {
        var rows = RowKeys(content.TrimStart('\uFEFF').Trim(), isXml);
        if (rows.Count == 0) return null;
        var after = $" {(inScript ? "Generate the script again from the table" : "Restore the file from version control, or extract the table again")}.";
        // Only Xml, and SQL Server's Json, leave a NULL out. The others write it, so there a row without a column was never read from a table.
        if (!isXml && platform.GetBasePlatform() != Platform.SqlServer && rows.TrueForAll(r => r.Named == 0))
            return $"holds {rows.Count} row(s), and none of them has a column.{after}";
        if (needs.NotNull.Count == 0) return null;
        if (Where(rows, r => r.Named == 0) is { } empty)
            return $"has no column at all {empty}, and the table has columns that cannot be NULL.{after}";
        foreach (var column in needs.Match.Where(needs.NotNull.Contains))
        {
            // Left out of every row, the server fills it and every row is new. The MERGE of the other engines fails on a column its source lacks.
            if (platform.GetBasePlatform() == Platform.MySQL && needs.Filled.Contains(column) && !rows.Exists(r => r.Carried.Contains(column))) continue;
            if (Where(rows, r => !r.Carried.Contains(column)) is { } missing)
                return $"has no value for '{column}' (missing or null), which its rows are matched by and which cannot be NULL, {missing}.{after}";
        }
        return null;
    }

    /// <summary>What is wrong with a script that finds its rows by <paramref name="columns"/> with a plain =, or null: a row whose key is NULL would be stored again by each run.</summary>
    internal static string NullKeyProblem(string content, bool isXml, IEnumerable<string> columns)
    {
        var matched = columns.ToList();
        if (matched.Count == 0) return null;
        var rows = RowKeys(content.TrimStart('\uFEFF').Trim(), isXml);
        return matched.Select(column => Where(rows, r => !r.Carried.Contains(column)) is { } missing
            ? $"has no value for '{column}' (missing or null) {missing}, and the script finds a row by that column with a plain =, which a NULL never equals: each run would store such a row again, or delete it and store it anew."
            : null).FirstOrDefault(p => p != null);
    }

    /// <summary>True when two rows spell the same text in every one of the columns; one the server calls equal to another is not found.</summary>
    internal static bool RepeatsAKey(string content, bool isXml, IReadOnlyCollection<string> columns)
    {
        var text = content.TrimStart('\uFEFF').Trim();
        var keys = isXml
            ? XDocument.Load(new StringReader(text), LoadOptions.PreserveWhitespace).Root!.Elements().Select(r => columns.Select(k => r.Elements().FirstOrDefault(c => Is((string)c.Attribute("n"), k))?.Value))
            : JsonText.ParseArray(text).Cast<JObject>().Select(r => columns.Select(k => r.Properties().FirstOrDefault(p => Is(p.Name, k)) is { Value: { Type: not JTokenType.Null } value } ? value.ToString() : null));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return columns.Count > 0 && keys.Any(k => !seen.Add(string.Join("\u0001", k.Select(v => v ?? "\u0000"))));

        static bool Is(string name, string column) => string.Equals(name, column, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when there are rows and none of them has a column: each is delivered as a row of NULLs.</summary>
    internal static bool IsOnlyEmptyRows(string content, bool isXml) => RowKeys(content.TrimStart('\uFEFF').Trim(), isXml) is { Count: > 0 } rows && rows.TrueForAll(r => r.Named == 0);

    private static string Where(List<(int Named, HashSet<string> Carried)> rows, Predicate<(int Named, HashSet<string> Carried)> wrong)
    {
        var first = rows.FindIndex(wrong);
        var more = first < 0 ? 0 : rows.FindAll(wrong).Count - 1;
        return first < 0 ? null : $"in row {first + 1}{(more == 0 ? "" : $" and in {more} more")}";
    }

    // For each row, how many columns it names, and which of them it has a value for: a null for a key is no key either.
    private static List<(int Named, HashSet<string> Carried)> RowKeys(string text, bool isXml) => isXml
        ? [.. XDocument.Load(new StringReader(text), LoadOptions.PreserveWhitespace).Root!.Elements().Select(r => r.Elements().Select(c => (string)c.Attribute("n")).ToList()).Select(n => (n.Count, Set(n)))]
        : [.. JsonText.ParseArray(text).Cast<JObject>().Select(r => (r.Count, Set(r.Properties().Where(p => p.Value.Type != JTokenType.Null).Select(p => p.Name))))];

    private static HashSet<string> Set(IEnumerable<string> names) => names.ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Each row's values with the name of their column; the text is null for a Json value that is not a string.
    private static IEnumerable<IEnumerable<(string Column, string Text)>> Values(string text, bool isXml) => isXml
        ? XDocument.Load(new StringReader(text), LoadOptions.PreserveWhitespace).Root!.Elements().Select(r => r.Elements().Select(c => ((string)c.Attribute("n"), c.Value)))
        : JsonText.ParseArray(text).Select(r => ((JObject)r).Properties().Where(p => p.Value.Type != JTokenType.Null)
            .Select(p => (p.Name, p.Value.Type == JTokenType.String ? (string)p.Value : null)));

    // The engines do not agree on text that only resembles Base64: each reads some of it as NULL or as other bytes. So it has to be
    // what an encoder writes, line breaks apart.
    private static bool IsBase64(string text)
    {
        if (text == null) return false;
        var written = WithoutLineBreaks(text);
        var bytes = new byte[written.Length / 4 * 3];
        return Convert.TryFromBase64String(written, bytes, out var length) && Convert.ToBase64String(bytes, 0, length) == written;
    }

    internal static string WithoutLineBreaks(string base64) => base64.AsSpan().IndexOfAny(" \t\r\n") < 0 ? base64 : string.Concat(base64.Where(c => c is not (' ' or '\t' or '\r' or '\n')));

    private static string JsonProblem(string text)
    {
        if (text[0] == '<') return "holds Xml, and its ContentEncoding is Json";
        try
        {
            using var document = JsonDocument.Parse(JsonText.EscapeLoneSurrogates(text), new JsonDocumentOptions { MaxDepth = 1000 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return root.ValueKind switch
                {
                    JsonValueKind.Object => "holds one Json object",
                    JsonValueKind.Null => "holds null",
                    _ => "holds a single value",
                };
            var row = 0;
            foreach (var element in root.EnumerateArray())
            {
                row++;
                if (element.ValueKind != JsonValueKind.Object) return $"holds, in row {row}, a value that is not an object";
            }
            return null;
        }
        catch (JsonException e)
        {
            return $"holds text that is not valid Json (line {e.LineNumber + 1})";
        }
    }

    private static string XmlProblem(string text)
    {
        if (text[0] is '[' or '{') return "holds Json, and its ContentEncoding is Xml";
        XElement root;
        try
        {
            root = XDocument.Load(new StringReader(text), LoadOptions.PreserveWhitespace).Root;
        }
        catch (XmlException e)
        {
            return $"holds text that is not valid Xml (line {e.LineNumber})";
        }
        if (root!.Name.LocalName != "rows") return $"has the root element <{root.Name.LocalName}>";
        if (root.DescendantsAndSelf().Any(e => e.Name.Namespace != XNamespace.None)) return "has a namespace";
        if (HasText(root)) return "has text outside a <row>";
        var row = 0;
        foreach (var element in root.Elements())
        {
            if (element.Name.LocalName != "row") return $"has the element <{element.Name.LocalName}> in <rows>";
            row++;
            if (HasText(element) || element.Elements().Any(c => c.Name.LocalName != "c" || string.IsNullOrEmpty((string)c.Attribute("n")) || c.HasElements))
                return $"holds, in row {row}, something other than <c n=\"column\">";
        }
        return null;
    }

    private static bool HasText(XElement element) => element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value));
}
