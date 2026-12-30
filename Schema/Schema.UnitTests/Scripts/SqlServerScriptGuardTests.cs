// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Capabilities;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Scripts;

/// <summary>
/// Mechanical guards over the shipped SQL Server scripts, for two properties v2.7.0 states as facts and
/// nothing enforced.
/// <para>
/// Both exist because the failure they prevent is SILENT. A re-added <c>NOLOCK</c> does not throw: a
/// dirty read can skip a row as easily as duplicate one, and a skipped row reads as an object that needs
/// creating — the wrong DDL, at exit 0. A widened identifier column does not throw either; it makes the
/// correlated joins unindexable again and the deploy merely gets slow, which no assertion notices.
/// </para>
/// </summary>
[TestFixture]
public class SqlServerScriptGuardTests
{
    private static readonly Assembly SchemaAsm = typeof(Capability).Assembly;

    private static IEnumerable<(string Name, string Sql)> SqlServerScripts()
    {
        foreach (var resource in SchemaAsm.GetManifestResourceNames()
                     .Where(n => n.Contains(".SqlServer.", StringComparison.Ordinal))
                     .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = SchemaAsm.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            yield return (resource, reader.ReadToEnd());
        }
    }

    // The word inside a type's name (dbo.IdentityCode) read as the option dropped the column and its values, #924.
    [Test]
    public void AColumnOption_IsReadFromADeclaredTypeInOnePlace()
    {
        var elsewhere = SqlServerScripts()
            .Where(s => !s.Name.EndsWith("fn_DeclaredColumnOptions.sql", StringComparison.Ordinal))
            .SelectMany(s => Regex.Matches(WithoutLineComments(s.Sql), @"(?:LIKE\s+N?'%[^']*|(?:CHARINDEX|PATINDEX)\(N?'[^']*)(?:IDENTITY|ROWGUIDCOL|NOT FOR REPLICATION)[^']*'[^\r\n]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                // Where a type's name ends, looked for with the space before the option.
                .Where(m => !m.Value.StartsWith("CHARINDEX(' ", StringComparison.Ordinal))
                .Select(m => $"{s.Name}: {m.Value[..Math.Min(80, m.Length)]}"))
            .ToList();

        Assert.That(elsewhere, Is.Empty, "read a declared column option through SchemaSmith.fn_DeclaredColumnOptions");
    }

    /// <summary>
    /// Strip line comments before scanning. These scripts explain themselves in prose, and several of
    /// them discuss the NOLOCK removal by name — a comment saying "no longer read WITH (NOLOCK)" must not
    /// be read as a catalog read that carries the hint. A '--' inside a string literal ('PreventDrop is active --
    /// skipping') is text, and an apostrophe inside a comment opens no literal, so the scan tracks quotes: a plain
    /// regex cuts such a literal short and every later quote in the file is read inside out. Block comments become a space.
    /// </summary>
    private static string WithoutLineComments(string sql)
    {
        var text = new StringBuilder(sql.Length);
        var quoted = false;
        for (var i = 0; i < sql.Length; i++)
        {
            if (quoted)
            {
                text.Append(sql[i]);
                quoted = sql[i] != '\'';
            }
            else if (sql[i] == '\'')
            {
                text.Append(sql[i]);
                quoted = true;
            }
            else if (string.CompareOrdinal(sql, i, "--", 0, 2) == 0)
            {
                var end = sql.IndexOf('\n', i);
                i = (end < 0 ? sql.Length : end) - 1;
            }
            else if (string.CompareOrdinal(sql, i, "/*", 0, 2) == 0)
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 1;
                text.Append(' ');
            }
            else text.Append(sql[i]);
        }
        return text.ToString();
    }

    /// <summary>
    /// The body of each <c>CREATE TABLE #X (...)</c>, so a scan can look at columns that are actually
    /// STORED rather than at every place the same identifier name is spelled.
    /// </summary>
    private static IEnumerable<string> CreateTableBlocks(string sql)
    {
        foreach (Match start in Regex.Matches(sql, @"CREATE\s+TABLE\s+#\w+\s*\(", RegexOptions.IgnoreCase))
        {
            var depth = 0;
            for (var i = start.Index + start.Length - 1; i < sql.Length; i++)
            {
                if (sql[i] == '(') depth++;
                else if (sql[i] == ')' && --depth == 0)
                {
                    yield return sql[(start.Index)..(i + 1)];
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Every character column of a temp table names its collation. Without one it takes tempdb's, which is the
    /// server's, and the first comparison with a column of a database in another collation fails to compile:
    /// "Cannot resolve the collation conflict". That is every deploy to such a database, from the first table on --
    /// and nothing a deploy into a database in the server's own collation can show. Table variables and
    /// SELECT ... INTO take the database's collation, so only CREATE TABLE # is checked. SchemaQuench declares one
    /// temp table in C#, which is scanned with the scripts.
    /// </summary>
    [Test]
    public void EveryTempTableCharacterColumn_NamesItsCollation()
    {
        var sources = SqlServerScripts().ToList();
        var databaseQuench = Path.Join(RepoSources.Root, "SchemaQuench", "DatabaseQuench.cs");
        Assert.That(File.Exists(databaseQuench), "expected to scan DatabaseQuench.cs; if it moved, move this with it");
        sources.Add(("DatabaseQuench.cs", File.ReadAllText(databaseQuench)));

        var offenders = new List<string>();
        var columnsChecked = 0;
        foreach (var (name, sql) in sources)
        foreach (var block in CreateTableBlocks(WithoutLineComments(sql)))
        {
            var table = Regex.Match(block, @"#\w+").Value;
            var body = block[(block.IndexOf('(') + 1)..^1];
            var characterColumns = TopLevelItems(body)
                .Select(c => Regex.Replace(c, @"\s+", " ").Trim())
                .Where(c => Regex.IsMatch(c, @"^(?:\[[^\]]+\]|\w+) (?:N?VARCHAR|N?CHAR|SYSNAME|N?TEXT)\b", RegexOptions.IgnoreCase));
            foreach (var column in characterColumns)
            {
                columnsChecked++;
                if (!Regex.IsMatch(column, @"\bCOLLATE\b", RegexOptions.IgnoreCase))
                    offenders.Add($"{name}: {table} {column}");
            }
        }

        Assert.That(columnsChecked, Is.GreaterThan(40), "too few temp table character columns found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A temp table character column has no COLLATE, so it takes tempdb's collation and any deploy to a "
            + "database in another collation fails comparing with it. Add COLLATE DATABASE_DEFAULT:\n  "
            + string.Join("\n  ", offenders));
    }

    private static IEnumerable<string> TopLevelItems(string list)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth--;
            else if (list[i] == ',' && depth == 0)
            {
                yield return list[start..i];
                start = i + 1;
            }
        }
        yield return list[start..];
    }

    /// <summary>
    /// The scripts an old server is given (the XML kindle list) use nothing it lacks, in their own statements or in the ones
    /// they build: THROW, IIF and CONCAT are SQL Server 2012's, STRING_AGG 2017's, and before 2016 a COLLATE around an
    /// expression that already names another collation is refused (Msg 445). No CI server is that old, so each of these
    /// once passed every check here and failed every deploy there.
    /// </summary>
    [Test]
    public void TheScriptsAnOldServerIsGiven_UseNothingNewerThanSqlServer2008R2()
    {
        var offenders = new List<string>();
        var scripts = ForgeKindler.GetKindlingScripts(Platform.SqlServer, IngestEncoding.Xml);
        foreach (var script in scripts)
        {
            var text = WithoutLineComments(ForgeKindler.ResolveKindleScript(script.FileName, Platform.SqlServer, script.ReplaceParseJson, script.ReplaceTableDef, IngestEncoding.Xml));
            foreach (Match newer in Regex.Matches(text, @"\b(?:THROW(?=\s*(?:;|\d|@|END\b))|(?:IIF|CONCAT|CONCAT_WS|STRING_AGG|TRY_CONVERT|TRY_CAST|FORMAT|TRIM)\s*\()"))
                offenders.Add($"{script.FileName}: {Around(text, newer.Index)}");
            foreach (var at in CollateOverAnotherCollation(text))
                offenders.Add($"{script.FileName}: {Around(text, at)}");
        }

        Assert.That(scripts, Has.Length.GreaterThan(40), "too few scripts; the list is not the one an old server is given");
        Assert.That(offenders, Is.Empty, "SQL Server 2008 R2 to 2014 refuse these:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// A list split with fn_SplitList and joined again with STRING_AGG keeps its order only when the STRING_AGG says
    /// WITHIN GROUP: without it SQL Server joins the items in whatever order the plan reads them. A key list joined out of
    /// order builds the index, foreign key or statistic over the same columns in another order, at exit 0; it was seen
    /// building a clustered key declared [V],[W] as (W,V). The FOR XML PATH form needs its ORDER BY for the same reason.
    /// </summary>
    [Test]
    public void EveryListSplitAndJoinedAgain_KeepsAStatedOrder()
    {
        var offenders = new List<string>();
        var joins = 0;
        foreach (var (name, sql) in SqlServerScripts())
        {
            var text = WithoutLineComments(sql);
            foreach (var at in UnorderedJoinsOfASplitList(text, ref joins))
                offenders.Add($"{name}: {Around(text, at)}");
        }

        Assert.That(joins, Is.GreaterThan(15), "too few split lists joined again were found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A list split with fn_SplitList is joined again with no stated order, so its items can come back in any order. "
            + "Add WITHIN GROUP (ORDER BY [Ordinal]) to the STRING_AGG, or ORDER BY [Ordinal] to the FOR XML PATH:\n  "
            + string.Join("\n  ", offenders));
    }

    [TestCase("(SELECT STRING_AGG([value], ',') FROM SchemaSmith.fn_SplitList(@x, ','))", 1)]
    [TestCase("(SELECT STRING_AGG([value], ',') WITHIN GROUP (ORDER BY [Ordinal]) FROM SchemaSmith.fn_SplitList(@x, ','))", 0)]
    [TestCase("STUFF((SELECT ',' + [value] FROM SchemaSmith.fn_SplitList(@x, ',') FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')", 1)]
    [TestCase("STUFF((SELECT ',' + [value] FROM SchemaSmith.fn_SplitList(@x, ',') ORDER BY [Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')", 0)]
    [TestCase("(SELECT STRING_AGG(name, ',') FROM sys.columns), (SELECT COUNT(*) FROM SchemaSmith.fn_SplitList(@x, ','))", 0)]
    [TestCase("SELECT @s = STRING_AGG('DELETE FROM #T', ';') FROM #Rows\nSELECT x = (SELECT COUNT(*) FROM SchemaSmith.fn_SplitList(@x, ','))", 0)]
    public void AnUnorderedJoinOfASplitList_IsFoundByTheScan(string sql, int expected)
    {
        var joins = 0;
        Assert.That(UnorderedJoinsOfASplitList(sql, ref joins).Count, Is.EqualTo(expected));
    }

    // Each STRING_AGG, and each FOR XML PATH subquery, whose own FROM is fn_SplitList and which states no order.
    private static List<int> UnorderedJoinsOfASplitList(string text, ref int joins)
    {
        var found = new List<int>();
        foreach (Match agg in Regex.Matches(text, @"\bSTRING_AGG\s*\(", RegexOptions.IgnoreCase))
        {
            var rest = AggregateQueryRest(text, Closing(text, agg.Index + agg.Length - 1) + 1);
            if (!rest.ReadsASplit) continue;
            joins++;
            if (!Regex.IsMatch(rest.Text, @"^\s*WITHIN\s+GROUP\b", RegexOptions.IgnoreCase)) found.Add(agg.Index);
        }
        foreach (Match xml in Regex.Matches(text, @"\bFOR\s+XML\s+PATH\b", RegexOptions.IgnoreCase))
        {
            var open = Opening(text, xml.Index);
            if (open < 0) continue;
            var query = text[open..xml.Index];
            var from = Regex.Match(query, @"\bFROM\s+SchemaSmith\.fn_SplitList\b", RegexOptions.IgnoreCase);
            // Only a query whose own FROM is the split (not one that merely mentions it in a nested subquery).
            if (!from.Success || query[..from.Index].Count(c => c == '(') != query[..from.Index].Count(c => c == ')') + 1) continue;
            joins++;
            if (!Regex.IsMatch(query[from.Index..], @"\bORDER\s+BY\b", RegexOptions.IgnoreCase)) found.Add(xml.Index);
        }
        return found;
    }

    private static int Closing(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return text.Length - 1;
    }

    private static int Opening(string text, int at)
    {
        var depth = 0;
        for (var i = at - 1; i >= 0; i--)
        {
            if (text[i] == ')') depth++;
            else if (text[i] == '(' && depth-- == 0) return i;
        }
        return -1;
    }

    // The text after an aggregate's closing parenthesis, and whether the aggregate's own query reads fn_SplitList: its
    // first FROM at the aggregate's own depth (a FROM inside a nested subquery or a string is not its own).
    private static (string Text, bool ReadsASplit) AggregateQueryRest(string text, int from)
    {
        var depth = 0;
        var quoted = false;
        for (var i = from; i < text.Length; i++)
        {
            if (quoted) { quoted = text[i] != '\''; continue; }
            if (text[i] == '\'') quoted = true;
            else if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth < 0) return (text[from..i], false);
            else if (depth == 0 && Regex.IsMatch(text[i..Math.Min(text.Length, i + 5)], @"^FROM\b", RegexOptions.IgnoreCase)
                     && (i == 0 || !char.IsLetterOrDigit(text[i - 1]) && text[i - 1] != '_'))
                return (text[from..i], Regex.IsMatch(text[i..], @"^FROM\s+SchemaSmith\.fn_SplitList\b", RegexOptions.IgnoreCase));
        }
        return (text[from..], false);
    }

    [TestCase("UPPER(x COLLATE Latin1_General_BIN2) COLLATE DATABASE_DEFAULT", 1)]
    [TestCase("ISNULL(UPPER(RTRIM(x) COLLATE Latin1_General_BIN2), '') COLLATE DATABASE_DEFAULT", 1)]
    [TestCase("UPPER((UPPER(x COLLATE Latin1_General_BIN2) + y) COLLATE Latin1_General_BIN2)", 0)]
    [TestCase("(a + QUOTENAME(b COLLATE DATABASE_DEFAULT)) COLLATE DATABASE_DEFAULT", 0)]
    [TestCase("CASE UPPER(x COLLATE Latin1_General_BIN2) WHEN 'A' THEN 1 END", 0)]
    public void ACollateOverAnotherCollation_IsFoundByTheScan(string sql, int expected) =>
        Assert.That(CollateOverAnotherCollation(sql).Count(), Is.EqualTo(expected));

    // Where a parenthesised expression naming one collation is given a different one. A collation reached through a derived
    // column is out of its sight; scripts/run-genuine-sweep.sh runs the statements on the old servers themselves.
    private static IEnumerable<int> CollateOverAnotherCollation(string text)
    {
        foreach (Match outer in Regex.Matches(text, @"\)\s*COLLATE\s+(\w+)"))
        {
            var depth = 0;
            var open = outer.Index;
            for (; open >= 0; open--)
            {
                if (text[open] == ')') depth++;
                else if (text[open] == '(' && --depth == 0) break;
            }
            if (open >= 0 && Regex.Matches(text[open..outer.Index], @"COLLATE\s+(\w+)").Any(inner => inner.Groups[1].Value != outer.Groups[1].Value))
                yield return outer.Index;
        }
    }

    private static string Around(string text, int at) =>
        Regex.Replace(text[Math.Max(0, at - 60)..Math.Min(text.Length, at + 60)], @"\s+", " ");

    /// <summary>
    /// SELECT ... INTO gives each column the collation of the expression it selects, so a value the deploy upper-cases
    /// under Latin1_General_BIN2 makes a binary column. That column then meets the database's own columns as two
    /// implicit collations, and the comparison, concatenation or CASE fails: "Cannot resolve collation conflict" on
    /// every deploy that reaches the statement, whatever the database's collation. A derived table, APPLY, CTE or UNION
    /// branch passes the explicit collation through to the column it feeds, so every SELECT list in the statement, from
    /// its first CTE to its last UNION branch, is checked, and so is every INTO target that is not a declared table
    /// (INSERT, MERGE and OUTPUT store into declared columns, which convert). A binary fold in those lists is either
    /// only compared (with a literal, in CASE ... WHEN, IN, LIKE, or handed to a function that returns a number) or
    /// given back the database's collation with COLLATE DATABASE_DEFAULT. Dynamic SQL is not scanned.
    /// </summary>
    [Test]
    public void EverySelectIntoCharacterColumn_KeepsTheDatabaseCollation()
    {
        var offenders = new List<string>();
        var unresolved = new List<string>();
        var statements = 0;
        var foldsChecked = 0;
        foreach (var (name, sql) in SqlServerScripts())
        {
            var text = WithoutLineComments(sql);
            var quotedAt = QuotedPositions(text);
            var seen = new HashSet<int>();
            foreach (Match into in Regex.Matches(text, @"\bINTO\s+(?!@)", RegexOptions.IgnoreCase))
            {
                if (quotedAt[into.Index] || Regex.IsMatch(text[Math.Max(0, into.Index - 12)..into.Index], @"\b(?:INSERT|MERGE)\s+$", RegexOptions.IgnoreCase))
                    continue;
                var select = OwningSelect(text, quotedAt, into.Index);
                if (select == OutputClause) continue;
                if (select < 0)
                {
                    unresolved.Add($"{name}: {Regex.Replace(text[into.Index..Math.Min(text.Length, into.Index + 60)], @"\s+", " ")}");
                    continue;
                }
                statements++;
                var start = CteStart(text, quotedAt, select);
                var lists = SelectLists(text, quotedAt, start, StatementEnd(text, quotedAt, into.Index)).ToList();
                // The INTO's own list and its UNION branches are stored; a CTE or derived table list reaches the table
                // only through a name one of those selects.
                var stored = lists.Where(l => ParenthesisDepth(text, quotedAt, start, l.At) == 0).Select(l => l.List).ToList();
                foreach (var (listAt, list) in lists)
                foreach (var (itemAt, item) in TopLevelItemsOutsideLiterals(list))
                foreach (Match fold in Regex.Matches(item, @"COLLATE\s+Latin1_General_BIN2\b", RegexOptions.IgnoreCase))
                {
                    if (!seen.Add(listAt + itemAt + fold.Index)) continue;
                    foldsChecked++;
                    if (!stored.Contains(list) && !SelectedByName(item, stored)) continue;
                    if (!StaysBinaryOnlyInAComparison(item, fold.Index + fold.Length))
                        offenders.Add($"{name}: {Regex.Replace(item, @"\s+", " ").Trim()}");
                }
            }
        }

        Assert.That(unresolved, Is.Empty, "an INTO whose SELECT the scan could not find, so its columns went unchecked:\n  " + string.Join("\n  ", unresolved));
        Assert.That(statements, Is.GreaterThan(130), "too few SELECT ... INTO statements found; the scan is broken");
        Assert.That(foldsChecked, Is.GreaterThan(75), "too few binary folds found in SELECT ... INTO statements; the scan is broken");
        Assert.That(offenders.Distinct(), Is.Empty,
            "A SELECT ... INTO column takes Latin1_General_BIN2 from the value it stores, and fails against the "
            + "database's columns. End the fold with COLLATE DATABASE_DEFAULT:\n  " + string.Join("\n  ", offenders.Distinct()));
    }

    private const int OutputClause = -2;

    private static int ParenthesisDepth(string sql, bool[] quotedAt, int from, int to)
    {
        var depth = 0;
        for (var i = from; i < to; i++)
            if (!quotedAt[i]) depth += sql[i] == '(' ? 1 : sql[i] == ')' ? -1 : 0;
        return depth;
    }

    // Whether a stored list selects this item's column, by name or with a *. An item with no name it can be selected
    // by counts as selected.
    private static bool SelectedByName(string item, List<string> stored)
    {
        var named = Regex.Match(item, @"^\s*(?:\[(?<n>[^\]]+)\]|(?<n>\w+))\s*=(?!=)");
        if (!named.Success) named = Regex.Match(item, @"(?:\bAS\s+|^\s*(?:\w+\.)?)(?:\[(?<n>[^\]]+)\]|(?<n>\w+))\s*$", RegexOptions.IgnoreCase);
        if (!named.Success) return true;
        var name = Regex.Escape(named.Groups["n"].Value);
        return stored.Any(list => Regex.IsMatch(list, $@"\*|\[{name}\]|(?<![\w\[@#]){name}(?![\w\]])", RegexOptions.IgnoreCase));
    }

    // The SELECT that owns the INTO at position, walking back over its select list; OutputClause for OUTPUT ... INTO,
    // -1 when no SELECT is found.
    private static int OwningSelect(string sql, bool[] quotedAt, int position)
    {
        var depth = 0;
        for (var i = position - 1; i >= 0; i--)
        {
            if (quotedAt[i]) continue;
            if (sql[i] == ')') depth++;
            else if (sql[i] == '(' && depth-- == 0) return -1;
            else if (depth == 0 && WordAt(sql, quotedAt, i) is { } word)
            {
                if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)) return i;
                if (word.Equals("OUTPUT", StringComparison.OrdinalIgnoreCase)) return OutputClause;
            }
        }
        return -1;
    }

    // Where a statement starts when its SELECT follows one or more CTEs: the WITH; otherwise the SELECT itself.
    private static int CteStart(string sql, bool[] quotedAt, int select)
    {
        var p = select - 1;
        while (p >= 0 && char.IsWhiteSpace(sql[p])) p--;
        while (p >= 0 && sql[p] == ')' && !quotedAt[p])
        {
            var open = EnclosingParenthesis(sql, p);
            if (open < 0) break;
            var head = Regex.Match(sql[..open], @"(?:\bWITH|,)\s*(?:\[[^\]]+\]|\w+)\s*(?:\([^()]*\))?\s*AS\s*$", RegexOptions.IgnoreCase);
            if (!head.Success) break;
            if (sql[head.Index] != ',') return head.Index;
            p = head.Index - 1;
            while (p >= 0 && char.IsWhiteSpace(sql[p])) p--;
        }
        return select;
    }

    private static readonly HashSet<string> StatementWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "IF", "ELSE", "WHILE", "BEGIN", "END", "SET", "DECLARE", "EXEC",
        "EXECUTE", "RAISERROR", "THROW", "PRINT", "RETURN", "CREATE", "DROP", "ALTER", "TRUNCATE", "COMMIT", "ROLLBACK",
        "BREAK", "CONTINUE", "GOTO", "WITH",
    };

    // The end of the statement holding the INTO at position: a ';', a parenthesis it did not open, or the next statement's
    // first word at its own depth. A SELECT after UNION, EXCEPT or INTERSECT, END closing a CASE and WITH opening a table
    // hint belong to the statement.
    private static int StatementEnd(string sql, bool[] quotedAt, int position)
    {
        var depth = 0;
        var cases = 0;
        string previous = null;
        for (var i = position; i < sql.Length; i++)
        {
            if (quotedAt[i]) continue;
            if (sql[i] == '(') depth++;
            else if (sql[i] == ')' && --depth < 0) return i;
            else if (sql[i] == ';' && depth == 0) return i;
            else if (WordAt(sql, quotedAt, i) is { } word)
            {
                if (depth == 0)
                {
                    if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase)) cases++;
                    else if (word.Equals("END", StringComparison.OrdinalIgnoreCase) && cases > 0) cases--;
                    else if (cases > 0) { }
                    else if (word.Equals("WITH", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(sql[(i + 4)..], @"^\s*\(")) { }
                    else if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) && previous is not null
                             && Regex.IsMatch(previous, "^(?:UNION|ALL|EXCEPT|INTERSECT)$", RegexOptions.IgnoreCase)) { }
                    else if (StatementWords.Contains(word)) return i;
                }
                previous = word;
                i += word.Length - 1;
            }
        }
        return sql.Length;
    }

    private static readonly Regex ListEndWord = new("^(?:FROM|INTO|WHERE|UNION|EXCEPT|INTERSECT|GROUP|ORDER|HAVING|FOR|OPTION)$", RegexOptions.IgnoreCase);

    // The select list of every SELECT in [start, end), nested ones included, with where each list starts.
    private static IEnumerable<(int At, string List)> SelectLists(string sql, bool[] quotedAt, int start, int end)
    {
        for (var s = start; s < end; s++)
        {
            if (WordAt(sql, quotedAt, s) is not { } word) continue;
            if (!word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)) { s += word.Length - 1; continue; }
            var from = s + word.Length;
            var depth = 0;
            var i = from;
            for (; i < end; i++)
            {
                if (quotedAt[i]) continue;
                if (sql[i] == '(') depth++;
                else if (sql[i] == ')' && --depth < 0) break;
                else if (depth == 0 && WordAt(sql, quotedAt, i) is { } next)
                {
                    if (ListEndWord.IsMatch(next)) break;
                    i += next.Length - 1;
                }
            }
            yield return (from, sql[from..i]);
            s += word.Length - 1;
        }
    }

    // The word starting at position, outside literals; null when position is not the start of one.
    private static string WordAt(string sql, bool[] quotedAt, int position)
    {
        if (quotedAt[position] || !char.IsLetter(sql[position])) return null;
        if (position > 0 && (char.IsLetterOrDigit(sql[position - 1]) || sql[position - 1] is '_' or '@' or '#' or '.' or '[')) return null;
        var end = position;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
        return sql[position..end];
    }

    // Comparisons and CASE ... WHEN are where a binary fold belongs; anything else carries it into the column.
    private static bool StaysBinaryOnlyInAComparison(string item, int afterCollate)
    {
        if (InsideACaseCondition(item, afterCollate)) return true;
        var rest = item[afterCollate..];
        var before = item[..afterCollate];
        // COLLATE written inside UPPER(...)/LOWER(...) applies to the call's result too: step past the closing parenthesis.
        var call = Regex.Match(rest, @"^\s*\)");
        var open = call.Success ? EnclosingParenthesis(item, afterCollate) : -1;
        if (open > 0 && Regex.IsMatch(item[..open], @"\b(?:UPPER|LOWER)\s*$", RegexOptions.IgnoreCase))
        {
            before = Regex.Replace(item[..open], @"\b(?:UPPER|LOWER)\s*$", "", RegexOptions.IgnoreCase);
            rest = rest[call.Length..];
        }
        const string literal = @"N?'(?:[^']|'')*'";
        // Handed straight to a function that returns a number (TYPE_ID(LOWER(...)), CHARINDEX('X', UPPER(...))).
        var argumentEnd = item.Length - rest.Length;
        var argumentOf = Regex.IsMatch(rest, @"^\s*[,)]") ? EnclosingParenthesis(item, argumentEnd) : -1;
        if (argumentOf > 0 && Regex.IsMatch(item[..argumentOf], @"\b(?:TYPE_ID|CHARINDEX|PATINDEX|LEN|DATALENGTH|OBJECT_ID|SCHEMA_ID)\s*$", RegexOptions.IgnoreCase))
            return true;
        return Regex.IsMatch(rest, @"^\s*COLLATE\s+DATABASE_DEFAULT\b", RegexOptions.IgnoreCase)
               || Regex.IsMatch(rest, $@"^\s*(?:=|<>|!=)\s*{literal}", RegexOptions.IgnoreCase)
               || Regex.IsMatch(rest, $@"^\s*(?:NOT\s+)?IN\s*\(\s*{literal}(?:\s*,\s*{literal})*\s*\)", RegexOptions.IgnoreCase)
               || Regex.IsMatch(rest, $@"^\s*(?:NOT\s+)?LIKE\s+{literal}", RegexOptions.IgnoreCase)
               || (Regex.IsMatch(before, @"\bCASE\s*$", RegexOptions.IgnoreCase) && Regex.IsMatch(rest, $@"^\s*WHEN\s+{literal}", RegexOptions.IgnoreCase));
    }

    // Between WHEN and THEN the fold is a condition (or a value CASE compares with), never what CASE returns; a CASE that
    // returns the fold inside another CASE's condition is compared all the same. Walking back from the fold, at its own
    // nesting or an enclosing one, past whole CASE ... END expressions, the first WHEN outside a THEN or ELSE says so.
    private static bool InsideACaseCondition(string item, int position)
    {
        var quotedAt = QuotedPositions(item);
        var depth = 0;
        var outermost = 0;
        var wholeCases = 0;
        var inResult = false;
        for (var i = position - 1; i >= 0; i--)
        {
            if (quotedAt[i]) continue;
            if (item[i] == ')') depth++;
            else if (item[i] == '(') outermost = Math.Min(outermost, --depth);
            else if (depth == outermost && WordAt(item, quotedAt, i) is { } word)
            {
                switch (word.ToUpperInvariant())
                {
                    case "END": wholeCases++; break;
                    case "CASE" when wholeCases > 0: wholeCases--; break;
                    case "CASE": inResult = false; break;
                    case "THEN" or "ELSE" when wholeCases == 0: inResult = true; break;
                    case "WHEN" when wholeCases == 0 && !inResult: return true;
                }
            }
        }
        return false;
    }

    // The '(' that encloses position, skipping parentheses inside string literals; -1 when there is none.
    private static int EnclosingParenthesis(string text, int position)
    {
        var depth = 0;
        var quoted = text[..position].Count(c => c == '\'') % 2 == 1;
        for (var i = position - 1; i >= 0; i--)
        {
            if (text[i] == '\'') quoted = !quoted;
            else if (!quoted && text[i] == ')') depth++;
            else if (!quoted && text[i] == '(' && depth-- == 0) return i;
        }
        return -1;
    }

    // True at every character inside a '...' literal, the quotes included; a doubled '' stays inside.
    private static bool[] QuotedPositions(string sql)
    {
        var quoted = new bool[sql.Length];
        var inside = false;
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] == '\'') { quoted[i] = true; inside = !inside; continue; }
            quoted[i] = inside;
        }
        return quoted;
    }

    private static IEnumerable<(int At, string Item)> TopLevelItemsOutsideLiterals(string list)
    {
        var quotedAt = QuotedPositions(list);
        var depth = 0;
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (quotedAt[i]) continue;
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth--;
            else if (list[i] == ',' && depth == 0)
            {
                yield return (start, list[start..i]);
                start = i + 1;
            }
        }
        yield return (start, list[start..]);
    }

    /// <summary>
    /// The C# sources that BUILD SQL Server catalog queries as string literals. The sibling guard below
    /// scans these because the resource-based one structurally cannot: it enumerates manifest resources
    /// filtered to <c>.EndsWith(".sql")</c>, and a query assembled in C# is neither. v2.7.0 dropped the
    /// NOLOCK hint from every <c>.sql</c> script and stated the property as a fact, while 33 catalog
    /// reads in these three files kept it and the green guard said nothing.
    /// </summary>
    private static IEnumerable<(string Name, string Source)> CatalogBuildingCSharpSources()
    {
        // Walk up from the test binary to the repo root, then take the three product files by path.
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Join(dir.FullName, "SchemaSmith.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "could not locate the repository root from the test directory");

        foreach (var rel in new[]
                 {
                     Path.Join("Schema", "Utility", "MergeScriptHelper.cs"),
                     Path.Join("DataTongs", "DataTongs.cs"),
                     Path.Join("SchemaTongs", "SchemaTongs.cs"),
                 })
        {
            var full = Path.Join(dir!.FullName, rel);
            Assert.That(File.Exists(full), $"expected to scan '{rel}' but it is not there -- if it moved, "
                                           + "move this list with it rather than letting the guard go quiet");
            yield return (rel, File.ReadAllText(full));
        }
    }

    /// <summary>
    /// Every hand-declared <c>[SchemaProperty(Pattern = …)]</c> must reach the generated schema anchored.
    /// A JSON Schema pattern is a PARTIAL match, so an unanchored alternation is wrong in the permissive
    /// direction for every consumer that lacks SchemaSmith's own loader — Ajv in CI, and every editor the
    /// <c>$schema</c> feature was just built to serve. 21 of 25 declarations shipped unanchored; the
    /// generator now anchors centrally and this holds it there.
    /// </summary>
    [Test]
    public void EveryDeclaredSchemaPropertyPattern_ReachesTheSchemaAnchored()
    {
        var offenders = new List<string>();
        var checked_ = 0;
        foreach (var type in SchemaAsm.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false }))
        {
            foreach (var prop in type.GetProperties())
            {
                var attr = prop.GetCustomAttribute<Schema.Domain.SchemaPropertyAttribute>();
                if (attr == null || string.IsNullOrEmpty(attr.Pattern)) continue;
                checked_++;

                var emitted = Schema.Utility.SchemaGenerator.DeclaredPatternForTest(
                    attr.Pattern, attr.PatternIgnoreCase);
                if (!emitted.StartsWith('^') || !emitted.EndsWith('$'))
                    offenders.Add($"{type.Name}.{prop.Name}: {emitted}");
            }
        }

        Assert.That(checked_, Is.GreaterThan(15), "no declared patterns were found, so this proves nothing");
        Assert.That(offenders, Is.Empty,
            "A declared pattern reaches the generated schema unanchored. JSON Schema patterns are partial "
            + "matches, so 'NEVER|ALWAYS' accepts 'XNEVERY' and 'Y|N' accepts any string containing a Y or "
            + "an N -- permissive exactly where the schema is the only check a third-party editor has. "
            + "Offenders:\n  " + string.Join("\n  ", offenders));
    }

    [Test]
    public void CaseInsensitivelyReadProperties_EmitAPatternThatAcceptsTheCasingsTheProductDoes()
    {
        // The two whose product-side reads were actually measured. MergeType compares OrdinalIgnoreCase
        // and RebuildPolicy.Mode upper-cases first, so both deploy from lower case while a case-sensitive
        // pattern failed --Validate on them: the linter contradicting the product.
        var mergeType = Schema.Utility.SchemaGenerator.DeclaredPatternForTest(
            "Insert|Insert/Update|Insert/Update/Delete", true);
        var mode = Schema.Utility.SchemaGenerator.DeclaredPatternForTest("NEVER|ALWAYS|THRESHOLD", true);

        Assert.Multiple(() =>
        {
            Assert.That(Regex.IsMatch("insert/update", mergeType), Is.True, "the product accepts it, so must the schema");
            Assert.That(Regex.IsMatch("Insert/Update", mergeType), Is.True);
            Assert.That(Regex.IsMatch("XInsertY", mergeType), Is.False, "and it must still be anchored");
            Assert.That(Regex.IsMatch("never", mode), Is.True, "the product upper-cases before comparing");
            Assert.That(Regex.IsMatch("XNEVERY", mode), Is.False);
        });
    }

    // Each of these is read in any case by the deploy (traced per property, the drift comparison included; the four
    // SQL Server ones upper-case or canonicalise at ingest), so --Validate must accept every value in lower case too.
    [TestCase(typeof(Schema.Delivery.DataDelivery), "ContentEncoding")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlColumn), "Generated")]
    [TestCase(typeof(Schema.Domain.MariaDb.MariaDbColumn), "GeneratedAlways")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlIndex), "IndexType")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlPartitioning), "Method")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlSubpartitioning), "Method")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlTable), "Encryption")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlEvent), "ScheduleType")]
    [TestCase(typeof(Schema.Domain.MySQL.MySqlEvent), "Status")]
    [TestCase(typeof(Schema.Domain.SqlServer.EdgeConstraint), "DeleteAction")]
    [TestCase(typeof(Schema.Domain.SqlServer.SqlServerTable), "Durability")]
    [TestCase(typeof(Schema.Domain.SqlServer.SqlServerTable), "GraphType")]
    [TestCase(typeof(Schema.Domain.SqlServer.SqlServerTable), "Ledger")]
    [TestCase(typeof(Schema.Domain.SqlServer.SqlServerColumn), "GeneratedAlways")]
    [TestCase(typeof(Schema.Domain.SqlServer.SqlServerColumn), "EncryptionType")]
    [TestCase(typeof(Schema.Domain.SqlServer.SpatialIndex), "Tessellation")]
    [TestCase(typeof(Schema.Domain.SqlServer.SpatialGrids), "Level1")]
    [TestCase(typeof(Schema.Domain.SqlServer.SpatialGrids), "Level4")]
    [TestCase(typeof(Schema.Domain.SqlServer.XmlIndex), "SecondaryIndexType")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlTable), "ReplicaIdentity")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlSequence), "DataType")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlPartitioning), "Method")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlForeignKey), "MatchType")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlPolicy), "Permissive")]
    [TestCase(typeof(Schema.Domain.PostgreSQL.PostgreSqlPolicy), "Command")]
    public void APropertyTheDeployReadsInAnyCase_AcceptsEveryValueInLowerAndUpperCase(Type type, string property)
    {
        if (type.GetProperty(property)?.GetCustomAttribute<Schema.Domain.SchemaPropertyAttribute>() is not { Pattern.Length: > 0 } attr)
        {
            Assert.Fail($"{type.Name}.{property} has no declared pattern");
            return;
        }
        var emitted = Schema.Utility.SchemaGenerator.DeclaredPatternForTest(attr.Pattern, attr.PatternIgnoreCase);

        Assert.Multiple(() =>
        {
            foreach (var value in attr.Pattern.Split('|'))
            {
                Assert.That(Regex.IsMatch(value.ToLowerInvariant(), emitted), Is.True, $"'{value.ToLowerInvariant()}' against {emitted}");
                Assert.That(Regex.IsMatch(value.ToUpperInvariant(), emitted), Is.True, $"'{value.ToUpperInvariant()}' against {emitted}");
            }
            Assert.That(Regex.IsMatch("X" + attr.Pattern.Split('|')[0], emitted), Is.False, "still anchored");
        });
    }

    /// <summary>
    /// No member carries back-to-back <c>&lt;summary&gt;</c> blocks.
    /// <para>
    /// A doc comment separated from its member by an inserted member is silently adopted by the new one,
    /// so that member ends up with two summaries — the first describing something else — and the original
    /// with none. It compiles, it never throws, and the only symptom is a reader being told the wrong
    /// thing. Twelve sites existed when this was written: eleven from methods reordered away from their
    /// docs, and one from a fix that inserted three helpers anchored on a signature, which put them
    /// between that signature and its own comment.
    /// </para>
    /// <para>
    /// The guard is the deliverable, not the twelve edits: this catches the mistake at the moment it is
    /// made rather than at a downstream consumer's re-pack, which is how the twelfth was actually found.
    /// </para>
    /// </summary>
    [Test]
    // WHAT THIS GUARD DOES NOT CATCH, stated so nobody reads a green run as "doc comments are attributed
    // correctly". It sees only the DOUBLED shape: two summary blocks with nothing between them. The
    // accident that prompted it was the OTHER shape -- a member inserted between an existing summary and
    // the member it belonged to, leaving ONE summary sitting above the wrong member. There is exactly one
    // summary there, so nothing here can see it; deciding a summary describes the member below it is a
    // reading, not a pattern match. The doubled shape is the half that IS mechanical, and it is the half
    // that shows up when the insertion lands just after a doc comment instead of just before one.
    public void NoMemberCarriesBackToBackSummaryBlocks()
    {
        Assert.That(RepoSources.Root, Is.Not.Null, "could not locate the repository root");

        var offenders = new List<string>();
        var scanned = 0;
        foreach (var cs in RepoSources.CSharpFiles(includeTestProjects: true))
        {
            scanned++;
            var lines = File.ReadAllLines(cs);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("</summary>", StringComparison.Ordinal)) continue;
                var j = i + 1;
                while (j < lines.Length && lines[j].Trim().Length == 0) j++;
                if (j < lines.Length && lines[j].Contains("<summary>", StringComparison.Ordinal))
                    // The path relative to the repository root, not the bare file name: several projects
                    // carry same-named files (two Statistic.cs, two SqlServerTable-adjacent partials), so
                    // a bare name leaves the reader grepping for which one.
                    offenders.Add($"{Path.GetRelativePath(RepoSources.Root, cs)}:{i + 1}");
            }
        }

        Assert.That(scanned, Is.GreaterThan(100), "almost no sources were scanned, so this proves nothing");
        Assert.That(offenders, Is.Empty,
            "A member carries two <summary> blocks, so the first one describes a different member and that "
            + "member has none. This does not throw and does not fail a build -- the only symptom is a "
            + "reader being told the wrong thing about the code in front of them. Offenders:\n  "
            + string.Join("\n  ", offenders));
    }

    [Test]
    public void PaddingToleranceFollowsTheProduct_PerProperty_NotBlanket()
    {
        // Anchoring the patterns created one fresh instance of the defect it closed: RebuildPolicy.Mode is
        // read as (… ?? "NEVER").Trim().ToUpperInvariant(), so " NEVER " DEPLOYS, and an anchored pattern
        // rejected it. MergeType is read with a bare Equals(…, OrdinalIgnoreCase) and does NOT trim, so
        // " Insert " is genuinely invalid there. Both directions are pinned here because the tempting fix --
        // \s* on every pattern -- would make the linter accept what MergeType rejects, which is the same
        // error pointing the other way.
        var mode = Schema.Utility.SchemaGenerator.DeclaredPatternForTest(
            "NEVER|ALWAYS|THRESHOLD", true, allowPadding: true);
        var mergeType = Schema.Utility.SchemaGenerator.DeclaredPatternForTest(
            "Insert|Insert/Update|Insert/Update/Delete", true);

        Assert.Multiple(() =>
        {
            Assert.That(Regex.IsMatch(" NEVER ", mode), Is.True,
                "the product trims Mode before comparing, so padding deploys and the schema must accept it");
            Assert.That(Regex.IsMatch("never", mode), Is.True, "and case still folds");
            Assert.That(Regex.IsMatch(" XNEVERY ", mode), Is.False, "padding tolerance is not a licence to unanchor");
            Assert.That(Regex.IsMatch(" Insert ", mergeType), Is.False,
                "MergeType does NOT trim, so padded values are correctly still rejected -- tolerance is "
                + "per-property and measured, never blanket");
        });
    }

    [Test]
    public void NoCatalogReadBuiltInCSharpCarriesTheNolockHint()
    {
        // Same property as the script guard, different surface. Reads of the USER'S OWN data tables are
        // deliberately not matched: DataTongs extracts row data WITH (NOLOCK) on purpose, to avoid
        // blocking a production OLTP workload while it reads. That is a different decision from reading
        // the catalog dirty, and inverting it would change locking behaviour against live tables.
        var catalogRead = new Regex(
            @"(?:\bsys\.|\bINFORMATION_SCHEMA\.)\s*\[?\w+\]?\s+(?:AS\s+)?\w*\s*WITH\s*\(\s*NOLOCK",
            RegexOptions.IgnoreCase);

        var offenders = new List<string>();
        var scanned = 0;
        foreach (var (name, source) in CatalogBuildingCSharpSources())
        {
            scanned++;
            foreach (Match m in catalogRead.Matches(source))
                offenders.Add($"{name}: {Regex.Replace(m.Value, @"\s+", " ")}");
        }

        // Guards the premise, exactly as the sibling test does: a regex that matched nothing because
        // nothing was scanned would pass while proving nothing at all.
        Assert.That(scanned, Is.EqualTo(3), "the C# sources were not all scanned, so this proves nothing");

        Assert.That(offenders, Is.Empty,
            "A system-catalog read built in C# carries WITH (NOLOCK). This is the same hazard the script "
            + "guard covers and it is NOT covered by that guard, which only sees embedded .sql resources. "
            + "The sharpest case is MergeScriptHelper.GetKeyColumnsSqlServer: it picks a MERGE's KEY "
            + "COLUMNS from sys.indexes/sys.index_columns/sys.columns, so a dirty read that skips a row "
            + "produces a MERGE keyed on the wrong columns -- no error, wrong rows updated or deleted. "
            + "Reads of the user's own data tables are intentional and are not matched. Offenders:\n  "
            + string.Join("\n  ", offenders));
    }

    // A command the client's timeout stops ends its batch but, without XACT_ABORT, leaves its transaction open, holding
    // its locks until the connection closes. Every script that opens a transaction of its own sets XACT_ABORT ON first;
    // a savepoint inside a caller's transaction is the caller's to set.
    [Test]
    public void EveryScriptThatOpensATransaction_SetsXactAbortFirst()
    {
        var missing = new List<string>();
        var opening = 0;
        foreach (var (name, sql) in SqlServerScripts())
            foreach (Match m in Regex.Matches(sql, @"\bBEGIN\s+TRAN(SACTION)?\b", RegexOptions.IgnoreCase))
            {
                opening++;
                if (!Regex.IsMatch(sql[..m.Index], @"\bSET\s+XACT_ABORT\s+ON\b", RegexOptions.IgnoreCase))
                    missing.Add(name.Split('.').Reverse().Skip(1).First());
            }
        Assert.That(opening, Is.GreaterThan(0), "setup: no script opens a transaction");
        Assert.That(missing.Distinct(), Is.Empty, "scripts that open a transaction without setting XACT_ABORT ON before it");
    }

    [Test]
    public void NoCatalogReadCarriesTheNolockHint()
    {
        // Session-private temp tables and SchemaSmith's own bookkeeping tables are deliberately out of
        // scope -- the claim is about the SYSTEM CATALOG, which concurrent DDL rewrites underneath a
        // scan. A #temp table cannot be read by another session at all, so a dirty read of one cannot
        // return a row twice.
        var catalogRead = new Regex(
            @"(?:\bsys\.|\bINFORMATION_SCHEMA\.)\s*\[?\w+\]?\s+(?:AS\s+)?\w*\s*WITH\s*\(\s*NOLOCK",
            RegexOptions.IgnoreCase);

        var offenders = new List<string>();
        var scanned = 0;
        foreach (var (name, sql) in SqlServerScripts())
        {
            scanned++;
            foreach (Match m in catalogRead.Matches(WithoutLineComments(sql)))
                offenders.Add($"{name}: {Regex.Replace(m.Value, @"\s+", " ")}");
        }

        // Guards the premise: a regex that matched nothing because nothing was scanned would pass while
        // proving nothing at all.
        Assert.That(scanned, Is.GreaterThan(10), "no SQL Server scripts were scanned, so this proves nothing");

        Assert.That(offenders, Is.Empty,
            "A system-catalog read carries WITH (NOLOCK) again. A dirty read of the catalog during a "
            + "deploy can return the same row twice OR SKIP ONE, and a skipped column or index reads as "
            + "one that needs creating -- so this emits the wrong DDL quietly, at exit 0, rather than "
            + "failing. Reads of temp tables and of SchemaSmith's own bookkeeping tables are fine and "
            + "are not matched here. Offenders:\n  " + string.Join("\n  ", offenders));
    }

    [Test]
    public void WorkingSetIdentifierColumnsStayNarrowEnoughToIndex()
    {
        // NVARCHAR(MAX) cannot participate in an index key, so the correlated joins over the working set
        // degrade to LOB scans -- which is what made deciding whether each column was new cost 19.5s of
        // a parse. Narrowing them is also bounded from ABOVE: SQL Server's 900-byte index key limit is
        // 450 NVARCHAR characters, and a multi-column key has to fit inside it, which is how a
        // NVARCHAR(400) parent-lookup key produced a "maximum key length" warning on every deploy.
        var parse = SqlServerScripts().Single(s => s.Name.EndsWith("ParseTableJsonIntoTempTables.sql", StringComparison.Ordinal)).Sql;

        // Only the CREATE TABLE blocks. The same identifiers appear in OPENJSON ... WITH clauses, which
        // declare the SHRED's output columns rather than anything stored -- those are never indexed, so
        // holding them to a key-length limit would fail the test on code that cannot have the problem.
        var identifier = new Regex(
            @"\[(Schema|Name|TableName|ColumnName|IndexName|KeySchema|KeyTableName|OldName)\]\s+NVARCHAR\((MAX|\d+)\)",
            RegexOptions.IgnoreCase);

        var matches = CreateTableBlocks(parse).SelectMany(b => identifier.Matches(b)).ToList();
        Assert.That(matches, Is.Not.Empty, "no identifier columns found, so this proves nothing");

        var tooWide = matches
            .Select(m => (Column: m.Groups[1].Value, Width: m.Groups[2].Value))
            .Where(c => string.Equals(c.Width, "MAX", StringComparison.OrdinalIgnoreCase)
                        || int.Parse(c.Width) > 450)
            .Select(c => $"[{c.Column}] NVARCHAR({c.Width})")
            .Distinct()
            .ToList();

        Assert.That(tooWide, Is.Empty,
            "A working-set identifier column is too wide to take part in an index key. NVARCHAR(MAX) "
            + "cannot be indexed at all, and anything over 450 characters exceeds the 900-byte key limit "
            + "once combined. Neither fails a deploy -- the first makes the correlated joins LOB scans "
            + "and the second logs a maximum-key-length warning on every run: " + string.Join(", ", tooWide));
    }

    /// <summary>
    /// SS-1 (identifier safety): a message held in a variable is passed as RAISERROR's argument, never as its format. As
    /// the format, every % in the message -- a name holding one, a LIKE pattern an error quotes -- is read as a
    /// placeholder: the message comes out mangled, or RAISERROR fails on it instead of reporting it.
    /// </summary>
    [Test]
    public void NoRaiseErrorTakesItsFormatFromAVariable()
    {
        var offences = SqlServerScripts()
            .SelectMany(s => WithoutLineComments(s.Sql).Split('\n')
                .Select((line, i) => (s.Name, Line: i + 1, Text: line.Trim()))
                .Where(l => Regex.IsMatch(l.Text, @"RAISERROR\s*\(\s*@\w+\s*,", RegexOptions.IgnoreCase)))
            .Select(l => $"{l.Name}:{l.Line}: {l.Text}  -- use RAISERROR('%s', <severity>, <state>, @variable)")
            .ToList();
        Assert.That(offences, Is.Empty, string.Join(Environment.NewLine, offences));
    }

    /// <summary>
    /// The XML tier is what kindles on SQL Server 2008 and 2008 R2, which parse a procedure whole at CREATE time: one
    /// statement from 2012 or later fails the kindle, and nothing deploys. String literals are left out, since
    /// dynamic SQL is run only where the server has what it names.
    /// </summary>
    [Test]
    public void TheXmlTierUsesNoStatementOrFunctionNewerThan2008()
    {
        var names = ForgeKindler.GetKindlingScripts(Platform.SqlServer, IngestEncoding.Xml).Select(s => s.FileName)
            .Append("ParseTableXmlIntoTempTables.sql")
            .ToList();
        Assert.That(names, Does.Contain("SchemaSmith.IndexedViewXmlQuench.sql"), "the XML tier's kindle list");

        var newer = new Regex(@"\b(THROW|IIF|CHOOSE|CONCAT|FORMAT|TRY_CONVERT|TRY_CAST|TRY_PARSE|STRING_AGG|STRING_SPLIT|OPENJSON|EOMONTH|DATEFROMPARTS)\b(?=\s*[\(;0-9@]|\s*$)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        var offences = names
            .SelectMany(name => Regex.Replace(WithoutLineComments(ResourceLoader.Load(name, Platform.SqlServer)), @"N?'(?:[^']|'')*'",
                    m => "''" + new string('\n', m.Value.Count(c => c == '\n')))
                .Split('\n')
                .Select((line, i) => (Name: name, Line: i + 1, Text: line.Trim())))
            .Where(l => newer.IsMatch(l.Text))
            .Select(l => $"{l.Name}:{l.Line}: {l.Text}")
            .ToList();
        Assert.That(offences, Is.Empty, string.Join(Environment.NewLine, offences));
    }

    /// <summary>
    /// The console shows a server message at severity 10 only when its state is 100 (or under VerboseLogging), so
    /// progress raised at any other state is silent: sequence creation printed nothing on an ordinary run.
    /// </summary>
    [Test]
    public void EveryInformationalMessage_IsRaisedAtTheStateTheConsoleShows()
    {
        var raised = 0;
        var offences = new List<string>();
        foreach (var (name, sql) in SqlServerScripts())
            // The first argument is only ever a literal, a variable or a message id; an open span over quoted text backtracks exponentially.
            foreach (Match m in Regex.Matches(WithoutLineComments(sql), @"RAISERROR\s*\(\s*(?:N?'(?:[^']|'')*'|@\w+|\d+)\s*,\s*10\s*,\s*(\d+)\s*[,)]",
                         RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10)))
            {
                raised++;
                if (m.Groups[1].Value != "100") offences.Add($"{name}: {m.Value}");
            }
        Assert.That(raised, Is.GreaterThan(20), "no informational RAISERROR was found; the pattern is stale");
        Assert.That(offences, Is.Empty, string.Join(Environment.NewLine, offences));
    }

    /// <summary>
    /// A statement the deploy runs is printed by the preview. Skipping it under WhatIf without printing it hid the
    /// indexed-view DDL and the sequence DDL from --WhatIf, which showed only the narration around them.
    /// </summary>
    [Test]
    public void NoStatementIsSkippedUnderWhatIfWithoutBeingPrinted()
    {
        var offences = new List<string>();
        foreach (var (name, sql) in SqlServerScripts())
        {
            var lines = WithoutLineComments(sql).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var m = Regex.Match(lines[i], @"@WhatIf\s*=\s*0\s+EXEC\s*(?:sp_executesql\s+|\(\s*)(@\w+)", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                var printedBefore = i > 0 && Regex.IsMatch(lines[i - 1], @"PrintWithNoWait\]?\s+" + m.Groups[1].Value + @"\b", RegexOptions.IgnoreCase);
                if (!printedBefore) offences.Add($"{name}:{i + 1}: {lines[i].Trim()}");
            }
        }
        Assert.That(offences, Is.Empty, string.Join(Environment.NewLine, offences));
    }

    /// <summary>
    /// SQL Server sends a refused constraint or index as two errors, the cause and then 1750 "See previous errors", and a
    /// CATCH sees only the second. Every procedure that re-raises what it caught passes the error through
    /// fn_CaughtErrorHint, which names the step and the possible causes. The bootstrap twins are left out: they run before
    /// the helper functions are kindled, and the tables they build are SchemaSmith's own.
    /// </summary>
    [Test]
    public void EveryProcedureThatReraisesWhatItCaught_NamesTheStepAndThePossibleCauses()
    {
        var reraising = 0;
        var offenders = new List<string>();
        foreach (var (name, sql) in SqlServerScripts())
        {
            if (name.Contains("BootstrapTable", StringComparison.Ordinal)) continue;
            var text = WithoutLineComments(sql);
            var rethrows = Regex.Matches(text, @"DECLARE @v_RethrowMsg NVARCHAR\(4000\) =[^\r\n]*").Cast<Match>().ToList();
            var bareThrows = Regex.Matches(text, @"(?m)^\s*;?THROW\s*;?\s*$").Count;
            reraising += rethrows.Count + bareThrows;
            offenders.AddRange(rethrows.Where(m => !m.Value.Contains("SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'", StringComparison.Ordinal))
                                       .Select(_ => $"{name}: the re-raised message does not add SchemaSmith.fn_CaughtErrorHint"));
            if (bareThrows > 0) offenders.Add($"{name}: a bare THROW re-raises 1750 without the hint");
        }

        Assert.That(reraising, Is.GreaterThanOrEqualTo(14), "too few re-raising procedures found; the scan is broken");
        Assert.That(offenders, Is.Empty, string.Join(Environment.NewLine, offenders));
    }

    // A parallel plan for these few rows cost every deploy 0.8 s (JSON) or 0.15 s (XML), and no other test noticed.
    [TestCase("SchemaSmith.IndexedViewQuench.sql")]
    [TestCase("SchemaSmith.IndexedViewXmlQuench.sql")]
    public void TheReadOfAnIndexedViewsIndexGates_StaysOnOneCore(string script)
    {
        var sql = WithoutLineComments(ResourceLoader.Load(script, Platform.SqlServer));
        var start = sql.IndexOf("INTO #ViewIndexGate", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThan(0), "the read of the index gates");
        Assert.That(sql[start..sql.IndexOf(';', start)], Does.EndWith("OPTION (MAXDOP 1)"),
            $"{script}: without the hint SQL Server runs this read in parallel, up to 0.8 s on every deploy");
    }

    // OBJECT_ID(schema.index name) finds any object of that name: a view named like a plain index made the index's removal a
    // DROP CONSTRAINT that did nothing, logged as dropped.
    [Test]
    public void WhetherAnIndexBacksAConstraint_IsReadFromTheIndex()
    {
        var decisions = 0;
        var offenders = new List<string>();
        foreach (var (name, sql) in SqlServerScripts())
            foreach (Match m in Regex.Matches(WithoutLineComments(sql), @"IsConstraint\]?\s*=\s*CAST\((.*?)AS BIT\)", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                decisions++;
                if (!m.Value.Contains("is_unique_constraint", StringComparison.OrdinalIgnoreCase)) offenders.Add($"{name}: {Regex.Replace(m.Value, @"\s+", " ")}");
            }

        Assert.That(decisions, Is.GreaterThanOrEqualTo(6), "too few decisions found; the scan is broken");
        Assert.That(offenders, Is.Empty, string.Join(Environment.NewLine, offenders));
    }
}
