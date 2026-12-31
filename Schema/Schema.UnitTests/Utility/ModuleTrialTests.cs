// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class ModuleTrialTests
{
    private const string SetMode = "SET @ss_saved_sql_mode = @@SESSION.sql_mode;\nSET SESSION sql_mode = 'A,B';\n";
    private const string Restore = "SET SESSION sql_mode = @ss_saved_sql_mode;\n";

    private static ModuleTrial Of(string script, Platform platform = Platform.MySQL) => ModuleTrial.Of(BatchSplitter.Split(script), platform);

    private static string[] Renamed(ModuleTrial trial) => trial.Steps.Select(s => s.Renamed ?? s.Text).ToArray();

    private static string Delimited(string kind, string name, string create) => $"DROP {kind} IF EXISTS {name};\n{SetMode}DELIMITER //\n{create} //\nDELIMITER ;\n{Restore}";

    [Test]
    public void AnExtractedTrigger_RunsItsModeAndItsCreate_UnderTheOtherName()
    {
        var trial = Of(Delimited("TRIGGER", "`g`", "CREATE TRIGGER `g` BEFORE INSERT ON `t` FOR EACH ROW BEGIN SET NEW.a = 'END; g'; SET NEW.b = CASE WHEN 1 THEN 2 END; END"));

        Assert.Multiple(() =>
        {
            Assert.That(Renamed(trial), Is.EqualTo(new[]
            {
                "SET @ss_saved_sql_mode = @@SESSION.sql_mode", "SET SESSION sql_mode = 'A,B'",
                "CREATE TRIGGER `SchemaSmith_Check` BEFORE INSERT ON `t` FOR EACH ROW BEGIN SET NEW.a = 'END; g'; SET NEW.b = CASE WHEN 1 THEN 2 END; END",
                "SET SESSION sql_mode = @ss_saved_sql_mode"
            }));
            Assert.That(trial.CanBeRenamed);
            Assert.That(trial.Module.TableName, Is.EqualTo("t"));
        });
    }

    [TestCase("CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1", "CREATE TRIGGER `SchemaSmith_Check` BEFORE INSERT ON `SchemaSmith_Check` FOR EACH ROW SET NEW.a = 1", null)]
    [TestCase("CREATE DEFINER=`o`@`%` TRIGGER `g` AFTER UPDATE ON `d` . `t on` FOR EACH ROW INSERT INTO `t on` VALUES (1)",
        "CREATE DEFINER=`o`@`%` TRIGGER `SchemaSmith_Check` AFTER UPDATE ON `SchemaSmith_Check` FOR EACH ROW INSERT INTO `t on` VALUES (1)", null)]
    [TestCase("CREATE TRIGGER g BEFORE INSERT ON t /* ON x */ FOR EACH ROW\nPRECEDES `o``g` SET NEW.a = 1", "CREATE TRIGGER `SchemaSmith_Check` BEFORE INSERT ON `SchemaSmith_Check` /* ON x */ FOR EACH ROW\n SET NEW.a = 1", "o`g")]
    [TestCase("CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW follows o BEGIN SET NEW.a = 1; END", "CREATE TRIGGER `SchemaSmith_Check` BEFORE INSERT ON `SchemaSmith_Check` FOR EACH ROW  BEGIN SET NEW.a = 1; END", "o")]
    public void ATrigger_CanBeTriedOnACopyOfItsTable_WithoutThePlaceItTakes(string create, string onCopy, string placedBy)
    {
        var step = Of(Delimited("TRIGGER", "g", create)).Steps.Single(s => s.Creates != null);

        Assert.Multiple(() =>
        {
            Assert.That(step.Copied.On(ModuleTrial.Name), Is.EqualTo(onCopy));
            Assert.That(step.Copied.PlacedBy, Is.EqualTo(placedBy));
        });
    }

    [Test]
    public void AScriptInOneBatch_LeavesOutWhatFollowsTheCreate()
    {
        var trial = Of("DROP PROCEDURE IF EXISTS p; CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF; END; CALL p(); INSERT INTO t VALUES (1);");

        Assert.That(Renamed(trial), Is.EqualTo(new[] { "CREATE PROCEDURE `SchemaSmith_Check`() BEGIN IF 1 THEN SELECT 1; END IF; END" }));
    }

    [Test]
    public void ACreateWhoseEndCannotBeTold_KeepsItsName()
    {
        var trial = Of(Delimited("PROCEDURE", "p", "CREATE PROCEDURE p AS x INT; BEGIN SELECT 1; END p"), Platform.MariaDb);

        Assert.Multiple(() =>
        {
            Assert.That(trial.CanBeRenamed, Is.False);
            Assert.That(trial.Steps.Single(s => s.Creates != null).Text, Is.EqualTo("CREATE PROCEDURE p AS x INT; BEGIN SELECT 1; END p"));
        });
    }

    [TestCase("CREATE PROCEDURE p AS BEGIN SELECT 1; END p", "CREATE PROCEDURE `SchemaSmith_Check` AS BEGIN SELECT 1; END `SchemaSmith_Check`")]
    [TestCase("CREATE PROCEDURE `p`() `p`: BEGIN SELECT 1; END `p`", "CREATE PROCEDURE `SchemaSmith_Check`() `p`: BEGIN SELECT 1; END `p`")]
    [TestCase("CREATE OR REPLACE PROCEDURE d.p() SELECT 1 AS p", "CREATE PROCEDURE d.`SchemaSmith_Check`() SELECT 1 AS p")]
    public void TheNameAfterTheLastEnd_FollowsTheRoutines_ButABlocksLabelStays(string create, string expected) =>
        Assert.That(Renamed(Of(Delimited("PROCEDURE", "p", create), Platform.MariaDb)), Does.Contain(expected));

    [Test]
    public void OrReplace_IsTakenOutOfTheStatementRunOverTheOldModule() =>
        Assert.That(Of(Delimited("TRIGGER", "g", "CREATE OR REPLACE TRIGGER g BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1"), Platform.MariaDb).Steps.Single(s => s.Creates != null).Text,
            Is.EqualTo("CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1"));

    [Test]
    public void APackage_IsBothItsHalves()
    {
        var trial = Of($"{SetMode}DROP PACKAGE IF EXISTS `k`;\nDELIMITER //\nCREATE PACKAGE \"k\" AS FUNCTION f RETURN INT; END //\nCREATE PACKAGE BODY \"k\" AS FUNCTION f RETURN INT AS BEGIN RETURN 1; END; END k //\nDELIMITER ;\n{Restore}", Platform.MariaDb);

        Assert.That(Renamed(trial).Skip(2).Take(2), Is.EqualTo(new[]
        {
            "CREATE PACKAGE `SchemaSmith_Check` AS FUNCTION f RETURN INT; END",
            "CREATE PACKAGE BODY `SchemaSmith_Check` AS FUNCTION f RETURN INT AS BEGIN RETURN 1; END; END `SchemaSmith_Check`"
        }));
    }

    [TestCase("CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1;", TestName = "NothingIsDropped")]
    [TestCase("ALTER TABLE t ADD c INT; DROP TRIGGER g; CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW SET NEW.c = 1;", TestName = "SomethingElseRunsFirst")]
    [TestCase("DROP PROCEDURE p; CREATE PROCEDURE q() SELECT 1;", TestName = "AnotherModuleIsDropped")]
    [TestCase("DROP PROCEDURE q; DROP PROCEDURE p; CREATE PROCEDURE p() SELECT 1;", TestName = "SomethingElseIsDroppedToo")]
    [TestCase("DROP VIEW IF EXISTS v; CREATE VIEW v AS SELECT 1 AS a;", TestName = "AView")]
    public void AScriptThatIsNotOneDropAndCreate_HasNoTrial(string script) => Assert.That(Of(script), Is.Null);

    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    public void TheOtherEngines_HaveNone(Platform platform) => Assert.That(Of("DROP PROCEDURE p; CREATE PROCEDURE p AS SELECT 1;", platform), Is.Null);
}
