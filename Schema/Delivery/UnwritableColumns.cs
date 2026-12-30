// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The columns of a table that a delivery leaves out because of their type, each with that type. A value for one was ignored
/// without a word. A rowversion column is not among them: the server fills it, so nothing is lost.
/// </summary>
internal static class UnwritableColumns
{
    private static readonly HashSet<string> PostgreSqlTypes = new(StringComparer.OrdinalIgnoreCase) { "tsvector", "tsquery", "money", "box", "circle", "line", "lseg", "path" };

    /// <summary>As the package declares them. A composite type of PostgreSQL cannot be told from its name.</summary>
    internal static Dictionary<string, string> Declared(Platform platform, IEnumerable<IDeliverableColumn> columns)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns ?? [])
        {
            var type = (column.DataType ?? "").Split('.')[^1].Trim();
            // An array of such a type is delivered as its text.
            if (platform.GetBasePlatform() == Platform.PostgreSQL && type.EndsWith(']')) continue;
            type = type.Trim('[', ']', '"').ToLowerInvariant();
            if (platform.GetBasePlatform() switch
                {
                    Platform.SqlServer => type == "sql_variant",
                    Platform.PostgreSQL => PostgreSqlTypes.Contains(type),
                    _ => false
                })
                found[Identifier.Unwrap(column.Name.Trim(), platform)] = type;
        }
        return found;
    }

    /// <summary>As the server has them; a computed column is not delivered whatever its type, and is left out.</summary>
    internal static Dictionary<string, string> OnServer(Platform platform, IDbCommand command, string schemaOrDb, string tableName)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (command == null || platform.GetBasePlatform() == Platform.MySQL) return found;
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap(schemaOrDb.Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() == Platform.SqlServer
            ? "SELECT c.[name], N'sql_variant' FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@table)) AND c.is_computed = 0 AND c.system_type_id = 98"
            : "SELECT c.column_name, c.udt_name FROM information_schema.columns c WHERE c.table_schema = @schema AND c.table_name = @table " +
              $"AND c.is_generated = 'NEVER' AND NOT (TRUE {MergeScriptHelper.PostgreSqlUnsupportedTypeFilter})";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) found[reader.GetString(0)] = reader.GetString(1);
        command.Parameters.Clear();
        return found;
    }

    /// <summary>What a preview goes by: the package for the columns it declares, since the run may still change them, and the server for the others.</summary>
    internal static Dictionary<string, string> ForPreview(Platform platform, IReadOnlyCollection<IDeliverableColumn> columns, Dictionary<string, string> onServer)
    {
        var found = Declared(platform, columns);
        var declared = (columns ?? []).Select(c => Identifier.Unwrap(c.Name.Trim(), platform)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in onServer.Where(c => !declared.Contains(c.Key) || c.Value is var t && !IsBuiltIn(platform, t))) found.TryAdd(name, type);
        return found;
    }

    // A composite type is known only to the server.
    private static bool IsBuiltIn(Platform platform, string type) => platform.GetBasePlatform() != Platform.PostgreSQL || PostgreSqlTypes.Contains(type);
}
