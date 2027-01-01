// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The characters of a script's data that a column of its target has no place for. SQL Server stores a question mark or a similar
/// character for them without a word, and so do MySQL and MariaDB without a strict sql_mode. DataTongs writes a script from the
/// source's columns, so only here is the target's known. The delivery of a content file checks its own rows; for that, this is the preview.
/// </summary>
internal static class LostCharacters
{
    // SQL Server takes 2,100 parameters in a query.
    private const int ParametersInOneQuery = 1000;

    /// <summary>What is wrong with the first row that would be stored changed, or null.</summary>
    /// <param name="written">The columns the script writes; null where it does not say.</param>
    /// <param name="keys">The columns it finds a row by.</param>
    /// <param name="updates">False for a script that only adds rows: one whose key is there is left as it is.</param>
    /// <param name="exists">False for a table that the run still has to make.</param>
    /// <param name="declared">The columns as the package declares them, which the run makes them before it delivers; null for the table as it is.</param>
    internal static string Problem(Platform platform, IDbCommand command, string schemaOrDb, string tableName, string content, bool isXml, IReadOnlyCollection<string> written, IReadOnlyList<string> keys, bool updates,
        bool exists = true, IReadOnlyCollection<IDeliverableColumn> declared = null)
    {
        if (command == null || platform.GetBasePlatform() == Platform.PostgreSQL || (Ascii.IsValid(content) && !content.Contains("\\u", StringComparison.Ordinal) && !content.Contains("&#", StringComparison.Ordinal))) return null;
        var columns = NarrowColumns(platform, command, schemaOrDb, tableName);
        foreach (var column in declared ?? []) Declare(platform, columns, column);
        if (columns.Count == 0) return null;

        var rows = DeliveredContent.RowsOf(content, isXml);
        var lost = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, set) in columns.Where(c => written == null || written.Contains(c.Key, StringComparer.OrdinalIgnoreCase)))
        {
            var used = rows.SelectMany(r => r.TryGetValue(name, out var text) ? BeyondAscii(text) : []).ToHashSet(StringComparer.Ordinal);
            if (used.Count > 0 && Lost(platform, command, [string.Concat(used)], set).Count > 0) lost[name] = [.. Lost(platform, command, [.. used], set)];
        }
        if (lost.Count == 0) return null;

        var refused = rows.Select(r => (Row: r, Columns: lost.Where(l => r.TryGetValue(l.Key, out var text) && BeyondAscii(text).Any(l.Value.Contains)).Select(l => l.Key).ToList())).Where(r => r.Columns.Count > 0).ToList();
        if (!updates)
        {
            var onlyIfNew = refused.Where(r => !r.Columns.Exists(c => keys.Contains(c, StringComparer.OrdinalIgnoreCase))).ToList();
            var there = !exists ? [] : Stored(platform, command, schemaOrDb, tableName, [.. onlyIfNew.Select(r => r.Row)], keys);
            refused = [.. refused.Except(onlyIfNew.Where((_, i) => there.Contains(i)))];
        }
        if (refused.Count == 0) return null;
        var (row, its) = refused[0];
        var (which, remedy) = platform.GetBasePlatform() == Platform.SqlServer ? ("code page", "Make the column NVARCHAR") : ("character set", "Make the column utf8mb4");
        var key = keys.Count == 0 ? "" : $" where {string.Join(" and ", keys.Select(k => row.TryGetValue(k, out var value) ? $"{k} = {value}" : $"{k} is NULL"))}";
        return $"has a character in column {its[0]} of the row{key} that the column's {which} does not have, and it would be stored as another one. {remedy}, or correct the text.";
    }

    private static IEnumerable<string> BeyondAscii(string text) => Ascii.IsValid(text) ? [] : text.EnumerateRunes().Where(r => !r.IsAscii).Select(r => r.ToString());

    // A text column and what it holds its text in, unless that has every character.
    private static Dictionary<string, string> NarrowColumns(Platform platform, IDbCommand command, string schemaOrDb, string tableName)
    {
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap((schemaOrDb ?? "").Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() == Platform.SqlServer
            ? "SELECT c.[name], c.collation_name FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(CASE WHEN @schema = N'' THEN N'' ELSE QUOTENAME(@schema) + N'.' END + QUOTENAME(@table)) " +
              "AND c.is_computed = 0 AND c.system_type_id IN (35, 167, 175) AND c.collation_name IS NOT NULL"
            : $"""
SELECT c.COLUMN_NAME, c.CHARACTER_SET_NAME FROM INFORMATION_SCHEMA.COLUMNS c
 WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "COALESCE(NULLIF(@schema, ''), DATABASE())")} AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")}
   AND c.DATA_TYPE NOT IN ('enum', 'set') AND c.CHARACTER_SET_NAME <> 'utf8mb4' AND (c.GENERATION_EXPRESSION IS NULL OR c.GENERATION_EXPRESSION = '')
""";
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = command.ExecuteReader())
            while (reader.Read()) columns[reader.GetString(0)] = reader.GetString(1);
        command.Parameters.Clear();
        return columns;
    }

    private static void Declare(Platform platform, Dictionary<string, string> columns, IDeliverableColumn column)
    {
        var name = Identifier.Unwrap(column.Name.Trim(), platform);
        if (column.IsFilledByServer) columns.Remove(name);
        if (column.IsFilledByServer || column.DataType == null || DeliveredTypes.IsUserType(platform, column.DataType)) return;
        var type = DeliveredTypes.TypeName(platform, column.DataType);
        if (platform.GetBasePlatform() == Platform.SqlServer)
        {
            if (type is not ("varchar" or "char" or "text")) columns.Remove(name);
            else if (!string.IsNullOrWhiteSpace(column.Collation)) columns[name] = column.Collation.Trim();
            else columns.TryAdd(name, "DATABASE_DEFAULT");
            return;
        }
        // Without one of its own it has the table's or the database's, which the server knows once the column is there.
        var set = (!string.IsNullOrWhiteSpace(column.CharacterSet) ? column.CharacterSet : (column.Collation ?? "").Split('_')[0]).Trim().ToLowerInvariant();
        if (!MergeScriptHelper.MySqlTextTypes.Contains(type) || set == "utf8mb4") columns.Remove(name);
        else if (set.Length > 0 && set != "binary") columns[name] = set;
    }

    // Those of the texts that come back changed.
    private static List<string> Lost(Platform platform, IDbCommand command, IReadOnlyList<string> texts, string set)
    {
        var changed = platform.GetBasePlatform() == Platform.SqlServer
            ? (Func<string, string>)(text => $"CAST({text} AS VARBINARY(MAX)) <> CAST(CAST(CAST({text} COLLATE {set} AS VARCHAR(MAX)) AS NVARCHAR(MAX)) AS VARBINARY(MAX))")
            : text => MergeScriptHelper.LosesACharacterMySql(text, set);
        return [.. AsksOf(platform, command, texts, 5, (i, parameter) => changed(parameter(texts[i]))).Select(i => texts[i])];
    }

    // Which of the rows the table has one of the same key of.
    private static HashSet<int> Stored(Platform platform, IDbCommand command, string schemaOrDb, string tableName, IReadOnlyList<Dictionary<string, string>> rows, IReadOnlyList<string> keys)
    {
        if (keys.Count == 0) return [];
        var table = string.Join(".", new[] { schemaOrDb, tableName }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => RowNeeds.Quoted(platform, Identifier.Unwrap(n.Trim(), platform))));
        return [.. AsksOf(platform, command, rows, keys.Count, (i, parameter) =>
            $"EXISTS (SELECT 1 FROM {table} WHERE {string.Join(" AND ", keys.Select(k => rows[i].TryGetValue(k, out var value) ? $"{RowNeeds.Quoted(platform, k)} = {parameter(value)}" : $"{RowNeeds.Quoted(platform, k)} IS NULL"))})")];
    }

    // The places of those the server answers yes for.
    private static List<int> AsksOf<T>(Platform platform, IDbCommand command, IReadOnlyList<T> asked, int parametersOfOne, Func<int, Func<string, string>, string> condition)
    {
        var yes = new List<int>();
        var inOneQuery = Math.Max(1, Math.Min(200, ParametersInOneQuery / parametersOfOne));
        for (var from = 0; from < asked.Count; from += inOneQuery)
        {
            command.Parameters.Clear();
            var selects = Enumerable.Range(from, Math.Min(inOneQuery, asked.Count - from))
                .Select(i => $"SELECT {i.ToString(CultureInfo.InvariantCulture)}{(platform.GetBasePlatform() == Platform.MySQL ? " FROM DUAL" : "")} WHERE {condition(i, Parameter)}").ToList();
            command.CommandText = string.Join("\nUNION ALL ", selects);
            using var reader = command.ExecuteReader();
            while (reader.Read()) yes.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
        }
        command.Parameters.Clear();
        return yes;

        string Parameter(string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@v{command.Parameters.Count.ToString(CultureInfo.InvariantCulture)}";
            parameter.DbType = DbType.String;
            parameter.Value = value;
            command.Parameters.Add(parameter);
            return parameter.ParameterName;
        }
    }
}
