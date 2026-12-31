// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.UnitTests;

public class TextEditsTests
{
    [Test]
    public void AnEditThatFindsNothing_FailsTheTest([Values] bool byPattern)
    {
        const string text = "[{\"x\":\"7\"}]";

        using (new NUnit.Framework.Internal.TestExecutionContext.IsolatedContext())
            Assert.That(() => byPattern ? text.EditedByPattern("\"x\":7", "\"x\":8") : text.Edited("\"x\":7", "\"x\":8"),
                Throws.InstanceOf<AssertionException>().With.Message.Contains("the text to edit holds what the test replaces"));
    }

    [Test]
    public void AnEditChangesWhatItFinds()
    {
        Assert.Multiple(() =>
        {
            Assert.That("a7 a7".Edited("a7", "a8"), Is.EqualTo("a8 a8"));
            Assert.That("a7 a7".EditedByPattern("a(7)", "b$1"), Is.EqualTo("b7 b7"));
            Assert.That("a7 a7".EditedByPattern("a7", "a8", 1), Is.EqualTo("a8 a7"));
        });
    }
}
