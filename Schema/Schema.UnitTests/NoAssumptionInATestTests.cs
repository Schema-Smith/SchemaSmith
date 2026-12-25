// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// A failed assumption counts as neither passed, failed nor skipped, so the test drops out of a leg's totals unseen. A test
/// a server cannot run says <c>Assert.Ignore</c> with the reason; what the test's own setup must have done is asserted.
/// </summary>
[TestFixture]
public class NoAssumptionInATestTests
{
    private static readonly Regex Assumption = new(@"\bAssume\s*\.|\bAssert\s*\.\s*Inconclusive\b", RegexOptions.CultureInvariant);

    [Test]
    public void NoTest_LeavesTheTotals()
    {
        var tests = RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(f => (Path: f, Name: Path.GetRelativePath(RepoSources.Root, f).Replace('\\', '/')))
            .Where(f => f.Name.Contains("Tests/") && !f.Name.EndsWith("/NoAssumptionInATestTests.cs"))
            .ToList();
        Assert.That(tests, Has.Count.GreaterThan(500), "the census reads the test projects");

        var offenders = tests.SelectMany(f => File.ReadAllLines(f.Path).Select((text, i) => (f.Name, Line: i + 1, Text: text)))
            .Where(l => Assumption.IsMatch(l.Text)).Select(l => $"{l.Name}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.That(offenders, Is.Empty, "use Assert.Ignore with the reason, or Assert.That for what the test itself set up:\n" + string.Join("\n", offenders));
    }
}
