// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// What a preview would change, refuse or downgrade, and what a deploy downgraded, are read from SchemaSmith's change
/// audit. A run that could not read it treated it as not instrumented and reported "Successfully Quenched", exit 0: a
/// preview that would refuse a change passed as a CI gate, and a downgraded deploy read as complete. A preview now fails
/// the target, and a deploy ends Incomplete, each saying the audit could not be read. Here a column the read selects is
/// renamed for the test, which fails the read as a missing SELECT right would.
/// </summary>
[NonParallelizable]
public abstract class UnreadableChangeAuditSharedTests : ObjectScriptDeployFixture
{
    protected abstract string BreakTheAudit { get; }
    protected abstract string MendTheAudit { get; }

    [SetUp]
    public void MakeTheAuditUnreadable()
    {
        WritePackage("");
        Exec(BreakTheAudit);
    }

    [TearDown]
    public void MendIt() => Exec(MendTheAudit);

    [Test]
    public void APreviewThatCannotReadTheAudit_FailsTheTarget_SayingWhy()
    {
        var result = Deploy(whatIf: true, expectSuccess: false);

        Assert.That(result.Failure?.Error ?? "(the preview did not fail)",
            Does.Contain("The change audit could not be read, so this preview cannot say what the deploy would change, refuse or downgrade"));
    }

    [Test]
    public void ADeployThatCannotReadTheAudit_EndsIncomplete_SayingWhy()
    {
        var result = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(result.Audit.Where(r => r.Action == "notChecked").Select(r => r.ObjectType), Does.Contain("change audit"),
                "the deploy read as complete although its downgrades could not be read");
            Assert.That(result.Log, Has.Some.Contains("The change audit could not be read, so whether a feature this target lacks was downgraded is unknown"));
        });
    }
}
