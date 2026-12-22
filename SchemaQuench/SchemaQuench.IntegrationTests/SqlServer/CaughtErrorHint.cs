// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// SQL Server sends a refused constraint or index as two errors, the cause and then 1750 "See previous errors", and a
/// CATCH sees only the second. The re-raised message names the step and the possible causes instead.
/// </summary>
internal static class CaughtErrorHint
{
    public static void AssertNamesTheStepAndTheCauses(FailureRecord failure, IEnumerable<string> log, string step)
    {
        Assert.That(failure, Is.Not.Null, "the deploy must stop: " + string.Join(" | ", log));
        var error = failure?.Error ?? "";
        Assert.That(error, Does.Contain("Msg 1750"), "the engine's own error is kept");
        Assert.That(error, Does.Contain($"while applying {step}"), "the step that was running is named");
        Assert.That(error, Does.Contain("Possible causes:"), "the causes the earlier message would have named are listed");
    }
}
