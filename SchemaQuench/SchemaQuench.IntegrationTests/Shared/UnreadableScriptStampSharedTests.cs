// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An object script whose stamp could not be read was reported as never stamped (reason notStamped) without a word, so a
/// stamp that exists and an unreadable one looked the same. The run now says so once, with the engine's message, and gives
/// the reason stampUnreadable: a warning, except in a data fix, where it is an Info line. Here a column the stamp read selects is renamed for the test, which fails the read as a
/// missing SELECT right would.
/// </summary>
[NonParallelizable]
public abstract class UnreadableScriptStampSharedTests : ObjectScriptDeployFixture
{
    protected abstract string ProcedureScript { get; }
    protected abstract string DropProcedure { get; }
    protected abstract string BreakTheStamp { get; }
    protected abstract string MendTheStamp { get; }
    protected abstract string ProcedureAuditName { get; }
    protected abstract string ProcedureCount { get; }

    [SetUp]
    public void AStampedProcedure()
    {
        Exec(DropProcedure);
        WritePackage("""{ "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""", "Procedures");
        WriteFile("Procedures", "p_stamp.sql", ProcedureScript);
        Deploy();
        Exec(BreakTheStamp);
    }

    [TearDown]
    public void MendIt()
    {
        Exec(MendTheStamp);
        Exec(DropProcedure);
    }

    [Test]
    public void AStampThatCannotBeRead_IsSaidOnce_AndIsNotReportedAsNeverStamped()
    {
        var result = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Count(l => l != null && l.Contains(StampUnreadable)), Is.EqualTo(1),
                "the unreadable stamp was not said once; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("WARN"))));
            Assert.That(result.Log.Where(l => l != null && l.Contains(StampUnreadable)), Has.All.StartsWith("WARN "),
                "a deploy that updates tables warns of it");
            Assert.That(result.Audit.Where(r => r.Action == "ran" && r.ObjectName.Contains(ProcedureAuditName)).Select(r => r.Reason),
                Is.EqualTo(new[] { ModuleRunReason.StampUnreadable }), "the script's reason: " + result.DescribeAudit());
        });
    }

    private const string StampUnreadable = "The script stamps could not be read";
    private static readonly Dictionary<string, string> DataFix = new() { ["KindleTheForge"] = "false", ["UpdateTables"] = "false" };

    // A data fix loses only the skip: its scripts run again, so the line is Info and --ExitNonZeroOnWarning does not fail it.
    [Test]
    public void ADataFixThatCannotReadTheStamps_RunsItsScripts_SaysSoOnceWithTheGrant_AndExitsZero()
    {
        Exec(DropProcedure);
        var run = RunDrift("--ExitNonZeroOnWarning", DataFix);

        var said = run.Log.Where(l => l != null && l.Contains(StampUnreadable)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(said, Has.Count.EqualTo(1), "the unreadable stamp is said once: " + run.Describe());
            Assert.That(said, Has.None.StartsWith("WARN"), "a data fix is not warned of it: " + run.Describe());
            Assert.That(said, Has.All.Contains("Grant this account SELECT on SchemaSmith's ScriptStamp table."), "the line names the grant");
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(Count(ProcedureCount), Is.EqualTo(1), "the script ran");
        });
    }

    // A preview or drift check of a data fix reports every script as changed because of it, which is worth the warning.
    [TestCase("--WhatIf")]
    [TestCase("--Drift")]
    public void APreviewOrDriftCheckOfADataFix_StillWarns(string mode)
    {
        var run = RunDrift(mode, DataFix);

        var said = run.Log.Where(l => l != null && l.Contains(StampUnreadable)).ToList();
        Assert.That(said, Has.Count.EqualTo(1).And.All.StartsWith("WARN "), run.Describe());
    }
}
