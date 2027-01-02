// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// The data in a merge script DataTongs wrote. The script's SQL reads each key exactly, so a key respelled by hand in another
/// case was read as no value and its column was set to NULL. A comment before the data names the columns, and SchemaQuench
/// compares the keys with them before the script's first statement: MySQL has no statement that stops a script by name.
/// The scripts of releases before that comment are known by the way they declare the data and read it; their data has to be
/// a list of rows too, and their keys are not compared, since the script does not say what its columns are.
/// </summary>
internal static class GeneratedScriptContent
{
    private sealed record Mark(string File, string[] Columns, string[] OtherKeys);

    private const string MarkComment = @"/\*ss-content-keys:(?<mark>[A-Za-z0-9+/=]+)\*/\s*N?'";
    private static readonly Regex MarkedLiteral = Pattern(MarkComment);
    private static readonly Regex Token = Pattern(@"\{\{[^{}]+\}\}");

    // For each engine, how a released script declares its data, and the row source that shows DataTongs wrote it.
    private static readonly Dictionary<Platform, (Regex Data, Regex RowSource)> Released = new()
    {
        [Platform.SqlServer] = (Pattern(MarkComment + @"|DECLARE @v_json NVARCHAR\(MAX\) = N?'|DECLARE @v_xml XML = (CONVERT\(XML, )?N?'"),
            Pattern(@"(?:OPENJSON\(@v_json\)\s+WITH\s*\(|@v_xml\.nodes\('/rows/row'\))[\s\S]*?\) AS Source\b")),
        [Platform.PostgreSQL] = (Pattern(MarkComment + @"|\bv_json JSON = '|\bv_xml XML = XMLPARSE\(DOCUMENT '|xmltable\('/rows/row' PASSING XMLPARSE\(DOCUMENT '|my_tables\(arr\) AS \(VALUES\('"),
            Pattern(@"my_tables\(arr\) AS \(VALUES\(v_json::JSON\)\)|xmltable\('/rows/row' PASSING (XMLPARSE\(DOCUMENT '|v_xml\b)")),
        [Platform.MySQL] = (Pattern(MarkComment + "|SET @json_data = '"),
            Pattern(@"JSON_TABLE\(\s*@json_data,\s*'\$\[\*\]'|JSON_EXTRACT\(@json_data, CONCAT\('\$\[', _ss_seq\.i")),
    };

    // The line DataTongs writes for each column it leaves out. SQL Server fills a rowversion column itself.
    private static readonly Regex SkippedColumn = Pattern(@"^-- Column (\[(?<name>.+)\]|""(?<name>.+)"") skipped: (?!rowversion |timestamp )(?<type>\S+) is not supported for data delivery", RegexOptions.Multiline);

    // Where the row source decodes a Base64 value, in every release's spelling.
    private static readonly Regex DecodedColumn = Pattern(
        @"\[(?<name>([^\]]|\]\])+)\] (VARBINARY|BINARY|varbinary|binary)\(|xs:base64Binary\(\(c\[@n=""(?<name>[^""]+)""\]" +
        @"|decode\((elem ->> '(?<name>([^']|'')+)'|""\w+""\.""(?<name>([^""]|"""")+)""), 'base64'\)" +
        @"|FROM_BASE64\([^`()]*`(?<name>([^`]|``)+)`\)");

    // The keys a JSON_TABLE reads. Scripts before 2026.12.0 have no mark that lets a deploy rewrite it.
    private static readonly Regex JsonTablePath = Pattern(@"\bPATH '\$\.(?<key>([^'\\]|''|\\.)+)'");

    /// <summary>What a script without a path is called in a refusal.</summary>
    internal const string UnnamedScript = "The script";

    private static Regex Pattern(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(10));

    /// <summary>The comment to write before the data's literal; none for a script SchemaQuench builds and runs itself.</summary>
    /// <param name="contentFileToken">The file the data is read from when the script runs.</param>
    /// <param name="keys">The keys DataTongs wrote. One that names no delivered column (a computed one) is not a misspelling of another.</param>
    internal static string MarkFor(string contentFileToken, bool tokenized, IReadOnlyCollection<string> columns, IEnumerable<string> keys)
    {
        if (contentFileToken == null) return "";
        var mark = new Mark(tokenized ? contentFileToken : null, columns.ToArray(), (keys ?? []).Except(columns, StringComparer.Ordinal).ToArray());
        return $"/*ss-content-keys:{Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(mark, JsonText.Settings())))}*/";
    }

    /// <summary>Refuses a script whose data is not a list of rows, or has a key that differs from a column only in case.</summary>
    /// <exception cref="DataException">Names the file that holds the data and what is wrong with it.</exception>
    /// <param name="preview">A preview resolves no query token, so data that holds one is left to the deploy.</param>
    /// <param name="misreadingMySql">The version of a MySQL server whose JSON_TABLE misreads a null, for a script that is sent as written; null otherwise.</param>
    /// <param name="command">A command in the target database, to read the table a script fills; without one its rows are not held to the table's key.</param>
    /// <param name="declaredTable">The table the run would create, by its schema (null for the session's) and name; null when the package has none.</param>
    /// <param name="queryTokens">The names of the tokens a query gives their value in a deploy; null when they are not known, and then any token counts as one.</param>
    /// <returns>What to warn of, one text each.</returns>
    internal static IReadOnlyList<string> RefuseUndeliverable(Platform platform, string scriptPath, IReadOnlyCollection<string> batches, bool preview = false, string misreadingMySql = null, IDbCommand command = null,
        Func<string, string, Table> declaredTable = null, IReadOnlyCollection<string> queryTokens = null)
    {
        var (data, rowSource) = Released[platform.GetBasePlatform()];
        if (!batches.Any(b => rowSource.IsMatch(b))) data = MarkedLiteral;
        var literals = new List<(string Content, Mark Mark, int At)>();
        var statements = new StringBuilder();
        foreach (var batch in batches)
        {
            // From the end of one literal to the next: a row's own text can hold the text of such a script.
            var from = 0;
            while (data.Match(batch, from) is { Success: true } match)
            {
                statements.Append(batch, from, match.Index - from).Append('\n');
                (var content, from) = Literal(batch, match.Index + match.Length, platform.GetBasePlatform() == Platform.MySQL);
                literals.Add((content, match.Groups["mark"] is { Success: true, Value: var written }
                    ? JsonConvert.DeserializeObject<Mark>(Encoding.UTF8.GetString(Convert.FromBase64String(written)), JsonText.Settings())
                    : null, statements.Length));
            }
            statements.Append(batch, from, batch.Length - from).Append('\n');
        }
        if (literals.Count == 0) return [];
        var types = TypesRead(platform, statements.ToString());
        var keysRead = misreadingMySql == null ? null : JsonTablePath.Matches(statements.ToString()).Select(m => KeyOf(m.Groups["key"].Value)).ToHashSet(StringComparer.Ordinal);
        var warnings = new List<string>();
        var filled = new List<(string Source, string Schema, string Table, RowNeeds Needs, string Content, bool IsXml, string Statements)>();
        foreach (var (content, mark, at) in literals.Where(l => !preview || !HoldsAQueryToken(l.Content, queryTokens)))
        {
            var file = mark is { File: { } named } ? named : Path.GetFileName(scriptPath);
            var isXml = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<');
            var inScript = mark?.File == null;
            var source = !inScript ? file : file == UnnamedScript ? "The data in the script" : $"The data in {file}";
            if ((DeliveredContent.ShapeProblem(content, isXml, inScript) ?? DeliveredContent.ValueProblem(content, isXml, types, inScript)) is { } problem)
                throw new DataException($"{source} {problem} No row was changed.");
            if (keysRead != null && !isXml && DeliveredContent.NullProblem(content, keysRead) is { } misread)
                throw new DataException($"{source} {misread}, and the script reads it with JSON_TABLE, which on MySQL {misreadingMySql} does not read a Json null as NULL: " +
                                        "a text column would get the text 'null' (MySQL fixed it in 8.0.21). No row was changed. Generate the script again with this release's DataTongs.");
            if (mark is { } known) ContentKeys.RefuseMisspelled(content, isXml, known.Columns, known.OtherKeys, file);

            var next = literals.Where(l => l.At > at).Select(l => l.At).DefaultIfEmpty(statements.Length).Min();
            var ownStatements = statements.ToString(at, next - at);
            var (schema, table) = FilledTable(platform, ownStatements);
            var needs = table == null ? RowNeeds.None() : RowNeeds.OnServer(platform, command, schema, table, () => MatchedColumns(platform, command, schema, table, ownStatements));
            // Whether a key can be NULL is known from the server, or from the table's file when the run has yet to create it.
            var knowsTheKey = needs.Exists || needs.NotNull.Count > 0;
            if (preview && command != null && table != null && !needs.Exists)
            {
                var compared = MatchedInScript(platform, ownStatements);
                var declared = declaredTable?.Invoke(schema, table) is { } created
                    ? DeclaredRowNeeds.Of(platform, created, compared.Count == 0 ? null : string.Join(",", compared.Select(c => RowNeeds.Quoted(platform, c))), isXml ? null : MergeScriptHelper.GetJsonDataKeys(content)) : null;
                var notChecked = $"{source} is not checked for rows without their key: it fills {RowNeeds.Quoted(platform, table)}, which is not in the database yet, and no table file here says for certain " +
                                 "which columns its rows are matched by. The deploy checks it.";
                if (declared == null && !warnings.Contains(notChecked)) warnings.Add(notChecked);
                needs = declared ?? needs;
                knowsTheKey |= declared != null;
            }
            if (needs.Exists && MatchColumnTypes.Problem(platform, MatchedInScript(platform, ownStatements), MatchColumnTypes.OnServer(platform, command, schema, table)) is { } unmatchable)
                throw new DataException($"{source} is not delivered: {unmatchable} No row was changed.");
            var (offset, leftOut) = LostOffsets.InScript(platform, command, schema, table, preview ? declaredTable?.Invoke(schema, table)?.Columns : null, ownStatements, content, isXml);
            if (offset != null) throw new DataException($"{source} {offset} No row was changed.");
            if (leftOut != null) warnings.Add($"{source} {leftOut}");
            if (DeliveredContent.RowProblem(content, isXml, platform, needs, inScript) is { } keyless)
                throw new DataException($"{source} {keyless} No row was changed.");
            // A row that has to have its key is the check above. A key the table cannot be asked about is left to the server.
            if (knowsTheKey &&
                DeliveredContent.NullKeyProblem(content, isXml, MatchedByEquals(platform, ownStatements).Except(needs.NotNull, StringComparer.OrdinalIgnoreCase)) is { } unmatched)
                throw new DataException($"{source} {unmatched} No row was changed. Generate the script again with this release's DataTongs.");
            if (needs.Exists && LostCharacters.Problem(platform, command, schema, table, content, isXml, mark?.Columns,
                    [.. MatchedColumns(platform, command, schema, table, ownStatements).Union(NullSafeInReleasedScript(platform, ownStatements), StringComparer.OrdinalIgnoreCase)], UpdatesRows.IsMatch(ownStatements) || FindsByUniqueIndex.IsMatch(ownStatements)) is { } lost)
            {
                // The run can still change the column.
                if (!preview) throw new DataException($"{source} {lost} No row was changed.");
                warnings.Add(MergeScriptHelper.TheDeployWouldFail($"{source} {lost} (Compared with the column as it is now.)"));
            }
            if (needs.Exists && table != null) filled.Add((source, schema, table, needs, content, isXml, ownStatements));
            if (DeletesRows.IsMatch(ownStatements) && needs.EmptyRowsWarning(platform, command, schema, table, content, isXml) is { } emptied && !warnings.Contains($"{source} {emptied}"))
                warnings.Add($"{source} {emptied}");
            if (platform.GetBasePlatform() == Platform.MySQL && ServerFindsTheRow.IsMatch(ownStatements) &&
                (needs.Exists ? UniqueKeysMySql(command, schema, table) : declaredTable?.Invoke(schema, table) is { } made ? DeclaredUniqueKeys(platform, made) : null) is { } unique)
            {
                var delivered = (isXml ? MergeScriptHelper.GetXmlDataKeys(content) : MergeScriptHelper.GetJsonDataKeys(content)) ?? [];
                var addsAgain = $"{source} is delivered by a script that DataTongs 2026.12.0 or earlier wrote. It finds a row of {RowNeeds.Quoted(platform, table)} only by a primary key or a unique index, and the table has none on the " +
                                "columns the data holds: a row that is there can be added again beside the old one. Generate the script again with this release's DataTongs, or give the match columns a unique index.";
                if (!unique.Any(k => k.All(c => delivered.Contains(c, StringComparer.OrdinalIgnoreCase))) && !warnings.Contains(addsAgain)) warnings.Add(addsAgain);
            }
        }
        // A script can hold a table's rows in parts. Which rows it writes and deletes is decided by the keys of all of them.
        foreach (var parts in filled.GroupBy(f => (f.Source, f.Schema, f.Table, f.IsXml)))
        {
            var ownStatements = string.Concat(parts.Select(p => p.Statements));
            var (updates, deletes) = (UpdatesRows.IsMatch(ownStatements), DeletesRows.IsMatch(ownStatements));
            var columns = MatchedInScript(platform, ownStatements).Union(NullSafeInReleasedScript(platform, ownStatements), StringComparer.OrdinalIgnoreCase).ToList();
            if (!(updates || deletes) || columns.Count == 0) continue;
            var needs = parts.First().Needs;
            var contents = parts.Select(p => p.Content).ToList();
            var withDescendents = !ownStatements.Contains(" ONLY ", StringComparison.Ordinal);
            var held = needs.KeysOfSeveralRows(platform, command, parts.Key.Schema, parts.Key.Table, columns, withDescendents);
            if (updates && DeliveredContent.NamesSeveralRows(contents, parts.Key.IsXml, columns, held))
            {
                var dataKeys = contents.SelectMany(c => (parts.Key.IsXml ? MergeScriptHelper.GetXmlDataKeys(c) : MergeScriptHelper.GetJsonDataKeys(c)) ?? []).ToHashSet(StringComparer.Ordinal);
                var updated = MergeScriptHelper.GetUpdatedColumns(platform, command, SchemaOf(platform, command, parts.Key.Schema), parts.Key.Table, columns, dataKeys);
                var different = needs.KeysOfSeveralRows(platform, command, parts.Key.Schema, parts.Key.Table, columns, withDescendents, updated);
                // Where MySQL finds the row by a unique index, only a NULL there leads to several rows.
                if (FindsByUniqueIndex.IsMatch(ownStatements)) different = [.. different.Where(h => h.Key.Any(k => k is null or DBNull))];
                if (DeliveredContent.OneRowForSeveral(contents, parts.Key.IsXml, columns, different) is { } several)
                {
                    if (!preview) throw new DataException($"{parts.Key.Source} {several.Problem} No row was changed.");
                    warnings.Add(MergeScriptHelper.TheDeployWouldFail($"{parts.Key.Source} {several.Problem}"));
                    held = DeliveredContent.WithoutKeys(held, several.Keys);
                }
            }
            if (deletes && DeliveredContent.MoreRowsThanTheFile(contents, parts.Key.IsXml, columns, held, script: true) is { } kept)
                warnings.Add($"{parts.Key.Source} {kept}");
        }
        return warnings;
    }

    internal static bool Updates(string statements) => UpdatesRows.IsMatch(statements);

    /// <summary>A batch of a merge script with the zone taken off a value in UTC where the server would refuse the value for it: on MySQL and MariaDB in strict mode, and for a DATETIME on SQL Server.</summary>
    internal static string WithoutUtc(IDbCommand command, Platform platform, string batch)
    {
        var engine = platform.GetBasePlatform();
        if (engine == Platform.PostgreSQL || !LostOffsets.CanBeInUtc(batch)) return batch;
        var literal = Released[engine] is var (data, rowSource) && rowSource.IsMatch(batch) ? data : MarkedLiteral;
        var statements = new StringBuilder();
        var found = new List<(int From, int End, string Content)>();
        var from = 0;
        while (literal.Match(batch, from) is { Success: true } match)
        {
            statements.Append(batch, from, match.Index - from).Append('\n');
            (var content, from) = Literal(batch, match.Index + match.Length, engine == Platform.MySQL);
            found.Add((match.Index + match.Length, from, content));
        }
        statements.Append(batch, from, batch.Length - from);
        if (!found.Exists(f => LostOffsets.CanBeInUtc(f.Content))) return batch;
        var (schema, table) = FilledTable(platform, statements.ToString());
        var written = new StringBuilder(batch.Length);
        from = 0;
        foreach (var (start, end, content) in found)
        {
            var kept = LostOffsets.WithoutUtcInScript(platform, command, schema, table, statements.ToString(), content, content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<'));
            if (kept == content) continue;
            written.Append(batch, from, start - from).Append(engine == Platform.MySQL ? MergeScriptHelper.EscapeMySqlPayload(kept) : kept.Replace("'", "''")).Append('\'');
            from = end;
        }
        return written.Append(batch, from, batch.Length - from).ToString();
    }

    // How DataTongs 2026.12.0 and earlier left it to MySQL and MariaDB to find a row that is there. Later scripts compare the match columns.
    private static readonly Regex ServerFindsTheRow = Pattern(@"\bINSERT IGNORE INTO (?!`_ss_)|^\s*ON DUPLICATE KEY UPDATE\b", RegexOptions.Multiline);

    private static List<List<string>> UniqueKeysMySql(IDbCommand command, string schema, string table)
    {
        MergeScriptHelper.BindIdentifierParameters(command, ("@db", schema ?? ""), ("@table", table));
        command.CommandText = $"""
SELECT s.INDEX_NAME, COALESCE(s.COLUMN_NAME, '') FROM INFORMATION_SCHEMA.STATISTICS s
 WHERE s.NON_UNIQUE = 0 AND {MySqlNameMatch.Folded("s.TABLE_SCHEMA", "COALESCE(NULLIF(@db, ''), DATABASE())")} AND {MySqlNameMatch.Folded("s.TABLE_NAME", "@table")}
""";
        var columns = new List<(string Index, string Column)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1)));
        command.Parameters.Clear();
        return [.. columns.GroupBy(c => c.Index, StringComparer.OrdinalIgnoreCase).Select(g => g.Select(c => c.Column).ToList())];
    }

    // A column can carry a length or a direction: `name`(10) DESC.
    private static List<List<string>> DeclaredUniqueKeys(Platform platform, Table table) =>
        [.. table.Indexes.Where(i => i.PrimaryKey || i.Unique || i.UniqueConstraint)
            .Select(i => RowNeeds.Columns(IndexColumnExtras.Replace(i.IndexColumns ?? "", ""), platform))];

    private static readonly Regex IndexColumnExtras = Pattern(@"\s*\(\s*\d+\s*\)|\s+(ASC|DESC)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool HoldsAQueryToken(string text, IReadOnlyCollection<string> queryTokens) =>
        queryTokens == null ? Token.IsMatch(text) : queryTokens.Any(t => text.Contains($"{{{{{t}}}}}", StringComparison.OrdinalIgnoreCase));

    // A batch whose data a preview can read, for a table that is in the database.
    internal static bool FillsATableThatIsThere(Platform platform, IDbCommand command, string batch, IReadOnlyCollection<string> queryTokens) =>
        MergeScriptHelper.RowCheckOf(platform, batch) is { } check && !HoldsAQueryToken(check, queryTokens) && FilledTable(platform, batch) is { Table: { } table } filled &&
        RowNeeds.OnServer(platform, command, filled.Schema, table, () => []).Exists;

    internal static bool RepeatsAKey(Platform platform, string batch)
    {
        // A script for a server without a JSON_TABLE it can use holds its rows in several parts.
        var parts = new List<string>();
        for (var from = 0; MarkedLiteral.Match(batch, from) is { Success: true } match;)
        {
            (var part, from) = Literal(batch, match.Index + match.Length, platform.GetBasePlatform() == Platform.MySQL);
            parts.Add(part);
        }
        if (parts.Count == 0) return false;
        var content = parts.Count == 1 ? parts[0] : MergeScriptHelper.JsonArrayOf(parts.SelectMany(MergeScriptHelper.SplitJsonArrayRows));
        return DeliveredContent.RepeatsAKey(content, content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<'), MatchedInScript(platform, batch));
    }

    private static readonly Regex DeletesRows = Pattern(@"\bDELETE (Target )?FROM |\bWHEN NOT MATCHED BY SOURCE\b[^\r\n]* THEN");

    // In every release's spelling: a MERGE that updates, or an UPDATE of the table.
    private static readonly Regex UpdatesRows = Pattern(@"\bWHEN MATCHED\b|\bUPDATE Target SET\b|\bUPDATE (ONLY )?(""([^""]|"""")+""\.)?""([^""]|"""")+"" AS ""Target""|\bSET Target\.`");
    private static readonly Regex FindsByUniqueIndex = Pattern(@"\bON DUPLICATE KEY UPDATE\b");

    // The statement that writes the rows, and the comparison that finds a row by a column, in every release's spelling.
    private static readonly Dictionary<Platform, (Regex Table, Regex Match)> Target = new()
    {
        [Platform.SqlServer] = (FilledBy(@"\[(?<~>([^\]]|\]\])+)\]"), Pattern(@"\bSource\.\[(?<name>([^\]]|\]\])+)\]( AS \w+\))? = Target\.\[")),
        [Platform.PostgreSQL] = (FilledBy(@"""(?<~>([^""]|"""")+)"""), Pattern(@"""(Delete)?Source""\.""(?<name>([^""]|"""")+)""\]? = (ARRAY\[)?""Target""\.""")),
        [Platform.MySQL] = (FilledBy("`(?<~>([^`]|``)+)`"), Pattern(@"\b(WHERE|AND|ON)\s+\(?(CONVERT\(|IFNULL\()?Target\.`(?<name>([^`]|``)+)`[^`=<>\r\n]* = (CONVERT\()?(jt|K)\.`")),
    };

    private static Regex FilledBy(string name) =>
        Pattern($@"\b(MERGE INTO|INSERT INTO|INSERT IGNORE INTO|DELETE (Target )?FROM) (ONLY )?(?!`_ss_)({name.Replace("~", "schema")}\.)?{name.Replace("~", "table")}");

    private static (string Schema, string Table) FilledTable(Platform platform, string statements)
    {
        var filled = Target[platform.GetBasePlatform()].Table.Match(statements);
        return filled.Success ? (Unescaped(platform, filled.Groups["schema"].Value), Unescaped(platform, filled.Groups["table"].Value)) : (null, null);
    }

    /// <summary>The tables a merge script for MySQL fills, quoted. What its strings hold is not looked at.</summary>
    internal static List<string> FilledTablesMySql(string script) =>
        [.. Target[Platform.MySQL].Table.Matches(MergeScriptHelper.StatementsMySql(script))
            .Select(m => string.Join(".", new[] { m.Groups["schema"], m.Groups["table"] }.Where(g => g.Success).Select(g => $"`{g.Value}`"))).Distinct(StringComparer.Ordinal)];

    private static List<string> MatchedInScript(Platform platform, string statements) =>
        [.. ComparedInScript(platform, statements).Union(platform.GetBasePlatform() == Platform.MySQL ? CheckedForTwoRows(statements) : [], StringComparer.OrdinalIgnoreCase)];

    // DataTongs 2026.12.0 wrote a statement of its own for the rows whose starred match column is NULL. It writes into every row with a NULL there.
    private static readonly Regex RowsWithoutAKey = Pattern(@"\b(ON|WHERE) \((?<keys>jt\.`([^`]|``)+` IS NULL( OR jt\.`([^`]|``)+` IS NULL)*)\) AND ");

    private static IEnumerable<string> NullSafeInReleasedScript(Platform platform, string statements) =>
        platform.GetBasePlatform() == Platform.MySQL && RowsWithoutAKey.Match(statements) is { Success: true } released
            ? DeliveredColumn.Matches(released.Groups["keys"].Value).Select(m => Unescaped(Platform.MySQL, m.Groups["name"].Value)) : [];

    private static IEnumerable<string> ComparedInScript(Platform platform, string statements) =>
        Target[platform.GetBasePlatform()].Match.Matches(statements).Select(m => Unescaped(platform, m.Groups["name"].Value)).Distinct(StringComparer.OrdinalIgnoreCase);

    // For MySQL a match column that can be NULL is compared with <=>, as every value is. The check for two rows of one key names it.
    private static readonly Regex RowsOfOneKey = Pattern(@"\b(PARTITION BY (?<keys>[^\r\n]*?) ORDER BY jt\.`_ss_row`|GROUP BY (?<keys>[^\r\n]*)\n\s*HAVING COUNT\(\*\) > 1)");
    private static readonly Regex DeliveredColumn = Pattern(@"\b(jt|K)\.`(?<name>([^`]|``)+)`");

    private static IEnumerable<string> CheckedForTwoRows(string statements) =>
        RowsOfOneKey.Match(statements) is { Success: true } check ? DeliveredColumn.Matches(check.Groups["keys"].Value).Select(m => Unescaped(Platform.MySQL, m.Groups["name"].Value)) : [];

    // The comparisons in which a NULL equals a NULL. MySQL has an operator for it, which the pattern of its match columns leaves out.
    private static readonly Dictionary<Platform, Regex> NullSafe = new()
    {
        [Platform.SqlServer] = Pattern(@"\bSource\.\[(?<name>([^\]]|\]\])+)\]( AS \w+\))? IS NULL AND Target\.\[([^\]]|\]\])+\] IS NULL"),
        [Platform.PostgreSQL] = Pattern(@"ARRAY\[""(Delete)?Source""\.""(?<name>([^""]|"""")+)""\] = |""(Delete)?Source""\.""(?<name>([^""]|"""")+)"" IS NULL AND ""Target""\.""([^""]|"""")+"" IS NULL"),
    };

    // The columns the script finds a row by with a plain =, which a NULL never equals.
    private static IEnumerable<string> MatchedByEquals(Platform platform, string statements)
    {
        var nullSafe = NullSafe.TryGetValue(platform.GetBasePlatform(), out var pattern) ? pattern.Matches(statements).Select(m => Unescaped(platform, m.Groups["name"].Value)) : [];
        return ComparedInScript(platform, statements).Except(nullSafe, StringComparer.OrdinalIgnoreCase);
    }

    // A script that lets MySQL find the row itself (ON DUPLICATE KEY UPDATE, INSERT IGNORE) compares nothing: there it is the primary key.
    private static List<string> MatchedColumns(Platform platform, IDbCommand command, string schema, string table, string statements)
    {
        var compared = MatchedInScript(platform, statements);
        if (compared.Count > 0 || platform.GetBasePlatform() != Platform.MySQL) return compared;
        return RowNeeds.Columns(MergeScriptHelper.GetKeyColumns(platform, command, SchemaOf(platform, command, schema), table), platform);
    }

    // A script for MySQL names its table without the database; one written by hand can leave the schema out on any engine.
    private static string SchemaOf(Platform platform, IDbCommand command, string schema)
    {
        if (!string.IsNullOrEmpty(schema)) return schema;
        command.Parameters.Clear();
        command.CommandText = platform.GetBasePlatform() switch { Platform.SqlServer => "SELECT SCHEMA_NAME()", Platform.PostgreSQL => "SELECT current_schema()", _ => "SELECT DATABASE()" };
        return command.ExecuteScalar()?.ToString() ?? "";
    }

    private static string Unescaped(Platform platform, string name)
    {
        var quote = platform.GetBasePlatform() switch { Platform.SqlServer => "]", Platform.PostgreSQL => "\"", _ => "`" };
        return name.Replace(quote + quote, quote);
    }

    // A member of a JSON path in a string literal: name, or "a name" with its own escapes.
    private static string KeyOf(string path)
    {
        var member = Literal(path + "'", 0, backslashEscapes: true).Text;
        return member.StartsWith('"') ? member[1..^1].Replace("\\\"", "\"").Replace(@"\\", @"\") : member;
    }

    // What the script's own statements say of its columns.
    private static DeliveredTypes TypesRead(Platform platform, string statements)
    {
        var types = DeliveredTypes.None();
        foreach (Match line in SkippedColumn.Matches(statements)) types.Unwritable.TryAdd(line.Groups["name"].Value, line.Groups["type"].Value);
        var quote = platform.GetBasePlatform() switch { Platform.SqlServer => "]", Platform.PostgreSQL => "\"", _ => "`" };
        types.Binary.UnionWith(DecodedColumn.Matches(statements).Select(m => m.Groups["name"].Value.Replace(quote + quote, quote).Replace("''", "'")));
        return types;
    }

    /// <summary>
    /// Ends what a merge script for MySQL or MariaDB left open when it failed: its transaction, and the time zone it runs in.
    /// The scripts after it run in the same session.
    /// </summary>
    internal static void EndFailedMerge(IDbCommand command, Platform platform, IReadOnlyCollection<string> batches)
    {
        if (platform.GetBasePlatform() != Platform.MySQL) return;
        if (batches.Any(b => b.Contains(MergeScriptHelper.ScriptTransactionMySql, StringComparison.Ordinal))) Run("ROLLBACK");
        if (batches.Any(b => b.Contains(MySqlSessionSettings.SavedTimeZone, StringComparison.Ordinal)))
            Run($"SET SESSION time_zone = IFNULL({MySqlSessionSettings.SavedTimeZone}, @@SESSION.time_zone)");

        void Run(string sql)
        {
            command.CommandText = sql;
            try { command.ExecuteNonQuery(); }
            // The session is gone, and both went with it. The script's own error is the one to report.
            catch (DbException) { /* the server ended it */ }
            catch (InvalidOperationException) { /* the driver found it closed */ }
        }
    }

    // The literal's text, and the position after its closing quote.
    private static (string Text, int End) Literal(string sql, int from, bool backslashEscapes)
    {
        var text = new StringBuilder();
        var i = from;
        for (; i < sql.Length; i++)
        {
            if (sql[i] == '\'' && (i + 1 == sql.Length || sql[++i] != '\'')) break;
            if (sql[i] == '\\' && backslashEscapes && i + 1 < sql.Length)
                text.Append(sql[++i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', '0' => '\0', 'Z' => '\u001A', var c => c });
            else
                text.Append(sql[i]);
        }
        return (text.ToString(), Math.Min(i, sql.Length));
    }
}
