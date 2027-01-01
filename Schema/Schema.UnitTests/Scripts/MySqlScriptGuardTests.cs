// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Capabilities;

namespace Schema.UnitTests.Scripts;

/// <summary>
/// Mechanical guards over the shipped MySQL and MariaDB scripts.
/// </summary>
[TestFixture]
public class MySqlScriptGuardTests
{
    /// <summary>
    /// Every working table the scripts create declares its character set. Without one it takes the target
    /// database's default, and in a latin1 or utf8mb3 database the first comparison between it and another working
    /// table, or a catalog column, fails with "Illegal mix of collations" -- every deploy to such a database, and
    /// nothing a deploy into a utf8mb4 database can show. A table-level DEFAULT CHARSET, or a character set on each
    /// character column, satisfies it.
    /// </summary>
    [Test]
    public void EveryWorkingTable_DeclaresItsCharacterSet()
    {
        var offenders = new List<string>();
        var tablesChecked = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (Match start in Regex.Matches(code, @"CREATE\s+(?:TEMPORARY\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(`?\w+`?)\s*\(",
                         RegexOptions.IgnoreCase))
            {
                var close = ClosingParen(code, start.Index + start.Length - 1);
                if (close < 0) continue;
                tablesChecked++;
                var body = code[(start.Index + start.Length)..close];
                var options = code[(close + 1)..].Split(';')[0];
                if (Regex.IsMatch(options, @"\b(?:CHARSET|CHARACTER\s+SET)\b", RegexOptions.IgnoreCase)) continue;

                var bare = Regex.Split(body, @",(?![^()]*\))")
                    .Select(c => Regex.Replace(c, @"\s+", " ").Trim())
                    .Where(c => Regex.IsMatch(c, @"^`?\w+`? (?:VARCHAR|CHAR|TINYTEXT|TEXT|MEDIUMTEXT|LONGTEXT|ENUM|SET)\b",
                                    RegexOptions.IgnoreCase)
                                && !Regex.IsMatch(c, @"\b(?:CHARSET|CHARACTER\s+SET|COLLATE)\b", RegexOptions.IgnoreCase))
                    .ToList();
                offenders.AddRange(bare.Select(c => $"{name}: {start.Groups[1].Value} {c}"));
            }
        }

        Assert.That(tablesChecked, Is.GreaterThan(100), "too few working tables found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A working table character column has no character set, so it takes the target database's default and "
            + "a deploy to a latin1 or utf8mb3 database fails comparing with it. Declare DEFAULT CHARSET=utf8mb4 on "
            + "the table:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// A catalog read that compares the schema through SchemaSmith_IdentifierKey alone calls the function on every row
    /// of every database on the server, so its cost grows with the server rather than the target. Each such comparison
    /// is preceded by a plain comparison of the same column, which the catalog serves for one database; the key still
    /// decides, because the plain comparison is case-insensitive and can only let more rows through.
    /// </summary>
    [Test]
    public void EveryCatalogSchemaKeyComparison_IsPrefiltered()
    {
        var offenders = new List<string>();
        var comparisons = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (Match key in Regex.Matches(code,
                         @"SchemaSmith_IdentifierKey\((?<col>(?:\w+\.)?(?:TABLE_SCHEMA|CONSTRAINT_SCHEMA|REFERENCED_TABLE_SCHEMA|ROUTINE_SCHEMA|EVENT_SCHEMA|TRIGGER_SCHEMA|INDEX_SCHEMA|SCHEMA_NAME))\)\s*=",
                         RegexOptions.IgnoreCase))
            {
                comparisons++;
                var before = code[Math.Max(0, key.Index - 200)..key.Index];
                // The held-table exclusion (CatalogReads_LeaveOutTheHeldTablesTheDeployCannotActOn) may sit between the two.
                var prefilter = $@"(?<![\w.]){Regex.Escape(key.Groups["col"].Value)}\s*=\s*[^=]+?\s+AND\s*(?:\(@ss_exempt_held IS NULL OR (?:\w+\.)?\w+ <> @ss_skip_scope_db OR FIND_IN_SET\(CAST\((?:\w+\.)?TABLE_NAME AS BINARY\), @ss_exempt_held\) = 0\)\s+AND\s*)?$";
                if (!Regex.IsMatch(before, prefilter, RegexOptions.IgnoreCase))
                    offenders.Add($"{name}: {Regex.Replace(code.Substring(key.Index, Math.Min(110, code.Length - key.Index)), @"\s+", " ")}");
            }
        }

        Assert.That(comparisons, Is.GreaterThan(80), "too few schema-key comparisons found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A catalog schema is compared only through SchemaSmith_IdentifierKey, which reads every database on the "
            + "server. Put a plain comparison of the same column in front of it (`<column> = v_DbCi AND ...`):\n  "
            + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// MySQL refuses a statement that reads one temporary table twice ("Can't reopen table"), when it runs and not when the
    /// procedure is created. MariaDB takes it, so a statement only MariaDB reaches is listed here with the work table it reads.
    /// </summary>
    [Test]
    public void NoStatementMySqlReaches_ReadsOneTemporaryTableTwice()
    {
        string[] mariaDbOnly =
        [
            "SchemaSmith_MissingIndexesAndConstraintsQuench.sql: UPDATE _SchemaSmith_StaleColumnChecks",
            "SchemaSmith_ModifiedTableQuench.sql: CREATE TEMPORARY TABLE _SchemaSmith_LostColumnChecks",
        ];
        var reads = 0;
        var twice = new List<string>();
        foreach (var (name, sql) in Scripts())
        {
            if (!name.Contains(".MySQL.")) continue;
            var code = Regex.Replace(sql, @"--[^\r\n]*|/\*(?!M?!).*?\*/|'(?:[^'\\]|\\.|'')*'", " ", RegexOptions.Singleline);
            foreach (var part in code.Split(';'))
            {
                var statement = Regex.Split(part, @"\b(?:BEGIN|DO|THEN|ELSE)\b(?=\s*(?:SELECT|INSERT|UPDATE|DELETE|CREATE|SET|IF)\b)", RegexOptions.IgnoreCase)[^1];
                var tables = Regex.Matches(statement, @"\b(?:FROM|JOIN|INTO|UPDATE)\s+(?<table>_SchemaSmith_\w+)(?!\w*\.)", RegexOptions.IgnoreCase)
                    .Select(m => m.Groups["table"].Value).ToList();
                reads += tables.Count;
                if (tables.Count == tables.Distinct().Count()) continue;
                var line = $"{name[(name.IndexOf(".MySQL.", StringComparison.Ordinal) + 7)..]}: {Regex.Replace(statement.Trim(), @"\s+", " ")}";
                if (!mariaDbOnly.Any(line.StartsWith)) twice.Add(line[..Math.Min(260, line.Length)]);
            }
        }

        Assert.That(reads, Is.GreaterThan(500), "too few reads of work tables found; the scan is broken");
        Assert.That(twice, Is.Empty, "MySQL cannot read a temporary table twice in one statement (error 1137). Keep what the "
            + "second read finds in a column or another table:\n  " + string.Join("\n  ", twice));
    }

    /// <summary>
    /// On MariaDB and MySQL 5.7 a catalog read of the whole target database waits for each table another session's DDL
    /// holds, or fails on it in strict mode, even one the deploy cannot act on. The deploy names those
    /// (@ss_exempt_held, SchemaSmith_FirstRelevantSkip), and every read of the target database leaves them out by a
    /// condition on the table name alone, which the server applies before it opens a table. A new read without it
    /// waits on an unrelated table again.
    /// </summary>
    [Test]
    public void CatalogReads_LeaveOutTheHeldTablesTheDeployCannotActOn()
    {
        const string views = @"INFORMATION_SCHEMA\.(?<view>COLUMNS|STATISTICS|KEY_COLUMN_USAGE|PARTITIONS|TABLE_CONSTRAINTS|CHECK_CONSTRAINTS|REFERENTIAL_CONSTRAINTS|TABLES)\b";
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "WHERE", "ON", "JOIN", "LEFT", "INNER", "GROUP", "ORDER", "LIMIT", "UNION", "AND", "USING", "STRAIGHT_JOIN", "CROSS", "RIGHT" };
        var offenders = new List<string>();
        var reads = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (var statement in code.Split(';'))
            {
                var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var unaliased = 0;
                foreach (Match v in Regex.Matches(statement, views + @"(?:\s+(?:AS\s+)?(?<alias>[A-Za-z_]\w*))?", RegexOptions.IgnoreCase))
                {
                    var alias = v.Groups["alias"].Success && !keywords.Contains(v.Groups["alias"].Value) ? v.Groups["alias"].Value : null;
                    if (alias == null) unaliased++;
                    else aliases[alias] = v.Groups["view"].Value.ToUpperInvariant();
                }
                // A read of the target database: its schema column compared with the deploy's own database.
                foreach (Match s in Regex.Matches(statement,
                             @"(?<![\w.])(?:(?<alias>\w+)\.)?(?:TABLE_SCHEMA|CONSTRAINT_SCHEMA|REFERENCED_TABLE_SCHEMA)\s*=\s*(?:v_DbCi|p_Schema|p_DatabaseName|DATABASE\(\))",
                             RegexOptions.IgnoreCase))
                {
                    var alias = s.Groups["alias"].Success ? s.Groups["alias"].Value : null;
                    if (alias != null ? !aliases.TryGetValue(alias, out var view) || view == "CHECK_CONSTRAINTS" : aliases.Count > 0 || unaliased != 1) continue;
                    reads++;
                    // By name within the deploy's own database only: a table of that name in another database is read.
                    var prefix = alias == null ? "" : Regex.Escape(alias) + @"\.";
                    var exclusion = $@"\(@ss_exempt_held IS NULL OR {prefix}(?:TABLE_SCHEMA|CONSTRAINT_SCHEMA) <> @ss_skip_scope_db OR FIND_IN_SET\(CAST\({prefix}TABLE_NAME AS BINARY\), @ss_exempt_held\) = 0\)";
                    if (!Regex.IsMatch(statement, exclusion, RegexOptions.IgnoreCase))
                        offenders.Add($"{name}: {Regex.Replace(s.Value, @"\s+", " ")}");
                }
            }
        }

        Assert.That(reads, Is.GreaterThan(80), "too few catalog reads of the target database found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A catalog read of the target database does not leave out the held tables the deploy cannot act on, so it waits "
            + "on them (MariaDB, MySQL 5.7). Add `AND (@ss_exempt_held IS NULL OR <alias>.TABLE_SCHEMA <> @ss_skip_scope_db OR "
            + "FIND_IN_SET(CAST(<alias>.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)` after its schema comparison:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// With lower_case_table_names=1, MySQL 8.0's catalog schema columns carry an explicit utf8mb3_tolower_ci, so
    /// comparing one to an explicit COLLATE is an illegal mix of collations and the procedure fails. The value goes
    /// through a variable declared in utf8mb4_general_ci, whose collation is implicit and gives way.
    /// </summary>
    [Test]
    public void NoCatalogSchemaColumn_IsComparedToAnInlineCollate()
    {
        var offenders = new List<string>();
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (Match m in Regex.Matches(code,
                         @"(?<![\w.])(?:\w+\.)?(?:TABLE_SCHEMA|CONSTRAINT_SCHEMA|REFERENCED_TABLE_SCHEMA|ROUTINE_SCHEMA|EVENT_SCHEMA|TRIGGER_SCHEMA|INDEX_SCHEMA|SCHEMA_NAME)\s*=\s*(?:(?!\bAND\b)[^;\r\n])*?\bCOLLATE\b",
                         RegexOptions.IgnoreCase))
                offenders.Add($"{name}: {Regex.Replace(m.Value, @"\s+", " ")}");
        }

        Assert.That(offenders, Is.Empty,
            "A catalog schema column is compared to an inline COLLATE, which fails with lower_case_table_names=1 on "
            + "MySQL 8.0. Compare it to a variable instead (`<column> = v_DbCi`):\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// With lower_case_table_names=1 the catalog spells the deploy's database in lower case, whatever spelling the target
    /// was given, so a byte-for-byte comparison of the two finds nothing and the step it belongs to is skipped in silence.
    /// Database names are compared through SchemaSmith_IdentifierKey. No default-setting server can show the miss.
    /// </summary>
    [Test]
    public void NoDatabaseName_IsComparedByteForByte()
    {
        var offenders = new List<string>();
        var keyComparisons = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            keyComparisons += Regex.Matches(code, @"SchemaSmith_IdentifierKey\((?:\w+\.)?\w*Schema\w*\)\s*=", RegexOptions.IgnoreCase).Count;
            foreach (Match m in Regex.Matches(code,
                         @"CAST\(\s*(?:CONVERT\(\s*)?(?:v_DbCi|p_DatabaseName|p_Schema|DATABASE\(\)|(?:\w+\.)?(?:TABLE_SCHEMA|CONSTRAINT_SCHEMA|REFERENCED_TABLE_SCHEMA))\s*(?:USING\s+\w+\s*\))?\s*AS\s+BINARY\s*\)",
                         RegexOptions.IgnoreCase))
                offenders.Add($"{name}: {Regex.Replace(code[code.LastIndexOf('\n', m.Index)..(m.Index + m.Length)], @"\s+", " ").Trim()}");
        }

        Assert.That(keyComparisons, Is.GreaterThan(80), "too few schema-key comparisons found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A database name is compared byte for byte, which misses the deploy's own database where the server stores "
            + "names in lower case. Compare SchemaSmith_IdentifierKey of both sides:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// MySQL 5.7 and MariaDB 10.2 keep CHARACTER_MAXIMUM_LENGTH of ROUTINES and PARAMETERS in an INT, which the length of
    /// a LONGTEXT overflows. Strict mode makes that an error inside a statement that writes, and SchemaSmith's own helper
    /// functions return LONGTEXT, so such a read fails every deploy that reaches it. No newer server can show the miss.
    /// </summary>
    [Test]
    public void NoWritingStatement_ReadsTheRoutineList()
    {
        var offenders = new List<string>();
        var reads = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (Match m in Regex.Matches(code, @"INFORMATION_SCHEMA\.(ROUTINES|PARAMETERS)\b", RegexOptions.IgnoreCase))
            {
                reads++;
                var statement = code[(code.LastIndexOf(';', m.Index) + 1)..m.Index];
                if (Regex.IsMatch(statement, @"\b(INSERT|REPLACE)\s+(IGNORE\s+)?INTO\b|\bUPDATE\s|\bDELETE\s|\bCREATE\s+TEMPORARY\s", RegexOptions.IgnoreCase))
                    offenders.Add($"{name}: {Regex.Replace(statement, @"\s+", " ").Trim()[..60]}...");
            }
        }

        Assert.That(reads, Is.GreaterThan(3), "too few reads of the routine list found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A statement that writes reads INFORMATION_SCHEMA.ROUTINES or PARAMETERS, which fails on MySQL 5.7 and MariaDB 10.2. "
            + "Read it with SELECT ... INTO first:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// Every working table the scripts and the tools create has a primary key. A server running MariaDB's innodb_force_primary_key
    /// or MySQL's sql_require_primary_key refuses a temporary table without one too, so a single keyless table fails
    /// every deploy there.
    /// </summary>
    [Test]
    public void EveryWorkingTable_HasAPrimaryKey()
    {
        var offenders = new List<string>();
        var tablesChecked = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            foreach (Match start in Regex.Matches(code, @"CREATE\s+TEMPORARY\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(`?\w+`?)",
                         RegexOptions.IgnoreCase))
            {
                tablesChecked++;
                var statement = code[start.Index..].Split(';')[0];
                if (!CopiesAUsersTable(statement) && !Regex.IsMatch(statement, @"\bPRIMARY\s+KEY\b", RegexOptions.IgnoreCase))
                    offenders.Add($"{name}: {start.Groups[1].Value}");
            }
        }
        var inTools = WorkingTablesOfTheTools();
        offenders.AddRange(inTools.Where(t => !Regex.IsMatch(t.Statement, @"\bPRIMARY\s+KEY\b", RegexOptions.IgnoreCase)).Select(t => $"{t.Name}: {t.Statement}"));

        Assert.That(tablesChecked, Is.GreaterThan(100), "too few working tables found; the scan is broken");
        Assert.That(inTools, Has.Count.GreaterThan(3), "too few working tables found in the tools' sources; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A working table has no primary key, so every deploy fails on a server that requires one. Give it one "
            + "(a RowId INT AUTO_INCREMENT PRIMARY KEY column also works ahead of a SELECT):\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// Every working table is ROW_FORMAT=DYNAMIC, in the scripts and in the statements the tools build. Without it the
    /// table takes the server's innodb_default_row_format, and COMPACT and REDUNDANT stop an indexed column at 767 bytes
    /// and hold fewer long columns in a row, so every deploy to such a server fails.
    /// </summary>
    [Test]
    public void EveryWorkingTable_IsDynamic()
    {
        var scripts = Scripts().Select(s => (s.Name, Code: Regex.Replace(s.Sql, @"--[^\r\n]*", string.Empty))).ToList();
        var inScripts = WorkingTables(scripts).ToList();
        var inTools = WorkingTablesOfTheTools();

        var offenders = inScripts.Concat(inTools).Where(t => !CopiesAUsersTable(t.Statement) && !Regex.IsMatch(t.Statement, @"\bROW_FORMAT\s*=\s*DYNAMIC\b", RegexOptions.IgnoreCase))
            .Select(t => $"{t.Name}: {Regex.Replace(t.Statement, @"\s+", " ")[..Math.Min(110, Regex.Replace(t.Statement, @"\s+", " ").Length)]}").ToList();

        Assert.That(inScripts, Has.Count.GreaterThan(150), "too few working tables found in the scripts; the scan is broken");
        Assert.That(inTools, Has.Count.GreaterThan(3), "too few working tables found in the tools' sources; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A working table takes the server's default row format, so a deploy fails where that is COMPACT or REDUNDANT. "
            + "Add ROW_FORMAT=DYNAMIC to its options:\n  " + string.Join("\n  ", offenders));
    }

    // CREATE ... LIKE takes the key and the row format of the table it copies, which the server has accepted already.
    private static bool CopiesAUsersTable(string statement) =>
        Regex.IsMatch(statement, @"^CREATE\s+TEMPORARY\s+TABLE\s+\w+\s+LIKE\s+`'", RegexOptions.IgnoreCase);

    // PostgreSQL's temporary tables are left out by their names.
    private static List<(string Name, string Statement)> WorkingTablesOfTheTools() =>
        WorkingTables(RepoSources.CSharpFiles(includeTestProjects: false).Select(f => (Path.GetFileName(f), File.ReadAllText(f))))
            .Where(t => Regex.IsMatch(t.Statement, @"_SchemaSmith_|UnopenableTables|\{name\}")).ToList();

    private static IEnumerable<(string Name, string Statement)> WorkingTables(IEnumerable<(string Name, string Code)> sources) =>
        sources.SelectMany(s => Regex.Matches(s.Code, @"CREATE\s+TEMPORARY\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?[`_{\w]", RegexOptions.IgnoreCase)
            .Select(m => (s.Name, s.Code[m.Index..].Split(';')[0])));

    /// <summary>
    /// MySQL 8.0.22 misreads SET @var := (SELECT ...) inside a stored program from its second execution in a session:
    /// the variable comes back NULL. A loop that advances that way stops after two rows with no error, and a check
    /// computed that way passes on every call after the first. SELECT (SELECT ...) INTO @var gives the same value,
    /// NULL when no row matches, on every patch.
    /// </summary>
    [Test]
    public void NoUserVariable_IsSetFromABareSubquery()
    {
        var offenders = new List<string>();
        var selectIntoVariable = 0;
        foreach (var (name, sql) in Scripts())
        {
            var code = Regex.Replace(sql, @"--[^\r\n]*", string.Empty);
            selectIntoVariable += Regex.Matches(code, @"\bINTO\s+@\w+", RegexOptions.IgnoreCase).Count;
            offenders.AddRange(Regex.Matches(code, @"\bSET\s+@\w+\s*:?=\s*\(\s*SELECT\b", RegexOptions.IgnoreCase)
                .Select(m => $"{name}: {Regex.Replace(m.Value, @"\s+", " ")}"));
        }

        Assert.That(selectIntoVariable, Is.GreaterThan(50), "too few SELECT ... INTO @var found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A user variable is set from a bare subquery, which MySQL 8.0.22 reads as NULL from the second execution in a "
            + "session. Write SELECT (SELECT ...) INTO @var instead:\n  " + string.Join("\n  ", offenders));
    }

    private static int ClosingParen(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// A catalog read that matches a database or table only through SchemaSmith_IdentifierKey() gives MariaDB no name it
    /// can look up, so it opens every table definition on the server to answer: slower with every database the server
    /// holds, and exposed to error 1684 from DDL anywhere on it. Each keyed comparison with a single value therefore
    /// is followed by a lookup on the same value, (@@lower_case_table_names = 2 OR x.TABLE_SCHEMA = CONVERT(key USING
    /// utf8mb3)), and the same for TABLE_NAME. The key is the catalog's spelling under lower_case_table_names 0 and 1, so the lookup never drops a
    /// row the keyed check keeps; under 2 the catalog keeps the declared spelling and the read is left as it was.
    /// utf8mb3 is the catalog's character set: a utf8mb4 value turns the lookup back into a scan. In the scripts MySQL
    /// shares, the lookup sits in a MariaDB-only comment (/*M! ... */): MySQL 8.0 refuses a utf8mb3 value against its
    /// lower_case_table_names=1 dictionary (Illegal mix of collations), warns that utf8mb3 is deprecated, and reads
    /// its dictionary without opening tables anyway. A comparison with another table's key column (a join) has no
    /// single value to look up and is not checked.
    /// The one exception is a TABLES read that needs nothing from inside the table (only its schema and name): there a
    /// name lookup makes MariaDB open the table, so a table under another session's DDL is skipped (warning 1684) and
    /// reads as absent, while the keyed scan lists it from its name alone. Such a read keeps the schema lookup and must
    /// not carry the name lookup.
    /// </summary>
    [Test]
    public void EveryKeyedCatalogLookup_GivesTheServerANameToLookUp()
    {
        var tablesSource = new Regex(@"information_schema\.TABLES\b(?:\s+(?:AS\s+)?(?!WHERE\b|JOIN\b|ON\b|LEFT\b|INNER\b)(?<alias>\w+))?", RegexOptions.IgnoreCase);
        const string dataColumns = "TABLE_TYPE|ENGINE|VERSION|ROW_FORMAT|TABLE_ROWS|AVG_ROW_LENGTH|DATA_LENGTH|MAX_DATA_LENGTH|INDEX_LENGTH|DATA_FREE|"
                                   + "AUTO_INCREMENT|CREATE_TIME|UPDATE_TIME|CHECK_TIME|TABLE_COLLATION|CHECKSUM|CREATE_OPTIONS|TABLE_COMMENT|MAX_INDEX_LENGTH|TEMPORARY";
        // A TABLES read answered from names alone: its source is information_schema.TABLES and no column from inside the table is named.
        bool NamesOnlyTablesRead(string statement, string alias)
        {
            var sources = tablesSource.Matches(statement).Where(s => s.Groups["alias"].Success
                ? s.Groups["alias"].Value.Equals(alias, StringComparison.OrdinalIgnoreCase)
                : alias.Length == 0).ToList();
            if (sources.Count == 0) return false;
            var data = alias.Length == 0
                ? $@"(?<![\w.]){dataColumns.Replace("|", @"(?!\w)|(?<![\w.])")}(?!\w)"
                : $@"\b{Regex.Escape(alias)}\.(?:{dataColumns})\b";
            return !Regex.IsMatch(statement, data, RegexOptions.IgnoreCase);
        }
        var namesOnlyReads = 0;
        var namesOnlyOffenders = new List<string>();
        const string single = @"(?:\?|@?\w+|SchemaSmith_IdentifierKey\(\s*(?:\?|@?\w+)\s*\))";
        var keyed = new Regex(
            $@"SchemaSmith_IdentifierKey\(\s*(?:(?<alias>\w+)\.)?(?<column>TABLE_SCHEMA|TABLE_NAME)\s*\)\s*(?:(?<equals>=)\s*(?<value>{single})(?![\w.(])|IN\s*\(\s*(?<value>{single})(?:\s*,\s*(?<value>{single}))*\s*\))",
            RegexOptions.IgnoreCase);
        var keyOf = new Regex(@"^SchemaSmith_IdentifierKey\(\s*(?<p>@?\w+)\s*\)$", RegexOptions.IgnoreCase);
        var offenders = new List<string>();
        var schemaChecked = 0;
        var nameChecked = 0;
        foreach (var (name, sql) in Scripts())
        foreach (var statement in WithoutLineCommentsOutsideLiterals(sql).Split(';'))
        foreach (Match m in keyed.Matches(statement))
        {
            var column = m.Groups["column"].Value;
            if (column.Equals("TABLE_SCHEMA", StringComparison.OrdinalIgnoreCase)) schemaChecked++; else nameChecked++;
            // The lookup must follow this comparison and carry its value: a lookup elsewhere in the statement, or on
            // another value, would leave this one a scan (or drop rows it keeps).
            var values = m.Groups["value"].Captures.Select(c =>
            {
                var key = keyOf.Match(c.Value);
                var v = key.Success ? $"IF(@@lower_case_table_names = 0, {key.Groups["p"].Value}, LOWER({key.Groups["p"].Value}))" : c.Value;
                return $"CONVERT({v} USING utf8mb3)";
            }).ToList();
            var target = (m.Groups["alias"].Success ? m.Groups["alias"].Value + "." : "") + column;
            var expected = $"AND (@@lower_case_table_names = 2 OR {target} "
                           + (m.Groups["equals"].Success ? $"= {values[0]})" : $"IN ({string.Join(", ", values)}))");
            if (name.Contains(".MySQL.", StringComparison.Ordinal)) expected = $"/*M! {expected} */";
            var follows = WithoutWhitespace(statement[(m.Index + m.Length)..]);
            var hasLookup = follows.StartsWith(WithoutWhitespace(expected), StringComparison.OrdinalIgnoreCase);
            if (column.Equals("TABLE_NAME", StringComparison.OrdinalIgnoreCase) && NamesOnlyTablesRead(statement, m.Groups["alias"].Value))
            {
                namesOnlyReads++;
                if (hasLookup)
                    namesOnlyOffenders.Add($"{name.Replace("Schema.Scripts.", "")}: {Regex.Replace(m.Value, @"\s+", " ")}");
                continue;
            }
            if (!hasLookup)
                offenders.Add($"{name.Replace("Schema.Scripts.", "")}: {Regex.Replace(m.Value, @"\s+", " ")}\n    expected after it: {expected}");
        }

        Assert.That(schemaChecked, Is.GreaterThan(95), "too few keyed TABLE_SCHEMA comparisons found; the scan is broken");
        Assert.That(nameChecked, Is.GreaterThan(50), "too few keyed TABLE_NAME comparisons found; the scan is broken");
        Assert.That(namesOnlyReads, Is.GreaterThanOrEqualTo(5), "too few names-only TABLES reads found; the scan for them is broken");
        Assert.That(offenders, Is.Empty,
            "A catalog read matches a name only through SchemaSmith_IdentifierKey(), so the server opens every table on it to answer. "
            + "Put the lookup on the same value right after it, inside /*M! ... */ in a script MySQL also runs:\n  "
            + string.Join("\n  ", offenders));
        Assert.That(namesOnlyOffenders, Is.Empty,
            "A TABLES read that needs only the table's schema and name carries a table-name lookup. On MariaDB that lookup opens "
            + "the table, so a table under another session's DDL is skipped (1684) and reads as absent. Keep the schema lookup, "
            + "drop the name lookup:\n  " + string.Join("\n  ", namesOnlyOffenders));
    }

    private static string WithoutWhitespace(string text) => Regex.Replace(text, @"\s+", "");

    // A '--' comment, outside string literals (dynamic SQL is checked too). Block comments stay: MariaDB's executable
    // comments carry code.
    private static string WithoutLineCommentsOutsideLiterals(string sql)
    {
        var text = new System.Text.StringBuilder(sql.Length);
        char? quote = null;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (quote is not null)
            {
                text.Append(c);
                if (c == '\\' && i + 1 < sql.Length) text.Append(sql[++i]);
                else if (c == quote) quote = null;
            }
            else if (c is '\'' or '"')
            {
                text.Append(c);
                quote = c;
            }
            else if (c == '-' && i + 2 < sql.Length && sql[i + 1] == '-' && char.IsWhiteSpace(sql[i + 2]))
            {
                var end = sql.IndexOf('\n', i);
                i = (end < 0 ? sql.Length : end) - 1;
            }
            else text.Append(c);
        }
        return text.ToString();
    }

    /// <summary>
    /// A generated column's declared expression is compared with the catalog's text both as shown and as SQL. Without the
    /// second, a preview or a drift check calls every column holding a string literal changed; without the first, a package
    /// holding the catalog's own text is applied and fails.
    /// </summary>
    [Test]
    public void EveryGeneratedExpressionComparison_AlsoReadsTheCatalogTextAsSql()
    {
        var sql = Scripts().Single(s => s.Name.EndsWith("SchemaSmith_ModifiedTableQuench.sql", StringComparison.Ordinal)).Sql;
        const string declared = @"\s*!=\s*CAST\(TRIM\(c\.GeneratedExpression\) AS BINARY\)";
        var asShown = Regex.Matches(sql, @"CAST\(TRIM\(isc\.GENERATION_EXPRESSION\) AS BINARY\)" + declared).Count;
        var both = Regex.Matches(sql, @"CAST\(TRIM\(isc\.GENERATION_EXPRESSION\) AS BINARY\)" + declared
            + @"\)\s+AND CAST\(IFNULL\(TRIM\(SchemaSmith_ExpressionDefaultText\(isc\.GENERATION_EXPRESSION\)\), ''\) AS BINARY\)" + declared).Count;

        Assert.Multiple(() =>
        {
            Assert.That(asShown, Is.EqualTo(5), "the comparisons this test knows");
            Assert.That(both, Is.EqualTo(asShown), "a comparison reads the catalog's text in one form only");
        });
    }

    /// <summary>
    /// A functional index's expression is read from the catalog in one way everywhere. A pattern that removes a word
    /// before a quote also cut a literal ending in one ('$.first_name' to '$.first'), in the extraction and in both
    /// comparisons, so the package named another path and the deploy saw no difference.
    /// </summary>
    [Test]
    public void EveryRenderedIndexExpression_IsReadByTheFunctionThatKnowsWhereALiteralEnds()
    {
        var renderings = new List<string>();
        var offenders = new List<string>();
        foreach (var (name, sql) in Scripts())
        {
            var code = WithoutComments(sql);
            foreach (Match read in Regex.Matches(code, @"s\.EXPRESSION\b(?!\s+(?:IS|AS)\b)", RegexOptions.IgnoreCase))
            {
                if (code[..read.Index].EndsWith("SchemaSmith_IndexExpressionCutText(", StringComparison.Ordinal)) continue;
                renderings.Add(name);
                if (!code[..read.Index].EndsWith("SchemaSmith_ExpressionDefaultText(", StringComparison.Ordinal))
                    offenders.Add($"{name}: {Regex.Replace(code.Substring(Math.Max(0, read.Index - 60), 80), @"\s+", " ")}");
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(renderings, Has.Count.EqualTo(4), "the extraction, the two comparisons and the rebuild: " + string.Join(", ", renderings));
            Assert.That(offenders, Is.Empty, "An index expression is rendered without SchemaSmith_ExpressionDefaultText:\n  " + string.Join("\n  ", offenders));
        });
    }

    /// <summary>
    /// The grants a DROP takes off a routine have no other copy, so nothing may cut them short: not group_concat_max_len
    /// (1,024 characters by default on MySQL), and not a TEXT variable (64 KB).
    /// </summary>
    [Test]
    public void ARoutinesGrants_PassThroughNothingThatCutsThem()
    {
        var scripts = Scripts().ToList();
        var capture = WithoutComments(scripts.Single(s => s.Name.EndsWith("SchemaSmith_CapturePermissions.sql", StringComparison.Ordinal)).Sql);
        var reapply = WithoutComments(scripts.Single(s => s.Name.EndsWith("SchemaSmith_ReapplyPermissions.sql", StringComparison.Ordinal)).Sql);

        Assert.Multiple(() =>
        {
            Assert.That(capture, Does.Not.Contain("GROUP_CONCAT").IgnoreCase, "one aggregate is cut at the session's limit");
            Assert.That(capture, Does.Match(@"v_Script\s+LONGTEXT").And.Match(@"v_Denies\s+LONGTEXT"));
            Assert.That(reapply, Does.Match(@"p_Script\s+LONGTEXT").And.Match(@"v_Rest\s+LONGTEXT"));
        });
    }

    /// <summary>
    /// An UPDATE with a join can keep its target's row ids, the primary key, in an internal temporary table. A key over 1,024
    /// bytes then fails with error 1071 on MySQL 8.0.11 and 8.0.12, and on 8.0.13 where that table is a MEMORY one. Whether
    /// it does depends on the join order, so a passing deploy proves nothing.
    /// </summary>
    [Test]
    public void NoJoinedUpdate_TargetsAWorkingTableWithALongKey()
    {
        var scripts = Scripts().Select(s => (s.Name, Sql: Regex.Replace(s.Sql, @"--[^\r\n]*", string.Empty))).ToList();
        var keyBytes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, sql) in scripts)
            foreach (Match table in Regex.Matches(sql, @"CREATE\s+TEMPORARY\s+TABLE\s+(\w+)\s*\("))
            {
                var open = table.Index + table.Length - 1;
                var close = ClosingParen(sql, open);
                if (close < 0) continue;
                var body = sql[(open + 1)..close];
                var key = Regex.Match(body, @"PRIMARY\s+KEY\s*\(([^)]*)\)").Groups[1].Value.Split(',').Select(c => c.Trim(' ', '`'));
                var bytes = key.Sum(c => Regex.Match(body, $@"(?m)^\s*{Regex.Escape(c)}\s+VARCHAR\((\d+)\)") is { Success: true } m ? int.Parse(m.Groups[1].Value) * 4 + 2 : 0);
                keyBytes[table.Groups[1].Value] = Math.Max(bytes, keyBytes.GetValueOrDefault(table.Groups[1].Value));
            }

        var joined = scripts.SelectMany(s => Regex.Matches(s.Sql, @"\bUPDATE\s+(_SchemaSmith_\w+)(?:\s+\w+)?\s+(?:INNER\s+|LEFT\s+)?JOIN\b").Select(m => (s.Name, Table: m.Groups[1].Value))).ToList();
        var offenders = joined.Where(j => keyBytes.GetValueOrDefault(j.Table) > 1024).Select(j => $"{j.Name}: {j.Table}, {keyBytes[j.Table]} bytes").ToList();

        Assert.Multiple(() =>
        {
            Assert.That(joined, Has.Count.GreaterThan(20), "the scan is broken");
            Assert.That(keyBytes.Values.Count(b => b > 1024), Is.GreaterThan(5), "the scan is broken");
            Assert.That(offenders, Is.Empty, "write these with a subquery:\n  " + string.Join("\n  ", offenders));
        });
    }

    /// <summary>MySQL 8.0 before 8.0.22 refuses an UPDATE that joins an INFORMATION_SCHEMA table ("do not support the 'FOR UPDATE' clause").</summary>
    [Test]
    public void NoUpdate_JoinsTheCatalog()
    {
        var updates = Scripts().SelectMany(s => Regex.Matches(WithoutComments(s.Sql), @"(?m)^\s*UPDATE\s[^;]*?\sSET\s", RegexOptions.IgnoreCase).Select(m => (s.Name, Sql: m.Value))).ToList();
        var offenders = updates.Where(u => u.Sql.Contains("INFORMATION_SCHEMA.", StringComparison.OrdinalIgnoreCase)).Select(u => $"{u.Name}: {u.Sql.Trim()}").ToList();

        Assert.Multiple(() =>
        {
            Assert.That(updates, Has.Count.GreaterThan(50), "the scan is broken");
            Assert.That(offenders, Is.Empty, "read the catalog into a temporary table first:\n  " + string.Join("\n  ", offenders));
        });
    }

    private static string WithoutComments(string sql) => Regex.Replace(sql, @"(?m)^\s*--[^\r\n]*", string.Empty);

    private static IEnumerable<(string Name, string Sql)> Scripts()
    {
        var asm = typeof(Capability).Assembly;
        foreach (var resource in asm.GetManifestResourceNames()
                     .Where(n => n.Contains(".MySQL.", StringComparison.Ordinal) || n.Contains(".MariaDb.", StringComparison.Ordinal))
                     .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = asm.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            yield return (resource, reader.ReadToEnd());
        }
    }
}
