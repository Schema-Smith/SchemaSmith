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
        [Platform.SqlServer] = (Pattern(MarkComment + @"|DECLARE @v_json NVARCHAR\(MAX\) = N?'|DECLARE @v_xml XML = N?'"),
            Pattern(@"(?:OPENJSON\(@v_json\)\s+WITH\s*\(|@v_xml\.nodes\('/rows/row'\))[\s\S]*?\) AS Source\b")),
        [Platform.PostgreSQL] = (Pattern(MarkComment + @"|\bv_json JSON = '|xmltable\('/rows/row' PASSING XMLPARSE\(DOCUMENT '"),
            Pattern(@"my_tables\(arr\) AS \(VALUES\(v_json::JSON\)\)|xmltable\('/rows/row' PASSING XMLPARSE\(DOCUMENT '")),
        [Platform.MySQL] = (Pattern(MarkComment + "|SET @json_data = '"),
            Pattern(@"JSON_TABLE\(\s*@json_data,\s*'\$\[\*\]'|JSON_EXTRACT\(@json_data, CONCAT\('\$\[', _ss_seq\.i")),
    };

    // The line DataTongs writes for each column it leaves out. SQL Server fills a rowversion column itself.
    private static readonly Regex SkippedColumn = Pattern(@"^-- Column (\[(?<name>.+)\]|""(?<name>.+)"") skipped: (?!rowversion |timestamp )(?<type>\S+) is not supported for data delivery", RegexOptions.Multiline);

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
    /// <param name="preview">A preview resolves no query token, so data that still holds a token is left to the deploy.</param>
    internal static void RefuseUndeliverable(Platform platform, string scriptPath, IReadOnlyCollection<string> batches, bool preview = false)
    {
        var (data, rowSource) = Released[platform.GetBasePlatform()];
        if (!batches.Any(b => rowSource.IsMatch(b))) data = MarkedLiteral;
        foreach (var batch in batches)
        {
            // From the end of one literal to the next: a row's own text can hold the text of such a script.
            var from = 0;
            Dictionary<string, string> unwritable = null;
            while (data.Match(batch, from) is { Success: true } match)
            {
                // The lines stand before the data; a row's text can hold one too.
                unwritable ??= SkippedColumn.Matches(batch[..match.Index]).GroupBy(m => m.Groups["name"].Value, m => m.Groups["type"].Value, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                (var content, from) = Literal(batch, match.Index + match.Length, platform.GetBasePlatform() == Platform.MySQL);
                if (preview && Token.IsMatch(content)) continue;
                var mark = match.Groups["mark"] is { Success: true, Value: var written }
                    ? JsonConvert.DeserializeObject<Mark>(Encoding.UTF8.GetString(Convert.FromBase64String(written)), JsonText.Settings())
                    : null;
                var file = mark is { File: { } named } ? named : Path.GetFileName(scriptPath);
                var isXml = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<');
                if ((DeliveredContent.ShapeProblem(content, isXml) ?? DeliveredContent.UnwritableProblem(content, isXml, unwritable)) is { } problem) throw new DataException($"{file} {problem} No row was changed.");
                if (mark is { } known) ContentKeys.RefuseMisspelled(content, isXml, known.Columns, known.OtherKeys, file);
            }
        }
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
            catch (DbException) { /* The session is gone, and both went with it. The script's own error is the one to report. */ }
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
