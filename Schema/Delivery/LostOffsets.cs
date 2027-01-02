// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The offsets a column without a time zone would lose. Such a column stores 10:00:00+01:00 as 10:00:00, without a warning, so times of
/// different zones would stand side by side. A Z or a zero offset is left out as well, and the column then holds the UTC time the data gives. Left to
/// the server: SQL Server's XML, out of which it stores the offset's moment in UTC. Its DATETIME and SMALLDATETIME refuse an offset,
/// which a preview has to say, and a zero one is taken off first. MySQL reads an offset from 8.0.19 on. The others leave it out of a comparison too, so they would find the stored row unchanged.
/// </summary>
internal static class LostOffsets
{
    private static readonly Regex TimeWithOffset = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*[-+](?!00?(:?00)*(?![0-9:]))[0-9]{1,2}(:?[0-9]{2})*");

    // A value in UTC, and what is left of it without its zone: a time, with or without its date, or a date alone.
    private static readonly Regex InUtc = Expression(@"^(?<kept>.*[0-9]:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?|\s*[0-9]{4}-[0-9]{2}-[0-9]{2})\s*(?<zone>[zZ]|[-+]00?(:?00)*)\s*$");

    private static readonly Regex DateWithOffset = Expression(@"^\s*[0-9]{4}-[0-9]{2}-[0-9]{2}([T ][0-9:.]+)?\s*[-+](?!00:?00)[0-9]{2}:?[0-9]{2}\s*$");

    private static readonly Regex TimeWithAnyZone = Expression(@"[0-9]{1,2}:[0-9]{2}(:[0-9]{2}([.,][0-9]+)?)?\s*([zZ]|[-+][0-9]{1,2}(:?[0-9]{2})*)\s*($|[""\\},\]])");

    private static readonly Regex TimeWithOffsetMySql = Expression(@"^\s*[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?\s*[-+](?!00:00)[0-9]{2}:[0-9]{2}\s*$");

    // The same in a document, where the sign can be escaped. It finds more than that; the values are then read one by one.
    private static readonly Regex MayHaveAnOffset = Expression(@":[0-9]{2}[0-9:.,]*\s*([-+]|\\u002[bBdD]|&#)|[0-9]{2}\s*([-+]|\\+u002[bBdD]|&#(43|45);)[0-9]{2}:");

    private static readonly Regex MayBeInUtc = Expression(@":[0-9]{2}[0-9:.,]*\s*([-+zZ]|\\+u00[2-7][0-9a-fA-F]|&#)|[0-9]{2}\s*([zZ]|[-+]00:)");

    private static readonly Regex PostgreSqlWithoutAZone = Expression(@"^(pg_catalog\.)?_?""?(timestamp|time)""?\s*(\([0-9\s]*\))?(\s*without\s+time\s+zone)?(\s*array)?(\s*\[[0-9]*\])*$");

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
        LeaveToMySql(platform, command, lost);
        if (lost.Count == 0) return null;
        var filled = FilledByServer(platform, command, schemaOrDb, tableName);
        foreach (var column in declared ?? [])
            if (column.IsFilledByServer) filled.Add(Identifier.Unwrap(column.Name.Trim(), platform));
            else filled.Remove(Identifier.Unwrap(column.Name.Trim(), platform));
        lost.RemoveAll(v => filled.Contains(v.Column));
        if (lost.Count == 0) return null;
        var type = times[lost[0].Column];
        return RefusesOffsets(platform, type) ? Refused(lost, type) : $"{Found(lost)} {LeftOut(platform, lost)}";
    }

    private static string LeftOut(Platform platform, List<(string Column, string Type, string Value, int Row)> lost) =>
        $"A {(platform.GetBasePlatform() == Platform.PostgreSQL ? lost[0].Type : lost[0].Type.ToUpperInvariant())} column holds no time zone, and this server would leave out the offset of '{lost[0].Value.Trim()}'. {TakeItOff(lost)}";

    // MySQL reads an offset from 8.0.19 on, but not for a TIME.
    private static void LeaveToMySql(Platform platform, IDbCommand command, List<(string Column, string Type, string Value, int Row)> lost)
    {
        if (platform.GetBasePlatform() == Platform.MySQL && lost.Exists(v => v.Type != "time") && ReadsOffsetsMySql(command == null ? null : MergeScriptHelper.ServerVersionMySql(command)))
            lost.RemoveAll(v => v.Type != "time");
    }

    /// <summary>A value without the zone that says it is in UTC, for a MySQL or MariaDB column that holds none; null where it has none, or where the server reads it.</summary>
    /// <param name="type">The column's type, in lower case.</param>
    internal static string WithoutUtcMySql(string value, string type, Func<string> serverVersion) =>
        InUtc.Match(value) is { Success: true } utc && (type is "date" or "time" || utc.Groups["zone"].Value is "Z" or "z" || !ReadsOffsetsMySql(serverVersion?.Invoke())) ? utc.Groups["kept"].Value.Trim() : null;

    /// <summary>Whether a script can hold a value in UTC. It finds more than that.</summary>
    internal static bool CanBeInUtc(string text) => MayBeInUtc.IsMatch(text);

    /// <summary>
    /// A merge script's rows without the zone of a value in UTC, where the server would refuse the value for it, as a content file's delivery stores them.
    /// A script that DataTongs wrote for MySQL runs in a session in UTC, so a TIMESTAMP still gets the moment the value names.
    /// </summary>
    internal static string WithoutUtcInScript(Platform platform, IDbCommand command, string schema, string tableName, string statements, string content, bool isXml)
    {
        if (platform.GetBasePlatform() == Platform.MySQL)
        {
            var types = TypesInScriptMySql(command, schema, tableName, null, statements);
            return Rewritten(content, isXml, types, (value, type) => WithoutUtcMySql(value, type, () => MergeScriptHelper.ServerVersionMySql(command)));
        }
        var read = TypesRead(platform, ReadWithoutAZone[Platform.SqlServer], statements);
        if (tableName != null)
            foreach (var (column, type) in ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schema, tableName), null)) read.TryAdd(column, type);
        return WithoutZeroOffsets(platform, read, content, isXml);
    }

    /// <summary>A content file's rows without the zero offsets that SQL Server would refuse. MySQL's are taken off where its data is written (MergeScriptHelper.TimesInUtcMySql).</summary>
    /// <param name="declared">For a preview, the columns as the package declares them; null for a deploy.</param>
    internal static string WithoutZeroOffsets(Platform platform, IDbCommand command, string schemaOrDb, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string content, bool isXml) =>
        platform.GetBasePlatform() != Platform.SqlServer || isXml || !MayBeInUtc.IsMatch(content) ? content
            : WithoutZeroOffsets(platform, ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schemaOrDb, tableName), declared), content, isXml: false);

    private static string WithoutZeroOffsets(Platform platform, Dictionary<string, string> types, string content, bool isXml) =>
        Rewritten(content, isXml, types.Where(t => RefusesOffsets(platform, t.Value)).ToDictionary(t => t.Key, t => t.Value, StringComparer.OrdinalIgnoreCase), (value, _) =>
            InUtc.Match(value) is { Success: true } utc && utc.Groups["zone"].Value is not ("Z" or "z") ? utc.Groups["kept"].Value.Trim() : null);

    private static string Rewritten(string content, bool isXml, Dictionary<string, string> types, Func<string, string, string> written)
    {
        if (types.Count == 0) return content;
        if (!isXml)
            return MergeScriptHelper.StringifyRowStructures(content, types.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                rewritten: (column, value) => written(value, types[column]) is { } kept ? JsonConvert.ToString(kept) : null);
        var document = XDocument.Parse(content.TrimStart('\uFEFF').Trim(), LoadOptions.PreserveWhitespace);
        var changed = false;
        foreach (var value in document.Root!.Elements().Elements())
            if ((string)value.Attribute("n") is { } column && types.TryGetValue(column, out var type) && written(value.Value, type) is { } kept) (value.Value, changed) = (kept, true);
        return changed ? ContentKeys.Written(document) : content;
    }

    // The type the script shows, and the table's: a script for a server without a JSON_TABLE it can use may show none.
    private static Dictionary<string, string> TypesInScriptMySql(IDbCommand command, string schema, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string statements)
    {
        var types = tableName == null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : ColumnsWithoutAZone(Platform.MySQL, MatchColumnTypes.OnServer(Platform.MySQL, command, schema, tableName), declared, inScript: true);
        foreach (var (column, type) in TypesRead(Platform.MySQL, ReadWithoutAZone[Platform.MySQL], statements)) types[column] = type;
        return types;
    }

    /// <summary>The same for a merge script that DataTongs wrote, which reads the value as the type of the source's column.</summary>
    /// <param name="declared">For a preview, the columns as the package declares them; null for a deploy.</param>
    /// <param name="statements">The script's text without its data. A column whose type is not found in it is not judged.</param>
    /// <returns>What to refuse the script for, or what to warn of where the source's column holds a zone and the target's does not. That can be meant.</returns>
    internal static (string Problem, string Warning) InScript(Platform platform, IDbCommand command, string schema, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string statements, string content, bool isXml)
    {
        var engine = platform.GetBasePlatform();
        if (engine == Platform.PostgreSQL && ArraysNotCompared(platform, command, schema, tableName, declared, statements) is { } notCompared) return (notCompared, null);
        if (!(engine == Platform.PostgreSQL ? MayBeInUtc : MayHaveAnOffset).IsMatch(content)) return default;
        var own = TypesOfTheUsersOwn(platform, command, statements);
        var shown = TypesRead(platform, ReadWithoutAZone[engine], statements);
        foreach (var (column, type) in own.Where(c => HoldsNoZone(platform, c.Value, inScript: true))) shown[column] = TypeWithoutAZone(platform, type);
        var lost = isXml && engine == Platform.SqlServer ? [] : Offsets(platform, engine == Platform.MySQL ? TypesInScriptMySql(command, schema, tableName, declared, statements) : shown, content, isXml);
        LeaveToMySql(platform, command, lost);
        if (lost.Count > 0 && !shown.ContainsKey(lost[0].Column)) return ($"{Found(lost)} {LeftOut(platform, lost)}", null);
        if (lost.Count > 0)
            return (RefusesOffsets(platform, lost[0].Type) ? Refused(lost, lost[0].Type)
                : $"{Found(lost)} The script reads it as a type that holds no time zone, and this server would leave out the offset of '{lost[0].Value.Trim()}'. {TakeItOff(lost)}", null);

        if (tableName == null || !ReadWithAZone.TryGetValue(engine, out var withAZone)) return default;
        var read = TypesRead(platform, withAZone, statements);
        foreach (var (column, type) in own.Where(c => !HoldsNoZone(platform, c.Value, inScript: true))) read[column] = type;
        if (read.Count == 0) return default;
        var target = ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schema, tableName), declared);
        var filled = target.Where(c => read.ContainsKey(c.Key)).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);
        // PostgreSQL turns a moment in UTC into the session's zone as well.
        var moments = engine != Platform.PostgreSQL ? [] : ValuesOf(filled.Where(c => read[c.Key].Contains("timestamp")).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase), content, isXml, _ => TimeWithAnyZone);
        var left = moments.Count > 0 ? moments : Offsets(platform, filled, content, isXml);
        if (left.Count == 0) return default;
        var refused = left.Where(v => RefusesOffsets(platform, v.Type)).ToList();
        if (refused.Count > 0) return (Refused(refused, refused[0].Type), null);
        var table = TableNamed(platform, schema, tableName);
        var (to, value) = (left[0].Type, left[0].Value.Trim());
        if (moments.Count > 0)
            return (null, $"{Found(left, "a time with a time zone")} The column is a {to} in {table}, which holds none: what is stored is that moment in the deploying session's time zone. " +
                          $"A session in UTC stores a UTC time as written, and a session in another zone stores another time. Make the column a {to} with time zone, or generate the script from a {to} column.");
        var stored = OffsetAtTheEnd.Replace(value, "");
        return (null, $"{Found(left)} The column is a {(engine == Platform.PostgreSQL ? to : to.ToUpperInvariant())} in {table}, which holds no time zone: the offset is left out{(stored == value ? "" : $", and '{value}' is stored as '{stored}'")}. " +
                      $"To keep the offset, make the column a {(engine == Platform.PostgreSQL ? to + " with time zone" : "DATETIMEOFFSET")}.");
    }

    private static string TableNamed(Platform platform, string schema, string tableName) =>
        (string.IsNullOrEmpty(schema) ? "" : RowNeeds.Quoted(platform, schema) + ".") + RowNeeds.Quoted(platform, tableName);

    // PostgreSQL compares a timestamp with a timestamptz, and not an array of the one with an array of the other, so a script that updates stops there.
    private static string ArraysNotCompared(Platform platform, IDbCommand command, string schema, string tableName, IReadOnlyCollection<IDeliverableColumn> declared, string statements)
    {
        if (tableName == null || !GeneratedScriptContent.Updates(statements)) return null;
        var read = TypesRead(platform, ReadWithAZone[Platform.PostgreSQL], statements).Where(c => c.Value.EndsWith("[]", StringComparison.Ordinal)).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);
        if (read.Count == 0) return null;
        var (column, to) = ColumnsWithoutAZone(platform, MatchColumnTypes.OnServer(platform, command, schema, tableName), declared).FirstOrDefault(c => read.ContainsKey(c.Key));
        return column == null ? null : $"cannot be compared with column '{column}': the script reads it as a {to} with time zone[], and the column is a {to}[] in {TableNamed(platform, schema, tableName)}. " +
                                       $"Make the column a {to} with time zone[], or generate the script from a {to}[] column.";
    }

    // A script names an alias type or a domain by its own name. Only the server knows what it stands for.
    private static Dictionary<string, string> TypesOfTheUsersOwn(Platform platform, IDbCommand command, string statements)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var engine = platform.GetBasePlatform();
        if (command == null || engine == Platform.MySQL) return found;
        command.Parameters.Clear();
        command.CommandText = engine == Platform.SqlServer
            ? "SELECT t.[name], TYPE_NAME(t.system_type_id) FROM sys.types t WHERE t.is_user_defined = 1 AND t.is_assembly_type = 0 AND TYPE_NAME(t.system_type_id) IN ('datetime2', 'datetime', 'smalldatetime', 'time', 'datetimeoffset')"
            : "SELECT quote_ident(n.nspname) || '.' || quote_ident(t.typname), b.typname FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace JOIN pg_type b ON b.oid = t.typbasetype " +
              "WHERE t.typtype = 'd' AND b.typname IN ('timestamp', 'timestamptz', 'time', 'timetz', '_timestamp', '_timestamptz', '_time', '_timetz')";
        var types = new List<(string Name, string Type)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) types.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var (name, type) in types.Where(t => statements.Contains(t.Name, StringComparison.OrdinalIgnoreCase)))
        {
            var written = Regex.Escape(name);
            var read = Read(engine == Platform.SqlServer ? @$"\[(?<name>([^\]]|\]\])+)\] (?<type>{written})(?=\s*[,)\r\n])"
                : @$"::(?<type>{written})\s+AS ""(?<name>([^""]|"""")+)""|""(?<name>([^""]|"""")+)"" (?<type>{written}) PATH '");
            foreach (var column in TypesRead(platform, read, statements).Keys) found[column] = type;
        }
        return found;
    }

    private static readonly Regex OffsetAtTheEnd = Expression(@"\s*[-+][0-9:]+$");

    // How a script reads a column: in the WITH of OPENJSON, as a cast, or in the COLUMNS of XMLTABLE and JSON_TABLE.
    private static readonly Dictionary<Platform, Regex> ReadWithoutAZone = new()
    {
        [Platform.SqlServer] = Read(@"\[(?<name>([^\]]|\]\])+)\] (?<type>datetime2|datetime|smalldatetime|time)\b"),
        [Platform.PostgreSQL] = Read(@"::(?<type>timestamp|time)(\([0-6]\))?( without time zone)?(\[\])?(\s+END)?\s+AS ""(?<name>([^""]|"""")+)""|""(?<name>([^""]|"""")+)"" (?<type>timestamp|time)(\([0-6]\))?( without time zone)?(\[\])? PATH '"),
        [Platform.MySQL] = Read(@"`(?<name>([^`]|``)+)` (?<type>datetime|timestamp|date|time)(\([0-6]\))? PATH '| AS (?<type>datetime|date|time)(\([0-6]\))?\)+\s+AS `(?<name>([^`]|``)+)`")
    };

    private static readonly Dictionary<Platform, Regex> ReadWithAZone = new()
    {
        // A DATETIMEOFFSET is read as text of this length, out of Json and XML alike. Any other text with an offset loses it too.
        [Platform.SqlServer] = Read(@"\[(?<name>([^\]]|\]\])+)\] (?<type>nvarchar\(50\))|'(?<type>nvarchar\(50\))'\)\s+AS \[(?<name>([^\]]|\]\])+)\]"),
        [Platform.PostgreSQL] = Read(@"::(?<type>(timestamp|time)(\([0-6]\))? with time zone(\[\])?|(timestamptz|timetz)(\([0-6]\))?(\[\])?)(\s+END)?\s+AS ""(?<name>([^""]|"""")+)""|""(?<name>([^""]|"""")+)"" (?<type>(timestamp|time)(\([0-6]\))? with time zone(\[\])?|(timestamptz|timetz)(\([0-6]\))?(\[\])?) PATH '")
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

        Regex OffsetIn(string type) => platform.GetBasePlatform() == Platform.MySQL && type != "time" ? (type == "date" ? DateWithOffset : TimeWithOffsetMySql) : TimeWithOffset;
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
    internal static Dictionary<string, string> ColumnsWithoutAZone(Platform platform, IReadOnlyDictionary<string, string> onServer, IReadOnlyCollection<IDeliverableColumn> declared, bool inScript = false)
    {
        var found = onServer.Where(c => HoldsNoZone(platform, c.Value, inScript)).ToDictionary(c => c.Key, c => TypeWithoutAZone(platform, c.Value), StringComparer.OrdinalIgnoreCase);
        // Only the server knows what a type of the user's own is.
        foreach (var column in (declared ?? []).Where(c => c.DataType != null && !DeliveredTypes.IsUserType(platform, c.DataType)))
        {
            var name = Identifier.Unwrap(column.Name.Trim(), platform);
            if (HoldsNoZone(platform, column.DataType, inScript)) found[name] = TypeWithoutAZone(platform, column.DataType);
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

    // A content file's delivery stores a TIMESTAMP as the moment the value names. A script leaves it to the server.
    private static bool HoldsNoZone(Platform platform, string type, bool inScript) => platform.GetBasePlatform() switch
    {
        Platform.PostgreSQL => PostgreSqlWithoutAZone.IsMatch(type.Trim().ToLowerInvariant()),
        Platform.SqlServer => DeliveredTypes.TypeName(platform, type) is "datetime2" or "datetime" or "smalldatetime" or "time",
        _ => DeliveredTypes.TypeName(platform, type) is "datetime" or "date" or "time" || (inScript && DeliveredTypes.TypeName(platform, type) == "timestamp")
    };

    private static string TypeWithoutAZone(Platform platform, string type) => platform.GetBasePlatform() != Platform.PostgreSQL ? DeliveredTypes.TypeName(platform, type) : type.Contains("timestamp", StringComparison.OrdinalIgnoreCase) ? "timestamp" : "time";

    internal static bool ReadsOffsetsMySql(string serverVersion) =>
        serverVersion != null && !serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) && VersionHelper.ParsePatchComparable(serverVersion, Platform.MySQL) is >= 80019;
}
