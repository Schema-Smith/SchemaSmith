// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[TestFixture]
public class NewDefinitionCheckTests : NewDefinitionCheckSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "NewDefinitionCheckProduct";

    [Test]
    public void AnAccountThatCannotLock_IsToldBeforeTheScriptRuns_AndWhenTheTriggerIsGone()
    {
        var run = DeployAnUnknownColumnWithoutTheLockRight(out _);

        var warned = run.Log.FindIndex(l => l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains("trigger `ndc_g`") && l.Contains("GRANT LOCK TABLES"));
        var gone = run.Log.FindIndex(l => l.Contains("trigger `ndc_g` is gone"));
        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.Null, "set-up: MySQL reads the columns only when it creates the trigger");
            Assert.That(warned, Is.GreaterThanOrEqualTo(0), string.Join("\n", run.Log));
            Assert.That(run.Log.Count(l => l.Contains("GRANT LOCK TABLES")), Is.EqualTo(1));
            Assert.That(gone, Is.GreaterThan(warned), string.Join("\n", run.Log));
        });
    }
}
