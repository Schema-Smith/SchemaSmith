// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class RebuildTriggerTests : RebuildTriggerSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "RebuildTriggerProduct";
    protected override string SchemaJson => "";
    protected override string PrimaryKeyName => "PRIMARY";
    protected override string DropTable => $"DROP TABLE IF EXISTS `{Table}`; DROP TABLE IF EXISTS `{Table}_other`";
    protected override string TriggerScript =>
        $"DROP TRIGGER IF EXISTS `{Trigger}`;\nCREATE TRIGGER `{Trigger}` BEFORE INSERT ON `{Table}` FOR EACH ROW SET NEW.amount = GREATEST(NEW.amount, 0);";
    protected override string CountTriggers => $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = '{Trigger}'";
    protected override void ForgetTheRunOnceScripts() => Exec($"DELETE FROM SchemaSmith_CompletedMigrationScripts WHERE ProductName = '{ProductName}'");
}
