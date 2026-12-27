// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NUnit.Framework;
using SchemaQuench.Reporting;

namespace SchemaQuench.UnitTests;

/// <summary>H3: what the summary says about destructive changes. The policy itself is tested in Schema.UnitTests.</summary>
[TestFixture]
public class DestructivePolicyTests
{
    [Test]
    public void TheSummaryListsEachChangeWithItsOutcome_AndOmitsTheSectionWhenThereAreNone()
    {
        var audit = new ChangeAuditCapture();
        audit.Record("column drop", "sales.Orders.Region", "destructive", "refused", new ChangeTarget("db01", "Shop"), estimatedRows: 1204551);
        audit.Record("table drop", "sales.Legacy", "destructive", "accepted", new ChangeTarget("db01", "Shop"));
        audit.Record("table drop", "sales.Named", "destructive", "notApplied", new ChangeTarget("db01", "Shop"));
        audit.Record("table drop", "sales.Previewed", "destructive", "wouldNotApply", new ChangeTarget("db01", "Shop"));
        audit.Record("column", "sales.Orders.Region", "dropped");

        var json = JObject.Parse(DeploymentSummaryJson.Serialize(Assemble(audit)));
        Assert.Multiple(() =>
        {
            Assert.That((string)json.SelectToken("destructive.policy"), Is.EqualTo("fail"));
            Assert.That((string)json.SelectToken("destructive.changes[0].kind"), Is.EqualTo("columnDrop"));
            Assert.That((string)json.SelectToken("destructive.changes[0].outcome"), Is.EqualTo("refused"));
            Assert.That((long)json.SelectToken("destructive.changes[0].estimatedRows"), Is.EqualTo(1204551));
            Assert.That((string)json.SelectToken("destructive.changes[0].rowSource"), Is.EqualTo("catalog"));
            Assert.That((bool)json.SelectToken("destructive.changes[1].accepted"), Is.True);
            Assert.That((string)json.SelectToken("destructive.changes[1].rowSource"), Is.EqualTo("unknown"));
            Assert.That((string)json.SelectToken("destructive.changes[1].outcome"), Is.EqualTo("applied"));
            Assert.That((string)json.SelectToken("destructive.changes[2].outcome"), Is.EqualTo("notApplied"), "named, in a step another change refused");
            Assert.That((bool)json.SelectToken("destructive.changes[2].accepted"), Is.True, "it was named all the same");
            Assert.That((string)json.SelectToken("destructive.changes[3].outcome"), Is.EqualTo("wouldNotApply"));
            Assert.That((bool)json.SelectToken("destructive.changes[3].accepted"), Is.True);
            Assert.That(((JArray)json.SelectToken("objectChanges.details")!).Count, Is.EqualTo(1), "the destructive rows are not object changes");
        });

        var none = new ChangeAuditCapture();
        none.Record("column", "sales.Orders.Region", "dropped");
        Assert.That(JObject.Parse(DeploymentSummaryJson.Serialize(Assemble(none)))["destructive"]?.Type, Is.EqualTo(JTokenType.Null));
    }

    // A released schema file never changes, so a new kind must be one the published file already takes.
    [Test]
    public void APolicyDrop_IsListedWithNoRowCount_AndThePublishedSchemaTakesIt()
    {
        var audit = new ChangeAuditCapture();
        audit.Record("policy drop", "public.orders.by_hand", "destructive", "warned", new ChangeTarget("db01", "Shop"));
        var json = DeploymentSummaryJson.Serialize(Assemble(audit));
        var published = Path.Join(DeploymentSummarySchemaTests.RepoRoot(), "docs", "end-user", "reference", "schemas", DeploymentSummarySchema.FileName);

        var change = JObject.Parse(json).SelectToken("destructive.changes[0]")!;
        Assert.Multiple(() =>
        {
            Assert.That((string)change["kind"], Is.EqualTo("policyDrop"));
            Assert.That(change["estimatedRows"]?.Type, Is.EqualTo(JTokenType.Null));
            Assert.That(JsonSchema.FromJsonAsync(File.ReadAllText(published)).GetAwaiter().GetResult().Validate(json), Is.Empty);
        });
    }

    private static DeploymentSummary Assemble(ChangeAuditCapture audit)
    {
        audit.MarkInstrumented();
        return DeploymentSummaryAssembler.Assemble("P", "SqlServer", "2.9.0", DateTime.UtcNow, DateTime.UtcNow, RunMode.Quench, RunOutcome.Success, 0,
            false, Array.Empty<TargetResult>(), new RunTiming(), Array.Empty<MigrationScriptRun>(), Array.Empty<WhatIfRun>(),
            Array.Empty<FailureRecord>(), 0, audit, destructivePolicy: "fail");
    }
}
