// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The package removes a column that a generated column reads. Declared as it was, the generated column cannot stay: the
/// preview says that the deploy would refuse, and the deploy does, before anything changes. Made by hand, it
/// is a column the package does not declare, and judged as one.
/// </summary>
[NonParallelizable]
public abstract class GeneratedOverRemovedColumnSharedTests : ObjectScriptDeployFixture
{
    protected const string Table = "gor_t";
    // Comes before the other in every order a step takes tables in.
    private const string Sibling = "gor_a";
    protected override string ProductName => "GeneratedOverRemovedColumnProduct";

    protected virtual string SchemaJson => "";
    protected virtual string SchemaPrefix => "";
    protected virtual string PrimaryKeyName => "PRIMARY";
    protected abstract string GeneratedJson(string expression);
    protected abstract string AddGeneratedByHand { get; }

    private string ColumnCountSql => $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{Table}' AND COLUMN_NAME IN ('tag', 'tag_x')";

    [SetUp]
    [TearDown]
    public void Clean() => TransientRetry.Run(() => Exec($"DROP TABLE IF EXISTS {Table}, {Sibling}"));

    private void WriteTable(bool withTag, string expression = null) => WriteFile("Tables", "gor_t.json", $$"""
        { {{SchemaJson}} "Name": "{{Table}}",
          "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "other", "DataType": "int", "Nullable": true }
            {{(withTag ? """, { "Name": "tag", "DataType": "int", "Nullable": true }""" : "")}}
            {{(expression == null ? "" : ", " + GeneratedJson(expression))}} ],
          "Indexes": [ { "Name": "{{PrimaryKeyName}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """);

    private void WriteSibling(bool withSpare) => WriteFile("Tables", "gor_a.json", $$"""
        { {{SchemaJson}} "Name": "{{Sibling}}",
          "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }{{(withSpare ? """, { "Name": "spare", "DataType": "int", "Nullable": true }""" : "")}} ] }
        """);

    private static string Log(DeployResult run) => run.Failure?.Error + " | " + string.Join(" | ", run.Log);

    [Test]
    public void DeclaredAsItWas_TheDeployRefuses_AndThePreviewSaysSo()
    {
        WritePackage("");
        WriteSibling(withSpare: true);
        WriteTable(withTag: true, "tag * 2");
        Deploy();
        WriteSibling(withSpare: false);
        WriteTable(withTag: false, "tag * 2");

        var preview = Deploy(whatIf: true, expectSuccess: false);
        var whole = RunDrift("--WhatIf");
        var drift = RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" });
        var deploy = Deploy(expectSuccess: false);
        const string both = @"column \S*gor_t\.tag is no longer in the package, but (generated|computed) column tag_x, which the package declares, reads it";

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log.Count(l => l.StartsWith("WARN") && Regex.IsMatch(l, "Would refuse the column change: " + both)), Is.EqualTo(1), Log(preview));
            Assert.That(preview.Audit.Count(r => r is { Action: "wouldRefuse", ObjectType: "column" } && r.ObjectName.Replace("[", "").Replace("]", "").EndsWith("gor_t.tag")), Is.EqualTo(1), preview.DescribeAudit());
            Assert.That(preview.Audit.Any(r => r.Action == "wouldDrop" && r.ObjectName.Contains(Sibling)), Is.True, "the rest is listed before the preview ends; " + preview.DescribeAudit());
            Assert.That(whole.ExitCode, Is.EqualTo(2), whole.Describe());
            Assert.That(whole.SummaryJson, Does.Contain("\"wouldRefuse\"").And.Contain("reads it"), "the summary names the refusal and says why");
            Assert.That(drift.ExitCode, Is.EqualTo(5), "a drift check counts the change; " + drift.Describe());
            Assert.That(deploy.Failure, Is.Not.Null);
            Assert.That(Log(deploy), Does.Match(both));
            Assert.That(Count(ColumnCountSql), Is.EqualTo(2), "both columns stay");
            Assert.That(Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{Sibling}' AND COLUMN_NAME = 'spare'"), Is.EqualTo(1), "nothing changed before the refusal");
        });
    }

    [Test]
    public void RemovedOnItsOwn_TheGeneratedColumnIsDropped()
    {
        WritePackage("");
        WriteTable(withTag: true, "tag * 2");
        Deploy();
        WriteTable(withTag: true);

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();
        var next = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(Count(ColumnCountSql), Is.EqualTo(1), "only the column it read stays; " + Log(deploy));
            Assert.That(preview.Audit.Count(r => r is { Action: "wouldDrop", ObjectType: "column" }), Is.EqualTo(1), preview.DescribeAudit());
            Assert.That(deploy.Audit.Count(r => r is { Action: "dropped", ObjectType: "column" }), Is.EqualTo(1), deploy.DescribeAudit());
            Assert.That(next.Audit, Is.Empty, next.DescribeAudit());
        });
    }

    [Test]
    public void DeclaredWithoutTheRemovedColumn_ItIsMadeAgain()
    {
        WritePackage("");
        WriteTable(withTag: true, "tag * 2");
        Deploy();
        WriteTable(withTag: false, "other * 2");

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure, Is.Null, Log(preview));
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
            Assert.That(Count(ColumnCountSql), Is.EqualTo(1));
        });
    }

    [Test]
    public void MadeByHand_ThePolicyRefusesItByItsOwnName()
    {
        WritePackage("");
        WriteTable(withTag: true);
        Deploy();
        Exec(AddGeneratedByHand);
        WriteTable(withTag: false);
        var fail = new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" };

        var refused = Deploy(expectSuccess: false, settings: fail);
        fail["Target:AcceptDestructive"] = $"{SchemaPrefix}{Table}.tag";
        var halfAccepted = Deploy(expectSuccess: false, settings: fail);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error, Does.Contain($"{Table}.tag dropped").And.Contain($"{Table}.tag_x dropped"), Log(refused));
            Assert.That(halfAccepted.Failure?.Error, Does.Contain($"{Table}.tag_x dropped"), Log(halfAccepted));
            Assert.That(Count(ColumnCountSql), Is.EqualTo(2));
        });
    }
}
