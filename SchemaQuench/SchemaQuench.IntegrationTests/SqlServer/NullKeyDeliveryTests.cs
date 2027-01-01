// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Diagnostics;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class NullKeyDeliveryTests : NullKeyDeliverySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string ConfigPrefix => "SqlServer";
    protected override string MainConnectionString => TestConnection("master");
    protected override string SchemaOrDb => "dbo";
    protected override string NumberedColumn => "{ \"Name\": \"n\", \"DataType\": \"INT IDENTITY(1, 1)\", \"Nullable\": false }";
    protected override string Identity(string name) => $"\"Schema\": \"dbo\", \"Name\": \"{Prefix}{name}\"";
    protected override string Related => $"\"RelatedTableSchema\": \"dbo\", \"RelatedTable\": \"{Prefix}t\"";
    protected override string PrimaryKey(string name) => $"pk_nkd_{name}";
    protected override string Table(string name) => $"[{MainDb}].[dbo].[{Prefix}{name}]";
    protected override string DropSql(string name) => $"IF OBJECT_ID(N'{Table(name)}', N'U') IS NOT NULL DROP TABLE {Table(name)}";

    protected override string ComparedWithEquals(string script) =>
        script.Edited("(Source.[id] = Target.[id] OR (Source.[id] IS NULL AND Target.[id] IS NULL))", "Source.[id] = Target.[id]");

    [Test]
    public void APreview_TurnsNoTriggerOff_AndWritesNothing([Values] bool byScript, [Values("8", "9")] string x) => APreviewLeavesTheTableAlone(byScript, x, () =>
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SELECT CONCAT((SELECT [name], is_disabled, CONVERT(VARCHAR(30), modify_date, 121) AS at FROM {MainDb}.sys.triggers WHERE parent_id = OBJECT_ID(N'{Table("t")}') FOR XML PATH('')), " +
                          $"(SELECT * FROM {Table("t")} ORDER BY w FOR XML PATH('')))";
        return cmd.ExecuteScalar()?.ToString();
    });

    // FOR JSON leaves a NULL out as well.
    [Test]
    public void AJsonFileInWhichEveryKeyIsNull_FindsTheRow([Values] bool byScript)
    {
        DeployTheTable();

        Deliver(byScript, "Insert/Update", "id", "[{\"w\":7,\"x\":8}]");

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
    }

    // These two are read as text. Compared without a conversion of its own, 8,000 such keys took over ten seconds, and now 0.05.
    [TestCase("DATETIMEOFFSET", "CONVERT(NVARCHAR(50), DATEADD(SECOND, r, CAST('2026-01-01T00:00:00+00:00' AS DATETIMEOFFSET)), 127)")]
    [TestCase("HIERARCHYID", "CONCAT(N'/', r, N'/')")]
    public void ALargeTableWithAKeyReadAsText_IsDeliveredInTime(string type, string value)
    {
        Exec($"CREATE TABLE {Table("t")} (id {type} NULL, w INT NOT NULL)");
        Exec($"INSERT INTO {Table("t")} (id, w) SELECT TOP (8000) {value}, 1 FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b) x");
        Exec($"INSERT INTO {Table("t")} (id, w) VALUES (NULL, 7)");
        var key = type == "HIERARCHYID" ? "id.ToString()" : "CONVERT(NVARCHAR(50), id, 127)";
        var rows = (string)Scalar($"SELECT (SELECT {key} AS id, w FROM {Table("t")} FOR JSON PATH)");
        using var cmd = Connection.CreateCommand();
        var script = MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, $"{Prefix}t", rows, "id", mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false, mergeFilter: null);

        TimeBound.AssertUnder(5, () =>
        {
            var clock = Stopwatch.StartNew();
            Exec(script, commandTimeoutSeconds: 60);
            return [clock.Elapsed.TotalSeconds];
        });
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(8001));
    }

    protected override void ChangeTheValueOfANewKid() =>
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[nkd_kid_v] ON [dbo].[nkd_kid] AFTER INSERT AS UPDATE [dbo].[nkd_kid] SET v = 21 WHERE v = 20'");

    protected override void LogWritesToTheRowWithoutAKey()
    {
        Exec($"CREATE TABLE {Table("log")} (w INT)");
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[nkd_writes] ON [dbo].[nkd_t] AFTER INSERT, UPDATE, DELETE AS "
             + "INSERT INTO [dbo].[nkd_log] (w) SELECT w FROM inserted WHERE id IS NULL UNION ALL SELECT w FROM deleted WHERE id IS NULL'");
    }
}
