// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Npgsql;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Counts, in a preview, the stored rows that would stop what the deploy adds: a unique index or key, a foreign key, a check
/// or NOT NULL. The rows are read as the deploy leaves them at that point: a new column holds its default, a renamed one has
/// its new name. Only what the preview has listed as a change is read, so an unchanged package reads no table.
/// </summary>
internal sealed class StoredRowsPreview(Platform platform, IDbCommand command, string database, IReadOnlyList<ChangeAuditRow> audit,
    Func<string, string, bool> rowsAreDelivered, string indexOnlyTables = null)
{
    internal sealed record Finding(string ObjectType, string ObjectName, long Rows, string What, string Unchecked = null, bool Refused = false)
    {
        public string Detail => Rows == 0 ? What : $"{Rows.ToString(CultureInfo.InvariantCulture)} row(s) {What}";
    }

    private sealed record DeclaredColumn(string Schema, string Table, string Name, string DataType, bool Nullable, string Default, string Generated, bool Numbered, string Check);
    private sealed record LiveColumn(string Name, bool Nullable, bool Numbered);

    private readonly Platform _engine = platform.GetBasePlatform();
    private readonly Dictionary<string, List<LiveColumn>> _live = [];
    private List<DeclaredColumn> _columns = [];

    private StringComparer Names => _engine == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public List<Finding> Run()
    {
        var wanted = audit.Where(r => r.Action is "wouldCreate" or "wouldModify" && r.ObjectType is "index" or "constraint" or "foreignKey" or "column")
            .Where(r => !audit.Any(f => f.Action is "wouldFail" or "wouldRefuse" && SameName(f.ObjectName, r.ObjectName))).ToList();
        var findings = new List<Finding>();
        if (wanted.Count == 0) return findings;

        // An index-only template has no working tables but the one of indexes, and on SQL Server not that one after its step.
        if (indexOnlyTables != null)
        {
            var declared = _engine == Platform.SqlServer ? UniqueIndexesOf(indexOnlyTables) : Read(UniqueSql, UniqueIndex);
            foreach (var (schema, table) in declared.Select(i => (i.Schema, i.Table)).Distinct())
                _columns.AddRange(Live(schema, table).Select(l => new DeclaredColumn(schema, table, l.Name, "", l.Nullable, "", "", l.Numbered, "")));
            RepeatedKeys(findings, wanted, declared);
            return findings;
        }

        _columns = Read(ColumnsSql, r => new DeclaredColumn(Text(r, 0), Text(r, 1), Text(r, 2), Text(r, 3), Flag(r, 4), Text(r, 5), Text(r, 6), Flag(r, 7), Text(r, 8)));
        foreach (var column in _columns)
        {
            var name = Key(column.Schema, column.Table, column.Name);
            if (Wanted(wanted, "column", name, "wouldModify") is { } changed && !column.Nullable)
                Count(findings, changed, "hold NULL", () => NullRows(column));
            if (Wanted(wanted, "column", name, "wouldModify") is { } retyped && column is { Generated: "", Numbered: false })
                Converted(findings, retyped, column);
            if (_engine == Platform.MySQL && Wanted(wanted, "column", name, "wouldModify") is { } numbered)
                NumberedUnderAForeignKey(findings, numbered, column);
            if (_engine != Platform.MySQL && column is { Nullable: false, Default: "", Generated: "", Numbered: false } && Wanted(wanted, "column", name, "wouldCreate") is { } added)
                Count(findings, added, "would hold NULL, and the new column is NOT NULL without a default", () => Live(column.Schema, column.Table).Count == 0 ? null
                    : $"SELECT {CountOf} FROM {Qualified(column.Schema, column.Table)}");
            if (column.Check == "") continue;
            foreach (var row in new[] { Wanted(wanted, "constraint", name + " (check)"), Wanted(wanted, "constraint", Key(column.Schema, column.Table, $"CK_{column.Table}_{column.Name}")),
                         _engine == Platform.MySQL ? Wanted(wanted, "column", name) : null }.Where(r => r != null))
                Count(findings, row, "break its check", () => CheckRows(column.Schema, column.Table, column.Check));
        }

        foreach (var (schema, table, name, expression) in Read(ChecksSql, r => (Text(r, 0), Text(r, 1), Text(r, 2), Text(r, 3))))
            if (Wanted(wanted, "constraint", Key(schema, table, name)) is { } row)
                Count(findings, row, "break it", () => CheckRows(schema, table, expression));

        RepeatedKeys(findings, wanted, Read(UniqueSql, UniqueIndex));

        foreach (var (schema, table, name, list, parentSchema, parent, parentList) in Read(ForeignKeysSql, r => (Text(r, 0), Text(r, 1), Text(r, 2), Text(r, 3), Text(r, 4), Text(r, 5), Text(r, 6))))
        {
            if (Wanted(wanted, "foreignKey", Key(schema, table, name)) is not { } row) continue;
            var relatedSchema = parentSchema == "" ? schema : parentSchema;
            if (rowsAreDelivered(Bare(schema), Bare(table)) || rowsAreDelivered(Bare(relatedSchema), Bare(parent)))
                findings.Add(new Finding(row.ObjectType, row.ObjectName, 0, "", "the package writes rows before the key is added"));
            else
                Count(findings, row, "have no matching row in the referenced table", () => OrphanRows(schema, table, list, relatedSchema, parent, parentList));
        }
        return findings.DistinctBy(f => (f.ObjectType, f.ObjectName, f.What)).ToList();
    }

    private void RepeatedKeys(List<Finding> findings, List<ChangeAuditRow> wanted, List<DeclaredUnique> indexes)
    {
        foreach (var i in indexes)
            if ((Wanted(wanted, "index", Key(i.Schema, i.Table, i.Name)) ?? Wanted(wanted, "constraint", Key(i.Schema, i.Table, i.Name))) is { } row)
                Count(findings, row, "share a key value", () => RepeatedRows(i.Schema, i.Table, i.Columns, i.Filter, i.NullsRepeat));
    }

    private sealed record DeclaredUnique(string Schema, string Table, string Name, string Columns, string Filter, bool NullsRepeat);

    private static DeclaredUnique UniqueIndex(IDataRecord r) => new(Text(r, 0), Text(r, 1), Text(r, 2), Text(r, 3), Text(r, 4), Flag(r, 5));

    // Of two variants of one index only the server knows which applies, so neither is read.
    private static List<DeclaredUnique> UniqueIndexesOf(string tables) =>
        JArray.Parse(tables).OfType<JObject>().SelectMany(t => (t["Indexes"] as JArray ?? []).OfType<JObject>().Select(i => (Table: t, Index: i)))
            .Select(x => (x.Index, Unique: new DeclaredUnique((string)x.Table["Schema"] ?? "dbo", (string)x.Table["Name"], (string)x.Index["Name"], (string)x.Index["IndexColumns"] ?? "", (string)x.Index["FilterExpression"] ?? "", true)))
            .GroupBy(x => (Undelimited(x.Unique.Schema), Undelimited(x.Unique.Table), Undelimited(x.Unique.Name))).Where(g => g.Count() == 1).Select(g => g.Single())
            .Where(x => new[] { "Unique", "PrimaryKey", "UniqueConstraint" }.Any(p => (bool?)x.Index[p] == true) && (bool?)x.Index["ColumnStore"] != true && (bool?)x.Index["Disabled"] != true)
            .Select(x => x.Unique).ToList();

    private static bool SameName(string a, string b) => string.Equals(Undelimited(a), Undelimited(b), StringComparison.OrdinalIgnoreCase);
    private static string Undelimited(string name) => (name ?? "").Replace("[", "").Replace("]", "").Replace("`", "").Replace("\"", "");

    private ChangeAuditRow Wanted(List<ChangeAuditRow> rows, string type, string name, string action = null) =>
        rows.Find(r => r.ObjectType == type && (action == null || r.Action == action) && Names.Equals(Undelimited(r.ObjectName), Undelimited(name)));

    private string Key(string schema, string table, string name) => _engine == Platform.MySQL ? $"{table}.{name}" : $"{schema}.{table}.{name}";

    // An account that may preview may still not read the table, and a declared expression can be one only the deploy's own
    // statement takes: then the preview says the rows were not read, and is otherwise what it was.
    private void Count(List<Finding> findings, ChangeAuditRow row, string what, Func<string> sql)
    {
        try
        {
            if (sql() is not { } statement) return;
            command.Parameters.Clear();
            command.CommandText = statement;
            var rows = Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            if (rows > 0) findings.Add(new Finding(row.ObjectType, row.ObjectName, rows, what));
        }
        catch (DbException e)
        {
            // The expression fails on a stored row, as it will in the deploy; anything else says nothing of the rows.
            findings.Add(Judge(e) == false ? new Finding(row.ObjectType, row.ObjectName, 0, $"stored rows make it fail: {e.Message}") : new Finding(row.ObjectType, row.ObjectName, 0, what, e.Message));
        }
    }

    // A type change: first whether the server takes the pair of types at all, which no row decides, then whether the stored
    // values fit. MySQL and MariaDB convert any pair, and a CAST of theirs only warns, so the values are counted by rule.
    private void Converted(List<Finding> findings, ChangeAuditRow row, DeclaredColumn column)
    {
        var type = Regex.Match(column.DataType, _engine == Platform.SqlServer ? @"^(\[[^\]]+\]|\w+)(\.(\[[^\]]+\]|\w+))?\s*(\([^)]*\))?" : "^.*$", RegexOptions.Singleline).Value.Trim();
        var table = Qualified(column.Schema, column.Table);
        var name = Quote(column.Name);
        var now = "";
        try
        {
            var live = Read(LiveTypeSql(column, table, type), r => (Type: Text(r, 0), Differs: Flag(r, 1), Cast: Text(r, 2)));
            if (live.Count == 0 || !live[0].Differs) return;
            now = live[0].Type.ToUpperInvariant();
            if (_engine == Platform.MySQL)
            {
                if (Strict && MySqlMisfit(live[0].Type, type, name) is { } misfit)
                    Count(findings, row, $"do not fit {type}", () => $"SELECT COUNT(*) FROM {table} WHERE {name} IS NOT NULL AND ({misfit})");
                return;
            }
            if (live[0].Cast == "")
                Execute(_engine == Platform.SqlServer
                    ? $"DECLARE @Probe TABLE (v {type} NULL); INSERT @Probe SELECT TOP (0) {name} FROM {table}"
                    : $"DROP TABLE IF EXISTS pg_temp.\"SchemaSmithTypeProbe\"; CREATE TEMPORARY TABLE \"SchemaSmithTypeProbe\" (v {type}); INSERT INTO pg_temp.\"SchemaSmithTypeProbe\" SELECT {name} FROM {table} WHERE FALSE; DROP TABLE pg_temp.\"SchemaSmithTypeProbe\"");
            var length = Regex.Match(type, @"^\[?(n?varchar|n?char|character varying|character|varbinary|binary)\]?\s*\((\d+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (length.Success && live[0].Cast == "")
            {
                // An integer too long for a VARCHAR is stored as '*' without an error, which the type-change warning names.
                if (_engine == Platform.SqlServer && type[type[0] == '[' ? 1 : 0] is not ('n' or 'N') && Regex.IsMatch(live[0].Type, "^(bit|tinyint|smallint|int|bigint)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return;
                var measured = _engine == Platform.PostgreSQL ? $"char_length(rtrim(CAST({name} AS TEXT)))"
                    : length.Groups[1].Value.EndsWith("binary", StringComparison.OrdinalIgnoreCase) ? $"DATALENGTH({name})" : $"LEN(CONVERT(NVARCHAR(MAX), {name}))";
                Count(findings, row, $"are too long for {type}", () => $"SELECT {CountOf} FROM {table} WHERE {measured} > {length.Groups[2].Value}");
                return;
            }
            Execute(_engine == Platform.SqlServer
                ? $"SELECT CHECKSUM_AGG(BINARY_CHECKSUM(CONVERT({type}, {name}))) FROM {table}"
                : $"SELECT COUNT({(live[0].Cast == "" ? $"CAST({name} AS {type})" : live[0].Cast)}) FROM {table}");
        }
        catch (DbException e) when (Judge(e) is { } refused)
        {
            findings.Add(new Finding(row.ObjectType, row.ObjectName, 0, refused ? $"the server does not change {now} to {type}: {e.Message}" : $"stored rows do not convert to {type}: {e.Message}", Refused: refused));
        }
        catch (DbException e)
        {
            findings.Add(new Finding(row.ObjectType, row.ObjectName, 0, "", e.Message));
        }
    }

    // True: no row changes the answer. False: a stored value did not convert. Null: something else, such as a missing right.
    private static bool? Judge(DbException e) => e switch
    {
        PostgresException { SqlState: "42804" or "42846" } => true,
        PostgresException p when p.SqlState.StartsWith("22", StringComparison.Ordinal) || p.SqlState == "23514" => false,
        SqlServerErrorException { Number: 206 or 257 or 529 } => true,
        SqlServerErrorException { Number: 220 or 232 or 235 or 241 or 242 or 244 or 245 or 248 or 295 or 296 or 2628 or 8114 or 8115 or 8152 or 8134 or 8169 or (>= 9400 and <= 9499) } => false,
        _ => null,
    };

    private string LiveTypeSql(DeclaredColumn column, string table, string type) => _engine switch
    {
        Platform.SqlServer => $"""
            SELECT t.spelled, CASE WHEN REPLACE(t.spelled, ' ', '') = REPLACE(REPLACE(REPLACE({Literal(type)}, ' ', ''), '[', ''), ']', '') THEN 0 ELSE 1 END, ''
              FROM sys.columns c
             CROSS APPLY (SELECT TYPE_NAME(c.user_type_id) + CASE WHEN TYPE_NAME(c.user_type_id) IN ('decimal', 'numeric') THEN '(' + CAST(c.[precision] AS VARCHAR(5)) + ',' + CAST(c.scale AS VARCHAR(5)) + ')'
                                 WHEN TYPE_NAME(c.user_type_id) IN ('varchar', 'char', 'nvarchar', 'nchar', 'varbinary', 'binary') THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length / CASE WHEN TYPE_NAME(c.user_type_id) LIKE 'n%' THEN 2 ELSE 1 END AS VARCHAR(5)) END + ')'
                                 WHEN TYPE_NAME(c.user_type_id) IN ('datetime2', 'time', 'datetimeoffset') THEN '(' + CAST(c.scale AS VARCHAR(5)) + ')' ELSE '' END AS spelled) t
             WHERE c.object_id = OBJECT_ID({Literal(table)}) AND c.name = {Literal(Bare(column.Name))}
            """,
        Platform.PostgreSQL => $"""
            SELECT pg_catalog.format_type(a.atttypid, a.atttypmod), CASE WHEN "SchemaSmith"."DataTypeKey"(pg_catalog.format_type(a.atttypid, a.atttypmod)) <> "SchemaSmith"."DataTypeKey"({Literal(type)}) THEN 1 ELSE 0 END,
                   "SchemaSmith"."ColumnTypeCast"({Literal(column.Schema)}, {Literal(column.Table)}, {Literal(column.Name)}, {Literal(type)})
              FROM pg_catalog.pg_attribute a WHERE a.attrelid = to_regclass({Literal(table)}) AND a.attname = {Literal(column.Name)} AND NOT a.attisdropped
            """,
        _ => $"SELECT COLUMN_TYPE, IF(LOWER(COLUMN_TYPE) = LOWER({Literal(type)}), 0, 1), '' FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = {Literal(database)} AND TABLE_NAME = {Literal(Bare(column.Table))} AND COLUMN_NAME = {Literal(Bare(column.Name))}",
    };

    // The condition a stored value meets when a strict MySQL or MariaDB refuses it for the type, or null where there is none to state.
    internal static string MySqlMisfit(string from, string to, string name)
    {
        var target = Regex.Match(to.Trim(), @"^(\w+)\s*(?:\((.*)\))?(.*)$", RegexOptions.Singleline);
        var type = target.Groups[1].Value.ToUpperInvariant();
        var arguments = target.Groups[2].Value;
        var unsigned = target.Groups[3].Value.Contains("unsigned", StringComparison.OrdinalIgnoreCase);
        var text = Regex.IsMatch(from, "^(var)?char|text|^enum|^set", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var notANumber = text ? $"{name} NOT REGEXP '^[[:space:]]*[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)?[[:space:]]*$' OR " : "";
        var number = $"CAST({name} AS DECIMAL(65,10))";
        if (!text && !Regex.IsMatch(from, "int|^dec|^num|^float|^double|^real|^year", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && type is not ("CHAR" or "VARCHAR" or "DATE" or "DATETIME" or "TIMESTAMP")) return null;
        switch (type)
        {
            case "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "INTEGER" or "BIGINT":
                var bits = type switch { "TINYINT" => 8, "SMALLINT" => 16, "MEDIUMINT" => 24, "BIGINT" => 64, _ => 32 };
                var low = unsigned ? 0 : -System.Numerics.BigInteger.Pow(2, bits - 1);
                var high = System.Numerics.BigInteger.Pow(2, unsigned ? bits : bits - 1) - 1;
                return $"{notANumber}ROUND({number}) < {low} OR ROUND({number}) > {high}";
            case "DECIMAL" or "NUMERIC" or "DEC" or "FIXED":
                var parts = arguments.Split(',');
                var precision = int.TryParse(parts[0], out var p) ? p : 10;
                var scale = parts.Length > 1 && int.TryParse(parts[1], out var s) ? s : 0;
                return $"{notANumber}ABS(ROUND({number}, {Math.Min(scale, 10)})) >= {System.Numerics.BigInteger.Pow(10, precision - scale)}{(unsigned ? $" OR {number} < 0" : "")}";
            case "CHAR" or "VARCHAR" when int.TryParse(arguments, out var length):
                return $"CHAR_LENGTH({name}) > {length}";
            case "DATE" or "DATETIME" or "TIMESTAMP":
                return $"CAST({name} AS DATETIME) IS NULL";
            default:
                return null;
        }
    }

    private void Execute(string sql)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private List<T> Read<T>(string sql, Func<IDataRecord, T> map)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private static string Text(IDataRecord r, int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim() ?? "";
    private static bool Flag(IDataRecord r, int i) => !r.IsDBNull(i) && Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture) != 0;

    private string Bare(string name) => Identifier.Unwrap(name, platform);

    private string Quote(string name) => _engine switch
    {
        Platform.SqlServer => $"[{Identifier.EscapeDelimited(Bare(name), platform)}]",
        Platform.PostgreSQL => $"\"{Identifier.EscapeDelimited(Bare(name), platform)}\"",
        _ => $"`{Identifier.EscapeDelimited(Bare(name), platform)}`",
    };

    private string Qualified(string schema, string table) => $"{Quote(_engine == Platform.MySQL && schema == "" ? database : schema)}.{Quote(table)}";

    private string Literal(string text) => (_engine == Platform.SqlServer ? "N'" : "'") + (_engine == Platform.MySQL ? text.Replace("\\", "\\\\") : text).Replace("'", "''") + "'";

    private List<LiveColumn> Live(string schema, string table)
    {
        var name = Qualified(schema, table);
        if (_live.TryGetValue(name, out var known)) return known;
        return _live[name] = Read(_engine switch
        {
            Platform.SqlServer => $"SELECT name, CAST(is_nullable AS INT), 0 FROM sys.columns WHERE object_id = OBJECT_ID({Literal(name)})",
            Platform.PostgreSQL => $"SELECT attname::TEXT, CASE WHEN attnotnull THEN 0 ELSE 1 END, 0 FROM pg_catalog.pg_attribute WHERE attrelid = to_regclass({Literal(name)}) AND attnum > 0 AND NOT attisdropped",
            _ => $"SELECT COLUMN_NAME, IF(IS_NULLABLE = 'YES', 1, 0), IF(EXTRA LIKE '%auto_increment%', 1, 0) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = {Literal(schema == "" ? database : Bare(schema))} AND TABLE_NAME = {Literal(Bare(table))}",
        }, r => new LiveColumn(Text(r, 0), Flag(r, 1), Flag(r, 2)));
    }

    // The preview's working tables name a renamed column as the server still does; an expression has the name declared.
    private string DeclaredName(DeclaredColumn column)
    {
        var bare = Bare(column.Name);
        if (bare.StartsWith("new:", StringComparison.Ordinal)) return bare[4..];
        var live = Key(column.Schema, column.Table, column.Name);
        var renamed = audit.FirstOrDefault(r => r is { Action: "wouldRename", ObjectType: "column" } && Names.Equals(Undelimited(r.Detail), Undelimited(live)));
        return renamed == null ? bare : Identifier.SplitQualifiedParts(renamed.ObjectName, platform)[^1];
    }

    private string CountOf => _engine == Platform.SqlServer ? "COUNT_BIG(*)" : "COUNT(*)";

    // Without a strict sql_mode MySQL and MariaDB change a value that does not fit instead of refusing it, a NULL included.
    private bool Strict => _strict ??= Read("SELECT IF(@@SESSION.sql_mode LIKE '%STRICT_TRANS_TABLES%' OR @@SESSION.sql_mode LIKE '%STRICT_ALL_TABLES%', 1, 0)", r => Flag(r, 0))[0];
    private bool? _strict;

    private string NullRows(DeclaredColumn column) =>
        Live(column.Schema, column.Table).Find(l => Names.Equals(l.Name, Bare(column.Name))) is not { Nullable: true } ? null
        : !column.Numbered ? _engine == Platform.MySQL && !Strict ? null : $"SELECT {CountOf} FROM {Qualified(column.Schema, column.Table)} WHERE {Quote(column.Name)} IS NULL"
        // The server numbers the NULL rows of a column that becomes AUTO_INCREMENT; MariaDB cannot where a 0 is stored too.
        : platform == Platform.MariaDb ? $"SELECT IF(SUM({Quote(column.Name)} = 0) > 0, SUM({Quote(column.Name)} IS NULL), 0) FROM {Qualified(column.Schema, column.Table)}"
        : null;

    // A foreign key keeps its columns as they are on some servers, AUTO_INCREMENT included, whatever the rows are.
    private void NumberedUnderAForeignKey(List<Finding> findings, ChangeAuditRow row, DeclaredColumn column)
    {
        if (Live(column.Schema, column.Table).Find(l => Names.Equals(l.Name, Bare(column.Name))) is not { } live || live.Numbered == column.Numbered) return;
        var refuses = platform == Platform.MariaDb ? MariaDbKeepsAutoIncrementUnderAForeignKey(Read("SELECT VERSION()", r => Text(r, 0))[0]) : true;
        if (refuses == false) return;
        var key = Read($"""
            SELECT TABLE_NAME, CONSTRAINT_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
             WHERE TABLE_SCHEMA = {Literal(database)} AND REFERENCED_TABLE_SCHEMA = {Literal(database)} AND REFERENCED_TABLE_NAME = {Literal(Bare(column.Table))} AND REFERENCED_COLUMN_NAME = {Literal(Bare(column.Name))}
            UNION ALL
            SELECT TABLE_NAME, CONSTRAINT_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
             WHERE TABLE_SCHEMA = {Literal(database)} AND TABLE_NAME = {Literal(Bare(column.Table))} AND COLUMN_NAME = {Literal(Bare(column.Name))} AND REFERENCED_TABLE_NAME IS NOT NULL
            """, r => $"{Text(r, 0)}.{Text(r, 1)}").Find(k => !audit.Any(a => a is { Action: "wouldDrop", ObjectType: "foreignKey" } && SameName(a.ObjectName, k)));
        if (key == null) return;
        findings.Add(new Finding(row.ObjectType, row.ObjectName, 0,
            $"{(refuses == true ? "the server does not change" : "this MariaDB version may not change")} AUTO_INCREMENT on a column foreign key {key} uses", Refused: refuses == true));
    }

    // Measured: 10.2, 10.3 and 10.6.8 refuse it; 10.4.34, 10.5.29, 10.6.20, 11.4 and later make it. Null for the versions between.
    internal static bool? MariaDbKeepsAutoIncrementUnderAForeignKey(string version)
    {
        if (!Version.TryParse(Regex.Match(version, @"^\d+\.\d+\.\d+").Value, out var v)) return null;
        if (v < new Version(10, 4) || (v >= new Version(10, 6) && v <= new Version(10, 6, 8))) return true;
        if (v >= new Version(11, 4) || (v.Major == 10 && v.Build >= v.Minor switch { 4 => 34, 5 => 29, 6 => 20, _ => int.MaxValue })) return false;
        return null;
    }

    private string CheckRows(string schema, string table, string expression) =>
        RowsOf(schema, table, expression) is { } rows ? $"SELECT {CountOf} FROM {rows} WHERE NOT ({expression})" : null;

    private string RepeatedRows(string schema, string table, string list, string filter, bool nullsRepeat)
    {
        var keys = Identifier.SplitDelimitedList(list, platform).Select(k => KeyPart(schema, table, k)).ToList();
        if (keys.Count == 0 || RowsOf(schema, table, string.Join(" ", keys) + " " + filter) is not { } rows) return null;
        var conditions = nullsRepeat ? [] : keys.Select(k => $"{k} IS NOT NULL").ToList();
        if (filter != "") conditions.Add($"({filter})");
        return $"SELECT COALESCE(SUM(g.n), 0) FROM (SELECT {CountOf} AS n FROM {rows}{(conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))} "
               + $"GROUP BY {string.Join(", ", keys)} HAVING {CountOf} > 1) g";
    }

    private string OrphanRows(string schema, string table, string list, string parentSchema, string parent, string parentList)
    {
        var keys = Identifier.SplitDelimitedList(list, platform).Select(k => KeyPart(schema, table, k)).ToList();
        var related = Identifier.SplitDelimitedList(parentList, platform);
        if (keys.Count == 0 || keys.Count != related.Count || RowsOf(schema, table, string.Join(" ", keys), "c") is not { } rows) return null;
        var parentColumns = Live(parentSchema, parent);
        // A referenced table that the deploy creates is empty when the key is added.
        var unmatched = "";
        if (parentColumns.Count > 0)
        {
            if (!related.TrueForAll(k => parentColumns.Exists(l => Names.Equals(l.Name, Bare(k))))) return null;
            unmatched = $" AND NOT EXISTS (SELECT 1 FROM {Qualified(parentSchema, parent)} p WHERE {string.Join(" AND ", keys.Select((k, i) => $"p.{Quote(related[i])} = c.{k}"))})";
        }
        return $"SELECT {CountOf} FROM {rows} WHERE {string.Join(" AND ", keys.Select(k => $"c.{k} IS NOT NULL"))}{unmatched}";
    }

    // An entry of a key list: a column, perhaps with a prefix length (MySQL), a collation or a direction; or an expression.
    private string KeyPart(string schema, string table, string entry)
    {
        foreach (var column in _columns.Where(c => c.Schema == schema && c.Table == table).OrderByDescending(c => c.Name.Length))
            foreach (var spelled in new[] { Quote(column.Name), Bare(column.Name) })
            {
                if (!entry.StartsWith(spelled, _engine == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) continue;
                var rest = entry[spelled.Length..].Trim();
                if (rest.Length > 0 && rest.Length == entry.Length - spelled.Length && rest[0] != '(') continue;
                var name = Quote(DeclaredName(column));
                if (_engine == Platform.MySQL && rest.StartsWith('(') && rest.IndexOf(')') is var end and > 1) return $"LEFT({name}, {rest[1..end]})";
                return _engine == Platform.PostgreSQL && rest.StartsWith("COLLATE ", StringComparison.OrdinalIgnoreCase)
                    ? $"{name} COLLATE {rest[8..].Trim().Split(' ')[0]}" : name;
            }
        foreach (var direction in new[] { " DESC", " ASC" })
            if (entry.EndsWith(direction, StringComparison.OrdinalIgnoreCase)) return entry[..^direction.Length].Trim();
        return entry;
    }

    // The table's rows with the columns the text names, as the deploy leaves them; null where the table is not there yet, or
    // where a column's values are only known once it is.
    private string RowsOf(string schema, string table, string text, string alias = "r")
    {
        var live = Live(schema, table);
        if (live.Count == 0) return null;
        var columns = _columns.Where(c => c.Schema == schema && c.Table == table).ToList();
        var named = columns.Where(c => Mentions(text, c)).ToList();
        var computed = named.Where(c => c.Generated != "" && !IsLive(c)).ToList();
        named = named.Except(computed).Union(columns.Where(c => c.Generated == "" && computed.Exists(g => Mentions(g.Generated, c)))).ToList();
        if (named.Exists(c => c.Numbered && !IsLive(c))) return null;
        var inner = named.Select(c => $"{(IsLive(c) ? Quote(c.Name) : NewValue(c))} AS {Quote(DeclaredName(c))}").ToList();
        // A live column the package does not declare can be named too.
        inner.AddRange(live.Where(l => text.Contains(l.Name, StringComparison.OrdinalIgnoreCase)
                                       && !columns.Exists(c => Names.Equals(DeclaredName(c), l.Name) || Names.Equals(Bare(c.Name), l.Name))).Select(l => Quote(l.Name)));
        if (inner.Count == 0) inner.Add("1 AS one");
        var rows = $"(SELECT {string.Join(", ", inner)} FROM {Qualified(schema, table)})";
        return computed.Count == 0 ? $"{rows} {alias}"
            : $"(SELECT b.*, {string.Join(", ", computed.Select(c => $"({c.Generated}) AS {Quote(DeclaredName(c))}"))} FROM {rows} b) {alias}";

        bool IsLive(DeclaredColumn c) => live.Exists(l => Names.Equals(l.Name, Bare(c.Name)));
        bool Mentions(string expression, DeclaredColumn c) => expression.Contains(DeclaredName(c), StringComparison.OrdinalIgnoreCase);
    }

    private string NewValue(DeclaredColumn column)
    {
        if (column.Default != "") return $"({column.Default})";
        // MySQL and MariaDB give every row the type's own empty value.
        if (_engine == Platform.MySQL && !column.Nullable) return "0";
        return _engine == Platform.PostgreSQL ? $"CAST(NULL AS {column.DataType})" : "NULL";
    }

    private string ColumnsSql => _engine switch
    {
        Platform.SqlServer => """
            SELECT [Schema], [TableName], [ColumnName], [DataType], CAST([Nullable] AS INT), [Default], [ComputedExpression],
                   CASE WHEN [DataType] LIKE '%IDENTITY%' OR [DataType] LIKE '%ROWVERSION%' OR [DataType] LIKE 'TIMESTAMP%' THEN 1 ELSE 0 END, [CheckExpression]
              FROM #Columns WITH (NOLOCK)
            """,
        Platform.PostgreSQL => """
            SELECT "TableSchema", "TableName", "Name", "DataType", CASE WHEN "Nullable" THEN 1 ELSE 0 END, "Default", "GenerationExpression",
                   CASE WHEN ("Generated" <> 'NEVER' AND "GenerationExpression" = '') OR "DataType" ILIKE '%serial%' THEN 1 ELSE 0 END, "CheckExpression"
              FROM pg_temp.temp_columns
            """,
        _ => """
            SELECT '', SchemaSmith_StripBacktickWrapping(TableName), SchemaSmith_StripBacktickWrapping(ColumnName), DataType, IsNullable, DefaultValue, GeneratedExpression, IsAutoIncrement, CheckExpression
              FROM _SchemaSmith_Columns
            """,
    };

    private string ChecksSql => _engine switch
    {
        Platform.SqlServer => "SELECT [Schema], [TableName], [ConstraintName], [Expression] FROM #CheckConstraints WITH (NOLOCK) WHERE ISNULL([Validated], 1) = 1 AND ISNULL([Enforced], 1) = 1",
        Platform.PostgreSQL => """SELECT "TableSchema", "TableName", "Name", "Expression" FROM pg_temp.temp_checks WHERE COALESCE("Validated", TRUE) AND COALESCE("Enforced", TRUE)""",
        _ => "SELECT '', SchemaSmith_StripBacktickWrapping(TableName), SchemaSmith_StripBacktickWrapping(ConstraintName), Expression FROM _SchemaSmith_CheckConstraints WHERE COALESCE(Enforced, 1) = 1",
    };

    private string UniqueSql => _engine switch
    {
        Platform.SqlServer => """
            SELECT [Schema], [TableName], [IndexName], [IndexColumns], [FilterExpression], 1 FROM #Indexes WITH (NOLOCK)
             WHERE ([Unique] = 1 OR [PrimaryKey] = 1 OR [UniqueConstraint] = 1) AND ISNULL([ColumnStore], 0) = 0 AND ISNULL([Disabled], 0) = 0
            """,
        Platform.PostgreSQL => """
            SELECT "TableSchema", "TableName", "Name", "IndexColumns", "FilterExpression", CASE WHEN "NullsNotDistinct" THEN 1 ELSE 0 END FROM pg_temp.temp_indexes
             WHERE ("Unique" OR "PrimaryKey" OR "UniqueConstraint") AND NOT COALESCE("WithoutOverlaps", FALSE)
            """,
        _ => """
            SELECT '', SchemaSmith_StripBacktickWrapping(TableName), SchemaSmith_StripBacktickWrapping(IndexName), IndexColumns, '', 0 FROM _SchemaSmith_Indexes
             WHERE (IsUnique = 1 OR IsPrimaryKey = 1) AND COALESCE(WithoutOverlaps, 0) = 0
            """,
    };

    private string ForeignKeysSql => _engine switch
    {
        Platform.SqlServer => "SELECT [Schema], [TableName], [KeyName], [Columns], [RelatedTableSchema], [RelatedTable], [RelatedColumns] FROM #ForeignKeys WITH (NOLOCK) WHERE ISNULL([Validated], 1) = 1 AND ISNULL([Enforced], 1) = 1",
        Platform.PostgreSQL => """SELECT "TableSchema", "TableName", "Name", "Columns", "RelatedTableSchema", "RelatedTable", "RelatedColumns" FROM pg_temp.temp_fks WHERE COALESCE("Validated", TRUE) AND COALESCE("Enforced", TRUE)""",
        _ => "SELECT '', SchemaSmith_StripBacktickWrapping(TableName), SchemaSmith_StripBacktickWrapping(KeyName), Columns, RelatedTableSchema, SchemaSmith_StripBacktickWrapping(RelatedTable), RelatedColumns FROM _SchemaSmith_ForeignKeys",
    };
}
