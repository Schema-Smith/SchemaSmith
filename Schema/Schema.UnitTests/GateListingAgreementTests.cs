// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// IntegrationFixtures reads fixtures from the sources; a gate runs what NUnit finds in the binaries. This compares the
/// two for every filter a gate uses, so a reading that drifts from NUnit is caught. scripts/check-gate-listings.sh makes
/// the listings and runs this test, as part of the gate run, where the integration binaries are already built.
/// </summary>
[TestFixture]
[Explicit("Needs the listings scripts/check-gate-listings.sh makes; run that script.")]
public class GateListingAgreementTests
{
    private const string ListingsVariable = "GATE_LISTINGS";

    private static string Listings => Environment.GetEnvironmentVariable(ListingsVariable)
        ?? throw new InvalidOperationException($"{ListingsVariable} is not set; run scripts/check-gate-listings.sh");

    private static List<string> Projects => IntegrationFixtures.All.Select(f => f.Class.Project).Distinct().ToList();

    [Test]
    public void TheSourcesAndNUnitAgreeOnWhatEachGateSelects()
    {
        var differences = new List<string>();
        var filters = Directory.GetDirectories(Listings).Select(Path.GetFileName).ToList();
        Assert.That(filters, Is.SupersetOf(GateFolderAgreementTests.Engines.Select(e => $"TestCategory={e}").Append("all")));
        foreach (var filter in filters)
        {
            var listedByAnyProject = 0;
            foreach (var project in Projects)
            {
                var known = IntegrationFixtures.All.Where(f => f.Class.Project == project).ToList();
                var tests = File.ReadAllLines(Path.Join(Listings, filter, project + ".txt"))
                    .Where(l => l.StartsWith("    ", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
                listedByAnyProject += tests.Count;
                var listed = tests.Select(t => ClassOf(t, known)).ToHashSet();
                var read = known.Where(f => Selects(filter, f)).Select(f => f.Class.FullName).ToHashSet();
                differences.AddRange(listed.Except(read).Select(c => $"{filter}, {project}: NUnit lists {c}, the source reading does not"));
                differences.AddRange(read.Except(listed).Select(c => $"{filter}, {project}: the source reading has {c}, NUnit does not list it"));
            }
            if (listedByAnyProject == 0) differences.Add($"{filter}: NUnit lists no test in any project");
        }

        Assert.That(differences, Is.Empty, string.Join(Environment.NewLine, differences));
    }

    [Test]
    public void TheSourcesAndNUnitAgreeOnWhichFixturesAreExplicit()
    {
        // NUnit's discovery dump, since a listing shows an explicit test like any other.
        var nunit = Projects.SelectMany(project => XDocument.Load(Path.Join(Listings, "all", project + ".xml")).Descendants("test-suite"))
            .Where(s => (string)s.Attribute("type") == "TestFixture" && (string)s.Attribute("runstate") == "Explicit")
            .Select(s => (string)s.Attribute("classname")).Distinct();

        Assert.That(IntegrationFixtures.All.Where(f => f.Explicit).Select(f => f.Class.FullName), Is.EquivalentTo(nunit));
    }

    private static bool Selects(string filter, Fixture f) => filter.Split('=', '~') switch
    {
        ["all"] => true,
        ["TestCategory", var category] => f.Categories.Contains(category),
        ["FullyQualifiedName", var part] => f.Class.FullName.Contains(part, StringComparison.Ordinal),
        _ => throw new InvalidOperationException($"no reading for the filter '{filter}'")
    };

    // A listed test is Namespace.Class(fixture arguments).Name(arguments), and a test case's own name may hold anything.
    private static string ClassOf(string test, IEnumerable<Fixture> known) =>
        known.Select(f => f.Class.FullName)
            .Where(c => test.StartsWith(c + ".", StringComparison.Ordinal) || test.StartsWith(c + "(", StringComparison.Ordinal))
            .MaxBy(c => c.Length) ?? test;
}
