// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using Schema.Utility;
using SchemaQuench.Reporting;

namespace SchemaQuench.UnitTests;

/// <summary>
/// H1 drift: what counts as drift, how --DriftFailOn narrows it, how targets with the same plan group, and the exit code a
/// pipeline acts on.
/// </summary>
[TestFixture]
public class DriftTests
{
    private static readonly ChangeTarget Db1 = new("srv", "Shop");

    private static DriftUnit Unit(string database = "Shop", string schema = "", string template = "Main", bool failed = false) =>
        new("srv", database, schema, template, failed, false);

    private static ChangeAuditRow Row(string type, string name, string action, ChangeTarget target = null) =>
        new(type, name, action, Target: target ?? Db1);

    private static DriftReport Decide(IEnumerable<DriftUnit> units, IEnumerable<ChangeAuditRow> rows, DriftCapture capture = null, string failOn = null) =>
        DriftVerdict.Decide(units.ToList(), rows.ToList(), capture ?? new DriftCapture(), DriftFailOn.Parse(failOn));

    [Test]
    public void ATargetWhosePreviewChangesNothing_IsClean()
    {
        var report = Decide([Unit()], [Row("procedure", "Procedures/Get.sql", "unchanged")]);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.Targets.Single().Status, Is.EqualTo("clean"));
        });
    }

    [TestCase("wouldCreate")]
    [TestCase("wouldModify")]
    [TestCase("wouldRebuild")]
    [TestCase("wouldChange")]
    [TestCase("wouldDrop")]
    public void AnyChangeTheDeployWouldMake_IsDrift(string action)
    {
        var report = Decide([Unit()], [Row("column", "dbo.Orders.Region", action)]);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.True);
            Assert.That(report.Targets.Single().Status, Is.EqualTo("drifted"));
            Assert.That(report.Targets.Single().Counted, Is.EqualTo(1));
        });
    }

    // A server setting the deploy would change is recorded for the server, not for one of its databases; every target on
    // that server is one the deploy would change.
    [Test]
    public void AServerSettingTheDeployWouldChange_IsDriftOnEveryTargetOnThatServer()
    {
        var serverRow = Row("ServerSetting", "Configuration cost threshold for parallelism", "wouldChange", new ChangeTarget("SRV", null));
        var report = Decide([Unit(), Unit("Other")], [serverRow]);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.True);
            Assert.That(report.Targets.Select(t => t.Status), Is.EqualTo(new[] { "drifted", "drifted" }));
        });
        Assert.That(Decide([new DriftUnit("elsewhere", "Shop", "", "Main", false, false)], [serverRow]).Drifted, Is.False, "not a target on another server");
    }

    [TestCase("serverSetting", "ServerSetting", true)]
    [TestCase("databaseSetting", "DatabaseSetting", true)]
    [TestCase("table", "ServerSetting", false)]
    public void SettingsCanBeListedInDriftFailOn(string failOn, string type, bool counts) =>
        Assert.That(Decide([Unit()], [Row(type, "Parameter work_mem", "wouldChange")], failOn: failOn).Drifted, Is.EqualTo(counts));

    // Data delivery runs every deploy by design, a refused or downgraded change says nothing about state, and the grants a
    // re-applied module gets back follow the module, which counts on its own.
    [TestCase("wouldDeliver")]
    [TestCase("downgraded")]
    [TestCase("unchanged")]
    [TestCase("wouldReapply")]
    [TestCase("wouldResign")]
    public void ARowThatSaysNothingAboutState_IsNotDrift(string action)
    {
        Assert.That(Decide([Unit()], [Row("table", "dbo.Orders", action)]).Drifted, Is.False);
    }

    [Test]
    public void ADestructiveRow_IsNotCountedTwice()
    {
        var report = Decide([Unit()], [Row("column", "dbo.Orders.Old", "wouldDrop"), Row("column drop", "dbo.Orders.Old", "destructive")]);
        Assert.That(report.Targets.Single().Counted, Is.EqualTo(1));
    }

    // PreventDrop kept it, so a deploy would not change it: reported, not counted.
    [Test]
    public void ADropPreventDropSuppressed_IsExtraNotDrift()
    {
        var report = Decide([Unit()], [Row("table", "dbo.Legacy", "dropSuppressed")]);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.Extra.Single().ObjectName, Is.EqualTo("dbo.Legacy"));
        });
    }

    [Test]
    public void OnlyTheRowsOfATarget_CountForIt()
    {
        var other = new ChangeTarget("srv", "Other");
        var report = Decide([Unit(), Unit("Other")], [Row("table", "dbo.T", "wouldCreate", other)]);
        Assert.Multiple(() =>
        {
            Assert.That(report.Targets.Single(t => t.Database == "Shop").Status, Is.EqualTo("clean"));
            Assert.That(report.Targets.Single(t => t.Database == "Other").Status, Is.EqualTo("drifted"));
        });
    }

    [Test]
    public void AFailedTarget_IsFailedWhateverItRecorded()
    {
        var report = Decide([Unit(failed: true)], [Row("table", "dbo.T", "wouldCreate")]);
        Assert.That(report.Targets.Single().Status, Is.EqualTo("failed"));
    }

    [Test]
    public void AModuleTheProbeSaysChanged_IsDrift()
    {
        var capture = new DriftCapture();
        capture.RecordModule(Db1, "Procedures/Get.sql", DriftModuleState.WouldApply);
        var report = Decide([Unit()], [], capture);
        Assert.That(report.Targets.Single().Status, Is.EqualTo("drifted"));
    }

    // A module that is never stamped always "would apply", so it cannot be compared.
    [Test]
    public void AModuleThatCannotBeCompared_IsUnverifiableNotDrift()
    {
        var capture = new DriftCapture();
        capture.RecordModule(Db1, "Procedures/Get.sql", DriftModuleState.Unverifiable);
        var report = Decide([Unit()], [], capture);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.Targets.Single().Status, Is.EqualTo("unverifiable"));
            Assert.That(report.Unverifiable.Single().ObjectName, Is.EqualTo("Procedures/Get.sql"));
        });
    }

    // A check the preview could not make (notChecked, such as a held table's foreign keys without PROCESS) left the target
    // "clean" and the run printed "No drift" beside its exit code 1. The target is unverifiable, warned, and the last line
    // says not every target could be checked in full.
    [Test]
    public void ATargetWithACheckThePreviewCouldNotMake_IsUnverifiable_AndTheVerdictSaysSo()
    {
        var report = Decide([Unit()], [Row("foreign keys", "dbo.Orders", "notChecked")]);
        var lines = DriftVerdict.ConsoleLines(report).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.Targets.Single().Status, Is.EqualTo("unverifiable"), "a target with a check it could not make was reported clean");
            Assert.That(lines.Where(l => l.Warn).Select(l => l.Line), Has.Some.Contains("could not be compared or checked"));
            Assert.That(lines.Last().Line, Is.EqualTo("No drift counted on 1 target(s), but 1 could not be checked in full"));
        });
    }

    // Nothing counted is not "matches": a target whose modules cannot be compared is reported as a warning, so it exits 1
    // under ExitNonZeroOnWarning and 0 otherwise. A clean target's lines are not warnings.
    [Test]
    public void AnUnverifiableTarget_IsAWarning_AndACleanOneIsNot()
    {
        var capture = new DriftCapture();
        capture.RecordModule(Db1, "Procedures/Get.sql", DriftModuleState.Unverifiable);
        var unverifiable = DriftVerdict.ConsoleLines(Decide([Unit()], [], capture)).ToList();
        var clean = DriftVerdict.ConsoleLines(Decide([Unit()], [])).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(unverifiable.Where(l => l.Warn).Select(l => l.Line), Has.Some.Contains("could not be compared or checked"));
            Assert.That(clean.Where(l => l.Warn), Is.Empty);
        });
    }

    [Test]
    public void APendingMigration_IsReportedButNotCountedByDefault()
    {
        var capture = new DriftCapture();
        capture.RecordMigration(Db1, "Before/AddRegion.sql", "Before");
        var report = Decide([Unit()], [], capture);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.PendingMigrations.Single().ObjectName, Is.EqualTo("Before/AddRegion.sql"));
        });
    }

    [Test]
    public void APendingMigration_CountsWhenFailOnNamesMigrations()
    {
        var capture = new DriftCapture();
        capture.RecordMigration(Db1, "Before/AddRegion.sql", "Before");
        Assert.That(Decide([Unit()], [], capture, "migrations").Drifted, Is.True);
    }

    [Test]
    public void TheDefaultFailOn_IsEveryActionAndModules()
    {
        Assert.That(DriftFailOn.Parse(null).Tokens, Is.EqualTo(new[] { "create", "modify", "drop" }));
    }

    // The list the docs and the summary gave as the default until 2026.12.0. Read literally it counted modules alone.
    [TestCase("create,modify,drop,modules")]
    [TestCase("Modules; drop, create, modify")]
    [TestCase("create,modify,drop")]
    public void TheDefaultTypedIn_CountsWhatTheDefaultCounts(string typed)
    {
        Assert.Multiple(() =>
        {
            foreach (var type in new[] { "column", "policy", "partition", "edgeConstraint", "foreign key" })
                Assert.That(Decide([Unit()], [Row(type, "x", "wouldDrop")], failOn: typed).Drifted, Is.True, type);
            Assert.That(DriftFailOn.Parse(typed).Tokens, Is.EqualTo(DriftFailOn.Parse(null).Tokens));
        });
    }

    [TestCase("modules", "column", false)]
    [TestCase("create,modules", "column", false)]
    [TestCase("create,modify,drop,modules,table", "column", false)]
    [TestCase("policy", "policy", true)]
    [TestCase("partition", "partition", true)]
    [TestCase("edgeConstraint", "edgeConstraint", true)]
    [TestCase("table", "policy", false)]
    // A module a table change takes down and puts back.
    [TestCase("modules", "view", true)]
    [TestCase("modules", "schemaBoundModule", true)]
    [TestCase("table", "view", false)]
    public void ANamedType_CountsItsOwn(string failOn, string type, bool counts) =>
        Assert.That(Decide([Unit()], [Row(type, "x", "wouldDrop")], failOn: failOn).Drifted, Is.EqualTo(counts));

    [TestCase("drop", "column", "wouldModify", false)]
    [TestCase("drop", "column", "wouldDrop", true)]
    [TestCase("index", "column", "wouldDrop", false)]
    [TestCase("index", "index", "wouldCreate", true)]
    [TestCase("create,foreignKey", "foreign key", "wouldCreate", true)]
    [TestCase("create,foreignKey", "foreign key", "wouldDrop", false)]
    [TestCase("Domain Type", "domain type", "wouldModify", true)]
    public void FailOn_CountsARowWhenItsActionAndItsTypeAreBothListed(string failOn, string type, string action, bool counts)
    {
        Assert.That(Decide([Unit()], [Row(type, "x", action)], failOn: failOn).Drifted, Is.EqualTo(counts));
    }

    [Test]
    public void FailOn_ThatNamesATypeButNotModules_LeavesModulesOut()
    {
        var capture = new DriftCapture();
        capture.RecordModule(Db1, "Procedures/Get.sql", DriftModuleState.WouldApply);
        Assert.That(Decide([Unit()], [], capture, "table").Drifted, Is.False);
    }

    [Test]
    public void AnUnknownFailOnToken_StopsTheRunNamingIt()
    {
        var ex = Assert.Throws<RunFailedException>(() => DriftFailOn.Parse("create,colum"));
        Assert.That(ex!.Message, Does.Contain("colum").And.Contain("--DriftFailOn"));
    }

    // Tenants of one template with the same change make one group: the schema in each object name is not part of the plan.
    [Test]
    public void TargetsOfOneTemplateWithTheSamePlan_FormOneGroup()
    {
        var acme = new ChangeTarget("srv", "Shop", "t_acme");
        var bolt = new ChangeTarget("srv", "Shop", "t_bolt");
        var zeta = new ChangeTarget("srv", "Shop", "t_zeta");
        var report = Decide(
            [Unit(schema: "t_acme", template: "Tenant"), Unit(schema: "t_bolt", template: "Tenant"), Unit(schema: "t_zeta", template: "Tenant")],
            [Row("column", "t_acme.Orders.Region", "wouldModify", acme), Row("column", "t_bolt.Orders.Region", "wouldModify", bolt),
             Row("table", "t_zeta.Extra", "wouldCreate", zeta)]);
        Assert.Multiple(() =>
        {
            Assert.That(report.PlanGroups.Select(g => g.Targets).OrderByDescending(n => n), Is.EqualTo(new[] { 2, 1 }));
            Assert.That(report.PlanGroups.Single(g => g.Targets == 2).Sample, Is.EqualTo("srv.Shop.t_acme"));
            Assert.That(report.Targets.Single(t => t.Schema == "t_acme").Plan, Is.EqualTo(report.Targets.Single(t => t.Schema == "t_bolt").Plan));
        });
    }

    [TestCase(false, false, false, 0)]
    [TestCase(false, false, true, 1)]
    [TestCase(false, true, true, 5)]
    [TestCase(true, true, true, 2)]
    [TestCase(true, false, false, 2)]
    public void TheExitCode_PutsAFailureBeforeDriftBeforeAnIncompleteRun(bool failed, bool drifted, bool incomplete, int expected)
    {
        Assert.That(DriftVerdict.ExitCode(failed, drifted, incomplete), Is.EqualTo(expected));
    }

    private static DeploymentSummary Summary(RunMode mode, DriftReport drift) =>
        DeploymentSummaryAssembler.Assemble("P", "SqlServer", "2.9.0", DateTime.UtcNow, DateTime.UtcNow, mode, RunOutcome.Success, 5,
            false, Array.Empty<TargetResult>(), new RunTiming(), Array.Empty<MigrationScriptRun>(), Array.Empty<WhatIfRun>(),
            Array.Empty<FailureRecord>(), 0, new ChangeAuditCapture(), drift: drift, driftTier: 1);

    [Test]
    public void TheSummaryOfADriftRun_CarriesTheVerdictAndTheTier()
    {
        var report = Decide([Unit()], [Row("column", "dbo.Orders.Region", "wouldModify")]);
        var json = JObject.Parse(DeploymentSummaryJson.Serialize(Summary(RunMode.Drift, report)));
        Assert.Multiple(() =>
        {
            Assert.That((string)json.SelectToken("run.mode"), Is.EqualTo("Drift"));
            Assert.That((int?)json.SelectToken("run.driftTier"), Is.EqualTo(1));
            Assert.That((bool?)json.SelectToken("drift.drifted"), Is.True);
            Assert.That((string)json.SelectToken("drift.targets[0].changes[0].objectName"), Is.EqualTo("dbo.Orders.Region"));
            Assert.That(DeploymentSummaryText.Render(Summary(RunMode.Drift, report)), Does.Contain("## Drift").And.Contain("Drifted: yes"));
        });
    }

    [Test]
    public void TheSummaryOfAnyOtherRun_HasNoDriftBlock()
    {
        var json = JObject.Parse(DeploymentSummaryJson.Serialize(Summary(RunMode.WhatIf, null)));
        Assert.Multiple(() =>
        {
            Assert.That(json.SelectToken("drift")?.Type, Is.EqualTo(JTokenType.Null));
            Assert.That(json.SelectToken("run.driftTier")?.Type, Is.EqualTo(JTokenType.Null));
        });
    }

    [Test]
    public void TheConsole_SaysOneLinePerPlan_AndTheAnswer()
    {
        var acme = new ChangeTarget("srv", "Shop", "t_acme");
        var bolt = new ChangeTarget("srv", "Shop", "t_bolt");
        var report = Decide([Unit(schema: "t_acme", template: "Tenant"), Unit(schema: "t_bolt", template: "Tenant"), Unit(schema: "t_zeta", template: "Tenant")],
            [Row("column", "t_acme.Orders.Region", "wouldModify", acme), Row("column", "t_bolt.Orders.Region", "wouldModify", bolt)]);
        var lines = DriftVerdict.ConsoleLines(report).Select(l => l.Line).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Some.Contains("Tenant: drift").And.Some.Contains("on 2 of 3 target(s)"));
            Assert.That(lines, Has.Some.Contains("Tenant: no drift on 1 of 3 target(s), e.g. srv.Shop.t_zeta"));
            Assert.That(lines.Last(), Is.EqualTo("Drift found on 2 of 3 target(s)"));
        });
    }

    // Tier 2: the helpers' routines and tables are named in the helper database, nothing else is.
    [TestCase("CALL SchemaSmith_ModifiedTableQuench('P', 'shop', 1)", "CALL `drift`.SchemaSmith_ModifiedTableQuench('P', 'shop', 1)")]
    [TestCase("SELECT TextHash FROM SchemaSmith_ScriptStamp WHERE PathHash = 'x'", "SELECT TextHash FROM `drift`.SchemaSmith_ScriptStamp WHERE PathHash = 'x'")]
    [TestCase("DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Tables", "DROP TEMPORARY TABLE IF EXISTS `drift`._SchemaSmith_Tables")]
    [TestCase("SELECT SchemaSmith_IdentifierKey(TABLE_NAME) FROM information_schema.TABLES", "SELECT `drift`.SchemaSmith_IdentifierKey(TABLE_NAME) FROM information_schema.TABLES")]
    [TestCase("SELECT 1 FROM information_schema.TABLES WHERE TABLE_NAME = 'SchemaSmith_KindleStamp'", "SELECT 1 FROM information_schema.TABLES WHERE TABLE_NAME = 'SchemaSmith_KindleStamp'")]
    [TestCase("INSERT INTO `drift`.SchemaSmith_ExpressionMap SELECT * FROM `shop`.SchemaSmith_ExpressionMap", "INSERT INTO `drift`.SchemaSmith_ExpressionMap SELECT * FROM `shop`.SchemaSmith_ExpressionMap")]
    [TestCase("SET @schemasmith_destructive_policy = 'fail'", "SET @schemasmith_destructive_policy = 'fail'")]
    [TestCase("SELECT * FROM shop.Orders", "SELECT * FROM shop.Orders")]
    [TestCase("CALL SchemaSmith_TableQuench('P', 'shop', '[{\"Name\":\"SchemaSmith_Log\"}]')", "CALL `drift`.SchemaSmith_TableQuench('P', 'shop', '[{\"Name\":\"SchemaSmith_Log\"}]')")]
    [TestCase("SELECT 'it''s SchemaSmith_X' FROM SchemaSmith_Y", "SELECT 'it''s SchemaSmith_X' FROM `drift`.SchemaSmith_Y")]
    [TestCase(@"SELECT 'a\' SchemaSmith_Y'", @"SELECT 'a\' SchemaSmith_Y'")]
    [TestCase("SELECT \"x SchemaSmith_X\", `my SchemaSmith_T` FROM SchemaSmith_Y", "SELECT \"x SchemaSmith_X\", `my SchemaSmith_T` FROM `drift`.SchemaSmith_Y")]
    public void TheHelperDatabase_QualifiesOnlySchemaSmithNames(string sql, string expected)
    {
        Assert.That(DriftHelperDatabase.Qualify(sql, "drift"), Is.EqualTo(expected));
    }

    [Test]
    public void OnMySqlWithKindlingOn_AHelperDatabaseChoosesTier2_AndNoneIsRefused()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DriftTiers.Choose(Schema.Domain.Platform.MySQL, kindlingOff: false, "drift"), Is.EqualTo(2));
            Assert.That(DriftTiers.Choose(Schema.Domain.Platform.MariaDb, kindlingOff: true, "drift"), Is.EqualTo(0));
            Assert.That(DriftTiers.Choose(Schema.Domain.Platform.PostgreSQL, kindlingOff: false, null), Is.EqualTo(1));
            Assert.Throws<RunFailedException>(() => DriftTiers.Choose(Schema.Domain.Platform.MariaDb, kindlingOff: false, " "));
        });
    }

    // A foreign key another deploy set aside, and still has to put back, is that deploy's change, not one this one would
    // make: the target is clean and the exit code stays 0, whatever --DriftFailOn names.
    [TestCase(null)]
    [TestCase("create,modify,drop")]
    [TestCase("create")]
    public void AForeignKeyWaitingOnADeployStillRunning_IsNotDrift(string failOn)
    {
        var report = Decide([Unit()], [Row("foreignKey", "[dbo].[Lines].[FK_Lines_Orders]", "waiting")], failOn: failOn);
        Assert.Multiple(() =>
        {
            Assert.That(report.Drifted, Is.False);
            Assert.That(report.Targets.Single().Status, Is.EqualTo("clean"));
            Assert.That(report.Targets.Single().Changes, Is.Empty, "not among the target's changes");
            Assert.That(report.Extra, Is.Empty);
            Assert.That(DriftVerdict.ExitCode(anyFailed: false, report.Drifted, incomplete: false), Is.Zero);
        });
    }
}
