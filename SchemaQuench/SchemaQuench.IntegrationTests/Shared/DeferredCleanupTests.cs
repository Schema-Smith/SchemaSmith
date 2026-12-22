// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

// No database: the decision a fixture's TearDown makes about a clean-up that failed.
[Category("NoDatabase")]
public class DeferredCleanupTests
{
    [Test]
    public void AFailedCleanup_FailsAPassingTest_AndLeavesAFailingTestsOwnFailureStanding()
    {
        var cleanup = new DeferredCleanup();
        Assert.DoesNotThrow(() => cleanup.Run("Dropping x", () => throw new InvalidOperationException("server gone")),
            "the clean-up's failure is kept, not thrown over the test's own");
        var failure = new InvalidOperationException("Dropping x failed: server gone");
        Assert.Multiple(() =>
        {
            Assert.That(DeferredCleanup.Verdict(testPassed: true, failure), Does.Contain("server gone"), "a passing test is failed by it");
            Assert.That(DeferredCleanup.Verdict(testPassed: false, failure), Is.Null, "a failing test keeps its own failure");
            Assert.That(DeferredCleanup.Verdict(testPassed: true, null), Is.Null, "a clean-up that worked changes nothing");
        });
    }
}
