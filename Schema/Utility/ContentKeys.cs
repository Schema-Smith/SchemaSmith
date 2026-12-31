// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// The keys of a content file against the columns of its table. Every engine reads a JSON key and an XML attribute value
/// exactly, so a key spelled in another case than its column was read as no value and the column was set to NULL.
/// </summary>
public static class ContentKeys
{
    private const string SridSuffix = ".STSrid";

    /// <summary>
    /// The content with each key written as its column is spelled: the exact column where there is one, else the only one
    /// that differs in case alone. A key that fits no column is left as it is, and nothing but keys is changed.
    /// </summary>
    /// <exception cref="DataException">A key fits several columns, or two keys of one row fit one.</exception>
    public static string Align(string content, bool isXml, IReadOnlyCollection<string> columns, string table)
    {
        if (string.IsNullOrWhiteSpace(content) || columns == null || columns.Count == 0) return content;
        var resolver = new Resolver(columns, table);
        return isXml ? AlignXml(content, resolver) : AlignJson(content, resolver);
    }

    /// <summary>The names spelled as their columns are, where one column fits.</summary>
    public static IEnumerable<string> Align(IEnumerable<string> names, IReadOnlyCollection<string> columns, string table)
    {
        var resolver = new Resolver(columns ?? [], table);
        return names.Select(resolver.ColumnOf);
    }

    /// <summary>The content with each key cut as PostgreSQL cuts the column's name.</summary>
    /// <param name="spatial">The stored names of the table's spatial columns, whose SRID has a key of its own.</param>
    /// <exception cref="DataException">Two keys of one row are cut to the same name.</exception>
    internal static string AsPostgreSqlStores(string content, bool isXml, string table, IEnumerable<string> spatial)
    {
        if (string.IsNullOrWhiteSpace(content)) return content;
        var shapes = spatial.ToHashSet(StringComparer.Ordinal);
        var resolver = new Resolver([], table, key =>
            key.EndsWith(SridSuffix, StringComparison.Ordinal) && PostgreSqlStoredNames.Of(key[..^SridSuffix.Length]) is var column && shapes.Contains(column)
                ? column + SridSuffix
                : PostgreSqlStoredNames.Of(key));
        return isXml ? AlignXml(content, resolver) : AlignJson(content, resolver);
    }

    /// <summary>Refuses content that a script reads by exact key, where a key differs from a column only in case.</summary>
    /// <param name="otherKeys">Keys that name something else, whatever column they resemble.</param>
    /// <exception cref="DataException">Names the first such key.</exception>
    internal static void RefuseMisspelled(string content, bool isXml, IReadOnlyCollection<string> columns, IReadOnlyCollection<string> otherKeys, string file)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        var spelled = columns.Concat(columns.Select(c => c + SridSuffix)).ToList();
        var known = spelled.Concat(otherKeys).ToHashSet(StringComparer.Ordinal);
        var byName = spelled.ToLookup(c => c, StringComparer.InvariantCultureIgnoreCase);
        var rows = isXml ? XmlRowKeys(content) : RowKeys(content)?.Select(row => row.Select(k => k.Name));
        var number = 0;
        foreach (var row in rows ?? [])
        {
            number++;
            if (row.FirstOrDefault(k => !known.Contains(k) && byName.Contains(k)) is not { } key) continue;
            var column = byName[key].First();
            throw new DataException($"{file} has the key '{key}' in row {number}, and this merge script reads it only as '{column}', as the column was spelled when " +
                                    $"DataTongs wrote the script. Its value would not reach the table. No row was changed. Spell the key '{column}', or " +
                                    "generate the script again if the column was renamed.");
        }
    }

    private static IEnumerable<IEnumerable<string>> XmlRowKeys(string content)
    {
        try
        {
            return XDocument.Parse(content.TrimStart('\uFEFF')).Descendants("row")
                .Select(row => row.Elements("c").Select(c => c.Attribute("n")?.Value).Where(n => !string.IsNullOrEmpty(n)));
        }
        catch (XmlException)
        {
            return null;   // the server names what is wrong with it
        }
    }

    /// <summary>Refuses a delivery that would write no column, where the server's own error names neither the table nor the cause.</summary>
    /// <param name="keys">The keys the content's rows carry; null where they are not known.</param>
    /// <exception cref="DataException">The table has no column to write, or no key names one.</exception>
    internal static void RefuseNoColumn(Platform platform, IReadOnlyCollection<string> keys, IReadOnlyCollection<string> columns, string table)
    {
        var folded = platform == Platform.SqlServer
            ? " A letter the database's code page cannot hold is stored as '?' or a look-alike, so a name with one is not found by the name the package gives it."
            : "";
        if (columns.Count == 0)
        {
            if (platform.GetBasePlatform() == Platform.MySQL) return;   // refused by name where its script is built
            throw new DataException($"the table {table} was not found, or has no column a delivery can write.{folded}");
        }
        if (keys == null || keys.Any(columns.Contains)) return;
        throw new DataException($"the content file for {table} has no key that names one of the table's columns, so there is nothing to deliver. " +
                                $"Keys: {Listed(keys)}. Columns: {Listed(columns)}.{folded}");

        static string Listed(IReadOnlyCollection<string> names) =>
            names.Count == 0 ? "none" : string.Join(", ", names.Take(10).Select(n => $"'{n}'")) + (names.Count > 10 ? ", ..." : "");
    }

    /// <summary>The names of a table's columns as the catalog spells them; none where the table does not exist.</summary>
    public static IReadOnlyCollection<string> ColumnNames(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName)
    {
        if (platform.GetBasePlatform() == Platform.MySQL)
            return MergeScriptHelper.GetColumnInfoMySql(cmd, schemaOrDb, tableName, excludeAutoIncrement: false).Select(c => c.Name).ToList();
        MergeScriptHelper.BindIdentifierParameters(cmd, ("@schema", Identifier.Unwrap(schemaOrDb.Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        cmd.CommandText = platform.GetBasePlatform() == Platform.SqlServer
            ? "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table"
            : "SELECT column_name FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table";
        var names = new List<string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) names.Add(reader.GetString(0));
        cmd.Parameters.Clear();
        return names;
    }

    private sealed class Resolver
    {
        private readonly HashSet<string> _exact;
        private readonly ILookup<string, string> _byName;
        private readonly string _table;
        private readonly Func<string, string> _stored;

        public Resolver(IReadOnlyCollection<string> columns, string table, Func<string, string> stored = null)
        {
            _table = table;
            _stored = stored;
            // A spatial column's SRID is written beside it under "<column>.STSrid".
            _exact = columns.Concat(columns.Select(c => c + SridSuffix)).ToHashSet(StringComparer.Ordinal);
            _byName = _exact.ToLookup(c => c, StringComparer.InvariantCultureIgnoreCase);
        }

        public string ColumnOf(string key)
        {
            if (_stored != null) return _stored(key);
            if (_exact.Contains(key)) return key;
            var fits = _byName[key].ToList();
            if (fits.Count > 1)
                throw new DataException($"the content file for {_table} has the key '{key}', which fits more than one column: " +
                                        $"{string.Join(", ", fits.Select(f => $"'{f}'"))}. Spell the key exactly as its column is.");
            return fits.Count == 1 ? fits[0] : key;
        }

        /// <summary>Whether the key is written as it is.</summary>
        public bool Keeps(string key) => _stored != null ? _stored(key) == key : _exact.Contains(key) || !_byName.Contains(key);

        /// <summary>The columns of one row's keys, in order.</summary>
        public List<string> Row(IReadOnlyList<string> keys, int row)
        {
            var columns = keys.Select(ColumnOf).ToList();
            foreach (var same in columns.Select((column, i) => (Column: column, Key: keys[i])).GroupBy(p => p.Column, StringComparer.Ordinal))
            {
                var spellings = same.Select(p => p.Key).Distinct(StringComparer.Ordinal).ToList();
                if (spellings.Count > 1)
                    throw new DataException($"row {row} of the content file for {_table} has more than one key for column '{same.Key}': " +
                                            $"{string.Join(", ", spellings.Select(s => $"'{s}'"))}. Keep one of them.");
            }
            return columns;
        }
    }

    private static string AlignXml(string content, Resolver resolver)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(content.TrimStart('\uFEFF'), LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return content;   // the delivery names what is wrong with it
        }

        var changed = false;
        var number = 0;
        foreach (var row in document.Descendants("row"))
        {
            number++;
            var cells = row.Elements("c").Select(c => c.Attribute("n")).Where(n => !string.IsNullOrEmpty(n?.Value)).ToList();
            var columns = resolver.Row(cells.Select(n => n.Value).ToList(), number);
            for (var i = 0; i < cells.Count; i++)
            {
                if (cells[i].Value == columns[i]) continue;
                cells[i].Value = columns[i];
                changed = true;
            }
        }
        return changed ? Written(document) : content;
    }

    internal static string Written(XDocument document)
    {
        // A carriage return in a value is written as a character reference; written raw, it would be read back as a line feed.
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize }))
            document.Save(writer);
        return text.ToString();
    }

    // On the text, not by parsing and writing it back, so every value keeps its digits and escapes as written.
    private static string AlignJson(string content, Resolver resolver)
    {
        if (IsAligned(content, resolver)) return content;
        var rows = RowKeys(content);
        if (rows == null) return content;
        StringBuilder aligned = null;
        var copied = 0;
        var number = 0;
        foreach (var row in rows)
        {
            var columns = resolver.Row(row.Select(k => k.Name).ToList(), ++number);
            for (var i = 0; i < columns.Count; i++)
            {
                var (start, end, name) = row[i];
                if (name == columns[i]) continue;
                aligned ??= new StringBuilder(content.Length + 16);
                aligned.Append(content, copied, start - copied).Append(JsonConvert.ToString(columns[i]));
                copied = end;
            }
        }
        return aligned == null ? content : aligned.Append(content, copied, content.Length - copied).ToString();
    }

    private static bool IsAligned(string content, Resolver resolver)
    {
        try
        {
            return JsonRowFacts.Of(content).Names.All(resolver.Keeps);
        }
        catch (JsonException)
        {
            return false;   // one object without an array, or text the delivery names what is wrong with
        }
    }

    /// <summary>JSON content with the line breaks taken out of its Base64 values: OPENJSON refuses one that holds a line break.</summary>
    internal static string WithoutBase64LineBreaks(string content, ISet<string> binary)
    {
        if (binary.Count == 0 || RowKeys(content) is not { } rows) return content;
        StringBuilder joined = null;
        var copied = 0;
        foreach (var (_, end, name) in rows.SelectMany(r => r))
        {
            if (!binary.Contains(name)) continue;
            var start = content.IndexOf(':', end) + 1;
            while (char.IsWhiteSpace(content[start])) start++;
            if (content[start] != '"') continue;
            var stop = start + 1;
            while (content[stop] != '"') stop += content[stop] == '\\' ? 2 : 1;
            var value = KeyName(content, start, stop);
            var written = DeliveredContent.WithoutLineBreaks(value);
            if (written.Length == value.Length) continue;
            joined ??= new StringBuilder(content.Length);
            joined.Append(content, copied, start - copied).Append(JsonConvert.ToString(written));
            copied = stop + 1;
        }
        return joined == null ? content : joined.Append(content, copied, content.Length - copied).ToString();
    }

    // The keys of each object the outer array holds, with where each stands in the text; null for text that is not JSON.
    // SQL Server reads one object without an array as one row.
    private static IEnumerable<List<(int Start, int End, string Name)>> RowKeys(string content) =>
        JsonText.IsJson(content.TrimStart('\uFEFF')) ? RowKeys(content, NextToken(content, content[0] == '\uFEFF' ? 1 : 0) == '{' ? 1 : 2) : null;

    // One row at a time: a file can hold a million.
    private static IEnumerable<List<(int Start, int End, string Name)>> RowKeys(string content, int depth)
    {
        List<(int, int, string)> row = null;
        var open = new Stack<char>();
        for (var i = 0; i < content.Length; i++)
        {
            switch (content[i])
            {
                case '[' or '{':
                    open.Push(content[i]);
                    if (content[i] == '{' && open.Count == depth) row = [];
                    break;
                case ']' or '}':
                    if (content[i] == '}' && open.Count == depth) yield return row;
                    open.Pop();
                    break;
                case '"':
                    var start = i++;
                    while (content[i] != '"') i += content[i] == '\\' ? 2 : 1;
                    if (open.Count == depth && open.Peek() == '{' && NextToken(content, i + 1) == ':')
                        row!.Add((start, i + 1, KeyName(content, start, i)));
                    break;
            }
        }
    }

    private static string KeyName(string content, int start, int end) =>
        content.IndexOf('\\', start, end - start) < 0
            ? content.Substring(start + 1, end - start - 1)
            : JsonConvert.DeserializeObject<string>(content.Substring(start, end + 1 - start), JsonText.Settings());

    private static char NextToken(string content, int from)
    {
        while (from < content.Length && char.IsWhiteSpace(content[from])) from++;
        return from < content.Length ? content[from] : '\0';
    }
}
