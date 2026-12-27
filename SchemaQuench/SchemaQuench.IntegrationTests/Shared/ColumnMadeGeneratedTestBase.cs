// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An ordinary column made generated is dropped and added again, and its stored values cannot be put back, so both are one
/// statement: an expression the server refuses changes nothing (#929).
/// </summary>
[Category("Integration")]
[NonParallelizable]
public abstract class ColumnMadeGeneratedTestBase : ObjectScriptDeployFixture
{
    protected override string ProductName => "ColumnMadeGenerated";

    private const string First = "cmg_a", Second = "cmg_b";

    [TearDown]
    public void DropTables()
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{First}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Second}`");
    }

    private void Declare(string table, string column) => WriteFile("Tables", $"{table}.json", $$"""
        { "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "v", "DataType": "INT", "Nullable": true{{column}} } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, { "Name": "ix_v", "IndexColumns": "v" } ] }
        """);

    // Without the column the read itself would fail, which says nothing about why.
    private string V(string table) => Count($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND COLUMN_NAME = 'v'") == 0
        ? "no column v"
        : Scalar($"SELECT GROUP_CONCAT(COALESCE(v, 'NULL') ORDER BY id) FROM `{MainDb}`.`{table}`")?.ToString();

    [TestCase("STORED")]
    [TestCase("VIRTUAL")]
    public void ARefusedExpression_KeepsTheValues_AndTheSummaryNamesOnlyWhatChanged(string kind)
    {
        string Generated(string expression) => $", \"GenerationExpression\": \"{expression}\", \"Generated\": \"{kind}\"";
        DropTables();
        WritePackage("");
        foreach (var table in new[] { First, Second }) Declare(table, "");
        Deploy();
        foreach (var table in new[] { First, Second }) Exec($"INSERT INTO `{MainDb}`.`{table}` (id, v) VALUES (7, 501)");

        Declare(First, Generated("id * 3"));
        Declare(Second, Generated("no_such * 3"));
        var refused = Deploy(expectSuccess: false);

        Assert.That(refused.Failure?.Error, Does.Contain("no_such"), "the server's own error is the failure: " + string.Join("\n", refused.Log));
        Assert.Multiple(() =>
        {
            Assert.That(V(First), Is.EqualTo("21"), "the accepted one is in place");
            Assert.That(V(Second), Is.EqualTo("501"), "the refused one leaves the column as it was");
            Assert.That(refused.Audit.Where(r => r.ObjectType == "column").Select(r => $"{r.ObjectName} {r.Action}"), Is.EqualTo(new[] { $"{First}.v dropped", $"{First}.v created" }));
        });

        Declare(Second, Generated("id * 4"));
        var corrected = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(V(Second), Is.EqualTo("28"), "the corrected expression deploys");
            Assert.That(corrected.Audit.Count(r => r.ObjectName == $"{Second}.v" && r.Action == "dropped"), Is.EqualTo(1));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Second}' AND INDEX_NAME = 'ix_v'"), Is.EqualTo(1), "with the index on it");
        });
        Assert.That(Deploy().Audit.Where(r => r.ObjectType == "column"), Is.Empty, "a further deploy changes nothing");

        Declare(Second, "");
        Deploy();
        Assert.That(V(Second), Is.EqualTo("NULL"), "an ordinary column again, as before");
    }
}
