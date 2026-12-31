// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Schema.DataAccess;
using Schema.Domain.Settings;
using Schema.Settings;
using SchemaQuench.Settings;

namespace SchemaQuench.UnitTests.Settings;

[TestFixture]
public class SettingsStepTests
{
    private sealed class EngineRefusedException(string message) : DbException(message);

    private ISettingDescriptor _descriptor;
    private ChangeAuditCapture _audit;
    private List<(SettingLevel Level, string Message)> _log;

    [SetUp]
    public void SetUp()
    {
        _descriptor = Substitute.For<ISettingDescriptor>();
        _descriptor.PersistsAcrossRestart.Returns(true);
        _descriptor.Equivalent(Arg.Any<string>(), Arg.Any<SettingReading>()).Returns(ci => ci.ArgAt<string>(0) == ci.ArgAt<SettingReading>(1).Configured);
        _audit = new ChangeAuditCapture();
        _log = [];
    }

    private static Setting S(bool fix, DriftLevel onDrift, string value = "8", string name = "maxdop") =>
        new() { Kind = "Option", Name = name, Value = value, Fix = fix, OnDrift = onDrift };

    private void Reads(params string[] values)
    {
        var queue = new Queue<string>(values);
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(_ => new SettingReading(true, queue.Count > 1 ? queue.Dequeue() : queue.Peek(), null, false, null));
    }

    private SettingsStepResult Run(bool whatIf, params Setting[] settings) => Run(whatIf, TimeSpan.Zero, settings);

    private SettingsStepResult Run(bool whatIf, TimeSpan settle, params Setting[] settings) =>
        new SettingsStep(_ => _descriptor, settle).Run(Substitute.For<IDbCommand>(), new SettingsFile { Scope = SettingScope.Database, Settings = settings.ToList() },
            "db", whatIf, _ => true, _audit, new ChangeTarget("srv", "db"), (level, message) => _log.Add((level, message)));

    private string[] AuditActions() => _audit.Snapshot().Select(r => $"{r.ObjectType} {r.ObjectName} {r.Action}").ToArray();

    [Test]
    public void ReportErrorDrift_StopsBeforeAnyApply()
    {
        Reads("4");

        var result = Run(false, S(true, DriftLevel.Warn, name: "a"), S(false, DriftLevel.Error, name: "b"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.True);
            Assert.That(result.StopMessage, Does.Contain("Option 'b' is 4, declared 8 (not fixed)"));
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
            Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option a wouldChange", "DatabaseSetting Option b drift" }),
                "every evaluation is still reported; the fix that did not run reads as one that would have");
        });
    }

    [Test]
    public void WhatIf_AppliesNothing_AndReportsWouldChange()
    {
        Reads("4");

        var result = Run(true, S(true, DriftLevel.Error));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.False);
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
            Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop wouldChange" }));
            Assert.That(_log.Single().Message, Is.EqualTo("Database setting Option 'maxdop' would change: 4 -> 8"));
        });
    }

    [Test]
    public void WhatIf_ReportErrorDrift_SaysTheRunWouldStop_WithoutStopping()
    {
        Reads("4");

        var result = Run(true, S(false, DriftLevel.Error));

        Assert.That(result.Stopped, Is.False);
        Assert.That(_log.Select(l => l.Message), Has.Some.StartsWith("[WhatIf] would stop here: Database setting Option 'maxdop' is 4"));
    }

    [Test]
    public void ApplyThrows_GradesFixFailed_WithTheEngineMessage()
    {
        Reads("4");
        _descriptor.When(d => d.Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new EngineRefusedException("permission denied"));

        var result = Run(false, S(true, DriftLevel.Error));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.True, "an enforce-error failure stops the deploy after the step");
            Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop fixFailed" }));
            Assert.That(_log.Single(), Is.EqualTo((SettingLevel.Error, "Database setting Option 'maxdop' fix failed: permission denied")));
        });
    }

    [Test]
    public void ASqlServerErrorReportedAsAMessage_IsAFailedFix_NotAFailedDeploy()
    {
        Reads("4");
        _descriptor.When(d => d.Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new SqlServerErrorException(15048, "Valid values of the database compatibility level are 100 or 110."));

        var result = Run(false, S(true, DriftLevel.Warn));

        Assert.That(result.Stopped, Is.False);
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop fixFailed" }));
    }

    [Test]
    public void ApplySucceeds_ButTheServerKeepsItsValue_IsUnfixable_NotChanged()
    {
        Reads("4", "4");

        Run(false, S(true, DriftLevel.Warn));

        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop unfixable" }));
        Assert.That(_log.Single().Message, Does.EndWith("cannot be fixed on this server: the server kept 4"));
    }

    [Test]
    public void AFixThatTook_IsChanged_FromTheReRead()
    {
        Reads("4", "8");

        var result = Run(false, S(true, DriftLevel.Error));

        Assert.That(result.Stopped, Is.False);
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop changed" }));
        Assert.That(_log.Single(), Is.EqualTo((SettingLevel.Info, "Database setting Option 'maxdop': 4 -> 8")));
    }

    // MySQL 5.7 resizes the buffer pool in the background: the value reads as before for a moment, then as set. A fix that
    // lands within the settle time is a fix, not a failure.
    [Test]
    public void AFixTheServerFinishesAMomentLater_IsChanged()
    {
        Reads("4", "4", "4", "8");

        var result = Run(false, TimeSpan.FromSeconds(5), S(true, DriftLevel.Error));

        Assert.That(result.Stopped, Is.False, string.Join("\n", _log));
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop changed" }));
    }

    // MySQL took max_connections = 0 as 1, and the deploy's next connection was refused: a value the server's version does not
    // take is not sent, so the server is left as it was.
    private SettingsStepResult RunRefusing(bool whatIf, params Setting[] settings) =>
        new SettingsStep(_ => _descriptor, TimeSpan.Zero, (kind, name, value) => value == "0" ? $"{name} = 0: below the minimum 1" : null)
            .Run(Substitute.For<IDbCommand>(), new SettingsFile { Scope = SettingScope.Server, Settings = settings.ToList() },
                null, whatIf, _ => true, _audit, new ChangeTarget("srv", null), (level, message) => _log.Add((level, message)));

    [Test]
    public void AValueTheServerDoesNotTake_IsNotSent_AndCannotBeFixed()
    {
        Reads("151");

        var result = RunRefusing(false, S(true, DriftLevel.Warn, "0", "max_connections"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.False);
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
            Assert.That(AuditActions(), Is.EqualTo(new[] { "ServerSetting Option max_connections unfixable" }));
            Assert.That(_log.Single(), Is.EqualTo((SettingLevel.Warning,
                "Server setting Option 'max_connections' cannot be fixed on this server: max_connections = 0: below the minimum 1 on this server's version, so it is not sent")));
        });
    }

    [Test]
    public void AValueTheServerDoesNotTake_UnderWhatIf_SaysSo_RatherThanWouldChange()
    {
        Reads("151");

        RunRefusing(true, S(true, DriftLevel.Warn, "0", "max_connections"));

        Assert.That(AuditActions(), Is.EqualTo(new[] { "ServerSetting Option max_connections unfixable" }));
        // A preview sent nothing either way, so the line must not read as a deploy that happened.
        Assert.That(_log.Single().Message, Does.EndWith("on this server's version, so it is not sent"));
    }

    [Test]
    public void AValueTheServerTakes_IsSentAsBefore()
    {
        Reads("151", "300");

        RunRefusing(false, S(true, DriftLevel.Warn, "300", "max_connections"));

        _descriptor.Received(1).Apply(Arg.Any<IDbCommand>(), "max_connections", "300", null);
        Assert.That(AuditActions(), Is.EqualTo(new[] { "ServerSetting Option max_connections changed" }));
    }

    // A server that rounds or clamps a value takes the change but holds another value: the run names it, so the package can
    // declare what the server keeps, and an enforced setting still stops, since the server does not hold what it declares.
    [Test]
    public void AValueTheServerAdjusts_IsNamed_AndStillStopsAnEnforcedDeploy()
    {
        Reads("4", "16");

        var result = Run(false, S(true, DriftLevel.Error));

        Assert.That(result.Stopped, Is.True);
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop unfixable" }));
        Assert.That(_log.Single().Message, Does.EndWith("cannot be fixed on this server: the server set 16 instead of 8; declare 16 to match it"));
    }

    [Test]
    public void EnforceErrorPendingRestart_StopsAfterTheStep()
    {
        var queue = new Queue<SettingReading>([new(true, "4", "4", false, null), new(true, "8", "4", true, null)]);
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>()).Returns(_ => queue.Dequeue());

        var result = Run(false, S(true, DriftLevel.Error));

        Assert.That(result.Stopped, Is.True);
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop pendingRestart" }));
        Assert.That(result.StopMessage, Does.Contain("takes effect after a restart (running value 4)"));
    }

    // Configured by an earlier deploy (or by hand) and not running yet: the server does not hold what the package declares.
    [TestCase(true, DriftLevel.Error, true, SettingLevel.Error)]
    [TestCase(false, DriftLevel.Error, true, SettingLevel.Error)]
    [TestCase(true, DriftLevel.Warn, false, SettingLevel.Warning)]
    [TestCase(true, DriftLevel.Ignore, false, SettingLevel.Info)]
    public void ADeclaredValueStillWaitingForARestart_IsGraded_AndNotSentAgain(bool fix, DriftLevel onDrift, bool stops, SettingLevel level)
    {
        ReadsWaiting(running: "4");

        var result = Run(false, S(fix, onDrift));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.EqualTo(stops));
            Assert.That(_log, Is.EqualTo(new[] { (level, "Database setting Option 'maxdop' is set to 8 and still waits for a restart: the server runs 4. A restart puts it in effect") }));
            Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop pendingRestart" }));
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        });
    }

    [Test]
    public void APreview_SaysADeployWouldStopOnAValueStillWaitingForARestart()
    {
        ReadsWaiting(running: "4");

        var result = Run(true, S(true, DriftLevel.Error));

        Assert.That(result.Stopped, Is.False);
        Assert.That(_log.Last().Message, Does.StartWith("[WhatIf] would stop here: ").And.Contain("still waits for a restart"));
    }

    // MySQL merges optimizer_switch flags: another flag may differ while the declared ones are running.
    [Test]
    public void AWaitingChangeThatDoesNotTouchTheDeclaredValue_Matches()
    {
        ReadsWaiting(running: "8");

        Assert.That(Run(false, S(true, DriftLevel.Error)).Stopped, Is.False);
        Assert.That(_log, Is.Empty);
    }

    private void ReadsWaiting(string running) =>
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>()).Returns(new SettingReading(true, "8", running, true, null) { StillWaiting = true });

    [Test]
    public void MatchingSetting_NoLog_NoAudit_NoApply()
    {
        Reads("8");

        var result = Run(false, S(true, DriftLevel.Error));

        Assert.Multiple(() =>
        {
            Assert.That(result.Stopped, Is.False);
            Assert.That(_log, Is.Empty);
            Assert.That(AuditActions(), Is.Empty);
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        });
    }

    [Test]
    public void AReadTheAccountCannotMake_IsUnfixable_AndTheRunGoesOn()
    {
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>()).Throws(new EngineRefusedException("SELECT denied"));

        var result = Run(false, S(true, DriftLevel.Warn));

        Assert.That(result.Stopped, Is.False);
        Assert.That(_log.Single(), Is.EqualTo((SettingLevel.Warning, "Database setting Option 'maxdop' cannot be fixed on this server: SELECT denied")));
    }

    [Test]
    public void ANameTheServerDoesNotHave_IsUnfixable_WithTheReason()
    {
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>()).Returns(SettingReading.Missing("no such option"));

        Run(false, S(true, DriftLevel.Ignore));

        Assert.That(_log.Single(), Is.EqualTo((SettingLevel.Info, "Database setting Option 'maxdop' cannot be fixed on this server: no such option")));
    }

    [Test]
    public void TwoVariantsThatBothApply_StopTheStep()
    {
        var a = S(true, DriftLevel.Warn);
        a.ShouldApplyExpression = "x"; a.VariantName = "A";
        var b = S(true, DriftLevel.Warn, "0");
        b.ShouldApplyExpression = "y"; b.VariantName = "B";

        var result = Run(false, a, b);

        Assert.That(result.Stopped, Is.True);
        Assert.That(result.StopMessage, Is.EqualTo("Option 'maxdop': variants 'A' and 'B' both apply"));
        _descriptor.DidNotReceive().Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>());
    }

    private void ReadsAVariableNoFixCanChange(string value) =>
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(new SettingReading(true, value, value, null, null) { FixRefusal = "read-only variable; set it in the server's option file" });

    // The preview said the value would change, and the deploy then said it could not.
    [Test]
    public void AFixTheServerCannotTake_ReadsTheSameInAPreviewAsInADeploy([Values] bool whatIf, [Values(DriftLevel.Warn, DriftLevel.Error)] DriftLevel onDrift)
    {
        ReadsAVariableNoFixCanChange("4");

        var result = Run(whatIf, S(true, onDrift));

        Assert.Multiple(() =>
        {
            Assert.That(_log[0], Is.EqualTo((onDrift == DriftLevel.Error ? SettingLevel.Error : SettingLevel.Warning,
                "Database setting Option 'maxdop' cannot be fixed on this server: read-only variable; set it in the server's option file")));
            Assert.That(_log.Any(l => l.Item2.StartsWith("[WhatIf] would stop here")), Is.EqualTo(whatIf && onDrift == DriftLevel.Error));
            Assert.That(result.StopMessage, onDrift == DriftLevel.Error ? Is.Not.Null : Is.Null);
            _descriptor.DidNotReceive().Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        });
    }

    [TestCase(false, "4", "drift")]
    [TestCase(false, "8", null)]
    [TestCase(true, "8", null)]
    public void AVariableNoFixCanChange_IsOrdinaryDriftWhenNoFixIsAsked_AndSilentWhenItMatches(bool fix, string value, string action)
    {
        ReadsAVariableNoFixCanChange(value);

        Run(false, S(fix, DriftLevel.Warn));

        Assert.That(AuditActions(), Is.EqualTo(action == null ? System.Array.Empty<string>() : new[] { $"DatabaseSetting Option maxdop {action}" }));
    }

    [Test]
    public void AChangeTheServerCannotTakeFromHere_IsUnfixable()
    {
        Reads("4");
        _descriptor.When(d => d.Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new SettingUnfixableException("read-only variable; set it in the server's option file"));

        Run(false, S(true, DriftLevel.Warn));

        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option maxdop unfixable" }));
    }

    [Test]
    public void ANonPersistentFix_SaysHowToKeepIt()
    {
        Reads("4", "8");
        _descriptor.PersistsAcrossRestart.Returns(false);
        _descriptor.RevertAdvice("maxdop").Returns("add -T1 to keep it");

        Run(false, S(true, DriftLevel.Error));

        Assert.That(_log.Single().Message, Does.EndWith("reverts at the next restart (add -T1 to keep it)"));
    }

    // One change can undo another (MySQL: a character set resets the collation), so fixes go in the descriptor's order and
    // each is graded from what the server says after all of them.
    [Test]
    public void Fixes_RunInTheDescriptorsOrder_AndAreGradedAfterAllOfThem()
    {
        var applied = new List<string>();
        _descriptor.ApplyOrder("first").Returns(-1);
        _descriptor.When(d => d.Apply(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => applied.Add(ci.ArgAt<string>(1)));
        // Reads: second before, first before, then the re-reads -- first reads its fix, second does not.
        var reads = new Dictionary<string, Queue<string>> { ["second"] = new(["4", "4"]), ["first"] = new(["4", "8"]) };
        _descriptor.Read(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => new SettingReading(true, reads[ci.ArgAt<string>(1)].Dequeue(), null, false, null));

        Run(false, S(true, DriftLevel.Warn, name: "second"), S(true, DriftLevel.Warn, name: "first"));

        Assert.That(applied, Is.EqualTo(new[] { "first", "second" }));
        Assert.That(AuditActions(), Is.EqualTo(new[] { "DatabaseSetting Option second unfixable", "DatabaseSetting Option first changed" }));
    }

    [Test]
    public void ANonPersistentFix_IsChangedWithARevertWarning()
    {
        Reads("4", "8");
        _descriptor.PersistsAcrossRestart.Returns(false);

        Run(false, S(true, DriftLevel.Error));

        Assert.That(_log.Single().Level, Is.EqualTo(SettingLevel.Warning));
        Assert.That(_log.Single().Message, Does.Contain("reverts at the next restart"));
    }
}
