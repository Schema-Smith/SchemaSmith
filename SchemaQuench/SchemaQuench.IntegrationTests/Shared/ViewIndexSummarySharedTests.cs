// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Configuration;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An index made by hand on a view the package declares: the deployment summary says whether it was kept or went, and that
/// is what the database shows.
/// </summary>
public abstract class ViewIndexSummarySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "ViewIndexSummaryProduct";
    protected const string Prefix = "vis";
    protected const string HandMade = Prefix + "_by_hand";

    protected virtual IReadOnlyDictionary<string, string> EngineSettings => new Dictionary<string, string>();
    protected abstract void WriteView(string definitionTail = "", string clusteredKey = "id");
    protected abstract void DropObjects();
    protected abstract void MakeTheIndexByHand();
    protected abstract bool TheIndexIsThere();

    [SetUp]
    public void StartClean() => DropObjects();

    // Runs before the fixture leaves the database the test used.
    [TearDown]
    public void LeaveNothing() => DropObjects();

    protected void DeployThenMakeTheIndexByHand()
    {
        WriteView();
        var first = RunDrift("", EngineSettings);
        Assert.That(first.ExitCode, Is.Zero, "setup: " + first.Describe());
        MakeTheIndexByHand();
    }

    protected JObject Run(bool preventDrop, bool preview = false)
    {
        var run = RunDrift(preview ? "--WhatIf" : "", new Dictionary<string, string>(EngineSettings) { [SettingsKeys.PreventDrop] = preventDrop ? "true" : "false" });
        Assert.That(run.ExitCode, Is.Zero, run.Describe());
        return JObject.Parse(run.SummaryJson);
    }

    private static string[] Changes(JObject summary, string action) =>
        summary.SelectToken("objectChanges.details")!.Where(d => (string)d["objectType"] == "index" && (string)d["action"] == action)
            .Select(d => (string)d["objectName"]).Where(n => n.Contains(HandMade)).ToArray();

    private static string[] Kept(JObject summary) =>
        (summary.SelectToken("preventDrop.wouldDrop") ?? new JArray()).Select(d => (string)d["objectName"]).Where(n => n.Contains(HandMade)).ToArray();

    [Test]
    public void PreventDrop_KeepsTheIndex_AndTheSummaryListsIt()
    {
        DeployThenMakeTheIndexByHand();
        var summary = Run(preventDrop: true);

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.True);
            Assert.That(Kept(summary), Has.Length.EqualTo(1), summary.ToString());
            Assert.That(Changes(summary, "dropped"), Is.Empty);
        });
    }

    [Test]
    public void WithoutPreventDrop_TheIndexGoes_AndTheSummaryCountsIt()
    {
        DeployThenMakeTheIndexByHand();
        var preview = Run(preventDrop: false, preview: true);
        var summary = Run(preventDrop: false);

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.False);
            AssertCounted(preview, "wouldDrop");
            AssertCounted(summary, "dropped");
        });
    }

    [Test]
    public void AChangedViewTakesTheIndexWithIt_AndTheSummaryCountsIt([Values] bool preventDrop)
    {
        DeployThenMakeTheIndexByHand();
        WriteView(definitionTail: " WHERE id > 0");
        AssertTheIndexGoes(preventDrop);
    }

    protected void AssertTheIndexGoes(bool preventDrop)
    {
        var preview = Run(preventDrop, preview: true);
        var summary = Run(preventDrop);
        var again = Run(preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.False);
            AssertCounted(preview, "wouldDrop");
            AssertCounted(summary, "dropped");
            Assert.That(Kept(preview).Concat(Kept(summary)), Is.Empty, "it was not kept");
            Assert.That((int)again.SelectToken("objectChanges.dropped.indexes")!, Is.Zero, "a second deploy: " + again.SelectToken("objectChanges.details"));
        });
    }

    private static void AssertCounted(JObject summary, string action)
    {
        Assert.That(Changes(summary, action), Has.Length.EqualTo(1), $"{action}: {summary.SelectToken("objectChanges.details")}");
        Assert.That((int)summary.SelectToken("objectChanges.dropped.indexes")!, Is.Positive, action);
    }
}
