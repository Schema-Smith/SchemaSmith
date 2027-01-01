// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Reporting;
using SchemaQuench.Reporting;

namespace SchemaQuench.UnitTests;

/// <summary>
/// E4d: proves the PURE mapping from run-fact captures (E1 RunTiming, E4a TargetResult, E4b
/// MigrationScriptRun, E4c WhatIfRun, Group D FailureRecord) into the frozen v1
/// <see cref="DeploymentSummary"/> object graph. Asserts on the object graph directly — E2's
/// <c>DeploymentSummaryJsonTests</c> already covers serialization.
/// </summary>
[TestFixture]
public class DeploymentSummaryAssemblerTests
{
    private static readonly DateTime StartedUtc = new(2026, 7, 9, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FinishedUtc = new(2026, 7, 9, 10, 5, 0, DateTimeKind.Utc);

    private static RunTiming BuildTiming()
    {
        var timing = new RunTiming();
        timing.Record("[srv].[dbA]", "dbA", "ModifiedTables", 8021, 3, "TenantSchema");
        timing.Record("[srv].[dbA]", "dbA", "ForeignKeys", 10, 0, "TenantSchema");
        timing.Record("[srv].[dbB]", "dbB", "ModifiedTables", 100, 1, "TenantDatabase");
        return timing;
    }

    private static DeploymentSummary AssembleWith(
        RunMode mode = RunMode.Quench,
        IReadOnlyCollection<TargetResult> targets = null,
        RunTiming timing = null,
        IReadOnlyList<MigrationScriptRun> migrationScripts = null,
        IReadOnlyList<WhatIfRun> whatIfEntries = null,
        IReadOnlyList<FailureRecord> failures = null,
        long bottleneckThresholdMs = 5000,
        ChangeAuditCapture changeAudit = null,
        bool protectedModeEnabled = false,
        RunIdentity identity = null)
    {
        targets ??= new List<TargetResult>
        {
            new("[srv].[dbA]", "srv", "dbA", "sales", "TenantSchema", TargetOutcome.Success, 8031),
            new("[srv].[dbB]", "srv", "dbB", "", "TenantDatabase", TargetOutcome.Failed, 100)
        };
        timing ??= BuildTiming();
        migrationScripts ??= new List<MigrationScriptRun>();
        whatIfEntries ??= new List<WhatIfRun>();
        failures ??= new List<FailureRecord>();
        changeAudit ??= new ChangeAuditCapture();

        return DeploymentSummaryAssembler.Assemble(
            product: "MyProduct",
            platform: "PostgreSQL",
            toolVersion: "2.3.0",
            startedUtc: StartedUtc,
            finishedUtc: FinishedUtc,
            mode: mode,
            outcome: RunOutcome.PartialFailure,
            exitCode: 2,
            resumedFromCheckpoint: false,
            targets: targets,
            timing: timing,
            migrationScripts: migrationScripts,
            whatIfEntries: whatIfEntries,
            failures: failures,
            bottleneckThresholdMs: bottleneckThresholdMs,
            changeAudit: changeAudit,
            protectedModeEnabled: protectedModeEnabled,
            identity: identity);
    }

    // Two servers on one host, reached through Target:Port, read as the same server in the summary without the port.
    [Test]
    public void Assemble_CarriesEachTargetsPort()
    {
        var targets = new List<TargetResult>
        {
            new("[localhost].[chinook]", "localhost", "chinook", "", "Main", TargetOutcome.Success, 10, Port: "11433"),
            new("[localhost].[chinook]", "localhost", "chinook", "", "Main", TargetOutcome.Success, 10, Port: "15432"),
            new("[other].[db]", "other", "db", "", "Main", TargetOutcome.Success, 10)
        };

        var mapped = AssembleWith(targets: targets).Targets;

        Assert.That(mapped.Select(t => t.Port), Is.EqualTo(new[] { "11433", "15432", null }));
    }

    [TestCase("11433", Platform.PostgreSQL, "localhost", "11433", TestName = "PortForAServer_FromTargetPort")]
    [TestCase(" 3306 ", Platform.MariaDb, "localhost", "3306", TestName = "PortForAServer_Trimmed")]
    [TestCase(null, Platform.MySQL, "localhost", null, TestName = "PortForAServer_NoneSet")]
    [TestCase("1433", Platform.SqlServer, "db01", "1433", TestName = "PortForAServer_SqlServerAppended")]
    [TestCase("1433", Platform.SqlServer, "db01,1434", null, TestName = "PortForAServer_SqlServerNameCarriesItsOwn")]
    public void PortFor_IsThePortTheConnectionUsed(string configured, Platform platform, string server, string expected)
    {
        Assert.That(ProductQuench.PortFor(configured, platform, server), Is.EqualTo(expected));
    }

    [Test]
    public void Assemble_CarriesTheRunIdentity()
    {
        var id = Guid.NewGuid();
        var resumed = Guid.NewGuid();
        var identity = new RunIdentity(id, "2026.11.3", resumed, new PackageIdentity("sha256:ab", 4),
            new RunSource("acme/db", "4f2a9c1", "main", "git"), new CiInfo("Other", "p", "7", null, null, null, null),
            new RunHost("BUILD01", "svc"));

        var run = AssembleWith(identity: identity).Run;

        Assert.That(run.Id, Is.EqualTo(id));
        Assert.That(run.Label, Is.EqualTo("2026.11.3"));
        Assert.That(run.ResumesRunId, Is.EqualTo(resumed));
        Assert.That(run.Package, Is.EqualTo(identity.Package));
        Assert.That(run.Source, Is.EqualTo(identity.Source));
        Assert.That(run.Ci, Is.EqualTo(identity.Ci));
        Assert.That(run.Host, Is.EqualTo(identity.Host));
    }

    [Test]
    public void Assemble_WithoutAnIdentity_LeavesTheRunIdentityPropertiesNull()
    {
        var run = AssembleWith().Run;

        Assert.That(new object[] { run.Id, run.Label, run.ResumesRunId, run.Package, run.Source, run.Ci, run.Host }, Is.All.Null);
    }

    // D12: what the settings steps found, counted per scope; absent when the package declares no settings.
    [Test]
    public void Assemble_Settings_CountsEachScopesOutcomes()
    {
        var audit = new ChangeAuditCapture();
        audit.Record("ServerSetting", "Configuration max degree of parallelism", "changed");
        audit.Record("ServerSetting", "Configuration user connections", "pendingRestart");
        audit.Record("DatabaseSetting", "Option RECOVERY", "drift");
        audit.Record("DatabaseSetting", "Option AUTO_CLOSE", "drift");
        audit.Record("DatabaseSetting", "ScopedConfiguration MAXDOP", "fixFailed");
        audit.Record("table", "dbo.t", "created");

        var settings = AssembleWith(changeAudit: audit).SettingOutcomes;

        Assert.Multiple(() =>
        {
            Assert.That(settings.Server, Is.EqualTo(new SettingsScopeCounts(Changed: 1, PendingRestart: 1, Drift: 0, FixFailed: 0, Unfixable: 0, WouldChange: 0)));
            Assert.That(settings.Database, Is.EqualTo(new SettingsScopeCounts(Changed: 0, PendingRestart: 0, Drift: 2, FixFailed: 1, Unfixable: 0, WouldChange: 0)));
        });
    }

    [Test]
    public void Assemble_Settings_AbsentWithoutSettingRows_AndAScopeWithoutRowsIsNull()
    {
        var audit = new ChangeAuditCapture();
        audit.Record("table", "dbo.t", "created");
        Assert.That(AssembleWith(changeAudit: audit).SettingOutcomes, Is.Null);

        audit.Record("DatabaseSetting", "Option RECOVERY", "wouldChange");
        var settings = AssembleWith(changeAudit: audit).SettingOutcomes;
        Assert.That(settings.Server, Is.Null);
        Assert.That(settings.Database.WouldChange, Is.EqualTo(1));
    }

    [Test]
    public void Assemble_SettingRows_StayInTheDetail()
    {
        var audit = new ChangeAuditCapture();
        audit.MarkInstrumented();
        audit.Record("DatabaseSetting", "Option RECOVERY", "changed");

        Assert.That(AssembleWith(changeAudit: audit).ObjectChanges.Details.Select(d => $"{d.ObjectType} {d.ObjectName} {d.Action}"),
            Has.Member("DatabaseSetting Option RECOVERY changed"));
    }

    [Test]
    public void Assemble_PreventDrop_NullWhenProtectionOff()
    {
        Assert.That(AssembleWith(protectedModeEnabled: false).PreventDrop, Is.Null);
    }

    [Test]
    public void Assemble_PreventDrop_ManifestFromWouldDropRows_WhenProtectionOn()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.Orders", "dropSuppressed");
        cap.Record("table", "dbo.Audit", "dropSuppressed");
        cap.Record("table", "dbo.Kept", "created"); // not a dropSuppressed — must not appear in the manifest
        cap.MarkInstrumented();

        var summary = AssembleWith(changeAudit: cap, protectedModeEnabled: true);

        Assert.That(summary.PreventDrop, Is.Not.Null);
        Assert.That(summary.PreventDrop.Enabled, Is.True);
        Assert.That(summary.PreventDrop.WouldDrop.Select(w => w.ObjectName),
            Is.EquivalentTo(new[] { "dbo.Orders", "dbo.Audit" }));
        // dropSuppressed rows are protection-suppressed, not changes that occurred — excluded from object-change detail.
        Assert.That(summary.ObjectChanges.Details.Select(d => d.Action), Does.Not.Contain("dropSuppressed"));
    }

    // A table whose engine and collation both change is one table modified, though each option writes its own row; the
    // same name on another target is another table.
    [TestCase("modified")]
    [TestCase("wouldModify")]
    public void Assemble_ObjectChanges_CountEachObjectOnce_PerTarget(string action)
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "orders", action, detail: "ENGINE: InnoDB -> MyISAM", target: new ChangeTarget("srv", "db1", null));
        cap.Record("table", "orders", action, detail: "COLLATE: utf8mb4_unicode_ci -> utf8mb4_bin", target: new ChangeTarget("srv", "db1", null));
        cap.Record("table", "orders", action, target: new ChangeTarget("srv", "db2", null));
        cap.Record("column", "orders.total", action, target: new ChangeTarget("srv", "db1", null));
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.That(oc.Modified.Tables, Is.EqualTo(2), "orders on db1 once, orders on db2 once");
        Assert.That(oc.Modified.Columns, Is.EqualTo(1));
        Assert.That(oc.Details, Has.Count.EqualTo(4), "the detail keeps every row, so each option change stays visible");
    }

    [TestCase("renamed", "modified")]
    [TestCase("wouldRename", "wouldModify")]
    public void Assemble_ObjectChanges_ARenamedAndModifiedObject_CountsOnce(string rename, string modify)
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.Orders", rename, detail: "dbo.OrdersOld");
        cap.Record("table", "dbo.Orders", modify);
        cap.Record("column", "dbo.Orders.Total", rename, detail: "dbo.Orders.Amount");
        cap.Record("column", "dbo.Orders.Total", modify);
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.That(oc.Modified.Tables, Is.EqualTo(1), "one table, renamed and changed");
        Assert.That(oc.Modified.Columns, Is.EqualTo(1), "one column, renamed and changed");
    }

    [TestCase("wouldRefuse")]
    [TestCase("wouldFail")]
    public void Assemble_ObjectChanges_ARefusalAPreviewFound_IsListedOnce_WithItsReason_AndNotCounted(string action)
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.t", action, detail: "why");
        cap.Record("table", "dbo.t", action, detail: "why");
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.That(oc.Details.Select(d => (d.ObjectName, d.Action, d.Reason)), Is.EqualTo(new[] { ("dbo.t", action, "why") }));
        Assert.That((oc.Created.Tables, oc.Modified.Tables, oc.Dropped.Tables), Is.EqualTo((0, 0, 0)));
    }

    [TestCase("created", "dropped", "renamed")]
    [TestCase("wouldCreate", "wouldDrop", "wouldRename")]
    public void Assemble_ObjectChanges_XmlAndFullTextIndexes_CountAsIndexes(string create, string drop, string rename)
    {
        var cap = new ChangeAuditCapture();
        cap.Record("index", "[dbo].[Orders].[IX_Orders]", create);
        cap.Record("xmlIndex", "[dbo].[Orders].[XI_Doc]", drop);
        cap.Record("xmlIndex", "[dbo].[Orders].[XI_Doc]", create);
        cap.Record("fullTextIndex", "[dbo].[Orders]", drop);
        cap.Record("fullTextIndex", "[dbo].[Orders]", create);
        cap.Record("xmlIndex", "[dbo].[Orders].[XI_New]", rename, detail: "[dbo].[Orders].[XI_Old]");
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.That(oc.Created.Indexes, Is.EqualTo(3), "the index, the re-created XML index and the re-created full-text index");
        Assert.That(oc.Dropped.Indexes, Is.EqualTo(2), "the XML index and the full-text index dropped to be re-created");
        Assert.That(oc.Details.Count(d => d.Action == rename), Is.EqualTo(1), "an XML index rename is listed, not counted");
    }

    [Test]
    public void Assemble_ObjectChanges_WhatIfWouldActions_MapIntoCreatedModifiedDroppedBuckets()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.New", "wouldCreate");
        cap.Record("index", "dbo.New.IX_New", "wouldCreate");
        cap.Record("column", "dbo.Existing.Name", "wouldModify");
        cap.Record("foreignKey", "dbo.Existing.FK_Old", "wouldDrop");
        cap.Record("constraint", "dbo.Existing.CK_Old", "wouldDrop");
        cap.Record("column", "dbo.Existing.Phone", "wouldDrop");
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.That(oc.Created.Tables, Is.EqualTo(1), "wouldCreate table maps into created.tables");
        Assert.That(oc.Created.Indexes, Is.EqualTo(1), "wouldCreate index maps into created.indexes");
        Assert.That(oc.Modified.Columns, Is.EqualTo(1), "wouldModify column maps into modified.columns");
        Assert.That(oc.Dropped.ForeignKeys, Is.EqualTo(1), "wouldDrop FK maps into dropped.foreignKeys");
        Assert.That(oc.Dropped.Constraints, Is.EqualTo(1), "wouldDrop constraint maps into dropped.constraints");
        Assert.That(oc.Dropped.Columns, Is.EqualTo(1), "wouldDrop column maps into dropped.columns (#607)");
        // WhatIf previews ARE changes — they stay in the detail (unlike protection-suppressed dropSuppressed).
        Assert.That(oc.Details.Select(d => d.Action),
            Is.EquivalentTo(new[] { "wouldCreate", "wouldCreate", "wouldModify", "wouldDrop", "wouldDrop", "wouldDrop" }));
    }

    // A type with no count of its own must not leave the counts at zero beside a list that shows the drop.
    [Test]
    public void Assemble_ObjectChanges_ADropOfATypeWithNoCountOfItsOwn_IsCountedAsOther([Values] bool preview)
    {
        var cap = new ChangeAuditCapture();
        var drop = preview ? "wouldDrop" : "dropped";
        cap.Record("event", "shop.nightly", drop);
        cap.Record("event", "shop.nightly", drop);
        cap.Record("event", "shop.weekly", drop);
        cap.Record("indexedView", "dbo.v", drop);
        cap.Record("index", "dbo.t.ix", drop);
        cap.Record("event", "shop.new", "created");
        cap.Record("view", "dbo.kept", "dropSuppressed");
        cap.MarkInstrumented();

        var summary = AssembleWith(mode: preview ? RunMode.WhatIf : RunMode.Quench, changeAudit: cap);

        Assert.That(summary.ObjectChanges.Dropped, Is.EqualTo(new DroppedCounts(0, 0, 1, 0, 0, Other: 3)));
        Assert.That(DeploymentSummaryText.Render(summary), Does.Contain("- Dropped: tables=0, columns=0, indexes=1, constraints=0, foreignKeys=0, other=3"));
    }

    // PostgreSQL cannot remove an enum value, so a real run records the drop as one it would make.
    [Test]
    public void Assemble_ObjectChanges_ADropARealRunCouldNotMake_IsNotCounted()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("enum value", "public.mood.sad", "wouldDrop");
        cap.MarkInstrumented();

        Assert.That(AssembleWith(mode: RunMode.Quench, changeAudit: cap).ObjectChanges.Dropped.Other, Is.Zero);
    }

    [Test]
    public void Assemble_PreventDrop_EmptyManifest_WhenProtectionOnButNothingSuppressed()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.Orders", "created");
        cap.MarkInstrumented();

        var summary = AssembleWith(changeAudit: cap, protectedModeEnabled: true);

        Assert.That(summary.PreventDrop, Is.Not.Null);
        Assert.That(summary.PreventDrop.Enabled, Is.True);
        Assert.That(summary.PreventDrop.WouldDrop, Is.Empty);
    }

    [Test]
    public void Assemble_UnsupportedDowngrade_NullWhenNoDowngradeRows()
    {
        Assert.That(AssembleWith().UnsupportedDowngrade, Is.Null);
    }

    // A delivery downgrade is recorded on the C# side, and a run that changes no tables (a datafix profile) never
    // drains the procedures' audit, so it is not instrumented: the run exited 1 "Incomplete" with no manifest saying why.
    [Test]
    public void Assemble_UnsupportedDowngrade_ManifestEvenWhenTheTableAuditDidNotRun()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("JSON data delivery (SQL Server compat 130)", "dbo.Orders", "downgraded");

        var summary = AssembleWith(changeAudit: cap);

        Assert.That(summary.UnsupportedDowngrade?.Downgrades.Select(d => d.ObjectName), Is.EquivalentTo(new[] { "dbo.Orders" }));
    }

    [Test]
    public void Assemble_UnsupportedDowngrade_ManifestFromDowngradeRows()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("NULLS NOT DISTINCT (PG15)", "public.t.uq_t", "downgraded");
        cap.Record("index", "public.t.ix_t", "created"); // not a downgrade — must not appear in the manifest
        cap.MarkInstrumented();

        var summary = AssembleWith(changeAudit: cap);

        Assert.That(summary.UnsupportedDowngrade, Is.Not.Null);
        Assert.That(summary.UnsupportedDowngrade.Downgrades.Select(d => d.Feature),
            Is.EquivalentTo(new[] { "NULLS NOT DISTINCT (PG15)" }));
        Assert.That(summary.UnsupportedDowngrade.Downgrades.Select(d => d.ObjectName),
            Is.EquivalentTo(new[] { "public.t.uq_t" }));
        // downgrade rows are manifest items, not object-change detail.
        Assert.That(summary.ObjectChanges.Details.Select(d => d.Action), Does.Not.Contain("downgraded"));
    }

    // A run over several targets downgraded the same feature on some of them; each entry says where.
    [Test]
    public void Assemble_UnsupportedDowngrade_NamesTheTargetOfEachEntry()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("NULLS NOT DISTINCT (PG15)", "public.t.uq_t", "downgraded", target: new ChangeTarget("pg14", "Orders"));
        cap.Record("NULLS NOT DISTINCT (PG15)", "t.uq_t", "downgraded", target: new ChangeTarget("pg14", "Tenants", "acme"));

        var summary = AssembleWith(changeAudit: cap);

        Assert.That(summary.UnsupportedDowngrade?.Downgrades.Select(d => (d.ObjectName, d.Server, d.Database, d.Schema)),
            Is.EquivalentTo(new[] { ("public.t.uq_t", "pg14", "Orders", (string)null), ("t.uq_t", "pg14", "Tenants", "acme") }));
    }

    [Test]
    public void Assemble_AggregatesChangeAudit_WhenInstrumented()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.Orders", "created");
        cap.Record("index", "dbo.Orders.IX_1", "created");
        cap.Record("column", "dbo.Orders.Status", "modified");
        cap.Record("foreignKey", "dbo.Orders.FK_Cust", "dropped");
        cap.RecordRan("procedure", "Procedures/usp_Get.sql");
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap).ObjectChanges;

        Assert.That(oc.Instrumented, Is.True);
        Assert.That(oc.Created.Tables, Is.EqualTo(1));
        Assert.That(oc.Created.Indexes, Is.EqualTo(1));
        Assert.That(oc.Modified.Columns, Is.EqualTo(1));
        Assert.That(oc.Dropped.ForeignKeys, Is.EqualTo(1));
        Assert.That(oc.ScriptsRan, Is.EqualTo(1));
        Assert.That(oc.Details, Has.Count.EqualTo(5));
    }

    [Test]
    public void Assemble_CountsCreatedColumns_WhenColumnAdded()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("column", "dbo.Orders.NewCol", "created");
        cap.Record("column", "dbo.Orders.PreviewCol", "wouldCreate");
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap).ObjectChanges;

        Assert.That(oc.Created.Columns, Is.EqualTo(2));
    }

    [Test]
    public void Assemble_NotInstrumented_WhenCaptureNotMarked()
    {
        var oc = AssembleWith(changeAudit: new ChangeAuditCapture()).ObjectChanges;

        Assert.That(oc.Instrumented, Is.False);
        Assert.That(oc.ScriptsRan, Is.EqualTo(0));
        Assert.That(oc.Created.Tables, Is.EqualTo(0));
    }

    // A WhatIf into a database CreateIfMissing would create reads no audit, and the summary dropped the one row it had: the
    // preview said nothing would happen.
    [Test]
    public void Assemble_NotInstrumented_KeepsTheDatabaseItWouldCreate_AndCountsNothing()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("database", "shop_test", "wouldCreate", target: new ChangeTarget("localhost", "shop_test"));
        cap.RecordRan("procedure", "dbo.GetOrders", new ChangeTarget("localhost", "shop_test"));

        var oc = AssembleWith(changeAudit: cap).ObjectChanges;

        Assert.Multiple(() =>
        {
            Assert.That(oc.Instrumented, Is.False);
            Assert.That(oc.Details, Is.EqualTo(new[] { new ObjectChangeDetail("database", "shop_test", "wouldCreate", Server: "localhost", Database: "shop_test") }));
            Assert.That(oc.ScriptsRan, Is.EqualTo(0));
            Assert.That(oc.Created, Is.EqualTo(new CreatedCounts(0, 0, 0, 0, 0, 0, 0, 0)));
        });
    }

    [Test]
    public void Assemble_MapsRunMetadata_Verbatim()
    {
        var summary = AssembleWith();

        // Pinned deliberately: the version is the contract's own statement that its shape changed,
        // so a field added without bumping it should redden here rather than ship silently.
        Assert.That(summary.SchemaVersion, Is.EqualTo("1.5"));
        Assert.That(summary.Tool, Is.EqualTo("SchemaQuench"));
        Assert.That(summary.ToolVersion, Is.EqualTo("2.3.0"));

        Assert.That(summary.Run.Product, Is.EqualTo("MyProduct"));
        Assert.That(summary.Run.Platform, Is.EqualTo("PostgreSQL"));
        Assert.That(summary.Run.StartedUtc, Is.EqualTo(StartedUtc));
        Assert.That(summary.Run.FinishedUtc, Is.EqualTo(FinishedUtc));
        Assert.That(summary.Run.DurationMs, Is.EqualTo(summary.Timing.TotalMs));
        Assert.That(summary.Run.Mode, Is.EqualTo(RunMode.Quench));
        Assert.That(summary.Run.Outcome, Is.EqualTo(RunOutcome.PartialFailure));
        Assert.That(summary.Run.ExitCode, Is.EqualTo(2));
        Assert.That(summary.Run.ResumedFromCheckpoint, Is.False);
    }

    [Test]
    public void Assemble_MapsTargets_OutcomeAndDuration_AndEmptySchemaToNull()
    {
        var summary = AssembleWith();

        var dbA = summary.Targets.Single(t => t.Database == "dbA");
        Assert.That(dbA.Server, Is.EqualTo("srv"));
        Assert.That(dbA.Schema, Is.EqualTo("sales"));
        Assert.That(dbA.Template, Is.EqualTo("TenantSchema"));
        Assert.That(dbA.Outcome, Is.EqualTo(TargetOutcome.Success));
        Assert.That(dbA.DurationMs, Is.EqualTo(8031));

        var dbB = summary.Targets.Single(t => t.Database == "dbB");
        Assert.That(dbB.Schema, Is.Null, "empty Schema on a DB-level target must map to null");
        Assert.That(dbB.Outcome, Is.EqualTo(TargetOutcome.Failed));
    }

    [Test]
    public void Assemble_PopulatesPerTargetSlots_OnlyFromThatTargetsScope()
    {
        var summary = AssembleWith();

        var dbA = summary.Targets.Single(t => t.Database == "dbA");
        Assert.That(dbA.Slots.Select(s => s.Slot), Is.EquivalentTo(new[] { "ModifiedTables", "ForeignKeys" }));
        Assert.That(dbA.Slots.Single(s => s.Slot == "ModifiedTables").DurationMs, Is.EqualTo(8021));
        Assert.That(dbA.Slots.Single(s => s.Slot == "ModifiedTables").ScriptsRun, Is.EqualTo(3));

        var dbB = summary.Targets.Single(t => t.Database == "dbB");
        Assert.That(dbB.Slots.Select(s => s.Slot), Is.EquivalentTo(new[] { "ModifiedTables" }));
        Assert.That(dbB.Slots.Single().DurationMs, Is.EqualTo(100));
    }

    [Test]
    public void Assemble_MapsMigrationScripts_OutcomeRan_AndEmptySchemaDatabaseToNull()
    {
        var scripts = new List<MigrationScriptRun>
        {
            new("srv", "dbA", "sales", "TenantSchema", "Before", "Scripts/Before/001.sql"),
            new("srv", "", "", "", "After", "Product/After/reindex.sql")
        };

        var summary = AssembleWith(migrationScripts: scripts);

        var scoped = summary.MigrationScripts.Single(m => m.Path == "Scripts/Before/001.sql");
        Assert.That(scoped.Slot, Is.EqualTo("Before"));
        Assert.That(scoped.Template, Is.EqualTo("TenantSchema"));
        Assert.That(scoped.Schema, Is.EqualTo("sales"));
        Assert.That(scoped.Server, Is.EqualTo("srv"));
        Assert.That(scoped.Database, Is.EqualTo("dbA"));
        Assert.That(scoped.Outcome, Is.EqualTo("Ran"));

        var productLevel = summary.MigrationScripts.Single(m => m.Path == "Product/After/reindex.sql");
        Assert.That(productLevel.Schema, Is.Null, "empty Schema must map to null");
        Assert.That(productLevel.Database, Is.Null, "empty Database must map to null");
        Assert.That(productLevel.Template, Is.EqualTo(""), "empty Template is left as-is (product-level scripts have no template)");
        Assert.That(productLevel.Outcome, Is.EqualTo("Ran"));
    }

    [Test]
    public void Assemble_MapsTimingAggregates_FromRunTiming_UsingPassedBottleneckThreshold()
    {
        var timing = BuildTiming();

        var summary = AssembleWith(timing: timing, bottleneckThresholdMs: 5000);

        Assert.That(summary.Timing.TotalMs, Is.EqualTo(timing.TotalMs));
        Assert.That(summary.Run.DurationMs, Is.EqualTo(timing.TotalMs));
        Assert.That(summary.Timing.BySlot.Select(s => s.Slot), Is.EquivalentTo(new[] { "ModifiedTables", "ForeignKeys" }));
        Assert.That(summary.Timing.ByDatabase.Select(d => d.Database), Is.EquivalentTo(new[] { "dbA", "dbB" }));

        // 8021ms entry is over the 5000ms threshold; 10ms and 100ms are not.
        Assert.That(summary.Timing.Bottlenecks.Count, Is.EqualTo(1));
        Assert.That(summary.Timing.Bottlenecks[0].DurationMs, Is.EqualTo(8021));
    }

    [Test]
    public void Assemble_PassesFailuresThrough()
    {
        var failure = new FailureRecord("AfterScripts", "[srv].[dbA]", "boom", new List<string> { "line 1" }, "artifact.sql");

        var summary = AssembleWith(failures: new List<FailureRecord> { failure });

        Assert.That(summary.Failures.Count, Is.EqualTo(1));
        Assert.That(summary.Failures[0], Is.EqualTo(failure));
    }

    [Test]
    public void Assemble_WhatIfMode_GroupsEntriesByCategory()
    {
        var entries = new List<WhatIfRun>
        {
            new(WhatIfCategory.Apply, "[srv].[dbA]", "ALTER TABLE ..."),
            new(WhatIfCategory.Skip, "[srv].[dbA]", "Scripts/Templates/002.sql"),
            new(WhatIfCategory.Deliver, "[srv].[dbA]", "Scripts/Data/003.sql"),
            new(WhatIfCategory.Apply, "[srv].[dbB]", "CREATE INDEX ...")
        };

        var summary = AssembleWith(mode: RunMode.WhatIf, whatIfEntries: entries);

        Assert.That(summary.WhatIf, Is.Not.Null);
        Assert.That(summary.WhatIf.WouldApply.Count, Is.EqualTo(2));
        Assert.That(summary.WhatIf.WouldApply.Select(e => e.Script), Does.Contain("ALTER TABLE ..."));
        Assert.That(summary.WhatIf.WouldApply.Select(e => e.Script), Does.Contain("CREATE INDEX ..."));

        Assert.That(summary.WhatIf.WouldSkip.Count, Is.EqualTo(1));
        Assert.That(summary.WhatIf.WouldSkip[0].Scope, Is.EqualTo("[srv].[dbA]"));
        Assert.That(summary.WhatIf.WouldSkip[0].Script, Is.EqualTo("Scripts/Templates/002.sql"));

        Assert.That(summary.WhatIf.WouldDeliver.Count, Is.EqualTo(1));
        Assert.That(summary.WhatIf.WouldDeliver[0].Script, Is.EqualTo("Scripts/Data/003.sql"));
    }

    [Test]
    public void Assemble_WhatIfMode_DedupesMultiPassEntries_ByScopeAndScript()
    {
        // Mirrors the multi-pass object-script producer: one script logged 4 times (SQL Server-style
        // pass count) across 5 scopes should collapse to exactly one entry per scope, not 5 x 4.
        var scopes = new[] { "[srv].[dbA]", "[srv].[dbB]", "[srv].[dbC]", "[srv].[dbD]", "[srv].[dbE]" };
        const string script = "Scripts/Objects/vwSales.sql";
        const int passes = 4;

        var entries = new List<WhatIfRun>();
        foreach (var scope in scopes)
            for (var pass = 0; pass < passes; pass++)
                entries.Add(new WhatIfRun(WhatIfCategory.Apply, scope, script));

        var summary = AssembleWith(mode: RunMode.WhatIf, whatIfEntries: entries);

        Assert.That(summary.WhatIf.WouldApply.Count, Is.EqualTo(scopes.Length),
            "one entry per scope, not one per (scope, pass)");
        Assert.That(summary.WhatIf.WouldApply.Select(e => e.Scope), Is.EqualTo(scopes),
            "first-occurrence order must survive dedup — no hash-based reordering");
    }

    [Test]
    public void Assemble_WhatIfMode_DedupesWouldSkipAndWouldDeliver_SameAsWouldApply()
    {
        var entries = new List<WhatIfRun>
        {
            new(WhatIfCategory.Skip, "[srv].[dbA]", "Scripts/Templates/002.sql"),
            new(WhatIfCategory.Skip, "[srv].[dbA]", "Scripts/Templates/002.sql"),
            new(WhatIfCategory.Deliver, "[srv].[dbA]", "Scripts/Data/003.sql"),
            new(WhatIfCategory.Deliver, "[srv].[dbA]", "Scripts/Data/003.sql"),
            new(WhatIfCategory.Deliver, "[srv].[dbA]", "Scripts/Data/003.sql")
        };

        var summary = AssembleWith(mode: RunMode.WhatIf, whatIfEntries: entries);

        Assert.That(summary.WhatIf.WouldSkip.Count, Is.EqualTo(1));
        Assert.That(summary.WhatIf.WouldDeliver.Count, Is.EqualTo(1));
    }

    [Test]
    public void Assemble_WhatIfMode_DistinctScriptsInSameScope_AllKept()
    {
        // Dedup keys on (scope, script), not scope alone — two distinct scripts in one scope
        // are both real entries, even if each is itself repeated across passes.
        var entries = new List<WhatIfRun>
        {
            new(WhatIfCategory.Apply, "[srv].[dbA]", "Scripts/Objects/vwSales.sql"),
            new(WhatIfCategory.Apply, "[srv].[dbA]", "Scripts/Objects/vwSales.sql"),
            new(WhatIfCategory.Apply, "[srv].[dbA]", "Scripts/Objects/prcTotals.sql")
        };

        var summary = AssembleWith(mode: RunMode.WhatIf, whatIfEntries: entries);

        Assert.That(summary.WhatIf.WouldApply.Count, Is.EqualTo(2));
        Assert.That(summary.WhatIf.WouldApply.Select(e => e.Script),
            Is.EqualTo(new[] { "Scripts/Objects/vwSales.sql", "Scripts/Objects/prcTotals.sql" }));
    }

    [Test]
    public void Assemble_NonWhatIfMode_WhatIfIsNull_EvenWhenEntriesNonEmpty()
    {
        var entries = new List<WhatIfRun> { new(WhatIfCategory.Apply, "[srv].[dbA]", "ALTER TABLE ...") };

        var summary = AssembleWith(mode: RunMode.Quench, whatIfEntries: entries);

        Assert.That(summary.WhatIf, Is.Null, "mode governs WhatIf presence, not entry count");
    }

    [Test]
    public void Assemble_ObjectChanges_NotInstrumented_AllCountsZero()
    {
        var summary = AssembleWith();

        Assert.That(summary.ObjectChanges.Instrumented, Is.False);
        Assert.That(summary.ObjectChanges.Created, Is.EqualTo(new CreatedCounts(0, 0, 0, 0, 0, 0, 0, 0)));
        Assert.That(summary.ObjectChanges.Modified, Is.EqualTo(new ModifiedCounts(0, 0)));
        Assert.That(summary.ObjectChanges.Dropped, Is.EqualTo(new DroppedCounts(0, 0, 0, 0, 0)));
        Assert.That(summary.ObjectChanges.Details, Is.Empty);
    }

    // A fleet run makes the same change in many places, and the detail named none of them.
    [Test]
    public void Assemble_ObjectChangeDetails_NameWhereEachChangeWasMade()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("table", "dbo.T", "created", target: new ChangeTarget("srv", "dbA", "sales"));
        cap.Record("table", "dbo.T", "created", target: new ChangeTarget("srv", "dbB"));
        cap.MarkInstrumented();

        var details = AssembleWith(changeAudit: cap).ObjectChanges.Details;

        Assert.That(details.Select(d => $"{d.Server}/{d.Database}/{d.Schema}"), Is.EqualTo(new[] { "srv/dbA/sales", "srv/dbB/" }));
    }

    // A foreign key left to the deploy that set it aside is not a change this run made or would make: listed, with why,
    // and counted nowhere.
    [TestCase("waiting")]
    public void Assemble_AForeignKeyWaitingOnADeployStillRunning_IsListedWithItsReason_AndNotCounted(string action)
    {
        var cap = new ChangeAuditCapture();
        cap.Record("foreignKey", "[dbo].[Lines].[FK_Lines_Orders]", action, reason: ModuleRunReason.SetAsideByARunningDeploy);
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.Multiple(() =>
        {
            var detail = oc.Details.Single();
            Assert.That(detail.Action, Is.EqualTo("waiting"));
            Assert.That(detail.Reason, Is.EqualTo("setAsideByARunningDeploy"));
            Assert.That(oc.Created.ForeignKeys, Is.Zero);
            Assert.That(oc.Dropped.ForeignKeys, Is.Zero);
        });
    }

    // A foreign key a stopped run recorded disabled or not trusted, put back enabled and trusted, was created by this run: it is
    // counted, and its row says why it is not as it was.
    [Test]
    public void Assemble_AForeignKeyRestoredStrongerThanRecorded_IsCounted_AndCarriesItsReason()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("foreignKey", "[dbo].[Lines].[FK_Lines_Orders]", "created", reason: ModuleRunReason.RestoredStrongerThanRecorded);
        cap.MarkInstrumented();

        var oc = AssembleWith(changeAudit: cap, protectedModeEnabled: false).ObjectChanges;

        Assert.Multiple(() =>
        {
            var detail = oc.Details.Single();
            Assert.That(detail.Action, Is.EqualTo("created"));
            Assert.That(detail.Reason, Is.EqualTo("restoredStrongerThanRecorded"));
            Assert.That(oc.Created.ForeignKeys, Is.EqualTo(1));
        });
    }
}
