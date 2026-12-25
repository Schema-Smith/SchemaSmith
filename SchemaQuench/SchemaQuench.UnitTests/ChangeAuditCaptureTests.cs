// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class ChangeAuditCaptureTests
{
    [Test]
    public void Record_And_Snapshot_RoundTrips_AndRanUsesRanAction()
    {
        var cap = new ChangeAuditCapture();
        Assert.That(cap.Instrumented, Is.False);

        cap.Record("table", "dbo.Orders", "created");
        cap.RecordRan("procedure", "Procedures/usp_Get.sql");
        cap.MarkInstrumented();

        var rows = cap.Snapshot();
        Assert.That(cap.Instrumented, Is.True);
        Assert.That(rows, Has.Count.EqualTo(2));
        Assert.That(rows.Any(r => r is { ObjectType: "table", ObjectName: "dbo.Orders", Action: "created" }));
        Assert.That(rows.Any(r => r is { ObjectType: "procedure", ObjectName: "Procedures/usp_Get.sql", Action: "ran" }));
    }

    // A step retried on contention records its downgrades again (#861). A change made twice is two changes.
    [TestCase("downgraded", 1)]
    [TestCase("notChecked", 1)]
    [TestCase("created", 2)]
    public void ARowRecordedAgain_IsListedOnceWhenItSaysTheSameThing(string action, int listed)
    {
        var cap = new ChangeAuditCapture();
        var target = new ChangeTarget("srv", "Shop");
        for (var attempt = 0; attempt < 2; attempt++)
            cap.Record(new ChangeAuditRow("VECTOR index (requires MariaDB 11.7, MySQL unsupported)", "`t`.`vx`", action), target);

        Assert.That(cap.Snapshot(), Has.Count.EqualTo(listed));
    }

    [Test]
    public void TheSameDowngrade_OnAnotherObjectOrTarget_IsListedAsWell()
    {
        var cap = new ChangeAuditCapture();
        cap.Record("INVISIBLE", "`t`.`a`", "downgraded", target: new ChangeTarget("srv", "Shop"));
        cap.Record("INVISIBLE", "`t`.`b`", "downgraded", target: new ChangeTarget("srv", "Shop"));
        cap.Record("INVISIBLE", "`t`.`a`", "downgraded", target: new ChangeTarget("srv", "Store"));

        Assert.That(cap.Snapshot(), Has.Count.EqualTo(3));
    }

    // A row a procedure wrote is recorded for this run's target with everything it carries: a foreign key's waiting row
    // lost its reason here, so the summary listed it without saying why.
    [Test]
    public void ARowReadFromTheDatabase_IsRecordedForTheTarget_WithEverythingItCarries()
    {
        var cap = new ChangeAuditCapture();
        var target = new ChangeTarget("srv", "Shop");
        cap.Record(new ChangeAuditRow("foreignKey", "[dbo].[Lines].[FK]", "waiting", "online", Detail: "d", EstimatedRows: 7,
            Reason: ModuleRunReason.SetAsideByARunningDeploy), target);

        Assert.That(cap.Snapshot().Single(), Is.EqualTo(new ChangeAuditRow("foreignKey", "[dbo].[Lines].[FK]", "waiting", "online", target, "d", 7,
            ModuleRunReason.SetAsideByARunningDeploy)));
    }
}
