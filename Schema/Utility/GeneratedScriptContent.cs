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
/// </summary>
internal static class GeneratedScriptContent
{
    private sealed record Mark(string File, string[] Columns, string[] OtherKeys);

    private static readonly Regex MarkedLiteral = new(@"/\*ss-content-keys:([A-Za-z0-9+/=]+)\*/\s*N?'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));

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
    internal static void RefuseMisspelledKeys(Platform platform, string scriptPath, IEnumerable<string> batches)
    {
        foreach (var batch in batches)
            foreach (Match match in MarkedLiteral.Matches(batch))
            {
                var mark = JsonConvert.DeserializeObject<Mark>(Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value)), JsonText.Settings());
                var content = Literal(batch, match.Index + match.Length, platform.GetBasePlatform() == Platform.MySQL);
                var file = mark.File ?? Path.GetFileName(scriptPath);
                var isXml = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<');
                if (DeliveredContent.ShapeProblem(content, isXml) is { } problem) throw new DataException($"{file} {problem} No row was changed.");
                ContentKeys.RefuseMisspelled(content, isXml, mark.Columns, mark.OtherKeys, file);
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

    private static string Literal(string sql, int from, bool backslashEscapes)
    {
        var text = new StringBuilder();
        for (var i = from; i < sql.Length; i++)
        {
            if (sql[i] == '\'' && (i + 1 == sql.Length || sql[++i] != '\'')) break;
            if (sql[i] == '\\' && backslashEscapes && i + 1 < sql.Length)
                text.Append(sql[++i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', '0' => '\0', 'Z' => '\u001A', var c => c });
            else
                text.Append(sql[i]);
        }
        return text.ToString();
    }
}
