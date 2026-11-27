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
    /// <summary>The procedure's stored definition, to tell which version is deployed.</summary>
    protected abstract string Definition();
    /// <summary>Statements that replace the permission capture with one that raises, keeping its name and parameters.</summary>
    protected abstract IEnumerable<string> BreakCapturePermissions { get; }
    /// <summary>Statements that replace the expression map record with one that raises, keeping its name and parameters.</summary>
    protected abstract IEnumerable<string> BreakExpressionMapRecord { get; }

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
            Assert.That(Definition(), Does.Contain("101").And.Not.Contain("202"), "the script did not run: the procedure is the one deployed before");
            Assert.That(GrantCount(), Is.EqualTo(1), "and its grant is still there");
        });
    }

    // The preview refuses what the deploy would, as a failed script: the target fails, and the rest of the slot is still shown.
    [Test]
    public void APermissionReadThatFails_FailsThePreviewToo()
    {
        Break(BreakCapturePermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(404));
        WriteFile("Procedures", "zz_after.sql", DroppingScript(0).Replace(Procedure, "zz_after"));

        var run = RunDrift("--WhatIf", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Could not read the grants on"), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("zz_after"), "the rest of the slot is still previewed");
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
