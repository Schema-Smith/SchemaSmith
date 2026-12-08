// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The best-effort reads around a module script. A script that drops its module takes the module's grants with it, so they
/// are read first and put back after; when that read fails, the script is not run (running it would take the grants away
/// for good), the target fails, and the module and its grants are exactly as they were. A script that alters its module in
/// place never needs the read. The expression map record failing is a harmless fallback: one Info line, no ERROR, no exit
/// code. Each helper is broken by replacing it with one that raises, keeping its name, so the run's helper check passes and
/// the failure is the read's own; the helpers are re-kindled afterwards.
/// </summary>
public abstract class ModuleCaptureSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "ModuleCapture";
    protected const string Procedure = "cap_p";
    protected const string Table = "cap_t";
    private const string Folders = """{ "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""";
    protected static readonly Dictionary<string, string> NoKindle = new() { ["KindleTheForge"] = "false" };

    /// <summary>A procedure script that drops the procedure, then creates it returning <paramref name="value"/>.</summary>
    protected abstract string DroppingScript(int value);
    /// <summary>A procedure script that changes the procedure in place, or null where the engine has no such form.</summary>
    protected abstract string AlteringScript(int value);
    protected abstract string TableJson(string table);
    protected abstract string TableFileName(string table);
    protected abstract string DropProcedure { get; }
    protected abstract string DropTable { get; }
    /// <summary>Creates a grantee and gives it EXECUTE on the procedure.</summary>
    protected abstract void GrantExecute();
    protected abstract void DropGrantee();
    protected abstract long GrantCount();
    /// <summary>The name the grant is made to, as the captured grant statement spells it.</summary>
    protected abstract string Grantee { get; }
    /// <summary>The procedure's stored definition, to tell which version is deployed.</summary>
    protected abstract string Definition();
    /// <summary>Statements that replace the permission capture with one that raises, keeping its name and parameters.</summary>
    protected abstract IEnumerable<string> BreakCapturePermissions { get; }
    /// <summary>Statements that replace the permission re-apply with one that raises, keeping its name and parameters.</summary>
    protected abstract IEnumerable<string> BreakReapplyPermissions { get; }
    /// <summary>Statements that replace the expression map record with one that raises, keeping its name and parameters.</summary>
    protected abstract IEnumerable<string> BreakExpressionMapRecord { get; }
    /// <summary>Renames a column the change audit's read selects and the re-apply does not write, failing the read as a
    /// missing SELECT right would; <see cref="MendTheAuditRead"/> puts it back.</summary>
    protected abstract string BreakTheAuditRead { get; }
    protected abstract string MendTheAuditRead { get; }
    /// <summary>The remedy a refused dropping script names, where the engine's is pinned here; null where another test pins it.</summary>
    protected virtual string CaptureRemedy => null;

    [SetUp]
    public void APackageWithAProcedure()
    {
        CleanUp();
        WritePackage(Folders, "Procedures");
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(101));
        Deploy();
        GrantExecute();
    }

    [TearDown]
    public void TheHelpersBackAndTheProcedureGone()
    {
        // A current stamp skips the kindle, so the broken helper is put back by force.
        try { RunDrift("--ForceReKindle", new Dictionary<string, string>()); }
        finally { CleanUp(); }
    }

    private void CleanUp()
    {
        DropGrantee();
        Exec(DropProcedure);
        Exec(DropTable);
    }

    protected void Break(IEnumerable<string> statements)
    {
        foreach (var statement in statements) Exec(statement);
    }

    private static IEnumerable<string> Problems(DriftRun run) => run.Log.Where(l => l != null && (l.StartsWith("ERROR") || l.StartsWith("WARN")));

    [Test]
    public void APermissionReadThatFails_RefusesTheDroppingScript_AndChangesNothing()
    {
        Break(BreakCapturePermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(202));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Could not read the grants on").And.Some.Contains("so the script was not run"), run.Describe());
            Assert.That(run.SummaryJson, Does.Contain("Could not read the grants on"), "the summary carries the reason");
            if (CaptureRemedy != null)
                Assert.That(run.Log, Has.Some.Contains(CaptureRemedy), "the remedy names SchemaSmith's routines, not the database: " + run.Describe());
            Assert.That(Definition(), Does.Contain("101").And.Not.Contain("202"), "the script did not run: the procedure is the one deployed before");
            Assert.That(GrantCount(), Is.EqualTo(1), "and its grant is still there");
        });
    }

    // A data fix (UpdateTables off) reads the change audit only for the record a re-apply writes, and the data-fix account
    // needs no read on it. Failing that read leaves the re-apply out of the summary; it does not make the run Incomplete
    // with a reason about downgrades, which a re-apply never makes.
    [Test]
    public void ADataFixThatCannotReadTheAudit_PutsTheGrantBack_AndEndsComplete()
    {
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(808));
        Exec(BreakTheAuditRead);
        DriftRun run;
        try { run = RunDrift("", new Dictionary<string, string>(NoKindle) { ["UpdateTables"] = "false" }); }
        finally { Exec(MendTheAuditRead); }

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Log, Has.None.Contains("The change audit could not be read"), run.Describe());
            Assert.That(Definition(), Does.Contain("808"), "the script ran");
            Assert.That(GrantCount(), Is.EqualTo(1), "and the grant its DROP took away was put back");
        });
    }

    // A script that ran but whose grants could not be put back fails, once, and the error lists the grants, which this run
    // alone had read: the next run finds the module without them.
    [Test]
    public void AFailedPutBack_FailsTheScript_AndListsTheGrants()
    {
        Break(BreakReapplyPermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(505));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.SummaryJson, Does.Contain("could not be put back").And.Contain("Put them back by hand"), run.Describe());
            var listed = run.SummaryJson.IndexOf("Put them back by hand", StringComparison.Ordinal);
            Assert.That(listed >= 0 ? run.SummaryJson[listed..] : "", Does.Contain(Grantee), "the lost grant, to its grantee, is listed after the remedy: " + run.SummaryJson);
            Assert.That(Definition(), Does.Contain("505"), "the script ran, once");
        });
    }

    // A refused script stays not done and comes through every later preview step; a drift check records it once, so the
    // target's count is the scripts that differ, not the steps they passed.
    [Test]
    public void ARefusedScript_IsOneModuleInTheDriftReport()
    {
        Break(BreakCapturePermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(606));

        var run = RunDrift("--Drift", NoKindle);

        var listed = run.SummaryJson == null ? [] : Newtonsoft.Json.Linq.JObject.Parse(run.SummaryJson).SelectTokens("$.drift..objectName")
            .Select(t => (string)t).Where(n => n != null && n.EndsWith(Procedure + ".sql", StringComparison.Ordinal)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(listed, Has.Count.EqualTo(1), "the refused script, once: " + run.SummaryJson);
        });
    }

    // The preview refuses what the deploy would, as a failed script: the target fails, and the rest of the slot is still shown.
    [Test]
    public void APermissionReadThatFails_FailsThePreviewToo()
    {
        Break(BreakCapturePermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(404));
        WriteFile("Procedures", "zz_after.sql", "SELECT 1;");
        WriteFile("Tables", TableFileName(Table), TableJson(Table));

        var run = RunDrift("--WhatIf", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Could not read the grants on"), run.Describe());
            Assert.That(run.Log.Where(l => l != null && l.Contains("APPLY") && l.Contains("zz_after")), Is.Not.Empty, "the rest of the slot is still previewed: " + run.Describe());
            Assert.That(run.Log.Where(l => l != null && l.Contains("APPLY") && l.Contains(Procedure + ".sql")), Is.Empty, "the refused script is not shown as applied");
            Assert.That(run.Log, Has.Some.Contains(Table), "the table changes are previewed before the target fails, as the deploy makes them before it does");
            Assert.That(Definition(), Does.Contain("101"), "a preview changes nothing");
        });
    }

    // A script that changes its module in place takes nothing away, so it never reads the grants and runs whatever the read
    // would have done. The remedy the refusal names.
    [Test]
    public void APermissionReadThatFails_DoesNotTouchAScriptThatAltersInPlace()
    {
        if (AlteringScript(0) is null) Assert.Ignore("This engine has no form that changes a procedure's body in place: a procedure script drops it.");
        Break(BreakCapturePermissions);
        WriteFile("Procedures", $"{Procedure}.sql", AlteringScript(303));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Log, Has.None.Contains("Could not read the grants"), run.Describe());
            Assert.That(Definition(), Does.Contain("303"), "the script ran");
            Assert.That(GrantCount(), Is.EqualTo(1), "and the grant was never at risk");
        });
    }

    // The expression map is a cache of how the engine words a declared expression; without it the next run compares text.
    // Its failure is said once, at Info, and SQL Server's message handler adds no ERROR line, so warnings failing the run do
    // not fail it.
    [Test]
    public void AnExpressionMapRecordThatFails_IsOneInfoLine_AndTheRunSucceeds()
    {
        WriteFile("Tables", TableFileName(Table), TableJson(Table));
        Break(BreakExpressionMapRecord);

        var run = RunDrift("--ExitNonZeroOnWarning", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), "warnings failing the run: " + run.Describe());
            Assert.That(run.Log.Count(l => l != null && l.Contains("Could not record the expression map")), Is.EqualTo(1), run.Describe());
            Assert.That(Problems(run), Is.Empty, run.Describe());
        });
    }
}
