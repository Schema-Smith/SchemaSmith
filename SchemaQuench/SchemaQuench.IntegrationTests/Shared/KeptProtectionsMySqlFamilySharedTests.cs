// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>An event's Status the package leaves out stays as the server has it, with a warning when that is switched off.</summary>
[NonParallelizable]
public abstract class KeptProtectionsMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "KeptProtectionsProduct";

    protected const string Event = "kp_evt", Table = "kp_t";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec($"DROP EVENT IF EXISTS `{MainDb}`.`{Event}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");
    }

    private void Write(string more, string body = "SET @kp = 1", string schedule = """ "ScheduleType": "EVERY", "Interval": "1 DAY", "Starts": "2035-01-01 00:00:00" """)
    {
        WritePackage("", "Events");
        WriteFile("Events", $"{Event}.json", $$"""{ "Name": "{{Event}}", {{schedule}}, "Definition": "{{body}}"{{more}} }""");
    }

    private string Status() => Convert.ToString(Scalar($"SELECT STATUS FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{MainDb}' AND EVENT_NAME = '{Event}'"));
    protected static string[] Warnings(DeployResult result) => result.Log.Where(l => l.StartsWith("WARN ", StringComparison.Ordinal)).ToArray();
    private string KeptWarning => $"Kept event {MainDb}.{Event} switched off (DISABLE): the package does not set it. \"Status\": \"DISABLE\" declares it, \"Status\": \"ENABLE\" switches it on";

    [Test]
    public void AnEventSwitchedOffOnTheServer_StaysOff_AndIsNamed()
    {
        Write("");
        Deploy();
        Assert.That(Status(), Is.EqualTo("ENABLED"), "a new event that leaves Status out runs");
        Exec($"ALTER EVENT `{MainDb}`.`{Event}` DISABLE");

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();
        var unchanged = Status();
        Write("", "SET @kp = 2");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(unchanged, Is.EqualTo("DISABLED"));
            Assert.That(Status(), Is.EqualTo("DISABLED"), "and through a change of its body");
            Assert.That(Scalar($"SELECT EVENT_DEFINITION FROM INFORMATION_SCHEMA.EVENTS WHERE EVENT_SCHEMA = '{MainDb}' AND EVENT_NAME = '{Event}'"), Is.EqualTo("SET @kp = 2"));
            foreach (var run in new[] { preview, deploy })
            {
                Assert.That(Warnings(run), Has.Exactly(1).EndsWith(KeptWarning), string.Join("\n", run.Log));
                Assert.That(run.Audit, Is.Empty, run.DescribeAudit());
            }
        });
    }

    [Test]
    public void AnEventThePackageSwitchesOn_RunsAgain()
    {
        Write("");
        Deploy();
        Exec($"ALTER EVENT `{MainDb}`.`{Event}` DISABLE");

        Write(""", "Status": "ENABLE" """);
        var deploy = Deploy();

        Assert.That(Status(), Is.EqualTo("ENABLED"));
        Assert.That(Warnings(deploy), Is.Empty);
    }

    [Test]
    public void AnEventWithoutAnInterval_IsNotReplacedOnEveryDeploy()
    {
        Write("", schedule: """ "ScheduleType": "EVERY", "Starts": "2035-01-01 00:00:00" """);
        Deploy();

        var again = Deploy();

        Assert.That(again.Audit, Is.Empty, again.DescribeAudit());
    }

    // The server switches off a one-time event once it has run, and keeps it when it is PRESERVEd.
    [Test]
    public void AOneTimeEventThatHasRun_IsLeftAlone_AndRunsAgainAtANewTime()
    {
        if (Convert.ToString(Scalar("SELECT @@GLOBAL.event_scheduler")) != "ON") Assert.Ignore("The event scheduler is off on this server.");
        var at = Convert.ToString(Scalar("SELECT DATE_FORMAT(NOW() + INTERVAL 1 SECOND, '%Y-%m-%d %H:%i:%s')"));
        Exec($"CREATE EVENT `{MainDb}`.`{Event}` ON SCHEDULE AT '{at}' ON COMPLETION PRESERVE DO SET @kp = 1");
        for (var i = 0; i < 50 && Status() != "DISABLED"; i++) System.Threading.Thread.Sleep(200);
        Assert.That(Status(), Is.EqualTo("DISABLED"), "the event ran");

        static string Schedule(string time) => $$""" "ScheduleType": "AT", "ExecuteAt": "{{time}}", "Preserve": true """;
        Write("", schedule: Schedule(at));
        var ran = Deploy();
        Write("", schedule: Schedule("2035-01-01 00:00:00"));
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ran.Audit, Is.Empty, ran.DescribeAudit());
            Assert.That(Warnings(ran), Is.Empty);
            Assert.That(Status(), Is.EqualTo("ENABLED"));
        });
    }
}
