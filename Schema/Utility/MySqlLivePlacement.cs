// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Text.RegularExpressions;

namespace Schema.Utility;

/// <summary>
/// MySQL: where each named table lives, as SHOW CREATE TABLE shows it (a table right is enough), recorded in the session's
/// _SchemaSmith_LivePlacement for the placement helpers (SchemaSmith_TableTablespace, SchemaSmith_TableDataDirectory) to
/// answer from. InnoDB's catalog, which they read otherwise, needs PROCESS on the account that installed them, and reading
/// it waits on every table another session's DDL holds, related or not; SHOW CREATE TABLE waits only on the table it names.
/// </summary>
public static class MySqlLivePlacement
{
    private static readonly Regex ShownTablespace = new(@"\bTABLESPACE\s+`((?:[^`]|``)+)`", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ShownDataDirectory = new(@"\bDATA\s+DIRECTORY\s*=\s*'((?:[^'\\]|''|\\.)*)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Reads each table by its live name and records it under each of the names given for it.</summary>
    public static void Record(IDbCommand command, IEnumerable<(string Live, IReadOnlyCollection<string> RecordAs)> tables)
    {
        var rows = new List<string>();
        foreach (var (live, recordAs) in tables)
        {
            command.CommandText = $"SHOW CREATE TABLE `{live.Replace("`", "``")}`";
            string definition;
            using (var reader = command.ExecuteReader())
                definition = reader.Read() && reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetString(1) : null;
            if (definition == null) continue;
            var space = ShownTablespace.Match(definition) is { Success: true } s ? s.Groups[1].Value.Replace("``", "`") : null;
            if (string.Equals(space, "innodb_file_per_table", StringComparison.OrdinalIgnoreCase)) space = null;
            var directory = ShownDataDirectory.Match(definition) is { Success: true } d ? d.Groups[1].Value.Replace("''", "'").TrimEnd('/') : null;
            foreach (var name in recordAs)
                rows.Add($"({Literal(name)}, {(space == null ? "NULL" : Literal(space))}, {(directory == null ? "NULL" : Literal(directory))})");
        }
        command.CommandText = "DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LivePlacement; CREATE TEMPORARY TABLE _SchemaSmith_LivePlacement "
                              + "(TableName VARCHAR(64) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, Tablespace VARCHAR(64) NULL, DataDirectory VARCHAR(512) NULL) "
                              + "ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4"
                              + (rows.Count == 0 ? "" : "; INSERT IGNORE INTO _SchemaSmith_LivePlacement (TableName, Tablespace, DataDirectory) VALUES " + string.Join(", ", rows));
        command.ExecuteNonQuery();
    }

    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
}
