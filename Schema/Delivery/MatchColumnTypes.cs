// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The columns a delivery cannot find a row by: their type has no =, or a delivery leaves such a column out. The server's own
/// error came in the middle of a deploy and named neither, and a preview said nothing.
/// </summary>
internal static class MatchColumnTypes
{
    private const string Composite = "composite";

    private static readonly HashSet<string> PostgreSqlLeftOut = Names("tsvector", "tsquery", "money", "box", "circle", "line", "lseg", "path");
    private static readonly HashSet<string> PostgreSqlWithoutEquals = Names("json", "xml", "point", "polygon", "box", "circle", "line", "lseg", "path");
    private static readonly HashSet<string> SqlServer = Names("sql_variant", "rowversion", "timestamp", "xml", "text", "ntext", "image", "geometry", "geography", "json", "vector");

    private static HashSet<string> Names(params string[] names) => names.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>What is wrong with the first of the match columns that cannot be one, or null.</summary>
    /// <param name="types">The type of each column, as the server names it; a column that is not in it is not judged.</param>
    internal static string Problem(Platform platform, IEnumerable<string> matchColumns, IReadOnlyDictionary<string, string> types)
    {
        var refused = matchColumns.FirstOrDefault(m => types.TryGetValue(m, out var type) && CannotMatch(platform, type));
        return refused == null ? null
            : $"its rows cannot be found by column '{refused}': a column of type {Spelled(platform, types[refused])} cannot be a match column. Name other columns in MatchColumns, or in KeyColumns for DataTongs.";
    }

    private static string Spelled(Platform platform, string type) => platform.GetBasePlatform() switch
    {
        Platform.PostgreSQL when type.StartsWith('_') => type[1..] + "[]",
        // The catalog of SQL Server has only the old name of the type.
        Platform.SqlServer when type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) => "rowversion",
        _ => type
    };

    private static bool CannotMatch(Platform platform, string type) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => SqlServer.Contains(type),
        // An array is compared by its elements.
        Platform.PostgreSQL => type == Composite || PostgreSqlLeftOut.Contains(type) || PostgreSqlWithoutEquals.Contains(type.StartsWith('_') ? type[1..] : type),
        // Every type can be one on MySQL and MariaDB: a vector is compared by its bytes.
        _ => false
    };

    /// <summary>The type of each column of a table, as the server has it. A domain or an alias type counts as the type it stands for.</summary>
    internal static Dictionary<string, string> OnServer(Platform platform, IDbCommand command, string schemaOrDb, string tableName)
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (command == null) return types;
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap((schemaOrDb ?? "").Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() switch
        {
            Platform.MySQL => "SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = CASE WHEN @schema = '' THEN DATABASE() ELSE @schema END AND TABLE_NAME = @table",
            // The CLR types share one system type.
            Platform.SqlServer => "SELECT c.[name], TYPE_NAME(CASE WHEN c.system_type_id = 240 THEN c.user_type_id ELSE c.system_type_id END) FROM sys.columns c " +
              "WHERE c.[object_id] = OBJECT_ID(CASE WHEN @schema = N'' THEN N'' ELSE QUOTENAME(@schema) + N'.' END + QUOTENAME(@table))",
            _ => "SELECT a.attname, CASE WHEN COALESCE(b.typtype, t.typtype) = 'c' THEN 'composite' ELSE COALESCE(b.typname, t.typname) END " +
              "FROM pg_attribute a JOIN pg_type t ON t.oid = a.atttypid LEFT JOIN pg_type b ON b.oid = t.typbasetype AND t.typtype = 'd' " +
              "WHERE a.attrelid = to_regclass(CASE WHEN @schema = '' THEN '' ELSE quote_ident(@schema) || '.' END || quote_ident(@table)) AND a.attnum > 0 AND NOT a.attisdropped"
        };
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (!reader.IsDBNull(1)) types[reader.GetString(0)] = reader.GetString(1);
        command.Parameters.Clear();
        return types;
    }

    /// <summary>What a preview goes by: the package for a column it declares, since the run may still change it, and the server for the others.</summary>
    internal static Dictionary<string, string> ForPreview(Platform platform, IReadOnlyCollection<IDeliverableColumn> columns, Dictionary<string, string> onServer)
    {
        foreach (var column in columns ?? [])
        {
            var name = Identifier.Unwrap(column.Name.Trim(), platform);
            // Only the server knows what a type of the user's own is.
            if (DeliveredTypes.IsUserType(platform, column.DataType) || (onServer.TryGetValue(name, out var stored) && stored == Composite)) continue;
            var declared = (column.DataType ?? "").Trim();
            var isArray = platform.GetBasePlatform() == Platform.PostgreSQL && declared.EndsWith(']');
            onServer[name] = isArray ? "_" + DeliveredTypes.TypeName(platform, declared[..declared.IndexOf('[')]) : DeliveredTypes.TypeName(platform, declared);
        }
        return onServer;
    }
}
