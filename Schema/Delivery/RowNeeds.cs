// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// What a table asks of each row delivered to it. A row without its key was read as one whose key is NULL: it matched nothing,
/// so a deleting delivery removed the rows it stood for, or the server gave it a new key at each deploy.
/// </summary>
/// <param name="NotNull">The columns that hold no NULL and that the server does not compute.</param>
/// <param name="Filled">Those of them the server can fill when no row has a value: an identity, or a column with a default.</param>
/// <param name="Match">The columns the delivery finds a row by.</param>
internal sealed record RowNeeds(HashSet<string> NotNull, HashSet<string> Filled, IReadOnlyCollection<string> Match)
{
    /// <summary>The server has the table.</summary>
    internal bool Exists { get; init; }

    internal static RowNeeds None() => new(Names([]), Names([]), []);

    private static HashSet<string> Names(IEnumerable<string> names) => names.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>As the server has the table; nothing is asked where it does not have it.</summary>
    /// <param name="schemaOrDb">Null or empty for the one the session is in.</param>
    /// <param name="match">Reads the match columns, by the columns that hold no NULL; asked only of a table that has some.</param>
    internal static RowNeeds OnServer(Platform platform, IDbCommand command, string schemaOrDb, string tableName, Func<IReadOnlyCollection<string>> match)
    {
        var needs = None();
        if (command == null) return needs;
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap((schemaOrDb ?? "").Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() switch
        {
            // Hidden columns are the server's own, and so are a rowversion and the period of a temporal table.
            Platform.SqlServer => """
SELECT c.[name], CAST(1 - c.is_nullable AS BIT), CAST(CASE WHEN c.is_identity = 1 OR c.default_object_id <> 0 THEN 1 ELSE 0 END AS BIT)
  FROM sys.columns c
 WHERE c.[object_id] = OBJECT_ID(CASE WHEN @schema = N'' THEN N'' ELSE QUOTENAME(@schema) + N'.' END + QUOTENAME(@table))
   AND c.is_computed = 0 AND c.system_type_id <> 189
   AND ISNULL(COLUMNPROPERTY(c.[object_id], c.[name], 'GeneratedAlwaysType'), 0) = 0
   AND ISNULL(COLUMNPROPERTY(c.[object_id], c.[name], 'IsHidden'), 0) = 0
""",
            Platform.PostgreSQL => """
SELECT a.attname, a.attnotnull, a.atthasdef OR a.attidentity <> ''
  FROM pg_attribute a
 WHERE a.attrelid = to_regclass(CASE WHEN @schema = '' THEN '' ELSE quote_ident(@schema) || '.' END || quote_ident(@table))
   AND a.attnum > 0 AND NOT a.attisdropped AND a.attgenerated = ''
""",
            _ => $"""
SELECT c.COLUMN_NAME, CASE WHEN c.IS_NULLABLE = 'NO' THEN 1 ELSE 0 END, CASE WHEN c.EXTRA LIKE '%auto_increment%' OR c.EXTRA LIKE '%DEFAULT_GENERATED%' OR c.COLUMN_DEFAULT IS NOT NULL THEN 1 ELSE 0 END
  FROM INFORMATION_SCHEMA.COLUMNS c
 WHERE {MySqlNameMatch.Folded("c.TABLE_SCHEMA", "COALESCE(NULLIF(@schema, ''), DATABASE())")} AND {MySqlNameMatch.Folded("c.TABLE_NAME", "@table")}
   AND (c.GENERATION_EXPRESSION IS NULL OR c.GENERATION_EXPRESSION = '')
"""
        };
        var exists = false;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                exists = true;
                if (!Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture)) continue;
                needs.NotNull.Add(reader.GetString(0));
                if (Convert.ToBoolean(reader.GetValue(2), CultureInfo.InvariantCulture)) needs.Filled.Add(reader.GetString(0));
            }
        command.Parameters.Clear();
        return needs with { Exists = exists, Match = needs.NotNull.Count == 0 ? [] : match() };
    }

    /// <summary>What to warn of before a delivery that deletes: rows without a column are all it has, and the table holds rows. Null when there is nothing.</summary>
    /// <remarks>Such a file can be right: Xml, and SQL Server's Json, leave a NULL out, so a row of NULLs is written without a column.</remarks>
    internal string EmptyRowsWarning(Platform platform, IDbCommand command, string schemaOrDb, string tableName, string content, bool isXml)
    {
        if (!Exists || !DeliveredContent.IsOnlyEmptyRows(content, isXml)) return null;
        var name = string.Join(".", new[] { schemaOrDb, tableName }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Quoted(platform, Identifier.Unwrap(n.Trim(), platform))));
        command.CommandText = $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {name}) THEN 1 ELSE 0 END";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0 ? null
            : "has no column in any of its rows, so the delivery replaces the table's rows with rows of NULLs. If the table's rows are not all NULL, restore the file from version control, or extract the table again.";
    }

    /// <summary>What to warn of before a delivery that deletes: the table has more rows of a key than the file. Null when it has not.</summary>
    internal string MoreRowsWarning(Platform platform, IDbCommand command, string schemaOrDb, string tableName, string matchColumns, bool withDescendents, IEnumerable<string> content, bool isXml, bool script = false)
    {
        var columns = Columns(matchColumns, platform);
        return DeliveredContent.MoreRowsThanTheFile(content, isXml, columns, KeysOfSeveralRows(platform, command, schemaOrDb, tableName, columns, withDescendents), script);
    }

    /// <summary>The keys that more than one row of the table has, and how many have it; none where the server cannot say.</summary>
    /// <param name="differIn">Only the keys whose rows differ from each other in one of these columns.</param>
    internal List<(object[] Key, long Rows)> KeysOfSeveralRows(Platform platform, IDbCommand command, string schemaOrDb, string tableName, List<string> columns, bool withDescendents, IReadOnlyCollection<MergeColumnInfo> differIn = null)
    {
        if (!Exists || command == null || columns.Count == 0 || differIn is { Count: 0 }) return [];
        var names = string.Join(", ", columns.Select(c => Quoted(platform, c)));
        var table = string.Join(".", new[] { schemaOrDb, tableName }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Quoted(platform, Identifier.Unwrap(n.Trim(), platform))));
        var held = new List<(object[] Key, long Rows)>();
        command.Parameters.Clear();
        command.CommandText = $"SELECT {names}, COUNT(*) FROM {(platform.GetBasePlatform() == Platform.PostgreSQL && !withDescendents ? "ONLY " : "")}{table} GROUP BY {names} HAVING COUNT(*) > 1" +
                              (differIn == null ? "" : $" AND ({string.Join(" OR ", differIn.Select(c => Differ(platform, Quoted(platform, c.Name), c.DataType ?? "")))})");
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
                held.Add(([.. columns.Select((_, i) => reader.GetValue(i))], Convert.ToInt64(reader.GetValue(columns.Count), CultureInfo.InvariantCulture)));
        }
        // A column of a type the server does not group by, or one that the run has yet to add.
        catch (System.Data.Common.DbException) { return []; }
        return held;
    }

    // By their bytes, or their text: xml and the like have no = of their own, and a collation can call two texts equal that are not.
    private static string Differ(Platform platform, string column, string type)
    {
        var value = platform.GetBasePlatform() switch
        {
            Platform.PostgreSQL => $"md5({column}::text)",
            Platform.SqlServer => type.ToLowerInvariant() switch
            {
                "xml" or "json" or "vector" or "ntext" => $"CAST(CAST({column} AS NVARCHAR(MAX)) AS VARBINARY(MAX))",
                "text" => $"CAST(CAST({column} AS VARCHAR(MAX)) AS VARBINARY(MAX))",
                _ => $"CAST({column} AS VARBINARY(MAX))"
            },
            // The server compares no more than the start of a long value.
            _ => $"SHA2({(type.ToLowerInvariant() is "json" or "date" or "time" or "datetime" or "timestamp" or "year" or "decimal" or "double" ? $"CAST({column} AS CHAR)" : type.Equals("float", StringComparison.OrdinalIgnoreCase) ? $"CAST({column} + 0e0 AS CHAR)" : $"HEX({column})")}, 256)"
        };
        // The bytes 0x01 and 0x0100 are equal to SQL Server.
        var length = platform.GetBasePlatform() == Platform.SqlServer ? $" OR MIN(DATALENGTH({column})) <> MAX(DATALENGTH({column}))" : "";
        return $"MIN({value}) <> MAX({value}){length} OR SUM(CASE WHEN {column} IS NULL THEN 1 ELSE 0 END) NOT IN (0, COUNT(*))";
    }

    internal static string Quoted(Platform platform, string name)
    {
        var escaped = Identifier.EscapeDelimited(name, platform);
        return platform.GetBasePlatform() switch { Platform.SqlServer => $"[{escaped}]", Platform.PostgreSQL => $"\"{escaped}\"", _ => $"`{escaped}`" };
    }

    /// <summary>What a preview goes by for a table the server has: the run may still make a declared column nullable.</summary>
    internal RowNeeds ForPreview(Platform platform, IReadOnlyCollection<IDeliverableColumn> columns)
    {
        var nullable = (columns ?? []).Where(c => c.Nullable).Select(c => Identifier.Unwrap(c.Name.Trim(), platform));
        return this with { NotNull = Names(NotNull.Except(nullable, StringComparer.OrdinalIgnoreCase)) };
    }

    /// <summary>The names in a list of match columns, without the mark of one compared NULL-safely.</summary>
    internal static List<string> Columns(string matchColumns, Platform platform) =>
        [.. Identifier.SplitDelimitedList(matchColumns ?? "", platform).Select(k => Identifier.Unwrap(k.Trim().TrimStart('*').Trim(), platform)).Where(k => k.Length > 0)];
}
