// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class NullKeyDeliveryTests : NullKeyDeliverySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string ConfigPrefix => "MySQL";
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string SchemaOrDb => MainDb;
    protected override string Table(string name) => $"`{MainDb}`.`{Prefix}{name}`";

    [SetUp]
    public void RequireDelivery()
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 8)
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
    }

    protected override string ComparedWithEquals(string script) => script.Replace("Target.`id` <=> ", "Target.`id` = ");

    [Test]
    public void AVectorMatchColumn_FindsItsRow([Values] bool byScript, [Values] bool uniqueIndexOnU)
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 9) Assert.Ignore("VECTOR arrived in MySQL 9.0.");
        DeliverByAVector(byScript, uniqueIndexOnU);
    }

    protected override void LogWritesToTheRowWithoutAKey()
    {
        Exec($"CREATE TABLE {Table("log")} (w INT)");
        foreach (var (write, row) in new[] { ("INSERT", "NEW"), ("UPDATE", "NEW"), ("DELETE", "OLD") })
            Exec($"CREATE TRIGGER `{MainDb}`.nkd_{write} AFTER {write} ON {Table("t")} FOR EACH ROW INSERT INTO {Table("log")} SELECT {row}.w FROM DUAL WHERE {row}.id IS NULL");
    }
}
