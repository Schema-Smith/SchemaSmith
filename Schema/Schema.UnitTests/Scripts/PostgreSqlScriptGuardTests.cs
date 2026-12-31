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
/// Mechanical guards over the shipped PostgreSQL scripts.
/// </summary>
[TestFixture]
public class PostgreSqlScriptGuardTests
{
    /// <summary>
    /// A preview prints the script a quench would run, leaving out the change rows the script records, since a preview does
    /// not write them. ExecuteOrDebug finds a row by its ending: the generated INSERT INTO "SchemaSmith"."ChangeAudit" must
    /// end in a quoted value. A row whose last value can be NULL (a Detail or Mode written last) was printed in a preview as
    /// a statement the run would execute. Name a nullable column before a quoted one instead.
    /// </summary>
    [Test]
    public void EveryGeneratedChangeRow_EndsInAQuotedValue()
    {
        var offenders = new List<string>();
        var rows = 0;
        foreach (var (name, sql) in Scripts())
        {
            foreach (Match start in Regex.Matches(sql, "'INSERT INTO \"SchemaSmith\"\\.\"ChangeAudit\""))
            {
                var end = sql.IndexOf(");'", start.Index, StringComparison.Ordinal);
                if (end < 0) continue;
                rows++;
                var row = sql[start.Index..end];
                if (!row.EndsWith("''", StringComparison.Ordinal))
                    offenders.Add($"{name}, line {sql[..start.Index].Count(c => c == '\n') + 1}: ...{Regex.Replace(row[Math.Max(0, row.Length - 80)..], @"\s+", " ")});");
            }
        }

        Assert.That(rows, Is.GreaterThan(50), "too few generated change rows found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A generated change row does not end in a quoted value, so a preview prints it as a statement the run would execute. "
            + "Name the nullable column before a quoted one:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// PostgreSQL converts the whole text of a statement, comments included, from the client's UTF8 to the database's encoding,
    /// and refuses a character the encoding has no place for. A helper script with a letter outside ASCII could not be installed
    /// in a LATIN1 or LATIN2 database at all. A byte-order mark is not part of the text sent.
    /// </summary>
    [Test]
    public void EveryScript_IsAsciiApartFromAByteOrderMark()
    {
        var asm = typeof(Capability).Assembly;
        var offenders = new List<string>();
        var scripts = 0;
        foreach (var resource in asm.GetManifestResourceNames()
                     .Where(n => n.Contains(".PostgreSQL.", StringComparison.Ordinal))
                     .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = asm.GetManifestResourceStream(resource)!;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            var raw = bytes.ToArray();
            var start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
            scripts++;
            var text = System.Text.Encoding.UTF8.GetString(raw, start, raw.Length - start);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (lines[i].Any(c => c > 127))
                    offenders.Add($"{resource}, line {i + 1}: {lines[i].Trim()}");
        }

        Assert.That(scripts, Is.GreaterThan(50), "too few PostgreSQL scripts found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A PostgreSQL script has a character outside ASCII, so it cannot be installed in a database whose encoding lacks it "
            + "(LATIN1, LATIN2). Use its ASCII form:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// A list taken apart (UNNEST and its like) and joined again keeps its order only when the aggregate says ORDER BY: without
    /// it PostgreSQL joins the items in whatever order the plan reads them. A key list joined out of order builds the key over
    /// the same columns in another order, and an enum's values sort in the order they were created.
    /// </summary>
    [Test]
    public void EveryListTakenApartAndJoinedAgain_KeepsAStatedOrder()
    {
        var offenders = new List<string>();
        var joins = 0;
        foreach (var (name, sql) in Scripts())
        {
            var text = Regex.Replace(sql, "--[^\n]*", "");
            foreach (var at in UnorderedJoinsOfAList(text, ref joins))
                offenders.Add($"{name}: {Regex.Replace(text[at..Math.Min(text.Length, at + 120)], @"\s+", " ")}");
        }

        Assert.That(joins, Is.GreaterThan(40), "too few lists joined again were found; the scan is broken");
        Assert.That(offenders, Is.Empty,
            "A list is taken apart and joined again with no stated order, so its items can come back in any order. "
            + "Read it WITH ORDINALITY and put ORDER BY the ordinal in the aggregate:\n  " + string.Join("\n  ", offenders));
    }

    [TestCase("(SELECT STRING_AGG(f(item), ',') FROM UNNEST(g(p)) AS item)", 1)]
    [TestCase("(SELECT STRING_AGG(f(item), ',' ORDER BY ord) FROM UNNEST(g(p)) WITH ORDINALITY AS u(item, ord))", 0)]
    [TestCase("(SELECT STRING_AGG(f((SELECT x FROM y ORDER BY z)), ' ORDER BY ') FROM UNNEST(p) AS item)", 1)]
    [TestCase("(SELECT ARRAY_AGG(a.attname) FROM pg_attribute a CROSS JOIN LATERAL UNNEST(con.conkey) AS k(n) WHERE a.attnum = k.n)", 1)]
    [TestCase("(SELECT STRING_AGG(v, ',') FROM REGEXP_SPLIT_TO_TABLE(p, ',') v), (SELECT json_agg(e) FROM json_array_elements(j) e)", 2)]
    [TestCase("(SELECT JSON_AGG(ROW_TO_JSON(s)) FROM (SELECT item FROM UNNEST(p) WITH ORDINALITY AS u(item, ord) ORDER BY ord) s)", 0)]
    [TestCase("SELECT STRING_AGG(name, ';') FROM t; SELECT COUNT(*) FROM UNNEST(p)", 0)]
    public void AnUnorderedJoinOfAList_IsFoundByTheScan(string sql, int expected)
    {
        var joins = 0;
        Assert.That(UnorderedJoinsOfAList(sql, ref joins).Count, Is.EqualTo(expected));
    }

    // Each aggregate whose own FROM takes a list apart and which states no order. A list ordered in a subquery the aggregate
    // reads is not its own.
    private static List<int> UnorderedJoinsOfAList(string text, ref int joins)
    {
        var found = new List<int>();
        foreach (Match agg in Regex.Matches(text, @"\b(?:STRING|ARRAY|JSONB?)_AGG\s*\(", RegexOptions.IgnoreCase))
        {
            var body = OwnText(text, agg.Index + agg.Length, out var close);
            var query = OwnText(text, close + 1, out _);
            if (!Regex.IsMatch(query, @"\bFROM\b.*\b(?:UNNEST|REGEXP_SPLIT_TO_TABLE|STRING_TO_TABLE|JSONB?_ARRAY_ELEMENTS(?:_TEXT)?)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Singleline)) continue;
            joins++;
            if (!Regex.IsMatch(body, @"\bORDER\s+BY\b", RegexOptions.IgnoreCase)) found.Add(agg.Index);
        }
        return found;
    }

    // The text from a point to the parenthesis or semicolon that ends it, without what its strings and parentheses hold.
    private static string OwnText(string text, int from, out int end)
    {
        var own = new System.Text.StringBuilder();
        var depth = 0;
        var quoted = false;
        for (end = from; end < text.Length; end++)
        {
            var c = text[end];
            if (c == '\'') quoted = !quoted;
            else if (quoted) continue;
            else if (c == ')' && depth-- == 0 || c == ';' && depth == 0) break;
            if (depth == 0) own.Append(c);
            if (c == '(' && !quoted) depth++;
        }
        return own.ToString();
    }

    private static IEnumerable<(string Name, string Sql)> Scripts()
    {
        var asm = typeof(Capability).Assembly;
        foreach (var resource in asm.GetManifestResourceNames()
                     .Where(n => n.Contains(".PostgreSQL.", StringComparison.Ordinal))
                     .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = asm.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            yield return (resource, reader.ReadToEnd());
        }
    }

    // No package can declare a temporal foreign key (PERIOD, 18+), so every pass that takes a key's absence for a removal
    // leaves it out: the drop, its preview, what a protected run lists, and the keys a rebuild set aside.
    [Test]
    public void EveryPassThatTakesAForeignKeysAbsenceForARemoval_LeavesOutATemporalKey()
    {
        var script = Scripts().Single(s => s.Name.EndsWith("SchemaSmith.ModifiedTableQuench.sql", StringComparison.Ordinal)).Sql;
        var sql = Regex.Replace(script, "--[^\n]*", "");
        var passes = Regex.Matches(sql, @"FROM (?:temp_existing_foreignkeys ek|""SchemaSmith""\.""RebuildSetAsideForeignKeys"" sa)\b[^;]*;")
            .Select(m => m.Value).Where(p => p.Contains("DropForeignKeysRemovedFromProduct", StringComparison.Ordinal)).ToList();

        Assert.That(passes, Has.Count.EqualTo(5), "the passes were not found; the scan is broken");
        Assert.That(passes, Has.All.Match(@"AND NOT (?:ek\.""IsPeriod""|COALESCE\(sa\.""IsPeriod"", FALSE\))"));
    }
}
