// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>
/// A data delivery by an account holding rights on its own database only (and PROCESS, the documented right for a deleting
/// delivery), on every MySQL patch: one Insert/Update/Delete
/// delivery inserts a new row, updates a changed one and deletes one the payload no longer has, with a NULL, a decimal too
/// large for a double, text over 1 KB with a non-ASCII character, and a JSON document. On MySQL 8.0.11 and 8.0.12 such an
/// account was refused JSON_TABLE ("SELECT command denied ... for table 'json_table'"), so every delivery it ran failed.
/// </summary>
[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class DatabaseScopedDeliveryTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "DatabaseScopedDeliveryProduct";

    private const string Account = "ss_dly_scoped", AccountPassword = "Dly-Scoped-2026x";
    private static readonly string LongText = new string('x', 1100) + "é";

    [SetUp]
    public void ATableAndAnAccountWithRightsOnItsDatabaseOnly()
    {
        if (Scalar("SELECT VERSION()")?.ToString() is { } version && version.StartsWith("5.", StringComparison.Ordinal))
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
        MySqlConnector.MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'");
        // The documented right for a deleting delivery by such an account: it lets the cascade check read InnoDB's catalog. It
        // is not SELECT on every database, which is what MySQL 8.0.11 and 8.0.12 asked for JSON_TABLE.
        Exec($"GRANT PROCESS ON *.* TO '{Account}'@'%'");
        WritePackage("");
        WriteFile("Tables", "sd_rows.json", """
            { "Name": "sd_rows", "Columns": [
                { "Name": "id", "DataType": "int", "Nullable": false },
                { "Name": "n", "DataType": "int", "Nullable": true },
                { "Name": "d", "DataType": "decimal(20,2)", "Nullable": true },
                { "Name": "t", "DataType": "text", "Nullable": true },
                { "Name": "j", "DataType": "json", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "sd_rows.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("", "sd_rows.tabledata", "[ { \"id\": 1, \"n\": null, \"d\": 12345678901234567.89, \"t\": \"" + LongText + "\", \"j\": { \"a\": [1, 2] } },"
                                           + "  { \"id\": 2, \"n\": 5, \"d\": -0.5, \"t\": \"after\", \"j\": [1, \"two\", null] } ]");
        // The table and SchemaSmith's helpers, by the test's own account; no data yet.
        Deploy(deliverData: false);
        Exec($"INSERT INTO `{MainDb}`.sd_rows VALUES (2, 4, 1.00, 'before', '[0]'), (3, 3, 3.00, 'gone', NULL)");
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.sd_rows");
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
    }

    [Test]
    public void ADeliveryByAnAccountWithRightsOnItsDatabaseOnly_InsertsUpdatesAndDeletes()
    {
        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null,
                "the delivery failed: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal))));
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.sd_rows"), Is.EqualTo(2), "rows 1 and 2, and row 3 deleted");
            Assert.That(Scalar($"SELECT n FROM `{MainDb}`.sd_rows WHERE id = 1"), Is.EqualTo(DBNull.Value), "row 1's NULL");
            Assert.That(Scalar($"SELECT CAST(d AS CHAR) FROM `{MainDb}`.sd_rows WHERE id = 1"), Is.EqualTo("12345678901234567.89"), "row 1's decimal");
            Assert.That(Scalar($"SELECT t FROM `{MainDb}`.sd_rows WHERE id = 1"), Is.EqualTo(LongText), "row 1's text");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.sd_rows WHERE id = 1 AND j = CAST('{{\"a\": [1, 2]}}' AS JSON)"), Is.EqualTo(1), "row 1's JSON");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.sd_rows WHERE id = 2 AND n = 5 AND d = -0.50 AND t = 'after' AND j = CAST('[1, \"two\", null]' AS JSON)"),
                Is.EqualTo(1), "row 2 updated");
        });
    }
}
