// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The offsets a column without a time zone would lose. Such a column stores 10:00:00+01:00 as 10:00:00, without a warning, so times of
/// different zones would stand side by side. A Z or a zero offset is left out as well, and the column then holds the UTC time the data gives. Left to
/// the server: a DATETIME of SQL Server, which refuses an offset, and its XML, out of which it stores the offset's moment in UTC.
/// MySQL reads an offset from 8.0.19 on. The others leave it out of a comparison too, so they would find the stored row unchanged.
/// </summary>
internal static class LostOffsets
{
    private static readonly Regex TimeWithOffset = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*[-+](?!00?(:?00)*(?![0-9:]))[0-9]{1,2}(:?[0-9]{2})*");

    private static readonly Regex TimeWithOffsetMySql = Expression(@"^\s*[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?\s*[-+](?!00:00)[0-9]{2}:[0-9]{2}\s*$");

    // The same in a document, where the sign can be escaped. It finds more than that; the values are then read one by one.
    private static readonly Regex MayHaveAnOffset = Expression(@":[0-9]{2}[0-9:.,]*\s*([-+]|\\u002[bBdD]|&#)");

    private static readonly Regex TimestampWithoutZone = Expression(@"^(pg_catalog\.)?_?""?timestamp""?\s*(\([0-9\s]*\))?(\s*without\s+time\s+zone)?(\s*array)?(\s*\[[0-9]*\])*$");

    private static Regex Expression(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(10));

    /// <summary>What is wrong with the first such value, as <see cref="DeliveredContent.ShapeProblem"/> says it, or null.</summary>
    /// <param name="content">Content that is a list of rows.</param>
    /// <param name="declared">For a preview, the columns as the package declares them, since the run may still change or make them; null for a deploy.</param>
    internal static string Problem(Platform platform, IDbCommand command, string schemaOrDb, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string content, bool isXml)
    {
        if ((isXml && platform.GetBasePlatform() == Platform.SqlServer) || !MayHaveAnOffset.IsMatch(content)) return null;
        var times = ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schemaOrDb, tableName), declared);
        if (times.Count == 0) return null;

        var offset = platform.GetBasePlatform() == Platform.MySQL ? TimeWithOffsetMySql : TimeWithOffset;
        var lost = DeliveredContent.RowsOf(content, isXml)
            .SelectMany((row, i) => row.Where(v => v.Value != null && times.Contains(v.Key) && offset.IsMatch(v.Value)).Select(v => (Column: v.Key, v.Value, Row: i + 1))).ToList();
        if (lost.Count == 0 || (platform.GetBasePlatform() == Platform.MySQL && ReadsOffsetsMySql(command == null ? null : MergeScriptHelper.ServerVersionMySql(command)))) return null;
        var filled = FilledByServer(platform, command, schemaOrDb, tableName);
        foreach (var column in declared ?? [])
            if (column.IsFilledByServer) filled.Add(Identifier.Unwrap(column.Name.Trim(), platform));
            else filled.Remove(Identifier.Unwrap(column.Name.Trim(), platform));
        lost.RemoveAll(v => filled.Contains(v.Column));
        if (lost.Count == 0) return null;
        var type = platform.GetBasePlatform() switch { Platform.SqlServer => "DATETIME2", Platform.PostgreSQL => "timestamp", _ => "DATETIME" };
        return $"has a time with an offset in column '{lost[0].Column}', in row {lost[0].Row}{(lost.Count == 1 ? "" : $", and {lost.Count - 1} more")}. A {type} column holds no time zone, and this server would leave out the offset of " +
               $"'{lost[0].Value.Trim()}'. Take the offset off the value{(lost.Count == 1 ? "" : "s")}.";
    }

    internal static HashSet<string> ColumnsWithoutAZone(Platform platform, IReadOnlyDictionary<string, string> onServer, IReadOnlyCollection<IDeliverableColumn> declared)
    {
        var found = onServer.Where(c => HoldsNoZone(platform, c.Value)).Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Only the server knows what a type of the user's own is.
        foreach (var column in (declared ?? []).Where(c => c.DataType != null && !DeliveredTypes.IsUserType(platform, c.DataType)))
        {
            var name = Identifier.Unwrap(column.Name.Trim(), platform);
            if (HoldsNoZone(platform, column.DataType)) found.Add(name);
            else found.Remove(name);
        }
        return found;
    }

    // A delivery leaves these columns out, and ignores their values.
    private static HashSet<string> FilledByServer(Platform platform, IDbCommand command, string schemaOrDb, string tableName)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (command == null) return found;
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap((schemaOrDb ?? "").Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "SELECT c.[name] FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(CASE WHEN @schema = N'' THEN N'' ELSE QUOTENAME(@schema) + N'.' END + QUOTENAME(@table)) " +
              "AND (c.is_computed = 1 OR COLUMNPROPERTY(c.[object_id], c.[name], 'GeneratedAlwaysType') > 0)",
            Platform.PostgreSQL => "SELECT a.attname FROM pg_attribute a WHERE a.attrelid = to_regclass(CASE WHEN @schema = '' THEN '' ELSE quote_ident(@schema) || '.' END || quote_ident(@table)) AND a.attgenerated <> ''",
            _ => $"SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "COALESCE(NULLIF(@schema, ''), DATABASE())")} AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")} AND c.GENERATION_EXPRESSION <> ''"
        };
        using (var reader = command.ExecuteReader())
            while (reader.Read()) found.Add(reader.GetString(0));
        command.Parameters.Clear();
        return found;
    }

    private static bool HoldsNoZone(Platform platform, string type) => platform.GetBasePlatform() switch
    {
        Platform.PostgreSQL => TimestampWithoutZone.IsMatch(type.Trim().ToLowerInvariant()),
        Platform.SqlServer => DeliveredTypes.TypeName(platform, type) == "datetime2",
        _ => DeliveredTypes.TypeName(platform, type) == "datetime"
    };

    internal static bool ReadsOffsetsMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is >= 80019;
}
