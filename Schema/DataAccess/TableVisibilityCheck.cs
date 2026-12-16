// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Schema.Domain;

namespace Schema.DataAccess;

/// <summary>
/// A declared table this account cannot fully see would be compared with the package as if it were missing or had no
/// columns: a deploy plans to create it or add its columns, a preview shows that, and a drift check of an out-of-band change
/// to it answers "no drift". Such a table is named before anything is compared.
/// <para>PostgreSQL lists every table and column in pg_catalog, but information_schema, which the comparison reads, only the
/// columns a role holds a privilege on: every column must be one it does. SQL Server hides a table the account has no right on (or is
/// denied VIEW DEFINITION on) from OBJECT_ID, and with it every column; once any right shows the table, every column shows
/// (measured), so only a wholly hidden table is looked for, and a plain read tells hidden from absent (208 only when absent).
/// The MySQL family's catalog lists a table to an account holding a privilege on it, and only the columns it holds one on
/// (or all of them, for a right on the table or the database): the comparison reads that catalog with the caller's own
/// rights, so a table whose columns the caller sees fewer of than it has (counted by a helper that runs with the
/// installer's rights) cannot be compared.</para>
/// </summary>
public static class TableVisibilityCheck
{
    public static IReadOnlyList<string> Incomplete(IDbCommand command, Platform platform, IEnumerable<(string Schema, string Name)> declared)
    {
        var tables = declared.Where(t => !string.IsNullOrEmpty(t.Name)).Distinct().ToList();
        if (tables.Count == 0) return [];
        return platform.GetBasePlatform() switch
        {
            Platform.PostgreSQL => PostgreSqlIncomplete(command, tables),
            Platform.SqlServer => SqlServerHidden(command, tables),
            Platform.MySQL => MySqlIncomplete(command, tables),
            _ => [],
        };
    }

    public static string Refusal(Platform platform, IReadOnlyList<string> tables) =>
        platform.GetBasePlatform() == Platform.SqlServer
            ? $"{Describe(tables)} on the target, but this account cannot see {(tables.Count == 1 ? "it" : "them")}, so {(tables.Count == 1 ? "it" : "they")} cannot be compared "
              + "with the package. Grant this account VIEW DEFINITION on " + (tables.Count == 1 ? "it" : "them") + " (and remove any DENY of VIEW DEFINITION or CONTROL), or run as an account that can see "
              + (tables.Count == 1 ? "it" : "them") + "."
            : $"{Describe(tables)} on the target, but this account holds no privilege on {(tables.Count == 1 ? "it" : "them")}, or holds one on only some of the columns, so "
              + $"{(tables.Count == 1 ? "its columns" : "their columns")} cannot be compared with the package. Grant this account a privilege on the whole table (SELECT is enough), "
              + (platform.GetBasePlatform() == Platform.MySQL ? "or one on the database." : "or run as its owner.");

    /// <summary>
    /// MySQL and MariaDB, a drift check whose helpers live in a database of their own: they run with the caller's rights, so
    /// they cannot count what the caller does not see. The target's own TableColumnCount (installed by a deploy, reading its
    /// own database) counts the columns when it is there; otherwise the account must be shown, from SHOW GRANTS, to read every
    /// declared table in full -- SELECT on the database or wider, or on each table; a grant on some columns never counts. Each
    /// table that cannot be shown is returned.
    /// </summary>
    public static IReadOnlyList<string> IncompleteFromHelperDatabase(IDbCommand command, string target, IEnumerable<(string Schema, string Name)> declared,
        out bool counted)
    {
        counted = false;
        var tables = declared.Where(t => !string.IsNullOrEmpty(t.Name)).Distinct().ToList();
        if (tables.Count == 0) return [];
        try
        {
            var incomplete = MySqlIncomplete(command, tables, $"`{target.Replace("`", "``")}`.SchemaSmith_TableColumnCount");
            counted = true;
            return incomplete;
        }
        catch (DbException)
        {
            // No helpers of this build in the target (1305), or not this account's to run (1370): the grants must answer.
        }
        var grants = MySqlGrants.Read(command);
        if (MySqlGrants.Holds(grants, target, ["SELECT"], MySqlGrants.LowerCaseTableNames(command))) return [];
        return tables.Select(t => UnquoteBackticks(t.Name)).Where(n => !MySqlGrants.HoldsOnTable(grants, target, n, "SELECT")).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    public static string DriftRefusal(string target, IReadOnlyList<string> tables) =>
        $"Drift could not check {target}: this account cannot be shown to read {string.Join(", ", tables)} in full. The target has no SchemaSmith "
        + "helpers of this build to count their columns with, and SHOW GRANTS shows no SELECT on the database or on "
        + (tables.Count == 1 ? "that table" : "each of those tables") + $". Grant this account SELECT on {target} (or on each table), or deploy once so its helpers are there.";

    private static List<string> MySqlIncomplete(IDbCommand command, List<(string Schema, string Name)> tables, string columnCount = "SchemaSmith_TableColumnCount")
    {
        // The declared table's columns as this account's catalog lists them, against how many it has. Both read this
        // database only; a table that does not exist counts 0 on both sides and is left to be created.
        var values = string.Join(" UNION ALL ", tables.Select(t => $"SELECT {Literal(UnquoteBackticks(t.Name))} AS n"));
        command.CommandText = $"""
            SELECT d.n FROM ({values}) d
             WHERE {columnCount}(d.n) > (SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS c
                                                         WHERE c.TABLE_SCHEMA = DATABASE()
                                                           AND CAST(SchemaSmith_IdentifierKey(c.TABLE_NAME) AS BINARY) = CAST(SchemaSmith_IdentifierKey(d.n) AS BINARY)
                                                           /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_NAME = CONVERT(SchemaSmith_IdentifierKey(d.n) USING utf8mb3)) */)
             ORDER BY d.n
            """;
        return Read(command);
    }

    private static string UnquoteBackticks(string name)
    {
        var text = name?.Trim();
        return !string.IsNullOrEmpty(text) && text.Length >= 2 && text[0] == '`' && text[^1] == '`' ? text[1..^1].Replace("``", "`") : text;
    }

    private static string Describe(IReadOnlyList<string> tables) =>
        tables.Count == 1 ? $"Table {tables[0]} exists" : $"Tables {string.Join(", ", tables)} exist";

    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>A declared schema or table name as the catalog stores it: one level of [ ] or " " quoting undone.</summary>
    public static string Unquote(string name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2) return text;
        if (text[0] == '[' && text[^1] == ']') return text[1..^1].Replace("]]", "]");
        if (text[0] == '"' && text[^1] == '"') return text[1..^1].Replace("\"\"", "\"");
        return text;
    }

    private static List<string> PostgreSqlIncomplete(IDbCommand command, List<(string Schema, string Name)> tables)
    {
        // information_schema.columns lists a column to a role that owns the table (or is a member of its owner) or holds a
        // privilege on the column or the table: the same test, asked of the catalog directly. Reading the view in a correlated
        // subquery would materialise it for every table in the database and take a lock on each (see
        // MissingIndexesAndConstraintsQuench). A schema the role cannot use makes its tables unreadable as well.
        var values = string.Join(", ", tables.Select(t => $"({Literal(t.Schema ?? "public")}, {Literal(t.Name)})"));
        command.CommandText = $"""
            SELECT d.s || '.' || d.n
              FROM (VALUES {values}) AS d(s, n)
              JOIN pg_catalog.pg_namespace ns ON ns.nspname = d.s
              JOIN pg_catalog.pg_class c ON c.relnamespace = ns.oid AND c.relname = d.n AND c.relkind IN ('r', 'p')
             WHERE NOT pg_catalog.has_schema_privilege(ns.oid, 'USAGE')
                OR (NOT pg_catalog.pg_has_role(c.relowner, 'USAGE')
                    AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                                 WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                                   AND NOT pg_catalog.has_column_privilege(c.oid, a.attnum, 'SELECT, INSERT, UPDATE, REFERENCES')))
             ORDER BY 1
            """;
        return Read(command);
    }

    private static List<string> SqlServerHidden(IDbCommand command, List<(string Schema, string Name)> tables)
    {
        // One batch, the probe caught on the server: a client-side error would reach the deploy's message handler and fail
        // the run although it is the answer looked for. The assignment returns no result set of its own.
        var values = string.Join(", ", tables.Select(t => $"(N{Literal(t.Schema ?? "dbo")}, N{Literal(t.Name)})"));
        command.CommandText = $"""
            SET NOCOUNT ON;
            DECLARE @hidden TABLE (n NVARCHAR(600));
            DECLARE @n NVARCHAR(600), @probe NVARCHAR(MAX);
            DECLARE unseen CURSOR LOCAL FAST_FORWARD FOR
                SELECT QUOTENAME(d.s) + '.' + QUOTENAME(d.n) FROM (VALUES {values}) AS d(s, n)
                 WHERE OBJECT_ID(QUOTENAME(d.s) + '.' + QUOTENAME(d.n)) IS NULL;
            OPEN unseen;
            FETCH NEXT FROM unseen INTO @n;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                BEGIN TRY
                    SET @probe = N'DECLARE @x INT; SELECT TOP (0) @x = 1 FROM ' + @n;
                    EXEC (@probe);
                    INSERT @hidden VALUES (@n);
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() <> 208 INSERT @hidden VALUES (@n);
                END CATCH
                FETCH NEXT FROM unseen INTO @n;
            END
            CLOSE unseen;
            DEALLOCATE unseen;
            SELECT n FROM @hidden ORDER BY n;
            """;
        return Read(command);
    }

    private static List<string> Read(IDbCommand command)
    {
        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }
}
