// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[TestFixture]
public class NewDefinitionCheckTests : NewDefinitionCheckSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "NewDefinitionCheckProduct";

    [Test]
    public void AnAccountThatCannotLock_KeepsATriggerTheServerRefuses()
    {
        var run = DeployAnUnknownColumnWithoutTheLockRight(out var before);

        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before), string.Join("\n", run.Log));
            Assert.That(run.Failure, Is.Not.Null);
            Assert.That(run.Log, Has.Some.Contains("refused the new definition of trigger `ndc_g`").And.Contains("Unknown column 'nope'"));
            Assert.That(run.Log, Has.None.Contains("GRANT LOCK TABLES"));
            Assert.That(CopiesLeft(), Is.Zero);
        });
    }

    [Test]
    public void AnAccountThatCannotLock_HasAnAcceptedTriggerReplaced([Values("FOLLOWS", "PRECEDES")] string order)
    {
        Exec("CREATE TRIGGER `ndc_first` BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = 5");

        var run = DeployWithoutTheLockRight($"BEFORE INSERT ON `ndc_t` FOR EACH ROW {order} `ndc_first` SET NEW.a = 2", out _);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, string.Join("\n", run.Log));
            Assert.That(Live("TRIGGER", "ndc_g"), Does.EndWith("SET NEW.a = 2"));
            Assert.That(run.Log, Has.None.Contains("GRANT LOCK TABLES"));
            Assert.That(CopiesLeft(), Is.Zero);
        });
    }

    [TestCase("BEFORE INSERT ON `ndc_t` FOR EACH ROW FOLLOWS `ndc_none` SET NEW.a = 2")]
    [TestCase("BEFORE UPDATE ON `ndc_t` FOR EACH ROW PRECEDES `ndc_first` SET NEW.a = 2")]
    [TestCase("BEFORE INSERT ON `ndc_t` FOR EACH ROW FOLLOWS `ndc_g` SET NEW.a = 2")]
    public void AnAccountThatCannotLock_KeepsATriggerPlacedByOneThatIsNotThere(string definition)
    {
        Exec("CREATE TRIGGER `ndc_first` BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = 5");

        var run = DeployWithoutTheLockRight(definition, out var before);

        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before), string.Join("\n", run.Log));
            Assert.That(run.Log, Has.Some.Contains("refused the new definition of trigger `ndc_g`"));
            Assert.That(CopiesLeft(), Is.Zero);
        });
    }

    [Test]
    public void TheTableIsCopied_ThoughTheSqlModeRefusesADefaultItHas()
    {
        Exec("SET @ndc_mode = @@SESSION.sql_mode");
        Exec("SET SESSION sql_mode = ''");
        Exec("ALTER TABLE `ndc_t` ADD d DATETIME NOT NULL DEFAULT '0000-00-00 00:00:00'");
        Exec("SET SESSION sql_mode = @ndc_mode");

        var run = DeployAnUnknownColumnWithoutTheLockRight(out var before);

        Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before), string.Join("\n", run.Log));
    }

    [Test]
    public void ACopyAStoppedDeployLeft_IsDropped()
    {
        var copy = LeaveACopy();

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Exactly(1).Contains($"Dropped table `{copy}`, left by a stopped deploy"));
            Assert.That(run.Log, Has.Exactly(1).Contains("left by a stopped deploy"), "the trigger goes with its table");
            Assert.That(CopiesLeft(), Is.Zero);
        });
    }

    [Test]
    public void ACopySomebodyPutRowsInto_StaysWithThem()
    {
        var copy = LeaveACopy();
        Exec($"INSERT INTO `{copy}` (id) VALUES (1)");

        var run = Deploy();
        var rows = Count($"SELECT COUNT(*) FROM `{copy}`");
        Exec($"DROP TABLE `{copy}`");

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(1));
            Assert.That(run.Log, Has.Exactly(1).Contains($"Table `{copy}`, left by a stopped deploy, is not dropped: it holds rows"));
        });
    }

    // The deploy's session is killed while the new trigger stands on the copy. The package then has the live trigger again.
    private string LeaveACopy()
    {
        using var killer = Another();
        try
        {
            DeployWithoutTheLockRight(Good.Replace("1", "2"), out _, quench => quench.DuringDefinitionCheck = () =>
            {
                Run(killer, $"KILL CONNECTION {quench.MainSessionId}");
                throw new OperationCanceledException("ndc: killed");
            });
        }
        catch (OperationCanceledException) { /* how the run ends is not what is asked here */ }
        var copy = Scalar($"SELECT EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND EVENT_OBJECT_TABLE {IsATrial}")?.ToString();
        Assert.That(copy, Is.Not.Null, "set-up: the killed run left its copy");
        Declare("TRIGGER", "ndc_g", " " + Good);
        return copy;
    }

    [Test]
    public void AnAccountThatCannotLock_KeepsATriggersPlace()
    {
        DeployWithoutTheLockRight("BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = 2", out _);
        Exec("CREATE TRIGGER `ndc_last` BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = NEW.a + 5");

        var run = DeployWithoutTheLockRight("BEFORE INSERT ON `ndc_t` FOR EACH ROW SET NEW.a = 3", out _);
        Exec("INSERT INTO `ndc_t` (id) VALUES (1)");

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, string.Join("\n", run.Log));
            Assert.That(Scalar("SELECT a FROM `ndc_t`"), Is.EqualTo(8));
            Assert.That(CopiesLeft(), Is.Zero);
        });
    }

    [Test]
    public void ATableOfTheUsersNamedLikeTheCheck_Stays()
    {
        Exec($"CREATE TABLE `{Trial}` (kept INT)");

        var run = DeployAnUnknownColumnWithoutTheLockRight(out var before);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Not.Null);
            Assert.That(Live("TRIGGER", "ndc_g"), Is.EqualTo(before), string.Join("\n", run.Log));
            Assert.That(run.Log, Has.None.Contains("GRANT LOCK TABLES"));
            Assert.That(CopiesLeft(), Is.Zero);
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Trial}' AND COLUMN_NAME = 'kept'"), Is.EqualTo(1));
        });
    }

    private long CopiesLeft() =>
        Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME {IsATrial}") + TrialsLeft();
}
