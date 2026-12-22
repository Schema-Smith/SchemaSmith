// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The gate map (scripts/gate-inputs.json) says by path which gate a file feeds; a gate's script picks its tests by
/// category or name. Where the two disagree, a gate is recorded green without having run a changed test. So every file a
/// gate's tests need must be among the gate's inputs, and every test must belong to a gate.
/// </summary>
[TestFixture]
public class GateMapTests
{
    private const string GenuineSweep = "genuine";

    // They record a pass and find Python, and decide nothing a gate runs; the unit tests read them.
    private static readonly string[] LedgerScripts = ["gate-ledger.sh", "gate_ledger.py", "find-python.sh"];

    private static readonly Regex Word = new(@"\b[A-Z]\w+\b");
    private static readonly Regex ScriptName = new(@"(?<![\w.-])[\w-]+\.(?:sh|py)\b");

    internal sealed record Gate(string Name, IReadOnlyList<string> Filters, string Run, IReadOnlyList<string> Scripts);

    private static readonly Lazy<IReadOnlyList<Gate>> AllGates = new(() =>
    {
        using var map = JsonDocument.Parse(File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "gate-inputs.json")));
        return map.RootElement.GetProperty("gates").EnumerateObject().Select(g => Read(g.Name, g.Value, "run"))
            .Append(Read(GenuineSweep, map.RootElement.GetProperty("genuineSweep"), "check")).ToList();
    });

    // Each path and the gates it feeds, as the ledger itself reads the map.
    private static readonly Lazy<IReadOnlyDictionary<string, string[]>> GatesByPath = new(() =>
    {
        var (exit, output) = CiTestedPathsTests.Python(Path.Join(RepoSources.Root, "scripts", "gate_ledger.py"), "map");
        Assert.That(exit, Is.EqualTo(0), output);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t'))
            .Where(l => l.Length == 2).ToDictionary(l => l[0], l => l[1].Split(','));
    });

    private static Gate Read(string name, JsonElement gate, string run) =>
        new(name, Strings(gate, "selects"), gate.GetProperty(run).GetString(), Strings(gate, "scripts"));

    private static List<string> Strings(JsonElement gate, string property) =>
        gate.TryGetProperty(property, out var list) ? list.EnumerateArray().Select(e => e.GetString()).ToList() : [];

    internal static IReadOnlyList<Gate> Gates => AllGates.Value;

    /// <summary>Whether a filter in the form the gate scripts use selects the fixture.</summary>
    internal static bool Selects(string filter, Fixture f) => filter.Split('=', '~') switch
    {
        ["TestCategory", var category] => f.Categories.Contains(category),
        ["FullyQualifiedName", var part] => f.Class.FullName.Contains(part, StringComparison.Ordinal),
        _ => throw new InvalidOperationException($"no reading for the filter '{filter}'")
    };

    // An explicit fixture runs only where a filter names it.
    private static bool Runs(Gate gate, Fixture f) =>
        gate.Filters.Any(s => Selects(s, f) && (!f.Explicit || s.StartsWith("FullyQualifiedName~", StringComparison.Ordinal)));

    [Test]
    public void EveryFixtureThatIsNotExplicit_IsRunByAGate()
    {
        var unowned = IntegrationFixtures.All.Where(f => !f.Explicit && !Gates.Any(g => Runs(g, f)))
            .Select(f => $"{f.Class.File}: no gate runs {f.Class.Name}; give it its engine's category, or [Category(\"NoDatabase\")]").ToList();

        Assert.That(IntegrationFixtures.All, Has.Count.GreaterThan(500), "too few integration fixtures found; the scan is broken");
        Assert.That(unowned, Is.Empty, string.Join(Environment.NewLine, unowned));
    }

    [Test]
    public void EveryFileAGatesTestsNeed_IsAmongTheGatesInputs()
    {
        var needs = new SourceReferences();
        var missing = new List<string>();
        foreach (var gate in Gates)
        {
            var fixtures = IntegrationFixtures.All.Where(f => Runs(gate, f)).ToList();
            Assert.That(fixtures, Is.Not.Empty, $"{gate.Name} selects no fixture");
            foreach (var (file, neededBy) in needs.ReachedFrom(fixtures.SelectMany(f => f.SetUps.Prepend(f.Class)).Select(c => c.File)))
                if (!GatesByPath.Value.TryGetValue(file, out var gates) || !gates.Contains(gate.Name))
                    missing.Add($"{gate.Name}: a change to {file} would not make it stale, but {neededBy} needs that file");
        }

        Assert.That(missing, Is.Empty, string.Join(Environment.NewLine, missing));
    }

    [Test]
    public void EveryScriptAGateRuns_IsAmongItsInputs()
    {
        var missing = new List<string>();
        foreach (var gate in Gates.Where(g => g.Name != "unit"))
        {
            // The sweep's 'check' reads its record; the script that runs it is listed by hand.
            var pending = new Queue<string>(gate.Name == GenuineSweep ? gate.Scripts.Select(Path.GetFileName) : ScriptsNamedIn([gate.Run]));
            Assert.That(pending, Is.Not.Empty, $"{gate.Name} names no script");
            var seen = new HashSet<string>(LedgerScripts);
            while (pending.TryDequeue(out var script))
            {
                if (!seen.Add(script)) continue;
                if (!gate.Scripts.Contains($"scripts/{script}")) missing.Add($"{gate.Name}: add scripts/{script} to its scripts; its run uses it");
                foreach (var used in ScriptsNamedIn(File.ReadLines(Path.Join(RepoSources.Root, "scripts", script)))) pending.Enqueue(used);
            }
        }

        Assert.That(missing, Is.Empty, string.Join(Environment.NewLine, missing));
    }

    private static IEnumerable<string> ScriptsNamedIn(IEnumerable<string> lines) => lines
        .Where(l => !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith("echo", StringComparison.Ordinal))
        .SelectMany(l => ScriptName.Matches(l)).Select(m => m.Value)
        .Where(name => File.Exists(Path.Join(RepoSources.Root, "scripts", name))).Distinct();

    /// <summary>
    /// Which test source files use which, by the type names they mention: a name counts when its namespace is the file's
    /// own, an outer one, imported or written in front of it. It can claim a use that is not there.
    /// </summary>
    private sealed class SourceReferences
    {
        private static readonly Regex Comment = new(@"^\s*//.*$", RegexOptions.Multiline);
        private static readonly Regex NamespaceLine = new(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline);
        private static readonly Regex UsingLine = new(@"^\s*(?:global\s+)?using\s+(?:static\s+)?([\w.]+)\s*;", RegexOptions.Multiline);
        private static readonly Regex TypeDeclaration = new(
            @"^([ \t]*)(?:(?:public|internal|sealed|abstract|static|partial|readonly)\s+)*(?:class|record(?:\s+struct)?|struct|interface|enum)\s+(\w+)",
            RegexOptions.Multiline);

        private sealed record Source(string Namespace, IReadOnlyList<string> Usings, IReadOnlySet<string> Words, string Code)
        {
            public bool Sees(string ns, string type) => (Namespace + ".").StartsWith(ns + ".", StringComparison.Ordinal)
                || Usings.Contains(ns) || Code.Contains($"{ns}.{type}", StringComparison.Ordinal);
        }

        private readonly Dictionary<string, Source> _sources = [];
        private readonly ILookup<string, (string Namespace, string File)> _types;

        public SourceReferences()
        {
            var types = new List<(string Name, string Namespace, string File)>();
            foreach (var path in RepoSources.CSharpFiles(includeTestProjects: true))
            {
                var file = Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/');
                if (!file.Contains(".IntegrationTests/", StringComparison.Ordinal)) continue;
                var text = Comment.Replace(File.ReadAllText(path), "");
                var ns = NamespaceLine.Match(text).Groups[1].Value;
                _sources[file] = new Source(ns, UsingLine.Matches(text).Select(m => m.Groups[1].Value).ToList(),
                    Word.Matches(text).Select(m => m.Value).ToHashSet(), text);
                // Nested types are left out: another file reaches one through its outer type, whose name it then has to write.
                var declared = TypeDeclaration.Matches(text);
                var outermost = declared.Select(m => m.Groups[1].Length).DefaultIfEmpty().Min();
                types.AddRange(declared.Where(m => m.Groups[1].Length == outermost).Select(m => (m.Groups[2].Value, ns, file)));
            }
            _types = types.ToLookup(t => t.Name, t => (t.Namespace, t.File));
        }

        public IReadOnlyDictionary<string, string> ReachedFrom(IEnumerable<string> files)
        {
            var reached = new Dictionary<string, string>();
            var pending = new Queue<string>();
            foreach (var file in files.Distinct()) { reached[file] = "a test or set-up fixture in it"; pending.Enqueue(file); }
            while (pending.TryDequeue(out var file))
            {
                var source = _sources[file];
                foreach (var word in source.Words)
                    foreach (var (ns, used) in _types[word])
                        if (!reached.ContainsKey(used) && source.Sees(ns, word))
                        {
                            reached[used] = file;
                            pending.Enqueue(used);
                        }
            }
            return reached;
        }
    }
}
