// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Schema.UnitTests.Scripts;

/// <summary>
/// An older release's kindle replaces only its own signatures, so a database a newer release kindled keeps the newer
/// signature beside the older one. When the newer one also accepts a call shaped for the older one (by name, or by count
/// of arguments, because every parameter it added has a default), PostgreSQL finds two matches and the older release's
/// deploy fails with 42725 "is not unique". A team upgrading its runners one at a time hit that on the first old runner.
/// The baseline is the previous release's signatures: after each release, regenerate it from the new tag with
/// <c>python3 scripts/pg-signature-baseline.py vYYYY.MM.N</c>.
/// </summary>
[TestFixture]
public class PostgreSqlSignatureCompatibilityTests
{
    private sealed record Parameter(string Name, bool HasDefault);

    // Helpers that no SchemaQuench release calls with an older shape, and why it is safe for them to accept one.
    private static readonly Dictionary<string, string> Exempt = new()
    {
        ["TableQuench"] = "No SchemaQuench release calls it; it serves an in-process caller, which kindles its own copy first.",
    };

    // Helpers whose overlap by position is not a real one. The guard cannot see types, so each needs its reason.
    private static readonly Dictionary<string, string> ExemptByPosition = new()
    {
        ["ModifiedTableQuench"] = "Every release calls it by name. Its first parameter is now text where the older one's is boolean, and " +
                                  "PostgreSQL casts boolean to text only on assignment, so a boolean first argument matches the older one alone.",
    };

    private static readonly Regex Create = new(
        @"CREATE\s+OR\s+REPLACE\s+(?:PROCEDURE|FUNCTION)\s+""SchemaSmith""\.""(\w+)""(?:\s|--[^\n]*)*\((.*?)\)\s*(?:RETURNS|LANGUAGE|AS|SET|\n)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static List<Parameter> Parse(string parameters)
    {
        var withoutComments = Regex.Replace(parameters, "--[^\n]*", "");
        return Regex.Split(withoutComments, @",(?![^(]*\))")
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Select(p =>
            {
                var words = p.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries);
                var name = words[0].ToLowerInvariant() is "in" or "out" or "inout" ? words[1] : words[0];
                return new Parameter(name.ToLowerInvariant(), Regex.IsMatch(p, @"(=|\bDEFAULT\b)", RegexOptions.IgnoreCase));
            })
            .ToList();
    }

    private static Dictionary<string, List<List<Parameter>>> Current()
    {
        var signatures = new Dictionary<string, List<List<Parameter>>>();
        foreach (var file in Directory.GetFiles(Path.Join(RepoSources.Root, "Schema", "Scripts", "PostgreSQL"), "*.sql"))
            foreach (Match m in Create.Matches(File.ReadAllText(file)))
            {
                if (!signatures.TryGetValue(m.Groups[1].Value, out var list)) signatures[m.Groups[1].Value] = list = [];
                list.Add(Parse(m.Groups[2].Value));
            }
        return signatures;
    }

    private static (string Release, Dictionary<string, List<List<Parameter>>> Signatures) Baseline()
    {
        var doc = JObject.Parse(File.ReadAllText(Path.Join(RepoSources.Root, "Schema", "Schema.UnitTests", "Scripts", "PostgreSQL", "previous-release-signatures.json")));
        var signatures = ((JObject)doc["signatures"]!).Properties().ToDictionary(
            p => p.Name,
            p => p.Value.Select(sig => sig.Select(x => new Parameter((string)x["name"], (bool)x["default"])).ToList()).ToList());
        return ((string)doc["release"], signatures);
    }

    // A call the older signature accepts that the newer one accepts too.
    private static string Overlap(List<Parameter> older, List<Parameter> newer)
    {
        if (older.SequenceEqual(newer)) return null;
        var olderNames = older.Select(p => p.Name).ToHashSet();
        if (olderNames.IsSubsetOf(newer.Select(p => p.Name)) && newer.Where(p => !olderNames.Contains(p.Name)).All(p => p.HasDefault))
            return "by name: every parameter it added has a default";
        // By count: the older accepts from its required count up to its length, the newer the same.
        static int Required(List<Parameter> s) => s.TakeWhile(p => !p.HasDefault).Count();
        var low = System.Math.Max(Required(older), Required(newer));
        var high = System.Math.Min(older.Count, newer.Count);
        return low <= high && high > 0 ? $"by position: both accept {low} to {high} arguments" : null;
    }

    [Test]
    public void TheBaselineIsReadable_AndHoldsTheHelpers()
    {
        var (release, signatures) = Baseline();
        Assert.Multiple(() =>
        {
            Assert.That(release, Does.Match(@"^v\d+\.\d+\.\d+$"));
            Assert.That(signatures.Keys, Does.Contain("ModifiedTableQuench").And.Contain("MissingTableAndColumnQuench"));
            Assert.That(Current().Keys, Does.Contain("ModifiedTableQuench").And.Contain("MissingTableAndColumnQuench"), "the current scripts are found and parsed");
            // Every CREATE is parsed, or a helper the pattern misses is never checked and the guard passes over it.
            var creates = Directory.GetFiles(Path.Join(RepoSources.Root, "Schema", "Scripts", "PostgreSQL"), "*.sql")
                .Sum(f => Regex.Matches(File.ReadAllText(f), @"CREATE\s+OR\s+REPLACE\s+(?:PROCEDURE|FUNCTION)\s+""SchemaSmith""", RegexOptions.IgnoreCase).Count);
            Assert.That(Current().Values.Sum(v => v.Count), Is.EqualTo(creates), "every helper's signature is parsed");
        });
    }

    [Test]
    public void NoHelper_AcceptsACallShapedForThePreviousReleasesSignature()
    {
        var (release, previous) = Baseline();
        var current = Current();
        var clashes = (
            from name in previous.Keys.Intersect(current.Keys)
            where !Exempt.ContainsKey(name)
            from older in previous[name]
            where !current[name].Any(c => c.SequenceEqual(older))
            from newer in current[name]
            let overlap = Overlap(older, newer)
            where overlap != null && !(overlap.StartsWith("by position") && ExemptByPosition.ContainsKey(name))
            select $"{name}: ({string.Join(", ", older.Select(p => p.Name))}) from {release} -> ({string.Join(", ", newer.Select(p => p.Name + (p.HasDefault ? "=" : "")))}): {overlap}"
        ).ToList();

        Assert.That(clashes, Is.Empty,
            $"A deploy with {release} after this release kindled the database would fail with 42725 'is not unique'. Give an added " +
            "parameter no default (one without a default must come before those with one), or rename the helper:" + "\n  " + string.Join("\n  ", clashes));
    }
}
