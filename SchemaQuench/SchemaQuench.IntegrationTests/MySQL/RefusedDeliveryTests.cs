// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class RefusedDeliveryTests : RefusedDeliveryMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "RefusedDeliveryProduct";
    protected override string Table(string name) => $"`{MainDb}`.`rfd_{name}`";
    protected override bool HasMergeDisableTriggers => false;
    protected override bool ServerKeepsCaseApart => Count("SELECT @@lower_case_table_names") == 0;

    [SetUp]
    public void RequireDelivery()
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 8)
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
    }

    [Test]
    public void AGeneratedScriptOfMoreThanAThousandRows_DeliversEveryRow([Values] bool writtenByAnEarlierRelease) =>
        AScriptWrittenForMariaDb104_DeliversEveryRow(writtenByAnEarlierRelease);

    protected override string DropForeignKeyWord => "FOREIGN KEY";
    protected override void AllowUpdates() => Exec($"DROP TRIGGER `{MainDb}`.rfd_touched");

    protected override void AssertRedeliveryTouchesNothing(Action redeliver, string table, int id)
    {
        Exec($"CREATE TRIGGER `{MainDb}`.rfd_touched BEFORE UPDATE ON {table} FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'the row was updated'");
        redeliver();
    }
}
