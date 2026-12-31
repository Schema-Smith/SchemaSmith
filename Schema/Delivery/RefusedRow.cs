// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// Names the row a failed delivery was refused for, and the column where one value is at fault. The engines report a
/// refused value without its row, and some without its column, so the delivery is tried again on part of its rows, each try
/// rolled back, until the first refused row is found.
/// </summary>
internal sealed class RefusedRow
{
    private static readonly TimeSpan TimeAllowed = TimeSpan.FromSeconds(60);
    private static readonly Regex RowNumber = new(@"\brow \d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IDbCommand _command;
    private readonly Platform _platform;
    private readonly Func<string, string> _buildScript;
    private readonly HashSet<string> _reported;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();

    /// <param name="command">The delivery connection's command, outside any transaction.</param>
    /// <param name="platform">The platform.</param>
    /// <param name="buildScript">Builds the delivery's script for a JSON array of rows.</param>
    /// <param name="failures">The errors reported for the delivery; a try that fails otherwise says nothing about them.</param>
    public RefusedRow(IDbCommand command, Platform platform, Func<string, string> buildScript, params Exception[] failures)
    {
        _command = command;
        _platform = platform;
        _buildScript = buildScript;
        _reported = failures.SelectMany(f => new[] { f, f?.InnerException }).Where(f => f != null).Select(f => Comparable(f.Message)).ToHashSet();
    }

    private static string Comparable(string message) => RowNumber.Replace(message, "row");

    /// <summary>A sentence naming the row, or an empty string where it cannot be told.</summary>
    public string Describe(IReadOnlyList<string> rows, string keyColumns)
    {
        try
        {
            if (rows.Count == 0 || !IsReported(ErrorOf(rows))) return "";
            int accepted = 0, refused = rows.Count;
            while (refused - accepted > 1)
            {
                if (_elapsed.Elapsed > TimeAllowed) return "";
                var middle = accepted + (refused - accepted) / 2;
                if (ErrorOf(rows.Take(middle)) == null) accepted = middle;
                else refused = middle;
            }
            var row = JsonText.ParseArray($"[{rows[refused - 1]}]").OfType<JObject>().FirstOrDefault();
            return row == null ? "" : $" The refused row: {KeyOf(row, keyColumns)}row {refused} of {rows.Count}{ColumnsOf(row)}.";
        }
        // The delivery's own error is reported either way; this only adds to it.
        catch (System.Data.Common.DbException) { return ""; }
        catch (InvalidOperationException) { return ""; }
        catch (Newtonsoft.Json.JsonException) { return ""; }
    }

    private bool IsReported(string error) => error != null && _reported.Contains(Comparable(error));

    private string KeyOf(JObject row, string keyColumns)
    {
        var parts = Identifier.SplitDelimitedList(keyColumns ?? "", _platform)
            .Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), _platform))
            .Select(k => row.Property(k, StringComparison.OrdinalIgnoreCase))
            .Where(p => p != null)
            .Select(p => $"{p.Name} = {p.Value.ToString(Newtonsoft.Json.Formatting.None)}")
            .ToList();
        return parts.Count == 0 ? "" : string.Join(", ", parts) + ", ";
    }

    // The columns whose value, taken out, lets the row in; else the one column whose value, taken out, changes the error.
    private string ColumnsOf(JObject row)
    {
        if (!IsReported(ErrorOf([row.ToString(Newtonsoft.Json.Formatting.None)]))) return "";
        var letIn = new List<string>();
        var changed = new List<string>();
        foreach (var property in row.Properties().Where(p => p.Value.Type != JTokenType.Null))
        {
            if (_elapsed.Elapsed > TimeAllowed) return "";
            var without = (JObject)row.DeepClone();
            without[property.Name] = JValue.CreateNull();
            var error = ErrorOf([without.ToString(Newtonsoft.Json.Formatting.None)]);
            if (error == null) letIn.Add(property.Name);
            else if (!IsReported(error)) changed.Add(property.Name);
        }
        var named = letIn.Count > 0 ? letIn : changed.Count == 1 ? changed : [];
        return named.Count == 0 ? "" : $", column{(named.Count > 1 ? "s" : "")} {string.Join(", ", named)}";
    }

    // The error the rows are refused with, or null. Always rolled back.
    private string ErrorOf(IEnumerable<string> rows)
    {
        string script;
        try { script = _buildScript($"[{string.Join(",", rows)}]"); }
        catch (InvalidOperationException ex) { return ex.Message; }
        Run(_platform == Platform.SqlServer ? "BEGIN TRANSACTION" : "START TRANSACTION");
        try
        {
            Run(script);
            return null;
        }
        catch (System.Data.Common.DbException ex)
        {
            return ex.Message;
        }
        finally
        {
            Run(_platform == Platform.SqlServer ? "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION" : "ROLLBACK");
        }
    }

    private void Run(string sql)
    {
        _command.Parameters.Clear();
        _command.CommandText = sql;
        _command.ExecuteNonQuery();
    }
}
