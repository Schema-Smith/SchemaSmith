// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.DataAccess;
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

    private static readonly Regex TimeWithAnyZone = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*([zZ]|[-+][0-9]{1,2}(:?[0-9]{2})*)\s*$");

    private static readonly Regex TimeWithOffsetMySql = Expression(@"^\s*[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?\s*[-+](?!00:00)[0-9]{2}:[0-9]{2}\s*$");

    // The same in a document, where the sign can be escaped. It finds more than that; the values are then read one by one.
    private static readonly Regex MayHaveAnOffset = Expression(@":[0-9]{2}[0-9:.,]*\s*([-+]|\\u002[bBdD]|&#)");

    private static readonly Regex TimeInUtcMySql = Expression(@"^\s*[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?\s*([zZ]|[-+]00:00)\s*$");

    private static readonly Regex MayBeInUtc = Expression(@":[0-9]{2}[0-9:.,]*\s*([-+zZ]|\\u00[2-7][0-9a-fA-F]|&#)");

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
    internal static (string Problem, string Warning) InScript(Platform platform, IDbCommand command, string schema, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string statements, string content, bool isXml, bool preview = false)
    {
        var engine = platform.GetBasePlatform();
        if (preview && engine == Platform.MySQL && RefusedInUtcMySql(command, statements, content, isXml) is { } refusedInUtc) return (refusedInUtc, null);
        if (!(engine == Platform.PostgreSQL ? MayBeInUtc : MayHaveAnOffset).IsMatch(content)) return default;
        var lost = isXml && engine == Platform.SqlServer ? [] : Offsets(platform, TypesRead(platform, ReadWithoutAZone[engine], statements), content, isXml);
        if (lost.Count > 0 && !(engine == Platform.MySQL && ReadsOffsetsMySql(command == null ? null : MergeScriptHelper.ServerVersionMySql(command))))
            return (RefusesOffsets(platform, lost[0].Type) ? Refused(lost, lost[0].Type)
                : $"{Found(lost)} The script reads it as a type that holds no time zone, and this server would leave out the offset of '{lost[0].Value.Trim()}'. {TakeItOff(lost)}", null);

        if (tableName == null || !ReadWithAZone.TryGetValue(engine, out var withAZone)) return default;
        var read = TypesRead(platform, withAZone, statements);
        if (read.Count == 0) return default;
        var target = ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schema, tableName), declared);
        var filled = target.Where(c => read.ContainsKey(c.Key)).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);
        // PostgreSQL turns a time in UTC into the session's zone as well.
        var left = engine == Platform.PostgreSQL && filled.Count > 0 ? ValuesOf(filled, content, isXml, _ => TimeWithAnyZone) : Offsets(platform, filled, content, isXml);
        if (left.Count == 0) return default;
        var refused = left.Where(v => RefusesOffsets(platform, v.Type)).ToList();
        if (refused.Count > 0) return (Refused(refused, refused[0].Type), null);
        var value = left[0].Value.Trim();
        var table = (string.IsNullOrEmpty(schema) ? "" : RowNeeds.Quoted(platform, schema) + ".") + RowNeeds.Quoted(platform, tableName);
        return (null, engine == Platform.PostgreSQL
            ? $"{Found(left, "a time with a time zone")} The column is a timestamp in {table}, which holds none: what is stored is that moment in the deploying session's time zone. " +
              "A session in UTC stores a UTC time as written, and a session in another zone stores another time. Make the column a timestamp with time zone, or generate the script from a timestamp column."
            : $"{Found(left)} The column is a DATETIME2 in {table}, which holds no time zone: the offset is left out, and '{value}' is stored as '{OffsetAtTheEnd.Replace(value, "")}'. " +
              "To keep the offset, make the column a DATETIMEOFFSET.");
    }

    // A strict MariaDB or MySQL refuses such a value in a script itself, so only a preview has to say it. Without strict mode it is stored as UTC.
    private static string RefusedInUtcMySql(IDbCommand command, string statements, string content, bool isXml)
    {
        if (command == null || !MayBeInUtc.IsMatch(content)) return null;
        var types = TypesRead(Platform.MySQL, ReadWithoutAZone[Platform.MySQL], statements);
        var inUtc = types.Count == 0 ? [] : ValuesOf(types, content, isXml, _ => TimeInUtcMySql);
        if (inUtc.Count > 0 && ReadsOffsetsMySql(MergeScriptHelper.ServerVersionMySql(command))) inUtc.RemoveAll(v => !v.Value.TrimEnd().EndsWith("z", StringComparison.OrdinalIgnoreCase));
        if (inUtc.Count == 0 || !MySqlSessionSettings.SqlModeOfPreview(command).Contains("STRICT_", StringComparison.OrdinalIgnoreCase)) return null;
        return $"{Found(inUtc, "a time in UTC")} The script reads it as a type that holds no time zone, " +
               $"and this server refuses '{inUtc[0].Value.Trim()}' for it. Take the zone off the value{(inUtc.Count == 1 ? "" : "s")}.";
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
        return types.Count == 0 ? [] : ValuesOf(types, content, isXml, OffsetIn);

        Regex OffsetIn(string type) => platform.GetBasePlatform() == Platform.MySQL ? TimeWithOffsetMySql : RefusesOffsets(platform, type) ? TimeWithAnyOffset : TimeWithOffset;
    }

    private static List<(string Column, string Type, string Value, int Row)> ValuesOf(Dictionary<string, string> types, string content, bool isXml, Func<string, Regex> wanted) =>
        DeliveredContent.RowsOf(content, isXml)
            .SelectMany((row, i) => row.Where(v => v.Value != null && types.TryGetValue(v.Key, out var type) && wanted(type).IsMatch(v.Value)).Select(v => (v.Key, types[v.Key], v.Value, i + 1))).ToList();

    private static bool RefusesOffsets(Platform platform, string type) => platform.GetBasePlatform() == Platform.SqlServer && (type is "datetime" or "smalldatetime");

    private static string Refused(List<(string Column, string Type, string Value, int Row)> lost, string type) =>
        $"{Found(lost)} A {type.ToUpperInvariant()} column holds no time zone, and SQL Server refuses '{lost[0].Value.Trim()}' for it. {TakeItOff(lost)}";

    private static string Found(List<(string Column, string Type, string Value, int Row)> lost, string what = "a time with an offset") =>
        $"has {what} in column '{lost[0].Column}', in row {lost[0].Row}{(lost.Count == 1 ? "" : $", and {lost.Count - 1} more")}.";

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
