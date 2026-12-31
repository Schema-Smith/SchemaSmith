// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Triggers for the same table, time and event fire in an order that decides what a row holds. One whose script changed is
/// created again, which the server puts last: a deploy keeps its place, and says when another is not where its script puts it.
/// </summary>
public abstract class TriggerPlaceSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "TriggerPlaceProduct";

    [SetUp]
    public void CreateTable()
    {
        Clean();
        Exec("CREATE TABLE `tpl_t` (id INT PRIMARY KEY, a INT NULL, b INT NULL)");
        WritePackage("""{ "FolderPath": "Objects", "QuenchSlot": "Objects", "ObjectType": "Triggers" }""", "Objects");
        Declare("tpl_g", "", "SET NEW.a = 1");
        Declare("tpl_h", "FOLLOWS `tpl_g`", "SET NEW.b = NEW.a + 10");
        Declare("tpl_k", "", "SET NEW.b = NEW.b * 2");
    }

    [TearDown]
    public void Clean()
    {
        Exec("DROP TABLE IF EXISTS `tpl_t`, `tpl_late`");
        Exec("DELETE FROM SchemaSmith_ScriptStamp WHERE ScriptPath LIKE '%tpl\\_%'");
    }

    private void Declare(string name, string place, string body, string moment = "BEFORE INSERT") => WriteFile("Objects", name + ".sql",
        $"DROP TRIGGER IF EXISTS `{name}`;\nDELIMITER //\nCREATE TRIGGER `{name}` {moment} ON `tpl_t` FOR EACH ROW {place} {body} //\nDELIMITER ;\n");

    private string Order(string moment = "BEFORE INSERT") => Scalar("SELECT GROUP_CONCAT(TRIGGER_NAME ORDER BY ACTION_ORDER) FROM information_schema.TRIGGERS "
        + $"WHERE TRIGGER_SCHEMA = DATABASE() AND EVENT_OBJECT_TABLE = 'tpl_t' AND CONCAT(ACTION_TIMING, ' ', EVENT_MANIPULATION) = '{moment}'")?.ToString();

    private string RowWritten()
    {
        Exec("REPLACE INTO `tpl_t` (id) VALUES (1)");
        return Scalar("SELECT CONCAT_WS('|', a, b) FROM `tpl_t`").ToString();
    }

    private static string Said(DeployResult run) => string.Join("\n", run.Log);

    private const string InPlace = "tpl_g,tpl_h,tpl_k";

    [Test]
    public void AChangedTrigger_KeepsItsPlace_AndARedeployLeavesIt()
    {
        Deploy();
        Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "1|22")), "set-up");
        Declare("tpl_g", "", "SET NEW.a = 2");

        var run = Deploy();
        var row = RowWritten();
        var again = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(row, Is.EqualTo("2|24"), Said(run));
            Assert.That(Order(), Is.EqualTo(InPlace));
            Assert.That(again.Log.Count(l => l.Contains("Unchanged, not re-run")), Is.EqualTo(3), Said(again));
            Assert.That(run.Log.Concat(again.Log), Has.None.StartsWith("WARN "));
        });
    }

    [Test]
    public void AChangedTriggerInTheMiddle_KeepsItsPlace([Values(false, true)] bool twice)
    {
        Declare("tpl_h", "", "SET NEW.b = NEW.a + 10");
        Deploy();
        Declare("tpl_h", "", "SET NEW.b = NEW.a + 20");

        Deploy(runTwice: twice);

        Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "1|42")));
    }

    // The server's trigger differs from what the last deploy left, so the unchanged script runs again.
    [TestCase("tpl_g")]
    [TestCase("tpl_h")]
    public void ATriggerChangedByHand_IsPutBackInItsPlace(string name)
    {
        Declare("tpl_h", "", "SET NEW.b = NEW.a + 10");
        Deploy();
        var next = name == "tpl_g" ? "tpl_h" : "tpl_k";
        Exec($"DROP TRIGGER `{name}`");
        Exec($"CREATE TRIGGER `{name}` BEFORE INSERT ON `tpl_t` FOR EACH ROW PRECEDES `{next}` SET NEW.a = 99");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Log.Count(l => l.Contains("Unchanged, not re-run")), Is.EqualTo(2), Said(run));
            Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "1|22")));
        });
    }

    // The rebuild drops the table with its triggers, and the scripts then run in the order of their files.
    [Test]
    public void ARebuiltTable_HasItsTriggersInTheirOrder([Values] bool nameTheDatabase)
    {
        void Table(string type) => WriteFile("Tables", "tpl_t.json", $$"""
            { "Name": "`tpl_t`", "RebuildPolicy": { "Mode": "ALWAYS" }, "Columns": [ { "Name": "`id`", "DataType": "INT", "Nullable": false },
              { "Name": "`a`", "DataType": "INT", "Nullable": true }, { "Name": "`b`", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "`PRIMARY`", "PrimaryKey": true, "Unique": true, "IndexColumns": "`id`" } ] }
            """);
        WritePackage("""{ "FolderPath": "Objects", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Triggers" }""", "Objects");
        Declare("tpl_g", "", "SET NEW.a = 1");
        Declare("tpl_h", "", "SET NEW.b = NEW.a + 10");
        Declare("tpl_k", "", "SET NEW.b = NEW.b * 2");
        if (nameTheDatabase)
            WriteFile("Objects", "tpl_h.sql", $"DROP TRIGGER IF EXISTS `{MainDb}`.`tpl_h`;\nCREATE TRIGGER `{MainDb}`.`tpl_h` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.b = NEW.a + 10;\n");
        Table("INT");
        Deploy();
        foreach (var (name, body) in new[] { ("tpl_h", "SET NEW.b = NEW.a + 10"), ("tpl_g", "SET NEW.a = 1") })
        {
            Exec($"DROP TRIGGER `{name}`");
            Exec($"CREATE TRIGGER `{name}` BEFORE INSERT ON `tpl_t` FOR EACH ROW {(name == "tpl_h" ? "PRECEDES `tpl_g`" : "FOLLOWS `tpl_k`")} {body}");
        }
        var before = Order();
        Table("BIGINT");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo("tpl_h,tpl_k,tpl_g"), "set-up: not the order of the files");
            Assert.That(run.Audit.Any(r => r.Action == "rebuilt"), Is.True, run.DescribeAudit());
            Assert.That(Order(), Is.EqualTo(before), Said(run));
            Assert.That(run.Log, Has.None.StartsWith("WARN "));
        });
    }

    [Test]
    public void EveryTriggerRunAgain_KeepsTheOrder_WhateverTheFilesAreCalled()
    {
        Declare("tpl_g", "FOLLOWS `tpl_h`", "SET NEW.b = NEW.a + 10");
        Declare("tpl_h", "", "SET NEW.a = 1");
        Deploy();
        Assert.That(Order(), Is.EqualTo("tpl_h,tpl_g,tpl_k"), "set-up");

        Deploy(skipUnchanged: false);

        Assert.That((Order(), RowWritten()), Is.EqualTo(("tpl_h,tpl_g,tpl_k", "1|22")));
    }

    [Test]
    public void AScriptThatDropsItsTriggerAndFails_KeepsThePlaceWhenItIsTriedAgain()
    {
        Deploy();
        WriteFile("Objects", "tpl_g.sql", "DROP TRIGGER IF EXISTS `tpl_g`;\nDELIMITER //\nINSERT INTO `tpl_late` VALUES (1) //\nCREATE TRIGGER `tpl_g` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.a = 3 //\nDELIMITER ;\n");
        WriteFile("Objects", "tpl_z.sql", "CREATE TABLE IF NOT EXISTS `tpl_late` (id INT);\n");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "3|26")), Said(run));
            Assert.That(Count("SELECT COUNT(*) FROM `tpl_late`"), Is.EqualTo(1), "it failed until its table was there");
        });
    }

    [Test]
    public void AStatementWithADefinerSchemaAndComments_KeepsItsPlace()
    {
        Deploy();
        WriteFile("Objects", "tpl_h.sql", $"DROP TRIGGER IF EXISTS `{MainDb}`.`tpl_h`;\nDELIMITER //\nCREATE DEFINER = CURRENT_USER /* TRIGGER x */ TRIGGER `{MainDb}`.`tpl_h` before insert\n"
            + $" ON `{MainDb}` . tpl_t FOR EACH ROW -- PRECEDES `tpl_g`\nBEGIN SET NEW.b = NEW.a + 30; END //\nDELIMITER ;\n");

        var run = Deploy();

        Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "1|62")), Said(run));
    }

    [Test]
    public void OtherTimesAndEvents_KeepTheirOrderToo([Values("AFTER INSERT", "BEFORE UPDATE", "AFTER UPDATE", "BEFORE DELETE", "AFTER DELETE")] string moment)
    {
        foreach (var name in new[] { "tpl_g", "tpl_h", "tpl_k" }) Declare(name, "", "SET @tpl = 1", moment);
        Deploy();
        Declare("tpl_h", "", "SET @tpl = 2", moment);

        Deploy();

        Assert.That(Order(moment), Is.EqualTo(InPlace));
    }

    [Test]
    public void AFileThatCreatesTwoTriggers_KeepsBothInPlace([Values] bool dropsBothFirst, [Values] bool inBatchesOfTheirOwn)
    {
        const string g = "CREATE TRIGGER `tpl_g` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.a = 1;\n", h = "CREATE TRIGGER `tpl_h` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.b = NEW.a + 10;\n";
        const string dropG = "DROP TRIGGER IF EXISTS `tpl_g`;\n", dropH = "DROP TRIGGER IF EXISTS `tpl_h`;\n";
        var file = dropsBothFirst ? dropG + dropH + g + h : dropG + g + dropH + h;
        if (inBatchesOfTheirOwn) file = "DELIMITER //\n" + file.Replace(";\n", " //\n") + "DELIMITER ;\n";
        WriteFile("Objects", "tpl_g.sql", file);
        WriteFile("Objects", "tpl_h.sql", "SET @tpl = 1;\n");
        Deploy();
        WriteFile("Objects", "tpl_g.sql", "-- changed\n" + file);

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That((Order(), RowWritten()), Is.EqualTo((InPlace, "1|22")), Said(run));
            Assert.That(run.Log.Count(l => l.Contains("Quenched ") && l.Contains("tpl_g.sql")), Is.EqualTo(1));
            Assert.That(run.Log, Has.None.StartsWith("WARN "));
        });
    }

    [Test]
    public void AFileThatTurnsTheOrderOfItsTwoTriggers_IsNamed()
    {
        Declare("tpl_h", "", "SET NEW.b = 1");
        Deploy();
        WriteFile("Objects", "tpl_h.sql", "SET @tpl = 1;\n");
        WriteFile("Objects", "tpl_g.sql", "DROP TRIGGER IF EXISTS `tpl_g`;\nDROP TRIGGER IF EXISTS `tpl_h`;\n"
            + "CREATE TRIGGER `tpl_h` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.b = 1;\nCREATE TRIGGER `tpl_g` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.a = 1;\n");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Log.Count(l => l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains("Trigger `tpl_g` fired before `tpl_h` on tpl_t and now fires after it")), Is.EqualTo(1), Said(run));
            Assert.That(Order(), Is.EqualTo("tpl_h,tpl_g,tpl_k"));
        });
    }

    [TestCase("tpl_k", "PRECEDES `tpl_g`", "tpl_k,tpl_g,tpl_h")]
    [TestCase("tpl_g", "FOLLOWS `tpl_h`", "tpl_h,tpl_g,tpl_k")]
    public void AScriptThatNamesAPlace_GetsThatOne(string name, string place, string order)
    {
        Declare("tpl_h", "", "SET NEW.b = 1");
        Deploy();
        Declare(name, place, "SET NEW.a = 7");

        Deploy();

        Assert.That(Order(), Is.EqualTo(order));
    }

    [Test]
    public void ATriggerMovedToAnotherEvent_IsCreatedThere_AndTheRestStay()
    {
        Declare("tpl_h", "", "SET NEW.b = 1");
        Deploy();
        Declare("tpl_g", "", "SET NEW.a = 2", "BEFORE UPDATE");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, Said(run));
            Assert.That(Order(), Is.EqualTo("tpl_h,tpl_k"));
            Assert.That(Order("BEFORE UPDATE"), Is.EqualTo("tpl_g"));
        });
    }

    [Test]
    public void ATriggerAnEarlierDeployMoved_IsNamed_AndDroppingItPutsItRight()
    {
        Exec("SET @tpl = 0");
        WriteFile("Objects", "tpl_k.sql", "SET @tpl = 1;\n");
        Deploy();
        Exec("DROP TRIGGER `tpl_g`");
        Exec("CREATE TRIGGER `tpl_g` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.a = 1");
        Assert.That(Order(), Is.EqualTo("tpl_h,tpl_g"), "set-up");

        const string told = "Trigger `tpl_h` fires before `tpl_g`, but its script says FOLLOWS `tpl_g`";
        var preview = Deploy(whatIf: true);
        var run = Deploy();
        Exec("DROP TRIGGER `tpl_h`");
        var repaired = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log.Count(l => l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains(told)), Is.EqualTo(1), Said(preview));
            Assert.That(run.Log.Count(l => l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains(told)), Is.EqualTo(1), Said(run));
            Assert.That(run.Failure, Is.Null);
            Assert.That(repaired.Log, Has.None.Contains("but its script says"));
            Assert.That(Order(), Is.EqualTo("tpl_g,tpl_h"));
        });
    }

    // The way out the warning gives first: one deploy, and no trigger dropped by hand.
    [Test]
    public void TheClauseWrittenInTheOtherScript_PutsTheOrderRightInOneDeploy([Values] bool follows)
    {
        Declare("tpl_h", follows ? "FOLLOWS `tpl_g`" : "", "SET NEW.b = NEW.a + 10");
        if (!follows) Declare("tpl_g", "PRECEDES `tpl_h`", "SET NEW.a = 1");
        Deploy(runTwice: true);
        Exec("DROP TRIGGER `tpl_g`");
        Exec("CREATE TRIGGER `tpl_g` BEFORE INSERT ON `tpl_t` FOR EACH ROW SET NEW.a = 1");
        Exec("DELETE FROM SchemaSmith_ScriptStamp WHERE ScriptPath LIKE '%tpl\\_g%'");
        var wrong = Order();
        var warned = Deploy(whatIf: true);
        Declare("tpl_g", follows ? "PRECEDES `tpl_h`" : "", "SET NEW.a = 1");
        Declare("tpl_h", follows ? "" : "FOLLOWS `tpl_g`", "SET NEW.b = NEW.a + 10");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(wrong, Is.EqualTo("tpl_h,tpl_k,tpl_g"), "set-up");
            Assert.That(warned.Log, Has.Some.Contains(follows
                ? "write PRECEDES `tpl_h` in the script of `tpl_g`, take the FOLLOWS out of this one and deploy"
                : "write FOLLOWS `tpl_g` in the script of `tpl_h`, take the PRECEDES out of this one and deploy"), Said(warned));
            Assert.That(Order(), Does.Match("tpl_g,(tpl_k,)?tpl_h"), Said(run));
            Assert.That(run.Log, Has.None.StartsWith("WARN "));
        });
    }
}
