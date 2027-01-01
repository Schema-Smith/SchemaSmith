// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>What only MySQL and MariaDB store in another form than it was delivered in, or would store as another moment.</summary>
public abstract class RefusedDeliveryMySqlFamilySharedTests : RefusedDeliverySharedTests
{
    private void WriteRow(string columns, string mergeType, string rows) => WriteRow(columns, $", \"DataDelivery\": {{ \"ContentFile\": \"row.tabledata\", \"MergeType\": \"{mergeType}\" }}", mergeType, rows);

    private void WriteRow(string columns, string delivery, string mergeType, string rows)
    {
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, {{columns}} ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ]{{delivery}} }
            """);
        WriteFile("", "row.tabledata", rows);
    }

    // Without its zone the value would be another moment.
    [Test]
    public void AZoneTheServerWouldLeaveOut_IsRefused([Values("TIMESTAMP", "DATETIME")] string type, [Values("Z", "+01:00")] string zone)
    {
        if (zone != "Z" && Platform != Schema.Domain.Platform.MariaDb &&
            Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 10000 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 3), '.', -1), '-', 1)") >= 80019)
            Assert.Ignore("MySQL reads the offset from 8.0.19 on.");
        WritePackage("");
        WriteRow($"{{ \"Name\": \"at\", \"DataType\": \"{type}\", \"Nullable\": true }}", "Insert/Update", $"[ {{ \"id\": 1, \"at\": \"2026-12-31T10:00:00{zone}\" }} ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(run.Log, Has.Some.Contains("The refused row: id = 1, row 1 of 1, column at."));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.Zero);
    }

    private const string ColumnsOfOtherForms = """
        { "Name": "b", "DataType": "BINARY(4)", "Nullable": true }, { "Name": "y", "DataType": "YEAR", "Nullable": true },
        { "Name": "e", "DataType": "ENUM('Alpha','Beta','it''s')", "Nullable": true }, { "Name": "f", "DataType": "SET('a','b','c')", "Nullable": true }
        """;

    private const string RowsOfOtherForms = """
        [ { "id": 1, "b": "AQI=", "y": 26, "e": "ALPHA", "f": "b,a" }, { "id": 2, "b": "AQIDBA==", "y": 99, "e": "2", "f": "c,b,a" },
          { "id": 3, "b": null, "y": null, "e": null, "f": null }, { "id": 4, "b": "AQI=", "y": 0, "e": "IT'S", "f": "" }, { "id": 5, "b": "AQI=", "y": "70", "e": 3, "f": "C,a" } ]
        """;

    // Each is right in the table, in the form the column has for it.
    private void AssertTheOtherFormsAreStored() =>
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 1 AND HEX(b) = '01020000' AND y = 2026 AND e = 'Alpha' AND f = 'a,b') OR (id = 2 AND HEX(b) = '01020304' AND y = 1999 AND e = 'Beta' AND f = 'a,b,c') " +
                          "OR (id = 3 AND b IS NULL AND y IS NULL AND e IS NULL AND f IS NULL) OR (id = 4 AND CAST(y AS CHAR) = '0000' AND e = 'it''s' AND f = '') OR (id = 5 AND y = 1970 AND e = 'it''s' AND f = 'a,c')"), Is.EqualTo(5));

    [Test]
    public void AValueTheColumnStoresInAnotherForm_FiresNoUpdateTrigger_WhenItIsDeliveredAgain()
    {
        WritePackage("");
        WriteRow(ColumnsOfOtherForms, "Insert/Update", RowsOfOtherForms);
        Deploy(deliverData: true);
        AssertTheOtherFormsAreStored();
        Exec($"CREATE TABLE {Table("kid")} (id INT)");
        Exec($"CREATE TRIGGER `{MainDb}`.rfd_noted AFTER UPDATE ON {Table("row")} FOR EACH ROW INSERT INTO {Table("kid")} VALUES (NEW.id)");

        Deploy(deliverData: true);

        Assert.That(Scalar($"SELECT GROUP_CONCAT(id ORDER BY id) FROM {Table("kid")}"), Is.EqualTo(System.DBNull.Value), "the rows that were written again");
        AssertTheOtherFormsAreStored();
    }

    // What looks like another form of the stored value and is another value is delivered.
    [Test]
    public void AChangeToAValueTheColumnStoresInAnotherForm_IsDelivered()
    {
        WritePackage("");
        WriteRow(ColumnsOfOtherForms, "Insert/Update", RowsOfOtherForms);
        Deploy(deliverData: true);

        WriteRow(ColumnsOfOtherForms, "Insert/Update", """
            [ { "id": 1, "b": "AQIA/w==", "y": 27, "e": "3", "f": "a" }, { "id": 2, "b": "AQID", "y": 9, "e": "alpha", "f": "c,b" }, { "id": 5, "b": "AQ==", "y": "71", "e": 1, "f": "b,c,a" } ]
            """);
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 1 AND HEX(b) = '010200FF' AND y = 2027 AND e = 'it''s' AND f = 'a') OR (id = 2 AND HEX(b) = '01020300' AND y = 2009 AND e = 'Alpha' AND f = 'b,c') " +
                          "OR (id = 5 AND HEX(b) = '01000000' AND y = 1971 AND e = 'Alpha' AND f = 'a,b,c')"), Is.EqualTo(3));
    }
}
