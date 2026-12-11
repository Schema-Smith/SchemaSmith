// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Schema.DataAccess;

/// <summary>
/// What an account holds on a whole database or on the server, as SHOW GRANTS states it. information_schema shows a right
/// held through a role nowhere (measured: MySQL 8.0, 8.4; MariaDB 10.6, 11.4), while a plain SHOW GRANTS states it: MySQL
/// folds the active roles' rights into the account's own lines, and MariaDB lists the current role's lines after them. Only
/// lines on ON *.* or ON `db`.* are read; a line on a table or a column, a role or proxy grant, or anything else is passed
/// over, so what cannot be read proves nothing and the caller keeps its conservative answer.
/// </summary>
public static partial class MySqlGrants
{
    [GeneratedRegex(@"^GRANT (?<privileges>.+?) ON (?<target>\*\.\*|`(?:[^`]|``)+`\.\*) TO ", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseOrServerGrant();

    /// <summary>The account's SHOW GRANTS lines, or none when it cannot run it.</summary>
    public static IReadOnlyList<string> Read(IDbCommand command)
    {
        var lines = new List<string>();
        command.CommandText = "SHOW GRANTS";
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (!reader.IsDBNull(0)) lines.Add(reader.GetString(0));
        }
        catch (DbException) { /* proves nothing */ }
        return lines;
    }

    /// <summary>
    /// The server's lower_case_table_names, which any account may read; 0 when it cannot be read, so names stay exact and a
    /// grant is never taken to cover a database it might not.
    /// </summary>
    public static int LowerCaseTableNames(IDbCommand command)
    {
        command.CommandText = "SELECT @@lower_case_table_names";
        try { return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture); }
        catch (DbException) { return 0; }
    }

    /// <summary>
    /// True when a line grants one of <paramref name="privileges"/> (or ALL PRIVILEGES) on the server, or on a database
    /// pattern that covers <paramref name="database"/>; with <paramref name="database"/> null, only on the server or on the
    /// pattern `%`, which covers every database. A server whose <paramref name="lowerCaseTableNames"/> is 1 or 2 states a
    /// grant's database in lowercase and cannot hold two databases that differ only in case, so there the pattern covers
    /// the name without case; at 0 the name is exact.
    /// </summary>
    public static bool Holds(IEnumerable<string> lines, string database, IReadOnlyCollection<string> privileges, int lowerCaseTableNames = 0)
    {
        foreach (var line in lines)
        {
            var match = DatabaseOrServerGrant().Match(line);
            if (!match.Success) continue;
            var target = match.Groups["target"].Value;
            if (target != "*.*")
            {
                var pattern = target[1..^3].Replace("``", "`", StringComparison.Ordinal);
                if (database == null ? pattern != "%" : !Covers(pattern, database, ignoreCase: lowerCaseTableNames != 0)) continue;
            }
            var held = match.Groups["privileges"].Value.Split(',').Select(p => p.Trim());
            if (held.Any(p => p.Equals("ALL PRIVILEGES", StringComparison.OrdinalIgnoreCase) || privileges.Contains(p, StringComparer.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"^GRANT (?<privileges>.+?) ON `(?<db>(?:[^`]|``)+)`\.`(?<table>(?:[^`]|``)+)` TO ", RegexOptions.CultureInvariant)]
    private static partial Regex TableGrant();

    /// <summary>
    /// True when a line grants <paramref name="privilege"/> (or ALL PRIVILEGES) on the whole of one table. A grant on some
    /// of its columns -- SELECT (`a`, `b`) -- is not one on the table and does not count.
    /// </summary>
    public static bool HoldsOnTable(IEnumerable<string> lines, string database, string table, string privilege)
    {
        foreach (var line in lines)
        {
            var match = TableGrant().Match(line);
            if (!match.Success) continue;
            if (!string.Equals(match.Groups["db"].Value.Replace("``", "`", StringComparison.Ordinal), database, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(match.Groups["table"].Value.Replace("``", "`", StringComparison.Ordinal), table, StringComparison.OrdinalIgnoreCase)) continue;
            if (match.Groups["privileges"].Value.Split(',').Select(p => p.Trim())
                .Any(p => p.Equals("ALL PRIVILEGES", StringComparison.OrdinalIgnoreCase) || p.Equals(privilege, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    // A database name in a grant is a LIKE pattern: '%' any run, '_' any one character, '\' takes the next literally.
    internal static bool Covers(string pattern, string database, bool ignoreCase = false)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) regex.Append(Regex.Escape(pattern[++i].ToString()));
            else if (c == '%') regex.Append(".*");
            else if (c == '_') regex.Append('.');
            else regex.Append(Regex.Escape(c.ToString()));
        }
        regex.Append('$');
        var options = RegexOptions.CultureInvariant | RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        return Regex.IsMatch(database, regex.ToString(), options, TimeSpan.FromSeconds(1));
    }
}
