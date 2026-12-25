// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using NUnit.Framework;

namespace Schema.UnitTests;

// scripts/gate-inputs.json decides which local gate a change reaches, and the pre-push hook refuses a push while a gate
// it reaches has not passed. A tracked file in no group would let a change to it skip every gate.
[TestFixture]
public class GateInputsTests
{
    private static string Ledger => Path.Join(RepoSources.Root, "scripts", "gate_ledger.py");

    [Test]
    public void EveryTrackedFile_FeedsAGate_OrIsListedAsFeedingNone()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "check-map");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // A change to one engine's scripts reaches only that engine's gates; shared code reaches all; docs reach the unit gate alone.
    [Test]
    public void TheMap_ScopesEachChangeToTheGatesItCanAffect()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // Which changed files make a gate stale, so a stale gate can be traced to the edit that reached it.
    [Test]
    public void Why_NamesTheChangedInputsSinceTheGateLastPassed()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest-why");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // The quick look at an engine's oldest and newest version before a long sweep: a fixture it fails to pick, or a run that
    // tested nothing, would read as green.
    [Test]
    public void ChangedTests_ArePicked_AndARunThatTestedNothingFails()
    {
        var (exit, output) = CiTestedPathsTests.Python(Path.Join(RepoSources.Root, "scripts", "changed_tests.py"), "selftest");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // A push to main or to a branch with an open pull request needs every gate it reaches; a backup push to any other
    // branch needs the pre-test checks only. When whether a pull request is open cannot be read, the full record is asked.
    [Test]
    public void APush_NeedsTheFullGateRecord_OnlyForMainOrABranchWithAnOpenPullRequest()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest-push-scope");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // A sweep appends its result to a tracked file, and every sweep after it was then refused a start.
    [Test]
    public void ASweepsOwnRecord_DoesNotUndoThePreTest()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest-records");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // The floor sweep takes most of a day: a band that passed on these inputs counts when the sweep is run again, and one
    // that passed on others, or belongs to another gate, does not.
    [Test]
    public void ABandsPass_CountsOnlyForItsGateAndTheInputsItRanOn()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest-bands");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    // status reads which gates have passed on a tree without recording anything, so a pass measured on another machine
    // can be checked before and after it is recorded here.
    [Test]
    public void Status_ShowsEachGateAsMatchOrStale_AndThePreTestMarker()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest-status");
        Assert.That(exit, Is.EqualTo(0), output);
    }
}
