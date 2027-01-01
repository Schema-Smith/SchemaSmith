// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Configuration;
using Schema.Domain;
using Schema.Delivery;
using Schema.Isolators;

namespace Schema.Utility;

/// <summary>
/// Generates platform-aware data delivery merge scripts.
/// SQL Server uses MERGE; PostgreSQL uses MERGE from 15 and, below it, an UPDATE then an INSERT ... WHERE NOT EXISTS;
/// MySQL and MariaDB use INSERT ... ON DUPLICATE KEY UPDATE.
/// </summary>
public static class MergeScriptHelper
{
    // ---- Delivery-scoped catalog memo ----
    //
    // Building one table's merge script reads INFORMATION_SCHEMA twice, and GetColumnInfoMySql has six
    // call sites, so a single table was read roughly four times over. Measured on the 11-table Chinook
    // demo: of 132 INFORMATION_SCHEMA reads in a no-op quench, 86 -- 65% -- were those two queries. On
    // MySQL and MariaDB that is not a cheap repeat: every INFORMATION_SCHEMA query materialises to a
    // DISK-based temporary table, unconditionally, so the lever is FEWER reads rather than faster ones.
    //
    // WHY THIS IS SOUND, and the limit that makes it so. SchemaSmith's catalog reads are point-in-time
    // over a catalog the quench itself mutates, so a global snapshot would be wrong. This memo is not
    // one: it lives only for the duration of a single data-delivery pass, which performs DML and no DDL
    // -- the user's own table-data scripts run AFTER DeliverTables returns, and delivery itself only
    // inserts and updates rows. Outside a scope there is no caching at all, so every other phase behaves
    // exactly as before.
    //
    // ThreadStatic rather than a shared dictionary: work units run in parallel on their own threads and
    // against their own connections, and one unit's catalog must never answer for another's.
    [ThreadStatic]
    private static Dictionary<string, object> _catalogMemo;

    /// <summary>
    /// Opens a scope in which repeated catalog reads for the same table are answered once. Only valid
    /// around a run that performs no DDL -- see the note on <see cref="MergeScriptHelper"/>. Disposing
    /// discards the memo; nested scopes are safe and the outermost one owns the lifetime.
    /// </summary>
    public static IDisposable BeginCatalogScope() => CatalogScope.Begin();

    // Open and close are STATIC members of the scope type, not its constructor and Dispose body: the
    // analyzers refuse a static field assigned in a constructor (S3010) or written from an instance
    // member (S2696), and they are right that either reads as a surprise. The scope object itself carries
    // only the "am I the outermost" flag, so a nested scope disposing cannot tear down the outer one's
    // memo.
    private sealed class CatalogScope : IDisposable
    {
        private readonly bool _owns;

        private CatalogScope(bool owns) => _owns = owns;

        internal static CatalogScope Begin()
        {
            var owns = _catalogMemo == null;
            if (owns) _catalogMemo = new Dictionary<string, object>(StringComparer.Ordinal);
            return new CatalogScope(owns);
        }

        private static void Close() => _catalogMemo = null;

        public void Dispose()
        {
            if (_owns) Close();
        }
    }

    private static T Memoized<T>(string key, Func<T> read) where T : class
    {
        if (_catalogMemo == null) return read();
        if (_catalogMemo.TryGetValue(key, out var cached)) return (T)cached;
        var value = read();
        _catalogMemo[key] = value;
        return value;
    }
    // SQL Server types that cannot be represented in JSON or compared reliably
    internal const string SqlServerUnsupportedTypeFilter = "AND c.DATA_TYPE NOT IN ('sql_variant', 'rowversion', 'timestamp')";

    // Graph node and edge tables (2017+) carry internal columns that cannot be selected or inserted: hidden ones
    // (graph_id_..., from_id_...) and visible pseudo columns ($node_id_..., $from_id_...). sys.columns.graph_type would
    // name them but does not exist before 2017, and naming it fails the query there. OBJECTPROPERTYEX's IsNode and IsEdge
    // return NULL on 2017, so a graph table is recognised by the hidden graph_id_ column every one carries. A hidden
    // temporal period column goes too -- it cannot be inserted either.
    public const string SqlServerGraphColumnFilter =
        "AND ISNULL(COLUMNPROPERTY(sc.[object_id], sc.[name], 'IsHidden'), 0) = 0 " +
        "AND NOT (sc.[name] LIKE '$%' AND " + SqlServerIsGraphTablePrefix + "sc.[object_id]" + SqlServerIsGraphTableSuffix + ") ";

    public static string SqlServerIsGraphTable(string objectIdExpression) =>
        SqlServerIsGraphTablePrefix + objectIdExpression + SqlServerIsGraphTableSuffix;

    private const string SqlServerIsGraphTablePrefix = "EXISTS (SELECT 1 FROM sys.columns g WHERE g.[object_id] = ";
    private const string SqlServerIsGraphTableSuffix =
        " AND g.[name] LIKE 'graph[_]id[_]%' AND COLUMNPROPERTY(g.[object_id], g.[name], 'IsHidden') = 1)";

    // PostgreSQL types that cannot be represented in JSON or compared reliably.
    // Note: 'point' and 'polygon' are NOT excluded — they overlap with PostGIS types.
    internal const string PostgreSqlUnsupportedTypeFilter =
        "AND c.udt_name NOT IN ('tsvector', 'tsquery', 'money', 'box', 'circle', 'line', 'lseg', 'path')" +
        "\n    AND NOT EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace" +
        "\n                    WHERE t.typname = c.udt_name AND n.nspname = c.udt_schema AND t.typtype = 'c')";

    /// <summary>
    /// Extracts the union of all property names from a JSON array string.
    /// Returns null if the data is empty/null (caller should include all columns).
    /// </summary>
    // The body of a SQL Server N'' literal holding delivered data. N, because a plain literal is converted to the
    // database code page and every character outside it arrives as '?'. A leading XML declaration is dropped: an N''
    // string is UTF-16, and a declaration naming another encoding fails the cast to XML ("unable to switch the encoding").
    internal static string SqlServerDataLiteralBody(string tableData, bool isXml)
    {
        if (tableData == null) return null;
        if (isXml) tableData = LeadingXmlDeclaration.Replace(tableData, "");
        return tableData.Replace("'", "''");
    }

    // The content with its keys spelled as the table's columns are, and the columns it delivers: those a row carries, and
    // those a declared column list names, which every row holds as NULL. No list for a tokenized script, whose data comes
    // when it runs and may hold any column, or for content without rows: every column is delivered.
    internal static (string Data, HashSet<string> Keys) AlignContent(string tableData, bool isXml, bool tokenizeScripts, string declaredColumns, bool declaredColumnsOnly,
        Platform platform, string tableName, IReadOnlyCollection<string> columnNames)
    {
        if (tokenizeScripts && !declaredColumnsOnly) return (tableData, null);
        if (!tokenizeScripts) tableData = ContentKeys.Align(tableData, isXml, columnNames, tableName);
        var keys = isXml ? GetXmlDataKeys(tableData) : GetJsonDataKeys(tableData);
        if (keys != null && !string.IsNullOrWhiteSpace(declaredColumns))
            keys.UnionWith(ContentKeys.Align(DeclaredColumnNames(declaredColumns, platform), columnNames, tableName));
        ContentKeys.RefuseNoColumn(platform, keys, columnNames, tableName);
        return (tableData, keys);
    }

    /// <summary>
    /// The data's literal for a script DataTongs writes. SchemaQuench replaces tokens anywhere in a script, so a pair of
    /// braces in the data is written apart, and the server puts it together again.
    /// </summary>
    internal static string DataLiteral(string literal, string prefix, bool inScriptFile)
    {
        if (!inScriptFile || !literal.Contains("{{", StringComparison.Ordinal)) return literal;
        var apart = "~";
        while (literal.Contains("{" + apart, StringComparison.Ordinal)) apart += "~";
        return $"REPLACE({BracePair.Replace(literal, "{" + apart)}, {prefix}'{{{apart}', {prefix}'{{')";
    }

    // Each brace that another follows, so that three in a row leave no pair either.
    private static readonly Regex BracePair = new(@"\{(?=\{)", RegexOptions.CultureInvariant);

    internal static string ContentMark(string contentFileToken, bool tokenized, string tableData, bool isXml, string declaredColumns, Platform platform, IEnumerable<string> columns)
    {
        if (contentFileToken == null) return "";
        var written = (isXml ? GetXmlDataKeys(tableData) : GetJsonDataKeys(tableData)) ?? [];
        if (!string.IsNullOrWhiteSpace(declaredColumns)) written.UnionWith(DeclaredColumnNames(declaredColumns, platform));
        return GeneratedScriptContent.MarkFor(contentFileToken, tokenized, columns.ToList(), written);
    }

    private static readonly System.Text.RegularExpressions.Regex LeadingXmlDeclaration =
        new(@"^\uFEFF?\s*<\?xml\s[^?]*\?>", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static HashSet<string> GetJsonDataKeys(string tableData)
    {
        if (string.IsNullOrWhiteSpace(tableData)) return null;
        try
        {
            var rows = JsonRowFacts.Of(tableData);
            return rows.HoldsOther || rows.Names.Count == 0 ? null : rows.Names.ToHashSet(StringComparer.Ordinal);
        }
        catch
        {
            return null; // If parsing fails, include all columns
        }
    }

    // B1: the XML-delivery analogue of GetJsonDataKeys. The delivery XML shape is
    // <rows><row><c n="ColName">value</c>…</row></rows>, so the "keys present in the data" are the
    // distinct <c> @n attribute values. Returns null (include all columns) on empty/unparseable input.
    internal static HashSet<string> GetXmlDataKeys(string tableData)
    {
        if (string.IsNullOrWhiteSpace(tableData)) return null;
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(tableData);
            var names = doc.Descendants("c")
                .Select(c => (string)c.Attribute("n"))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.Ordinal);
            return names.Count == 0 ? null : names;
        }
        catch
        {
            return null; // If parsing fails, include all columns
        }
    }

    // B3: MySQL/MariaDB reject dynamic XPath outright, so there is no in-engine XML shred at the floor.
    // Instead an Xml-encoded delivery is converted to the same shape a hand-authored JSON payload would
    // have and run through the already-tuned, version-adaptive JSON row source unchanged. XDocument
    // decodes XML entities on parse and JObject/JArray serialize proper JSON escaping on the way out, so
    // a value round-trips byte-for-byte through both hops without any hand-built string concatenation.
    // A <c> element absent from a <row> stays absent from that row's JObject (never null/""), matching
    // GetJsonDataKeys' "keys present in the data" contract used for column filtering.
    // A JSON column's text is the JSON it holds. Text there that is not JSON is a string an earlier DataTongs wrote without
    // its quotes, and stays one.
    internal static string XmlPayloadToJson(string tableData, ISet<string> jsonColumns = null)
    {
        if (string.IsNullOrWhiteSpace(tableData)) return "[]";
        var doc = System.Xml.Linq.XDocument.Parse(tableData, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var rows = new JArray();
        foreach (var row in doc.Descendants("row"))
        {
            var obj = new JObject();
            foreach (var c in row.Elements("c"))
            {
                var name = (string)c.Attribute("n");
                if (!string.IsNullOrEmpty(name))
                    obj.Add(name, jsonColumns?.Contains(name) == true && JsonText.IsJson(c.Value) ? new JRaw(JsonText.Minify(c.Value)) : c.Value);
            }
            rows.Add(obj);
        }
        return rows.ToString(Newtonsoft.Json.Formatting.None);
    }

    // B4b: the inverse of XmlPayloadToJson, used by DataTongs extraction on PostgreSQL/MySQL/MariaDB to
    // produce the same delivery XML shape GetTableDataXmlSqlServer emits natively, so a package extracted
    // on any engine deploys through the same SQL Server shred. A JSON null property is dropped rather than
    // emitted as an empty <c> — the reference producer omits NULL columns entirely (absent <c> = NULL). A
    // JSON boolean is written as "0"/"1" rather than .NET's "True"/"False": the shred casts a <c> element's
    // text straight to the target SQL type via XQuery .value(), and a literal "true"/"false" string fails a
    // BIT cast there (see ParseTableXmlIntoTempTables.sql's identical problem with schema-definition
    // booleans), while "0"/"1" is exactly what GetTableDataXmlSqlServer itself emits for a bit column.
    // XElement/XDocument handle XML-metacharacter escaping — the mirror of JObject's JSON escaping above.
    // Public (unlike XmlPayloadToJson): DataTongs, in a separate project, calls this at extraction time —
    // the same cross-project visibility GetKeyColumns/BuildMergeScript already use below.
    // A value XML cannot hold throws XmlCannotHoldCharacterException, naming the column and the character.
    // A JSON column's value is written as its JSON text, quotes included, so the string "1" and the number 1 stay apart.
    public static string JsonPayloadToXml(string tableData, ISet<string> jsonColumns = null)
    {
        if (string.IsNullOrWhiteSpace(tableData) || tableData == "null") return "";
        if (jsonColumns is { Count: > 0 }) tableData = StringifyRowStructures(JsonText.Minify(tableData), jsonColumns, everyValue: true);
        var (marked, loneHalves) = MarkLoneHalfEscapes(tableData);
        var array = ParseKeepingDecimals(QuoteRowNumbers(marked));
        if (array.Count == 0) return "";

        var rows = new System.Xml.Linq.XElement("rows");
        foreach (var rowToken in array)
        {
            var row = new System.Xml.Linq.XElement("row");
            foreach (var prop in ((JObject)rowToken).Properties())
            {
                if (prop.Value.Type == JTokenType.Null) continue;
                var text = prop.Value.Type == JTokenType.Boolean
                    ? (prop.Value.Value<bool>() ? "1" : "0")
                    : prop.Value.Type is JTokenType.Object or JTokenType.Array
                        ? prop.Value.ToString(Newtonsoft.Json.Formatting.None)
                        : prop.Value.ToString();
                var refused = FirstCharacterXmlCannotHold(text);
                if (refused >= 0)
                    throw new XmlCannotHoldCharacterException(prop.Name, refused == LoneHalfMark && loneHalves.Count > 0 ? loneHalves.Dequeue() : refused);
                row.Add(new System.Xml.Linq.XElement("c", new System.Xml.Linq.XAttribute("n", prop.Name), text));
            }
            rows.Add(row);
        }
        return ContentKeys.Written(new System.Xml.Linq.XDocument(rows));
    }

    private const char LoneHalfMark = '\uFFFF';

    // A JSON reader turns the escape of a lone half of a surrogate pair into U+FFFD, which would change the value without a
    // word. Each such escape becomes U+FFFF, which XML cannot hold either, so the value is refused with its column; the
    // halves are kept, in order, so the refusal names the one that was there.
    private static (string Json, Queue<int> LoneHalves) MarkLoneHalfEscapes(string json)
    {
        var halves = new Queue<int>();
        if (!json.Contains("\\u", StringComparison.OrdinalIgnoreCase)) return (json, halves);
        var sb = new StringBuilder(json.Length);
        for (var i = 0; i < json.Length; i++)
        {
            if (json[i] != '\\' || i + 1 >= json.Length) { sb.Append(json[i]); continue; }
            var unit = UnicodeEscapeAt(json, i);
            if (unit < 0 || !char.IsSurrogate((char)unit))
            {
                sb.Append(json, i, 2);
                i++;
                continue;
            }
            var next = UnicodeEscapeAt(json, i + 6);
            if (char.IsHighSurrogate((char)unit) && next >= 0 && char.IsLowSurrogate((char)next))
            {
                sb.Append(json, i, 12);
                i += 11;
                continue;
            }
            halves.Enqueue(unit);
            sb.Append("\\uffff");
            i += 5;
        }
        return (sb.ToString(), halves);
    }

    // The code unit of a \uXXXX escape starting at i, or -1.
    private static int UnicodeEscapeAt(string text, int i) =>
        i + 5 < text.Length && text[i] == '\\' && text[i + 1] is 'u' or 'U'
        && int.TryParse(text.AsSpan(i + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var unit)
            ? unit
            : -1;

    // XML 1.0's Char: tab, line feed, carriage return, U+0020-U+D7FF, U+E000-U+FFFD, and a whole surrogate pair.
    private static int FirstCharacterXmlCannotHold(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            if (ch is '\t' or '\n' or '\r' || ch is >= '\u0020' and <= '\uD7FF' || ch is >= '\uE000' and <= '\uFFFD') continue;
            return ch;
        }
        return -1;
    }

    // A number inside an object or array value is written back with the value's text (#567), so it is read as a decimal,
    // which keeps the scale it was written with (2.50 stays 2.50); one too large for a decimal falls back to a double.
    private static JArray ParseKeepingDecimals(string json)
    {
        try
        {
            using var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(json))
                { DateParseHandling = Newtonsoft.Json.DateParseHandling.None, FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal };
            return JToken.ReadFrom(reader) as JArray ?? JsonText.ParseArray(json);
        }
        catch (Newtonsoft.Json.JsonReaderException)
        {
            return JsonText.ParseArray(json);
        }
    }

    // A column's number as its literal text: parsed, it went through double and a wide numeric lost digits. Only values
    // directly in a row are quoted; a number inside a json column's document is left as it is.
    private static string QuoteRowNumbers(string json)
    {
        var sb = new StringBuilder(json.Length + 32);
        var depth = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (ch == '"') inString = false;
                continue;
            }
            switch (ch)
            {
                case '"': inString = true; break;
                case '[' or '{': depth++; break;
                case ']' or '}': depth--; break;
                case '-' or (>= '0' and <= '9') when depth == 2:
                    var end = i;
                    while (end < json.Length && (char.IsDigit(json[end]) || json[end] is '-' or '+' or '.' or 'e' or 'E')) end++;
                    sb.Append('"').Append(json, i, end - i).Append('"');
                    i = end - 1;
                    continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // B1: the SQL Server data-delivery metadata helpers below aggregate column lists with
    // STRING_AGG … WITHIN GROUP. On a target that cannot run it, that parse-errors during the merge
    // BUILD — so each helper detects the cliff once and falls back to reading the component rows and
    // joining them in C# (works everywhere), leaving the modern STRING_AGG path bit-for-bit unchanged.
    // Self-contained (no signature threading) because GetKeyColumns is invoked outside BuildMergeScript.
    //
    // TWO independent conditions, and both are required — this is not one cliff but two:
    //   * compatibility level < 130 — WITHIN GROUP ordered aggregation needs 130+, and a modern binary
    //     can host a low-compat database, so the compat level alone can disqualify a new server; and
    //   * server major < 14 — STRING_AGG is a SQL Server 2017 FUNCTION. It does not exist on a 2016
    //     binary at ANY compatibility level, so a compat-only probe said "modern path" on 2016 and the
    //     merge build died with "'STRING_AGG' is not a recognized built-in function name".
    // Same 2016/2017 band CompatEncoding.JsonServerMajorFloor documents for the ingest encoding; the two
    // must agree. PARSENAME(...,4) takes the major from ProductVersion ('13.0.6404.1' -> '13') and works
    // on every supported binary, unlike ProductMajorVersion which is itself 2016+ and NULLs below it.
    /// <summary>
    /// The <c>CompatEncoding</c> override in force for this process, or null for <c>auto</c>. Exactly one of
    /// the two keys is meaningful in any run — the settings contract lets SchemaQuench declare only
    /// <c>Target:</c> and the source-side tools only <c>Source:</c> — so consulting both is unambiguous
    /// rather than a precedence question.
    /// </summary>
    private static string CompatEncodingOverride()
    {
        // Resolve, not ResolveOrCreate: this is library code reached from paths that never register a
        // configuration (unit tests, and any caller building a script without a settings file), and
        // ResolveOrCreate tries to instantiate the interface and throws. No config means no override.
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        return config?[SettingsKeys.SourceCompatEncoding] ?? config?[SettingsKeys.CompatEncoding];
    }

    private static bool IsBelowStringAggCliffSqlServer(IDbCommand cmd)
    {
        // Honour the same override the model-ingest encoding honours: the two decisions are the same decision,
        // so they must be forceable together. This picks how the script is BUILT, not what it contains --
        // the consumer-facing shred form is ShouldCast:DeliveryEncoding.
        var forced = CompatEncodingOverride();
        if (CompatEncoding.IsForced(forced))
            return CompatEncoding.Select(forced, null, int.MaxValue) == IngestEncoding.Xml;

        cmd.Parameters.Clear();
        cmd.CommandText =
            "SELECT CASE WHEN (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()) < 130 " +
            "        OR COALESCE(CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), 4) AS INT), 0) < 14 " +
            "       THEN 1 ELSE 0 END";
        // An unparseable result (e.g. a mocked unit-test command) is treated as at/above the cliff — the
        // modern STRING_AGG path, the safe default.
        return int.TryParse(cmd.ExecuteScalar()?.ToString(), out var v) && v == 1;
    }

    // Reads a single-string-column result set into an ordered list — the C#-side aggregation used by the
    // below-cliff fallbacks in place of STRING_AGG.
    private static List<string> ReadStringColumn(IDbCommand cmd)
    {
        var rows = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
        return rows;
    }

    /// <summary>
    /// Builds a SQL IN clause fragment for filtering columns by JSON data keys.
    /// Returns empty string if jsonKeys is null (include all columns).
    /// </summary>
    internal static string BuildJsonKeyFilter(HashSet<string> jsonKeys, string columnExpression, Platform platform)
    {
        if (jsonKeys == null || jsonKeys.Count == 0) return "";
        // Exact, as the value is read: ContentKeys has written each key as its column is spelled.
        var exactly = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => $"{columnExpression} COLLATE Latin1_General_BIN2",
            Platform.PostgreSQL => $"CAST({columnExpression} AS text) COLLATE \"C\"",
            _ => $"CONVERT({columnExpression} USING utf8mb4) COLLATE utf8mb4_bin"
        };
        return $" AND {exactly} IN ({string.Join(",", jsonKeys.Select(k => NameLiteral(k, platform)))})";
    }

    // A name written as a string literal the platform reads back unchanged: N'' on SQL Server, so a character outside
    // the code page survives, and backslashes doubled on MySQL and MariaDB, where they are escapes.
    internal static string NameLiteral(string value, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => $"N'{value.Replace("'", "''")}'",
        Platform.MySQL => $"'{value.Replace("\\", "\\\\").Replace("'", "''")}'",
        _ => $"'{value.Replace("'", "''")}'"
    };

    /// <summary>
    /// Binds named parameters on a shared introspection command. Clears any parameters from a
    /// prior reuse of <paramref name="cmd"/> first — these helper methods reassign CommandText and
    /// re-execute the same command repeatedly, so stale parameters would otherwise throw
    /// "parameter already added". Identifier values are bound as parameters (never interpolated)
    /// so single quotes and other characters in schema/table names can't break or inject into the
    /// introspection query. The <c>@name</c> style is supported by SqlClient, Npgsql, and MySqlConnector.
    /// </summary>
    internal static void BindIdentifierParameters(IDbCommand cmd, params (string Name, string Value)[] parameters)
    {
        cmd.Parameters.Clear();
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.String;
            p.Value = (object)value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
    }

    /// <summary>The names of a table's JSON columns, whose values an Xml content file holds as JSON text.</summary>
    public static ISet<string> JsonColumnNames(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName)
    {
        if (platform.GetBasePlatform() == Platform.MySQL)
            return GetColumnInfoMySql(cmd, schemaOrDb, tableName, excludeAutoIncrement: false).Where(c => c.IsJson).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (platform.GetBasePlatform() != Platform.PostgreSQL) return names;
        BindIdentifierParameters(cmd, ("@schema", Identifier.Unwrap(schemaOrDb.Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        cmd.CommandText = "SELECT column_name FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table AND udt_name IN ('json', 'jsonb')";
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) names.Add(reader.GetString(0));
        cmd.Parameters.Clear();
        return names;
    }

    /// <summary>
    /// Refuses a table whose content file would hold two values under one name: a spatial column's SRID goes under
    /// "&lt;column&gt;.STSrid", and another column has that name. <paramref name="dataKeys"/> limits it to the columns the data carries.
    /// </summary>
    public static void RefuseSridClash(Platform platform, IReadOnlyList<MergeColumnInfo> columns, ISet<string> dataKeys = null) =>
        RefuseSridClash(platform, (columns ?? []).Select(c => (c.Name, c.IsGeometry)).ToList(), dataKeys);

    // Names differing in case alone are one column to every engine but PostgreSQL.
    public static void RefuseSridClash(Platform platform, IReadOnlyList<(string Name, bool Spatial)> columns, ISet<string> dataKeys = null)
    {
        var comparison = platform.GetBasePlatform() == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Carried(string name) => dataKeys == null || dataKeys.Any(k => k.Equals(name, comparison));
        foreach (var spatial in columns.Where(c => c.Spatial && Carried(c.Name)).Select(c => c.Name))
        {
            var taken = columns.Select(c => c.Name).FirstOrDefault(n => n.Equals(spatial + ".STSrid", comparison) && Carried(n));
            if (taken != null)
                throw new DataException($"column '{taken}' has the name a content file gives the SRID of the spatial column '{spatial}', so the file cannot tell the two apart. Rename the column.");
        }
    }

    /// <summary>
    /// The match columns with the ones that can be NULL marked by a leading *, as the key lookup writes them. Compared with a
    /// plain =, a row whose key is NULL matched nothing: each delivery stored it again, or deleted it and stored it anew.
    /// </summary>
    internal static string MarkNullableKeys(Platform platform, string keyColumns, IReadOnlyList<MergeColumnInfo> columns)
    {
        if (string.IsNullOrWhiteSpace(keyColumns)) return keyColumns;
        var nullable = NamesIn(platform, (columns ?? []).Where(c => c.IsNullable).Select(c => c.Name));
        return string.Join(",", Identifier.SplitDelimitedList(keyColumns, platform).Select(k => k.Trim())
            .Select(k => !k.StartsWith('*') && nullable.Contains(Identifier.Unwrap(k, platform)) ? "*" + k : k));
    }

    /// <summary>What is wrong with a table's key when its type cannot be one a delivery matches rows by, or null.</summary>
    public static string UnmatchableKey(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, string keyColumns) =>
        MatchColumnTypes.Problem(platform, RowNeeds.Columns(keyColumns, platform), MatchColumnTypes.OnServer(platform, cmd, schemaOrDb, tableName));

    /// <summary>
    /// Adds the match columns that no row carries and that can be NULL to the columns the data has. SQL Server's JSON, and XML
    /// from any engine, leave a NULL out, so a file whose only row has a NULL key does not name the column.
    /// </summary>
    internal static void AddNullKeys(Platform platform, HashSet<string> dataKeys, string keyColumns, IReadOnlyList<MergeColumnInfo> columns)
    {
        if (dataKeys == null) return;
        var keys = NamesIn(platform, Identifier.SplitDelimitedList(keyColumns ?? "", platform).Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), platform)));
        dataKeys.UnionWith((columns ?? []).Where(c => c.IsNullable && keys.Contains(c.Name)).Select(c => c.Name));
    }

    // Names differing in case alone are one column to every engine but PostgreSQL.
    private static HashSet<string> NamesIn(Platform platform, IEnumerable<string> names) =>
        names.ToHashSet(platform.GetBasePlatform() == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    #region IMergeScriptHelper dispatch methods

    public static string GetMatchColumns(Platform platform, string keyColumns, IReadOnlyList<MergeColumnInfo> columns = null) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => BuildSqlServerMatchColumns(keyColumns, columns),
        Platform.PostgreSQL => BuildPostgreSqlMatchColumns(keyColumns, columns),
        Platform.MySQL => BuildMySqlMatchColumns(keyColumns),
        _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
    };

    public static string GetJsonColumnDefinitions(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys = null) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => GetJsonColumnDefinitionsSqlServer(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.PostgreSQL => GetJsonColumnDefinitionsPostgreSql(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.MySQL => GetJsonColumnDefinitionsMySql(cmd, schemaOrDb, tableName, jsonKeys),
        _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
    };

    public static string GetJsonSelectColumns(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys = null) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => GetJsonSelectColumnsSqlServer(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.PostgreSQL => "", // PostgreSQL uses json_populate_recordset — no separate select columns
        Platform.MySQL => GetJsonSelectColumnsMySql(cmd, schemaOrDb, tableName, jsonKeys),
        _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
    };

    public static string GetInsertColumns(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys = null) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => GetInsertColumnsSqlServer(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.PostgreSQL => GetInsertColumnsPostgreSql(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.MySQL => GetInsertColumnsMySql(cmd, schemaOrDb, tableName, jsonKeys),
        _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
    };

    public static string GetUpdateColumns(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys = null) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => GetUpdateColumnsSqlServer(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.PostgreSQL => GetUpdateColumnsPostgreSql(cmd, schemaOrDb, tableName, jsonKeys),
        Platform.MySQL => GetUpdateColumnsMySql(cmd, schemaOrDb, tableName, jsonKeys),
        _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
    };

    public static bool NeedsIdentityInsert(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => NeedsIdentityInsertSqlServer(cmd, schemaOrDb, tableName),
        _ => false
    };

    public static string GetIdentitySequence(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName) => platform.GetBasePlatform() switch
    {
        Platform.PostgreSQL => GetIdentityColumnAndSequencePostgreSql(cmd, schemaOrDb, tableName),
        _ => null
    };

    /// <summary>
    /// Returns structured column metadata for a caller that assembles the merge itself.
    /// Excludes computed columns and unsupported types. Includes JSON parse type
    /// information so the caller can build type-safe NULL casts.
    /// </summary>
    public static List<MergeColumnInfo> GetColumnMetadata(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys = null)
    {
        return platform.GetBasePlatform() switch
        {
            Platform.SqlServer => GetColumnMetadataSqlServer(cmd, schemaOrDb, tableName, jsonKeys),
            Platform.PostgreSQL => GetColumnMetadataPostgreSql(cmd, schemaOrDb, tableName, jsonKeys),
            Platform.MySQL => GetColumnMetadataMySql(cmd, schemaOrDb, tableName, jsonKeys),
            _ => new List<MergeColumnInfo>()
        };
    }

    /// <summary>The columns of the data that an update of a row by <paramref name="matchColumns"/> writes.</summary>
    internal static List<MergeColumnInfo> GetUpdatedColumns(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, IReadOnlyCollection<string> matchColumns, HashSet<string> dataKeys)
    {
        var updated = RowNeeds.Columns(GetUpdateColumns(platform, cmd, schemaOrDb, tableName, dataKeys), platform);
        return GetColumnMetadata(platform, cmd, schemaOrDb, tableName, dataKeys).Where(c => updated.Contains(c.Name) && !matchColumns.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    private static List<MergeColumnInfo> GetColumnMetadataSqlServer(IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys)
        => ReadTableShapeSqlServer(cmd, schemaOrDb, tableName, jsonKeys).Columns;

    // Everything the SQL Server merge builder reads about a table, in one round trip: the columns it delivers (computed,
    // graph-internal and hidden columns left out, and, when the data names its keys, only those), the columns whose type
    // it cannot deliver, and the table's flags -- 1 an identity column, 2 memory-optimized (OBJECTPROPERTY returns NULL
    // before 2014), 4 an append-only ledger table (sys.tables.ledger_type is a 2022 column, so the text naming it is only
    // compiled there). The flags row comes back even when no column does.
    private sealed class SqlServerTableShape
    {
        public List<MergeColumnInfo> Columns { get; } = new();
        public List<(string Name, string DataType)> Unsupported { get; } = new();
        public int Flags { get; set; }
    }

    private static SqlServerTableShape ReadTableShapeSqlServer(IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.SqlServer);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.SqlServer);

        BindIdentifierParameters(cmd, ("@schema", schema), ("@table", table), ("@objname", SqlServerObjectName(schema, table)));
        cmd.CommandText = $@"
DECLARE @v_ss_ledger INT = 0;
IF CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), 4) AS INT) >= 16
    EXEC sp_executesql N'SELECT @l = ledger_type FROM sys.tables WHERE [object_id] = OBJECT_ID(@o)',
         N'@o NVARCHAR(776), @l INT OUTPUT', @o = @objname, @l = @v_ss_ledger OUTPUT;
SELECT f.Flags, col.*
  FROM (SELECT CASE WHEN EXISTS (SELECT * FROM sys.identity_columns WHERE [object_id] = OBJECT_ID(@objname)) THEN 1 ELSE 0 END
             + CASE WHEN OBJECTPROPERTY(OBJECT_ID(@objname), 'TableIsMemoryOptimized') = 1 THEN 2 ELSE 0 END
             + CASE WHEN @v_ss_ledger = 3 THEN 4 ELSE 0 END AS Flags) f
  LEFT JOIN (
    SELECT c.COLUMN_NAME, c.DATA_TYPE,
           CASE WHEN SCHEMA_NAME(st.[schema_id]) IN ('sys', 'dbo') THEN '' ELSE SCHEMA_NAME(st.[schema_id]) + '.' END + st.[name] AS USER_TYPE,
           c.CHARACTER_MAXIMUM_LENGTH, c.NUMERIC_PRECISION, c.NUMERIC_SCALE, c.DATETIME_PRECISION, c.IS_NULLABLE,
           CAST(CASE WHEN ident.[name] IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS IsIdentity,
           CASE WHEN sc.xml_collection_id <> 0 THEN QUOTENAME(SCHEMA_NAME(xc.[schema_id])) + '.' + QUOTENAME(xc.[name]) END AS XmlCollection,
           CAST(CASE WHEN c.DATA_TYPE IN ('sql_variant', 'rowversion', 'timestamp') THEN 1 ELSE 0 END AS BIT) AS IsUnsupported,
           CASE WHEN sc.collation_name <> CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS NVARCHAR(128)) THEN sc.collation_name END AS OwnCollation
      FROM INFORMATION_SCHEMA.COLUMNS c
      JOIN sys.columns sc ON sc.[object_id] = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)) AND sc.[name] = c.COLUMN_NAME
      JOIN sys.types st ON st.user_type_id = sc.user_type_id
      LEFT JOIN sys.xml_schema_collections xc ON xc.xml_collection_id = sc.xml_collection_id
      LEFT JOIN sys.identity_columns ident ON ident.[object_id] = sc.[object_id] AND ident.column_id = sc.column_id
      LEFT JOIN sys.computed_columns cc ON cc.[object_id] = sc.[object_id] AND cc.column_id = sc.column_id
     WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @table
       AND (c.DATA_TYPE IN ('sql_variant', 'rowversion', 'timestamp')
            OR (cc.[name] IS NULL {SqlServerGraphColumnFilter}{SqlServerUnsupportedTypeFilter}{BuildJsonKeyFilter(jsonKeys, "c.COLUMN_NAME", Platform.SqlServer)}))
  ) col ON 1 = 1
 ORDER BY col.COLUMN_NAME
";
        var shape = new SqlServerTableShape();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            shape.Flags = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            if (reader.IsDBNull(1)) continue;
            var name = reader.GetString(1);
            var dataType = reader.GetString(2);
            if (Convert.ToBoolean(reader.GetValue(11), CultureInfo.InvariantCulture))
            {
                shape.Unsupported.Add((name, dataType));
                continue;
            }
            var declaredType = reader.GetString(3);
            // The base type: .value() refuses an alias type as its target, and DATA_TYPE names an alias type's base.
            var userType = dataType.ToUpperInvariant();
            var maxLen = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture);
            var precision = reader.IsDBNull(5) ? 0 : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
            var scale = reader.IsDBNull(6) ? 0 : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture);
            var dtPrecision = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture);
            var collation = reader.IsDBNull(12) ? null : reader.GetString(12);

            // A cast target for shredding delivered data (.value() in the XML row source), not a faithful DDL rendering,
            // so it does not share the catalog-derived DataType function the engine scripts use. There is no TIME case
            // (unlike DATETIME2): an unqualified TIME/DATETIME2 casts at precision 7, and the destination column governs
            // the final rounding -- zeroing the DATETIME2 precision below left every delivery round-trip test green.
            // A vector is read as its text, which the INSERT converts back; VECTOR is no shred target without its dimension.
            var parseType = userType
                .Replace("VECTOR", "NVARCHAR(MAX)")
                .Replace("HIERARCHYID", "NVARCHAR(MAX)")
                .Replace("GEOGRAPHY", "NVARCHAR(MAX)")
                .Replace("GEOMETRY", "NVARCHAR(MAX)")
                .Replace("DATETIMEOFFSET", "NVARCHAR(50)")
                .Replace("NTEXT", "NVARCHAR(MAX)")
                .Replace("TEXT", "VARCHAR(MAX)")
                .Replace("IMAGE", "VARBINARY(MAX)");

            // Read whole: .value() cuts text and bytes to the length it is given, without an error.
            if (userType.Contains("CHAR") || userType.Contains("BINARY"))
                parseType = userType switch { "CHAR" => "VARCHAR(MAX)", "NCHAR" => "NVARCHAR(MAX)", "BINARY" => "VARBINARY(MAX)", _ => userType + "(MAX)" };
            else if (userType is "NUMERIC" or "DECIMAL")
                parseType += $"({precision}, {scale})";
            else if (userType == "DATETIME2")
                parseType += $"({dtPrecision})";
            if (collation != null) parseType = "NVARCHAR(MAX)";   // see InColumnCollationSqlServer

            shape.Columns.Add(new MergeColumnInfo
            {
                Name = name,
                DataType = dataType,
                DeclaredType = declaredType,
                JsonParseType = parseType,
                MaxLength = maxLen,
                Precision = precision,
                Scale = scale,
                DateTimePrecision = dtPrecision,
                IsNullable = reader.GetString(8) == "YES",
                IsIdentity = Convert.ToBoolean(reader.GetValue(9), CultureInfo.InvariantCulture),
                XmlSchemaCollection = reader.IsDBNull(10) ? null : reader.GetString(10),
                Collation = collation,
                IsGeometry = dataType is "geography" or "geometry",
                IsBinary = dataType is "binary" or "varbinary" or "image",
                IsXml = dataType == "xml"
            });
        }
        return shape;
    }

    private static List<MergeColumnInfo> GetColumnMetadataPostgreSql(IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys)
        => ReadTableShapePostgreSql(cmd, schemaOrDb, tableName, jsonKeys).Columns;

    /// <summary>A condition that is true where the table's row holds these columns as delivered.</summary>
    internal static string SameValuesPostgreSql(IDbCommand cmd, string schemaOrDb, string tableName, IReadOnlyCollection<string> columns)
    {
        var shape = ReadTableShapePostgreSql(cmd, schemaOrDb, tableName, null);
        return UpdateComparePostgreSql(shape, shape.Columns.Where(c => columns.Contains(c.Name))) is { Length: > 0 } differ ? $"NOT ({differ})" : "TRUE";
    }

    // Everything the PostgreSQL merge builder reads about a table, in one round trip: each column that is not generated,
    // whether the data carries it, whether its type can be delivered, whether a sequence feeds it, and how it is compared.
    private sealed class PostgreSqlTableShape
    {
        public List<MergeColumnInfo> Columns { get; } = new();
        public HashSet<string> SequenceFed { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> CompareCast { get; } = new(StringComparer.Ordinal);
        public List<(string Name, string UdtName)> Unsupported { get; } = new();
        public string IdentityAndSequence { get; set; }
    }

    private static PostgreSqlTableShape ReadTableShapePostgreSql(IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys)
    {
        var schema = Identifier.Unwrap(schemaOrDb.Trim(), Platform.PostgreSQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.PostgreSQL);

        BindIdentifierParameters(cmd, ("@schema", schema), ("@table", table));
        cmd.CommandText = $@"
SELECT c.column_name, c.udt_name, c.character_maximum_length, c.numeric_precision, c.numeric_scale, c.datetime_precision,
       c.is_nullable, a.attidentity <> '' AS is_identity,
       -- Text and bit strings without their length: a cast to varchar(3) cuts a longer value, where storing it is refused.
       CASE LTRIM(c.udt_name, '_') WHEN 'varchar' THEN 'character varying' WHEN 'bpchar' THEN 'bpchar' WHEN 'bit' THEN 'bit varying' WHEN 'varbit' THEN 'bit varying'
            ELSE {PostgreSqlQualifiedColumnType} END
         || CASE WHEN c.udt_name IN ('_varchar', '_bpchar', '_bit', '_varbit') THEN '[]' ELSE '' END AS type_rendering,
       CASE WHEN TRUE {PostgreSqlUnsupportedTypeFilter} THEN false ELSE true END AS unsupported,
       CASE WHEN TRUE{BuildJsonKeyFilter(jsonKeys, "c.column_name", Platform.PostgreSQL)} THEN true ELSE false END AS in_data,
       (COALESCE(c.column_default, '') LIKE 'nextval(%' OR c.is_identity = 'YES') AS sequence_fed,
       CASE WHEN LOWER(c.column_default) LIKE 'nextval(%' OR c.is_identity = 'YES'
            THEN COALESCE({SequenceInUsePostgreSql("cls.oid", "c.column_name")},
                          CASE WHEN LOWER(c.column_default) LIKE 'nextval(%'
                               THEN SUBSTRING(c.column_default
                                              FROM POSITION('''' IN c.column_default) + 1
                                              FOR POSITION('''' IN SUBSTRING(c.column_default FROM POSITION('''' IN c.column_default) + 1)) - 1)
                               END) END AS sequence_name,
       c.is_identity = 'YES' AS identity_column,
       c.ordinal_position,
       CASE WHEN c.udt_name IN ('xml', 'point', 'polygon') OR c.udt_schema NOT IN ('pg_catalog', 'information_schema') THEN '::text'
            WHEN c.udt_name = 'jsonb' THEN '::jsonb'
            WHEN c.udt_name = 'json' THEN '::text' END AS compare_cast
  FROM information_schema.columns c
  JOIN pg_class cls ON cls.relname = c.table_name
  JOIN pg_namespace ns ON ns.oid = cls.relnamespace AND ns.nspname = c.table_schema
  JOIN pg_attribute a ON a.attrelid = cls.oid AND a.attname = c.column_name AND NOT a.attisdropped AND a.attgenerated = ''
  JOIN pg_type pt ON pt.oid = a.atttypid
  JOIN pg_namespace tn ON tn.oid = pt.typnamespace
 WHERE c.table_schema = @schema AND c.table_name = @table
 ORDER BY c.column_name
";
        var shape = new PostgreSqlTableShape();
        var sequenced = new List<(string Name, string Sequence, bool Identity, int Ordinal)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var udtName = reader.GetString(1);
                if (!reader.IsDBNull(11) && Convert.ToBoolean(reader.GetValue(11), CultureInfo.InvariantCulture))
                    sequenced.Add((name, reader.IsDBNull(12) ? null : reader.GetString(12),
                                   Convert.ToBoolean(reader.GetValue(13), CultureInfo.InvariantCulture),
                                   Convert.ToInt32(reader.GetValue(14), CultureInfo.InvariantCulture)));
                if (Convert.ToBoolean(reader.GetValue(9), CultureInfo.InvariantCulture))
                {
                    shape.Unsupported.Add((name, udtName));
                    continue;
                }
                if (!Convert.ToBoolean(reader.GetValue(10), CultureInfo.InvariantCulture)) continue;
                if (!reader.IsDBNull(15)) shape.CompareCast[name] = reader.GetString(15);
                if (Convert.ToBoolean(reader.GetValue(11), CultureInfo.InvariantCulture)) shape.SequenceFed.Add(name);

                // The engine's own rendering of the type, as the row sources use: rebuilding it lost bit(n), turned an
                // unconstrained numeric into numeric(0, 0), and dropped extension modifiers.
                shape.Columns.Add(new MergeColumnInfo
                {
                    Name = name,
                    DataType = udtName,
                    JsonParseType = reader.GetString(8),
                    MaxLength = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                    Precision = reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                    Scale = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                    DateTimePrecision = reader.IsDBNull(5) ? 0 : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
                    IsNullable = reader.GetString(6) == "YES",
                    IsIdentity = Convert.ToBoolean(reader.GetValue(7), CultureInfo.InvariantCulture),
                    IsGeometry = IsGeometryTypePostgreSql(udtName),
                    IsBinary = IsByteaTypePostgreSql(udtName),
                    IsXml = IsXmlTypePostgreSql(udtName)
                });
            }
        }
        // An identity column first: OVERRIDING SYSTEM VALUE keeps the delivered values of both kinds, USER discards an
        // identity's. Read from every column, whether or not the data carries it.
        var fed = sequenced.OrderBy(c => c.Identity ? 0 : 1).ThenBy(c => c.Ordinal).FirstOrDefault();
        if (fed.Name != null && fed.Sequence != null)
            shape.IdentityAndSequence = $"{fed.Name}={fed.Sequence}={(fed.Identity ? "SYSTEM" : "USER")}";
        return shape;
    }

    private static List<MergeColumnInfo> GetColumnMetadataMySql(IDbCommand cmd, string schemaOrDb, string tableName, HashSet<string> jsonKeys)
    {
        var db = Identifier.Unwrap(schemaOrDb.Trim(), Platform.MySQL);
        var table = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);

        BindIdentifierParameters(cmd, ("@db", db), ("@table", table));
        cmd.CommandText = $@"
SELECT c.COLUMN_NAME, c.DATA_TYPE, c.COLUMN_TYPE,
       c.CHARACTER_MAXIMUM_LENGTH, c.NUMERIC_PRECISION, c.NUMERIC_SCALE, c.DATETIME_PRECISION,
       c.IS_NULLABLE,
       CASE WHEN c.EXTRA LIKE '%auto_increment%' THEN 1 ELSE 0 END AS IsIdentity,
       CASE WHEN c.GENERATION_EXPRESSION != '' THEN 1 ELSE 0 END AS IsComputed,
       c.CHARACTER_SET_NAME
  FROM INFORMATION_SCHEMA.COLUMNS c
  WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "@db")}
    AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")}
    AND (c.GENERATION_EXPRESSION IS NULL OR c.GENERATION_EXPRESSION = ''){BuildJsonKeyFilter(jsonKeys, "c.COLUMN_NAME", Platform.MySQL)}
  ORDER BY c.ORDINAL_POSITION
";
        var results = new List<MergeColumnInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var dataType = reader.GetString(1).ToLowerInvariant();
            var maxLen = reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
            var precision = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture);
            var scale = reader.IsDBNull(5) ? 0 : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);

            // The same JSON_TABLE type map as the single-pass path, so the two cannot drift apart again.
            var jsonType = GetMySqlTypeForJsonTable(new MySqlColumnInfo
            {
                Name = reader.GetString(0),
                DataType = dataType,
                ColumnType = reader.GetString(2),
                CharMaxLength = maxLen > 0 ? maxLen : null,
                NumericPrecision = reader.IsDBNull(4) ? null : precision,
                NumericScale = reader.IsDBNull(5) ? null : scale,
                DatetimePrecision = reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
                IsJson = dataType == "json"
            });
            var isGeometry = IsGeometryTypeMySql(dataType);
            var isBinary = IsBinaryTypeMySql(dataType);

            results.Add(new MergeColumnInfo
            {
                Name = reader.GetString(0),
                DataType = dataType,
                JsonParseType = jsonType,
                MaxLength = (int)Math.Min(maxLen, int.MaxValue),
                Precision = precision,
                Scale = scale,
                IsNullable = reader.GetString(7) == "YES",
                IsIdentity = Convert.ToInt32(reader.GetValue(8), CultureInfo.InvariantCulture) == 1,
                IsComputed = Convert.ToInt32(reader.GetValue(9), CultureInfo.InvariantCulture) == 1,
                IsGeometry = isGeometry,
                IsBinary = isBinary,
                IsXml = false
            });
        }
        return results;
    }

    #endregion

    #region GetKeyColumns

    /// <summary>
    /// Gets the key columns for a table using platform-specific SQL.
    /// </summary>
    public static string GetKeyColumns(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName)
    {
        return platform.GetBasePlatform() switch
        {
            Platform.SqlServer => GetKeyColumnsSqlServer(cmd, schemaOrDb, tableName),
            Platform.PostgreSQL => GetKeyColumnsPostgreSql(cmd, schemaOrDb, tableName),
            Platform.MySQL => GetKeyColumnsMySql(cmd, schemaOrDb, tableName),
            _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
        };
    }

    private static string GetKeyColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
    {
        tableSchema = Identifier.Unwrap(tableSchema.Trim(), Platform.SqlServer);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.SqlServer);

        var belowCliff = IsBelowStringAggCliffSqlServer(cmd);
        BindIdentifierParameters(cmd, ("@objname", SqlServerObjectName(tableSchema, tableName)));
        const string aggExpr = "CASE WHEN sc.is_nullable = 1 THEN '*' ELSE '' END + QUOTENAME(COL_NAME(ic.[object_id], ic.column_id))";
        const string fromWhere = @"
  FROM sys.indexes si
  JOIN sys.index_columns ic ON ic.[object_id] = si.[object_id]
                                         AND ic.index_id = si.index_id
  JOIN sys.columns sc ON sc.[object_id] = ic.[object_id]
                                   AND sc.column_id = ic.column_id
  WHERE si.[object_id] = OBJECT_ID(@objname)
    AND ic.is_included_column = 0
    -- A key that is unique across the whole table: a filtered index is unique only within its filter, and
    -- INCLUDE columns are not part of the key.
    AND si.index_id = (SELECT TOP 1 si2.index_id
                         FROM sys.indexes si2
                         WHERE si2.[object_id] = si.[object_id]
                           AND si2.is_unique = 1
                           AND si2.has_filter = 0
                           AND si2.is_disabled = 0
                           AND si2.is_hypothetical = 0
                         -- The NOT NULL column count this once ordered by was not correlated to the index, so it
                         -- tied for every index and the order was index_id; that order is now stated.
                         ORDER BY CASE WHEN is_primary_key = 1 THEN 0 ELSE 1 END, si2.index_id)
";
        if (belowCliff)
        {
            cmd.CommandText = $"SELECT {aggExpr}{fromWhere}  ORDER BY ic.key_ordinal";
            return string.Join(",", ReadStringColumn(cmd));
        }
        cmd.CommandText = $"SELECT STRING_AGG({aggExpr}, ','){fromWhere}";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static string GetKeyColumnsPostgreSql(IDbCommand cmd, string tableSchema, string tableName)
    {
        tableSchema = Identifier.Unwrap(tableSchema.Trim(), Platform.PostgreSQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.PostgreSQL);

        BindIdentifierParameters(cmd, ("@schema", tableSchema), ("@table", tableName));
        cmd.CommandText = $@"
SELECT STRING_AGG(CASE WHEN c.is_nullable = 'YES' THEN '*' ELSE '' END || '""' || replace(a.attname, '""', '""""') || '""', ',' ORDER BY ik.ord )
  FROM pg_index idx
  JOIN pg_class tbl ON tbl.oid = idx.indrelid
  JOIN pg_namespace ns ON ns.oid = tbl.relnamespace
  JOIN LATERAL UNNEST(idx.indkey) WITH ORDINALITY AS ik(attnum, ord) ON TRUE
  JOIN pg_attribute a ON a.attrelid = tbl.oid
                     AND a.attnum = ik.attnum
  JOIN information_schema.columns c ON c.table_schema = ns.nspname
                                   AND c.table_name = tbl.relname
                                   AND c.column_name = a.attname
  WHERE ns.nspname = @schema
    AND tbl.relname = @table
    AND ik.ord <= idx.indnkeyatts
    -- A key that is unique across the whole table: a partial index is unique only within its predicate, an
    -- expression's key part is no column, and INCLUDE columns (past indnkeyatts) are not part of the key.
    AND idx.indexrelid = (SELECT i2.indexrelid
                            FROM pg_index i2
                            WHERE i2.indrelid = tbl.oid
                              AND i2.indisunique = true
                              AND i2.indisvalid = true
                              AND i2.indpred IS NULL
                              AND i2.indexprs IS NULL
                            ORDER BY CASE WHEN i2.indisprimary THEN 0 ELSE 1 END,
                                     (SELECT COUNT(*)
                                        FROM UNNEST(i2.indkey[0:i2.indnkeyatts - 1]) AS k(attnum)
                                        JOIN pg_attribute pa ON pa.attrelid = tbl.oid AND pa.attnum = k.attnum
                                        WHERE pa.attnotnull = true),
                                     i2.indexrelid
                            LIMIT 1);
";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static string GetKeyColumnsMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);

        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = $@"
SELECT GROUP_CONCAT(CONCAT('`', REPLACE(kcu.COLUMN_NAME, '`', '``'), '`') ORDER BY kcu.ORDINAL_POSITION SEPARATOR ',')
FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
  ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
  AND tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA
  AND tc.TABLE_NAME = kcu.TABLE_NAME
WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY'
  AND {MySqlNameMatch.Folded("tc.TABLE_SCHEMA", "@db")}
  AND {MySqlNameMatch.Folded("tc.TABLE_NAME", "@table")};
";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    #endregion

    #region BuildMergeScript

    /// <summary>
    /// Builds a platform-aware merge script for data delivery.
    /// </summary>
    /// <param name="platform">Target database platform.</param>
    /// <param name="cmd">Database command for metadata queries.</param>
    /// <param name="schemaOrDb">Schema name (SQL Server/PostgreSQL) or database name (MySQL). Used for
    /// INFORMATION_SCHEMA / catalog probes regardless of <paramref name="destSchemaOverride"/>.</param>
    /// <param name="tableName">Target table name.</param>
    /// <param name="tableData">JSON array of row data.</param>
    /// <param name="keyColumns">Comma-separated key columns for matching.</param>
    /// <param name="mergeUpdate">Whether to update matching rows.</param>
    /// <param name="mergeDelete">Whether to delete rows not in source.</param>
    /// <param name="disableTriggers">Whether to disable triggers during merge.</param>
    /// <param name="tokenizeScripts">Whether to use token placeholders instead of inline data.</param>
    /// <param name="mergeFilter">Optional filter for delete clause.</param>
    /// <param name="disableRules">PostgreSQL only: whether to disable rules during merge.</param>
    /// <param name="updateDescendents">PostgreSQL only: whether to update descendant tables (omits ONLY keyword).</param>
    /// <param name="destSchemaOverride">When non-empty, used in place of <paramref name="schemaOrDb"/> for
    /// destination-side refs in the emitted script body (MERGE INTO / ALTER TABLE / IDENTITY_INSERT / SETVAL)
    /// AND for the content-file token (which becomes unqualified — just <c>{{tableName.tabledata}}</c>) when
    /// <paramref name="contentFileToken"/> is not supplied. Source-side catalog probes still use
    /// <paramref name="schemaOrDb"/>. Exists for DataTongs schema-template extraction (design §8) where the
    /// caller passes <c>{{SchemaName}}</c> so the engine resolves the destination schema at quench time.
    /// MySQL ignores the override (no schema-inside-database concept).</param>
    /// <param name="contentFileToken">The exact <c>{{key}}</c> the content-file placeholder should embed
    /// (e.g. <c>Sales.Widget.tabledata</c>). DataTongs computes this once — identical, by construction, to
    /// the .tabledata filename stem it writes — and passes it here so the token can never drift from the
    /// filename. When omitted (all callers other than DataTongs, none of which tokenize), the legacy
    /// per-platform derivation below is used instead.</param>
    /// <param name="declaredColumnsOnly">True where the data will never hold a column <paramref name="declaredColumns"/> does
    /// not name, so a tokenized script leaves the table's other columns alone.</param>
    public static string BuildMergeScript(Platform platform, IDbCommand cmd,
        string schemaOrDb, string tableName, string tableData, string keyColumns,
        bool mergeUpdate, bool mergeDelete, bool disableTriggers,
        bool tokenizeScripts, string mergeFilter,
        bool disableRules = false, bool updateDescendents = false,
        string destSchemaOverride = null, int pgServerVersionNum = 0, int mySqlServerVersionNum = 0,
        string contentEncoding = "Json", string contentFileToken = null, string declaredColumns = null, bool declaredColumnsOnly = false)
    {
        var isXml = string.Equals(contentEncoding, "Xml", StringComparison.OrdinalIgnoreCase);
        // An object or array value reaches a text column as its own text, so the whitespace between tokens is removed
        // first, on every engine: the value arrives compact whatever the content file's layout (#567).
        if (!isXml && !tokenizeScripts) tableData = JsonText.Minify(tableData);

        // B1/B3: XML delivery shreds the payload with .nodes()/.value() on SQL Server (every compat level)
        // and xmltable() on PostgreSQL (every version at/above the floor — no version gate needed). MySQL
        // and MariaDB reject dynamic XPath outright, so there is no in-engine shred there; instead the
        // payload is converted to JSON once, up front, and run through the unchanged, already
        // version-adaptive JSON row source exactly as a hand-authored JSON payload would be. Tokenized
        // scripts replace the payload with a placeholder at runtime, so there is nothing real to convert.
        var mySqlIsXml = isXml && platform.GetBasePlatform() == Platform.MySQL && !tokenizeScripts;
        var mySqlTableData = mySqlIsXml ? XmlPayloadToJson(tableData, JsonColumnNames(platform, cmd, schemaOrDb, tableName)) : tableData;

        return platform.GetBasePlatform() switch
        {
            Platform.SqlServer => BuildMergeScriptSqlServer(cmd, schemaOrDb, tableName, tableData, keyColumns,
                mergeUpdate, mergeDelete, disableTriggers, tokenizeScripts, mergeFilter, declaredColumns, declaredColumnsOnly, destSchemaOverride, isXml, contentFileToken),
            Platform.PostgreSQL => BuildMergeScriptPostgreSql(cmd, schemaOrDb, tableName, updateDescendents, tableData, keyColumns,
                mergeUpdate, mergeDelete, disableTriggers, disableRules, tokenizeScripts, mergeFilter, declaredColumns, declaredColumnsOnly, destSchemaOverride, pgServerVersionNum, isXml, contentFileToken),
            Platform.MySQL => RequalifyMySql(BuildMergeScriptMySql(cmd, schemaOrDb, tableName, mySqlTableData, keyColumns,
                mergeUpdate, mergeDelete, tokenizeScripts, mergeFilter, declaredColumns, declaredColumnsOnly, mySqlServerVersionNum, contentFileToken, fromXml: isXml),
                schemaOrDb, tableName, destSchemaOverride),
            _ => throw new ArgumentException($"Unsupported platform: {platform}", nameof(platform))
        };
    }

    #endregion

    #region Content-file token derivation (#390 — single source for filename stem and token key)

    /// <summary>
    /// The one derivation of a table's encoded, optionally schema-qualified display name — the
    /// content-file filename stem, and (suffixed with ".tabledata" via <see cref="BuildContentFileToken"/>)
    /// the ScriptTokens/content-file token key embedded in a tokenized merge script. Unqualified when
    /// <paramref name="forceUnqualified"/> is set (DataTongs schema-template mode, or a per-engine
    /// builder's destSchemaOverride) or <paramref name="schema"/> is empty; otherwise
    /// "{encoded schema}.{encoded tableName}". DataTongs and every per-engine BuildMergeScript fallback
    /// call this — do not re-derive either quantity anywhere else.
    /// </summary>
    public static string EncodeTableDisplayName(string schema, string tableName, bool forceUnqualified)
    {
        return forceUnqualified || string.IsNullOrEmpty(schema)
            ? FileNameEncoder.Encode(tableName)
            : $"{FileNameEncoder.Encode(schema)}.{FileNameEncoder.Encode(tableName)}";
    }

    /// <summary>
    /// The content-file token key: <see cref="EncodeTableDisplayName"/> suffixed with ".tabledata" —
    /// the same string DataTongs uses for the .tabledata filename stem, by construction.
    /// </summary>
    public static string BuildContentFileToken(string schema, string tableName, bool forceUnqualified)
        => $"{EncodeTableDisplayName(schema, tableName, forceUnqualified)}.tabledata";

    #endregion

    #region Unsupported Column Comments

    /// <summary>
    /// Queries for columns with unsupported data types and returns SQL comment lines for each.
    /// </summary>
    internal static string GetUnsupportedColumnComments(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName)
    {
        return platform.GetBasePlatform() switch
        {
            Platform.SqlServer => GetUnsupportedColumnCommentsSqlServer(cmd, schemaOrDb, tableName),
            Platform.PostgreSQL => GetUnsupportedColumnCommentsPostgreSql(cmd, schemaOrDb, tableName),
            _ => ""
        };
    }

    private static string GetUnsupportedColumnCommentsSqlServer(IDbCommand cmd, string tableSchema, string tableName)
        => UnsupportedColumnCommentsSqlServer(ReadTableShapeSqlServer(cmd, tableSchema, tableName, null));

    private static string UnsupportedColumnCommentsSqlServer(SqlServerTableShape shape) =>
        string.Join("\r\n", shape.Unsupported.Select(c => $"-- Column [{c.Name}] skipped: {c.DataType} is not supported for data delivery"));

    private static string GetUnsupportedColumnCommentsPostgreSql(IDbCommand cmd, string tableSchema, string tableName)
        => UnsupportedColumnCommentsPostgreSql(ReadTableShapePostgreSql(cmd, tableSchema, tableName, null));

    private static string UnsupportedColumnCommentsPostgreSql(PostgreSqlTableShape shape) =>
        string.Join("\n", shape.Unsupported.Select(c => $"-- Column \"{c.Name}\" skipped: {c.UdtName} is not supported for data delivery"));

    #endregion

    #region SQL Server Implementation

    private static string BuildMergeScriptSqlServer(IDbCommand cmd, string tableSchema, string tableName,
        string tableData, string keyColumns, bool mergeUpdate, bool mergeDelete,
        bool disableTriggers, bool tokenizeScripts, string mergeFilter, string declaredColumns, bool declaredColumnsOnly,
        string destSchemaOverride = null, bool isXml = false, string contentFileToken = null)
    {
        tableSchema = Identifier.Unwrap(tableSchema.Trim(), Platform.SqlServer);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.SqlServer);

        // destSchema is the identifier used in EMITTED destination refs; tableSchema is used
        // for catalog probes against the source database. They differ only when DataTongs
        // is extracting in schema-template mode (override = "{{SchemaName}}").
        var destSchema = string.IsNullOrEmpty(destSchemaOverride)
            ? tableSchema
            : Identifier.Unwrap(destSchemaOverride.Trim(), Platform.SqlServer);

        var shape = ReadTableShapeSqlServer(cmd, tableSchema, tableName, null);
        var columns = shape.Columns;
        (tableData, var dataKeys) = AlignContent(tableData, isXml, tokenizeScripts, declaredColumns, declaredColumnsOnly, Platform.SqlServer, tableName, columns.Select(c => c.Name).ToList());
        keyColumns = MarkNullableKeys(Platform.SqlServer, keyColumns, columns);
        AddNullKeys(Platform.SqlServer, dataKeys, keyColumns, columns);
        if (dataKeys != null) columns.RemoveAll(c => !dataKeys.Contains(c.Name));
        RefuseSridClash(Platform.SqlServer, columns);
        var unsupportedComments = UnsupportedColumnCommentsSqlServer(shape);
        var matchColumns = BuildSqlServerMatchColumns(keyColumns, columns);
        // XML shreds with .nodes()/.value(); JSON reads OPENJSON WITH columns (the WITH clause is jsonColumns, below).
        var selectColumns = isXml ? XmlShredSelectColumnsSqlServer(columns) : JsonSelectColumnsSqlServer(columns);
        // IDENTITY_INSERT is ON when the data carries a value for the identity column. A script that reads its file does not
        // know the data, and its columns are the ones the file was written with.
        var identityInsert = (shape.Flags & 1) != 0 && (dataKeys != null || tokenizeScripts) && columns.Any(c => c.IsIdentity);
        var memoryOptimized = (shape.Flags & 2) != 0;
        var appendOnlyLedger = (shape.Flags & 4) != 0;
        var jsonColumns = isXml ? null : JsonColumnDefinitionsSqlServer(columns);

        // Content-file token: DataTongs passes the exact key it wrote alongside the .tabledata filename
        // (see MergeScriptHelper.BuildMergeScript's contentFileToken doc). The fallback below — the same
        // shared derivation DataTongs itself uses — only serves callers that never tokenize (e.g.
        // DataDeliveryProcessor), kept for backward compatibility.
        var contentToken = contentFileToken
            ?? BuildContentFileToken(tableSchema, tableName, !string.IsNullOrEmpty(destSchemaOverride));
        if (!tokenizeScripts && !isXml) RefuseStructuresSqlServer(tableData, columns);
        if (!tokenizeScripts) RefuseOffsets(Platform.SqlServer, tableData, isXml, columns);
        var contentValue = tokenizeScripts
            ? $"{{{{{contentToken}}}}}"
            : SqlServerDataLiteralBody(tableData, isXml);
        var mark = ContentMark(contentFileToken, tokenizeScripts, tableData, isXml, declaredColumns, Platform.SqlServer, columns.Select(c => c.Name));
        var dataLiteral = DataLiteral($"{mark}N'{contentValue}'", "N", contentFileToken != null && !tokenizeScripts);

        // B1: the row source is the only thing that differs by encoding. XML shreds the payload with
        // .nodes()/.value() (works at every compat level); JSON uses OPENJSON (compat 130+). The MERGE
        // tail (match/update/insert/delete/identity/triggers) below is identical for both.
        var (declareLine, sourceSelect) = isXml
            // XML data type methods (.nodes()/.value()) require QUOTED_IDENTIFIER ON; emit it so the script
            // is self-sufficient regardless of the executing session's setting (verified on SQL Server 2008 R2).
            ? ($"SET QUOTED_IDENTIFIER ON;\r\n\r\nDECLARE @v_xml XML = {XmlLiteralSqlServer(dataLiteral)};",
               $@"  SELECT {selectColumns}
    FROM @v_xml.nodes('/rows/row') AS Src(n)")
            : ($"DECLARE @v_json NVARCHAR(MAX) = {dataLiteral};",
               $@"  SELECT {selectColumns}
    FROM OPENJSON(@v_json)
    WITH (
{jsonColumns}
    )");
        var countsRowsOfOneKey = mergeUpdate && UpdatableColumnsSqlServer(columns).Count > 0;
        var countedSelect = countsRowsOfOneKey ? CountRowsOfOneKeySqlServer(columns, sourceSelect, keyColumns) : sourceSelect;
        var rowSource = $"USING (\r\n{countedSelect}\r\n) AS Source";
        declareLine += "\r\n" + RefuseUnfitTextSqlServer(columns, isXml, keyColumns, SqlServerObjectName(destSchema, tableName),
            memoryOptimized ? " WITH (SNAPSHOT)" : "", mergeUpdate);
        // An append-only ledger table has no update: the rows that differ are counted and reported.
        if (mergeUpdate && !appendOnlyLedger)
            declareLine += RefuseTwoRowsOfOneKeySqlServer(columns, sourceSelect, keyColumns, SqlServerObjectName(destSchema, tableName), memoryOptimized ? " WITH (SNAPSHOT)" : "") + $"-- {RowsChecked}\r\n";

        if (memoryOptimized || appendOnlyLedger)
            return (string.IsNullOrEmpty(unsupportedComments) ? "" : unsupportedComments + "\r\n") +
                   BuildSeparateStatementsSqlServer(cmd, tableSchema, tableName, destSchema, declareLine, countedSelect, keyColumns,
                       mergeUpdate, mergeDelete, mergeFilter, columns, identityInsert, disableTriggers, memoryOptimized, appendOnlyLedger);

        var mergeSQL = (string.IsNullOrEmpty(unsupportedComments) ? "" : unsupportedComments + "\r\n") + $@"
{declareLine}

{(disableTriggers ? TriggersOffSqlServer(SqlServerObjectName(destSchema, tableName), inTransaction: true) : "")}
{(identityInsert ? $"SET IDENTITY_INSERT {SqlServerObjectName(destSchema, tableName)} ON;" : "")}
MERGE INTO {SqlServerObjectName(destSchema, tableName)} AS Target
{rowSource}
ON {matchColumns}
";

        // A table whose only columns are identity or computed has nothing to update.
        var updateColumns = mergeUpdate ? UpdatableColumnsSqlServer(columns) : new List<MergeColumnInfo>();
        if (updateColumns.Count > 0)
        {
            mergeSQL += $"""

WHEN MATCHED AND Source.{SameKeySqlServer} = 1 AND ({BuildUpdateCompareSqlServer(updateColumns, keyColumns)}) THEN
  UPDATE SET
{BuildUpdateAssignmentsSqlServer(updateColumns)}
""";
        }

        mergeSQL += $@"

 WHEN NOT MATCHED BY TARGET THEN
   INSERT (
 {InsertColumnsSqlServer(columns)}
   ) VALUES (
 {SourceColumnsSqlServer(columns)}
   )
 ";

        if (mergeDelete)
        {
            mergeSQL += $@"

 WHEN NOT MATCHED BY SOURCE{(string.IsNullOrWhiteSpace(mergeFilter) ? "" : $" AND ({mergeFilter})")} THEN
   DELETE
 ";
        }

        mergeSQL += $";\r\n{(identityInsert ? $"SET IDENTITY_INSERT {SqlServerObjectName(destSchema, tableName)} OFF;\r\n" : "")}{(disableTriggers ? TriggersOnInTransactionSqlServer : "")}";
        return mergeSQL;
    }

    // OPENJSON reads an object or an array into anything but a text column as NULL, with no error. The other engines refuse it.
    internal static void RefuseStructuresSqlServer(string tableData, IReadOnlyList<MergeColumnInfo> columns)
    {
        var plain = (columns ?? []).Where(c => !IsSqlServerCharacterType(c.DataType) && c.DataType != "json").ToDictionary(c => c.Name, c => c.DataType, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(tableData) || plain.Count == 0) return;
        JsonRowFacts rows;
        try { rows = JsonRowFacts.Of(tableData); }
        catch (Newtonsoft.Json.JsonException) { return; }   // SQL Server reports what is wrong with it
        var refused = rows.Structures.FirstOrDefault(plain.ContainsKey);
        if (refused != null)
            throw new InvalidOperationException($"An object or array cannot be stored in column '{refused}', whose type is {plain[refused]}.");
    }

    // MergeDisableTriggers turns off the triggers that are on, by name, and turns those same ones back on: DISABLE and
    // ENABLE TRIGGER ALL left every trigger off when an error aborted the batch between them, and turned on one the user
    // keeps off. In one transaction with the merge, a batch that is aborted, cancelled or cut off takes the change back too.
    internal static string TriggersOffSqlServer(string target, bool inTransaction, string suffix = "")
    {
        var literal = target.Replace("'", "''");
        return (inTransaction ? "BEGIN TRANSACTION;\r\n" : "") +
               $"DECLARE @v_ss_TriggersOff{suffix} NVARCHAR(MAX) = N'', @v_ss_TriggersOn{suffix} NVARCHAR(MAX) = N'';\r\n" +
               $"SELECT @v_ss_TriggersOff{suffix} = @v_ss_TriggersOff{suffix} + N'ALTER TABLE {literal} DISABLE TRIGGER ' + QUOTENAME([name]) + N';',\r\n" +
               $"       @v_ss_TriggersOn{suffix} = @v_ss_TriggersOn{suffix} + N'ALTER TABLE {literal} ENABLE TRIGGER ' + QUOTENAME([name]) + N';'\r\n" +
               $"  FROM sys.triggers WHERE parent_id = OBJECT_ID(N'{literal}') AND is_disabled = 0;\r\n" +
               $"EXEC (@v_ss_TriggersOff{suffix});\r\n";
    }

    internal const string TriggersOnInTransactionSqlServer = "EXEC (@v_ss_TriggersOn);\r\nCOMMIT TRANSACTION;\r\n";

    // NULL-safe inequality: fires update when exactly one side is NULL, or when both are non-NULL but differ.
    // The original "NOT (T = S OR (both NULL))" form falls into three-valued-logic NULL for the asymmetric cases.
    // A type with no = operator is compared through a type that has one: spatial as its text, xml, json, ntext and vector as
    // NVARCHAR(MAX), text as VARCHAR(MAX), image as VARBINARY(MAX), and datetimeoffset as its text so a change of offset
    // that names the same instant is still a change.
    // Text is compared as its bytes: = calls 'a' and 'A' the same in most collations, and 'a' and 'a ' in all. A column the
    // rows are matched by has been compared already, and a spatial value's text does not hold its SRID.
    internal static string BuildUpdateCompareSqlServer(IEnumerable<MergeColumnInfo> updateColumns, string keyColumns = null)
    {
        var keys = Identifier.SplitDelimitedList(keyColumns ?? "", Platform.SqlServer).Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), Platform.SqlServer)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static string Bytes(string text) => $"CAST({text} AS VARBINARY(MAX))";
        static string Padded(string side, string column, MergeColumnInfo c) => side == "Target" || c.MaxLength <= 0 ? column
            : $"CAST({column} AS {c.DataType.ToUpperInvariant()}({c.MaxLength.ToString(CultureInfo.InvariantCulture)}))";
        // Spaces past the column's length are dropped when the row is stored, and no other character is.
        static string Trimmed(string side, string text, MergeColumnInfo c, int bytes) => side == "Target" || c.MaxLength <= 0 ? text
            : string.Create(CultureInfo.InvariantCulture, $"CASE WHEN DATALENGTH({side}.{SqlServerBracket(c.Name)}) > {c.MaxLength * bytes} AND DATALENGTH(RTRIM({text})) <= {c.MaxLength * bytes} THEN CAST({text} AS {c.DataType.ToUpperInvariant()}({c.MaxLength})) ELSE {text} END");
        static string NullSafeNotEqual(string tExpr, string sExpr) =>
            $"((({tExpr}) IS NULL AND ({sExpr}) IS NOT NULL) OR (({tExpr}) IS NOT NULL AND ({sExpr}) IS NULL) OR ({tExpr}) <> ({sExpr}))";
        string Compared(string side, MergeColumnInfo c)
        {
            var column = $"{side}.{SqlServerBracket(c.Name)}";
            if (keys.Contains(c.Name)) return column;
            return c.DataType.ToLowerInvariant() switch
            {
                "geography" or "geometry" => $"CAST({column}.STSrid AS NVARCHAR(10)) + N';' + {column}.ToString()",
                "vector" => $"CAST({column} AS NVARCHAR(MAX))",
                "xml" or "json" or "ntext" => Bytes($"CAST({column} AS NVARCHAR(MAX))"),
                "text" => Bytes($"CAST({column} AS VARCHAR(MAX))"),
                // The source can arrive as NVARCHAR, whose bytes are others.
                "varchar" => Bytes(Trimmed(side, $"CAST({column} AS VARCHAR(MAX))", c, 1)),
                "nvarchar" => Bytes(Trimmed(side, $"CAST({column} AS NVARCHAR(MAX))", c, 2)),
                "char" or "nchar" => Bytes(Padded(side, column, c)),
                "image" => $"CAST({column} AS VARBINARY(MAX))",
                // One moment and offset have several spellings, and the column may keep fewer places than the file has.
                "datetimeoffset" => $"CAST({(side == "Target" ? column : $"CAST({column} AS DATETIMEOFFSET({c.DateTimePrecision.ToString(CultureInfo.InvariantCulture)}))")} AS NVARCHAR(50))",
                _ => column
            };
        }
        return string.Join(" OR ", updateColumns.Select(c => NullSafeNotEqual(Compared("Target", c), Compared("Source", c))));
    }

    private static string BuildUpdateAssignmentsSqlServer(IEnumerable<MergeColumnInfo> updateColumns) =>
        string.Join(",\r\n", updateColumns.Select(c => $"        {SqlServerBracket(c.Name)} = Source.{SqlServerBracket(c.Name)}"));

    // SQL Server refuses MERGE outright on a memory-optimized table, and UPDATE and DELETE on an append-only ledger table,
    // so those take the same work as separate statements over a staged copy of the source rows. A memory-optimized table
    // needs the SNAPSHOT hint to be read inside an explicit transaction. An append-only table only gains the rows it lacks;
    // the rows that differ, or would have been deleted, are counted in a message and left as they are.
    private static string BuildSeparateStatementsSqlServer(IDbCommand cmd, string tableSchema, string tableName, string destSchema,
        string declareLine, string sourceSelect, string keyColumns, bool mergeUpdate, bool mergeDelete, string mergeFilter,
        List<MergeColumnInfo> columns, bool identityInsert, bool disableTriggers, bool memoryOptimized, bool appendOnlyLedger)
    {
        var target = SqlServerObjectName(destSchema, tableName);
        // #v_ss_Source's column names follow the server's collation, not the database's, so a key named in another case
        // than the table's must be respelled before it is matched against the copy.
        keyColumns = KeyColumnsInTableCaseSqlServer(cmd, tableSchema, tableName, keyColumns);
        var matchColumns = BuildSqlServerMatchColumns(keyColumns, columns);
        var hint = memoryOptimized ? " WITH (SNAPSHOT)" : "";
        var filter = string.IsNullOrWhiteSpace(mergeFilter) ? "" : $" AND ({mergeFilter})";
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"\r\n{declareLine}\r\n\r\n");
        // One transaction, so a refused INSERT takes the UPDATE before it back. SQL Server has no ALTER TABLE inside a
        // transaction for a memory-optimized table, so its triggers are turned off before it and on again after it; only a
        // connection lost in between leaves them off. THROW is available wherever these tables are (2014 and later).
        if (disableTriggers) sb.Append(TriggersOffSqlServer(target, inTransaction: false));
        sb.Append("BEGIN TRY\r\nBEGIN TRANSACTION;\r\n");
        if (identityInsert) sb.Append(CultureInfo.InvariantCulture, $"SET IDENTITY_INSERT {target} ON;\r\n");
        sb.Append($"IF OBJECT_ID('tempdb..#v_ss_Source') IS NOT NULL DROP TABLE #v_ss_Source;\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"SELECT * INTO #v_ss_Source FROM (\r\n{sourceSelect}\r\n) AS Source;\r\n\r\n");

        if (mergeUpdate)
        {
            // A memory-optimized table refuses an UPDATE that names a primary key column, even to its own value.
            var keys = Identifier.SplitDelimitedList(keyColumns, Platform.SqlServer)
                .Select(k => Identifier.Unwrap(k.TrimStart('*').Trim(), Platform.SqlServer)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var updateColumns = UpdatableColumnsSqlServer(columns).Where(c => !keys.Contains(c.Name)).ToList();
            if (updateColumns.Count > 0)
            {
                var compare = BuildUpdateCompareSqlServer(updateColumns, keyColumns);
                sb.Append(appendOnlyLedger
                    ? $"DECLARE @v_ss_Differ INT = (SELECT COUNT(*) FROM #v_ss_Source AS Source JOIN {target} AS Target ON {matchColumns} WHERE ({compare})\r\n" +
                      $"  AND (Source.{SameKeySqlServer} = 1 OR NOT {HeldAsDeliveredSqlServer(updateColumns, keyColumns, target, hint, matchColumns)}));\r\n" +
                      $"IF @v_ss_Differ > 0 RAISERROR('%d delivered rows differ from rows already in the append-only ledger table {target.Replace("'", "''").Replace("%", "%%")}, which cannot be updated; they were left as they are.', 10, 100, @v_ss_Differ) WITH NOWAIT;\r\n\r\n"
                    : $"UPDATE Target SET\r\n{BuildUpdateAssignmentsSqlServer(updateColumns)}\r\n  FROM {target} AS Target{hint}\r\n  JOIN #v_ss_Source AS Source ON {matchColumns}\r\n WHERE Source.{SameKeySqlServer} = 1 AND ({compare});\r\n\r\n");
            }
        }

        sb.Append(CultureInfo.InvariantCulture, $"INSERT INTO {target} (\r\n {InsertColumnsSqlServer(columns)}\r\n)\r\nSELECT {SourceColumnsSqlServer(columns)}\r\n  FROM #v_ss_Source AS Source\r\n" +
                  $" WHERE NOT EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {matchColumns});\r\n\r\n");

        if (mergeDelete)
            sb.Append(appendOnlyLedger
                ? $"DECLARE @v_ss_Stale INT = (SELECT COUNT(*) FROM {target} AS Target WHERE NOT EXISTS (SELECT 1 FROM #v_ss_Source AS Source WHERE {matchColumns}){filter});\r\n" +
                  $"IF @v_ss_Stale > 0 RAISERROR('%d rows of the append-only ledger table {target.Replace("'", "''").Replace("%", "%%")} are not in the delivered data, and cannot be deleted; they were left as they are.', 10, 100, @v_ss_Stale) WITH NOWAIT;\r\n\r\n"
                : $"DELETE Target FROM {target} AS Target{hint}\r\n WHERE NOT EXISTS (SELECT 1 FROM #v_ss_Source AS Source WHERE {matchColumns}){filter};\r\n\r\n");

        var identityOff = identityInsert ? $"SET IDENTITY_INSERT {target} OFF;\r\n" : "";
        var triggersOn = disableTriggers ? "EXEC (@v_ss_TriggersOn);\r\n" : "";
        sb.Append(CultureInfo.InvariantCulture, $"DROP TABLE #v_ss_Source;\r\n{identityOff}COMMIT TRANSACTION;\r\nEND TRY\r\nBEGIN CATCH\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;\r\n{identityOff}{triggersOn}THROW;\r\nEND CATCH;\r\n{triggersOn}");
        return sb.ToString();
    }

    // An exact match wins, so a case-sensitive table with both Id and ID keeps the one named.
    private static string KeyColumnsInTableCaseSqlServer(IDbCommand cmd, string tableSchema, string tableName, string keyColumns)
    {
        BindIdentifierParameters(cmd, ("@objname", SqlServerObjectName(tableSchema, tableName)));
        cmd.CommandText = "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@objname)";
        var columns = ReadStringColumn(cmd);
        cmd.Parameters.Clear();
        return string.Join(",", Identifier.SplitDelimitedList(keyColumns, Platform.SqlServer).Select(key =>
        {
            var nullable = key.StartsWith('*') ? "*" : "";
            var name = Identifier.Unwrap(key.TrimStart('*').Trim(), Platform.SqlServer);
            var inTableCase = columns.Contains(name, StringComparer.Ordinal)
                ? name
                : columns.Where(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)).ToList() is [var only] ? only : name;
            return $"{nullable}[{Identifier.EscapeDelimited(inTableCase, Platform.SqlServer)}]";
        }));
    }

    // SQL Server recognises the NULL-safe form and joins by it as it does by =, but not where it has to convert text to a
    // datetimeoffset or hierarchyid itself: 8,000 rows took over ten seconds instead of 0.05. Hence the CAST.
    private static string BuildSqlServerMatchColumns(string keyColumns, IReadOnlyList<MergeColumnInfo> columns = null) =>
        string.Join(" AND ", Identifier.SplitDelimitedList(keyColumns, Platform.SqlServer).Select(c =>
        {
            var name = Identifier.Unwrap(c.TrimStart('*').Trim(), Platform.SqlServer);
            var (source, target) = ($"Source.{SqlServerBracket(name)}", $"Target.{SqlServerBracket(name)}");
            if (!c.StartsWith('*')) return $"{source} = {target}";
            if (columns?.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.DataType.ToUpperInvariant() is ("DATETIMEOFFSET" or "HIERARCHYID") and var type)
                source = $"CAST({source} AS {type})";
            return $"({source} = {target} OR ({source} IS NULL AND {target} IS NULL))";
        }));

    private static string GetJsonSelectColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys)
        => JsonSelectColumnsSqlServer(ReadTableShapeSqlServer(cmd, tableSchema, tableName, jsonKeys).Columns);

    private static string SqlServerBracket(string name) => $"[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]";

    // The OPENJSON source's select list. A spatial value arrives as its text with its SRID beside it (#584: a NULL one
    // takes the type's default); a character column takes whichever of its two readings is set (#567).
    internal static string JsonSelectColumnsSqlServer(IReadOnlyList<MergeColumnInfo> columns) =>
        columns.Count == 0 ? null : string.Join(",", columns.Select(c =>
        {
            var column = SqlServerBracket(c.Name);
            if (c.IsGeometry)
            {
                var spatialType = c.DataType.Equals("geography", StringComparison.OrdinalIgnoreCase) ? "geography" : "geometry";
                return $"{spatialType}::STGeomFromText({column}, COALESCE({SqlServerBracket(c.Name + ".STSrid")}, {DefaultSridSqlServer(spatialType)})) AS {column}";
            }
            return ReadTwiceFromJsonSqlServer(c) ? $"{EitherReadingSqlServer(columns, c)} AS {column}" : column;
        }));

    // A json column too: OPENJSON reads an object or array into one as NULL, with no error, unless the column says AS JSON.
    internal static bool ReadTwiceFromJsonSqlServer(MergeColumnInfo c) =>
        IsSqlServerCharacterType(c.DataType) || c.DataType.Equals("json", StringComparison.OrdinalIgnoreCase);

    // The json cast also puts the text in the form the stored value has, so spacing alone is no change.
    internal static string EitherReadingSqlServer(IReadOnlyList<MergeColumnInfo> columns, MergeColumnInfo c)
    {
        var either = $"COALESCE({SqlServerBracket(c.Name)}, {AsJsonNameSqlServer(columns, c)})";
        return IsSqlServerCharacterType(c.DataType) ? InColumnCollationSqlServer(either, c) : $"CAST({either} AS JSON)";
    }

    // VARCHAR read from JSON or XML is in the database's code page, and a character that page lacks becomes a question mark.
    // So a column in another collation is read as NVARCHAR and converted in its own, which also lets the #temp copy of the
    // rows be compared with it. Every other column is read as it always was.
    internal static string InColumnCollationSqlServer(string value, MergeColumnInfo c)
    {
        if (c.Collation == null) return value;
        var collated = $"{value} COLLATE {c.Collation}";
        return IsSqlServerCodePageType(c.DataType) ? $"CAST({collated} AS VARCHAR(MAX))" : collated;
    }

    // A character its column's code page lacks is stored as a question mark, or as a similar character, with no error: here
    // each such text is read again as NVARCHAR and compared with what the column would hold. Only a delivery with a
    // character outside ASCII pays for it. A row an insert-only delivery skips is not refused, but one whose key cannot be
    // stored always is: it would be taken for the row the changed key names.
    internal static string RefuseUnfitTextSqlServer(IReadOnlyList<MergeColumnInfo> columns, bool isXml, string keyColumns, string target, string hint, bool updatesRows)
    {
        var read = (columns ?? []).Select(c => !IsSqlServerCodePageType(c.DataType) ? c : new MergeColumnInfo
        {
            Name = c.Name, DataType = c.DataType, JsonParseType = "NVARCHAR(MAX)", Collation = c.Collation ?? "DATABASE_DEFAULT"
        }).ToList();
        var texts = read.Where(c => IsSqlServerCodePageType(c.DataType)).Select((c, i) => (Column: c, Alias: $"[v_ss_Text{i}]")).ToList();
        if (texts.Count == 0) return "";

        // As bytes, not with a COLLATE: before SQL Server 2016 one cannot be applied to an expression that holds another.
        static string Unfit((MergeColumnInfo Column, string Alias) t) =>
            $"CAST(CAST(Source.{SqlServerBracket(t.Column.Name)} AS NVARCHAR(MAX)) AS VARBINARY(MAX)) <> CAST(Source.{t.Alias} AS VARBINARY(MAX))";
        var keys = Identifier.SplitDelimitedList(keyColumns ?? "", Platform.SqlServer)
            .Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), Platform.SqlServer)).ToHashSet(StringComparer.InvariantCultureIgnoreCase);
        var always = texts.Where(t => updatesRows || keys.Contains(t.Column.Name)).Select(Unfit).ToList();
        var ifNew = texts.Where(t => !updatesRows && !keys.Contains(t.Column.Name)).Select(Unfit).ToList();
        if (ifNew.Count > 0)
            always.Add($"(({string.Join(" OR ", ifNew)})\r\n        AND NOT EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {BuildSqlServerMatchColumns(keyColumns, columns)}))");

        var raw = string.Join(",", texts.Select(t => (isXml ? $"Src.n.value(N'({XPathNode(t.Column.Name, canBeEmpty: true)})[1]','NVARCHAR(MAX)')"
            : $"COALESCE({SqlServerBracket(t.Column.Name)}, {AsJsonNameSqlServer(read, t.Column)})") + $" AS {t.Alias}"));
        var rows = isXml
            ? $"SELECT {XmlShredSelectColumnsSqlServer(read)},{raw}\r\n    FROM @v_xml.nodes('/rows/row') AS Src(n)"
            : $"SELECT {JsonSelectColumnsSqlServer(read)},{raw}\r\n    FROM OPENJSON(@v_json)\r\n    WITH (\r\n{JsonColumnDefinitionsSqlServer(read)}\r\n    )";
        var beyondAscii = $"{(isXml ? "CAST(@v_xml AS NVARCHAR(MAX))" : "@v_json")} COLLATE Latin1_General_BIN2 LIKE N'%[^' + NCHAR(1) + N'-' + NCHAR(127) + N']%'";
        return $"IF ({beyondAscii}{(isXml ? "" : " OR @v_json LIKE N'%\\u%'")})\r\nAND EXISTS (SELECT 1 FROM (\r\n  {rows}\r\n) AS Source\r\n WHERE {string.Join("\r\n    OR ", always)})\r\n" +
               "BEGIN\r\n" +
               $"  RAISERROR(N'The text for {target.Replace("'", "''").Replace("%", "%%")} has a character that its column''s code page does not have, and would be stored as another one.', 16, 1);\r\n" +
               "  RETURN;\r\nEND;\r\n";
    }

    // Ends the part of a script that only reads. A preview runs that part, so that it refuses what the deploy will, in the same words.
    private const string RowsChecked = "SchemaSmith: every row is checked by here, and none is changed yet.";

    /// <summary>The part of a merge script that checks its rows against the table and changes nothing; null for a script without one.</summary>
    internal static string RowCheckOf(Platform platform, string script)
    {
        var at = script.LastIndexOf($"-- {RowsChecked}", StringComparison.Ordinal);
        if (at < 0) return null;
        var check = script[..at];
        return platform.GetBasePlatform() switch
        {
            Platform.PostgreSQL => $"{check}\nEND {PostgreSqlBlockTag.Match(check).Groups["tag"].Value} LANGUAGE plpgsql;",
            Platform.MySQL => check.Replace(ScriptTransactionMySql, "", StringComparison.Ordinal),
            _ => check
        };
    }

    /// <summary>Asks the server, for a preview, whether a merge script would refuse its rows because two of them have one key. Nothing is changed.</summary>
    /// <returns>The error the script would end with, and what it was compared with; null when it would not, and when it does not check that.</returns>
    /// <exception cref="DbException">The rows could not be compared with the table as it is now.</exception>
    internal static string TwoRowsOfOneKey(Platform platform, IDbCommand command, string script)
    {
        if (command == null || string.IsNullOrEmpty(script) || RowCheckOf(platform, script) is not { } check) return null;
        command.Parameters?.Clear();
        command.CommandText = check;
        try
        {
            command.ExecuteNonQuery();
        }
        catch (System.Data.Common.DbException ex) when (ex.Message.Contains(TwoRows, StringComparison.OrdinalIgnoreCase))
        {
            return InOwnWords(ex, platform, [script]).Message + AsTheTableIsNow + TellThemApart;
        }
        if (platform.GetBasePlatform() != Platform.MySQL) return null;
        command.CommandText = $"SELECT {RowMergeMySql.KeysToRefuse}";
        return command.ExecuteScalar() is { } keys and not DBNull && Convert.ToInt64(keys, CultureInfo.InvariantCulture) > 0 ? SameRowMySql(script) + AsTheTableIsNow + TellThemApart : null;
    }

    /// <summary>
    /// MySQL and MariaDB have no error of the user's own inside an UPDATE, so there a refusal is a text that does not convert or a number
    /// out of range, and the server's message speaks of that. This says what the other engines say; any other error is returned as it is.
    /// </summary>
    internal static Exception InOwnWords(Exception error, Platform platform, IEnumerable<string> batches, string table = null)
    {
        if (platform.GetBasePlatform() != Platform.MySQL || error is not System.Data.Common.DbException) return error;
        if (error.Message.Contains($"'{RowMergeMySql.SameKey}'", StringComparison.OrdinalIgnoreCase))
            return new InvalidOperationException(SameRowMySql(ScriptsWith(RowMergeMySql.SameKey), table), error);
        return error.Message.Contains(CharacterLost, StringComparison.Ordinal)
            ? new InvalidOperationException($"The text for {FilledTableMySql(ScriptsWith(CharacterLost), table)} has a character that its column's character set does not have, and would be stored as another one.", error)
            : error;

        string ScriptsWith(string mark) => string.Join("\n", batches.Where(b => b.Contains(mark, StringComparison.Ordinal)));
    }

    private static string SameRowMySql(string script, string otherwise = null) =>
        $"Two rows of the data would change the same row of {FilledTableMySql(script, otherwise)}.";

    private static string FilledTableMySql(string script, string otherwise) =>
        GeneratedScriptContent.FilledTablesMySql(script) is [var table] ? table : otherwise ?? "a table";

    // The largest BIGINT. Adding to it is an error whatever the sql_mode, and the server's message quotes it.
    private const string CharacterLost = "9223372036854775807";

    /// <summary>True in SQL where a text has a character that the character set lacks: without a strict sql_mode the server stores a question mark for it. Null for a set that has them all.</summary>
    internal static string LosesACharacterMySql(string text, string characterSet) =>
        characterSet == null || characterSet.Equals("utf8mb4", StringComparison.OrdinalIgnoreCase) ? null
            : $"LENGTH({text}) <> CHAR_LENGTH({text}) AND CONVERT(CONVERT({text} USING {characterSet}) USING utf8mb4) COLLATE utf8mb4_bin <> CONVERT({text} USING utf8mb4) COLLATE utf8mb4_bin";

    internal const string TwoRows = "two rows of the data";

    /// <summary>What to do about two rows of one key, for the end of that refusal.</summary>
    internal const string TellThemApart = " Name match columns that tell the rows apart, or give the table the rows of that key that the file has.";

    /// <summary>Starts a preview's warning of what the stored rows would make the deploy refuse. Its reason follows.</summary>
    public const string WouldFailWarning = "The deploy would fail. ";

    /// <summary>A preview's warning of a refusal that the stored rows decide.</summary>
    internal static string TheDeployWouldFail(string refused)
    {
        var said = SqlStateOfPostgreSql.Replace(refused, "");
        return $"{WouldFailWarning}{char.ToUpperInvariant(said[0])}{said[1..]}";
    }

    private static readonly Regex SqlStateOfPostgreSql = new("^[0-9A-Z]{5}: ", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string AsTheTableIsNow = " (compared with the table as it is now; a script earlier in this run that changes these rows is not counted).";

    private static readonly Regex PostgreSqlBlockTag = new(@"^DO (?<tag>\$\w*\$)", RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // MERGE refuses to change a row twice, but not when one of the two rows is what the table holds: then it takes the other,
    // and the next deploy takes the first again. The rows are compared with the table only when two of them have one key.
    // Where the table holds each of a key's rows as delivered there is nothing to do, and the merge leaves them alone.
    private static string RefuseTwoRowsOfOneKeySqlServer(IReadOnlyList<MergeColumnInfo> columns, string sourceSelect, string keyColumns, string target, string hint)
    {
        var updateColumns = UpdatableColumnsSqlServer(columns);
        if (updateColumns.Count == 0) return "";
        var keys = KeysOfRowsSqlServer(columns, keyColumns);
        var match = BuildSqlServerMatchColumns(keyColumns, columns);
        return $"IF EXISTS (SELECT 1 FROM (\r\n{sourceSelect}\r\n) AS Source GROUP BY {keys} HAVING COUNT(*) > 1)\r\n" +
               $"IF EXISTS (SELECT 1 FROM ({CountRowsOfOneKeySqlServer(columns, sourceSelect, keyColumns)}) AS Source\r\n WHERE Source.{SameKeySqlServer} > 1\r\n" +
               $"   AND EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {match})\r\n   AND NOT {HeldAsDeliveredSqlServer(updateColumns, keyColumns, target, hint, match)})\r\n" +
               "BEGIN\r\n" +
               $"  RAISERROR(N'Two rows of the data would change the same row of {target.Replace("'", "''").Replace("%", "%%")}.', 16, 1);\r\n" +
               "  RETURN;\r\nEND;\r\n";
    }

    private const string SameKeySqlServer = "[v_ss_SameKey]";

    // The comparison can be neither true nor false, and MERGE then changes nothing.
    private static string HeldAsDeliveredSqlServer(IEnumerable<MergeColumnInfo> updateColumns, string keyColumns, string target, string hint, string match) =>
        $"EXISTS (SELECT 1 FROM {target} AS Target{hint} WHERE {match} AND CASE WHEN {BuildUpdateCompareSqlServer(updateColumns, keyColumns)} THEN 1 ELSE 0 END = 0)";

    private static string CountRowsOfOneKeySqlServer(IReadOnlyList<MergeColumnInfo> columns, string sourceSelect, string keyColumns) =>
        $"SELECT Source.*, COUNT(*) OVER (PARTITION BY {KeysOfRowsSqlServer(columns, keyColumns)}) AS {SameKeySqlServer} FROM (\r\n{sourceSelect}\r\n) AS Source";

    // Two of these are read as text, in which one value has more than one spelling.
    private static string KeysOfRowsSqlServer(IReadOnlyList<MergeColumnInfo> columns, string keyColumns) =>
        string.Join(", ", Identifier.SplitDelimitedList(keyColumns, Platform.SqlServer).Select(k =>
        {
            var name = Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), Platform.SqlServer);
            var type = columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.DataType.ToUpperInvariant();
            return type is "DATETIMEOFFSET" or "HIERARCHYID" ? $"CAST(Source.{SqlServerBracket(name)} AS {type})" : $"Source.{SqlServerBracket(name)}";
        }));

    private static bool IsSqlServerCodePageType(string dataType) => dataType?.ToLowerInvariant() is "char" or "varchar" or "text";

    // Style 1 keeps a value that is white space alone; without it the parser drops one.
    internal static string XmlLiteralSqlServer(string literal) => $"CONVERT(XML, {literal}, 1)";

    // B1: the XML-shred select list. The delivery XML shape is <rows><row><c n="ColName">value</c>…</row></rows>; each
    // column is shredded with Src.n.value(N'(c[@n="ColName"]/text())[1]', <type>). NULL = absent <c>.
    internal static string XmlShredSelectColumnsSqlServer(IReadOnlyList<MergeColumnInfo> columns)
    {
        if (columns.Count == 0) return "*";

        static string Node(string name, bool canBeEmpty = false) => $"({XPathNode(name, canBeEmpty)})[1]";

        return string.Join(",", columns.Select(c =>
        {
            var alias = SqlServerBracket(c.Name);
            if (c.IsGeometry)
            {
                var spatialType = c.DataType.Equals("geography", StringComparison.OrdinalIgnoreCase) ? "geography" : "geometry";
                // WKT + SRID companion (<c n="Col.STSrid">), mirroring the JSON path's [Col]/[Col.STSrid] pair.
                return $"{spatialType}::STGeomFromText(Src.n.value(N'{Node(c.Name)}','NVARCHAR(MAX)'), COALESCE(Src.n.value(N'{Node(c.Name + ".STSrid")}','INT'), {DefaultSridSqlServer(spatialType)})) AS {alias}";
            }
            if (c.IsBinary)
                // Delivery stores binary as base64 text; xs:base64Binary decodes it in-shred (a straight
                // CAST to VARBINARY would hex-interpret the text, corrupting the bytes).
                return $"Src.n.value(N'xs:base64Binary({Node(c.Name, true)})','{c.JsonParseType}') AS {alias}";
            if (c.IsXml)
                // .value() cannot return the xml type; shred as NVARCHAR(MAX) and let the INSERT implicitly
                // convert the text into the xml column.
                return $"Src.n.value(N'{Node(c.Name)}','NVARCHAR(MAX)') AS {alias}";
            return $"{InColumnCollationSqlServer($"Src.n.value(N'{Node(c.Name, IsSqlServerCharacterType(c.DataType))}','{c.JsonParseType}')", c)} AS {alias}";
        }));
    }

    internal static string InsertColumnsSqlServer(IReadOnlyList<MergeColumnInfo> columns) =>
        columns.Count == 0 ? null : string.Join(",\r\n", columns.Select(c => $"        {SqlServerBracket(c.Name)}"));

    private static List<MergeColumnInfo> UpdatableColumnsSqlServer(IEnumerable<MergeColumnInfo> columns) =>
        columns.Where(c => !c.IsIdentity).ToList();

    private static string SqlServerObjectName(string schema, string name) =>
        $"[{Identifier.EscapeDelimited(schema, Platform.SqlServer)}].[{Identifier.EscapeDelimited(name, Platform.SqlServer)}]";

    private static string SourceColumnsSqlServer(IEnumerable<MergeColumnInfo> columns) =>
        string.Join(",\r\n", columns.Select(c => $"        Source.{SqlServerBracket(c.Name)}"));

    internal static string PgQuote(string name) => $"\"{Identifier.EscapeDelimited(name, Platform.PostgreSQL)}\"";

    private static string PgObjectName(string schema, string name) => $"{PgQuote(schema)}.{PgQuote(name)}";

    // The <c n="name"> element's text, as an XPath written inside a SQL string literal. XPath has no escape for the quote
    // that delimits a string, so a name holding a double quote is a concat() of its pieces; the literal doubles the quote.
    // An empty element has no text node, so a column that can hold an empty string or no bytes is read by the element itself.
    // For any other type an empty element is no value, as it always was.
    internal static string XPathNode(string name, bool canBeEmpty = false)
    {
        var test = !name.Contains('"') ? $"\"{name}\""
            : "concat(" + string.Join(",'\"',", name.Split('"').Select(part => $"\"{part}\"")) + ")";
        return $"c[@n={test}]{(canBeEmpty ? "" : "/text()")}".Replace("'", "''");
    }

    internal static string MyQuote(string name) => $"`{Identifier.EscapeDelimited(name, Platform.MySQL)}`";

    private static string MyObjectName(string database, string name) => $"{MyQuote(database)}.{MyQuote(name)}";

    // A key as a JSON path member, written inside a MySQL string literal. A plain name stays bare, as scripts have always
    // written it; any other is quoted ("key") with its backslash and double quote escaped for the path, and the literal's
    // backslash and quote then escaped for MySQL.
    internal static string MyJsonPathMember(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$") ? name
            : ("\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"").Replace("\\", "\\\\").Replace("'", "''");

    private static bool NeedsIdentityInsertSqlServer(IDbCommand cmd, string tableSchema, string tableName)
        => (SqlServerTargetFlags(cmd, tableSchema, tableName) & 1) != 0;

    // 1: an identity column. 2: memory-optimized (OBJECTPROPERTY returns NULL before 2014). 4: an append-only ledger
    // table -- sys.tables.ledger_type is a 2022 column, so the text naming it is only compiled there. One round trip,
    // because the merge builder's catalog reads are a fixed sequence.
    internal static int SqlServerTargetFlags(IDbCommand cmd, string tableSchema, string tableName)
    {
        BindIdentifierParameters(cmd, ("@objname", SqlServerObjectName(tableSchema, tableName)));
        cmd.CommandText = $@"
DECLARE @v_ss_ledger INT = 0;
IF CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), 4) AS INT) >= 16
    EXEC sp_executesql N'SELECT @l = ledger_type FROM sys.tables WHERE [object_id] = OBJECT_ID(@o)',
         N'@o NVARCHAR(776), @l INT OUTPUT', @o = @objname, @l = @v_ss_ledger OUTPUT;
SELECT CASE WHEN EXISTS (SELECT * FROM sys.identity_columns WHERE [object_id] = OBJECT_ID(@objname)) THEN 1 ELSE 0 END
     + CASE WHEN OBJECTPROPERTY(OBJECT_ID(@objname), 'TableIsMemoryOptimized') = 1 THEN 2 ELSE 0 END
     + CASE WHEN @v_ss_ledger = 3 THEN 4 ELSE 0 END
";
        return cmd.ExecuteScalar() switch
        {
            bool b => b ? 1 : 0,
            int i => i,
            var other => int.TryParse(other?.ToString(), out var n) ? n : 0
        };
    }

    // The OPENJSON WITH clause's column types: a cast target for shredding, not a DDL rendering, so it stays separate from
    // the catalog-derived DataType function the engine scripts use; TIME needs no precision for the reason given at
    // ReadTableShapeSqlServer.
    // #567: OPENJSON reads an object or array value as NULL into a plain column, so a character column has a second,
    // AS JSON, reading under a name of its own. OPENJSON takes the first of two columns with one name without a word, so
    // that name is no column's: compared more loosely than any collation does, and numbered by position when it is taken.
    internal static string AsJsonNameSqlServer(IReadOnlyList<MergeColumnInfo> columns, MergeColumnInfo column)
    {
        const CompareOptions loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;
        bool Taken(string name) => name.Length > 128 ||
            columns.Any(c => CultureInfo.InvariantCulture.CompareInfo.Compare(c.Name.TrimEnd(), name, loose) == 0);

        var candidate = $"{column.Name} (as JSON)";
        var number = columns.TakeWhile(c => c.Name != column.Name).Count();
        while (Taken(candidate))
        {
            candidate = $"(as JSON {number})";
            number += columns.Count;
        }
        return SqlServerBracket(candidate);
    }

    // #584: a NULL spatial value has no SRID, and STGeomFromText refuses a NULL one even for NULL text; a value from a file
    // written without its SRID has none either. Each takes the type's own default.
    internal static string DefaultSridSqlServer(string spatialType) =>
        spatialType.Equals("geography", StringComparison.OrdinalIgnoreCase) ? "4326" : "0";

    internal static bool IsSqlServerCharacterType(string dataType) =>
        dataType?.ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext";

    // A column's name as the key in a quoted JSON path ($."key"), inside a T-SQL literal: a backslash and a double quote
    // escaped for the path, a single quote doubled for the literal.
    private static string SqlServerJsonPathKey(string name) => name.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("'", "''");

    private static string GetJsonColumnDefinitionsSqlServer(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys)
        => JsonColumnDefinitionsSqlServer(ReadTableShapeSqlServer(cmd, tableSchema, tableName, jsonKeys).Columns);

    // A character or json column is read twice: plainly, which gives NULL for an object or array value, and AS JSON, which gives
    // NULL for anything else. The select takes whichever is set (#567).
    internal static string JsonColumnDefinitionsSqlServer(IReadOnlyList<MergeColumnInfo> columns) =>
        columns.Count == 0 ? null : string.Join(",\r\n", columns.Select(c =>
        {
            var definition = $"           {SqlServerBracket(c.Name)} {(c.DataType.Equals("json", StringComparison.OrdinalIgnoreCase) ? "NVARCHAR(MAX)" : OpenJsonTypeSqlServer(c))}";
            if (c.IsGeometry) definition += $", {SqlServerBracket(c.Name + ".STSrid")} INT";
            if (ReadTwiceFromJsonSqlServer(c))
                definition += $",\r\n           {AsJsonNameSqlServer(columns, c)} NVARCHAR(MAX) '$.\"{SqlServerJsonPathKey(c.Name)}\"' AS JSON";
            return definition;
        }));

    // Text and spatial values are read whole: read at the column's own length, a longer value was cut to it before the
    // table could refuse it.
    private static string OpenJsonTypeSqlServer(MergeColumnInfo c)
    {
        switch (c.DataType.ToLowerInvariant())
        {
            case "char" or "varchar" or "text": return c.Collation == null ? "VARCHAR(MAX)" : "NVARCHAR(MAX)";
            case "nchar" or "nvarchar" or "ntext": return "NVARCHAR(MAX)";
        }
        var declared = c.DeclaredType ?? c.DataType;
        var upper = declared.ToUpperInvariant();
        var type = upper switch
        {
            "HIERARCHYID" or "GEOGRAPHY" or "GEOMETRY" or "VECTOR" => "NVARCHAR(MAX)",
            "DATETIMEOFFSET" => "NVARCHAR(50)",
            "IMAGE" => "VARBINARY(MAX)",
            _ => declared
        };
        return type + upper switch
        {
            // OPENJSON refuses a binary value longer than this itself.
            "BINARY" or "VARBINARY" => $"({(c.MaxLength == -1 ? "MAX" : c.MaxLength.ToString(CultureInfo.InvariantCulture))})",
            "NUMERIC" or "DECIMAL" => $"({c.Precision}, {c.Scale})",
            "DATETIME2" => $"({c.DateTimePrecision})",
            "XML" when c.XmlSchemaCollection != null => $"({c.XmlSchemaCollection})",
            _ => ""
        };
    }

    private static string GetInsertColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys)
        => InsertColumnsSqlServer(ReadTableShapeSqlServer(cmd, tableSchema, tableName, jsonKeys).Columns);

    private static string GetUpdateColumnsSqlServer(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys)
    {
        var updatable = UpdatableColumnsSqlServer(ReadTableShapeSqlServer(cmd, tableSchema, tableName, jsonKeys).Columns);
        return updatable.Count == 0 ? null : string.Join(",", updatable.Select(c => SqlServerBracket(c.Name)));
    }

    #endregion

    #region PostgreSQL Implementation

    private static string BuildMergeScriptPostgreSql(IDbCommand cmd, string tableSchema, string tableName,
        bool updateDescendents, string tableData, string keyColumns, bool mergeUpdate, bool mergeDelete,
        bool disableTriggers, bool disableRules, bool tokenizeScripts, string mergeFilter, string declaredColumns, bool declaredColumnsOnly,
        string destSchemaOverride = null, int pgServerVersionNum = 0, bool isXml = false, string contentFileToken = null)
    {
        tableSchema = Identifier.Unwrap(tableSchema.Trim(), Platform.PostgreSQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.PostgreSQL);

        // destSchema is the identifier used in EMITTED destination refs; tableSchema is used
        // for catalog probes against the source database. They differ only when DataTongs is
        // extracting in schema-template mode (override = "{{SchemaName}}").
        var destSchema = string.IsNullOrEmpty(destSchemaOverride)
            ? tableSchema
            : Identifier.Unwrap(destSchemaOverride.Trim(), Platform.PostgreSQL);

        var shape = ReadTableShapePostgreSql(cmd, tableSchema, tableName, null);
        (tableData, var dataKeys) = AlignContent(tableData, isXml, tokenizeScripts, declaredColumns, declaredColumnsOnly, Platform.PostgreSQL, tableName, shape.Columns.Select(c => c.Name).ToList());
        keyColumns = MarkNullableKeys(Platform.PostgreSQL, keyColumns, shape.Columns);
        AddNullKeys(Platform.PostgreSQL, dataKeys, keyColumns, shape.Columns);
        if (dataKeys != null) shape.Columns.RemoveAll(c => !dataKeys.Contains(c.Name));
        RefuseSridClash(Platform.PostgreSQL, shape.Columns);
        if (!tokenizeScripts) RefuseOffsets(Platform.PostgreSQL, tableData, isXml, shape.Columns);
        var unsupportedComments = UnsupportedColumnCommentsPostgreSql(shape);
        var matchColumns = BuildPostgreSqlMatchColumns(keyColumns, shape.Columns);
        var identAndSeq = shape.IdentityAndSequence;
        // B1: the row source is the only thing that differs by encoding — xmltable() is PostgreSQL's
        // structural twin of JSON_ARRAY_ELEMENTS + jsonColumns, addressed by the same <c n="Col"> shape the
        // SQL Server XML shred reads. geometry/bytea/array columns are extracted as text and cast in the
        // wrapping SELECT (BuildXmlColumnExpressionsPostgreSql) with the expressions the JSON row source
        // uses, so the two cannot drift.
        var jsonColumns = isXml ? null : JsonColumnDefinitionsPostgreSql(shape.Columns);
        var xmlColumnList = isXml ? BuildXmlColumnsPostgreSql(shape.Columns) : null;
        var xmlColumnExprs = isXml ? BuildXmlColumnExpressionsPostgreSql(shape.Columns) : null;

        // Content-file token: see SQL Server method — DataTongs passes the exact key it wrote, so
        // the fallback derivation below (the same shared derivation) only serves non-tokenizing callers.
        var contentToken = contentFileToken
            ?? BuildContentFileToken(tableSchema, tableName, !string.IsNullOrEmpty(destSchemaOverride));
        var jsonValue = tokenizeScripts
            ? $"{{{{{contentToken}}}}}"
            : tableData?.Replace("'", "''");
        var tag = PostgreSqlDataBlockTag(jsonValue);
        var dataLiteral = DataLiteral(ContentMark(contentFileToken, tokenizeScripts, tableData, isXml, declaredColumns, Platform.PostgreSQL, shape.Columns.Select(c => c.Name)) + $"'{jsonValue}'",
            "", contentFileToken != null && !tokenizeScripts);
        if (!isXml && dataLiteral.StartsWith("REPLACE(", StringComparison.Ordinal)) dataLiteral += "::JSON";

        var modernDelete = pgServerVersionNum == 0 || pgServerVersionNum >= 17;
        var legacyUpsert = UpsertsWithoutMergePostgreSql(pgServerVersionNum, disableRules);
        var target = PgObjectName(destSchema, tableName);
        var switchesOff = SwitchesOffPostgreSql(target, updateDescendents, disableTriggers, disableRules);
        var rowSource = isXml
            ? $@"SELECT {xmlColumnExprs} FROM xmltable('/rows/row' PASSING v_xml
             COLUMNS {xmlColumnList}) AS ""x"""
            : $@"WITH my_tables(arr) AS (VALUES(v_json::JSON))
    SELECT {jsonColumns}
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem";
        // MERGE has no WHEN NOT MATCHED BY SOURCE before 17, so the delete is a statement of its own. It stands before the
        // triggers and rules are switched back on.
        var deleteSql = mergeDelete && !modernDelete ? DeleteOnAbsencePostgreSql(target, updateDescendents, rowSource, keyColumns, shape.Columns, mergeFilter) : "";

        string mergeSQL;
        if (legacyUpsert)
        {
            mergeSQL = BuildPostgreSqlLegacyUpsert(shape, tableName, destSchema, updateDescendents,
                mergeUpdate, switchesOff, dataLiteral, tag, rowSource, keyColumns, identAndSeq,
                unsupportedComments, isXml, deleteSql);
        }
        else
        {
        var dataDeclareLine = isXml ? $"  v_xml XML = XMLPARSE(DOCUMENT {dataLiteral});\n" : $"  v_json JSON = {dataLiteral};\n";
        mergeSQL = (string.IsNullOrEmpty(unsupportedComments) ? "" : unsupportedComments + "\n")
            + $@"
DO {tag}
DECLARE
{dataDeclareLine}  nextval BIGINT;
{HeldRowsDeclarePostgreSql}{(switchesOff.Length > 0 ? "  back_on TEXT;\n" : "")}BEGIN
{RefuseTwoRowsOfOneKeyPostgreSql(shape, destSchema, tableName, updateDescendents, mergeUpdate, rowSource, keyColumns, isXml)}
{switchesOff}
MERGE INTO {(updateDescendents ? "" : "ONLY ")}{PgObjectName(destSchema, tableName)} AS ""Target""
USING (
    {(mergeUpdate && UpdatableColumnsPostgreSql(shape).Count > 0 ? NumberedRowsPostgreSql(rowSource) : rowSource)}
) AS ""Source""
ON {matchColumns}
";

        // A table whose only columns are identity, serial or generated has nothing to update.
        var updateColumns = mergeUpdate ? UpdatableColumnsPostgreSql(shape) : new List<MergeColumnInfo>();
        if (updateColumns.Count > 0)
        {
            mergeSQL += $"""

WHEN MATCHED AND ({UpdateComparePostgreSql(shape, updateColumns)}) AND {IsNotHeldPostgreSql} THEN
  UPDATE SET
{string.Join(",\r\n", updateColumns.Select(c => $"        {PgQuote(c.Name)} = \"Source\".{PgQuote(c.Name)}"))}
""";
        }

        var insertColumns = InsertColumnsPostgreSql(shape.Columns);
        mergeSQL += $@"

 WHEN NOT MATCHED {(mergeDelete && modernDelete ? "BY TARGET " : "")}THEN -- 'BY TARGET' requires PostgreSQL v17+; add it only when the v17 delete-on-absence clause is also emitted
   INSERT (
 {insertColumns}
   ) {(!string.IsNullOrEmpty(identAndSeq) ? $"OVERRIDING {identAndSeq.Split("=")[2]} VALUE" : "")}
  VALUES (
 {string.Join(",\n", shape.Columns.Select(c => $"        \"Source\".{PgQuote(c.Name)}"))}
   )
 ";

        if (mergeDelete && modernDelete)
        {
            mergeSQL += $@"

 WHEN NOT MATCHED BY SOURCE{(string.IsNullOrWhiteSpace(mergeFilter) ? "" : $" AND ({mergeFilter})")} THEN -- Requires PostgreSQL v17+
   DELETE
 ";
        }

        mergeSQL += $@";
{deleteSql}{(switchesOff.Length > 0 ? SwitchesOnPostgreSql() : "")}
{PostgreSqlSetValStatement(identAndSeq, destSchema, tableName)}

END {tag} LANGUAGE plpgsql;
";
        }

        return mergeSQL;
    }

    // MERGE is a v15 feature. 15 and 16 refuse it on a table that has a rule, also when the rule is off.
    internal static bool UpsertsWithoutMergePostgreSql(int serverVersionNum, bool disableRules) =>
        serverVersionNum != 0 && (serverVersionNum < 15 || (disableRules && serverVersionNum < 17));

    private static string DeleteOnAbsencePostgreSql(string target, bool updateDescendents, string rowSource, string keyColumns, IReadOnlyList<MergeColumnInfo> columns, string mergeFilter) =>
        $"""
DELETE FROM {(updateDescendents ? "" : "ONLY ")}{target} AS "Target"
 WHERE {(string.IsNullOrWhiteSpace(mergeFilter) ? "" : $"({mergeFilter}) AND ")}NOT EXISTS (
   SELECT 1
     FROM ({rowSource}) AS "DeleteSource"
    WHERE {BuildPostgreSqlMatchColumns(keyColumns, columns, "DeleteSource")}
 );

""";

    // MergeDisableTriggers and MergeDisableRules turn off the triggers and rules that are on and turn those same ones back on,
    // each in the mode it had: ENABLE TRIGGER ALL turned on one the user keeps off, and made a replica or always trigger an
    // ordinary one. Runs in the delivery's DO block, so a refused row, a cancelled run or a lost connection takes the change
    // back with it.
    // PostgreSQL enforces foreign keys and deferrable unique and exclusion constraints with triggers of its own. Those stay
    // on: off, a row the table's keys refuse was stored. A trigger's copy on a partition is marked internal before
    // PostgreSQL 15 and belongs to no constraint.
    // ALTER TABLE refuses a table that has a deferred check waiting, so the deferrable constraints are checked first. One
    // whose name a constraint that cannot be deferred shares in its schema stays immediate: SET CONSTRAINTS takes both.
    internal static string SwitchesOffPostgreSql(string target, bool withDescendants, bool triggers, bool rules, string backOn = "back_on")
    {
        if (!triggers && !rules) return "";
        var literal = target.Replace("'", "''");
        var tables = withDescendants
            ? $"(WITH RECURSIVE r AS (SELECT '{literal}'::regclass::oid AS oid UNION SELECT i.inhrelid FROM pg_inherits i JOIN r ON i.inhparent = r.oid) SELECT oid FROM r)"
            : $"('{literal}'::regclass)";
        const string mode = "WHEN 'R' THEN 'REPLICA ' WHEN 'A' THEN 'ALWAYS ' ELSE '' END";
        var ownTriggers = $"FROM pg_trigger WHERE tgenabled <> 'D' AND tgrelid IN {tables}\n" +
                          "      AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.oid = tgconstraint AND c.contype <> 't')";
        var ownRules = $"FROM pg_rewrite WHERE ev_enabled <> 'D' AND ev_type <> '1' AND ev_class = '{literal}'::regclass";
        var on = new List<string>();
        var off = new List<string>();
        if (triggers)
        {
            on.Add($"(SELECT string_agg(format('ALTER TABLE ONLY %s ENABLE %sTRIGGER %I;', tgrelid::regclass, CASE tgenabled {mode}, tgname), ' ')\n      {ownTriggers})");
            off.Add($"(SELECT string_agg(format('ALTER TABLE ONLY %s DISABLE TRIGGER %I;', tgrelid::regclass, tgname), ' ')\n      {ownTriggers})");
        }
        if (rules)
        {
            on.Add($"(SELECT string_agg(format('ALTER TABLE ONLY %s ENABLE %sRULE %I;', ev_class::regclass, CASE ev_enabled {mode}, rulename), ' ')\n      {ownRules})");
            off.Add($"(SELECT string_agg(format('ALTER TABLE ONLY %s DISABLE RULE %I;', ev_class::regclass, rulename), ' ')\n      {ownRules})");
        }
        string Constraints(string timing, string which) =>
            $"(SELECT 'SET CONSTRAINTS ' || string_agg(DISTINCT format('%I.%I', nspname, conname), ', ') || ' {timing};' FROM pg_constraint k JOIN pg_namespace n ON n.oid = connamespace\n" +
            $"      WHERE {which} AND (conrelid IN {tables} OR confrelid IN {tables}))";
        return $"""
{backOn} := concat_ws(' ', {string.Join(",\n    ", on)});
IF {backOn} <> '' THEN
  EXECUTE concat_ws(' ', {string.Join(",\n    ", off)});
  {backOn} := concat_ws(' ', {Constraints("IMMEDIATE", "condeferrable")},
    {backOn},
    {Constraints("DEFERRED", "condeferred AND NOT EXISTS (SELECT 1 FROM pg_constraint o WHERE o.connamespace = k.connamespace AND o.conname = k.conname AND NOT o.condeferrable)")});
END IF;
""";
    }

    internal static string SwitchesOnPostgreSql(string backOn = "back_on") => $"IF {backOn} <> '' THEN EXECUTE {backOn}; END IF;";

    // The data sits inside a dollar-quoted block, so a row value carrying the block's tag ($$ in a text column) would
    // end the block mid-literal. The tag is one no PostgreSQL value is likely to hold, and one the inlined data does not.
    internal static string PostgreSqlDataBlockTag(string content)
    {
        var tag = "$SchemaSmithData$";
        var n = 0;
        while (content != null && content.Contains(tag, StringComparison.Ordinal))
            tag = $"$SchemaSmithData{++n}$";
        return tag;
    }

    // An UPDATE takes either of two rows with one key. MERGE refuses to change a row twice, but not when one of the two is
    // what the table holds: then it takes the other, and the next deploy takes the first again.
    private static string RefuseTwoRowsOfOneKeyPostgreSql(PostgreSqlTableShape shape, string destSchema, string tableName, bool updateDescendents,
        bool mergeUpdate, string rowSource, string keyColumns, bool isXml)
    {
        var updateColumns = mergeUpdate ? UpdatableColumnsPostgreSql(shape) : [];
        if (updateColumns.Count == 0) return "";
        var table = PgObjectName(destSchema, tableName);
        // A row of the data that shares its row of the table with another, and whether the table has no row that equals it.
        var check = $"""
SELECT ARRAY_AGG("Row"), BOOL_OR("Differs") INTO _ss_held_rows, _ss_two_rows
  FROM (SELECT "Row", BOOL_AND("Differs") AS "Differs"
          FROM (SELECT "Source"."_ss_row" AS "Row", ({UpdateComparePostgreSql(shape, updateColumns)}) AS "Differs", COUNT(*) OVER (PARTITION BY "Target".tableoid, "Target".ctid) AS "Rows"
                  FROM {(updateDescendents ? "" : "ONLY ")}{table} AS "Target" JOIN (
    {NumberedRowsPostgreSql(rowSource)}
) AS "Source" ON {BuildPostgreSqlMatchColumns(keyColumns, shape.Columns)}) AS "Pairs"
         WHERE "Rows" > 1 GROUP BY "Row") AS "Shared";
IF _ss_two_rows THEN
  RAISE EXCEPTION 'two rows of the data would change the same row of {table.Replace("'", "''").Replace("%", "%%")}' USING ERRCODE = '21000';
END IF;
""";
        // Comparing with the table costs as much as the merge, so the data's keys are grouped alone first. The empty half
        // gives them the table's collation, in which two spellings may be one key.
        var keyNames = Identifier.SplitDelimitedList(keyColumns, Platform.PostgreSQL).Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), Platform.PostgreSQL)).ToList();
        var keys = shape.Columns.Where(c => keyNames.Contains(c.Name)).ToList();
        if (keys.Count != keyNames.Count || !keys.All(c => GroupableKeyTypesPostgreSql.Contains(c.DataType))) return $"{check}\n-- {RowsChecked}";
        var names = string.Join(", ", keys.Select(c => PgQuote(c.Name)));
        var keyRows = isXml
            ? $"SELECT {BuildXmlColumnExpressionsPostgreSql(keys)} FROM xmltable('/rows/row' PASSING v_xml COLUMNS {BuildXmlColumnsPostgreSql(keys)}) AS \"x\""
            : $"SELECT {JsonColumnDefinitionsPostgreSql(keys)} FROM JSON_ARRAY_ELEMENTS(v_json::JSON) AS elem";
        return $"""
IF EXISTS (SELECT 1 FROM (SELECT {names} FROM {table} WHERE FALSE UNION ALL {keyRows}) AS "Keys" GROUP BY {names} HAVING COUNT(*) > 1) THEN
{check}
END IF;
-- {RowsChecked}
""";
    }

    // The rows are read in one order each time, so a row keeps its number.
    private static string NumberedRowsPostgreSql(string rowSource) => $"SELECT \"Rows\".*, ROW_NUMBER() OVER () AS \"_ss_row\" FROM ({rowSource}) AS \"Rows\"";

    // Where the table holds each of a key's rows as delivered there is nothing to do; any other two rows of one key were refused.
    private const string IsNotHeldPostgreSql = "(_ss_held_rows IS NULL OR \"Source\".\"_ss_row\" <> ALL (_ss_held_rows))";
    private const string HeldRowsDeclarePostgreSql = "  _ss_held_rows BIGINT[];\n  _ss_two_rows BOOLEAN;\n";

    // Types whose "=" is the one GROUP BY uses. A key of any other type goes straight to the comparison with the table.
    private static readonly HashSet<string> GroupableKeyTypesPostgreSql =
        ["int2", "int4", "int8", "numeric", "float4", "float8", "bool", "uuid", "text", "varchar", "bpchar", "citext", "date", "time", "timetz", "timestamp", "timestamptz"];

    /// <summary>
    /// The upsert where MERGE cannot be used (<see cref="UpsertsWithoutMergePostgreSql"/>): the insert/update half is emitted as a manual
    /// UPDATE (matched rows, changed-only) followed by an INSERT ... WHERE NOT EXISTS (unmatched rows) —
    /// the faithful MERGE equivalent. Unlike INSERT ... ON CONFLICT this uses the same NULL-safe key
    /// predicate the MERGE ON clause uses (so '*'-prefixed nullable keys work correctly) and requires no
    /// unique/exclusion constraint on the match columns. The delete-on-absence half is the caller's
    /// DELETE. Mirrors the MERGE path's trigger and rule switches, identity OVERRIDING, sequence
    /// re-seed and changed-only compare (IS DISTINCT FROM, with xml/json text/jsonb casts).
    /// </summary>
    private static string BuildPostgreSqlLegacyUpsert(PostgreSqlTableShape shape, string tableName,
        string destSchema, bool updateDescendents, bool mergeUpdate, string switchesOff, string dataLiteral, string tag,
        string rowSource, string keyColumns, string identAndSeq, string unsupportedComments, bool isXml, string deleteSql)
    {
        var only = updateDescendents ? "" : "ONLY ";
        // NULL-safe key predicate (same as the MERGE ON clause) — handles '*'-prefixed nullable keys and
        // needs no unique/exclusion constraint. "Target" is the table, "Source" the reprojected payload.
        var matchColumns = BuildPostgreSqlMatchColumns(keyColumns, shape.Columns);
        var source = $"({rowSource}) AS \"Source\"";

        var updateSql = "";
        var updateColumns = mergeUpdate ? UpdatableColumnsPostgreSql(shape) : new List<MergeColumnInfo>();
        if (updateColumns.Count > 0)
        {
            var setClause = string.Join(",\n", updateColumns.Select(c => $"    {PgQuote(c.Name)} = \"Source\".{PgQuote(c.Name)}"));
            var whereChanged = UpdateComparePostgreSql(shape, updateColumns);
            updateSql = $@"
UPDATE {only}{PgObjectName(destSchema, tableName)} AS ""Target""
   SET
{setClause}
  FROM ({NumberedRowsPostgreSql(rowSource)}) AS ""Source""
 WHERE {matchColumns}
   AND ({whereChanged}) AND {IsNotHeldPostgreSql};";
        }

        var insertColumns = InsertColumnsPostgreSql(shape.Columns);
        var selectExprs = string.Join(", ", shape.Columns.Select(c => $"\"Source\".{PgQuote(c.Name)}"));
        var overriding = string.IsNullOrEmpty(identAndSeq)
            ? ""
            : $"OVERRIDING {identAndSeq.Split("=")[2]} VALUE\n  ";

        var dataDeclareLine = isXml ? $"  v_xml XML = XMLPARSE(DOCUMENT {dataLiteral});\n" : $"  v_json JSON = {dataLiteral};\n";
        return (string.IsNullOrEmpty(unsupportedComments) ? "" : unsupportedComments + "\n")
            + $@"
DO {tag}
DECLARE
{dataDeclareLine}  nextval BIGINT;
{HeldRowsDeclarePostgreSql}{(switchesOff.Length > 0 ? "  back_on TEXT;\n" : "")}BEGIN
{RefuseTwoRowsOfOneKeyPostgreSql(shape, destSchema, tableName, updateDescendents, mergeUpdate, rowSource, keyColumns, isXml)}
{switchesOff}{updateSql}
INSERT INTO {PgObjectName(destSchema, tableName)} (
{insertColumns}
)
  {overriding}SELECT {selectExprs}
    FROM {source}
   WHERE NOT EXISTS (SELECT 1 FROM {only}{PgObjectName(destSchema, tableName)} AS ""Target"" WHERE {matchColumns});
{deleteSql}{(switchesOff.Length > 0 ? SwitchesOnPostgreSql() : "")}
{PostgreSqlSetValStatement(identAndSeq, destSchema, tableName)}
END {tag} LANGUAGE plpgsql;
";
    }

    // A key marked with a leading '*' is compared as an array of one, in which a NULL equals a NULL. "a = b OR both are NULL"
    // says the same, but PostgreSQL can neither hash nor sort by it: it compares every pair of rows, and from 17 on it
    // refuses a MERGE that deletes. IS NOT DISTINCT FROM has the same fault.
    private static string BuildPostgreSqlMatchColumns(string keyColumns, IReadOnlyList<MergeColumnInfo> columns = null, string source = "Source") =>
        string.Join(" AND ", Identifier.SplitDelimitedList(keyColumns, Platform.PostgreSQL).Select(k =>
        {
            var raw = k.Trim();
            var name = Identifier.Unwrap(raw.TrimStart('*').Trim(), Platform.PostgreSQL);
            var (l, r) = ($"\"{source}\".{PgQuote(name)}", $"\"Target\".{PgQuote(name)}");
            if (!raw.StartsWith('*')) return $"{l} = {r}";
            var type = columns?.FirstOrDefault(c => c.Name == name)?.DataType ?? "";
            // Two arrays have to be of one type, and the row source reads bit(n) as bit varying.
            var cast = type switch { "bit" => "::bit varying", "_bit" => "::bit varying[]", _ => "" };
            var same = $"ARRAY[{l}] = ARRAY[{r}{cast}]";
            // An array of a NULL array is empty, as is one of an empty array.
            return type.StartsWith('_') ? $"{same} AND ({l} IS NULL) = ({r} IS NULL)" : same;
        }));

    // The sequence is looked up on the destination table when the script runs: a schema-template script is built from the
    // seed schema and deployed into each tenant's, and the name found at build time is the seed's. A sequence the column
    // does not own (a plain nextval default) has no lookup, so the name found at build time stands.
    internal static string PostgreSqlSetValStatement(string identAndSeq, string destSchema, string tableName)
    {
        if (string.IsNullOrEmpty(identAndSeq)) return "";
        var parts = identAndSeq.Split("=");
        var column = parts[0];
        var table = $"\"{destSchema.Replace("\"", "\"\"")}\".\"{tableName.Replace("\"", "\"\"")}\"";
        return PostgreSqlAdvanceSequence(
            $"COALESCE({SequenceInUsePostgreSql($"'{table.Replace("'", "''")}'::regclass", $"'{column.Replace("'", "''")}'")}, '{parts[1].Replace("'", "''")}')", column, table);
    }

    // The sequence a column takes its next value from: an identity's own, then the one its default names, then the one it owns.
    // pg_get_serial_sequence gives any it owns, and a serial column that became an identity, or got another default, still owns
    // the old one. Written out, because a script runs where SchemaSmith's own functions may not be.
    private static string SequenceInUsePostgreSql(string table, string column) => $"""
(SELECT QUOTE_IDENT(sn.nspname) || '.' || QUOTE_IDENT(s.relname)
   FROM pg_catalog.pg_attribute sa
   LEFT JOIN pg_catalog.pg_attrdef ad ON ad.adrelid = sa.attrelid AND ad.adnum = sa.attnum
   JOIN pg_catalog.pg_depend d ON (d.refclassid = 'pg_catalog.pg_class'::regclass AND d.refobjid = sa.attrelid AND d.refobjsubid = sa.attnum
                                   AND d.classid = 'pg_catalog.pg_class'::regclass AND d.objsubid = 0 AND d.deptype IN ('a', 'i'))
                               OR (d.classid = 'pg_catalog.pg_attrdef'::regclass AND d.objid = ad.oid AND d.refclassid = 'pg_catalog.pg_class'::regclass)
   JOIN pg_catalog.pg_class s ON s.relkind = 'S' AND s.oid = CASE WHEN d.classid = 'pg_catalog.pg_class'::regclass THEN d.objid ELSE d.refobjid END
   JOIN pg_catalog.pg_namespace sn ON sn.oid = s.relnamespace
  WHERE sa.attrelid = {table} AND sa.attname = {column}
  ORDER BY CASE WHEN d.deptype = 'i' THEN 0 WHEN d.classid = 'pg_catalog.pg_attrdef'::regclass THEN 1 ELSE 2 END, s.oid
  LIMIT 1)
""";

    // Moves the sequence up to the delivered table's highest value, never down: another table may draw from the same
    // sequence (a plain nextval default on both) and have used higher values already. The bar is the value before the one
    // it would give out next, read from the sequence itself: pg_sequence_last_value is NULL after setval(..., false) or a
    // RESTART, and a reset sequence can stand well above its start. Runs inside the delivery's DO block (nextval BIGINT).
    internal static string PostgreSqlAdvanceSequence(string sequenceExpression, string column, string table) =>
        $"EXECUTE format('SELECT CASE WHEN is_called THEN last_value ELSE last_value - 1 END FROM %s', ({sequenceExpression})::regclass) INTO nextval;\n" +
        $" SELECT SETVAL(s.seq, x.m) FROM (SELECT ({sequenceExpression})::regclass AS seq) s, (SELECT MAX({PgQuote(column)}) AS m FROM {table}) x " +
        "WHERE x.m >= nextval INTO nextval;";

    private static string GetIdentityColumnAndSequencePostgreSql(IDbCommand cmd, string tableSchema, string tableName)
        => ReadTableShapePostgreSql(cmd, tableSchema, tableName, null).IdentityAndSequence;

    private static string GetJsonColumnDefinitionsPostgreSql(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys = null)
        => JsonColumnDefinitionsPostgreSql(ReadTableShapePostgreSql(cmd, tableSchema, tableName, jsonKeys).Columns);

    // A string literal as quote_literal writes it: an E'' literal, with its backslashes doubled, when it holds one.
    private static string PgLiteral(string value) =>
        value.Contains('\\') ? "E'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'" : "'" + value.Replace("'", "''") + "'";

    // Read as JSON, not as text, which would make the string "null" a null and "1" a number. A JSON null is no value.
    internal static string JsonValuePostgreSql(MergeColumnInfo column)
    {
        var value = $"elem -> {PgLiteral(column.Name)}";
        return $"CASE WHEN json_typeof({value}) <> 'null' THEN ({value})::{column.JsonParseType} END";
    }

    // The JSON row source's select list: each value read from the row element and cast to the column's own type. PostGIS's
    // function is named by the schema its type lives in, so a delivery script can run under a search_path without it.
    internal static string JsonColumnDefinitionsPostgreSql(IReadOnlyList<MergeColumnInfo> columns) =>
        string.Join(",\n           ", columns.Select(c =>
        {
            var value = $"elem ->> {PgLiteral(c.Name)}";
            var type = c.JsonParseType;
            var expression =
                c.IsGeometry ? $"{TypeSchemaPrefix(type)}ST_GeomFromText({value}, COALESCE(NULLIF(elem ->> {PgLiteral(c.Name + ".STSrid")}, '')::int, 0))"
                : c.IsBinary ? $"decode({value}, 'base64')"
                : c.DataType.StartsWith("_", StringComparison.Ordinal)
                    ? $"CASE WHEN LEFT({value}, 1) IN ('{{', '[') THEN ({value})::{type} ELSE STRING_TO_ARRAY(({value}), '*,*', '*NULL_VALUE_REPRESENTATION*')::{type} END"
                : c.DataType == "char" ? $"CASE WHEN ({value}) ~ '^-[0-9]+$' THEN (({value})::int)::\"char\" ELSE ({value})::\"char\" END"
                : c.DataType is "json" or "jsonb" ? JsonValuePostgreSql(c)
                : $"({value})::{type}";
            return $"{expression} AS {PgQuote(c.Name)}";
        }));

    // B1: xmltable()'s COLUMNS list — the PostgreSQL twin of BuildXmlShredSelectColumnsSqlServer. Each
    // column is addressed by the same <c n="Col"> shape the SQL Server XML shred reads. Geometry/bytea/
    // array columns (RequiresXmlColumnTransformPostgreSql) are extracted as text here — their real type
    // gets applied by BuildXmlColumnExpressionPostgreSql in the wrapping SELECT instead, because a base64
    // bytea value or a '*,*'-delimited array cannot be cast to its target type directly by xmltable's
    // COLUMNS typing (silent data corruption for bytea, a parse error for arrays). Everything else is
    // typed directly here with the same JsonParseType the JSON row source casts to.
    // A geometry column declares a second xmltable column for the "<col>.STSrid" companion the
    // extractors emit, so BuildXmlColumnExpressionPostgreSql can pass it to ST_GeomFromText. A package
    // written before the companion existed has no such element and shreds to NULL, which the caller
    // defaults back to 0 -- exactly the behaviour those packages already had.
    internal static string BuildXmlColumnsPostgreSql(List<MergeColumnInfo> columns) =>
        string.Join(",\n         ", columns.SelectMany(c =>
            !RequiresXmlColumnTransformPostgreSql(c)
                ? new[] { $"{PgQuote(c.Name)} {c.JsonParseType} PATH '{XPathNode(c.Name, CanBeEmptyPostgreSql(c))}'" }
                : c.IsGeometry
                    ? new[]
                      {
                          $"{PgQuote(c.Name)} text PATH '{XPathNode(c.Name)}'",
                          $"{PgQuote(c.Name + ".STSrid")} text PATH '{XPathNode(c.Name + ".STSrid")}'"
                      }
                    : new[] { $"{PgQuote(c.Name)} text PATH '{XPathNode(c.Name, CanBeEmptyPostgreSql(c))}'" }));

    // B1: same udt_name test GetJsonColumnDefinitionsPostgreSql uses for the array case
    // (LEFT(udt_name,1)='_' — PostgreSQL's own array-of-type naming convention), ported to C# rather than
    // duplicated with a different type-name list. Geometry/bytea reuse MergeColumnInfo.IsGeometry/IsBinary,
    // which are themselves already the JSON path's C#-side mirrors (IsGeometryTypePostgreSql/
    // IsByteaTypePostgreSql). internal: shared with DeferredMergeBuilder so the 2-pass path classifies
    // columns identically rather than drifting.
    // The "schema." a type's rendering starts with: PostgreSqlQualifiedColumnType qualifies every type outside pg_catalog, so
    // PostGIS's function is found where its type is, whatever the search_path.
    internal static string TypeSchemaPrefix(string typeRendering)
    {
        var paren = typeRendering.IndexOf('(');
        var name = paren < 0 ? typeRendering : typeRendering[..paren];
        var dot = name.LastIndexOf('.');
        return dot < 0 ? "" : name[..(dot + 1)];
    }

    internal static bool RequiresXmlColumnTransformPostgreSql(MergeColumnInfo c) =>
        c.IsGeometry || c.IsBinary || c.DataType.StartsWith("_", StringComparison.Ordinal) || c.DataType is "char" or "xml";

    internal static bool CanBeEmptyPostgreSql(MergeColumnInfo c) => c.IsBinary || c.DataType is "text" or "varchar" or "bpchar" or "char" or "name" or "citext";

    // B1: the per-type expression GetJsonColumnDefinitionsPostgreSql applies to `elem ->> 'col'`,
    // reapplied here to xmltable()'s text output for the same three cases — ST_GeomFromText, decode(...,
    // 'base64'), and STRING_TO_ARRAY with the identical '*,*' delimiter and '*NULL_VALUE_REPRESENTATION*'
    // sentinel — so the two row sources cannot drift. A column that needs no transform is already
    // correctly typed by BuildXmlColumnsPostgreSql's direct PATH form and just passes through.
    internal static string BuildXmlColumnExpressionPostgreSql(MergeColumnInfo c, string sourceAlias)
    {
        var raw = $"\"{sourceAlias}\".{PgQuote(c.Name)}";
        if (c.IsGeometry)
            return $"{TypeSchemaPrefix(c.JsonParseType)}ST_GeomFromText({raw}, COALESCE(NULLIF(\"{sourceAlias}\".{PgQuote(c.Name + ".STSrid")}, '')::int, 0))";
        if (c.IsBinary) return $"decode({raw}, 'base64')";
        if (c.DataType.StartsWith("_", StringComparison.Ordinal))
            return $"CASE WHEN LEFT({raw}, 1) IN ('{{', '[') THEN {raw}::{c.JsonParseType} " +
                   $"ELSE STRING_TO_ARRAY({raw}, '*,*', '*NULL_VALUE_REPRESENTATION*')::{c.JsonParseType} END";
        if (c.DataType == "char")
            return $"CASE WHEN {raw} ~ '^-[0-9]+$' THEN ({raw}::int)::\"char\" ELSE {raw}::\"char\" END";
        // xmltable reads a node into an xml column as markup, so the text would arrive with its < as &lt;.
        if (c.DataType == "xml") return $"XMLPARSE(CONTENT {raw})";
        return raw;
    }

    // B1: the outer SELECT list wrapping xmltable() in the direct (non-deferred) MERGE path — applies
    // BuildXmlColumnExpressionPostgreSql to every column, including the pass-through case, so the FROM-item
    // always projects exactly the column set BuildXmlColumnsPostgreSql declared.
    private static string BuildXmlColumnExpressionsPostgreSql(List<MergeColumnInfo> columns) =>
        string.Join(",\n         ", columns.Select(c => $"{BuildXmlColumnExpressionPostgreSql(c, "x")} AS {PgQuote(c.Name)}"));

    private static string GetInsertColumnsPostgreSql(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys = null)
        => InsertColumnsPostgreSql(ReadTableShapePostgreSql(cmd, tableSchema, tableName, jsonKeys).Columns);

    private static string GetUpdateColumnsPostgreSql(IDbCommand cmd, string tableSchema, string tableName, HashSet<string> jsonKeys = null)
        => string.Join(",", UpdatableColumnsPostgreSql(ReadTableShapePostgreSql(cmd, tableSchema, tableName, jsonKeys)).Select(c => PgQuote(c.Name)));

    internal static string InsertColumnsPostgreSql(IReadOnlyList<MergeColumnInfo> columns) =>
        string.Join(",\n", columns.Select(c => $"        {PgQuote(c.Name)}"));

    // An identity or serial column is the sequence's to number, never the update's.
    private static List<MergeColumnInfo> UpdatableColumnsPostgreSql(PostgreSqlTableShape shape) =>
        shape.Columns.Where(c => !shape.SequenceFed.Contains(c.Name)).ToList();

    // IS DISTINCT FROM is NULL-safe. Compared as text: xml, point and polygon have no equality operator, and a type outside
    // pg_catalog (pgvector, PostGIS, citext) may have its = operator in a schema the script's search_path lacks; its text
    // form is always found, and a missed change is worse than churn. json compares as text, jsonb as itself.
    private static string UpdateComparePostgreSql(PostgreSqlTableShape shape, IEnumerable<MergeColumnInfo> updateColumns) =>
        string.Join(" OR ", updateColumns.Select(c =>
        {
            var column = PgQuote(c.Name);
            var cast = shape.CompareCast.GetValueOrDefault(c.Name, "");
            var source = $"\"Source\".{column}";
            // Storing a varchar drops the spaces past its length, so a value that differs only by them is no change.
            if (c.DataType == "varchar" && c.MaxLength > 0)
                source = $"(CASE WHEN CHAR_LENGTH({source}) > {c.MaxLength} AND CHAR_LENGTH(RTRIM({source}, ' ')) <= {c.MaxLength} THEN LEFT({source}, {c.MaxLength}) ELSE {source} END)";
            return $"\"Target\".{column}{cast} IS DISTINCT FROM {source}{cast}";
        }));

    /// <summary>
    /// Returns true if the PostgreSQL udt_name represents a PostGIS geometry/geography type.
    /// </summary>
    internal static bool IsGeometryTypePostgreSql(string udtName) => udtName.ToLowerInvariant() switch
    {
        // A PostGIS column reports geometry or geography whatever its subtype; point and polygon here are PostgreSQL's
        // own geometric types, which ST_AsText / ST_GeomFromText do not accept.
        "geometry" or "geography" => true,
        _ => false
    };

    /// <summary>
    /// Returns true if the PostgreSQL udt_name represents a bytea (binary) type.
    /// </summary>
    internal static bool IsByteaTypePostgreSql(string udtName) =>
        udtName.ToLowerInvariant() == "bytea";

    internal static bool IsXmlTypePostgreSql(string udtName) =>
        udtName.ToLowerInvariant() == "xml";

    // A column's type as format_type renders it, schema-qualified: format_type leaves off the schema of a type visible on
    // the current search_path, and a delivery script can run under another one. Needs pg_attribute a, pg_namespace tn.
    private const string PostgreSqlQualifiedColumnType = """
        CASE WHEN tn.nspname IN ('pg_catalog', 'information_schema')
                  OR starts_with(format_type(a.atttypid, a.atttypmod), quote_ident(tn.nspname) || '.')
             THEN format_type(a.atttypid, a.atttypmod)
             ELSE quote_ident(tn.nspname) || '.' || format_type(a.atttypid, a.atttypmod) END
        """;

    #endregion

    #region MySQL Implementation

    private static string BuildMySqlMatchColumns(string keyColumns)
    {
        return string.Join(" AND ", Identifier.SplitDelimitedList(keyColumns, Platform.MySQL).Select(c =>
        {
            var name = MyQuote(Identifier.Unwrap(c.TrimStart('*').Trim(), Platform.MySQL));
            return c.StartsWith('*')
                ? $"(`Source`.{name} = `Target`.{name} OR (`Source`.{name} IS NULL AND `Target`.{name} IS NULL))"
                : $"`Source`.{name} = `Target`.{name}";
        }));
    }

    private static string GetJsonColumnDefinitionsMySql(IDbCommand cmd, string databaseName, string tableName, HashSet<string> jsonKeys)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var columns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false, jsonKeys: jsonKeys);
        return BuildJsonTableColumnsMySql(columns);
    }

    private static string GetJsonSelectColumnsMySql(IDbCommand cmd, string databaseName, string tableName, HashSet<string> jsonKeys)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var columns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false, jsonKeys: jsonKeys);
        return BuildSelectExpressionsMySql(columns);
    }

    private static string GetInsertColumnsMySql(IDbCommand cmd, string databaseName, string tableName, HashSet<string> jsonKeys)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var columns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false, jsonKeys: jsonKeys);
        return string.Join(", ", columns.Select(c => $"{MyQuote(c.Name)}"));
    }

    private static string GetUpdateColumnsMySql(IDbCommand cmd, string databaseName, string tableName, HashSet<string> jsonKeys)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var columns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false, jsonKeys: jsonKeys);
        return string.Join(",", columns.Select(c => MyQuote(c.Name)));
    }

    // The MySQL builders name the database they read the catalog from. A script written to run elsewhere -- DataTongs',
    // deployed to whatever database the package targets -- passes an override: empty names the table alone, so the
    // script runs in the database it is deployed to; anything else names that database instead.
    private static string RequalifyMySql(string script, string databaseName, string tableName, string destOverride)
    {
        if (destOverride == null) return script;
        var table = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var qualified = MyObjectName(Identifier.Unwrap(databaseName.Trim(), Platform.MySQL), table);
        var target = Identifier.Unwrap(destOverride.Trim(), Platform.MySQL);
        var replacement = target.Length == 0 ? MyQuote(table) : MyObjectName(target, table);
        return ReplaceNameMySql(script, qualified, replacement);
    }

    // The table's data travels inside the script as string literals, and a value may spell the qualified name too. A quote
    // character in a column's name opens no literal.
    private static string ReplaceNameMySql(string script, string find, string replacement)
    {
        var result = new System.Text.StringBuilder(script.Length);
        var quote = '\0';
        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            if (quote == '\0')
            {
                if (string.CompareOrdinal(script, i, find, 0, find.Length) == 0)
                {
                    result.Append(replacement);
                    i += find.Length - 1;
                    continue;
                }
                if (c is '\'' or '"' or '`') quote = c;
            }
            else if (c == '\\' && quote != '`' && i + 1 < script.Length)
            {
                result.Append(c).Append(script[++i]);
                continue;
            }
            else if (c == quote)
            {
                if (i + 1 < script.Length && script[i + 1] == quote) { result.Append(c).Append(script[++i]); continue; }
                quote = '\0';
            }
            result.Append(c);
        }
        return result.ToString();
    }

    private static string BuildMergeScriptMySql(IDbCommand cmd, string databaseName, string tableName,
        string tableData, string keyColumns, bool mergeUpdate, bool mergeDelete, bool tokenizeScripts, string mergeFilter,
        string declaredColumns, bool declaredColumnsOnly, int mySqlServerVersionNum = 0, string contentFileToken = null, bool fromXml = false)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);

        // Every clause comes from one read of the table's columns. MySQL allows explicit inserts into AUTO_INCREMENT
        // columns without any special command (unlike SQL Server's IDENTITY_INSERT or PostgreSQL's OVERRIDING VALUE).
        // The JSON-array row source is version-adaptive: JSON_TABLE where the target has it (MySQL 8.0+ /
        // MariaDB 10.6+), else a recursive-CTE shred for MariaDB 10.2-10.5. MySQL below 8.0 has neither and is
        // gated out of automatic data delivery upstream (DataDeliveryProcessor) -- BuildJsonRowSourceMySql
        // throws NotSupportedException there so the gate has a single source of truth.
        var allColumns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false);
        (tableData, var dataKeys) = AlignContent(tableData, false, tokenizeScripts, declaredColumns, declaredColumnsOnly, Platform.MySQL, tableName, allColumns.Select(c => c.Name).ToList());
        if (fromXml) AddNullKeysMySql(dataKeys, keyColumns, allColumns);
        var columns = allColumns.Where(c => dataKeys == null || dataKeys.Contains(c.Name)).ToList();
        RefuseSridClash(Platform.MySQL, columns.Select(c => (c.Name, IsGeometryTypeMySql(c.DataType))).ToList());
        var rowSourceVersionNum = RowSourceVersionNumMySql(cmd, mySqlServerVersionNum);
        var misreadsScalars = JsonTableMisreadsScalarsMySql(cmd, rowSourceVersionNum);
        (tableData, columns) = TimesInUtcMySql(tableData, columns, () => ServerVersionMySql(cmd));
        var jsonSource = BuildJsonRowSourceMySql(columns, rowSourceVersionNum, misreadsScalars);
        if (!IsMariaDbVersionNum(rowSourceVersionNum) && MySqlFamilyHasJsonTable(rowSourceVersionNum))
            jsonSource = MarkTypedRowSourceMySql(tableName, jsonSource);
        tableData = DecodeSurrogateEscapesMySql(QuoteInexactNumbersMySql(StringifyStructuredTextValuesMySql(tableData, columns),
            mySqlServerVersionNum, columns), mySqlServerVersionNum);

        if (columns.Count == 0)
            throw new InvalidOperationException($"No columns found for table {MyObjectName(databaseName, tableName)} (or all columns are auto-increment/generated).");

        // The work MERGE does elsewhere, as separate statements: UPDATE the rows whose key is there, INSERT the rows whose key
        // is not, DELETE the rows the data does not hold. ON DUPLICATE KEY UPDATE and INSERT IGNORE are not used: the first
        // overwrites another row that shares a second unique value, the second drops or changes any row the table refuses,
        // and neither says so.
        var hasJsonTable = MySqlFamilyHasJsonTable(rowSourceVersionNum);
        var chunked = TryChunkMySqlPayload(hasJsonTable, tokenizeScripts, tableData, out var payloadRows);
        var isMariaDb = IsMariaDbVersionNum(mySqlServerVersionNum);
        var heldAsText = !isMariaDb || !mergeUpdate ? new HashSet<string>() : JsonHeldAsText(tokenizeScripts ? null : tableData, columns);
        var start = tokenizeScripts || heldAsText.Count == 0 ? "" : $"SET {HeldAsTextRows} = 0;\n";
        var keysInData = KeysInDataMySql(cmd, databaseName, tableName, keyColumns, columns);
        var merge = new RowMergeMySql(databaseName, tableName, columns, jsonSource, keysInData,
            portableCollation: tokenizeScripts, hasTextTwins: hasJsonTable && isMariaDb, isMariaDb, heldAsText,
            IndexesOnMySql(cmd, databaseName, tableName, keysInData, columns, mySqlServerVersionNum, forAnotherServer: tokenizeScripts || contentFileToken != null),
            sendsNullKeys: tokenizeScripts || contentFileToken != null || LacksAKey(tableData, keysInData),
            wholeNumbers: chunked ? WholeNumbersMySql(tableData, columns) : null)
            { OwnReferences = mergeDelete ? OwnReferencesMySql(cmd, databaseName, tableName, keysInData, allColumns) : [] };
        if (mergeDelete && !merge.HasKey)
            throw new InvalidOperationException($"The rows of {MyObjectName(databaseName, tableName)} that the data does not hold cannot be deleted: neither the table nor " +
                                                "the data has a key to match them by. Set MatchColumns (KeyColumns in DataTongs), or leave Delete out.");
        var mark = ContentMark(contentFileToken, tokenizeScripts, tableData, false, declaredColumns, Platform.MySQL, columns.Select(c => c.Name));
        // A delivery is one transaction of SchemaQuench's own; a script of DataTongs' brings one.
        var (begin, end) = contentFileToken == null ? ("", "") : (ScriptTransactionMySql + "\n", "COMMIT;\n");
        if (chunked)
            return start + begin + BuildChunkedMergeMySql(merge, mergeUpdate, mergeDelete, payloadRows, mergeFilter, mark) + end;

        var statements = (mergeUpdate ? merge.Update() : "") + merge.Insert() + (mergeDelete ? "\n" + merge.Delete(mergeFilter) : "");
        return start + begin + BuildWithJsonVariableMySql(tableName, tableData, statements, tokenizeScripts, contentFileToken, mark) + end;
    }

    /// <summary>The rows of a content file for a query that compares them with the table, which it names Target.</summary>
    /// <param name="Before">What runs before the query.</param>
    /// <param name="Hint">Follows SELECT where <paramref name="Rows"/> is joined.</param>
    /// <param name="Rows">The rows; <see cref="IsDelivered"/> is 1 in each.</param>
    /// <param name="Match">Finds a row of the table among them.</param>
    /// <param name="New">The rows whose key the table does not hold, from FROM on.</param>
    /// <param name="Columns">The columns the file delivers, of those asked for.</param>
    /// <param name="Value">A delivered value, by its column.</param>
    internal sealed record DeliveredRows(string Before, string Hint, string Rows, string Match, string New, HashSet<string> Columns, Func<string, string> Value)
    {
        internal const string IsDelivered = "_ss_delivered";
    }

    /// <summary>Reads the match columns of a content file and those of <paramref name="columnNames"/> it has, as its delivery does.</summary>
    /// <param name="number">Tells the files of one query apart.</param>
    internal static DeliveredRows RowsToCompare(Platform platform, IDbCommand cmd, string schemaOrDb, string tableName, string tableData, string keyColumns,
        IReadOnlyCollection<string> columnNames, string contentEncoding, string declaredColumns, bool updateDescendents, int mySqlServerVersionNum, int number)
    {
        var isXml = string.Equals(contentEncoding, "Xml", StringComparison.OrdinalIgnoreCase);
        if (!isXml) tableData = JsonText.Minify(tableData);
        schemaOrDb = Identifier.Unwrap(schemaOrDb.Trim(), platform);
        tableName = Identifier.Unwrap(tableName.Trim(), platform);
        if (platform.GetBasePlatform() == Platform.MySQL) return RowsToCompareMySql(cmd, schemaOrDb, tableName, tableData, keyColumns, columnNames, isXml, declaredColumns, mySqlServerVersionNum, number);

        var isSqlServer = platform.GetBasePlatform() == Platform.SqlServer;
        var columns = isSqlServer ? ReadTableShapeSqlServer(cmd, schemaOrDb, tableName, null).Columns : ReadTableShapePostgreSql(cmd, schemaOrDb, tableName, null).Columns;
        (tableData, var dataKeys) = AlignContent(tableData, isXml, false, declaredColumns, false, platform, tableName, columns.Select(c => c.Name).ToList());
        keyColumns = MarkNullableKeys(platform, keyColumns, columns);
        AddNullKeys(platform, dataKeys, keyColumns, columns);
        var read = NamesIn(platform, RowNeeds.Columns(keyColumns, platform).Concat(columnNames));
        columns.RemoveAll(c => !read.Contains(c.Name) || (dataKeys != null && !dataKeys.Contains(c.Name)));
        var delivered = NamesIn(platform, columns.Select(c => c.Name));
        if (isSqlServer)
        {
            var (variable, literal) = ($"@v_rows{number}", $"N'{SqlServerDataLiteralBody(tableData, isXml)}'");
            var rows = isXml
                ? $"SELECT {XmlShredSelectColumnsSqlServer(columns)} FROM {variable}.nodes('/rows/row') AS Src(n)"
                : $"SELECT {JsonSelectColumnsSqlServer(columns)} FROM OPENJSON({variable}) WITH (\r\n{JsonColumnDefinitionsSqlServer(columns)}\r\n)";
            var match = BuildSqlServerMatchColumns(keyColumns, columns);
            return new DeliveredRows(isXml ? $"DECLARE {variable} XML = {XmlLiteralSqlServer(literal)};\r\n" : $"DECLARE {variable} NVARCHAR(MAX) = {literal};\r\n", "",
                $"(SELECT r.*, 1 AS [{DeliveredRows.IsDelivered}] FROM ({rows}) AS r) AS Source", match,
                $"({rows}) AS Source\r\n WHERE NOT EXISTS (SELECT 1 FROM {SqlServerObjectName(schemaOrDb, tableName)} AS Target WHERE {match})", delivered, c => $"Source.{SqlServerBracket(c)}");
        }
        var text = $"'{tableData.Replace("'", "''")}'";
        var source = isXml
            ? $"SELECT {BuildXmlColumnExpressionsPostgreSql(columns)} FROM xmltable('/rows/row' PASSING XMLPARSE(DOCUMENT {text}) COLUMNS {BuildXmlColumnsPostgreSql(columns)}) AS \"x\""
            : $"SELECT {JsonColumnDefinitionsPostgreSql(columns)} FROM JSON_ARRAY_ELEMENTS({text}::JSON) AS elem";
        var matched = BuildPostgreSqlMatchColumns(keyColumns, columns);
        return new DeliveredRows("", "", $"(SELECT r.*, 1 AS \"{DeliveredRows.IsDelivered}\" FROM ({source}) AS r) AS \"Source\"", matched,
            $"({source}) AS \"Source\"\n WHERE NOT EXISTS (SELECT 1 FROM {(updateDescendents ? "" : "ONLY ")}{PgObjectName(schemaOrDb, tableName)} AS \"Target\" WHERE {matched})", delivered, c => $"\"Source\".{PgQuote(c)}");
    }

    private static DeliveredRows RowsToCompareMySql(IDbCommand cmd, string databaseName, string tableName, string tableData, string keyColumns,
        IReadOnlyCollection<string> columnNames, bool isXml, string declaredColumns, int serverVersionNum, int number)
    {
        if (isXml) tableData = XmlPayloadToJson(tableData, JsonColumnNames(Platform.MySQL, cmd, databaseName, tableName));
        var all = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false);
        (tableData, var dataKeys) = AlignContent(tableData, false, false, declaredColumns, false, Platform.MySQL, tableName, all.Select(c => c.Name).ToList());
        if (isXml) AddNullKeysMySql(dataKeys, keyColumns, all);
        all.RemoveAll(c => dataKeys != null && !dataKeys.Contains(c.Name));
        var keys = KeysInDataMySql(cmd, databaseName, tableName, keyColumns, all);
        if (string.IsNullOrEmpty(keys)) throw new InvalidOperationException($"The data has no key to match the rows of {MyObjectName(databaseName, tableName)} by.");
        var read = NamesIn(Platform.MySQL, ParseKeyColumnsMySql(keys).Concat(columnNames));
        var columns = all.Where(c => read.Contains(c.Name)).ToList();
        var delivered = NamesIn(Platform.MySQL, columns.Select(c => c.Name));
        var rowSourceVersion = RowSourceVersionNumMySql(cmd, serverVersionNum);
        (tableData, columns) = TimesInUtcMySql(tableData, columns, () => ServerVersionMySql(cmd));
        tableData = DecodeSurrogateEscapesMySql(QuoteInexactNumbersMySql(StringifyStructuredTextValuesMySql(tableData, columns), serverVersionNum, columns), serverVersionNum);
        var isMariaDb = IsMariaDbVersionNum(serverVersionNum);
        var hasJsonTable = MySqlFamilyHasJsonTable(rowSourceVersion);
        // Each file of a query is in a variable of its own.
        var variable = $"@_ss_rows{number}";
        var source = BuildJsonRowSourceMySql(columns, rowSourceVersion, JsonTableMisreadsScalarsMySql(cmd, rowSourceVersion)).Replace("@json_data", variable, StringComparison.Ordinal);
        var nullKeys = LacksAKey(tableData, keys);
        RowMergeMySql Merge(string from) => new(databaseName, tableName, columns, from, keys, portableCollation: false, hasTextTwins: hasJsonTable && isMariaDb, isMariaDb, indexes: "", sendsNullKeys: nullKeys);

        var before = new StringBuilder();
        if (TryChunkMySqlPayload(hasJsonTable, false, tableData, out var payloadRows))
        {
            var copy = $"SchemaSmith_RowsToCompare{number}";
            before.Append(RowMergeMySql.CreateCopy(copy, columns));
            for (var offset = 0; offset < payloadRows.Count; offset += MariaDbShredChunkRows)
                before.Append(CultureInfo.InvariantCulture, $"SET {variable} = '{EscapeMySqlPayload(JsonArrayOf(payloadRows.Skip(offset).Take(MariaDbShredChunkRows)))}';\n").Append(Merge(source).CopyPart(copy));
            source = $"`{copy}` AS jt";
        }
        else before.Append(CultureInfo.InvariantCulture, $"SET {variable} = '{EscapeMySqlPayload(tableData)}';\n");
        var merge = Merge(source);
        var (hint, rows, match, added) = merge.ToCompare;
        return new DeliveredRows(before.ToString(), hint, rows, match, added, delivered, merge.Compared);
    }

    /// <summary>Opens the transaction of a MySQL or MariaDB merge script, whose update, insert and delete are statements of their own. SchemaQuench rolls it back when the script fails.</summary>
    internal const string ScriptTransactionMySql = "START TRANSACTION; -- a row the table refuses leaves no other change behind";

    /// <summary>The session variable in which a MariaDB merge counts the rows left because the file holds their JSON value as a string of its text.</summary>
    internal const string HeldAsTextRows = "@_ss_json_held_as_text";

    // The JSON columns in which some row's string is itself JSON text; every one where the data is not known yet. A file without
    // such a string needs neither the wider comparison nor the count, which reads the rows once more.
    private static HashSet<string> JsonHeldAsText(string tableData, List<MySqlColumnInfo> columns)
    {
        var json = columns.Where(c => c.IsJson).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (json.Count == 0 || tableData == null) return json;
        return JsonText.ParseArray(tableData).OfType<JObject>().SelectMany(row => row.Properties())
            .Where(p => json.Contains(p.Name) && p.Value.Type == JTokenType.String && JsonText.IsJson((string)p.Value))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // The key columns a delivery matches on. A key column the data does not carry (an AUTO_INCREMENT id left to the server)
    // cannot match, so the first unique index the data carries whole is used instead, its nullable columns matched
    // NULL-safely, as the other engines' key lookup does. Empty when there is none: every row is then a new one.
    internal static string KeysInDataMySql(IDbCommand cmd, string databaseName, string tableName, string keyColumns, List<MySqlColumnInfo> columns)
    {
        bool InData(string name) => columns.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        var keys = ParseKeyColumnsMySql(keyColumns);
        if (keys.Count > 0 && keys.All(InData)) return keyColumns;
        var known = keys.Count == 0 ? [] : AllColumnNamesMySql(cmd, databaseName, tableName);
        var unknown = known.Count == 0 ? [] : keys.Where(k => !known.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0)
            throw new InvalidOperationException($"The rows cannot be matched by {string.Join(", ", unknown.Select(MyQuote))}: table {MyQuote(tableName)} has no such column.");

        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = $"""
SELECT s.INDEX_NAME, s.COLUMN_NAME, s.NULLABLE, s.SUB_PART
  FROM INFORMATION_SCHEMA.STATISTICS s
 WHERE s.NON_UNIQUE = 0
   AND {MySqlNameMatch.Folded("s.TABLE_SCHEMA", "@db")}
   AND {MySqlNameMatch.Folded("s.TABLE_NAME", "@table")}
 ORDER BY CASE WHEN s.INDEX_NAME = 'PRIMARY' THEN 0 ELSE 1 END, s.INDEX_NAME, s.SEQ_IN_INDEX;
""";
        var parts = new List<(string Index, string Column, bool Nullable, bool Prefix)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                parts.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), !reader.IsDBNull(2) && reader.GetString(2) == "YES", !reader.IsDBNull(3)));
        var index = parts.GroupBy(p => p.Index).FirstOrDefault(g => g.All(p => p.Column != null && !p.Prefix && InData(p.Column)));
        return index == null ? "" : string.Join(",", index.Select(p => (p.Nullable ? "*" : "") + MyQuote(p.Column)));
    }

    /// <param name="Columns">The columns of the reference.</param>
    /// <param name="Referenced">The columns it references, in the same order.</param>
    /// <param name="Nullable">A column that can be NULL: without its value the reference is none. Null where there is none.</param>
    internal sealed record OwnReferenceMySql(List<string> Columns, List<string> Referenced, string Nullable);

    private static List<OwnReferenceMySql> OwnReferencesMySql(IDbCommand cmd, string databaseName, string tableName, string keyColumns, List<MySqlColumnInfo> columns)
    {
        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = $"""
SELECT k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_COLUMN_NAME
  FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE k
 WHERE {MySqlNameMatch.Folded("k.TABLE_SCHEMA", "@db")} AND {MySqlNameMatch.Folded("k.TABLE_NAME", "@table")}
   AND {MySqlNameMatch.Folded("k.REFERENCED_TABLE_SCHEMA", "@db")} AND {MySqlNameMatch.Folded("k.REFERENCED_TABLE_NAME", "@table")}
 ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION;
""";
        var parts = new List<(string Key, string Column, string Referenced)>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) parts.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        cmd.Parameters.Clear();
        // A column of the match key keeps its value: without it the delete that follows would not know the row.
        var kept = ParseKeyColumnsMySql(keyColumns);
        bool CanBeNull(string name) => !kept.Contains(name, StringComparer.OrdinalIgnoreCase) && columns.Exists(c => c.IsNullable && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        return parts.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OwnReferenceMySql(g.Select(p => p.Column).ToList(), g.Select(p => p.Referenced).ToList(), g.Select(p => p.Column).FirstOrDefault(CanBeNull))).ToList();
    }

    // The integer columns whose every value, NULL apart, CAST AS SIGNED reads as the comparison with the column does: not 10e1, nor 1.5.
    internal static HashSet<string> WholeNumbersMySql(string tableData, List<MySqlColumnInfo> columns)
    {
        var rows = JsonRowFacts.Of(tableData);
        return columns.Where(c => c.DataType?.ToLowerInvariant() is "tinyint" or "smallint" or "mediumint" or "int" or "bigint")
            .Where(c => !rows.NotWhole.Contains(c.Name)).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Whether a row has no value, or a null, for one of the columns.
    internal static bool LacksAKey(string tableData, string keyColumns) =>
        string.IsNullOrWhiteSpace(tableData) || JsonRowFacts.Of(tableData).Rows.Select(r => r.Carried).Distinct()
            .Any(carried => ParseKeyColumnsMySql(keyColumns).Exists(k => !carried.Contains(k)));

    // The indexes that find a row by the key, as FORCE INDEX names them: without that, statistics from before a large insert make the
    // server read all of the table for each delivered row. They are read just before the statements run, because one that is gone is
    // an error. Empty when there is none, null when none is to be named. A script DataTongs writes runs later and elsewhere, so it
    // names none, and there only a unique index without NULLs counts, which no server passes over. A hidden, full-text or spatial one
    // does not serve, nor one on an expression or on the start of a column: MySQL 8.0.11 to 8.0.15 find nothing by that when the
    // delivered text is computed. A vector is compared by its bytes, which no index holds.
    // The version is the server's own: the one the row source goes by can say that a column the catalog has is not there.
    internal static string IndexesOnMySql(IDbCommand cmd, string databaseName, string tableName, string keyColumns, List<MySqlColumnInfo> columns, int serverVersionNum, bool forAnotherServer = false)
    {
        var keys = ParseKeyColumnsMySql(keyColumns);
        if (keys.Count == 0) return null;
        var comparable = keys.Where(k => !columns.Exists(c => string.Equals(c.Name, k, StringComparison.OrdinalIgnoreCase) && "vector".Equals(c.DataType, StringComparison.OrdinalIgnoreCase))).ToList();
        if (comparable.Count == 0) return "";
        BindIdentifierParameters(cmd, [("@db", databaseName), ("@table", tableName), .. comparable.Select((k, i) => ($"@key{i}", k))]);
        var isKey = $"IN ({string.Join(", ", comparable.Select((_, i) => $"@key{i}"))})";
        var isUsed = !MySqlFamilyHasJsonTable(serverVersionNum) ? "" : IsMariaDbVersionNum(serverVersionNum) ? "\n   AND s.IGNORED = 'NO'" : "\n   AND s.IS_VISIBLE = 'YES'";
        var isCertain = !forAnotherServer ? "" : $"""

   AND s.NON_UNIQUE = 0
   AND NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.STATISTICS o
                    WHERE o.TABLE_SCHEMA = s.TABLE_SCHEMA AND o.TABLE_NAME = s.TABLE_NAME AND o.INDEX_NAME = s.INDEX_NAME
                      AND (o.NULLABLE = 'YES' OR o.COLUMN_NAME IS NULL OR o.COLUMN_NAME NOT {isKey}))
""";
        var inFull = $"""

   AND s.INDEX_NAME NOT IN (SELECT o.INDEX_NAME FROM INFORMATION_SCHEMA.STATISTICS o
                             WHERE {MySqlNameMatch.Folded("o.TABLE_SCHEMA", "@db")} AND {MySqlNameMatch.Folded("o.TABLE_NAME", "@table")} AND o.SUB_PART IS NOT NULL)
""";
        cmd.CommandText = $"""
SELECT IFNULL(SUBSTRING_INDEX(GROUP_CONCAT(CONCAT('`', REPLACE(s.INDEX_NAME, '`', '``'), '`') ORDER BY s.NON_UNIQUE, s.INDEX_NAME SEPARATOR '{BetweenNames}'), '{BetweenNames}', 4), '')
  FROM INFORMATION_SCHEMA.STATISTICS s
 WHERE s.SEQ_IN_INDEX = 1
   AND s.INDEX_TYPE NOT IN ('FULLTEXT', 'SPATIAL')
   AND {MySqlNameMatch.Folded("s.TABLE_SCHEMA", "@db")}
   AND {MySqlNameMatch.Folded("s.TABLE_NAME", "@table")}
   AND s.COLUMN_NAME {isKey}{inFull}{isUsed}{isCertain};
""";
        var names = cmd.ExecuteScalar() as string;
        return forAnotherServer && names != "" ? null : names?.Replace(BetweenNames, ", ", StringComparison.Ordinal);
    }

    // No index name holds it. In the query it has to be the character, which a raw string does not make of its escape.
    private const string BetweenNames = "\u0001";

    /// <summary>The key columns a delivery of <paramref name="tableData"/> will match its rows by. What is wrong with the data or the key is for the delivery to report.</summary>
    internal static string KeysMatchedByMySql(IDbCommand cmd, string databaseName, string tableName, string keyColumns, string tableData, bool isXml, string declaredColumns)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);
        var columns = GetColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement: false);
        if (columns.Count == 0) return keyColumns;
        try
        {
            var (_, dataKeys) = AlignContent(tableData, isXml, false, declaredColumns, false, Platform.MySQL, tableName, columns.Select(c => c.Name).ToList());
            if (isXml) AddNullKeysMySql(dataKeys, keyColumns, columns);
            return KeysInDataMySql(cmd, databaseName, tableName, keyColumns, columns.Where(c => dataKeys == null || dataKeys.Contains(c.Name)).ToList());
        }
        catch (InvalidOperationException) { return keyColumns; }
        catch (Newtonsoft.Json.JsonException) { return keyColumns; }
        catch (System.Xml.XmlException) { return keyColumns; }
    }

    // As AddNullKeys. A JSON file writes its NULLs, so there a column in no row is one the data does not have.
    internal static void AddNullKeysMySql(HashSet<string> dataKeys, string keyColumns, IEnumerable<MySqlColumnInfo> columns) =>
        AddNullKeys(Platform.MySQL, dataKeys, keyColumns, columns.Select(c => new MergeColumnInfo { Name = c.Name, IsNullable = c.IsNullable }).ToList());

    // The generated ones too, which no delivery writes and a key can hold.
    private static List<string> AllColumnNamesMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = $"SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "@db")} AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")};";
        var names = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>
    /// The statements that merge delivered rows into one MySQL or MariaDB table, over a row source read as <c>jt</c>. Shared
    /// by the single-statement, chunked and deferred-column forms, so they match, compare and assign alike.
    /// </summary>
    internal sealed class RowMergeMySql
    {
        private readonly string _table;
        private readonly string _source;
        private readonly List<MySqlColumnInfo> _columns;
        private readonly List<string> _keys;
        private readonly HashSet<string> _nullSafe;
        private readonly bool _portableCollation;
        private readonly bool _hasTextTwins;
        private readonly bool _isMariaDb;
        private readonly ISet<string> _heldAsText;
        private readonly bool _tableFirst;
        private readonly string _byIndex;
        private readonly bool _sendsNullKeys;
        private readonly ISet<string> _wholeNumbers;

        /// <param name="databaseName">The table's database.</param>
        /// <param name="tableName">The table.</param>
        /// <param name="columns">The columns the data carries.</param>
        /// <param name="source">The row source, ending in <c>AS jt</c>.</param>
        /// <param name="keyColumns">The key to match on; empty when the data carries none.</param>
        /// <param name="portableCollation">A script written on one server for another names only collations every version has.</param>
        /// <param name="hasTextTwins">The row source is MariaDB's JSON_TABLE, which carries each typed value as text too.</param>
        /// <param name="isMariaDb">The target is MariaDB, which compares two JSON documents as <see cref="SameDocumentMySql"/> says.</param>
        /// <param name="heldAsText">The JSON columns in which a delivered string that is the stored value's own text leaves the value.</param>
        /// <param name="indexes">The indexes that find a row by the key. Where it is empty, an update reads the table once and looks its rows up among the delivered ones.</param>
        /// <param name="wholeNumbers">For a row source that reads numbers as text: the integer columns in which every delivered value is a plain whole number.</param>
        /// <param name="sendsNullKeys">Whether a delivered row can have a NULL in a key column.</param>
        public RowMergeMySql(string databaseName, string tableName, List<MySqlColumnInfo> columns, string source, string keyColumns,
            bool portableCollation, bool hasTextTwins, bool isMariaDb, ISet<string> heldAsText = null, string indexes = null, bool sendsNullKeys = true, ISet<string> wholeNumbers = null)
        {
            _tableFirst = indexes == "";
            _byIndex = _tableFirst || indexes == null || portableCollation ? "" : $" FORCE INDEX ({indexes})";
            _sendsNullKeys = sendsNullKeys;
            _wholeNumbers = wholeNumbers ?? new HashSet<string>();
            _table = MyObjectName(databaseName, tableName);
            _source = source;
            _columns = columns;
            _keys = ParseKeyColumnsMySql(keyColumns);
            _nullSafe = NullSafeKeysMySql(keyColumns);
            _nullSafe.UnionWith(_keys.Where(k => columns.Exists(c => c.IsNullable && string.Equals(c.Name, k, StringComparison.OrdinalIgnoreCase))));
            _portableCollation = portableCollation;
            _hasTextTwins = hasTextTwins;
            _isMariaDb = isMariaDb;
            _heldAsText = heldAsText;
        }

        private MySqlColumnInfo Column(string name) =>
            _columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) ?? new MySqlColumnInfo { Name = name };

        private string Match(string source, string target = "Target", bool readsWholeTable = false) =>
            string.Join(" AND ", _keys.Select(k => KeyPartOf(k, source, target) is var part
                ? $"{(readsWholeTable ? part.Scanned : LookedFor(k, part.Target))} {(_nullSafe.Contains(k) ? "<=>" : "=")} {part.Delivered}{part.Also}" : ""));

        // Where the table has no index to name, no server is left to pick one on the start of the column by itself, which on MySQL
        // 8.0.11 to 8.0.15 finds nothing: an index is not used for an expression.
        private string LookedFor(string key, string target) =>
            _tableFirst && target.EndsWith('`') && (MySqlCharacterTypes.Contains(Column(key).DataType) || IsBinaryTypeMySql(Column(key).DataType)) ? $"IFNULL({target}, NULL)" : target;

        private KeyPart KeyPartOf(string key, string source, string target = "Target")
        {
            var part = KeyPartMySql(Column(key), source, target, _portableCollation);
            return _hasTextTwins && source == "jt" ? part with { Also = part.Also + AndReadWhole(Column(key)) } : part;
        }

        // Asked for rows that are equal or both NULL, neither server can be relied on to use an index or a hash: right after a large
        // insert MySQL 8.4 read all of the table for each delivered row, with an index too, and 20,000 rows took minutes. So the
        // delivered rows that have a value in every key column are found with =, and only those with a NULL there the other way.
        // The delivered side comes first: a script that finds its rows with "Target.x = " is one of an earlier release, and is
        // refused where the data has a NULL there.
        private List<string> NullableKeys => _keys.Where(_nullSafe.Contains).ToList();
        private string MatchWithoutNulls(string source = "jt", bool readsWholeTable = false) => NullableKeys.Count == 0
            ? Match(source, readsWholeTable: readsWholeTable)
            : string.Join(" AND ", _keys.Select(k => KeyPartOf(k, source) is var part ? $"{part.Delivered} = {(readsWholeTable ? part.Scanned : part.Target)}{part.Also}" : ""));
        private string HasNoKey(Func<string, string> column) => $"({string.Join(" OR ", NullableKeys.Select(k => $"{column(k)} IS NULL"))})";
        private bool LooksForNulls => _sendsNullKeys && NullableKeys.Count > 0;

        // The table is read once, and each of its rows is looked up among the delivered ones. Both servers index a derived table by
        // the columns it is joined on, which have to be columns of it, not expressions.
        private string DeliveredKeys => string.Concat(_keys.Select((k, i) => $", {LookedUp(k)} AS `_ss_key_{i}`"));
        // MariaDB before 10.6 reads a number as text, and no index of a derived table finds a number by its text.
        private string LookedUp(string key, string source = "jt") => _wholeNumbers.Contains(key) ? $"CAST({KeyPartOf(key, source).Delivered} AS SIGNED)" : KeyPartOf(key, source).Delivered;
        private string MatchTableFirst => string.Join(" AND ", _keys.Select((k, i) => KeyPartOf(k, "jt") is var part ? $"jt.`_ss_key_{i}` {(_nullSafe.Contains(k) ? "<=>" : "=")} {part.Scanned}{part.Also}" : ""));
        private string MatchOfNulls => $"{MatchTableFirst}\n   AND {HasNoKey(k => KeyPartOf(k, "jt").Target)} AND {HasNoKey(k => $"jt.`_ss_key_{_keys.IndexOf(k)}`")}";
        // No UPDATE hashes on MySQL, so without an index every row is found this way.
        private List<(string Hint, string Rows, string Match)> Joins(string delivered, string match, string deliveredWithKeys)
        {
            var tableFirst = $"{_table} Target\nSTRAIGHT_JOIN {deliveredWithKeys}";
            if (_tableFirst) return [(Hint, tableFirst, MatchTableFirst)];
            var joins = new List<(string, string, string)> { ("", $"{delivered}\nSTRAIGHT_JOIN {_table} Target{_byIndex}", match) };
            if (LooksForNulls) joins.Add((Hint, tableFirst, MatchOfNulls));
            return joins;
        }
        // MySQL takes the rows of JSON_TABLE to be two, and would rather read them all for each row than use that index.
        private string Hint => _isMariaDb ? "" : "/*+ NO_BNL(jt) */ ";

        // The keys the table holds, or those of them that have a NULL.
        private string WithStoredKeys(bool onlyNulls) =>
            $"LEFT JOIN (\n  SELECT DISTINCT {string.Join(", ", _keys.Select((k, i) => $"{KeyPartOf(k, "jt").Scanned} AS `_ss_key_{i}`"))}, 1 AS `_ss_held` FROM {_table} Target" +
            $"{(onlyNulls ? $"\n  WHERE {HasNoKey(k => KeyPartOf(k, "jt").Target)}" : "")}) AS H\n" +
            $"  ON {string.Join(" AND ", _keys.Select((k, i) => KeyPartOf(k, "jt") is var part ? $"H.`_ss_key_{i}` {(_nullSafe.Contains(k) ? "<=>" : "=")} {LookedUp(k)}{part.Also}" : ""))}";

        // Which rows of the part the table holds, and whether one of them as this says.
        private string WithTheRowsOfAPart(string held) =>
            $"LEFT JOIN (\n  SELECT jt.{ChunkRow} AS `_ss_row`, MAX({held}) AS `_ss_held`\n  FROM {_table} Target\n" +
            $"  STRAIGHT_JOIN (SELECT jt.*{DeliveredKeys} FROM {_source}\n  LIMIT 18446744073709551615) AS jt\n    ON {MatchTableFirst}\n  GROUP BY jt.{ChunkRow}) AS H\n  ON H.`_ss_row` = jt.{ChunkRow}";

        /// <summary>The rows of a part of the file. Where each part reads the whole table, that costs more than reading a larger part.</summary>
        public int RowsOfAPart => _tableFirst ? 4 * MariaDbShredChunkRows : MariaDbShredChunkRows;

        // The delivered rows whose key the table does not hold.
        private string NewRows => _tableFirst ? $"{_source}\n{WithStoredKeys(onlyNulls: false)}\nWHERE H.`_ss_held` IS NULL" :
            $"{_source}\n{(LooksForNulls ? $"{WithStoredKeys(onlyNulls: true)}\n" : "")}WHERE NOT EXISTS (SELECT 1 FROM {_table} Target{(_keys.Count > 0 ? _byIndex : "")} WHERE " +
            $"{(_keys.Count > 0 ? MatchWithoutNulls() : string.Join(" AND ", _columns.Select(Unchanged)))}){(LooksForNulls ? "\n  AND H.`_ss_held` IS NULL" : "")}";

        private string PairedKey(string key, string alias) =>
            Column(key).DataType?.Equals("vector", StringComparison.OrdinalIgnoreCase) == true ? $"HEX({alias}.{MyQuote(key)})" : $"{alias}.{MyQuote(key)}";

        private static string AndReadWhole(MySqlColumnInfo c) => MisreadMySql(c) is { } misread ? $" AND NOT {misread}" : "";

        // An UPDATE takes any one of the delivered rows that match a row; the other engines' MERGE refuses to change it twice.
        // The CAST is an error in an UPDATE under strict mode, and the server's message quotes the text. Without strict mode it
        // is a warning, and the subquery's second row is the error.
        // The match is part of it: where no index serves it, MariaDB 10.2 evaluates the WHERE for pairs of rows that do not match.
        // Where the table holds each of a key's rows as delivered, there is nothing to do: a table without a key of its own is
        // delivered again as it was extracted.
        private static string OnlyRowOfItsKey(string match) => $"IF(jt.`_ss_same_key` > 1 AND {match}, IF({KeysToRefuse} = 0, 0, {SameKeyError}jt.`_ss_same_key` UNION ALL SELECT 0)), 1)";
        internal const string KeysToRefuse = "@_ss_same_key";

        private string Known(string source) => $"EXISTS (SELECT 1 FROM {_table} Target{_byIndex} WHERE {Match(source)})";
        private string HeldAsDelivered => $"EXISTS (SELECT 1 FROM {_table} Target{_byIndex} WHERE {Match("jt")} AND {string.Join("\n      AND ", Updatable.Select(Unchanged))})";
        internal const string SameKey = "two rows of the data have the same key";
        private const string SameKeyError = $"CAST('{SameKey}' AS DECIMAL) + (SELECT ";

        private List<MySqlColumnInfo> Updatable => _columns.Where(c => !_keys.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();

        public bool Updates => _keys.Count > 0 && Updatable.Count > 0;

        /// <summary>Updates the rows whose key is in the data and whose values differ from it.</summary>
        public string Update()
        {
            if (!Updates) return "";
            var updatable = Updatable;
            // How many delivered rows have the row's key, counted from both ends. COUNT(*) OVER gives the same number, but MySQL
            // 8.0.11 and 8.0.12 (fixed in 8.0.13) then repeat rows that hold long text and lose as many at the end.
            var key = string.Join(", ", _keys.Select(k => KeyPartOf(k, "jt").Delivered));
            string Source(string keysToo = "") => $"(\n  SELECT jt.*, ROW_NUMBER() OVER (PARTITION BY {key} ORDER BY jt.`_ss_row`) + ROW_NUMBER() OVER (PARTITION BY {key} ORDER BY jt.`_ss_row` DESC) - 1 AS `_ss_same_key`{keysToo}\n" +
                         $"  FROM (SELECT jt.*, ROW_NUMBER() OVER (ORDER BY {key}) AS `_ss_row` FROM {_source}) AS jt) AS jt";
            // STRAIGHT_JOIN reads the delivered rows first and finds each by its key. A script for another server compares a
            // text key under a collation that server's column may not have, which no index answers and an UPDATE cannot hash,
            // so its delivered rows are paired with the stored keys first; the LIMIT keeps the pairing a step of its own.
            var source = Source();
            var paired = _portableCollation && _keys.Any(k => MySqlCharacterTypes.Contains(Column(k).DataType));
            var pairs = string.Join(" AND ", _keys.Select(k => KeyPartOf(k, "jt", "K") is var part ? $"{part.Target} = {part.Delivered}{part.Also}" : ""));
            var rows = !paired
                ? source
                : $"(\n  SELECT jt.*, {string.Join(", ", _keys.Select((k, i) => $"{PairedKey(k, "K")} AS `_ss_key_{i}`"))}\n  FROM {source}\n" +
                  $"  JOIN {_table} K ON {pairs}\n  LIMIT 18446744073709551615) AS jt";
            var match = !paired ? MatchWithoutNulls() : string.Join(" AND ", _keys.Select((k, i) => NullableKeys.Count == 0 ? $"{PairedKey(k, "Target")} = jt.`_ss_key_{i}`" : $"jt.`_ss_key_{i}` = {PairedKey(k, "Target")}"));
            var joins = Joins(rows, match, Source(DeliveredKeys));
            var held = _portableCollation ? [] : updatable.Where(IsHeldAsText).Select(c => HeldAsTextMySql($"Target.{MyQuote(c.Name)}", Value(c))).ToList();
            var count = held.Count == 0 ? "" : string.Concat(joins.Select(j => $"SET {HeldAsTextRows} = {HeldAsTextRows} + (SELECT COUNT(*) FROM {j.Rows}\n  ON {j.Match}\n WHERE {string.Join(" OR ", held)});\n"));
            var refuse = $"SET {KeysToRefuse} = (SELECT COUNT(*) FROM {source}\n WHERE IF(jt.`_ss_same_key` > 1, {Known("jt")}\n   AND NOT {HeldAsDelivered}, 0));\n-- {RowsChecked}\n";
            return count + refuse + string.Concat(joins.Select(j => $"UPDATE {j.Hint}{j.Rows}\n  ON {j.Match}\n " +
                   $"SET {string.Join(",\n    ", updatable.Select(c => $"Target.{MyQuote(c.Name)} = {UpdateValue(c)}"))}\n " +
                   $"WHERE IF({string.Join("\n      AND ", updatable.Select(Unchanged))}, 0, {OnlyRowOfItsKey(j.Match)});\n"));
        }

        // JSON_EXTRACT(x, '$') normalises a document, so one that differs only in form keeps the stored text. It works on
        // both engines: MariaDB's JSON is a LONGTEXT alias with no native cast.
        private string UpdateValue(MySqlColumnInfo c) =>
            c.IsJson
                ? $"IF({SameDocumentMySql($"Target.{MyQuote(c.Name)}", Value(c), _isMariaDb, IsHeldAsText(c))}, Target.{MyQuote(c.Name)}, {Value(c)})"
                : Value(c);

        private bool IsHeldAsText(MySqlColumnInfo c) => c.IsJson && _heldAsText?.Contains(c.Name) == true;

        private string Value(MySqlColumnInfo c) => AssignedValueMySql(c, _hasTextTwins);

        private string Unchanged(MySqlColumnInfo c) =>
            SameValueMySql(c, $"Target.{MyQuote(c.Name)}", _isMariaDb, IsHeldAsText(c), _portableCollation) + (_hasTextTwins ? AndReadWhole(c) : "");

        // The chunked form. A chunk sees its own rows only, so what the table held of each key is noted for every chunk before
        // the first one changes a row; two rows of one key are then refused, left alone or added as in the single form.
        public string UpdateChunk()
        {
            if (!Updates) return "";
            var source = $"(\n  SELECT jt.*, IF({KeysTwice} = 0, 1, (SELECT COUNT(*) FROM `{MySqlDeleteKeyTable}` K WHERE {SameDelivered})) AS `_ss_same_key`{(_tableFirst ? DeliveredKeys : "")}\n  FROM {_source}\n  LIMIT 18446744073709551615) AS jt";
            return (_tableFirst ? $"UPDATE {Hint}{_table} Target\nSTRAIGHT_JOIN {source}\n  ON {MatchTableFirst}\n " : $"UPDATE {source}\nSTRAIGHT_JOIN {_table} Target{_byIndex}\n  ON {Match("jt")}\n ") +
                   $"SET {string.Join(",\n    ", Updatable.Select(c => $"Target.{MyQuote(c.Name)} = {UpdateValue(c)}"))}\n " +
                   $"WHERE IF({string.Join("\n      AND ", Updatable.Select(Unchanged))}, 0, jt.`_ss_same_key` = 1);\n";
        }

        public string InsertChunk() => Insert(isNew: $"{(_tableFirst ? $"{WithStoredKeys(onlyNulls: false)}\n" : "")}WHERE IF({KeysTwice} = 0, {(_tableFirst ? "H.`_ss_held` IS NULL" : $"NOT {Known("jt")}")}, NOT EXISTS (SELECT 1 FROM `{MySqlDeleteKeyTable}` K WHERE K.{KnownColumn} = 1 AND {SameDelivered}))");

        private const string KeysTwice = "@_ss_keys_twice";
        private string SameDelivered => string.Join(" AND ", _keys.Select(k => $"{KeyPartOf(k, "K").Delivered} <=> {KeyPartOf(k, "jt").Delivered}"));

        /// <summary>Inserts the rows whose key is not in the table, or without a key the rows it does not hold as they are, with <paramref name="asNull"/> columns as NULL.</summary>
        public string Insert(ISet<string> asNull = null, string isNew = null, string from = null)
        {
            var values = _columns.Select(c => asNull?.Contains(c.Name) == true ? "NULL" : Value(c));
            var names = string.Join(", ", _columns.Select(c => MyQuote(c.Name)));
            return $"INSERT INTO {_table} ({names})\nSELECT {string.Join(", ", values)}\nFROM {from ?? (isNew == null ? NewRows : $"{_source}\n{isNew}")};\n";
        }

        /// <summary>Deletes the rows whose key the data does not hold.</summary>
        public string Delete(string mergeFilter) =>
            Delete(_source, "jt", readByMariaDb: _hasTextTwins, mergeFilter);

        /// <summary>The foreign keys by which a row references one of its own table.</summary>
        public IReadOnlyList<OwnReferenceMySql> OwnReferences { get; init; } = [];

        // InnoDB checks a reference at each row it deletes, so a row that leaves together with the ones that reference it was
        // refused when its turn came first. Those go before it, from the end of each chain. A row that references itself, a
        // cycle, and a second reference to the table have no such order: there the reference is taken off first.
        private string DeleteFromTheEnds(string source, string alias, bool readByMariaDb, string mergeFilter)
        {
            if (OwnReferences.Count == 0) return "";
            var gone = string.Join("\n  UNION ALL\n  ", RowsToDelete(source, alias, readByMariaDb).Select(rows =>
                $"SELECT {string.Join(", ", OwnReferences[0].Referenced.Select((c, i) => $"Target.{MyQuote(c)} AS k{i}"))} FROM {_table} Target\n  WHERE {rows}{Condition(mergeFilter)}"));
            string Own(IEnumerable<string> columns, string table = null) => string.Join(", ", columns.Select(c => $"{table ?? _table}.{MyQuote(c)}"));
            var (first, sb) = (OwnReferences[0], new StringBuilder());
            var places = string.Join(", ", first.Referenced.Select((_, i) => $"k{i}"));
            var leaves = $"({Own(first.Referenced)}) IN (SELECT {places} FROM (\n  {gone}\n  LIMIT 18446744073709551615) AS g)";
            string IsSet(OwnReferenceMySql key, string table = null) => string.Join(" AND ", key.Columns.Select(c => $"{table ?? _table}.{MyQuote(c)} IS NOT NULL"));
            string Joined(string child) => string.Join(" AND ", first.Columns.Select((c, i) => $"{child}.{MyQuote(c)} = w.k{i}"));
            string Itself(string table) => string.Join(" AND ", first.Columns.Zip(first.Referenced, (c, r) => $"{table}.{MyQuote(c)} = {table}.{MyQuote(r)}"));
            // MySQL stops with an error at 1000 steps, and a chain as long as that is taken apart instead.
            var chains = $"WITH RECURSIVE w ({places}, d) AS (\n    SELECT {Own(first.Referenced, "r")}, 0 FROM {_table} r WHERE NOT ({IsSet(first, "r")}) OR ({Itself("r")})\n" +
                         $"    UNION ALL SELECT {Own(first.Referenced, "c")}, w.d + 1 FROM w JOIN {_table} c ON {Joined("c")} AND NOT ({Itself("c")}) WHERE w.d < 900\n  ) SELECT {places}, d FROM w";
            foreach (var other in OwnReferences.Skip(1).Where(o => o.Nullable != null))
                sb.Append(CultureInfo.InvariantCulture, $"UPDATE {_table} SET {_table}.{MyQuote(other.Nullable)} = NULL\n WHERE {IsSet(other)} AND {leaves};\n");
            if (first.Nullable != null)
                sb.Append(CultureInfo.InvariantCulture, $"UPDATE {_table} SET {_table}.{MyQuote(first.Nullable)} = NULL\n WHERE {IsSet(first)} AND {leaves}\n")
                    .Append(CultureInfo.InvariantCulture, $"   AND (({Itself(_table)}) OR ({Own(first.Referenced)}) NOT IN (SELECT {places} FROM (\n  {chains}) AS o));\n");
            return sb.Append(CultureInfo.InvariantCulture, $"DELETE FROM {_table}\n WHERE {IsSet(first)} AND {leaves}\n")
                .Append(CultureInfo.InvariantCulture, $" ORDER BY (SELECT o.d FROM (\n  {chains}) AS o WHERE {string.Join(" AND ", first.Referenced.Select((c, i) => $"o.k{i} = {_table}.{MyQuote(c)}"))}) DESC;\n").ToString();
        }

        private string Delete(string source, string alias, bool readByMariaDb, string mergeFilter) =>
            DeleteFromTheEnds(source, alias, readByMariaDb, mergeFilter) +
            string.Concat(RowsToDelete(source, alias, readByMariaDb).Select(rows => $"DELETE Target FROM {_table} Target\nWHERE {rows}{Condition(mergeFilter)};\n"));

        // In two statements, for the reason given at MatchWithoutNulls. Where no delivered row has a NULL, neither is one compared.
        private IEnumerable<string> RowsToDelete(string source, string alias, bool readByMariaDb)
        {
            if (NullableKeys.Count == 0) return [NotIn(source, alias, readByMariaDb)];
            var noKey = HasNoKey(k => KeyPartOf(k, alias).Target);
            return [$"{string.Join(" AND ", NullableKeys.Select(k => $"{KeyPartOf(k, alias).Target} IS NOT NULL"))} AND {NotIn(source, alias, readByMariaDb)}",
                noKey + (!LooksForNulls ? "" : $" AND NOT EXISTS (\n  SELECT 1 FROM {source}\n  WHERE {HasNoKey(k => KeyPartOf(k, alias).Delivered)} AND {Match(alias, readsWholeTable: true)})")];
        }

        // MariaDB reads the whole source again for each row of the table under NOT EXISTS (5,000 text keys took 45 seconds), and
        // once under NOT IN. MySQL does the opposite.
        private string NotIn(string source, string alias, bool readByMariaDb)
        {
            var parts = _keys.Select(k => KeyPartOf(k, alias)).ToList();
            if (!readByMariaDb)
                return $"NOT EXISTS (\n  SELECT 1 FROM {source}\n  WHERE {MatchWithoutNulls(alias, readsWholeTable: true)})";
            return $"({string.Join(", ", parts.Select(p => p.Scanned))}) NOT IN (\n  SELECT {string.Join(", ", parts.Select(p => p.Delivered))}\n  FROM {source}\n" +
                   $"  WHERE {string.Join(" AND ", parts.Select(p => $"{p.Delivered} IS NOT NULL{p.Also}"))})";
        }

        // The chunked form's delete runs once, against the keys every chunk left in a temporary table.
        public string CreateKeyTable(string name = MySqlDeleteKeyTable, bool withState = false) =>
            $"DROP TEMPORARY TABLE IF EXISTS `{name}`;\n" + BuildDeleteKeyTableDdlMySql(name, _keys.Select(Column).ToList(), withState) + "\n";

        public bool HasKey => _keys.Count > 0;

        /// <summary>The delivered rows for a query that reads the table first, the condition that finds a row of the table among them, and the rows whose key it does not hold.</summary>
        public (string Hint, string Rows, string Match, string New) ToCompare =>
            (Hint, $"(\n  SELECT jt.*{DeliveredKeys}, 1 AS `{DeliveredRows.IsDelivered}` FROM {_source}\n  LIMIT 18446744073709551615) AS jt", MatchTableFirst, NewRows);

        /// <summary>A delivered value as a comparison with its column reads it.</summary>
        public string Compared(string column) => KeyPartOf(column, "jt").Delivered;

        /// <summary>Copies a part of the file to a temporary table of the columns.</summary>
        public string CopyPart(string name) =>
            $"INSERT INTO `{name}` ({string.Join(", ", _columns.Select(c => MyQuote(c.Name)))})\n SELECT {string.Join(", ", _columns.Select(c => $"jt.{MyQuote(c.Name)}"))} FROM {_source};\n";

        public static string CreateCopy(string name, List<MySqlColumnInfo> columns) => $"DROP TEMPORARY TABLE IF EXISTS `{name}`;\n{BuildDeleteKeyTableDdlMySql(name, columns, withState: false)}\n";

        // An insert-only delivery's two passes (DeferredMergeBuilder): the keys the first is about to add, then those rows only.
        public string KeepNewKeys(string name) =>
            $"INSERT INTO `{name}` ({string.Join(", ", _keys.Select(MyQuote))})\n SELECT {string.Join(", ", _keys.Select(k => $"jt.{MyQuote(k)}"))}\n " +
            $"FROM {NewRows};\n";

        /// <summary>For a delivery in parts: the rows whose key was noted as new before the first part was inserted.</summary>
        public string InsertNoted(ISet<string> asNull, string name) => Insert(asNull, from: NotedRows(name));

        /// <summary>Fills the references of the rows that were added, each found by its key, or by all its other values too.</summary>
        public string FillAdded(ISet<string> deferred, string name, bool byAllValues = false)
        {
            var others = byAllValues ? string.Concat(Updatable.Where(c => !deferred.Contains(c.Name)).Select(c => $"\n   AND {Unchanged(c)}")) : "";
            var columns = _columns.Where(c => deferred.Contains(c.Name)).ToList();
            var update = $"SET {string.Join(", ", columns.Select(c => $"Target.{MyQuote(c.Name)} = {Value(c)}"))}\n " +
                         $"WHERE ({string.Join(" OR ", columns.Select(c => $"{Value(c)} IS NOT NULL"))}){others}\n   AND {IsAdded(name)};\n";
            return string.Concat(Joins(_source, MatchWithoutNulls(), $"(\n  SELECT jt.*{DeliveredKeys} FROM {_source}\n  LIMIT 18446744073709551615) AS jt")
                .Select(j => $"UPDATE {j.Hint}{j.Rows}\n  ON {j.Match}\n {update}"));
        }

        /// <summary>Counts the rows of an added key that the table does not hold as delivered.</summary>
        public string CountNotFilled(string name) =>
            $"SET {KeysToRefuse} = {KeysToRefuse} + (SELECT COUNT(*) FROM {NotedRows(name)}\n   AND NOT {HeldAsDelivered});\n";

        // In the value, not in the WHERE: there MariaDB makes a warning of the CAST, and the error it stops with does not quote the text.
        public static string RefuseNotFilled(string name) =>
            $"UPDATE `{name}` SET RequiredPrimaryKey = IF({KeysToRefuse} > 0, {SameKeyError}{KeysToRefuse} UNION ALL SELECT 0), RequiredPrimaryKey) LIMIT 1;\n";

        public string ClearAdded(IEnumerable<string> deferred, string name) =>
            $"UPDATE {_table} Target SET {string.Join(", ", deferred.Select(c => $"Target.{MyQuote(c)} = NULL"))}\nWHERE {IsAdded(name)};\n";

        public string DeleteAdded(string name) => $"DELETE Target FROM {_table} Target\nWHERE {IsAdded(name)};\n";

        // MySQL makes a join of EXISTS, and straight over JSON_TABLE it does not take the doubles out again: with a key noted twice, each
        // of its rows came twice. Without that join, 20,000 rows took a minute. Over a derived table the join is right, and finds a row by its key.
        private string NotedRows(string name) =>
            $"(\n  SELECT jt.*{DeliveredKeys} FROM {_source}\n  LIMIT 18446744073709551615) AS jt\n" +
            $"WHERE EXISTS (SELECT 1 FROM `{name}` K WHERE {string.Join(" AND ", _keys.Select((k, i) => $"{LookedUp(k, "K")} <=> jt.`_ss_key_{i}`"))})";

        private string IsAdded(string name) => $"EXISTS (SELECT 1 FROM `{name}` K WHERE {Match("K")})";

        /// <summary>Notes the chunk's keys, whether the table has each, and, where rows are <paramref name="updated"/>, whether it holds the row as delivered.</summary>
        public string KeepKeys(bool updated) =>
            // As NO_BNL on MySQL: MariaDB takes the rows of the part to be two, and compares each pair instead of using the index.
            (_tableFirst && _isMariaDb ? "SET STATEMENT join_cache_level = 0 FOR " : "") + $"INSERT INTO `{MySqlDeleteKeyTable}` ({string.Join(", ", _keys.Select(MyQuote))}, {KnownColumn}, {HeldColumn})\n " +
            $"SELECT {string.Join(", ", _keys.Select(k => $"jt.{MyQuote(k)}"))},\n  " + (_tableFirst
                ? $"H.`_ss_row` IS NOT NULL,\n  IFNULL(H.`_ss_held`, 0)\nFROM {_source}\n{WithTheRowsOfAPart(updated ? string.Join("\n      AND ", Updatable.Select(Unchanged)) : "1")};\n"
                : $"{Known("jt")},\n  {(updated ? HeldAsDelivered : "1")}\nFROM {_source};\n");

        public string RefuseOrCountKeysTwice()
        {
            string Keys(string having) => $"(SELECT COUNT(*) FROM (SELECT 1 FROM `{MySqlDeleteKeyTable}` K\n  GROUP BY {string.Join(", ", _keys.Select(k => KeyPartOf(k, "K").Delivered))}\n  HAVING COUNT(*) > 1{having}) d)";
            return $"SET {KeysToRefuse} = {Keys($" AND MAX(K.{KnownColumn}) = 1 AND MIN(K.{HeldColumn}) = 0")};\n-- {RowsChecked}\n" +
                   $"UPDATE `{MySqlDeleteKeyTable}` SET {HeldColumn} = IF({KeysToRefuse} > 0, {SameKeyError}{KeysToRefuse} UNION ALL SELECT 0), {HeldColumn}) LIMIT 1;\n" +
                   $"SET {KeysTwice} = {Keys("")};\n";
        }

        public static string DropKeyTable() => $"DROP TEMPORARY TABLE `{MySqlDeleteKeyTable}`;\n";

        public string DeleteByKeyTable(string mergeFilter) =>
            Delete($"`{MySqlDeleteKeyTable}` K", "K", readByMariaDb: true, mergeFilter);

        private static string Condition(string mergeFilter) => string.IsNullOrWhiteSpace(mergeFilter) ? "" : $"\nAND ({mergeFilter})";

        // The value a delivered column is assigned. MySQL's row source refuses a value its type cannot hold (ERROR ON ERROR);
        // MariaDB's reads 70000 into a SMALLINT as 32767, so there the assignment takes the value's own text, which the table
        // then stores or refuses as it would in a plain INSERT.
        private static string AssignedValueMySql(MySqlColumnInfo c, bool hasTextTwins)
        {
            var typed = BuildSingleSelectExpressionMySql(c, "jt.");
            if (IsBinaryTypeMySql(c.DataType))
                // FROM_BASE64 gives NULL for text that is not base64; the CAST is an error in an INSERT or UPDATE under strict mode.
                return $"IF(jt.{MyQuote(c.Name)} IS NOT NULL AND {typed} IS NULL, CAST('not base64' AS DECIMAL), {typed})";
            if (MySqlTextTypes.Contains(c.DataType) && !c.IsJson && LosesACharacterMySql(typed, c.CharacterSet) is { } loses)
                return $"IF({loses}, CAST({CharacterLost} + CHAR_LENGTH({typed}) AS CHAR), {typed})";
            if (!hasTextTwins || !HasTextTwinMySql(c)) return typed;
            var text = $"jt.{MyQuote(TextTwinMySql(c))}";
            return c.DataType.ToLowerInvariant() switch
            {
                // As a number: the text '0' would be stored in a YEAR as 2000, and in a BIT as its character code.
                "year" => $"CAST({text} AS SIGNED)",
                "bit" => $"IF({text} IN ('true', 'false'), {typed}, CAST({text} AS UNSIGNED))",
                var type when MySqlNumberTypes.Contains(type) => $"IF({text} IN ('true', 'false'), {typed}, {text})",
                _ => text
            };
        }

        // True where MariaDB's typed read changed the value to fit: an equal row must then be sent to the table to be refused,
        // and a key must not match the row it was changed into. Null for a column read as text.
        private static string MisreadMySql(MySqlColumnInfo c)
        {
            if (!HasTextTwinMySql(c)) return null;
            var text = $"jt.{MyQuote(TextTwinMySql(c))}";
            var typed = $"jt.{MyQuote(c.Name)}";
            const string number = "'^ *[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)? *$'";
            var changed = c.DataType.ToLowerInvariant() switch
            {
                "date" or "datetime" or "timestamp" or "time" =>
                    $"(CAST({typed} AS CHAR) NOT REGEXP '[1-9]' AND {text} REGEXP '[1-9A-Za-z]')" +
                    (c.DataType.Equals("time", StringComparison.OrdinalIgnoreCase) ? $" OR ABS(HOUR({typed})) >= 838" : ""),
                "float" => $"{text} NOT IN ('true', 'false') AND ({text} NOT REGEXP {number} OR ABS({text} + 0) > 3.402823e38)",
                "double" => $"{text} NOT IN ('true', 'false') AND {text} NOT REGEXP {number}",
                "decimal" or "numeric" => $"{text} NOT IN ('true', 'false') AND ({text} NOT REGEXP {number} OR ABS({text} + 0) >= 1e{(c.NumericPrecision ?? 65) - (c.NumericScale ?? 0)})",
                _ => $"{text} NOT IN ('true', 'false') AND ({text} NOT REGEXP {number} OR ABS(CAST({text} AS DECIMAL(65,10)) - {typed}) >= 1)"
            };
            return $"IFNULL({changed}, 0)";
        }

        // The key columns written with a leading *. They compare NULL-safely, and so does any other the table lets be NULL.
        private static HashSet<string> NullSafeKeysMySql(string keyColumns) =>
            string.IsNullOrWhiteSpace(keyColumns)
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : Identifier.SplitDelimitedList(keyColumns, Platform.MySQL)
                    .Where(c => c.Trim().StartsWith('*'))
                    .Select(c => Identifier.Unwrap(c.Trim().TrimStart('*').Trim(), Platform.MySQL))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // One key column's two sides, and what else must hold of the delivered value (as " AND ...").
        // Scanned is the stored side where the whole table is read: no index is lost by converting it, and both sides then
        // hash alike whatever collation the column has on the server the script runs on.
        private sealed record KeyPart(string Target, string Delivered, string Also = "", string ScannedAs = null)
        {
            public string Scanned => ScannedAs ?? Target;
        }

        // The column's own collation, where every server that can run the script (JSON_TABLE: MySQL 8.0.4, MariaDB 10.6) has it.
        // MariaDB's uca1400 collations came with 10.10, so below that the script falls back to one of the same strictness.
        private static string CommonCollationMySql(MySqlColumnInfo c, string fallback)
        {
            if (!"utf8mb4".Equals(c.CharacterSet, StringComparison.OrdinalIgnoreCase) || c.Collation == null) return null;
            if (c.Collation.Contains("uca1400", StringComparison.OrdinalIgnoreCase)) return $"{fallback} /*M!101001 COLLATE {c.Collation} */";
            return CommonCollation.IsMatch(c.Collation) ? c.Collation : null;
        }

        private static readonly Regex CommonCollation =
            new("^utf8mb4_(bin|general_ci|unicode_ci|unicode_520_ci|0900_(ai_ci|as_ci|as_cs|bin))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // A text key compares under the column's own collation, which is the rule its unique index goes
        // by and lets the index be used; the delivered text is brought to the column's character set, and a character that set
        // lacks matches nothing. A script written for another server may not find this server's collation there; where it might
        // not, it compares under one every version has: byte by byte where the column tells case or accents apart, else
        // utf8mb4_unicode_ci.
        // The delivered key is read as LONGTEXT, which MySQL cannot hash, so it is cut to the column's length: a delete of
        // 20,000 rows took over 18 minutes without it. A key longer than that matches no row and is left to the insert to refuse.
        private static KeyPart KeyPartMySql(MySqlColumnInfo c, string source, string targetAlias, bool portableCollation)
        {
            var target = $"{targetAlias}.{MyQuote(c.Name)}";
            var delivered = $"{source}.{MyQuote(c.Name)}";
            var bounded = c.CharMaxLength is > 0 and <= 4000;
            // MySQL refuses to compare a VECTOR (1210), so its bytes are compared. No index of either engine could serve it.
            if (c.DataType.Equals("vector", StringComparison.OrdinalIgnoreCase))
                return new KeyPart($"HEX({target})", $"HEX({BuildSingleSelectExpressionMySql(c, source + ".")})");
            if (!MySqlCharacterTypes.Contains(c.DataType))
            {
                var value = c.IsJson ? delivered : AsStoredMySql(c, BuildSingleSelectExpressionMySql(c, source + "."));
                return IsBinaryTypeMySql(c.DataType) && bounded
                    ? new KeyPart(target, $"LEFT({value}, {c.CharMaxLength})", $" AND IFNULL(LENGTH({value}), 0) <= {c.CharMaxLength}")
                    : new KeyPart(target, value);
            }
            var whole = bounded ? $" AND IFNULL(CHAR_LENGTH(RTRIM({delivered})), 0) <= {c.CharMaxLength}" : "";
            if (bounded) delivered = $"LEFT({delivered}, {c.CharMaxLength})";
            if (portableCollation || c.Collation == null || c.CharacterSet == null)
            {
                var collation = c.Collation != null && DistinguishingCollation.IsMatch(c.Collation) ? "utf8mb4_bin" : "utf8mb4_unicode_ci";
                var own = CommonCollationMySql(c, collation);
                var scanned = $"CONVERT({target} USING utf8mb4) COLLATE {own ?? collation}";
                return new KeyPart(own == null ? scanned : target, $"CONVERT({delivered} USING utf8mb4) COLLATE {own ?? collation}", whole, scanned);
            }
            var converted = $"CONVERT({delivered} USING {c.CharacterSet})";
            if (!c.CharacterSet.Equals("utf8mb4", StringComparison.OrdinalIgnoreCase))
                whole += $" AND CONVERT({converted} USING utf8mb4) COLLATE utf8mb4_bin <=> CONVERT({delivered} USING utf8mb4) COLLATE utf8mb4_bin";
            return new KeyPart(target, $"{converted} COLLATE {c.Collation}", whole);
        }

        private static readonly Regex DistinguishingCollation =
            new("(_bin|_cs|_as_ci|_as_cs)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Key-column DDL for the delete-key temp table. A text key takes its column's length (a fixed 255 cut a longer key short,
        // and two keys sharing their first 255 characters then matched each other); other types reuse the mapping JSON_TABLE
        // uses, so a key compares identically whichever row source produced it.
        private const string KnownColumn = "`_ss_known`";
        private const string HeldColumn = "`_ss_held`";

        private static string BuildDeleteKeyTableDdlMySql(string name, List<MySqlColumnInfo> keys, bool withState)
        {
            var defs = keys.Select(k => MySqlCharacterTypes.Contains(k.DataType)
                ? $"{MyQuote(k.Name)} {(k.CharMaxLength is > 0 and <= 4000 ? $"VARCHAR({k.CharMaxLength})" : "LONGTEXT")} CHARACTER SET utf8mb4"
                : $"{MyQuote(k.Name)} {GetMySqlTypeForJsonTable(k)}");
            return $"CREATE TEMPORARY TABLE `{name}` (\n  RequiredPrimaryKey BIGINT AUTO_INCREMENT PRIMARY KEY,\n  {string.Join(",\n  ", defs)}{(withState ? $",\n  {KnownColumn} TINYINT,\n  {HeldColumn} TINYINT" : "")}\n) ROW_FORMAT=DYNAMIC;";
        }

        // An update that touches a row without changing it still fires that row's AFTER UPDATE triggers: on MySQL always,
        // on MariaDB from 10.11.17 and 11.4.11 (MDEV-33083). So rows already present exactly as delivered are left out. Text
        // is compared as utf8mb4 bytes, because a case-insensitive or PAD SPACE collation would call a real change equal,
        // and a missed change is worse than an unneeded update; JSON is compared as documents.
        private static string SameValueMySql(MySqlColumnInfo c, string live, bool isMariaDb, bool heldAsText, bool portableCollation)
        {
            var delivered = BuildSingleSelectExpressionMySql(c, "jt.");
            if (c.IsJson) return SameDocumentMySql(live, delivered, isMariaDb, heldAsText);
            if (MySqlCharacterTypes.Contains(c.DataType))
            {
                var same = $"{Utf8Bytes(live)} <=> {Utf8Bytes(AsStoredMySql(c, delivered))}";
                return SameMemberMySql(c, live, delivered, portableCollation) is { } member ? $"({same} OR {member})" : same;
            }
            // MySQL refuses to compare a VECTOR at all (1210), so its bytes are compared.
            if (c.DataType.Equals("vector", StringComparison.OrdinalIgnoreCase)) return $"HEX({live}) <=> HEX({delivered})";
            // A FLOAT keeps the nearest single-precision number, so 0.1 as stored is not the delivered 0.1 where that is read as
            // text or a double. Within half a step of the delivered number is what storing it would give.
            if (c.DataType.Equals("float", StringComparison.OrdinalIgnoreCase))
                return $"({live} <=> {delivered} OR COALESCE(ABS({live} - {delivered}) <= POW(2, FLOOR(LOG2(ABS({delivered}))) - 24), FALSE))";
            return $"{live} <=> {AsStoredMySql(c, delivered)}";
        }

        private static readonly Regex MemberOfAType = new("'(?<name>(?:[^']|'')*)'", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // An ENUM stores the member that a text equals under the column's collation, or whose number it is; a SET stores its members in the
        // order of the column. Null for another type, and where two members could be taken for each other.
        private static string SameMemberMySql(MySqlColumnInfo c, string live, string delivered, bool portableCollation)
        {
            var isSet = c.DataType.Equals("set", StringComparison.OrdinalIgnoreCase);
            if (!isSet && !c.DataType.Equals("enum", StringComparison.OrdinalIgnoreCase)) return null;
            var members = MemberOfAType.Matches(c.ColumnType).Select(m => m.Groups["name"].Value.Replace("''", "'")).ToList();
            if (members.Count == 0 || members.Exists(m => m.Contains('\\')) || portableCollation && members.Select(DeliveredContent.Folded).Distinct(StringComparer.Ordinal).Count() < members.Count) return null;
            var part = KeyPartMySql(c, "jt", "Target", portableCollation);
            var named = isSet
                ? $"CHAR_LENGTH({live}) = CHAR_LENGTH({delivered}) AND {Utf8Bytes(live)} = {Utf8Bytes($"CONCAT_WS(',', {string.Join(", ", members.Select(m => NameLiteral(m, Platform.MySQL)).Select(m => $"IF(FIND_IN_SET({m}, {part.Delivered}), {m}, NULL)"))})")}"
                : $"{part.Scanned} = {part.Delivered}{part.Also}";
            // A number that is a member's name is that member.
            var numbered = members.Exists(m => m.Trim().Length > 0 && m.Trim().All(char.IsAsciiDigit)) ? "" : $" OR IF({delivered} REGEXP '^[0-9]{{1,18}}$', {live} + 0 = {delivered} + 0, FALSE)";
            return $"IFNULL({named}{numbered}, FALSE)";
        }

        // JSON_EXTRACT(x, '$') writes a document in the server's one form. On MariaDB the two texts are compared: compared as JSON, a
        // document that is one string is unequal to itself, and 10.4 can crash (signal 11).
        private static string SameDocumentMySql(string live, string delivered, bool isMariaDb, bool heldAsText)
        {
            if (!isMariaDb) return $"JSON_EXTRACT({live}, '$') <=> JSON_EXTRACT({delivered}, '$')";
            var same = $"{Utf8Bytes($"JSON_EXTRACT({live}, '$')")} <=> {Utf8Bytes($"JSON_EXTRACT({delivered}, '$')")}";
            return heldAsText ? $"({same} OR {HeldAsTextMySql(live, delivered)})" : same;
        }

        // A string that is the stored value's own text: 2026.12.0 extracted every value of some MariaDB columns so, and writing it
        // over the value would put the string in its place. JSON_VALUE reads it, because JSON_UNQUOTE damages 4-byte characters.
        private static string HeldAsTextMySql(string live, string delivered) =>
            $"COALESCE(JSON_TYPE({delivered}) = 'STRING' AND {Utf8Bytes(live)} = {Utf8Bytes($"JSON_VALUE({delivered}, '$')")}, FALSE)";

        private static string Utf8Bytes(string text) => $"CAST(CONVERT({text} USING utf8mb4) AS BINARY)";

        // The engine drops a CHAR's trailing spaces, and a VARCHAR's past its length, without refusing the value. It fills a BINARY up
        // with zero bytes, and takes a YEAR of two digits for one from 1970 to 2069; the number 0 is the year 0000.
        private static string AsStoredMySql(MySqlColumnInfo c, string text) => c.DataType.ToLowerInvariant() switch
        {
            "char" => $"RTRIM({text})",
            "varchar" when c.CharMaxLength is > 0 =>
                $"IF(CHAR_LENGTH({text}) > {c.CharMaxLength} AND CHAR_LENGTH(RTRIM({text})) <= {c.CharMaxLength}, LEFT({text}, {c.CharMaxLength}), {text})",
            "binary" when c.CharMaxLength is > 0 => $"IF(LENGTH({text}) < {c.CharMaxLength}, RPAD({text}, {c.CharMaxLength}, 0x00), {text})",
            "year" => $"({text} + IF({text} BETWEEN 1 AND 69, 2000, IF({text} BETWEEN 70 AND 99, 1900, 0)))",
            _ => text
        };
    }

    // Read into its own type by JSON_TABLE, rather than as text or JSON.
    private static bool HasTextTwinMySql(MySqlColumnInfo c) =>
        !c.IsJson && GetMySqlTypeForJsonTable(c) is not "LONGTEXT";

    private static string TextTwinMySql(MySqlColumnInfo c) => "_ss_text_" + c.Ordinal.ToString(CultureInfo.InvariantCulture);

    internal static List<MySqlColumnInfo> GetColumnInfoMySql(IDbCommand cmd, string databaseName, string tableName, bool excludeAutoIncrement, HashSet<string> jsonKeys = null)
    {
        databaseName = Identifier.Unwrap(databaseName.Trim(), Platform.MySQL);
        tableName = Identifier.Unwrap(tableName.Trim(), Platform.MySQL);

        // jsonKeys and excludeAutoIncrement both change the shape of the result, so they are part of the
        // key rather than ignored -- two callers asking different questions about one table must not
        // share an answer.
        var memoKey = $"cols|{databaseName}|{tableName}|{excludeAutoIncrement}|" +
                      (jsonKeys == null ? "" : string.Join(",", jsonKeys.OrderBy(k => k, StringComparer.Ordinal)));
        return Memoized(memoKey, () => ReadColumnInfoMySql(cmd, databaseName, tableName, excludeAutoIncrement, jsonKeys));
    }

    private static List<MySqlColumnInfo> ReadColumnInfoMySql(IDbCommand cmd, string databaseName, string tableName, bool excludeAutoIncrement, HashSet<string> jsonKeys)
    {
        var jsonCheckColumns = GetJsonCheckConstraintColumnsMySql(cmd, databaseName, tableName);

        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = $@"
SELECT
    c.COLUMN_NAME,
    c.DATA_TYPE,
    c.CHARACTER_MAXIMUM_LENGTH,
    c.NUMERIC_PRECISION,
    c.NUMERIC_SCALE,
    c.DATETIME_PRECISION,
    c.COLUMN_TYPE,
    c.EXTRA,
    c.GENERATION_EXPRESSION,
    c.IS_NULLABLE,
    c.CHARACTER_SET_NAME,
    c.COLLATION_NAME,
    c.ORDINAL_POSITION
FROM INFORMATION_SCHEMA.COLUMNS c
WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "@db")}
  AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")}
ORDER BY c.ORDINAL_POSITION;
";
        var columns = new List<MySqlColumnInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var extra = reader.GetString(reader.GetOrdinal("EXTRA"));
            var genExpr = reader.IsDBNull(reader.GetOrdinal("GENERATION_EXPRESSION"))
                ? null
                : reader.GetString(reader.GetOrdinal("GENERATION_EXPRESSION"));

            if (!string.IsNullOrWhiteSpace(genExpr)) continue;
            if (excludeAutoIncrement && extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase)) continue;

            var colName = reader.GetString(reader.GetOrdinal("COLUMN_NAME"));
            if (jsonKeys != null && !jsonKeys.Contains(colName)) continue;

            columns.Add(new MySqlColumnInfo
            {
                Name = colName,
                DataType = reader.GetString(reader.GetOrdinal("DATA_TYPE")),
                CharMaxLength = reader.IsDBNull(reader.GetOrdinal("CHARACTER_MAXIMUM_LENGTH"))
                    ? null
                    : reader.GetInt64(reader.GetOrdinal("CHARACTER_MAXIMUM_LENGTH")),
                NumericPrecision = reader.IsDBNull(reader.GetOrdinal("NUMERIC_PRECISION"))
                    ? null
                    : reader.GetInt64(reader.GetOrdinal("NUMERIC_PRECISION")),
                NumericScale = reader.IsDBNull(reader.GetOrdinal("NUMERIC_SCALE"))
                    ? null
                    : reader.GetInt64(reader.GetOrdinal("NUMERIC_SCALE")),
                DatetimePrecision = reader.IsDBNull(reader.GetOrdinal("DATETIME_PRECISION"))
                    ? null
                    : reader.GetInt32(reader.GetOrdinal("DATETIME_PRECISION")),
                ColumnType = reader.GetString(reader.GetOrdinal("COLUMN_TYPE")),
                IsAutoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                IsNullable = reader.GetString(reader.GetOrdinal("IS_NULLABLE")) == "YES",
                CharacterSet = reader.IsDBNull(reader.GetOrdinal("CHARACTER_SET_NAME")) ? null : reader.GetString(reader.GetOrdinal("CHARACTER_SET_NAME")),
                Collation = reader.IsDBNull(reader.GetOrdinal("COLLATION_NAME")) ? null : reader.GetString(reader.GetOrdinal("COLLATION_NAME")),
                Ordinal = Convert.ToInt32(reader.GetValue(reader.GetOrdinal("ORDINAL_POSITION")), CultureInfo.InvariantCulture),
                IsJson = reader.GetString(reader.GetOrdinal("DATA_TYPE")).Equals("json", StringComparison.OrdinalIgnoreCase)
                         || jsonCheckColumns.Contains(colName)
            });
        }
        return columns;
    }

    // MariaDB reports JSON columns as `longtext` in INFORMATION_SCHEMA (JSON is a LONGTEXT alias there),
    // but auto-creates a `json_valid(<col>)` CHECK constraint per JSON column. Detect those so MariaDB
    // JSON columns get the same JSON-aware merge treatment as MySQL's native `json` type. Returns empty
    // on MySQL — its native JSON columns carry no such constraint and are detected by DATA_TYPE = 'json'.
    private static HashSet<string> GetJsonCheckConstraintColumnsMySql(IDbCommand cmd, string databaseName, string tableName) =>
        Memoized($"jsoncheck|{databaseName}|{tableName}", () => ReadJsonCheckConstraintColumnsMySql(cmd, databaseName, tableName));

    private static HashSet<string> ReadJsonCheckConstraintColumnsMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // INFORMATION_SCHEMA.CHECK_CONSTRAINTS does not exist on MySQL 5.7, and only MariaDB auto-creates the
        // json_valid(<col>) checks detected here (MySQL's native `json` type is detected by DATA_TYPE), so this
        // read is MariaDB-only — return empty on MySQL rather than erroring on the missing catalog view. This is
        // reached directly by DataTongs (which builds merge scripts without the DatabaseQuench delivery gate).
        // One SELECT VERSION() per call was a second round trip per table just to decide whether the
        // catalog read below applies at all. The server does not change mid-pass.
        var isMariaDb = Memoized("isMariaDb", () =>
        {
            cmd.CommandText = "SELECT VERSION()";
            return (cmd.ExecuteScalar()?.ToString() ?? string.Empty)
                .IndexOf("MariaDB", StringComparison.OrdinalIgnoreCase) >= 0 ? "y" : "n";
        });
        if (isMariaDb != "y") return result;
        // The view arrived in MariaDB 10.2.22; below it only the table's own definition shows a check.
        var hasCheckView = Memoized("hasCheckConstraintsView", () => ForgeKindler.ReportsCheckConstraints(cmd) ? "y" : "n");
        if (hasCheckView != "y")
        {
            result.UnionWith(JsonCheckColumnsInDefinition(ReadTableDefinitionMySql(cmd, databaseName, tableName)));
            return result;
        }

        BindIdentifierParameters(cmd, ("@db", databaseName), ("@table", tableName));
        cmd.CommandText = @"
SELECT cc.CHECK_CLAUSE
FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
  ON tc.CONSTRAINT_SCHEMA = cc.CONSTRAINT_SCHEMA
 AND tc.CONSTRAINT_NAME = cc.CONSTRAINT_NAME
 AND tc.TABLE_NAME = cc.TABLE_NAME
 AND tc.CONSTRAINT_TYPE = 'CHECK'
WHERE tc.CONSTRAINT_SCHEMA = @db
  AND tc.TABLE_NAME = @table;
";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            foreach (Match match in JsonValidColumnRegex.Matches(reader.GetString(0)))
                result.Add(match.Groups[1].Value);
        }
        return result;
    }

    // Null when there is no such table, as the catalog view would answer with no row.
    private static string ReadTableDefinitionMySql(IDbCommand cmd, string databaseName, string tableName)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = $"SHOW CREATE TABLE `{databaseName.Replace("`", "``")}`.`{tableName.Replace("`", "``")}`";
        try
        {
            using var reader = cmd.ExecuteReader();
            return reader.Read() && !reader.IsDBNull(1) ? reader.GetString(1) : null;
        }
        catch (MySqlConnector.MySqlException e) when (e.ErrorCode == MySqlConnector.MySqlErrorCode.NoSuchTable)
        {
            return null;
        }
    }

    /// <summary>The columns a <c>SHOW CREATE TABLE</c> text checks with <c>json_valid</c>. A comment or default that only
    /// spells such a check is a string literal and does not count.</summary>
    internal static IEnumerable<string> JsonCheckColumnsInDefinition(string definition)
    {
        if (definition == null) yield break;
        foreach (var line in MySqlStringLiteralRegex.Replace(definition, m => m.Groups["name"].Success ? m.Value : "''").Split('\n'))
        {
            var check = line.IndexOf(" CHECK (", StringComparison.OrdinalIgnoreCase);
            if (check < 0) continue;
            foreach (Match match in JsonValidColumnRegex.Matches(line, check))
                yield return match.Groups[1].Value;
        }
    }

    // A quoted name first, so an apostrophe inside one does not open a literal.
    private static readonly Regex MySqlStringLiteralRegex =
        new(@"(?<name>`(?:[^`]|``)*`)|'(?:[^'\\]|''|\\.)*'", RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.Singleline, TimeSpan.FromSeconds(10));

    // Matches MariaDB's auto-generated JSON check clause `json_valid(`<col>`)`, capturing the column name.
    private static readonly Regex JsonValidColumnRegex =
        new(@"json_valid\(`([^`]+)`\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Character data types whose key comparisons carry a collation and can raise
    // "Illegal mix of collations" (1267) when the two sides differ.
    private static readonly HashSet<string> MySqlCharacterTypes = new(StringComparer.OrdinalIgnoreCase)
        { "char", "varchar", "tinytext", "text", "mediumtext", "longtext", "enum", "set" };

    // Those that hold any text, and not only the members the column names.
    private static readonly HashSet<string> MySqlTextTypes = new(MySqlCharacterTypes.Except(["enum", "set"]), StringComparer.OrdinalIgnoreCase);

    // ---- MariaDB 10.2-10.5 chunked shred -------------------------------------------------------
    //
    // The recursive-CTE row source reads each value with JSON_EXTRACT(@json_data, '$[i].col'). MariaDB
    // stores JSON as text, so '$[i]' rescans the document from the start: element i costs O(i) and a
    // whole table costs O(n^2). Measured on 10.2.44 with an 8-column payload: 200 rows 0.73s, 500 rows
    // 4.9s, 2000 rows 87.8s -- ten times the rows for a hundred and twenty times the work. Delivering a
    // 19,972-row table as one payload ran past thirty hours without committing.
    //
    // So the payload is sliced client-side (it is already parsed here) and the shred runs per chunk,
    // which makes the total linear in row count. Only the CTE path needs this -- JSON_TABLE parses once.
    //
    // The chunk size is small because the quadratic term still applies WITHIN a chunk, so halving the
    // chunk roughly quarters its cost. Measured per-row cost on the same server: 200 rows 11.2ms,
    // 100 rows 4.4ms, 50 rows 1.8ms -- 50 is ~6x better than 200. Below ~50 the per-statement overhead
    // starts to outweigh the shrinking scan, so this is about the useful floor.
    internal const int MariaDbShredChunkRows = 50;

    // The temp table that carries the delete's key set. The full-sync DELETE is a NOT EXISTS against
    // the payload, so it CANNOT be chunked -- run per chunk it would delete every row living in a
    // different chunk. Instead every chunk appends its keys here and one DELETE runs against the
    // completed set at the end. That also stops the delete re-evaluating the shred per target row.
    // The row's place in its part of the file, from the row source of MariaDB before 10.6.
    private const string ChunkRow = "`_ss_i`";
    private const string MySqlDeleteKeyTable = "_ss_merge_keys";
    private const string MySqlChunkTable = "_ss_merge_chunks";

    // Each row is kept as the text it was delivered in: re-serialised, a parsed row passed its numbers through double,
    // so a wide DECIMAL lost digits.
    internal static bool TryChunkMySqlPayload(bool hasJsonTable, bool tokenizeScripts, string tableData, out IReadOnlyList<string> rows)
    {
        rows = null;
        // tokenizeScripts emits a {{table.tabledata}} placeholder resolved later, so there is no
        // payload to slice at build time; that path keeps the single-statement form.
        if (hasJsonTable || tokenizeScripts || string.IsNullOrWhiteSpace(tableData)) return false;
        try { JsonRowFacts.Of(tableData); } catch (Newtonsoft.Json.JsonException) { return false; }
        rows = SplitJsonArrayRows(tableData);
        return rows.Count > MariaDbShredChunkRows;
    }

    // A JSON array of rows as one JSON text per row, split at the top-level commas.
    internal static IReadOnlyList<string> SplitJsonArrayRows(string json)
    {
        var rows = new List<string>();
        var depth = 0;
        var inString = false;
        var start = -1;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }
            switch (ch)
            {
                case '"': inString = true; break;
                case '[' or '{':
                    if (++depth == 2) start = i;
                    break;
                case ']' or '}':
                    if (depth-- == 2) rows.Add(json[start..(i + 1)]);
                    break;
            }
        }
        return rows;
    }

    internal static string JsonArrayOf(IEnumerable<string> rows) => "[" + string.Join(",", rows) + "]";

    // MySQL's JSON parser reads a number with a fraction as a double, so a DECIMAL with more digits than a double holds
    // arrived rounded however JSON_TABLE declared it. Before MySQL 9 it also reads some numbers of 16 or 17 digits one bit
    // off, so a DOUBLE arrived changed, and the largest FLOAT as NULL. A JSON string converts exactly. This writes the
    // numbers under the named keys of each row object as strings, by text, so nothing else in the payload -- nested
    // documents, string contents, spacing -- changes. MariaDB keeps the digits either way;
    // below 10.6 its numbers are quoted for the reason QuoteInexactNumbersMySql gives.
    internal static string QuoteRowNumbers(string json, ISet<string> keys)
    {
        if (json == null || keys.Count == 0) return json;
        var sb = new StringBuilder(json.Length + 64);
        var depth = 0;
        var keyStart = -1;
        string lastString = null, valueKey = null;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (keyStart >= 0)
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (ch == '"')
                {
                    lastString = json.Substring(keyStart, i - keyStart);
                    keyStart = -1;
                }
                continue;
            }
            switch (ch)
            {
                case '"':
                    keyStart = i + 1;
                    valueKey = null;
                    sb.Append(ch);
                    continue;
                case '{' or '[':
                    depth++;
                    valueKey = null;
                    break;
                case '}' or ']':
                    depth--;
                    valueKey = null;
                    break;
                case ',':
                    valueKey = null;
                    break;
                case ':':
                    valueKey = depth == 2 ? UnescapedKey(lastString) : null;
                    break;
                case '-' or (>= '0' and <= '9') when valueKey != null && keys.Contains(valueKey):
                    var end = i;
                    while (end < json.Length && "+-.eE0123456789".Contains(json[end])) end++;
                    sb.Append('"').Append(json, i, end - i).Append('"');
                    i = end - 1;
                    valueKey = null;
                    continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // MariaDB 10.2's JSON parser refuses an escaped surrogate pair (😀), so a payload holding one fails to
    // shred (4038); 10.3 and later accept it. A literal 4-byte character shreds correctly on 10.2, so there each escaped
    // pair is written as the character it encodes. A lone surrogate is left alone: no version accepts it.
    internal static string DecodeSurrogateEscapesMySql(string tableData, int versionNum) =>
        versionNum != 1002 || tableData == null
            ? tableData
            : EscapedSurrogatePair.Replace(tableData, m => m.Groups[1].Value + char.ConvertFromUtf32(char.ConvertToUtf32(
                (char)Convert.ToInt32(m.Groups[2].Value, 16), (char)Convert.ToInt32(m.Groups[3].Value, 16))));

    // An even run of backslashes before \u leaves the \u an escape; an odd run makes it text.
    private static readonly Regex EscapedSurrogatePair = new(@"(?<!\\)((?:\\\\)*)\\u(d[89ab][0-9a-f]{2})\\u(d[c-f][0-9a-f]{2})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // An object or array value for a text column is written as a string holding its own text (#567): JSON_TABLE and the
    // recursive-CTE shred read a structured value into a text column as NULL, and reading it as JSON and casting it back
    // would re-normalise it (MySQL writes {"a": 1} and reads 2.50 as 2.5). Only values directly in a row are rewritten.
    // everyValue does the same to strings, numbers and booleans; a null is left as it is. bareStrings does it to a string that is
    // not itself JSON text. rewritten gives the JSON to write for a string instead, or null to leave it.
    internal static string StringifyRowStructures(string json, ISet<string> keys, bool everyValue = false, bool bareStrings = false, Func<string, string, string> rewritten = null)
    {
        if (json == null || keys.Count == 0) return json;
        var sb = new StringBuilder(json.Length + 64);
        var depth = 0;
        var keyStart = -1;
        string lastString = null, valueKey = null;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (keyStart >= 0)
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (ch == '"')
                {
                    lastString = json.Substring(keyStart, i - keyStart);
                    keyStart = -1;
                }
                continue;
            }
            if (rewritten != null && ch == '"' && depth == 2 && valueKey != null && keys.Contains(valueKey))
            {
                var past = EndOfScalar(json, i);
                sb.Append(rewritten(valueKey, UnescapedKey(json.Substring(i + 1, past - i - 2))) ?? json.Substring(i, past - i));
                i = past - 1;
                valueKey = null;
                continue;
            }
            if (depth == 2 && valueKey != null && keys.Contains(valueKey) && ((everyValue && (ch is '"' or '-' or 't' or 'f' or (>= '0' and <= '9'))) || (bareStrings && ch == '"')))
            {
                var past = EndOfScalar(json, i);
                if (!everyValue && JsonText.IsJson(UnescapedKey(json.Substring(i + 1, past - i - 2))))
                {
                    sb.Append(json, i, past - i);
                    i = past - 1;
                    valueKey = null;
                    continue;
                }
                sb.Append('"').Append(json.Substring(i, past - i).Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                i = past - 1;
                valueKey = null;
                continue;
            }
            switch (ch)
            {
                case '"':
                    keyStart = i + 1;
                    valueKey = null;
                    sb.Append(ch);
                    continue;
                case '{' or '[' when depth == 2 && valueKey != null && keys.Contains(valueKey):
                    var end = EndOfStructure(json, i);
                    sb.Append('"').Append(json.Substring(i, end - i).Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                    i = end - 1;
                    valueKey = null;
                    continue;
                case '{' or '[':
                    depth++;
                    valueKey = null;
                    break;
                case '}' or ']':
                    depth--;
                    valueKey = null;
                    break;
                case ',':
                    valueKey = null;
                    break;
                case ':':
                    valueKey = depth == 2 ? UnescapedKey(lastString) : null;
                    break;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A content file with each string under the named columns that is not JSON text written as the JSON string it is
    /// (<c>text</c> as <c>"text"</c>). For a column the package declares JSON and the server shows as text: a string that is JSON text
    /// is left, because DataTongs writes every value of such a column so.
    /// </summary>
    internal static string QuoteBareJsonStrings(string content, bool isXml, ISet<string> columns)
    {
        if (string.IsNullOrWhiteSpace(content) || columns.Count == 0) return content;
        if (!isXml) return StringifyRowStructures(content, columns, bareStrings: true);
        var document = System.Xml.Linq.XDocument.Parse(content, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var bare = document.Descendants("row").SelectMany(row => row.Elements("c"))
            .Where(c => columns.Contains((string)c.Attribute("n") ?? "") && !JsonText.IsJson(c.Value)).ToList();
        foreach (var c in bare) c.Value = Newtonsoft.Json.JsonConvert.ToString(c.Value);
        return bare.Count == 0 ? content : ContentKeys.Written(document);
    }

    private static string UnescapedKey(string key) =>
        key?.Contains('\\') == true ? Newtonsoft.Json.JsonConvert.DeserializeObject<string>($"\"{key}\"") : key;

    // Just past the string, number or boolean that starts at start.
    private static int EndOfScalar(string json, int start)
    {
        var i = start + 1;
        if (json[start] != '"')
        {
            while (i < json.Length && json[i] is not (',' or '}' or ']') && !char.IsWhiteSpace(json[i])) i++;
            return i;
        }
        while (i < json.Length && json[i] != '"') i += json[i] == '\\' ? 2 : 1;
        return Math.Min(i + 1, json.Length);
    }

    // Just past the object or array that opens at start, skipping brackets inside strings.
    private static int EndOfStructure(string json, int start)
    {
        var depth = 0;
        var inString = false;
        for (var i = start; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') inString = true;
            else if (ch is '{' or '[') depth++;
            else if (ch is '}' or ']' && --depth == 0) return i + 1;
        }
        return json.Length;
    }

    private static readonly HashSet<string> MySqlStringTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "varchar", "tinytext", "text", "mediumtext", "longtext"
    };

    internal static string StringifyStructuredTextValuesMySql(string tableData, List<MySqlColumnInfo> columns) =>
        StringifyRowStructures(tableData, columns.Where(c => !c.IsJson && MySqlStringTypes.Contains(c.DataType)).Select(c => c.Name).ToHashSet());

    private static readonly Regex TimeWithOffset = new(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*[-+][0-9]{1,2}(:?[0-9]{2})*", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(10));

    // The same in a document, where the sign can be escaped. It finds more than that; the values are then read one by one.
    private static readonly Regex MayHaveAnOffset = new(@":[0-9]{2}[0-9:.,]*\s*([-+]|\\u002[bBdD]|&#)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(10));

    /// <summary>
    /// A column that holds no time zone stores 10:00:00+01:00 as 10:00:00, without a warning, so times of different zones would stand
    /// side by side. A Z is left out as well, and the column then holds the UTC time the data gives. SQL Server does this to JSON; out of
    /// XML it stores the offset's moment in UTC, and a DATETIME refuses an offset itself. MySQL and MariaDB: see TimesInUtcMySql.
    /// </summary>
    internal static void RefuseOffsets(Platform platform, string tableData, bool isXml, IReadOnlyList<MergeColumnInfo> columns)
    {
        if (isXml && platform == Platform.SqlServer) return;
        var times = (columns ?? []).Where(c => c.DataType is not null && (platform == Platform.SqlServer ? c.DataType == "datetime2" : c.DataType is "timestamp" or "_timestamp")).Select(c => c.Name).ToList();
        if (times.Count == 0 || string.IsNullOrWhiteSpace(tableData) || !MayHaveAnOffset.IsMatch(tableData)) return;
        List<Dictionary<string, string>> rows;
        try { rows = DeliveredContent.RowsOf(tableData, isXml); }
        // The server reports what is wrong with it.
        catch (Newtonsoft.Json.JsonException) { return; }
        catch (System.Xml.XmlException) { return; }
        catch (InvalidCastException) { return; }
        foreach (var row in rows)
            foreach (var name in times)
                if (row.TryGetValue(name, out var value) && TimeWithOffset.IsMatch(value))
                    throw new InvalidOperationException($"A {(platform == Platform.SqlServer ? "DATETIME2" : "timestamp")} column holds no time zone, and this server would leave out the offset of '{value.Trim()}'. Take the offset off the value.");
    }

    private static readonly Regex TimeWithZoneMySql = new(@"^\s*(?<minute>[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2})(:(?<second>[0-9]{2})(?<fraction>\.[0-9]+)?)?\s*(?<zone>[Zz]|[-+][0-9]{2}:[0-9]{2})\s*$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(10));

    // A TIMESTAMP is a moment and is written in the session's time zone, so a value that states a zone is written in UTC here, with
    // a mark beside it that tells the row source to take it from UTC to the session's zone. What a TIMESTAMP cannot hold is left
    // for the server to refuse. A DATETIME has no zone: a Z is taken off it. MySQL reads an offset there from 8.0.19 on. A server that
    // leaves it out does so in a comparison as well, so it would refuse only a row it writes. Returns the columns too, with those that have a mark.
    internal static (string TableData, List<MySqlColumnInfo> Columns) TimesInUtcMySql(string tableData, List<MySqlColumnInfo> columns, Func<string> serverVersion)
    {
        var times = columns.Where(c => c.DataType.ToLowerInvariant() is "timestamp" or "datetime").ToDictionary(c => c.Name, StringComparer.Ordinal);
        var marked = new HashSet<string>(StringComparer.Ordinal);
        bool? readsOffsets = null;
        var written = StringifyRowStructures(tableData, times.Keys.ToHashSet(StringComparer.Ordinal), rewritten: (name, value) =>
        {
            if (TimeWithZoneMySql.Match(value) is not { Success: true } time) return null;
            var zone = time.Groups["zone"].Value;
            if (times[name].DataType.Equals("datetime", StringComparison.OrdinalIgnoreCase))
            {
                if (zone is "Z" or "z") return $"\"{value.TrimEnd()[..^1].Trim()}\"";
                if (readsOffsets ??= ReadsOffsetsMySql(serverVersion())) return null;
                throw new InvalidOperationException($"A DATETIME column holds no time zone, and this server would leave out the offset of '{value.Trim()}'. Take the offset off the value.");
            }
            if (UtcOf(time, zone) is not { } utc) return null;
            marked.Add(name);
            return $"\"{utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}{time.Groups["fraction"].Value}\", \"{UtcMarkMySql(times[name])}\": 1";
        });
        return (written, marked.Count == 0 ? columns : columns.Select(c => marked.Contains(c.Name) ? c with { HasUtcMark = true } : c).ToList());
    }

    private static bool ReadsOffsetsMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is >= 80019;

    private static DateTime? UtcOf(Match time, string zone)
    {
        var second = time.Groups["second"] is { Success: true } s ? s.Value : "00";
        if (!DateTime.TryParseExact($"{time.Groups["minute"].Value.Replace('T', ' ')}:{second}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            local.Year is < 1969 or > 2038) return null;
        var offset = TimeSpan.Zero;
        if (zone is not ("Z" or "z") && (!TimeSpan.TryParseExact(zone[1..], @"hh\:mm", CultureInfo.InvariantCulture, out offset) || offset > TimeSpan.FromHours(14))) return null;
        var utc = zone[0] == '-' ? local + offset : local - offset;
        return utc > DateTime.UnixEpoch && utc <= new DateTime(2038, 1, 19, 3, 14, 7) ? utc : null;
    }

    private static string UtcMarkMySql(MySqlColumnInfo c) => "_ss_utc_" + c.Ordinal.ToString(CultureInfo.InvariantCulture);

    private static string FromUtcMySql(MySqlColumnInfo c, string value) =>
        $"IF(_ss_jt.{MyQuote(UtcMarkMySql(c))} IS NULL, {value}, CONVERT_TZ({value}, '+00:00', @@SESSION.time_zone))";

    internal static string QuoteInexactNumbersMySql(string tableData, int versionNum, List<MySqlColumnInfo> columns)
    {
        // MariaDB 10.2.13 cannot take a number with an exponent out of a document (JSON_EXTRACT gives NULL and a syntax
        // error; 10.2.21 reads it), and a string it can.
        if (IsMariaDbVersionNum(versionNum))
            return MySqlFamilyHasJsonTable(versionNum)
                ? tableData
                : QuoteRowNumbers(tableData, columns.Where(c => MySqlNumberTypes.Contains(c.DataType)).Select(c => c.Name).ToHashSet());
        var inexact = columns.Where(c => c.DataType is "decimal" or "numeric" or "float" or "double").Select(c => c.Name).ToHashSet();
        return QuoteRowNumbers(tableData, inexact);
    }

    internal static string EscapeMySqlPayload(string json) =>
        (json ?? "[]").Replace("\\", "\\\\").Replace("'", "''");

    // Emits the MariaDB 10.2-10.5 shred in chunks, so the quadratic positional scan is bounded by the chunk instead of the
    // whole table. Each chunk first appends its keys to a temp table, before any row changes; then each is updated and
    // inserted, and a single DELETE runs against the completed set -- see MySqlDeleteKeyTable for why it cannot be chunked.
    internal static string BuildChunkedMergeMySql(RowMergeMySql merge, bool mergeUpdate, bool mergeDelete,
        IReadOnlyList<string> payloadRows, string mergeFilter, string mark = "")
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"-- Delivered in {(int)Math.Ceiling(payloadRows.Count / (double)merge.RowsOfAPart)} chunks of up to {merge.RowsOfAPart} rows:\n");
        sb.Append("-- this target has no JSON_TABLE, and the recursive-CTE shred is quadratic in payload size.\n");
        var updates = mergeUpdate && merge.Updates;
        if (merge.HasKey)
            sb.Append(merge.CreateKeyTable(withState: true))
                .Append(CultureInfo.InvariantCulture, $"DROP TEMPORARY TABLE IF EXISTS `{MySqlChunkTable}`;\nCREATE TEMPORARY TABLE `{MySqlChunkTable}` (n INT NOT NULL PRIMARY KEY, rows_json LONGTEXT CHARACTER SET utf8mb4);\n\n");

        var chunks = 0;
        for (var offset = 0; offset < payloadRows.Count; offset += merge.RowsOfAPart)
        {
            var chunk = JsonArrayOf(payloadRows.Skip(offset).Take(merge.RowsOfAPart));
            sb.Append(CultureInfo.InvariantCulture, $"SET @json_data = {DataLiteral($"{mark}'{EscapeMySqlPayload(chunk)}'", "", mark.Length > 0)};\n");
            if (merge.HasKey) sb.Append(CultureInfo.InvariantCulture, $"INSERT INTO `{MySqlChunkTable}` VALUES ({++chunks}, @json_data);\n").Append(merge.KeepKeys(updates));
            else sb.Append(merge.Insert());
            sb.Append('\n');
        }
        if (!merge.HasKey) return sb.ToString();

        sb.Append(merge.RefuseOrCountKeysTwice()).Append('\n');
        for (var n = 1; n <= chunks; n++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"SET @json_data = (SELECT rows_json FROM `{MySqlChunkTable}` WHERE n = {n});\n");
            if (updates) sb.Append(merge.UpdateChunk());
            sb.Append(merge.InsertChunk()).Append('\n');
        }
        if (mergeDelete) sb.Append(merge.DeleteByKeyTable(mergeFilter));
        sb.Append(RowMergeMySql.DropKeyTable()).Append(CultureInfo.InvariantCulture, $"DROP TEMPORARY TABLE `{MySqlChunkTable}`;\n");
        return sb.ToString();
    }

    private static string BuildWithJsonVariableMySql(string tableName, string tableData, string sqlStatement,
        bool tokenizeScripts, string contentFileToken = null, string mark = "")
    {
        var sb = new StringBuilder();
        if (tokenizeScripts)
        {
            // DataTongs passes the exact key it wrote alongside the .tabledata filename; the fallback
            // below (the same shared derivation, always unqualified — MySQL has no schema concept)
            // only serves non-DataTongs callers.
            var tokenKey = contentFileToken ?? BuildContentFileToken(null, tableName, forceUnqualified: true);
            sb.AppendLine(CultureInfo.InvariantCulture, $"SET @json_data = {mark}'{{{{{tokenKey}}}}}';");
        }
        else
        {
            // Escape backslashes first (before single quotes) to prevent MySQL string literal
            // interpretation of \n, \t, \', etc. in JSON data containing XML, file paths,
            // or other content with backslashes.
            var escapedData = (tableData ?? "[]").Replace("\\", "\\\\").Replace("'", "''");
            sb.AppendLine(CultureInfo.InvariantCulture, $"SET @json_data = {DataLiteral($"{mark}'{escapedData}'", "", contentFileToken != null)};");
        }
        sb.AppendLine();
        sb.Append(sqlStatement);
        return sb.ToString();
    }

    // Builds the JSON-array row source "<expr> AS jt" for the merge statements, version-adaptively.
    // JSON_TABLE exists on MySQL 8.0+ / MariaDB 10.6+; MariaDB 10.2-10.5 has no JSON_TABLE but has recursive
    // CTEs, so it shreds @json_data with an embedded recursive CTE (WITH cannot prefix INSERT/DELETE on
    // MariaDB 10.2, hence embedding inside the derived table). MySQL below 8.0 has neither and is unsupported
    // for automatic data delivery (gated upstream in DataDeliveryProcessor) -- this throws so that gate has a
    // single source of truth. versionNum is major*100+minor; 0 means "unknown/modern" (unit tests, callers
    // that don't detect) and takes the JSON_TABLE path. See MySqlFamilyHasJsonTable for how one number serves
    // both engines.
    // The MySQL family's major*100+minor: MariaDB is 10.x-13.x (1002-1300) and MySQL went 5.7, 8.x, 9.x, then
    // calendar years from 26 (2600+), so MySQL never occupies 1000-1005, the only band where the engines diverge
    // (MariaDB 10.2-10.5, no JSON_TABLE). Any other number at or above 1000 has JSON_TABLE on either engine.
    internal static bool IsMariaDbVersionNum(int versionNum) => versionNum is >= 1000 and < 2600;

    internal static bool MySqlFamilyHasJsonTable(int versionNum)
        => versionNum == 0 || (IsMariaDbVersionNum(versionNum) ? versionNum >= 1006 : versionNum >= 800);

    // MariaDB's JSON_TABLE stored string escapes (\", \\, \n) literally until 10.6.20, 10.11.10, 11.2.6, 11.4.4 and
    // 11.6.2 (MDEV-27412), and before 10.6.9 could not return a JSON column's sub-document (MDEV-25875). Delivery on those
    // patches shreds with the recursive CTE used below 10.6, which reads strings through JSON_VALUE. Lines that reached
    // end of life unfixed (10.7-10.10, 11.0, 11.1, 11.3, 11.5) count as affected throughout.
    internal static bool MariaDbJsonTableMisreadsStrings(string serverVersion)
    {
        if (serverVersion == null || !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) return false;
        var v = VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL);
        return v switch
        {
            null or < 100600 => false,  // no JSON_TABLE: already the CTE shred
            < 100620 => true,           // 10.6.0-10.6.19
            < 100700 => false,          // 10.6.20+
            < 101110 => true,           // 10.7-10.10, 10.11.0-10.11.9
            < 110000 => false,          // 10.11.10+
            < 110206 => true,           // 11.0, 11.1, 11.2.0-11.2.5
            < 110404 => v >= 110300,    // 11.3, 11.4.0-11.4.3
            < 110500 => false,          // 11.4.4+
            < 110602 => true,           // 11.5, 11.6.0-11.6.1
            _ => false
        };
    }

    // MySQL patches where delivery cannot use JSON_TABLE, each measured on its image: 8.0.11 and 8.0.12 refuse it to an
    // account without SELECT on every database ("SELECT command denied ... for table 'json_table'", whatever its rights on
    // its own database), and 8.0.16 crashes evaluating it inside the merge's NOT EXISTS (signal 11). 8.0.13-8.0.15 and
    // 8.0.17-8.0.22 were clear. Delivery there shreds with the recursive CTE, which reads the same rows.
    internal static bool MySqlJsonTableUnusable(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
        && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is (>= 80000 and < 80013) or 80016;

    // MySQL 8.0.11 and 8.0.12 keep only the low 32 bits of a BIGINT read through a typed JSON_TABLE column, without an error.
    // A script that calls JSON_TABLE with no marker this release can rewrite (an earlier release's, or a hand-written one) is
    // refused there before it runs; finding the BIGINT would mean parsing the script, so any call of JSON_TABLE counts.
    // Up to 2026.12.0 a script turned rules off and on in lines before and after its DO block, and before 17 deleted in a statement
    // after both. Those lines are at the start of their own line, which a Json value in the script cannot be.
    private static readonly Regex RulesOffPostgreSql = new(@"^ALTER TABLE [^\r\n]* DISABLE RULE [^\r\n]*;", RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(10));
    private static readonly Regex GeneratedMergePostgreSql = new(@"^MERGE INTO [^\r\n]* AS ""Target""", RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(10));
    private static readonly Regex DeleteAfterTheBlockPostgreSql = new(
        @"^END \$\w*\$ LANGUAGE plpgsql;\s*(?<rules>(ALTER TABLE [^\r\n]* ENABLE RULE [^\r\n]*;\s*)+)?DELETE FROM [^\r\n]* AS ""Target""",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Multiline, TimeSpan.FromSeconds(10));
    private static readonly Regex TriggersBackOnPostgreSql = new(@"^ALTER TABLE [^\r\n]* ENABLE TRIGGER ALL;",
        RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(10));
    private const string WriteItAgain = " DataTongs 2026.12.0 and earlier wrote it so. Generate the script again with this release's DataTongs.";

    /// <summary>Why a script of an earlier release that turns rules or triggers off cannot deliver on this server, or what it does besides; null for neither.</summary>
    internal static (string Refusal, string Warning) OlderSwitchesPostgreSql(IDbCommand command, string name, IReadOnlyList<string> batches)
    {
        var script = string.Join("\n", batches);
        if (RulesOffPostgreSql.IsMatch(script) && GeneratedMergePostgreSql.IsMatch(script))
        {
            command.Parameters.Clear();
            command.CommandText = "SHOW server_version_num";
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) is >= 150000 and < 170000)
                return ($"{name} turns the table's rules off for its MERGE. PostgreSQL 15 and 16 refuse MERGE on a table with a rule all the same, and the rules would stay off." + WriteItAgain, null);
        }
        if (DeleteAfterTheBlockPostgreSql.Match(script) is not { Success: true } delete) return default;
        if (delete.Groups["rules"].Success)
            return ($"{name} deletes rows after it turns the table's rules back on, so a rule can keep a row or do more." + WriteItAgain, null);
        return TriggersBackOnPostgreSql.IsMatch(script[..delete.Index])
            ? (null, $"{name} deletes rows after it turns the table's triggers back on, so they fire for those rows." + WriteItAgain)
            : default;
    }

    internal static string UnmarkedJsonTableRefusalMySql(string serverVersion, string scriptName, IReadOnlyList<string> batches)
    {
        if (serverVersion == null || serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
            || VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is not (>= 80000 and < 80013)
            || batches.Any(b => b.Contains(TypedRowSourceOpenMySql, StringComparison.Ordinal))
            || !batches.Any(CallsJsonTableMySql)) return null;
        return $"{scriptName} calls JSON_TABLE and was not generated by this release of SchemaSmith: on MySQL {serverVersion} JSON_TABLE " +
               "can store large integers wrongly without an error (MySQL fixed it in 8.0.13), so the script is not run. " +
               "Regenerate it with this release's DataTongs, or remove JSON_TABLE from a hand-written script.";
    }

    // What of a script is not a statement: comments, quoted names, strings. A /*! comment is one, and "--" needs a space after it.
    private static readonly Regex NotAStatementMySql = new(
        @"SET @json_data = (/\*[^*]*\*/)?\s*'(?>([^'\\]+|\\.|'')*)'" +
        @"|(?<text>'(?>([^'\\]+|\\.|'')*)'|""(?>([^""\\]+|\\.|"""")*)"")" +
        @"|`[^`]*`|/\*(?!!)[\s\S]*?\*/|--(?=\s|$)[^\n]*|\#[^\n]*",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Singleline, TimeSpan.FromSeconds(10));

    private static readonly Regex JsonTableCallMySql = new(@"JSON_TABLE\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10));

    // DataTongs writes the word in a comment, and the data can hold it. A call in any other string counts: PREPARE runs it.
    private static bool CallsJsonTableMySql(string batch) =>
        batch.Contains("JSON_TABLE", StringComparison.OrdinalIgnoreCase)
        && NotAStatementMySql.Replace(batch, m => m.Groups["text"].Success && JsonTableCallMySql.IsMatch(m.Value) ? m.Value : " ")
            .Contains("JSON_TABLE", StringComparison.OrdinalIgnoreCase);

    // The comparable the row source is chosen by: a MariaDB patch whose JSON_TABLE misreads strings, and a MySQL patch
    // where JSON_TABLE cannot be used, is shredded as 10.5 is. Asks the server only where a patch can decide it: MySQL 8.0,
    // and MariaDB's 10.6-11.6 band. Only the row source and its chunking take this number; anything that depends on the
    // engine itself (MySQL quotes decimals, MariaDB 10.2 decodes surrogate escapes) takes the server's own.
    internal static int RowSourceVersionNumMySql(IDbCommand cmd, int versionNum)
    {
        if (versionNum != 800 && versionNum is < 1006 or > 1106) return versionNum;
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT VERSION()";
        var version = cmd.ExecuteScalar()?.ToString();
        return (versionNum == 800 ? MySqlJsonTableUnusable(version) : MariaDbJsonTableMisreadsStrings(version)) ? 1005 : versionNum;
    }

    // MySQL's JSON_TABLE misreads a scalar on early 8.0 patches (each probed on its image): a JSON null read into a number
    // column fails the insert under strict mode before 8.0.20, into a text column it arrives as the text 'null' before
    // 8.0.21, and an integer of 2^31 or more wraps with no warning before 8.0.13. Delivery there reads every column as
    // JSON and turns a JSON null into SQL NULL itself, as the recursive-CTE shred does. Asks the server only on 8.0.
    internal static bool JsonTableMisreadsScalarsMySql(IDbCommand cmd, int versionNum)
    {
        if (versionNum != 800) return false;
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT VERSION()";
        return JsonTableMisreadsScalarsMySql(cmd.ExecuteScalar()?.ToString());
    }

    internal static bool JsonTableMisreadsScalarsMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
        && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is < 80021;

    // DataTongs writes scripts on one server for another. Every JSON_TABLE row source it writes for MySQL, typed or read as
    // JSON, is marked with the table it reads into, so delivery can rebuild the clause from that table's columns for the
    // target: read as JSON on 8.0.11-8.0.20, which misread typed scalars, and the CTE shred where JSON_TABLE cannot be used
    // (8.0.11, 8.0.12, 8.0.16). The table name is base64 so no name can end the comment.
    internal const string TypedRowSourceOpenMySql = "/*ss-typed-row-source:";
    internal const string TypedRowSourceCloseMySql = "/*ss-typed-row-source-end*/";

    private static readonly Regex TypedRowSourceMySql = new(
        @"/\*ss-typed-row-source:([A-Za-z0-9+/=]*)\*/(.*?)/\*ss-typed-row-source-end\*/",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));

    private static string MarkTypedRowSourceMySql(string tableName, string rowSource) =>
        TypedRowSourceOpenMySql + Convert.ToBase64String(Encoding.UTF8.GetBytes(tableName)) + "*/" + rowSource + TypedRowSourceCloseMySql;

    internal static string ServerVersionMySql(IDbCommand cmd)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT VERSION()";
        return cmd.ExecuteScalar()?.ToString();
    }

    /// <summary>Rebuilds each marked typed row source in <paramref name="sql"/> in the read-as-JSON form, when the server
    /// <paramref name="cmd"/> is connected to misreads JSON_TABLE scalars; otherwise returns <paramref name="sql"/>.</summary>
    internal static string RewriteTypedRowSourcesForTargetMySql(IDbCommand cmd, string sql)
    {
        if (!sql.Contains(TypedRowSourceOpenMySql, StringComparison.Ordinal)) return sql;
        var version = ServerVersionMySql(cmd);
        if (!JsonTableMisreadsScalarsMySql(version) && !MySqlJsonTableUnusable(version)) return sql;
        cmd.CommandText = "SELECT DATABASE()";
        var database = DatabaseUsedMySql(sql[..sql.IndexOf(TypedRowSourceOpenMySql, StringComparison.Ordinal)]) ?? cmd.ExecuteScalar()?.ToString() ?? "";
        var rewritten = RewriteTypedRowSourcesMySql(sql, table => GetColumnInfoMySql(cmd, database, table, excludeAutoIncrement: false), MySqlJsonTableUnusable(version));
        cmd.Parameters.Clear();
        return rewritten;
    }

    /// <summary>
    /// Keeps the indexes on the start of a column out of the lookups of a merge script, on the servers that find no row by one. MySQL
    /// 8.0.11 to 8.0.15 find nothing when a computed text is compared through it, and 8.0.22 is the first patch after them that is
    /// known to be right. The script goes by the indexes of the server it was written on, and its own delivery names the ones to use.
    /// </summary>
    internal static string IgnorePrefixIndexesForTargetMySql(IDbCommand cmd, string sql)
    {
        if (!sql.Contains("@json_data", StringComparison.Ordinal) || !MissesRowsByAPrefixIndexMySql(ServerVersionMySql(cmd))) return sql;
        cmd.CommandText = "SELECT DATABASE()";
        var database = DatabaseUsedMySql(sql) ?? cmd.ExecuteScalar()?.ToString() ?? "";
        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        return LookupMySql.Replace(sql, m =>
        {
            if (!m.Groups["alias"].Success) return m.Value;
            var schema = m.Groups["schema"] is { Success: true, Value: var named } ? Identifier.Unwrap(named, Platform.MySQL) : database;
            var table = m.Groups["table"].Value;
            if (!indexes.TryGetValue($"{schema}.{table}", out var ignored))
                indexes[$"{schema}.{table}"] = ignored = PrefixIndexesMySql(cmd, schema, Identifier.Unwrap(table, Platform.MySQL));
            return ignored.Length == 0 ? m.Value : $"{m.Value} IGNORE INDEX ({ignored})";
        });
    }

    private static string PrefixIndexesMySql(IDbCommand cmd, string database, string table)
    {
        BindIdentifierParameters(cmd, ("@db", database), ("@table", table));
        cmd.CommandText = $"""
SELECT GROUP_CONCAT(DISTINCT CONCAT('`', REPLACE(s.INDEX_NAME, '`', '``'), '`') SEPARATOR ', ')
  FROM INFORMATION_SCHEMA.STATISTICS s
 WHERE {MySqlNameMatch.Folded("s.TABLE_SCHEMA", "@db")}
   AND {MySqlNameMatch.Folded("s.TABLE_NAME", "@table")}
   AND s.SUB_PART IS NOT NULL;
""";
        var indexes = cmd.ExecuteScalar() as string;
        cmd.Parameters.Clear();
        return indexes ?? "";
    }

    private static bool MissesRowsByAPrefixIndexMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
        && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is >= 80000 and < 80022;

    // The text without what its strings hold and without its comments.
    internal static string StatementsMySql(string sql) =>
        CommentOrStringMySql.Replace(sql, m => m.Value[0] is '\'' or '"' ? "''" : m.Value[0] == '`' ? m.Value : " ");

    // A script of the product runs in the server's initial database, and says USE before its statements, in the same batch.
    private static string DatabaseUsedMySql(string sql)
    {
        if (UseStatementMySql.Matches(StatementsMySql(sql)).LastOrDefault() is not { } use) return null;
        return use.Groups["quoted"] is { Success: true } quoted ? quoted.Value.Replace("``", "`") : use.Groups["bare"].Value;
    }

    private const string CommentOrStringPatternMySql =
        @"'(?>([^'\\]+|\\.|'')*)'|""(?>([^""\\]+|\\.|"""")*)""|`(?>([^`]+|``)*)`|/\*.*?\*/|--(?=\s|$)[^\n]*|\#[^\n]*";
    private const RegexOptions CommentOrStringOptionsMySql = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Singleline;

    // A table a merge script looks rows up in, by the names it gives it; what only looks like one is in a string or a comment.
    private static readonly Regex LookupMySql = new(
        $@"((?<schema>`(?>([^`]+|``)*)`)\.)?(?<table>`(?>([^`]+|``)*)`) (?<alias>Target|K)(?=\s)|{CommentOrStringPatternMySql}",
        CommentOrStringOptionsMySql, TimeSpan.FromSeconds(10));

    private static readonly Regex CommentOrStringMySql = new(CommentOrStringPatternMySql, CommentOrStringOptionsMySql, TimeSpan.FromSeconds(10));

    private static readonly Regex UseStatementMySql = new(@"(^|;)\s*USE(\s*`(?<quoted>([^`]|``)+)`|\s+(?<bare>[^\s;`]+))\s*(?=;|$)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10));

    // The clause keeps exactly the columns it declared (by their quoted names), read from the target's catalog.
    // Where JSON_TABLE cannot be used at all (MySqlJsonTableUnusable) the clause is rebuilt as the recursive-CTE shred.
    internal static string RewriteTypedRowSourcesMySql(string sql, Func<string, List<MySqlColumnInfo>> columnsOf, bool jsonTableUnusable = false) =>
        TypedRowSourceMySql.Replace(sql, m =>
        {
            var table = Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value));
            var clause = m.Groups[2].Value;
            // MySQL finds a column in any case, so the target may spell it unlike the script. The script's spelling stays: the
            // rows' keys are in it.
            var columns = new List<MySqlColumnInfo>();
            foreach (var column in columnsOf(table))
            {
                var at = clause.IndexOf(MyQuote(column.Name) + " ", StringComparison.OrdinalIgnoreCase);
                if (at >= 0) columns.Add(column with { HasUtcMark = clause.Contains(MyQuote(UtcMarkMySql(column)) + " ", StringComparison.Ordinal), Name = clause.Substring(at, MyQuote(column.Name).Length)[1..^1].Replace("``", "`") });
            }
            // A table that is not there: the server says so when the script runs, except where JSON_TABLE stores a wrong value.
            if (columns.Count == 0)
                return !jsonTableUnusable ? m.Value : throw new InvalidOperationException(
                    $"The columns of `{table}` are needed to run this script on this MySQL, and no such table was found. A script of the product names its database in a USE statement.");
            return jsonTableUnusable ? BuildJsonRowSourceMySql(columns, 1005) : BuildJsonRowSourceMySql(columns, 800, jsonTableMisreadsScalars: true);
        });

    private static readonly HashSet<string> MySqlNumberTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "tinyint", "smallint", "mediumint", "int", "integer", "bigint", "decimal", "numeric", "float", "double", "bit", "year"
    };

    // One raw JSON value turned back into the scalar a typed JSON_TABLE column gives: a JSON boolean is its number
    // in a number column (as text, 'true' fails the insert), and a YEAR is a number, since the text '0' stores 2000.
    // MariaDB unquotes through SchemaSmith_JsonScalarStr, which keeps 4-byte characters and maps JSON null itself.
    private static string JsonReadScalarMySql(MySqlColumnInfo column, string name, bool isMariaDb)
    {
        var value = $"_ss_jt.{MyQuote(name)}";
        var dataType = column?.DataType;
        if (column?.IsJson == true) return $"{value} AS {MyQuote(name)}";
        var scalar = isMariaDb ? $"SchemaSmith_JsonScalarStr({value})" : $"JSON_UNQUOTE({value})";
        if (dataType != null && MySqlNumberTypes.Contains(dataType))
            scalar = $"IF(JSON_TYPE({value}) = 'BOOLEAN', IF(JSON_UNQUOTE({value}) = 'true', '1', '0'), {scalar})";
        scalar = InColumnTypeMySql(column, scalar);
        if (column?.HasUtcMark == true) scalar = FromUtcMySql(column, scalar);
        return isMariaDb
            ? $"{scalar} AS {MyQuote(name)}"
            : $"IF(JSON_TYPE({value}) = 'NULL', NULL, {scalar}) AS {MyQuote(name)}";
    }

    // The text of a value in its column's type, so it compares as a typed JSON_TABLE column does: as text, a BIGINT key met
    // its neighbour past 2^53, and 1.239 never equalled the 1.24 a DECIMAL(5,2) stores. The precision is the widest there is,
    // which leaves a value the column cannot hold for the table to refuse. FLOAT and DOUBLE stay text, which compares as a
    // double; SameValueMySql allows for a FLOAT's rounding.
    private static string InColumnTypeMySql(MySqlColumnInfo column, string scalar)
    {
        if (column is not { DataType: { } dataType }) return scalar;
        var fraction = column.DatetimePrecision is > 0 ? $"({column.DatetimePrecision})" : "";
        return dataType.ToLowerInvariant() switch
        {
            "tinyint" or "smallint" or "mediumint" or "int" or "integer" or "bigint" => $"CAST({scalar} AS DECIMAL(65,0))",
            "decimal" or "numeric" => $"CAST({scalar} AS DECIMAL(65,{column.NumericScale ?? 0}))",
            "year" => $"CAST({scalar} AS SIGNED)",
            "date" => $"CAST({scalar} AS DATE)",
            "datetime" or "timestamp" => $"CAST({scalar} AS DATETIME{fraction})",
            "time" => $"CAST({scalar} AS TIME{fraction})",
            _ => scalar
        };
    }

    private static List<string> JsonValueNamesMySql(List<MySqlColumnInfo> columns) =>
        columns.SelectMany(c => IsGeometryTypeMySql(c.DataType) ? new[] { c.Name, c.Name + ".STSrid" } : c.HasUtcMark ? [c.Name, UtcMarkMySql(c)] : [c.Name]).ToList();

    private static string JsonReadScalarsMySql(List<MySqlColumnInfo> columns, List<string> names, bool isMariaDb) =>
        string.Join(",\n      ", names.Select(n => JsonReadScalarMySql(columns.FirstOrDefault(c => c.Name == n), n, isMariaDb)));

    // One row per element of the payload, in its order. Each step doubles the rows, so a million need 20 steps: a server may
    // end a recursion after 1,000 (max_recursive_iterations, cte_max_recursion_depth), and MariaDB does it without an error.
    internal const string RowSequenceMySql =
        "WITH RECURSIVE _ss_row AS (SELECT 1 n UNION ALL SELECT n * 2 + b FROM _ss_row JOIN (SELECT 0 b UNION ALL SELECT 1) _ss_bit " +
        "WHERE n * 2 + b <= JSON_LENGTH(@json_data)), _ss_seq AS (SELECT n - 1 i FROM _ss_row ORDER BY n LIMIT 18446744073709551615)";

    // As scripts written up to 2026.12.0 have it: one step per row.
    internal const string OneStepRowSequenceMySql =
        "WITH RECURSIVE _ss_seq AS (SELECT 0 i UNION ALL SELECT i + 1 FROM _ss_seq WHERE i + 1 < JSON_LENGTH(@json_data))";

    internal static string ReplaceOneStepRowSequenceMySql(string sql) => sql.Replace(OneStepRowSequenceMySql, RowSequenceMySql, StringComparison.Ordinal);

    internal static string BuildJsonRowSourceMySql(List<MySqlColumnInfo> columns, int versionNum)
        => BuildJsonRowSourceMySql(columns, versionNum, jsonTableMisreadsScalars: false);

    internal static string BuildJsonRowSourceMySql(List<MySqlColumnInfo> columns, int versionNum, bool jsonTableMisreadsScalars)
    {
        var isMariaDb = IsMariaDbVersionNum(versionNum);
        var hasJsonTable = MySqlFamilyHasJsonTable(versionNum);
        // The LIMIT makes the rows a table of their own. Without it each comparison takes its value out of the JSON again.
        const string once = "LIMIT 18446744073709551615";
        if (hasJsonTable && jsonTableMisreadsScalars)
        {
            var names = JsonValueNamesMySql(columns);
            var jsonColumns = string.Join(",\n        ", names.Select(n => $"{MyQuote(n)} JSON PATH '$.{MyJsonPathMember(n)}'"));
            return "(\n    SELECT\n      " + JsonReadScalarsMySql(columns, names, isMariaDb: false) +
                   "\n    FROM JSON_TABLE(\n      @json_data,\n      '$[*]' COLUMNS (\n        " +
                   jsonColumns + $"\n      )\n    ) AS _ss_jt\n    {once}\n  ) AS jt";
        }
        if (hasJsonTable)
        {
            var typed = "JSON_TABLE(\n    @json_data,\n    '$[*]' COLUMNS (\n      " + BuildJsonTableColumnsMySql(columns, withTextTwins: isMariaDb) + "\n    )\n  ) AS ";
            return columns.Exists(c => c.HasUtcMark)
                ? $"(\n  SELECT {string.Join(", ", columns.SelectMany(c => TypedValuesMySql(c, withTextTwins: isMariaDb)))}\n  FROM {typed}_ss_jt\n  {once}\n  ) AS jt"
                : typed + "jt";
        }

        if (!isMariaDb)
            throw new NotSupportedException(
                $"Automatic data delivery requires JSON_TABLE (MySQL 8.0+); it is unavailable on MySQL {versionNum / 100}.{versionNum % 100}. " +
                "Deliver data on this target with manual data scripts.");

        // MariaDB 10.2-10.5: recursive-CTE shred (cap-free) of the raw JSON values, read into scalars by the outer
        // SELECT. The WHERE bounds the sequence to the array length so an empty payload yields zero rows (JSON_TABLE
        // parity). Geometry yields TWO values, the WKT and its `<col>.STSrid` companion, just as JSON_TABLE does.
        var cteNames = JsonValueNamesMySql(columns);
        var extractions = string.Join(",\n        ", cteNames.Select(n =>
            $"JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].{MyJsonPathMember(n)}')) AS {MyQuote(n)}"));
        return "(\n    SELECT\n      " + JsonReadScalarsMySql(columns, cteNames, isMariaDb: true) + $",\n      _ss_jt.{ChunkRow}\n    FROM (\n" +
               "      " + RowSequenceMySql + "\n" +
               $"      SELECT\n        _ss_seq.i AS {ChunkRow},\n        " + extractions + "\n" +
               "      FROM _ss_seq WHERE _ss_seq.i < JSON_LENGTH(@json_data)\n" +
               $"    ) AS _ss_jt\n    {once}\n  ) AS jt";
    }

    // The columns BuildJsonTableColumnsMySql declares, with a marked time taken from UTC to the session's zone.
    private static IEnumerable<string> TypedValuesMySql(MySqlColumnInfo c, bool withTextTwins)
    {
        string Value(string name) => c.HasUtcMark ? $"{FromUtcMySql(c, $"_ss_jt.{MyQuote(name)}")} AS {MyQuote(name)}" : $"_ss_jt.{MyQuote(name)}";
        yield return Value(c.Name);
        if (withTextTwins && HasTextTwinMySql(c)) yield return Value(TextTwinMySql(c));
        if (IsGeometryTypeMySql(c.DataType)) yield return Value(c.Name + ".STSrid");
    }

    private static string BuildJsonTableColumnsMySql(List<MySqlColumnInfo> columns, bool withTextTwins = false)
    {
        var definitions = new List<string>();
        foreach (var col in columns)
        {
            var mysqlType = GetMySqlTypeForJsonTable(col);
            var jsonPath = $"$.{MyJsonPathMember(col.Name)}";
            // ERROR ON ERROR: without it a value the type cannot hold arrives as NULL (MySQL), and an object or array in a
            // plain column does on both engines. A decimal or a time with more places than the column is still rounded.
            var refuse = col.IsJson ? "" : " NULL ON EMPTY ERROR ON ERROR";
            definitions.Add($"{MyQuote(col.Name)} {WithJsonTableCharset(mysqlType)} PATH '{jsonPath}'{refuse}");
            if (withTextTwins && HasTextTwinMySql(col))
                definitions.Add($"{MyQuote(TextTwinMySql(col))} {WithJsonTableCharset("LONGTEXT")} PATH '{jsonPath}'{refuse}");
            if (col.HasUtcMark) definitions.Add($"{MyQuote(UtcMarkMySql(col))} INT PATH '$.{MyJsonPathMember(UtcMarkMySql(col))}'");
            // Geometry carries a "<col>.STSrid" companion beside its WKT; declare it so the SELECT can
            // rebuild the value in its own reference system. Absent in pre-companion packages -> NULL.
            if (IsGeometryTypeMySql(col.DataType))
                definitions.Add($"{MyQuote(col.Name + ".STSrid")} INT PATH '$.{MyJsonPathMember(col.Name + ".STSrid")}'");
        }
        return string.Join(",\n    ", definitions);
    }

    // A JSON_TABLE text column with no charset is utf8mb4 on MySQL and on MariaDB up to 11.4.12, but takes the
    // database's default from 11.4.13 (and on 11.8, 12.3, 13): in a latin1 database a 4-byte character arrived as '?'.
    private static string WithJsonTableCharset(string jsonTableType) =>
        jsonTableType == "LONGTEXT"
            ? jsonTableType + " CHARACTER SET utf8mb4"
            : jsonTableType;

    private static string GetMySqlTypeForJsonTable(MySqlColumnInfo col)
    {
        // JSON columns must be read as JSON in JSON_TABLE so nested objects/arrays survive extraction;
        // reading them as TEXT yields NULL for non-scalar values. MariaDB reports the column as longtext
        // (JSON alias) but accepts JSON as a JSON_TABLE column type, so key on IsJson, not the raw type.
        if (col.IsJson) return "JSON";

        var dataType = col.DataType.ToLowerInvariant();

        return dataType switch
        {
            // UNSIGNED from COLUMN_TYPE: read as signed, a value past the signed range arrived NULL, silently.
            "tinyint" or "smallint" or "mediumint" or "int" or "integer" or "bigint"
                => dataType.ToUpperInvariant() + (col.ColumnType.Contains("unsigned", StringComparison.OrdinalIgnoreCase) ? " UNSIGNED" : ""),
            "decimal" or "numeric" => col.NumericPrecision.HasValue && col.NumericScale.HasValue
                ? $"DECIMAL({col.NumericPrecision},{col.NumericScale})"
                : "DECIMAL(65,30)",
            "float" => "FLOAT",
            "double" => "DOUBLE",
            // Extraction writes a BIT as its unsigned number; read through BIT(n), MariaDB stored the digits' characters.
            "bit" => "BIGINT UNSIGNED",
            "date" => "DATE",
            "datetime" => col.DatetimePrecision.HasValue && col.DatetimePrecision > 0
                ? $"DATETIME({col.DatetimePrecision})"
                : "DATETIME",
            "timestamp" => col.DatetimePrecision.HasValue && col.DatetimePrecision > 0
                ? $"TIMESTAMP({col.DatetimePrecision})"
                : "TIMESTAMP",
            "time" => col.DatetimePrecision.HasValue && col.DatetimePrecision > 0
                ? $"TIME({col.DatetimePrecision})"
                : "TIME",
            // Read as a number: MariaDB's JSON_TABLE YEAR column turned 0 into 2000; the number 0 stores as 0000.
            "year" => "SMALLINT",
            // Read whole, not at the column's length, which would cut a longer value before the table could refuse it.
            "char" or "varchar" => "LONGTEXT",
            // LONGTEXT, not TEXT: TEXT holds 64 KB, and a longer value (base64 for a blob) arrived NULL or truncated.
            "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "vector"
                => "LONGTEXT",
            "tinytext" or "text" or "mediumtext" or "longtext" => "LONGTEXT",
            // MySQL accepts the raw enum(...)/set(...) type here, MariaDB does not; the text converts on INSERT.
            "enum" or "set" => "LONGTEXT",
            "json" => "JSON",
            "geometry" or "point" or "linestring" or "polygon" or "multipoint"
                or "multilinestring" or "multipolygon" or "geometrycollection" or "geomcollection" => "LONGTEXT",
            _ => "LONGTEXT"
        };
    }

    // MySQL 8 reports a geometry collection as 'geomcollection'; missing it, the column arrived NULL.
    public static bool IsGeometryTypeMySql(string dataType) => dataType.ToLowerInvariant() switch
    {
        "geometry" or "point" or "linestring" or "polygon" or "multipoint"
            or "multilinestring" or "multipolygon" or "geometrycollection" or "geomcollection" => true,
        _ => false
    };

    // A vector (MySQL 9, MariaDB 11.7) is delivered as its base64 bytes: the engines' text form keeps six significant digits.
    internal static bool IsBinaryTypeMySql(string dataType) => dataType.ToLowerInvariant() switch
    {
        "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "vector" => true,
        _ => false
    };

    private static string BuildSelectExpressionsMySql(List<MySqlColumnInfo> columns)
    {
        return string.Join(", ", columns.Select(BuildSingleSelectExpressionMySql));
    }

    internal static string BuildSingleSelectExpressionMySql(MySqlColumnInfo c) => BuildSingleSelectExpressionMySql(c, "");

    private static string BuildSingleSelectExpressionMySql(MySqlColumnInfo c, string qualifier)
    {
        if (IsGeometryTypeMySql(c.DataType)) return $"ST_GeomFromText({qualifier}{MyQuote(c.Name)}, COALESCE({qualifier}{MyQuote(c.Name + ".STSrid")}, 0))";
        if (IsBinaryTypeMySql(c.DataType)) return $"FROM_BASE64({qualifier}{MyQuote(c.Name)})";
        // BIT is delivered as its number; read as text (the shred below MariaDB 10.6), '165' would be stored as
        // its character codes.
        if (c.DataType.Equals("bit", StringComparison.OrdinalIgnoreCase)) return $"CAST({qualifier}{MyQuote(c.Name)} AS UNSIGNED)";
        // A JSON null in a nullable JSON column is SQL NULL, as current MySQL's JSON_TABLE gives it. MySQL 8.0.11-8.0.20 and
        // MariaDB yield the JSON value null from every row source, which was stored as the document null. A NOT NULL column
        // keeps the document null, which is the only value it can take for it.
        if (c.IsJson && c.IsNullable) return $"IF(JSON_TYPE({qualifier}{MyQuote(c.Name)}) = 'NULL', NULL, {qualifier}{MyQuote(c.Name)})";
        return $"{qualifier}{MyQuote(c.Name)}";
    }

    private static List<string> ParseKeyColumnsMySql(string keyColumns)
    {
        if (string.IsNullOrWhiteSpace(keyColumns))
            return new List<string>();

        return Identifier.SplitDelimitedList(keyColumns, Platform.MySQL)
            .Select(c => Identifier.Unwrap(c.Trim().TrimStart('*').Trim(), Platform.MySQL))
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();
    }

    internal record MySqlColumnInfo
    {
        public string Name { get; init; } = "";
        public string DataType { get; init; } = "";
        public long? CharMaxLength { get; init; }
        public long? NumericPrecision { get; init; }
        public long? NumericScale { get; init; }
        public int? DatetimePrecision { get; init; }
        public string ColumnType { get; init; } = "";
        public bool IsAutoIncrement { get; init; }
        public bool IsNullable { get; init; } = true;
        public string CharacterSet { get; init; }
        public string Collation { get; init; }
        public int Ordinal { get; init; }
        /// <summary>The data marks a value of this TIMESTAMP as written in UTC (TimesInUtcMySql).</summary>
        public bool HasUtcMark { get; init; }

        // JSON on MySQL is a native DATA_TYPE ('json'); on MariaDB it is a LONGTEXT alias detected via
        // its auto-created json_valid(<col>) CHECK constraint. Either way the column gets JSON-aware
        // merge treatment (JSON_TABLE read + order-tolerant upsert comparison).
        public bool IsJson { get; init; }
    }

    #endregion

    /// <summary>
    /// The names in a delivery's declared column list (<c>DataDelivery.Columns</c>): comma-separated, a name that holds a
    /// comma written in the platform's delimiters.
    /// </summary>
    public static List<string> DeclaredColumnNames(string declaredColumns, Platform platform) =>
        Identifier.SplitDelimitedList(declaredColumns, platform)
            .Select(c => Identifier.Unwrap(c, platform) is var name && name != c ? name : c.Trim('[', ']', '"', '`'))
            .Where(c => c.Length > 0)
            .ToList();
}
