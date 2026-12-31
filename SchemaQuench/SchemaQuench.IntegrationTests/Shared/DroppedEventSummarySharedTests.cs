// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Configuration;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>An event a deploy drops is counted in the deployment summary, and one it only looked at is not.</summary>
public abstract class DroppedEventSummarySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "DroppedEventSummaryProduct";
    private static readonly string[] Events = ["des_one", "des_two", "des_kept"];

    [SetUp]
    [TearDown]
    public void DropEvents()
    {
        foreach (var name in Events) Exec($"DROP EVENT IF EXISTS `{MainDb}`.`{name}`");
    }

    private static JToken Dropped(DriftRun run) => JObject.Parse(run.SummaryJson).SelectToken("objectChanges.dropped");
    private long LiveEvents() => Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{MainDb}' AND EVENT_NAME LIKE 'des\\_%'");

    [Test]
    public void EventsRemovedFromTheProduct_AreCountedAsDropped()
    {
        var settings = new Dictionary<string, string> { [SettingsKeys.DropEventsRemovedFromProduct] = "true" };
        WritePackage("", "Events");
        foreach (var name in Events)
            WriteFile("Events", name + ".json", $$"""{ "Name": "{{name}}", "ScheduleType": "EVERY", "Interval": "1 DAY", "Status": "DISABLE", "Definition": "SELECT 1" }""");
        var first = RunDrift("", settings);
        Assert.That(LiveEvents(), Is.EqualTo(3), "setup: " + first.Describe());
        foreach (var name in new[] { "des_one", "des_two" }) File.Delete(Path.Join(TemplateDir, "Events", name + ".json"));

        var preview = RunDrift("--WhatIf", settings);
        var deploy = RunDrift("", settings);
        var again = RunDrift("", settings);

        Assert.Multiple(() =>
        {
            Assert.That(LiveEvents(), Is.EqualTo(1));
            Assert.That((int?)Dropped(first)["other"], Is.Zero, "the first deploy drops nothing");
            Assert.That((int?)Dropped(preview)["other"], Is.EqualTo(2), "preview: " + preview.SummaryJson);
            Assert.That((int?)Dropped(deploy)["other"], Is.EqualTo(2), "deploy: " + deploy.SummaryJson);
            Assert.That((int?)Dropped(again)["other"], Is.Zero, "the second deploy drops nothing");
        });
    }
}
