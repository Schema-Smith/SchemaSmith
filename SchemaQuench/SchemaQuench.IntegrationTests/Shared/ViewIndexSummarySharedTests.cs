// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Configuration;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An index the package does not declare, on a view it does: one made by hand is DropUnknownIndexes', one the product made
/// is DropIndexesRemovedFromProduct's, as on a table. The deployment summary says what the database shows.
/// </summary>
public abstract class ViewIndexSummarySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "ViewIndexSummaryProduct";
    protected const string Prefix = "vis";
    protected const string HandMade = Prefix + "_by_hand";

    protected virtual IReadOnlyDictionary<string, string> EngineSettings => new Dictionary<string, string>();
    protected abstract void WriteView(string definitionTail = "", string clusteredKey = "id", string columns = "id, a, c", bool withSecond = true);
    protected abstract void DropObjects();
    protected abstract void MakeTheIndexByHand();
    protected abstract bool TheIndexIsThere(string name = HandMade);
    protected abstract void ForgetWhoMadeTheIndexes();
    protected abstract void RecordTheIndexForAnotherProduct();
    protected const string Second = Prefix + "_second";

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

    private List<string> _log = [];
    protected IReadOnlyList<string> Log => _log;

    protected JObject Run(bool preventDrop = false, bool preview = false, params string[] settings)
    {
        var all = new Dictionary<string, string>(EngineSettings) { [SettingsKeys.PreventDrop] = preventDrop ? "true" : "false" };
        foreach (var setting in settings) all[setting.Split('=')[0]] = setting.Split('=')[1];
        var run = RunDrift(preview ? "--WhatIf" : "", all);
        Assert.That(run.ExitCode, Is.Zero, run.Describe());
        _log = run.Log;
        return JObject.Parse(run.SummaryJson);
    }

    private static string[] Changes(JObject summary, string action, string name = HandMade) =>
        summary.SelectToken("objectChanges.details")!.Where(d => (string)d["objectType"] == "index" && (string)d["action"] == action)
            .Select(d => (string)d["objectName"]).Where(n => n.Contains(name)).ToArray();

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
    public void ByDefault_TheIndexStays()
    {
        DeployThenMakeTheIndexByHand();
        var preview = Run(preview: true);
        var summary = Run();

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.True);
            Assert.That(Changes(preview, "wouldDrop").Concat(Changes(summary, "dropped")).Concat(Kept(summary)), Is.Empty);
        });
    }

    [Test]
    public void ADeclaredIndexThatLeavesThePackage_FollowsItsOwnSetting()
    {
        WriteView();
        Run();
        WriteView(withSecond: false);

        Run(settings: "DropIndexesRemovedFromProduct=false");
        var kept = TheIndexIsThere(Second);
        var summary = Run();

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.True, "kept with the setting off");
            Assert.That(TheIndexIsThere(Second), Is.False, "a later deploy with the setting on still knows it as the product's");
            Assert.That(Changes(summary, "dropped", Second), Has.Length.EqualTo(1));
        });
    }

    // What a release that did not record them left: an index the package still declares is recorded from now on, one that
    // left it in the same deploy cannot be told from one made by hand.
    [Test]
    public void AnEarlierReleasesIndexes_AreRecordedWhileDeclared()
    {
        WriteView();
        Run();
        ForgetWhoMadeTheIndexes();
        Run();
        WriteView(withSecond: false);
        Run();
        Assert.That(TheIndexIsThere(Second), Is.False, "declared in the deploy before, so recorded");

        WriteView();
        Run();
        ForgetWhoMadeTheIndexes();
        WriteView(withSecond: false);
        Run();
        Assert.That(TheIndexIsThere(Second), Is.True, "never recorded, so kept");
    }

    [Test]
    public void AnIndexRecordedForAnotherProduct_Stays()
    {
        DeployThenMakeTheIndexByHand();
        RecordTheIndexForAnotherProduct();
        Run(settings: "DropUnknownIndexes=true");
        Assert.That(TheIndexIsThere(), Is.True);
    }

    [Test]
    public void WithDropUnknownIndexes_TheIndexGoes_AndTheSummaryCountsIt()
    {
        DeployThenMakeTheIndexByHand();
        var preview = Run(preview: true, settings: "DropUnknownIndexes=true");
        var summary = Run(settings: "DropUnknownIndexes=true");

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.False);
            AssertCounted(preview, "wouldDrop");
            AssertCounted(summary, "dropped");
        });
    }

    [Test]
    public void AChangedView_GetsTheIndexBack([Values] bool preventDrop)
    {
        DeployThenMakeTheIndexByHand();
        WriteView(definitionTail: " WHERE id > 0");
        AssertTheIndexComesBack(preventDrop);
    }

    [Test]
    public void AChangedView_WithDropUnknownIndexes_TakesTheIndexWithIt_AndTheSummaryCountsIt()
    {
        DeployThenMakeTheIndexByHand();
        WriteView(definitionTail: " WHERE id > 0");
        var preview = Run(preview: true, settings: "DropUnknownIndexes=true");
        var summary = Run(settings: "DropUnknownIndexes=true");

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.False);
            AssertCounted(preview, "wouldDrop");
            AssertCounted(summary, "dropped");
        });
    }

    [Test]
    public void AChangedViewWithoutAColumnOfTheIndex_LosesIt_WithAWarning_AndTheSummaryCountsIt()
    {
        DeployThenMakeTheIndexByHand();
        WriteView(columns: "id, a");
        var preview = Run(preview: true);
        var summary = Run();
        var warnings = _log.Where(l => l.Contains(HandMade) && l.Contains("could not be made again")).ToArray();
        var again = Run();

        Assert.Multiple(() =>
        {
            Assert.That(TheIndexIsThere(), Is.False);
            AssertCounted(preview, "wouldDrop");
            AssertCounted(summary, "dropped");
            Assert.That(warnings, Has.Length.EqualTo(1), string.Join("\n", _log));
            Assert.That(TheIndexIsThere(Second), Is.True, "the view and its declared indexes are there");
            Assert.That((int)again.SelectToken("objectChanges.dropped.indexes")!, Is.Zero, "a second deploy: " + again.SelectToken("objectChanges.details"));
        });
    }

    protected void AssertTheIndexComesBack(bool preventDrop)
    {
        var before = TheIndexAsMade();
        var preview = Run(preventDrop, preview: true);
        var summary = Run(preventDrop);
        var after = TheIndexAsMade();
        Run(preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Not.Empty.And.EqualTo(before), "the same index");
            Assert.That(TheIndexIsThere(), Is.True, "after another deploy too");
            Assert.That(Changes(preview, "wouldDrop").Concat(Changes(summary, "dropped")), Is.Empty);
            Assert.That((Kept(preview).Length, Kept(summary).Length), Is.EqualTo(preventDrop ? (1, 1) : (0, 0)));
        });
    }

    protected abstract string TheIndexAsMade();

    private static void AssertCounted(JObject summary, string action)
    {
        Assert.That(Changes(summary, action), Has.Length.EqualTo(1), $"{action}: {summary.SelectToken("objectChanges.details")}");
        Assert.That((int)summary.SelectToken("objectChanges.dropped.indexes")!, Is.Positive, action);
    }
}
