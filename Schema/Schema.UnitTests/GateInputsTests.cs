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

    // A change to one engine's scripts reaches only that engine's gates; shared code reaches all; docs reach none.
    [Test]
    public void TheMap_ScopesEachChangeToTheGatesItCanAffect()
    {
        var (exit, output) = CiTestedPathsTests.Python(Ledger, "selftest");
        Assert.That(exit, Is.EqualTo(0), output);
    }
}
