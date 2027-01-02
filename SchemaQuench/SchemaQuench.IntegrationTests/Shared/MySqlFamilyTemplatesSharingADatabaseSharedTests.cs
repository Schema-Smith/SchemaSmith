// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace SchemaQuench.IntegrationTests.Shared;

// #858: with DropEventsRemovedFromProduct on, an event belongs to the product while any of its templates declares it in
// that database, as a table does.
public abstract class MySqlFamilyTemplatesSharingADatabaseSharedTests : TemplatesSharingADatabaseSharedTests
{
    private readonly Dictionary<string, string[]> _events = [];
    private bool _dropEvents;

    protected override (string Name, string Value)[] Settings => _dropEvents ? [("DropEventsRemovedFromProduct", "true")] : [];

    [SetUp]
    public void NoEvents()
    {
        _events.Clear();
        _dropEvents = false;
    }

    [Test]
    public void TheEventsOfTwoTemplates_AreLeftAlone_AlsoByATemplateThatDeclaresNone()
    {
        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]), ("Scripts", []));
        Assert.That((EventExists("ev_m"), EventExists("ev_t")), Is.EqualTo((true, true)), "a template drops no event another one declares");

        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]), ("Scripts", []));
        Assert.Multiple(() =>
        {
            Assert.That((EventExists("ev_m"), EventExists("ev_t")), Is.EqualTo((true, true)));
            Assert.That(ProgressNaming(" event `"), Is.Empty, "nothing changed, so no event is dropped or created again");
        });
    }

    [Test]
    public void AnEventMovedToAnotherTemplate_IsNotDroppedAndCreatedAgain()
    {
        DeployEvents("v1", ("Main", ["ev_m", "ev_t"]), ("Tenant", []));

        DeployEvents("v2", ("Main", ["ev_m"]), ("Tenant", ["EV_T"]));

        Assert.Multiple(() =>
        {
            Assert.That((EventExists("ev_m"), EventExists("ev_t")), Is.EqualTo((true, true)));
            Assert.That(ProgressNaming("Drop event"), Is.Empty);
        });
    }

    [Test]
    public void AnEventNoTemplateDeclaresAnyMore_IsStillDropped()
    {
        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t", "ev_gone"]));

        DeployEvents("v2", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]));

        Assert.That((EventExists("ev_m"), EventExists("ev_t"), EventExists("ev_gone")), Is.EqualTo((true, true, false)));
    }

    [Test]
    public void ARunScopedToOneTemplate_LeavesTheOtherTemplatesEvents()
    {
        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]));

        Deploy("v1", templates: ["Main"], ("Main", []), ("Tenant", []));

        Assert.That((EventExists("ev_m"), EventExists("ev_t")), Is.EqualTo((true, true)));
    }

    [Test]
    public void TheEventsOfATemplateThatMayMatchNoDatabase_AreKept_AndTheRunNamesThem()
    {
        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]));
        MayMatchNothing("Tenant");

        DeployEvents("v2", ("Main", ["ev_m"]), ("Tenant", ["ev_t", "ev_new"]));

        Assert.Multiple(() =>
        {
            Assert.That((EventExists("ev_m"), EventExists("ev_t")), Is.EqualTo((true, true)));
            Assert.That(WarningsNaming("matched no database"), Has.Count.EqualTo(1).And.All.Contains("event").And.All.Contains("ev_t").And.All.Not.Contains("ev_new"));
        });
    }

    [Test]
    public void AnEventNamedWithAVersionToken_IsKeptByTheOtherTemplate()
    {
        DeployEvents("v1", ("Main", ["ev_{{ServerMajorVersion}}"]), ("Tenant", ["ev_t"]));

        Assert.That(Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{Db}'")), Is.EqualTo(2));
    }

    // The line tells the reader to drop by hand an event that left the package, which this one has not.
    [Test]
    public void AnotherTemplatesEvent_RecordedInAnotherSpellingOfTheProduct_IsNotCalledLeftOver()
    {
        DeployEvents("v1", ("Main", ["ev_m"]), ("Tenant", ["ev_t"]));
        Exec(Db, "UPDATE SchemaSmith_ProductOwnership SET ProductName = UPPER(ProductName) WHERE ObjectType = 'EVENT' AND ObjectName = 'ev_t'");

        Deploy("v1", templates: ["Main"], ("Main", []), ("Tenant", []));

        Assert.That(ProgressNaming("Kept event"), Is.Empty);
    }

    private void DeployEvents(string version, params (string Template, string[] Events)[] layout)
    {
        _dropEvents = true;
        _events.Clear();
        foreach (var (template, events) in layout) _events[template] = events;
        Deploy(version, Array.ConvertAll(layout, l => (l.Template, Array.Empty<string>())));
    }

    protected override void WriteMore(string template, string templateFolder)
    {
        if (!_events.TryGetValue(template, out var events) || events.Length == 0) return;
        Directory.CreateDirectory(Path.Join(templateFolder, "Events"));
        foreach (var name in events)
            File.WriteAllText(Path.Join(templateFolder, "Events", $"{name}.json"),
                $$"""{ "Name": "{{name}}", "ScheduleType": "EVERY", "Interval": "1 DAY", "Status": "DISABLE", "Definition": "SELECT 1" }""");
    }

    private bool EventExists(string name) => Convert.ToInt32(Scalar(Db,
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{Db}' AND LOWER(EVENT_NAME) = '{name}'")) > 0;
}
