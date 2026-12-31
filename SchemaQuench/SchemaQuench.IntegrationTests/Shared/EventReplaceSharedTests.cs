// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A changed event is replaced only when the server takes its new definition: a refused one leaves the event that is there
/// as it was, and on.
/// </summary>
public abstract class EventReplaceSharedTests : ObjectScriptDeployFixture
{
    private const string Event = "ss_replace_event", Second = "ss_replace_later", Trial = "SchemaSmith_EventCheck";
    private const string Every = "2 YEAR", GoodBody = "SET @ss_noop = 1", BadBody = "SELEC 1";

    [SetUp]
    [TearDown]
    public void Clean()
    {
        foreach (var name in new[] { Event, Second, Trial })
        {
            Exec($"DROP EVENT IF EXISTS `{name}`");
            Exec($"DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType IN ('EVENT', 'EVENT CHECK') AND ObjectName = '{name}'");
        }
    }

    private void Declare(string body, string ends = "2037-01-01 00:00:00", string name = Event) =>
        WriteFile("Events", name + ".json", JsonConvert.SerializeObject(new { Name = name, Interval = Every, Starts = "2036-01-01 00:00:00", Ends = ends, Status = "ENABLE", Description = "kept", Definition = body }));

    private void FirstDeploy()
    {
        WritePackage("", "Events");
        Declare(GoodBody);
        Deploy();
        Assert.That(Live(), Does.Contain("ENABLED"), "set-up: the event is there and on");
    }

    private string Live(string name = Event) => Scalar("SELECT CONCAT_WS('|', EVENT_ID_TEXT, STATUS, EVENT_DEFINITION, EVENT_COMMENT, STARTS, ENDS) FROM "
        + $"(SELECT CAST(CREATED AS CHAR) AS EVENT_ID_TEXT, STATUS, EVENT_DEFINITION, EVENT_COMMENT, STARTS, ENDS FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME = '{name}') e")?.ToString();

    private long TrialsLeft() => Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME = '{Trial}'");

    [TestCase(BadBody, "2037-01-01 00:00:00")]
    [TestCase(GoodBody, "2035-01-01 00:00:00")]
    public void ADefinitionTheServerRefuses_LeavesTheEventAsItWas(string body, string ends)
    {
        FirstDeploy();
        var before = Live();
        Declare(body, ends);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Live(), Is.EqualTo(before));
            Assert.That(run.Failure?.ToString() + string.Join("\n", run.Log), Does.Contain($"refused the new definition of event `{Event}`").And.Contains("The event is unchanged"));
            Assert.That(TrialsLeft(), Is.Zero, "nothing of the attempt stays");
        });
    }

    [Test]
    public void ADefinitionTheServerTakes_ReplacesTheEvent_AndLeavesNothingElse()
    {
        FirstDeploy();
        Declare("SET @ss_noop = 2");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Live(), Does.Contain("ENABLED|SET @ss_noop = 2|kept|2036-01-01 00:00:00|2037-01-01 00:00:00"));
            Assert.That(TrialsLeft(), Is.Zero);
        });
    }

    // A run killed between the two statements of the attempt leaves its event, switched off.
    [Test]
    public void WhatAStoppedDeployLeft_IsRemovedByTheNextOne_AndNamed()
    {
        FirstDeploy();
        Exec($"CREATE EVENT `{Trial}` ON SCHEDULE EVERY 1 YEAR DISABLE DO SET @ss_noop = 9");
        Exec($"INSERT INTO SchemaSmith_ProductOwnership (ObjectType, ObjectSchema, ObjectName, ProductName, TemplateName) VALUES ('EVENT CHECK', DATABASE(), '{Trial}', '', '')");

        var preview = Deploy(whatIf: true);
        var leftByThePreview = TrialsLeft();
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(leftByThePreview, Is.EqualTo(1), "a preview changes nothing");
            Assert.That(preview.Log.Where(l => l.Contains(Trial)), Is.Empty);
            Assert.That(TrialsLeft(), Is.Zero);
            Assert.That(run.Log, Has.Exactly(1).Contains(Trial), string.Join("\n", run.Log));
            Assert.That(Live(), Does.Contain(GoodBody), "the declared event stays");
            Assert.That(MarksLeft(), Is.Zero);
        });
    }

    private long MarksLeft() => Count("SELECT COUNT(*) FROM SchemaSmith_ProductOwnership WHERE ObjectType = 'EVENT CHECK'");

    [TestCase(GoodBody)]
    [TestCase(BadBody)]
    public void AUsersEventOfTheChecksName_IsNeverDropped(string firstChange)
    {
        FirstDeploy();
        Declare(firstChange.Replace("1", "3"));
        Deploy(expectSuccess: firstChange == GoodBody);
        Assert.That(MarksLeft(), Is.Zero, "an attempt that is over leaves nothing that claims the name");
        Declare(GoodBody);
        Deploy();
        Exec($"CREATE EVENT `{Trial}` ON SCHEDULE EVERY 1 YEAR DISABLE DO SET @ss_noop = 9");
        var users = Live(Trial);

        Deploy();
        var afterAnUnchangedDeploy = Live(Trial);
        var before = Live();
        Declare("SET @ss_noop = 2");
        var run = Deploy(expectSuccess: false);
        var preview = Deploy(expectSuccess: false, whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(users, Is.Not.Null, "set-up");
            Assert.That(afterAnUnchangedDeploy, Is.EqualTo(users));
            Assert.That(Live(Trial), Is.EqualTo(users));
            Assert.That(Live(), Is.EqualTo(before));
            foreach (var each in new[] { run, preview })
                Assert.That(each.Failure?.ToString() + string.Join("\n", each.Log), Does.Contain(Trial).And.Contains("no deploy left"));
        });
    }

    [Test]
    public void AnEventAfterTheRefusedOne_StaysToo()
    {
        FirstDeploy();
        Declare(GoodBody, name: Second);
        Deploy();
        Declare(BadBody);
        Declare("SET @ss_noop = 2", name: Second);

        Deploy(expectSuccess: false);

        Assert.That(Live(Second), Does.Contain("ENABLED"));
    }
}
