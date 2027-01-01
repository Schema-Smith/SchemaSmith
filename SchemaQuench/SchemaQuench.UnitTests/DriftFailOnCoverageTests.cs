// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SchemaQuench.UnitTests;

/// <summary>
/// Every object type the change audit records has a --DriftFailOn word. One without counted by default and dropped out, in
/// silence, as soon as a run named any type. The types are read from the scripts and the code that write them.
/// </summary>
[TestFixture]
public class DriftFailOnCoverageTests
{
    private const string Counted = "created|modified|dropped|renamed|rebuilt|wouldCreate|wouldModify|wouldDrop|wouldRename|wouldRebuild|wouldChange";
    private static readonly Regex Insert = new(@"ChangeAudit[`""\]]*\s*\(\s*[`""\[]?SessionId[`""\]]?\s*,\s*[`""\[]?ObjectType[^)]*\)", RegexOptions.IgnoreCase);
    private static readonly Regex Session = new(@"(?:CONNECTION_ID\(\)|@@SPID|pg_backend_pid\(\))\s*,\s*", RegexOptions.IgnoreCase);
    private static readonly Regex Action = new($"'(?:({Counted})|downgraded|notChecked|destructive|dropSuppressed|reapplied|resigned|wouldReapply|wouldResign|wouldRefuse|wouldFail)'");
    private static readonly Regex Literal = new(@"^N?'([A-Za-z][A-Za-z ]*)'\s*,");
    private static readonly Regex Branch = new(@"\b(?:THEN|ELSE)\s+'([A-Za-z][A-Za-z ]*)'");

    // Where a script takes the type from a column, the literals that fill a column of that kind anywhere in the script.
    private static readonly Regex Column = new(@"[\[""]?\b(Kind|ObjectType|AuditType|ObjType|kind)\b[\]""]?");
    private static readonly Regex Fills = new(
        @"\[(?:Kind|ObjectType|AuditType|ObjType)\]\s*=\s*(?:CAST\()?(?<v>'[A-Za-z ]+'|CASE\b.{0,300}?\bEND\b)" +
        @"|\bSELECT\s+(?:DISTINCT\s+)?(?<v>'[A-Za-z ]+'|CASE\b(?:(?!\bSELECT\b).){0,300}?\bEND\b)\s*(?:,|AS\b)" +
        @"|(?<v>'[A-Za-z ]+'|\bCASE\b(?:(?!\bSELECT\b).){0,300}?\bEND)\s+AS\s+[\[""]?(?:Kind|ObjectType|AuditType)\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    // Filled into such a column for another purpose: a permission capture's kind, a key list's label, an online form, a rename blocker, a message.
    private static readonly string[] NotAuditTypes = ["matview", "unique index", "check constraint", "foreign key", "exclude constraint", "statistics", "C", "F", "S", "indexes", "spatialIndex", "check", "tables or constraints", "DOCUMENT "];

    private static string Root => DeploymentSummarySchemaTests.RepoRoot();

    private static void Add(Dictionary<string, SortedSet<string>> types, string type, string where)
    {
        types.TryAdd(type, []);
        types[type].Add(where);
    }

    private static IEnumerable<string> Literals(string text) => Regex.IsMatch(text, @"^\s*CASE\b", RegexOptions.IgnoreCase)
        ? Branch.Matches(text).Select(m => m.Groups[1].Value)
        : [text.Trim('\'')];

    private static Dictionary<string, SortedSet<string>> TypesTheScriptsRecord(out List<string> unread)
    {
        var types = new Dictionary<string, SortedSet<string>>();
        unread = [];
        foreach (var file in Directory.GetFiles(Path.Join(Root, "Schema", "Scripts"), "*.sql", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            // It turns the inserts of the other scripts into their preview form, types as they are.
            if (name.Contains("RecordWouldChanges")) continue;
            // A script inside a string doubles its quotes, once per level.
            var sql = Regex.Replace(Regex.Replace(File.ReadAllText(file), "--[^\n]*", ""), "'{2,}", "'");
            foreach (Match insert in Insert.Matches(sql))
            {
                var rest = sql.Substring(insert.Index + insert.Length, Math.Min(3000, sql.Length - insert.Index - insert.Length));
                var session = Session.Match(rest);
                var after = session.Success ? rest[(session.Index + session.Length)..] : rest;
                var action = Action.Match(after);
                if (action.Success && !action.Groups[1].Success) continue;
                var expression = action.Success ? after[..action.Index] : after[..Math.Min(300, after.Length)];
                var first = expression[..Math.Min(80, expression.Length)];
                var branch = Regex.Match(first, @"\bCASE\b");
                var column = Column.Match(first);
                List<string> found;
                if (session.Success && Literal.Match(after) is { Success: true } literal) found = [literal.Groups[1].Value];
                else if (branch.Success && !(column.Success && column.Index < branch.Index)) found = Branch.Matches(expression).Select(m => m.Groups[1].Value).ToList();
                else if (column.Success) found = Fills.Matches(sql).SelectMany(m => Literals(m.Groups["v"].Value)).Except(NotAuditTypes).ToList();
                else found = [];
                if (found.Count == 0) unread.Add($"{name}: {Regex.Replace(first, @"\s+", " ")}");
                foreach (var type in found) Add(types, type, name);
            }
        }
        return types;
    }

    private static Dictionary<string, SortedSet<string>> TypesTheCodeRecords()
    {
        var types = new Dictionary<string, SortedSet<string>>();
        foreach (var file in Directory.GetFiles(Path.Join(Root, "SchemaQuench"), "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains("Tests") && !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]")))
            foreach (var line in File.ReadLines(file))
            {
                var recorded = Regex.IsMatch(line, @"[aA]udit\??\.Record\(") && (Regex.IsMatch(line, $"\"({Counted})\"") || line.Contains("grade.AuditAction"))
                    ? Regex.Match(line, @"\.Record\((.*?),").Groups[1].Value
                    : line.Contains("new SchemaBoundDrop(") ? Regex.Match(line, @"\], (.*?), \$").Groups[1].Value
                    : "";
                foreach (Match type in Regex.Matches(recorded, "\"([A-Za-z ]+)\""))
                    Add(types, type.Groups[1].Value, Path.GetFileName(file));
            }
        return types;
    }

    [Test]
    public void EveryTypeAScriptRecords_HasAWord()
    {
        var types = TypesTheScriptsRecord(out var unread);
        Assert.Multiple(() =>
        {
            Assert.That(unread, Is.Empty, "the type each of these records could not be read, so nothing says it has a word");
            Assert.That(types.Keys, Is.SupersetOf(new[] { "table", "column", "edgeConstraint", "policy", "partition", "event", "view", "trigger", "publication", "domain type" }),
                "the scan finds the types it must");
            Assert.That(types.Where(t => DriftFailOn.WordFor(t.Key) == null).Select(t => $"{t.Key} ({string.Join(", ", t.Value)})"), Is.Empty,
                "recorded, with no --DriftFailOn word to name it by");
        });
    }

    [Test]
    public void EveryTypeTheCodeRecords_HasAWord()
    {
        var types = TypesTheCodeRecords();
        Assert.Multiple(() =>
        {
            Assert.That(types.Keys, Is.SupersetOf(new[] { "schema", "database", "index", "ServerSetting", "securityPolicy", "schemaBoundModule" }), "the scan finds the types it must");
            Assert.That(types.Where(t => DriftFailOn.WordFor(t.Key) == null).Select(t => $"{t.Key} ({string.Join(", ", t.Value)})"), Is.Empty);
        });
    }

    [Test]
    public void EveryWord_IsInTheReference()
    {
        var page = File.ReadAllText(Path.Join(Root, "docs", "end-user", "reference", "schemaquench.md"));
        Assert.That(DriftFailOn.TypeTokens.Where(t => !page.Contains($"`{t}`")), Is.Empty);
    }
}
