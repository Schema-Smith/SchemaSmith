// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using NUnit.Framework;

namespace Schema.UnitTests;

// The local gate enforces CI's coverage thresholds on a full run. An engine-subset run misses the other engines' code
// paths, so it reports without failing; a full run that could not produce the merged report fails, since a gate that
// skipped the check would record a pass CI may not give.
[TestFixture]
public class CoverageGateTests
{
    private static string Checker => Path.Join(RepoSources.Root, "scripts", "check-coverage-thresholds.py");

    [Test]
    public void AFullRun_FailsBelowAThreshold_AnEngineSubsetRun_OnlyReports()
    {
        var (exit, output) = CiTestedPathsTests.Python(Checker, "selftest");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    [Test]
    public void TheGate_PassesItsEngineSubset_AndNeverAsksForReportOnly()
    {
        var gate = File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "run-gate.sh"));
        Assert.That(gate, Does.Contain("check-coverage-thresholds.py"), "the gate reads CI's thresholds");
        Assert.That(gate, Does.Contain("--partial-engines"), "an engine-subset run says so, and is reported, not enforced");
        Assert.That(gate, Does.Not.Contain("--report-only"), "a full run enforces the thresholds");
    }
}
