// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Globalization;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A bound on how long steps take that a pause of the machine cannot break: a step over it is measured once more, from the
/// start, and the second measurement has to hold the bound in every step, as one of a slow statement does not.
/// </summary>
internal static class TimeBound
{
    internal static void AssertUnder(double seconds, Func<double[]> measure)
    {
        var first = measure();
        if (first.All(s => s < seconds)) return;

        var again = measure();
        var times = $"seconds of each step: {Text(first)}; measured again: {Text(again)}";
        TestContext.Out.WriteLine(times);
        Assert.That(again, Has.All.LessThan(seconds), times);
    }

    private static string Text(double[] seconds) => string.Join(", ", seconds.Select(s => s.ToString("F1", CultureInfo.InvariantCulture)));
}
