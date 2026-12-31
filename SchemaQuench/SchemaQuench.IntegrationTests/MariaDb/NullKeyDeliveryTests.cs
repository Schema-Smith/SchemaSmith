// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class NullKeyDeliveryTests : NullKeyDeliverySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string ConfigPrefix => "MariaDb";
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string SchemaOrDb => MainDb;
    protected override string Table(string name) => $"`{MainDb}`.`{Prefix}{name}`";

    protected override string ComparedWithEquals(string script) => script.Replace("Target.`id` <=> ", "Target.`id` = ");

    [Test]
    public void AVectorMatchColumn_FindsItsRow([Values] bool byScript, [Values] bool uniqueIndexOnU)
    {
        if (Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") < 1107) Assert.Ignore("VECTOR arrived in MariaDB 11.7.");
        DeliverByAVector(byScript, uniqueIndexOnU);
    }

    protected override void LogWritesToTheRowWithoutAKey()
    {
        Exec($"CREATE TABLE {Table("log")} (w INT)");
        foreach (var (write, row) in new[] { ("INSERT", "NEW"), ("UPDATE", "NEW"), ("DELETE", "OLD") })
            Exec($"CREATE TRIGGER `{MainDb}`.nkd_{write} AFTER {write} ON {Table("t")} FOR EACH ROW INSERT INTO {Table("log")} SELECT {row}.w FROM DUAL WHERE {row}.id IS NULL");
    }
}
