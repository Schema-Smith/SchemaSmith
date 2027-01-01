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
/// the server: SQL Server's XML, out of which it stores the offset's moment in UTC. Its DATETIME and SMALLDATETIME refuse any offset,
/// which a preview has to say. MySQL reads an offset from 8.0.19 on. The others leave it out of a comparison too, so they would find the stored row unchanged.
/// </summary>
internal static class LostOffsets
{
    private static readonly Regex TimeWithOffset = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*[-+](?!00?(:?00)*(?![0-9:]))[0-9]{1,2}(:?[0-9]{2})*");

    private static readonly Regex TimeWithAnyOffset = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*[-+][0-9]{1,2}:?[0-9]{2}\s*$");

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

        var lost = Offsets(platform, times, content, isXml);
        if (lost.Count == 0 || (platform.GetBasePlatform() == Platform.MySQL && ReadsOffsetsMySql(command == null ? null : MergeScriptHelper.ServerVersionMySql(command)))) return null;
        var filled = FilledByServer(platform, command, schemaOrDb, tableName);
        foreach (var column in declared ?? [])
            if (column.IsFilledByServer) filled.Add(Identifier.Unwrap(column.Name.Trim(), platform));
            else filled.Remove(Identifier.Unwrap(column.Name.Trim(), platform));
        lost.RemoveAll(v => filled.Contains(v.Column));
        if (lost.Count == 0) return null;
        var type = times[lost[0].Column];
        return RefusesOffsets(platform, type) ? Refused(lost, type) : $"{Found(lost)} A {(type == "timestamp" ? type : type.ToUpperInvariant())} column holds no time zone, and this server would leave out the offset of '{lost[0].Value.Trim()}'. {TakeItOff(lost)}";
    }

    /// <summary>The same for a merge script that DataTongs wrote, which reads the value as the type of the source's column.</summary>
    /// <param name="declared">For a preview, the columns as the package declares them; null for a deploy.</param>
    /// <param name="statements">The script's text without its data. A column whose type is not found in it is not judged.</param>
    /// <returns>What to refuse the script for, or what to warn of where the source's column holds a zone and the target's does not. That can be meant.</returns>
    internal static (string Problem, string Warning) InScript(Platform platform, IDbCommand command, string schema, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string statements, string content, bool isXml)
    {
        var engine = platform.GetBasePlatform();
        if (!MayHaveAnOffset.IsMatch(content)) return default;
        var lost = isXml && engine == Platform.SqlServer ? [] : Offsets(platform, TypesRead(platform, ReadWithoutAZone[engine], statements), content, isXml);
        if (lost.Count > 0 && !(engine == Platform.MySQL && ReadsOffsetsMySql(command == null ? null : MergeScriptHelper.ServerVersionMySql(command))))
            return (RefusesOffsets(platform, lost[0].Type) ? Refused(lost, lost[0].Type)
                : $"{Found(lost)} The script reads it as a type that holds no time zone, and this server would leave out the offset of '{lost[0].Value.Trim()}'. {TakeItOff(lost)}", null);

        if (tableName == null || !ReadWithAZone.TryGetValue(engine, out var withAZone)) return default;
        var read = TypesRead(platform, withAZone, statements);
        if (read.Count == 0) return default;
        var target = ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schema, tableName), declared);
        var left = Offsets(platform, target.Where(c => read.ContainsKey(c.Key)).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase), content, isXml);
        if (left.Count == 0) return default;
        var refused = left.Where(v => RefusesOffsets(platform, v.Type)).ToList();
        if (refused.Count > 0) return (Refused(refused, refused[0].Type), null);
        var value = left[0].Value.Trim();
        var table = (string.IsNullOrEmpty(schema) ? "" : RowNeeds.Quoted(platform, schema) + ".") + RowNeeds.Quoted(platform, tableName);
        return (null, engine == Platform.PostgreSQL
            ? $"{Found(left)} The column is a timestamp in {table}, which holds no time zone: what is stored is that moment in the session's time zone, so a session in another zone stores another time. " +
              "Make the column a timestamp with time zone, or generate the script from a timestamp column."
            : $"{Found(left)} The column is a DATETIME2 in {table}, which holds no time zone: the offset is left out, and '{value}' is stored as '{OffsetAtTheEnd.Replace(value, "")}'. " +
              "To keep the offset, make the column a DATETIMEOFFSET.");
    }

    private static readonly Regex OffsetAtTheEnd = Expression(@"\s*[-+][0-9:]+$");

    // How a script reads a column: in the WITH of OPENJSON, as a cast, or in the COLUMNS of XMLTABLE and JSON_TABLE.
    private static readonly Dictionary<Platform, Regex> ReadWithoutAZone = new()
    {
        [Platform.SqlServer] = Read(@"\[(?<name>([^\]]|\]\])+)\] (?<type>datetime2|datetime|smalldatetime)\b"),
        [Platform.PostgreSQL] = Read(@"::(?<type>timestamp)(\([0-6]\))?( without time zone)?\s+AS ""(?<name>([^""]|"""")+)""|""(?<name>([^""]|"""")+)"" (?<type>timestamp)(\([0-6]\))?( without time zone)? PATH '"),
        [Platform.MySQL] = Read(@"`(?<name>([^`]|``)+)` (?<type>datetime|timestamp)(\([0-6]\))? PATH '| AS (?<type>datetime)(\([0-6]\))?\)+\s+AS `(?<name>([^`]|``)+)`")
    };

    private static readonly Dictionary<Platform, Regex> ReadWithAZone = new()
    {
        // A DATETIMEOFFSET is read as text of this length, out of Json and XML alike. Any other text with an offset loses it too.
        [Platform.SqlServer] = Read(@"\[(?<name>([^\]]|\]\])+)\] (?<type>nvarchar\(50\))|'(?<type>nvarchar\(50\))'\)\s+AS \[(?<name>([^\]]|\]\])+)\]"),
        [Platform.PostgreSQL] = Read(@"::(?<type>timestamp(\([0-6]\))? with time zone|timestamptz(\([0-6]\))?)\s+AS ""(?<name>([^""]|"""")+)""|""(?<name>([^""]|"""")+)"" (?<type>timestamp(\([0-6]\))? with time zone|timestamptz(\([0-6]\))?) PATH '")
    };

    private static Regex Read(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10));

    private static Dictionary<string, string> TypesRead(Platform platform, Regex read, string statements)
    {
        var quote = platform.GetBasePlatform() switch { Platform.SqlServer => "]", Platform.PostgreSQL => "\"", _ => "`" };
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in read.Matches(statements)) found[m.Groups["name"].Value.Replace(quote + quote, quote)] = m.Groups["type"].Value.ToLowerInvariant();
        return found;
    }

    private static List<(string Column, string Type, string Value, int Row)> Offsets(Platform platform, Dictionary<string, string> types, string content, bool isXml)
    {
        if (types.Count == 0) return [];
        return DeliveredContent.RowsOf(content, isXml)
            .SelectMany((row, i) => row.Where(v => v.Value != null && types.TryGetValue(v.Key, out var type) && OffsetIn(type).IsMatch(v.Value)).Select(v => (v.Key, types[v.Key], v.Value, i + 1))).ToList();

        Regex OffsetIn(string type) => platform.GetBasePlatform() == Platform.MySQL ? TimeWithOffsetMySql : RefusesOffsets(platform, type) ? TimeWithAnyOffset : TimeWithOffset;
    }

    private static bool RefusesOffsets(Platform platform, string type) => platform.GetBasePlatform() == Platform.SqlServer && (type is "datetime" or "smalldatetime");

    private static string Refused(List<(string Column, string Type, string Value, int Row)> lost, string type) =>
        $"{Found(lost)} A {type.ToUpperInvariant()} column holds no time zone, and SQL Server refuses '{lost[0].Value.Trim()}' for it. {TakeItOff(lost)}";

    private static string Found(List<(string Column, string Type, string Value, int Row)> lost) =>
        $"has a time with an offset in column '{lost[0].Column}', in row {lost[0].Row}{(lost.Count == 1 ? "" : $", and {lost.Count - 1} more")}.";

    private static string TakeItOff(List<(string Column, string Type, string Value, int Row)> lost) => $"Take the offset off the value{(lost.Count == 1 ? "" : "s")}.";

    /// <returns>Each such column with its type.</returns>
    internal static Dictionary<string, string> ColumnsWithoutAZone(Platform platform, IReadOnlyDictionary<string, string> onServer, IReadOnlyCollection<IDeliverableColumn> declared)
    {
        var found = onServer.Where(c => HoldsNoZone(platform, c.Value)).ToDictionary(c => c.Key, c => TypeWithoutAZone(platform, c.Value), StringComparer.OrdinalIgnoreCase);
        // Only the server knows what a type of the user's own is.
        foreach (var column in (declared ?? []).Where(c => c.DataType != null && !DeliveredTypes.IsUserType(platform, c.DataType)))
        {
            var name = Identifier.Unwrap(column.Name.Trim(), platform);
            if (HoldsNoZone(platform, column.DataType)) found[name] = TypeWithoutAZone(platform, column.DataType);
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
        Platform.SqlServer => DeliveredTypes.TypeName(platform, type) is "datetime2" or "datetime" or "smalldatetime",
        _ => DeliveredTypes.TypeName(platform, type) == "datetime"
    };

    private static string TypeWithoutAZone(Platform platform, string type) => platform.GetBasePlatform() == Platform.PostgreSQL ? "timestamp" : DeliveredTypes.TypeName(platform, type);

    internal static bool ReadsOffsetsMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is >= 80019;
}
