// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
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
        var rows = RowKeys(content, isXml);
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
        var rows = RowKeys(content, isXml);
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

    /// <summary>
    /// The rows of a file in which two rows may share their key; null where none do. <c>Own</c> have a key of their own, <c>Shared</c>
    /// share it and are told apart by their other columns, and <c>Alike</c> differ from another row in nothing but their
    /// <paramref name="references"/>. Each part names its rows' content, or is null without rows.
    /// </summary>
    internal static (string Own, string Shared, string Alike, string AllButAlike)? BySharedKey(string content, bool isXml, IReadOnlyCollection<string> columns, IReadOnlyCollection<string> references)
    {
        if (columns.Count == 0) return null;
        var rows = RowsOf(content, isXml);
        // A server can call two keys equal that are spelled differently. A row too many here costs a comparison; one too few is a wrong reference.
        var groups = Enumerable.Range(0, rows.Count).GroupBy(i => Joined(rows[i], columns, Folded), StringComparer.Ordinal).Where(g => g.Skip(1).Any()).ToList();
        if (groups.Count == 0) return null;
        var shared = groups.SelectMany(g => g).ToHashSet();
        var others = rows.SelectMany(r => r.Keys).Except(references, StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var alike = groups.SelectMany(g => g.GroupBy(i => Joined(rows[i], others, Number), StringComparer.Ordinal))
            .Where(g => g.Select(i => Joined(rows[i], references, Number)).Distinct(StringComparer.Ordinal).Skip(1).Any()).SelectMany(g => g).ToHashSet();
        var xml = isXml ? XmlRows(content) : null;
        var json = isXml ? null : MergeScriptHelper.SplitJsonArrayRows(JsonText.Minify(content.TrimStart('\uFEFF').Trim()));
        return (Part(i => !shared.Contains(i)), Part(i => shared.Contains(i) && !alike.Contains(i)), Part(alike.Contains), Part(i => !alike.Contains(i)));

        string Part(Func<int, bool> taken)
        {
            var part = Enumerable.Range(0, rows.Count).Where(taken).ToList();
            return part.Count == 0 ? null
                : isXml ? $"<rows>{string.Concat(part.Select(i => xml[i].ToString(SaveOptions.DisableFormatting)))}</rows>"
                : MergeScriptHelper.JsonArrayOf(part.Select(i => json[i]));
        }

        static string Joined(Dictionary<string, string> row, IEnumerable<string> names, Func<string, string> written) =>
            string.Join("\u0001", names.Select(n => row.TryGetValue(n, out var value) ? written(value) : "\u0000"));
    }

    private static List<XElement> XmlRows(string content) =>
        [.. XDocument.Load(new StringReader(content.TrimStart('\uFEFF').Trim()), LoadOptions.PreserveWhitespace).Root!.Elements()];

    // Each row's values by column, without those that are NULL.
    internal static List<Dictionary<string, string>> RowsOf(string content, bool isXml)
    {
        return isXml
            ? [.. XmlRows(content).Select(r => ByName(r.Elements().Select(c => ((string)c.Attribute("n"), c.Value))))]
            : [.. JsonText.ParseArray(content.TrimStart('\uFEFF').Trim()).Cast<JObject>().Select(r => ByName(r.Properties().Where(p => p.Value.Type != JTokenType.Null)
                .Select(p => (p.Name, p.Value.Type == JTokenType.String ? (string)p.Value : p.Value.ToString(Newtonsoft.Json.Formatting.None)))))];

        static Dictionary<string, string> ByName(IEnumerable<(string Name, string Value)> values)
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in values) row.TryAdd(name ?? "", value);
            return row;
        }
    }

    /// <summary>What to warn of where the table holds more rows of one key than the file: a delete by key keeps them all. Null when it does not.</summary>
    /// <param name="content">The rows, which a script can hold in parts.</param>
    /// <param name="held">The keys that more than one row of the table has, and how many have it.</param>
    internal static string MoreRowsThanTheFile(IEnumerable<string> content, bool isXml, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held, bool script = false)
    {
        if (held.Count == 0) return null;
        var delivered = ByHeldKey([.. content.SelectMany(c => RowsOf(c, isXml))], columns, held);
        // A key the file does not have goes with all its rows.
        var more = held.Select(h => (h.Key, h.Rows, File: delivered[StoredKey(h.Key)].LongCount())).Where(h => h.File > 0 && h.Rows > h.File).ToList();
        if (more.Count == 0) return null;
        var (key, rows, file) = more[0];
        var others = more.Count == 1 ? "" : $", and more rows of {more.Count - 1} other {(more.Count == 2 ? "key" : "keys")} too";
        return $"has {file} {(file == 1 ? "row" : "rows")} where {ShownKey(columns, key)}, " +
               $"and the table has {rows}{others}. The {(script ? "script" : "delivery")} deletes by the match columns, so it keeps them all. Add the column that tells such rows apart to " +
               (script ? "KeyColumns of the table in the DataTongs settings, and generate the script again." : "MatchColumns.");
    }

    // The indexes of the file's rows, by their key as the server would return it.
    private static ILookup<string, int> ByHeldKey(List<Dictionary<string, string>> rows, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held)
    {
        var types = columns.Select((_, i) => held.Select(h => h.Key[i]).FirstOrDefault(v => v is not null and not DBNull)).ToList();
        return Enumerable.Range(0, rows.Count).ToLookup(r => string.Join("\u0001", columns.Select((c, i) => rows[r].TryGetValue(c, out var value) ? AsStored(value, types[i]) : "\u0000")), StringComparer.Ordinal);
    }

    private static string StoredKey(object[] key) => string.Join("\u0001", key.Select(Stored));

    private static string ShownKey(IReadOnlyList<string> columns, object[] key) =>
        string.Join(" and ", columns.Select((c, i) => key[i] is null or DBNull ? $"{c} is NULL" : $"{c} = {Shown(key[i])}"));

    /// <summary>True when the file has one row, and no more, of one of the keys that several rows of the table have.</summary>
    internal static bool NamesSeveralRows(string content, bool isXml, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held) =>
        NamesSeveralRows([content], isXml, columns, held);

    /// <inheritdoc cref="NamesSeveralRows(string,bool,IReadOnlyList{string},IReadOnlyList{ValueTuple{object[],long}})"/>
    internal static bool NamesSeveralRows(IEnumerable<string> content, bool isXml, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held) =>
        held.Count > 0 && ByHeldKey([.. content.SelectMany(c => RowsOf(c, isXml))], columns, held) is var delivered && held.Any(h => delivered[StoredKey(h.Key)].Count() == 1);

    /// <summary>What is wrong with a script's data of which one row would be written into several rows of the table, with the keys of such rows; null when there is none.</summary>
    /// <param name="held">The keys that several rows of the table have, which differ from each other in a column the script updates.</param>
    internal static (string Problem, List<object[]> Keys)? OneRowForSeveral(IEnumerable<string> content, bool isXml, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held)
    {
        if (held.Count == 0) return null;
        var delivered = ByHeldKey([.. content.SelectMany(c => RowsOf(c, isXml))], columns, held);
        var several = held.Where(h => delivered[StoredKey(h.Key)].Count() == 1).ToList();
        if (several.Count == 0) return null;
        return ($"has 1 row where {ShownKey(columns, several[0].Key)}, and the table has {several[0].Rows}, which differ from each other{OthersToo(several.Count)}. The script would write that row's values into each of them. " +
                "Add the column that tells such rows apart to KeyColumns of the table in the DataTongs settings, and generate the script again.", [.. several.Select(h => h.Key)]);
    }

    private static string OthersToo(int several) => several == 1 ? "" : $", and {several - 1} other {(several == 2 ? "key has" : "keys have")} several such rows too";

    /// <summary>
    /// The content with each row that is the only one of such a key written twice, and what to warn of; null when there is none. Which of the
    /// table's rows such a row is, nothing says. Two rows of one key change none of them where the table holds the row, and are refused where it does not.
    /// </summary>
    /// <param name="held">The keys that several rows of the table have, which differ from each other in a delivered column.</param>
    /// <returns><c>Alone</c>: no other key of the file is in it twice. <c>Keys</c>: those of the rows written twice.</returns>
    internal static (string Content, string Warning, bool Alone, List<object[]> Keys)? WithRowsTwice(string content, bool isXml, IReadOnlyList<string> columns, IReadOnlyList<(object[] Key, long Rows)> held)
    {
        if (held.Count == 0) return null;
        var delivered = ByHeldKey(RowsOf(content, isXml), columns, held);
        var several = held.Where(h => delivered[StoredKey(h.Key)].Count() == 1).ToList();
        if (several.Count == 0) return null;
        var twice = several.Select(h => delivered[StoredKey(h.Key)].Single()).ToHashSet();
        var warning = $"has 1 row where {ShownKey(columns, several[0].Key)}, and the table has {several[0].Rows}, which differ from each other{OthersToo(several.Count)}. Nothing says which of them the file's row is, so none is changed: " +
                      "the delivery goes on where one of them is as the file has it, and is refused where none is. Add the column that tells such rows apart to MatchColumns.";
        return (isXml
                ? $"<rows>{string.Concat(XmlRows(content).SelectMany((r, i) => Enumerable.Repeat(r.ToString(SaveOptions.DisableFormatting), twice.Contains(i) ? 2 : 1)))}</rows>"
                : MergeScriptHelper.JsonArrayOf(MergeScriptHelper.SplitJsonArrayRows(JsonText.Minify(content.TrimStart('\uFEFF').Trim())).SelectMany((r, i) => Enumerable.Repeat(r, twice.Contains(i) ? 2 : 1))),
            warning, !RepeatsAKey(content, isXml, columns), [.. several.Select(h => h.Key)]);
    }

    /// <summary>The keys of <paramref name="held"/> that are not among <paramref name="keys"/>.</summary>
    internal static List<(object[] Key, long Rows)> WithoutKeys(IEnumerable<(object[] Key, long Rows)> held, IEnumerable<object[]> keys)
    {
        var without = keys.Select(StoredKey).ToHashSet(StringComparer.Ordinal);
        return [.. held.Where(h => !without.Contains(StoredKey(h.Key)))];
    }

    private static string Shown(object value) => value switch
    {
        byte[] b => Convert.ToBase64String(b),
        DateTime t => t.ToString(t.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset t => t.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    // A value as the server returns it, and one of the file as the server would return it, given a value of that column.
    private static string Stored(object value) => value switch
    {
        null or DBNull => "\u0000",
        bool b => b ? "1" : "0",
        byte[] b => Convert.ToBase64String(b),
        DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan => AsStored(Convert.ToString(value, CultureInfo.InvariantCulture), value),
        _ => Folded(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    private static string AsStored(string value, object like) => like switch
    {
        bool when bool.TryParse(value, out var b) => b ? "1" : "0",
        byte[] => string.Concat(value.Where(c => !char.IsWhiteSpace(c))),
        DateTime or DateOnly when DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) => time.Ticks.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) => time.UtcTicks.ToString(CultureInfo.InvariantCulture),
        TimeSpan or TimeOnly when TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time) => time.Ticks.ToString(CultureInfo.InvariantCulture),
        _ => Folded(value)
    };

    private static string Number(string value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number.ToString("G29", CultureInfo.InvariantCulture) : value;

    // Without case, accents, width and trailing spaces.
    internal static string Folded(string value) =>
        string.Concat(Number(value).Replace("\u00DF", "ss", StringComparison.Ordinal).Normalize(System.Text.NormalizationForm.FormKD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Control or UnicodeCategory.Format))).ToUpperInvariant().TrimEnd();

    /// <summary>True when there are rows and none of them has a column: each is delivered as a row of NULLs.</summary>
    internal static bool IsOnlyEmptyRows(string content, bool isXml) => RowKeys(content, isXml) is { Count: > 0 } rows && rows.TrueForAll(r => r.Named == 0);

    private static string Where(List<(int Named, HashSet<string> Carried)> rows, Predicate<(int Named, HashSet<string> Carried)> wrong)
    {
        var first = rows.FindIndex(wrong);
        var more = first < 0 ? 0 : rows.FindAll(wrong).Count - 1;
        return first < 0 ? null : $"in row {first + 1}{(more == 0 ? "" : $" and in {more} more")}";
    }

    // For each row, how many columns it names, and which of them it has a value for: a null for a key is no key either.
    private static List<(int Named, HashSet<string> Carried)> RowKeys(string content, bool isXml) => isXml
        ? [.. XDocument.Load(new StringReader(content.TrimStart('\uFEFF').Trim()), LoadOptions.PreserveWhitespace).Root!.Elements().Select(r => r.Elements().Select(c => (string)c.Attribute("n")).ToList()).Select(n => (n.Count, Set(n)))]
        : JsonRowFacts.Of(content).Rows;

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
