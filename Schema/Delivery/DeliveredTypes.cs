// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// The columns of a table whose values need a look before they are delivered. A value for an unwritable column was ignored without
/// a word, and one for a binary column that is not Base64 could be stored as NULL or as other bytes. A rowversion or computed
/// column is in neither list: the server fills it, so nothing is lost.
/// </summary>
/// <param name="Unwritable">The columns a delivery leaves out because of their type, each with that type.</param>
/// <param name="Binary">The columns whose values are written as Base64.</param>
internal sealed record DeliveredTypes(Dictionary<string, string> Unwritable, HashSet<string> Binary)
{
    private static readonly HashSet<string> PostgreSqlUnwritable = new(StringComparer.OrdinalIgnoreCase) { "tsvector", "tsquery", "money", "box", "circle", "line", "lseg", "path" };

    internal static DeliveredTypes None() => new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>As the package declares them. Only the server knows a composite type, an alias type or a domain for what it is.</summary>
    internal static DeliveredTypes Declared(Platform platform, IEnumerable<IDeliverableColumn> columns)
    {
        var found = None();
        foreach (var column in (columns ?? []).Where(c => !c.IsFilledByServer))
            found.Add(platform, Identifier.Unwrap(column.Name.Trim(), platform), TypeName(platform, column.DataType));
        return found;
    }

    /// <summary>As the server has them.</summary>
    internal static DeliveredTypes OnServer(Platform platform, IDbCommand command, string schemaOrDb, string tableName)
    {
        var found = None();
        if (command == null) return found;
        if (platform.GetBasePlatform() == Platform.MySQL)
        {
            foreach (var column in MergeScriptHelper.GetColumnInfoMySql(command, schemaOrDb, tableName, excludeAutoIncrement: false)) found.Add(platform, column.Name, column.DataType);
            return found;
        }
        MergeScriptHelper.BindIdentifierParameters(command, ("@schema", Identifier.Unwrap(schemaOrDb.Trim(), platform)), ("@table", Identifier.Unwrap(tableName.Trim(), platform)));
        command.CommandText = platform.GetBasePlatform() == Platform.SqlServer
            // image, sql_variant, varbinary and binary; an alias type has the number of the type it stands for.
            ? "SELECT c.[name], TYPE_NAME(c.system_type_id), CAST(0 AS BIT) FROM sys.columns c WHERE c.[object_id] = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@table)) AND c.is_computed = 0 AND c.system_type_id IN (34, 98, 165, 173)"
            : $"SELECT c.column_name, c.udt_name, NOT (TRUE {MergeScriptHelper.PostgreSqlUnsupportedTypeFilter}) FROM information_schema.columns c " +
              $"WHERE c.table_schema = @schema AND c.table_name = @table AND c.is_generated = 'NEVER' AND (c.udt_name = 'bytea' OR NOT (TRUE {MergeScriptHelper.PostgreSqlUnsupportedTypeFilter}))";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                if (reader.GetBoolean(2)) found.Unwritable[reader.GetString(0)] = reader.GetString(1);
                else found.Add(platform, reader.GetString(0), reader.GetString(1));
            }
        command.Parameters.Clear();
        return found;
    }

    /// <summary>What a preview goes by: the package for a column it declares, since the run may still change it, and the server for the others and for a type of the user's own.</summary>
    internal static DeliveredTypes ForPreview(Platform platform, IReadOnlyCollection<IDeliverableColumn> columns, DeliveredTypes onServer)
    {
        var found = Declared(platform, columns);
        var declared = (columns ?? []).Where(c => !IsUserType(platform, c.DataType)).Select(c => Identifier.Unwrap(c.Name.Trim(), platform)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in onServer.Unwritable.Where(c => !declared.Contains(c.Key) || !IsBuiltIn(platform, c.Value))) found.Unwritable.TryAdd(name, type);
        found.Binary.UnionWith(onServer.Binary.Where(c => !declared.Contains(c)));
        return found;
    }

    private void Add(Platform platform, string name, string type)
    {
        var (unwritable, binary) = platform.GetBasePlatform() switch
        {
            Platform.SqlServer => (type == "sql_variant", type is "binary" or "varbinary" or "image"),
            Platform.PostgreSQL => (PostgreSqlUnwritable.Contains(type), type == "bytea"),
            _ => (false, MergeScriptHelper.IsBinaryTypeMySql(type))
        };
        if (unwritable) Unwritable[name] = type;
        if (binary) Binary.Add(name);
    }

    internal static string TypeName(Platform platform, string declared)
    {
        var type = (declared ?? "").Split('(')[0].Split('.')[^1].Trim();
        // An array is delivered as its text.
        return platform.GetBasePlatform() == Platform.PostgreSQL && type.EndsWith(']') ? "" : type.Trim('[', ']', '"').ToLowerInvariant();
    }

    // A type of the user's own is declared with its schema.
    internal static bool IsUserType(Platform platform, string declared)
    {
        var parts = (declared ?? "").Split('(')[0].Split('.');
        return parts.Length > 1 && !Identifier.Unwrap(parts[^2].Trim(), platform).ToLowerInvariant().Equals(platform.GetBasePlatform() == Platform.SqlServer ? "sys" : "pg_catalog", StringComparison.Ordinal);
    }

    // A composite type is known only to the server.
    private static bool IsBuiltIn(Platform platform, string type) => platform.GetBasePlatform() != Platform.PostgreSQL || PostgreSqlUnwritable.Contains(type);
}
