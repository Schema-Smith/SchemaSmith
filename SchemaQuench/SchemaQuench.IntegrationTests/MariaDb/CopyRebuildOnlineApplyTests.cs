// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// MariaDB: a unique key that the engine replaces only by copying the table (a WITHOUT OVERLAPS-only change, which needs
/// ALGORITHM=COPY) follows the table's OnlineApply like any other change: Require refuses it unless the copy can run
/// without a lock. Below 11.4, where the catalog cannot say whether a key is WITHOUT OVERLAPS, a temporal key changed for
/// another reason is replaced like any unique key, not copied.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class CopyRebuildOnlineApplyTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "CopyRebuildOnlineApplyProduct";

    private const string Table = "crb_temporal", Key = "uq_crb";

    [SetUp]
    public void StartClean() => DropTable();

    [TearDown]
    public void DropTable() => TransientRetry.Run(() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`"));

    private long Version => Count($"SELECT `{MainDb}`.SchemaSmith_ServerVersionNum()");
    private bool HoldsWithoutOverlaps => Count($"SELECT `{MainDb}`.SchemaSmith_SupportsWithoutOverlaps()") == 1;

    private void WriteTable(string onlineApply, string keyColumns, bool withoutOverlaps) =>
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}", "OnlineApply": "{{onlineApply}}",
              "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "Code", "DataType": "INT", "Nullable": false },
                           { "Name": "ValidFrom", "DataType": "DATE", "Nullable": false }, { "Name": "ValidTo", "DataType": "DATE", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" },
                           { "Name": "{{Key}}", "Unique": true, "IndexColumns": "{{keyColumns}}"{{(withoutOverlaps ? ", \"WithoutOverlaps\": true" : "")}} } ],
              "Periods": [ { "Name": "Validity", "StartColumn": "ValidFrom", "EndColumn": "ValidTo" } ] }
            """);

    private string IndexColumns() => Scalar(
        $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND INDEX_NAME = '{Key}'")?.ToString();

    private bool KeyIsWithoutOverlaps() =>
        Count($"SELECT `{MainDb}`.SchemaSmith_IndexPeriodJson('{MainDb}', '{Table}', '{Key}') IS NOT NULL") == 1;

    private static string Why(DeployResult run) => " | audit: " + run.DescribeAudit() + " | log: " + string.Join(" | ", run.Log.Where(l => l != null && (l.Contains("nline") || l.StartsWith("ERROR"))));

    [Test]
    public void AWithoutOverlapsOnlyChange_UnderRequire_IsRefusedOrRunsOnline()
    {
        if (Version < 1104) Assert.Ignore("The catalog says whether a key is WITHOUT OVERLAPS from MariaDB 11.4; below it such a change is not seen.");
        WritePackage("");
        WriteTable("Require", "Id, ValidTo, ValidFrom", withoutOverlaps: false);
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (Id, Code, ValidFrom, ValidTo) VALUES (1, 1, '2026-01-01', '2026-06-01')");
        WriteTable("Require", "Id, Validity", withoutOverlaps: true);

        var run = Deploy(expectSuccess: false);
        var created = run.Audit.FirstOrDefault(r => r.ObjectType == "index" && r.ObjectName == $"{Table}.{Key}" && r.Action == "created");

        // Red before: the deploy succeeded with the key copied as written, the table blocked, and no online form recorded.
        if (run.Failure != null)
            Assert.Multiple(() =>
            {
                Assert.That(run.Log.Any(l => l != null && l.Contains("OnlineApply is Require")), Is.True, "the refusal names Require" + Why(run));
                Assert.That(KeyIsWithoutOverlaps(), Is.False, "the key is as it was");
                Assert.That(IndexColumns(), Is.EqualTo("Id,ValidTo,ValidFrom"));
            });
        else
            Assert.Multiple(() =>
            {
                Assert.That(created?.Mode, Is.EqualTo("online"), "Require let the key through, so it must have run online" + Why(run));
                Assert.That(KeyIsWithoutOverlaps(), Is.True, "and the key is WITHOUT OVERLAPS now");
            });
    }

    [Test]
    public void ATemporalKeyChangedForAnotherReason_BelowMariaDb114_IsNotCopied()
    {
        if (Version >= 1104 || !HoldsWithoutOverlaps)
            Assert.Ignore("Only MariaDB 10.5.3 to 11.3 hold WITHOUT OVERLAPS without the catalog saying so.");
        WritePackage("");
        WriteTable("Prefer", "Id, Validity", withoutOverlaps: true);
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Table}` (Id, Code, ValidFrom, ValidTo) VALUES (1, 1, '2026-01-01', '2026-06-01')");
        WriteTable("Prefer", "Code, Validity", withoutOverlaps: true);

        var run = Deploy();
        var created = run.Audit.FirstOrDefault(r => r.ObjectType == "index" && r.ObjectName == $"{Table}.{Key}" && r.Action == "created");

        Assert.Multiple(() =>
        {
            Assert.That(IndexColumns(), Is.EqualTo("Code,ValidTo,ValidFrom"), "the key is replaced" + Why(run));
            // Red before: no form. The key was marked for ALGORITHM=COPY (the WITHOUT OVERLAPS flag read 0 against the declared
            // 1) and run as written, Prefer passed over.
            Assert.That(created?.Mode, Is.Not.Null, "the replace went through OnlineApply" + Why(run));
        });
    }
}
