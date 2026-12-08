// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: a helper routine that runs with the installer's rights (SQL SECURITY DEFINER) can be called directly
/// by any account holding EXECUTE on the database. Every routine that changes anything (DDL, DML on user tables, dynamic
/// SQL, grants) therefore runs with the caller's rights. Checked on the routines as kindled, from the catalog: a DEFINER
/// routine whose body does any of that fails the test, unless it is listed here with the reason it is read-only.
/// </summary>
[NonParallelizable]
public abstract partial class DefinerRoutinesReadOnlySharedTests : ObjectScriptDeployFixture
{
    // Each one PREPAREs only statements that read: why it needs dynamic SQL is given beside it.
    private static readonly Dictionary<string, string> ReadOnlyDynamicSql = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BypassStatisticsCache"] = "reads and sets the session's information_schema_stats_expiry, a variable MariaDB does not have",
        ["RestoreStatisticsCache"] = "puts the session's information_schema_stats_expiry back, from a value cast to a number",
        ["InnodbTableName"] = "selects from INNODB_TABLES or INNODB_SYS_TABLES by version; the pattern stays a variable",
        ["WaitForTable"] = "opens a table (DO (SELECT 1 ... LIMIT 0)) to wait out another session's DDL on it; reads no row",
        ["GenerateTableJSON"] = "selects a table's check constraints from INFORMATION_SCHEMA with a version-chosen shape; names stay variables",
        ["TableTablespace"] = "selects from INNODB_TABLES / INNODB_TABLESPACES (SYS_ names below 8.0) by version; the name stays a variable",
        ["TableDataDirectory"] = "selects from INNODB_DATAFILES / INNODB_TABLES (SYS_ names below 8.0) by version; the name stays a variable",
        ["FirstRelevantSkip"] = "copies INNODB_FOREIGN / INNODB_SYS_FOREIGN (by version) into a temporary table; the statement is a constant",
        ["ResolveDeferredSkips"] = "copies one table's KEY_COLUMN_USAGE rows into a temporary table, opening that table (LIMIT 0) to hold its lock; the names are bound or backtick-wrapped",
    };

    // Read with the installer's rights for another database's name, each for a reason: a foreign key's child can live in
    // another database (BaseTableExists, and WaitForTable, which it waits with), and raising a skip reads nothing.
    private static readonly Dictionary<string, string> AnswersForAnyDatabase = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BaseTableExists"] = "whether a table exists, for a foreign key whose child is in another database; returns a flag",
        ["WaitForTable"] = "opens a table to wait out another session's DDL on it, for BaseTableExists; reads no row",
        ["RaiseSkippedTable"] = "raises the skip for a table a read missed; reads nothing",
    };

    private static readonly string[] ChangingRoutines =
    [
        "ConvergePrimaryKeys", "CreateMissingFullTextIndexes", "DestructiveChangeGate", "DropModifiedFullTextIndexes", "EventQuench",
        "ExpressionMapAdopt", "ExpressionMapRecord", "ForeignKeyQuench", "IndexOnlyQuench", "MissingIndexesAndConstraintsQuench",
        "MissingTableAndColumnQuench", "ModifiedTableQuench", "ParseTableJson", "RebuildTable", "TableQuench", "SequenceQuench",
        "ExecuteOnline", "ReapplyPermissions", "KeepHistoryForNewVersionedTable", "SetSystemVersioningAlterHistory",
    ];

    [GeneratedRegex(@"'(?:[^'\\]|\\.|'')*'")] private static partial Regex StringLiteral();
    [GeneratedRegex(@"--[^\n]*")] private static partial Regex LineComment();
    [GeneratedRegex(@"(?m)^\s*--[^\n]*$")] private static partial Regex WholeLineComment();
    [GeneratedRegex(@"\bPREPARE\s+\w+\s+FROM\b", RegexOptions.IgnoreCase)] private static partial Regex Dynamic();
    [GeneratedRegex(@"\bHANDLER\s+FOR\b[^;]*?\b(SQLEXCEPTION|SQLSTATE\s+'45000')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex HandlerCatchingTheGuard();
    [GeneratedRegex(@"\b(GRANT|REVOKE)\s+\w", RegexOptions.IgnoreCase)] private static partial Regex Grants();
    // A copy into a working table whose statement names an InnoDB catalog view within the next few hundred characters.
    [GeneratedRegex(@"INSERT\s+(?:IGNORE\s+)?INTO\s+(_SchemaSmith_\w+)[\s\S]{0,700}?INNODB_\w+[\s\S]{0,160}", RegexOptions.IgnoreCase)] private static partial Regex InnodbCopy();
    [GeneratedRegex(@"\b(ALTER\s+TABLE|RENAME\s+TABLE|CREATE\s+(UNIQUE\s+)?(TABLE|INDEX|VIEW|TRIGGER|EVENT|PROCEDURE|FUNCTION)|DROP\s+(TABLE|INDEX|VIEW|TRIGGER|EVENT|PROCEDURE|FUNCTION))\b", RegexOptions.IgnoreCase)] private static partial Regex Ddl();
    [GeneratedRegex(@"\b(?:INSERT\s+(?:IGNORE\s+)?INTO|REPLACE\s+INTO|UPDATE|DELETE\s+(?:\w+\s+)?FROM)\s+`?([A-Za-z_][\w$]*)", RegexOptions.IgnoreCase)] private static partial Regex Dml();

    private static IEnumerable<string> Changes(string body)
    {
        // Whole-line comments first: an apostrophe in one would otherwise throw the string-literal match out of step.
        var text = LineComment().Replace(StringLiteral().Replace(WholeLineComment().Replace(body, ""), "''"), "");
        if (Dynamic().IsMatch(text)) yield return "dynamic SQL";
        if (Grants().IsMatch(text)) yield return "grants";
        foreach (Match m in Ddl().Matches(text)) yield return "DDL: " + Regex.Replace(m.Value, @"\s+", " ");
        foreach (Match m in Dml().Matches(text))
        {
            var target = m.Groups[1].Value;
            if (target.StartsWith("SchemaSmith_", StringComparison.OrdinalIgnoreCase) || target.StartsWith("_SchemaSmith_", StringComparison.OrdinalIgnoreCase)) continue;
            yield return "DML on " + target;
        }
    }

    [Test]
    public void EveryDefinerRoutine_IsReadOnly_AndEveryChangingRoutineRunsWithTheCallersRights()
    {
        WritePackage("");
        Deploy();
        var routines = new List<(string Name, string Security, string Body)>();
        using (var connection = Schema.DataAccess.DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT ROUTINE_NAME, SECURITY_TYPE, COALESCE(ROUTINE_DEFINITION, '') FROM information_schema.ROUTINES "
                                  + $"WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME LIKE 'SchemaSmith\\_%'";
            using var reader = command.ExecuteReader();
            while (reader.Read()) routines.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        var offenders = routines.Where(r => r.Security == "DEFINER" && !ReadOnlyDynamicSql.ContainsKey(r.Name.Replace("SchemaSmith_", "")))
            .Select(r => (r.Name, Changes: Changes(r.Body).Distinct().ToList())).Where(r => r.Changes.Count > 0)
            .Select(r => $"{r.Name}: {string.Join(", ", r.Changes)}").OrderBy(s => s).ToList();
        var allowedButChanging = routines.Where(r => r.Security == "DEFINER" && ReadOnlyDynamicSql.ContainsKey(r.Name.Replace("SchemaSmith_", "")))
            .Select(r => (r.Name, Changes: Changes(r.Body).Where(c => c != "dynamic SQL").Distinct().ToList())).Where(r => r.Changes.Count > 0)
            .Select(r => $"{r.Name}: {string.Join(", ", r.Changes)}").ToList();
        var notInvoker = ChangingRoutines.Where(n => routines.All(r => !(r.Name.Equals("SchemaSmith_" + n, StringComparison.OrdinalIgnoreCase) && r.Security == "INVOKER"))).ToList();
        var takesADatabase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var connection = Schema.DataAccess.DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT DISTINCT SPECIFIC_NAME FROM information_schema.PARAMETERS WHERE SPECIFIC_SCHEMA = '{MainDb}' "
                                  + "AND PARAMETER_NAME IN ('p_DatabaseName', 'p_Db', 'p_Schema')";
            using var reader = command.ExecuteReader();
            while (reader.Read()) takesADatabase.Add(reader.GetString(0));
        }
        var unguarded = routines.Where(r => r.Security == "DEFINER" && takesADatabase.Contains(r.Name)
                                            && !AnswersForAnyDatabase.ContainsKey(r.Name.Replace("SchemaSmith_", ""))
                                            && !r.Body.Contains("SchemaSmith_RequireOwnDatabase", StringComparison.Ordinal))
            .Select(r => r.Name).OrderBy(n => n).ToList();
        // A handler for SQLEXCEPTION (or the guard's SQLSTATE) declared before the guard call catches its refusal, and the
        // routine reads anyway: the guard must come first.
        var swallowed = routines.Where(r => r.Body.Contains("SchemaSmith_RequireOwnDatabase", StringComparison.Ordinal)
                                            && HandlerCatchingTheGuard().IsMatch(r.Body[..r.Body.IndexOf("SchemaSmith_RequireOwnDatabase", StringComparison.Ordinal)]))
            .Select(r => r.Name).OrderBy(n => n).ToList();
        // InnoDB's own catalog views list every database. A DEFINER routine that copies one into a working table keeps only
        // its own database's rows and drops the table on an error path too, or a caller who makes it fail part-way reads
        // other databases' rows with the installer's rights.
        var catalogLeaks = routines.Where(r => r.Security == "DEFINER")
            .SelectMany(r => InnodbCopy().Matches(r.Body).Select(m => (r.Name, r.Body, Table: m.Groups[1].Value, Window: m.Value)))
            .Where(c => !Regex.IsMatch(c.Window, @"\bWHERE\b", RegexOptions.IgnoreCase)
                        || !Regex.IsMatch(c.Body, @"EXIT\s+HANDLER\s+FOR\s+SQLEXCEPTION\s+BEGIN\s+DROP\s+TEMPORARY\s+TABLE\s+IF\s+EXISTS\s+" + Regex.Escape(c.Table) + @"\b", RegexOptions.IgnoreCase))
            .Select(c => $"{c.Name}: {c.Table}").OrderBy(n => n).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(routines.Count, Is.GreaterThan(100), "setup: the helpers were kindled");
            Assert.That(catalogLeaks, Is.Empty, "a DEFINER routine copies InnoDB's server-wide catalog into a working table without keeping only its own "
                                                + "database's rows and dropping the table on an error path");
            Assert.That(offenders, Is.Empty, "DEFINER routines that change something; make them SQL SECURITY INVOKER");
            Assert.That(allowedButChanging, Is.Empty, "a routine listed as read-only dynamic SQL also changes something");
            Assert.That(notInvoker, Is.Empty, "changing routines not kindled as SQL SECURITY INVOKER");
            Assert.That(takesADatabase, Has.Count.GreaterThan(15), "setup: the routines taking a database name were found");
            Assert.That(unguarded, Is.Empty, "routines reading with the installer's rights for any database they are given; call SchemaSmith_RequireOwnDatabase first");
            Assert.That(swallowed, Is.Empty, "a handler declared before the guard call swallows its refusal; call the guard before it");
        });
    }
}
