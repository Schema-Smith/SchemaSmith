// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace SchemaQuench.IntegrationTests.Shared;

// A clean-up in a finally that throws replaces the test's own exception, so a red reports the clean-up's error instead of
// what failed. Run it here instead: its failure is written to the test's output and kept, and ThrowIfTestPassed (from the
// fixture's TearDown) fails the test with it only when the test itself passed.
public sealed class DeferredCleanup
{
    private Exception _failure;

    public void Run(string what, Action cleanup)
    {
        try
        {
            cleanup();
        }
        // What a clean-up's connection and statements throw: the server refusing or dropping it, a pool that times out.
        catch (System.Data.Common.DbException e)
        {
            Keep(what, e);
        }
        catch (InvalidOperationException e)
        {
            Keep(what, e);
        }
        catch (TimeoutException e)
        {
            Keep(what, e);
        }
    }

    private void Keep(string what, Exception e)
    {
        TestContext.Out.WriteLine($"{what} failed: {e}");
        _failure ??= new InvalidOperationException($"{what} failed: {e.Message}", e);
    }

    public void ThrowIfTestPassed()
    {
        var failure = _failure;
        _failure = null;
        var verdict = Verdict(TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Passed, failure);
        if (verdict != null) Assert.Fail(verdict);
    }

    internal static string Verdict(bool testPassed, Exception failure) =>
        failure != null && testPassed ? $"The test passed, but its clean-up did not: {failure.Message}" : null;
}
