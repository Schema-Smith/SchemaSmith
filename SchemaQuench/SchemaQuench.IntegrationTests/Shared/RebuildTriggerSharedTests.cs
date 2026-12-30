// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A table rebuild drops the old table, and the table's triggers with it. One that a script creates again later in the
/// deploy is there afterwards; for any other the rebuild is refused before the table changes.
/// </summary>
public abstract class RebuildTriggerSharedTests : ObjectScriptDeployFixture
{
    protected const string Table = "rebuild_trigger_t";
    protected const string Trigger = "rebuild_trigger_trg";
    private const string Folders = """
        { "FolderPath": "Early", "QuenchSlot": "Objects" }, { "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects" }, { "FolderPath": "Later", "QuenchSlot": "After" }
        """;

    /// <summary>Empty on the MySQL family.</summary>
    protected abstract string SchemaJson { get; }
    protected abstract string DropTable { get; }
    /// <summary>The statements of a script that creates the trigger whether or not it is there: it sets amount to 0 where it is negative.</summary>
    protected abstract string TriggerScript { get; }
    /// <summary>The same trigger, for a server that does not have it.</summary>
    protected virtual string CreateByHand => TriggerScript;
    protected abstract string CountTriggers { get; }

    [SetUp]
    [TearDown]
    public void Clean()
    {
        Exec(DropTable);
        ForgetTheRunOnceScripts();
    }

    protected abstract void ForgetTheRunOnceScripts();

    [TestCase(false)]
    [TestCase(true)]
    public void ATriggerNoScriptCreates_RefusesTheRebuild_AndStays(bool whatIf)
    {
        FirstDeploy();
        Exec(CreateByHand);
        Declare("bigint");

        AssertRefused(Deploy(whatIf: whatIf, expectSuccess: false));
    }

    [Test]
    public void ATriggerOfTheTriggersFolder_IsThereAfterTheRebuild()
    {
        FirstDeploy();
        WriteFile("Triggers", "trigger.sql", TriggerScript);
        Deploy();
        Declare("bigint");

        AssertRebuiltWithItsTrigger(Deploy());
    }

    [Test]
    public void ATriggerOfAFolderThatRunsBeforeTheTables_IsCreatedAgain_AndThePreviewSaysSo()
    {
        FirstDeploy();
        WriteFile("Early", "trigger.sql", TriggerScript);
        Deploy();
        Declare("bigint");

        var preview = Deploy(whatIf: true);
        Assert.That(preview.Log, Has.Exactly(1).Contains("trigger.sql would run again").And.Exactly(1).Contains($"trigger {Trigger}"), string.Join("\n", preview.Log));
        var deploy = Deploy();

        AssertRebuiltWithItsTrigger(deploy);
        Assert.That(deploy.Log, Has.Exactly(1).Contains("trigger.sql runs again").And.Exactly(1).Contains($"dropped trigger {Trigger}"), string.Join("\n", deploy.Log));
    }

    // A second run would insert its row again.
    [TestCase(false)]
    [TestCase(true)]
    public void AScriptBeforeTheTablesThatDoesMore_IsNotRunTwice_AndTheRebuildIsRefused(bool whatIf)
    {
        FirstDeploy();
        WriteFile("Early", "trigger.sql", InsertARow + BatchEnd + TriggerScript);
        Deploy();
        Declare("bigint");

        AssertRefused(Deploy(whatIf: whatIf, expectSuccess: false));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table}"), Is.EqualTo(whatIf ? 1 : 2), "the script ran once in each deploy");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ATriggerOfARunOnceScriptThatHasRun_RefusesTheRebuild_AndStays(bool whatIf)
    {
        FirstDeploy();
        WriteFile("Later", "001_trigger.sql", TriggerScript);
        Deploy();
        Assert.That(Count(CountTriggers), Is.EqualTo(1), "setup: the run-once script created it");
        Declare("bigint");

        AssertRefused(Deploy(whatIf: whatIf, expectSuccess: false));
    }

    [TestCase("001_trigger.sql")]
    [TestCase("trigger[ALWAYS].sql")]
    public void ATriggerOfALaterScriptThatStillRuns_IsThereAfterTheRebuild(string file)
    {
        FirstDeploy();
        Exec(CreateByHand);
        WriteFile("Later", file, TriggerScript);
        Declare("bigint");

        AssertRebuiltWithItsTrigger(Deploy());
    }

    [Test]
    public void ATriggerOfAnotherTemplate_ComesBackOnlyWhenThatTemplateIsLater([Values] bool later)
    {
        FirstDeploy();
        AddTemplateWithTheTrigger(later);
        Exec(CreateByHand);
        Declare("bigint");

        var preview = RunDrift("--WhatIf");
        var deploy = RunDrift("");

        Assert.Multiple(() =>
        {
            Assert.That(preview.ExitCode, Is.EqualTo(later ? 0 : 2), preview.Describe());
            Assert.That(deploy.ExitCode, Is.EqualTo(later ? 0 : 2), deploy.Describe());
            Assert.That(Count(CountTriggers), Is.EqualTo(1), "the trigger is there");
            Assert.That(IsBigint(), Is.EqualTo(later), "the table is rebuilt only where the trigger comes back");
            if (!later) Assert.That(string.Join("\n", deploy.Log), Does.Contain("Table rebuild refused").And.Contain(Trigger).And.Contain("TemplateOrder"));
        });
    }

    protected virtual string BatchEnd => ";\n";
    private static string InsertARow => $"INSERT INTO {Table} (id, amount) SELECT COUNT(*) + 1, 10 FROM {Table}";

    protected void FirstDeploy()
    {
        WritePackage(Folders, "Early", "Triggers", "Later");
        Declare("int");
        Deploy();
        Assert.That(IsBigint(), Is.False, "setup");
    }

    protected void Declare(string type) => WriteFile("Tables", "table.json", $$"""
        { {{SchemaJson}}"Name": "{{Table}}", "RebuildPolicy": { "Mode": "ALWAYS" },
          "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "amount", "DataType": "{{type}}", "Nullable": false } ],
          "Indexes": [ { "Name": "{{PrimaryKeyName}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """);

    protected virtual string PrimaryKeyName => $"pk_{Table}";

    private void AddTemplateWithTheTrigger(bool later)
    {
        var other = Path.Join(PackageDir, "Templates", "Other");
        Directory.CreateDirectory(Path.Join(other, "Triggers"));
        File.WriteAllText(Path.Join(other, "Triggers", "trigger.sql"), TriggerScript);
        if (!later)
        {
            // With a table of its own, so that only its place in the order keeps its trigger out.
            Directory.CreateDirectory(Path.Join(other, "Tables"));
            File.WriteAllText(Path.Join(other, "Tables", "other.json"), $$"""{ {{SchemaJson}}"Name": "{{Table}}_other", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ] }""");
        }
        File.WriteAllText(Path.Join(other, "Template.json"), File.ReadAllText(Path.Join(TemplateDir, "Template.json")).Replace("\"Name\": \"Main\"", "\"Name\": \"Other\""));
        var product = Path.Join(PackageDir, "Product.json");
        File.WriteAllText(product, File.ReadAllText(product).Replace("[ \"Main\" ]", later ? "[ \"Main\", \"Other\" ]" : "[ \"Other\", \"Main\" ]"));
    }

    private bool IsBigint() => Convert.ToString(Scalar($"SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{Table}' AND COLUMN_NAME = 'amount'")) == "bigint";

    protected void AssertRefused(DeployResult result, string named = Trigger)
    {
        var log = string.Join("\n", result.Log);
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain("Table rebuild refused").And.Contain(named).And.Contain("Triggers folder"));
            Assert.That(result.Failure, Is.Not.Null, "the run fails");
            Assert.That(IsBigint(), Is.False, "the table is as it was");
            Assert.That(Count(CountTriggers), Is.EqualTo(1), "and has its trigger");
        });
    }

    private void AssertRebuiltWithItsTrigger(DeployResult result)
    {
        Exec($"INSERT INTO {Table} (id, amount) VALUES (77, -5)");
        Assert.Multiple(() =>
        {
            Assert.That(result.Audit.Select(r => r.Action), Has.Some.EqualTo("rebuilt"), result.DescribeAudit());
            Assert.That(IsBigint(), Is.True);
            Assert.That(Count(CountTriggers), Is.EqualTo(1), "the trigger is there");
            Assert.That(Count($"SELECT amount FROM {Table} WHERE id = 77"), Is.Zero, "and in force");
        });
    }
}
