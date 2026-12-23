// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A row the table refuses fails the delivery by name and leaves nothing of it behind (#880, #881), and a value is stored
/// as a plain INSERT stores it or refused as a plain INSERT refuses it (#882), on every engine.
/// </summary>
[NonParallelizable]
public abstract class RefusedDeliverySharedTests : ObjectScriptDeployFixture
{
    private const string Prefix = "rfd_";

    protected virtual string Identity(string name) => $"\"Name\": \"{Prefix}{name}\"";
    protected virtual string PrimaryKey(string name) => "PRIMARY";
    protected virtual string Related(string name) => $"\"RelatedTable\": \"{Prefix}{name}\"";
    protected virtual string DateTimeType => "DATETIME";
    protected virtual string BinaryType => "BINARY(4)";
    protected abstract string Table(string name);
    protected virtual string DropSql(string name) => $"DROP TABLE IF EXISTS {Table(name)}";

    [SetUp]
    [TearDown]
    public void DropTables()
    {
        foreach (var name in new[] { "row", "parent" }) Exec(DropSql(name));
    }

    private void WriteTables(string mergeType, string rows, string deliveryJson = "")
    {
        WriteFile("Tables", "parent.json", $$"""
            { {{Identity("parent")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("parent")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "u", "DataType": "INT", "Nullable": true },
                           { "Name": "n", "DataType": "INT", "Nullable": false }, { "Name": "s", "DataType": "VARCHAR(3)", "Nullable": true },
                           { "Name": "c", "DataType": "CHAR(3)", "Nullable": true }, { "Name": "t", "DataType": "SMALLINT", "Nullable": true },
                           { "Name": "d", "DataType": "DECIMAL(5,2)", "Nullable": true }, { "Name": "dt", "DataType": "DATE", "Nullable": true },
                           { "Name": "at", "DataType": "{{DateTimeType}}", "Nullable": true }, { "Name": "b", "DataType": "{{BinaryType}}", "Nullable": true },
                           { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "ux_{{Prefix}}row_u", "Unique": true, "IndexColumns": "u" } ],
              "ForeignKeys": [ { "Name": "fk_{{Prefix}}row_parent", "Columns": "pid", {{Related("parent")}}, "RelatedColumns": "id" } ]
              {{(rows == null ? "" : $$""", "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}"{{deliveryJson}} }""")}} }
            """);
        if (rows != null) WriteFile("", "row.tabledata", rows);
    }

    private void DeployWithOneRow()
    {
        WritePackage("");
        WriteTables(null, null);
        Deploy();
        Exec($"INSERT INTO {Table("row")} (id, u, n) VALUES (1, 1, 1)");
    }

    private string RowsStored() =>
        $"{Count($"SELECT COUNT(*) FROM {Table("row")}")} row(s), row 1 is u={Scalar($"SELECT u FROM {Table("row")} WHERE id = 1")} n={Scalar($"SELECT n FROM {Table("row")} WHERE id = 1")}";

    private static readonly object[] Refusals =
    [
        new object[] { "\"u\": 2, \"n\": 2, \"pid\": 77", "column pid" },
        new object[] { "\"u\": 1, \"n\": 2", "column u" },
        new object[] { "\"u\": 2, \"n\": null", null },
        new object[] { "\"u\": 2, \"n\": 2, \"s\": \"abcdef\"", "column s" },
        new object[] { "\"u\": 2, \"n\": 2, \"c\": \"abcdef\"", "column c" },
        new object[] { "\"u\": 2, \"n\": 2, \"t\": 70000", "column t" },
        new object[] { "\"u\": 2, \"n\": 2, \"t\": \"abc\"", "column t" },
        new object[] { "\"u\": 2, \"n\": 2, \"t\": { \"a\": 1 }", null },
        new object[] { "\"u\": 2, \"n\": 2, \"d\": 12345.6", "column d" },
        new object[] { "\"u\": 2, \"n\": 2, \"dt\": \"2026-02-30\"", "column dt" },
        new object[] { "\"u\": 2, \"n\": 2, \"at\": \"nonsense\"", "column at" }
    ];

    [TestCaseSource(nameof(Refusals))]
    public void ARowTheTableRefuses_FailsTheDeliveryByName_AndNothingIsStored(string values, string column)
    {
        DeployWithOneRow();
        foreach (var mergeType in new[] { "Insert", "Insert/Update", "Insert/Update/Delete" })
        {
            WriteTables(mergeType, $"[ {{ \"id\": 3, \"u\": 3, \"n\": 3 }}, {{ \"id\": 2, {values} }}, {{ \"id\": 1, \"u\": 1, \"n\": 9 }} ]");

            var run = Deploy(expectSuccess: false, deliverData: true);

            var error = run.Log.FirstOrDefault(l => l != null && l.Contains("Error delivering"));
            Assert.That(error, Is.Not.Null, $"{mergeType}: the delivery must fail. Stored: {RowsStored()}");
            Assert.Multiple(() =>
            {
                Assert.That(error, Does.Contain($"{Prefix}row"), $"{mergeType}: the table");
                Assert.That(error, Does.Contain("The refused row: id = 2, row 2 of 3"), $"{mergeType}: the row's key");
                if (column != null) Assert.That(error, Does.Contain(column), $"{mergeType}: the column");
                Assert.That(error, Does.Contain("None of this delivery's rows were stored"), mergeType);
                Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"), mergeType);
            });
        }
    }

    [Test]
    public void AnInsertOnlyDelivery_SkipsARowWhoseKeyIsThere_AndAddsTheOthers()
    {
        DeployWithOneRow();
        WriteTables("Insert", "[ { \"id\": 1, \"u\": 9, \"n\": 9 }, { \"id\": 2, \"u\": 2, \"n\": 2 } ]");

        Deploy(deliverData: true);

        Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u=1 n=1"));
    }

    [Test]
    public void AnUpdatedRow_KeepsItsKey_AndTakesTheDeliveredValues()
    {
        DeployWithOneRow();
        WriteTables("Insert/Update", "[ { \"id\": 1, \"u\": 5, \"n\": 9 }, { \"id\": 2, \"u\": 1, \"n\": 2 } ]");

        Deploy(deliverData: true);

        Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u=5 n=9"));
    }

    // What the engine rounds or trims in a plain INSERT is still stored, and a second delivery finds nothing to change.
    [Test]
    public void AValueThatIsRoundedOrTrimmedOnInsert_IsStoredAsAnInsertStoresIt()
    {
        DeployWithOneRow();
        Exec($"INSERT INTO {Table("row")} (id, u, n, s, c, d, dt, at) VALUES (4, 4, 4, 'abc  ', 'ab  ', 1.239, '2026-01-02T03:04:05', '2026-01-02T03:04:05.678')");
        WriteTables("Insert/Update", "[ { \"id\": 5, \"u\": 5, \"n\": 4, \"s\": \"abc  \", \"c\": \"ab  \", \"d\": 1.239, \"dt\": \"2026-01-02T03:04:05\", \"at\": \"2026-01-02T03:04:05.678\" } ]");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} a JOIN {Table("row")} b ON a.s = b.s AND a.c = b.c AND a.d = b.d AND a.dt = b.dt AND a.at = b.at WHERE a.id = 4 AND b.id = 5"),
            Is.EqualTo(1), "each value as a plain INSERT stored it");
        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 5);
    }

    /// <summary>Fails when <paramref name="redeliver"/> writes to the row; engines without a way to see that check nothing.</summary>
    protected virtual void AssertRedeliveryTouchesNothing(Action redeliver, string table, int id) => redeliver();

    [Test]
    public void ABinaryKey_IsMatched()
    {
        WritePackage("");
        void Write(string rows) => WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "b", "DataType": "{{BinaryType}}", "Nullable": false }, { "Name": "n", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "b" } ]
              {{(rows == null ? "" : """, "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update/Delete" }""")}} }
            """);
        Write(null);
        Deploy();
        foreach (var n in new[] { 1, 2 })
        {
            WriteFile("", "row.tabledata", $"[ {{ \"b\": \"AQIDBA==\", \"n\": {n} }}, {{ \"b\": \"AQIDBQ==\", \"n\": {n} }} ]");
            Write("");
            Deploy(deliverData: true);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE n = {n}"), Is.EqualTo(2), $"delivery {n}");
        }
    }

    [Test]
    public void KeysThatDifferPastADoublesPrecision_AreDifferentRows()
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "BIGINT", "Nullable": false }, { "Name": "n", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("", "row.tabledata", "[ { \"id\": 9007199254740992, \"n\": 1 } ]");
        Deploy(deliverData: true);
        WriteFile("", "row.tabledata", "[ { \"id\": 9007199254740992, \"n\": 1 }, { \"id\": 9007199254740993, \"n\": 2 } ]");
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 9007199254740992 AND n = 1) OR (id = 9007199254740993 AND n = 2)"), Is.EqualTo(2));
    }

    protected virtual bool HasMergeDisableTriggers => true;
    protected virtual void CreateTrigger(string name) { }
    /// <summary>The state each trigger is in, by name.</summary>
    protected virtual string TriggerStates() => "";
    protected virtual void DisableTrigger(string name) { }

    [TestCase("\"t\": \"abc\"", false)]
    [TestCase("\"u\": 1", false)]
    [TestCase("\"t\": 7", true)]
    public void MergeDisableTriggers_PutsBackTheTriggersThatWereOn_AndNoOthers(string value, bool succeeds)
    {
        if (!HasMergeDisableTriggers) Assert.Ignore("MySQL and MariaDB cannot disable a trigger.");
        DeployWithOneRow();
        CreateTrigger("rfd_on");
        CreateTrigger("rfd_off");
        DisableTrigger("rfd_off");
        var before = TriggerStates();
        WriteTables("Insert/Update", $"[ {{ \"id\": 2, \"n\": 2, {value} }} ]", ", \"MergeDisableTriggers\": true");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(run.Log.Any(l => l != null && l.Contains("Error delivering")), Is.EqualTo(!succeeds));
        Assert.That(TriggerStates(), Is.EqualTo(before));
        Assert.That(before, Does.Contain("rfd_on").And.Contain("rfd_off"));
    }
}
