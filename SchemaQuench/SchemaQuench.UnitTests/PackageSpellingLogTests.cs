// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using log4net;
using NSubstitute;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

public class PackageSpellingLogTests
{
    [Test]
    public void AFileThatIsNotApplied_IsAWarning_AndOneReadUnderAnotherSpellingIsNot()
    {
        var log = Substitute.For<ILog>();
        ProductQuench.LogSpellings(log, [new LoadNotice("c", "l", "read"), new LoadNotice("c", "l", "not read", NotApplied: true)]);
        log.Received(1).Info("read");
        log.Received(1).Warn("not read");
        Assert.That(log.ReceivedCalls(), Has.Exactly(2).Items);
    }
}
