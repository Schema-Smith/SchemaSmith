// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;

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

    protected void WriteTables(string mergeType, string rows, string deliveryJson = "")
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

    protected void DeployWithOneRow()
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

    /// <summary>Undoes what <see cref="AssertRedeliveryTouchesNothing"/> left in place to catch an update.</summary>
    protected virtual void AllowUpdates() { }

    protected virtual string SinglePrecisionType => "FLOAT";
    protected virtual string DoublePrecisionType => "DOUBLE";

    // Single precision keeps about seven digits, so 0.1 as stored is not the 0.1 of the content file.
    [Test]
    public void AFloatingPointValue_IsNotUpdatedAgainByTheNextDelivery()
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "f", "DataType": "{{SinglePrecisionType}}", "Nullable": true },
                           { "Name": "g", "DataType": "{{DoublePrecisionType}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "row.tabledata", "[ { \"id\": 1, \"f\": 0.1, \"g\": 0.1 }, { \"id\": 2, \"f\": 123456.789, \"g\": 3.141592653589793 }, { \"id\": 3, \"f\": 1.5e10, \"g\": 1.5e200 }, { \"id\": 4, \"f\": -2.5, \"g\": null } ]");
        Deploy(deliverData: true);

        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 1 AND f BETWEEN 0.09999 AND 0.10001) OR (id = 2 AND f BETWEEN 123456 AND 123457.5) OR (id = 3 AND g > 1.4e200) OR (id = 4 AND f = -2.5 AND g IS NULL)"),
            Is.EqualTo(4), "the values arrived");

        // The next number single precision has after 123456.789 (stored as 123456.7890625) is a change.
        WriteFile("", "row.tabledata", "[ { \"id\": 2, \"f\": 123456.796, \"g\": 3.141592653589793 } ]");
        AllowUpdates();
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2 AND f > 123456.79"), Is.EqualTo(1), "a small change is delivered");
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
    // PostgreSQL enforces foreign keys with triggers, which are not the table's own to turn off.
    [Test]
    public void MergeDisableTriggers_LeavesForeignKeysEnforced()
    {
        if (!HasMergeDisableTriggers) Assert.Ignore("MySQL and MariaDB cannot disable a trigger.");
        DeployWithOneRow();
        WriteTables("Insert/Update", "[ { \"id\": 2, \"n\": 2, \"pid\": 77 } ]", ", \"MergeDisableTriggers\": true");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE pid = 77"), Is.Zero, "no row without its parent is stored");
        Assert.That(run.Log.FirstOrDefault(l => l != null && l.Contains("Error delivering")), Does.Contain("The refused row: id = 2").And.Contain("column pid"));
    }

    [Test]
    public void MergeDisableTriggers_KeepsARowOtherRowsReference()
    {
        if (!HasMergeDisableTriggers) Assert.Ignore("MySQL and MariaDB cannot disable a trigger.");
        DeployWithOneRow();
        Exec($"INSERT INTO {Table("parent")} (id) VALUES (1)");
        Exec($"UPDATE {Table("row")} SET pid = 1");
        WriteFile("Tables", "parent.json", $$"""
            { {{Identity("parent")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("parent")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "parent.tabledata", "MergeType": "Insert/Update/Delete", "MergeDisableTriggers": true } }
            """);
        WriteFile("", "parent.tabledata", "[ { \"id\": 2 } ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("parent")} WHERE id = 1"), Is.EqualTo(1), "a child row references it");
        Assert.That(run.Failure, Is.Not.Null);
    }

    /// <summary>Holds the referenced row, in a transaction, so the foreign-key check of the delivered row waits.</summary>
    private string HoldSql() => $"DELETE FROM {Table("parent")} WHERE id = 1";
    /// <summary>The session waiting on <paramref name="holder"/>'s connection that has turned the triggers off, or null.</summary>
    protected virtual string WaitingSessionSql() => "";
    protected virtual string EndSessionSql(object session) => "";

    // The connection goes while the triggers are off: the server takes the delivery's transaction back, triggers included.
    [Test]
    public void MergeDisableTriggers_PutsTheTriggersBack_WhenTheConnectionIsLost()
    {
        if (!HasMergeDisableTriggers) Assert.Ignore("MySQL and MariaDB cannot disable a trigger.");
        DeployWithOneRow();
        Exec($"INSERT INTO {Table("parent")} (id) VALUES (1)");
        CreateTrigger("rfd_on");
        CreateTrigger("rfd_off");
        DisableTrigger("rfd_off");
        var before = TriggerStates();
        WriteTables("Insert/Update/Delete", "[ { \"id\": 2, \"n\": 2, \"pid\": 1 } ]", ", \"MergeDisableTriggers\": true");

        DeployResult run;
        using (var hold = Connection.BeginTransaction())
        {
            using var cmd = Connection.CreateCommand();
            cmd.Transaction = hold;
            cmd.CommandText = HoldSql();
            cmd.ExecuteScalar();
            // Opened first: the factory is the deploy's until it ends.
            using var other = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
            other.Open();
            using var end = other.CreateCommand();
            var deploy = Task.Run(() => Deploy(expectSuccess: false, deliverData: true));
            // The deploy tries the delivery again on a new connection where the driver gives it one, so each try is ended.
            var ended = 0;
            for (var sw = Stopwatch.StartNew(); !deploy.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(60); Thread.Sleep(100))
            {
                cmd.CommandText = WaitingSessionSql();
                var session = cmd.ExecuteScalar();
                if (session is null or DBNull) continue;
                end.CommandText = EndSessionSql(session);
                end.ExecuteNonQuery();
                ended++;
            }
            if (!deploy.IsCompleted) hold.Rollback();
            run = deploy.GetAwaiter().GetResult();
            Assert.That(ended, Is.Positive, "setup: the delivery waited with the triggers off: " + string.Join(" | ", run.Log));
        }

        Assert.That(run.Failure, Is.Not.Null, "the deploy failed: " + string.Join(" | ", run.Log));
        Assert.That(TriggerStates(), Is.EqualTo(before));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(1), "the row was taken back too");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 1"), Is.EqualTo(1), "and the deleted one is back");
    }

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
