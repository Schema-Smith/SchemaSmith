// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NUnit.Framework;
using Schema.Domain;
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

    // The audit names every change a step set out to make; after a failure, only the catalog knows which were made.
    [Test]
    public void AfterAFailedStep_ADropIsReportedByWhatTheCatalogSays()
    {
        static ChangeAuditRow Row(string type, string name, string mode, string detail = null) => new(type, name, "destructive", mode, Detail: detail);
        var rows = new List<ChangeAuditRow>
        {
            Row("table drop", "dbo.Made", "warned"), Row("table drop", "dbo.Kept", "warned"), Row("table drop", "dbo.Named", "accepted"),
            Row("column drop", "dbo.T.Kept", "allowed", "foreign key dbo.C.FK"), Row("column drop", "dbo.T.Unread", "accepted"),
            Row("table drop", "dbo.Hooked", "warned", "SchemaSmith.CustomTableDrop"), Row("type change", "dbo.T.Type", "accepted", "INT -> TINYINT"),
            new("table", "[dbo].[Made]", "dropped"), new("table", "[dbo].[Kept]", "dropped"), new("column", "[dbo].[T].[Kept]", "dropped"),
            new("column", "[dbo].[T].[Other]", "dropped"),
        };
        var judged = DestructiveLog.OfAFailedStep(Platform.SqlServer, "Shop", rows, r => r.ObjectName switch
        {
            "dbo.Made" => false,
            "dbo.T.Unread" => null,
            "dbo.Hooked" or "dbo.T.Type" => throw new InvalidOperationException("the catalog cannot answer for it"),
            _ => true,
        });
        var audit = new ChangeAuditCapture();
        foreach (var row in judged) audit.Record(row, new ChangeTarget("db01", "Shop"));
        var json = JObject.Parse(DeploymentSummaryJson.Serialize(Assemble(audit)));
        var log = DestructiveLog.Lines("[Shop]", judged).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(json.SelectToken("destructive.changes")!.Select(c => $"{c["objectName"]} {c["outcome"]} {(bool)c["accepted"]}"), Is.EqualTo(new[]
            {
                "dbo.Made applied False", "dbo.Kept notApplied False", "dbo.Named notApplied True", "dbo.T.Kept notApplied False",
                "dbo.T.Unread unknown False", "dbo.Hooked unknown False", "dbo.T.Type unknown False",
            }));
            Assert.That(json.SelectToken("objectChanges.details")!.Select(d => (string)d["objectName"]), Is.EqualTo(new[] { "[dbo].[Made]", "[dbo].[T].[Other]" }));
            Assert.That((int)json.SelectToken("objectChanges.dropped.tables"), Is.EqualTo(1));
            Assert.That(log.Where(l => l.Line.Contains("dropped")).Select(l => l.Line), Has.Exactly(1).Items.And.All.Contains("dbo.Made"));
            Assert.That(log.Where(l => l.Line.Contains("is not known")).Select(l => l.Warn), Is.EqualTo(new[] { true, true, true }));
            Assert.That(log.Where(l => l.Line.Contains("is not known")).Select(l => l.Line), Has.All.Contains("Check the object in the database."));
            Assert.That(DeploymentSummaryText.Render(Assemble(audit)), Does.Contain("dbo.Kept: table drop -- notApplied").And.Contain("dbo.T.Unread: column drop -- unknown").And.Contain("dbo.Made: table dropped -- applied"));
        });
    }

    // On the MySQL family the change rows do not name the database, and the destructive ones do.
    [Test]
    public void AfterAFailedStep_OnMySql_TheKeptTableIsNotCountedAsDropped()
    {
        var rows = new List<ChangeAuditRow> { new("table drop", "shop.gone", "destructive", "warned"), new("table", "gone", "dropped") };
        Assert.That(DestructiveLog.OfAFailedStep(Platform.MariaDb, "shop", rows, _ => true).Select(r => $"{r.ObjectName} {r.Mode}"), Is.EqualTo(new[] { "shop.gone stillThere" }));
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
