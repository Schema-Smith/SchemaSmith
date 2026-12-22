// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Schema.UnitTests;

/// <summary>A class declared in an integration test project. HasTests is about the class's own body, not its bases.</summary>
internal sealed record FixtureClass(string File, string Project, string Folder, string Namespace, IReadOnlyList<string> Usings,
    string Name, string Base, bool Abstract, bool Static, bool Explicit, bool SetUp, IReadOnlyList<string> Categories, bool HasTests)
{
    public string FullName => $"{Namespace}.{Name}";
}

/// <summary>A fixture NUnit runs, with what it inherits from its base classes and its namespace's set-up fixture.</summary>
internal sealed record Fixture(FixtureClass Class, IReadOnlySet<string> Categories, bool Explicit, IReadOnlyList<FixtureClass> SetUps);

/// <summary>
/// The integration fixtures read from the sources, so a unit test can check them without the integration binaries.
/// GateListingAgreementTests compares this reading with NUnit's own listing during a gate run.
/// </summary>
internal static class IntegrationFixtures
{
    private static readonly Regex NamespaceLine = new(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline);
    private static readonly Regex UsingLine = new(@"^\s*using\s+([\w.]+)\s*;", RegexOptions.Multiline);

    // The attribute sections are matched as part of the declaration, strings whole: a ';' or ']' in a message ends nothing.
    // Comments between them are consumed without being captured, so an attribute quoted in one does not count.
    private static readonly Regex ClassDeclaration = new(
        """
        ^[ \t]*
        (?: (?: //[^\r\n]* | \#[^\r\n]* | (?<attribute> \[ (?: "(?:[^"\\]|\\.)*" | \[[^\]]*\] | [^"\[\]] )* \] ) ) \s* )*
        (?:public|internal)\s+ (?<modifiers>(?:(?:sealed|abstract|static|partial)\s+)*) class\s+ (?<name>\w+)
        (?:<[^>\r\n]*>)? \s* (?:\([^)]*\))? \s* (?: :\s*(?<base>[\w.]+) )?
        """, RegexOptions.Multiline | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex CategoryAttribute = new(@"\bCategory\(\s*""(\w+)""\s*\)");
    private static readonly Regex ExplicitAttribute = new(@"^\[\s*(?:\w+(?:\(.*?\))?\s*,\s*)*Explicit\b", RegexOptions.Singleline);
    private static readonly Regex SetUpFixtureAttribute = new(@"^\[\s*(?:\w+(?:\(.*?\))?\s*,\s*)*SetUpFixture\b", RegexOptions.Singleline);
    private static readonly Regex TestAttribute = new(@"^\s*\[\s*(?:Test|TestCase|TestCaseSource)\b", RegexOptions.Multiline);

    private static readonly Lazy<IReadOnlyList<Fixture>> AllFixtures = new(() => Resolve(
        RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/')))
            .Where(f => f.Relative.Split('/') is { Length: >= 3 } parts && parts[1].EndsWith(".IntegrationTests", StringComparison.Ordinal))
            .SelectMany(f => Classes(f.Relative, File.ReadAllText(f.Path)))
            .ToList()));

    public static IReadOnlyList<Fixture> All => AllFixtures.Value;

    public static IReadOnlyList<FixtureClass> Classes(string relativePath, string text)
    {
        var parts = relativePath.Split('/');
        var ns = NamespaceLine.Match(text).Groups[1].Value;
        var usings = UsingLine.Matches(text).Select(m => m.Groups[1].Value).ToList();
        var declarations = ClassDeclaration.Matches(text);
        var classes = new List<FixtureClass>();
        for (var i = 0; i < declarations.Count; i++)
        {
            var m = declarations[i];
            var bodyStart = m.Index + m.Length;
            var body = text[bodyStart..(i + 1 < declarations.Count ? declarations[i + 1].Index : text.Length)];
            var attributes = m.Groups["attribute"].Captures.Select(c => c.Value).ToList();
            var modifiers = m.Groups["modifiers"].Value;
            classes.Add(new FixtureClass(relativePath, parts[1], parts.Length > 3 ? parts[2] : "", ns, usings,
                m.Groups["name"].Value, m.Groups["base"].Value.Split('.').Last(),
                modifiers.Contains("abstract"), modifiers.Contains("static"), attributes.Any(ExplicitAttribute.IsMatch),
                attributes.Any(SetUpFixtureAttribute.IsMatch),
                attributes.SelectMany(a => CategoryAttribute.Matches(a)).Select(c => c.Groups[1].Value).ToList(),
                TestAttribute.IsMatch(body)));
        }
        return classes;
    }

    /// <summary>The classes NUnit runs: concrete, with a test of their own or an inherited one.</summary>
    public static IReadOnlyList<Fixture> Resolve(IReadOnlyList<FixtureClass> classes)
    {
        var byName = classes.ToLookup(c => c.Name);
        var setUps = classes.Where(c => c.SetUp).ToList();
        var fixtures = new List<Fixture>();
        foreach (var c in classes.Where(c => !c.Abstract && !c.Static))
        {
            var chain = new List<FixtureClass>();
            for (var b = c; b != null && !chain.Contains(b); b = BaseOf(b, byName)) chain.Add(b);
            if (!chain.Any(b => b.HasTests)) continue;
            // NUnit gives a set-up fixture's categories to every test in its namespace and below.
            var outer = setUps.Where(s => s.Project == c.Project && (c.Namespace + ".").StartsWith(s.Namespace + ".", StringComparison.Ordinal)).ToList();
            fixtures.Add(new Fixture(c, chain.Concat(outer).SelectMany(b => b.Categories).ToHashSet(), chain.Any(b => b.Explicit), outer));
        }
        return fixtures;
    }

    private static FixtureClass BaseOf(FixtureClass c, ILookup<string, FixtureClass> byName)
    {
        if (c.Base.Length == 0) return null;
        var candidates = byName[c.Base].ToList();
        return candidates.FirstOrDefault(b => b.Namespace == c.Namespace)
               ?? candidates.FirstOrDefault(b => c.Usings.Contains(b.Namespace))
               ?? (candidates.Count == 1 ? candidates[0] : null);
    }
}
