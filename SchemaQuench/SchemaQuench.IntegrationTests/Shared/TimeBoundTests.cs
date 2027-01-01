// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

[TestFixture]
[Category("NoDatabase")]
public class TimeBoundTests
{
    private static int Measured(params double[][] times)
    {
        var left = new Queue<double[]>(times);
        TimeBound.AssertUnder(10, left.Dequeue);
        return times.Length - left.Count;
    }

    [Test]
    public void StepsUnderTheBound_AreMeasuredOnce() => Assert.That(Measured([5, 9.9], [5, 5]), Is.EqualTo(1));

    [Test]
    public void AStepOverTheBoundOnlyOnce_Passes() => Assert.That(Measured([11.1, 4], [5, 9]), Is.EqualTo(2));

    [Test]
    public void AnotherStepOverTheBoundTheSecondTime_Fails() => Assert.That(() => Measured([11.1, 4], [5, 12]), Throws.TypeOf<AssertionException>());

    [Test]
    public void AStepOverTheBoundBothTimes_Fails_WithBothTimes() =>
        Assert.That(() => Measured([5, 11.1], [5, 10.4]), Throws.TypeOf<AssertionException>().With.Message.Contains("seconds of each step: 5.0, 11.1; measured again: 5.0, 10.4"));
}
