// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// Whether a table or column the audit records as dropped is still in the database. SQL Server and the MySQL family
/// record a drop before it runs and commit each statement by itself, so after a failed step only the catalog knows which
/// drops were made. PostgreSQL's step is one transaction, which takes the rows with it.
/// </summary>
internal sealed class DroppedObjectCheck(IDbCommand command, Platform platform)
{
    private bool _unreadable;
    private string _database;
    private StringComparer _tableNames;
    private List<string> _tables;
    private readonly Dictionary<string, HashSet<string>> _columns = new(StringComparer.Ordinal);

    /// <summary>Null when the catalog cannot say. After one failed read the rest are not tried: each could wait out a lock timeout.</summary>
    public bool? StillThere(ChangeAuditRow row)
    {
        if (_unreadable) return null;
        try
        {
            return platform.GetBasePlatform() switch
            {
                Platform.SqlServer => OnSqlServer(row),
                Platform.MySQL => OnMySql(row),
                _ => null,
            };
        }
        catch (DbException) { _unreadable = true; }
        catch (InvalidOperationException) { _unreadable = true; }
        return null;
    }

    private bool OnSqlServer(ChangeAuditRow row)
    {
        // Spelled by the function that wrote the row's name, so a bracket or a dot inside a name compares equal.
        const string table = "SchemaSmith.fn_StripBracketWrapping(QUOTENAME(s.[name])) + '.' + SchemaSmith.fn_StripBracketWrapping(QUOTENAME(t.[name]))";
        var isColumn = row.ObjectType == "column drop";
        var name = isColumn ? table + " + '.' + SchemaSmith.fn_StripBracketWrapping(QUOTENAME(c.[name]))" : table;
        var columns = isColumn ? " JOIN sys.columns c ON c.[object_id] = t.[object_id]" : "";
        var literal = row.ObjectName.Replace("'", "''");
        return Read($"SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]{columns} "
                    + $"WHERE ({name}) COLLATE DATABASE_DEFAULT = N'{literal}' COLLATE DATABASE_DEFAULT")[0] != "0";
    }

    private bool OnMySql(ChangeAuditRow row)
    {
        _database ??= Read("SELECT DATABASE()")[0];
        _tableNames ??= Read("SELECT @@lower_case_table_names")[0] == "0" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        _tables ??= Read("SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE()");
        var name = row.ObjectName[(_database.Length + 1)..];
        if (row.ObjectType != "column drop") return _tables.Any(t => _tableNames.Equals(t, name));
        // A dot can be part of either name, so every table the name can start with is asked.
        return _tables.Any(t => name.Length > t.Length + 1 && name[t.Length] == '.' && _tableNames.Equals(t, name[..t.Length])
                                && ColumnsOf(t).Contains(name[(t.Length + 1)..]));
    }

    private HashSet<string> ColumnsOf(string table)
    {
        if (_columns.TryGetValue(table, out var known)) return known;
        var literal = table.Replace("\\", "\\\\").Replace("'", "''");
        return _columns[table] = Read($"SELECT COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{literal}'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private List<string> Read(string sql)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        var values = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture));
        if (values.Count == 0 && !sql.Contains("information_schema", StringComparison.Ordinal)) throw new InvalidOperationException("No answer from the catalog.");
        return values;
    }
}
