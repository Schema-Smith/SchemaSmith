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
            Assert.That(CopiesAndMarks(), Is.Zero);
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
            Assert.That(CopiesAndMarks(), Is.Zero);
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
            Assert.That(CopiesAndMarks(), Is.Zero);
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
        Exec($"CREATE TABLE `{Trial}` LIKE `ndc_t`");
        Exec($"INSERT INTO SchemaSmith_ScriptStamp (ProductName, TemplateName, PathHash, ScriptPath, TextHash, DefinitionHash) VALUES ('', '', '{Trial}:TABLE', '{Trial}:TABLE', '', '')");
        Declare("TRIGGER", "ndc_g", " " + Good);

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"Dropped table `{Trial}`, left by a stopped deploy"));
            Assert.That(CopiesAndMarks(), Is.Zero);
        });
    }

    [Test]
    public void WithATableOfTheUsersUnderTheChecksName_TheAccountIsToldBeforeTheScriptRuns_AndWhenTheTriggerIsGone()
    {
        Exec($"CREATE TABLE `{Trial}` (kept INT)");

        var run = DeployAnUnknownColumnWithoutTheLockRight(out _);
        Deploy(expectSuccess: false);

        var warned = run.Log.FindIndex(l => l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains("trigger `ndc_g`") && l.Contains("GRANT LOCK TABLES"));
        var gone = run.Log.FindIndex(l => l.Contains("trigger `ndc_g` is gone"));
        Assert.Multiple(() =>
        {
            Assert.That(Live("TRIGGER", "ndc_g"), Is.Null, "set-up: MySQL reads the columns only when it creates the trigger");
            Assert.That(warned, Is.GreaterThanOrEqualTo(0), string.Join("\n", run.Log));
            Assert.That(run.Log.Count(l => l.Contains("GRANT LOCK TABLES")), Is.EqualTo(1));
            Assert.That(gone, Is.GreaterThan(warned), string.Join("\n", run.Log));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Trial}' AND COLUMN_NAME = 'kept'"), Is.EqualTo(1));
        });
    }

    private long CopiesAndMarks() =>
        Count($"SELECT (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Trial}')"
              + $" + (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = '{Trial}')"
              + $" + (SELECT COUNT(*) FROM SchemaSmith_ScriptStamp WHERE PathHash LIKE '{Trial}%')");
}
