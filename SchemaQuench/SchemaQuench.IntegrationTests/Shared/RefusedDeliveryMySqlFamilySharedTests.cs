// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using Schema.Utility;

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

    private void WriteTimes(string type, string mergeType, string rows, string timeZone = null, string matchColumns = null) =>
        WriteRow($"{{ \"Name\": \"at\", \"DataType\": \"{type}\", \"Nullable\": true }}, {{ \"Name\": \"w\", \"DataType\": \"INT\", \"Nullable\": true }}",
            $", \"DataDelivery\": {{ \"ContentFile\": \"row.tabledata\", \"MergeType\": \"{mergeType}\"" +
            (timeZone == null ? "" : $", \"TimeZone\": \"{timeZone}\"") + (matchColumns == null ? "" : $", \"MatchColumns\": \"{matchColumns}\"") + " }", mergeType, rows);

    // 10:00 UTC on the last day of 2026, and what the other rows are from it, in seconds.
    private const long TenOClock = 1798711200;

    private void AssertTheMoment(int id, decimal afterTen) =>
        Assert.That(Scalar($"SELECT UNIX_TIMESTAMP(at) - {TenOClock} FROM {Table("row")} WHERE id = {id}"), Is.EqualTo(afterTen), $"row {id}");

    // Under a strict sql_mode MariaDB may refuse the character before the delivery does, in its own words. The row is named either way.
    [Test]
    public void ACharacterTheColumnsCharacterSetLacks_IsRefusedByName_UnderAStrictModeToo([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        Assert.That(Scalar("SELECT @@GLOBAL.sql_mode").ToString(), Does.Contain("STRICT_TRANS_TABLES"), "what this test is about");
        WritePackage("");
        WriteRow("{ \"Name\": \"s\", \"DataType\": \"VARCHAR(10)\", \"CharacterSet\": \"latin1\", \"Nullable\": true }", mergeType, "[{\"id\":1,\"s\":\"caf\u00e9\"},{\"id\":2,\"s\":\"\u041f\"}]");

        var log = string.Join("\n", Deploy(expectSuccess: false, deliverData: true).Log);

        Assert.That(log, Does.Match("has a character that its column's character set does not have, and would be stored as another one|Cannot convert 'utf8mb4' character 0xD09F to 'latin1'"));
        Assert.That(log, Does.Contain("The refused row: id = 2, row 2 of 2, column s. None of this delivery's rows were stored."));
        Assert.That(Scalar($"SELECT COUNT(*) FROM {Table("row")}"), Is.Zero);
    }

    // Each of them can find a row by the key, and the delivery names them to the server.
    [Test]
    public void ATableWithSeveralIndexesOnItsKey_IsDelivered([Values] bool byScript, [Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values(1, 3, 5)] int others)
    {
        string[] names = ["ix_w", "ix, `` w", "ix_w_x", "ix_id_x", "ix_w_id"], on = ["w", "w,x", "w,x,id", "id,x", "w,id"];
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        void Deliver(string rows)
        {
            WriteFile("Tables", "row.json", $$"""
                { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "w", "DataType": "INT", "Nullable": false }, { "Name": "x", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id,w" }, {{string.Join(", ", names.Take(others).Select((n, i) => $"{{ \"Name\": \"`{n}`\", \"IndexColumns\": \"{on[i]}\" }}"))}} ]
                  {{(byScript ? "" : $$""", "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}" }""")}} }
                """);
            WriteFile("", "row.tabledata", rows);
            if (byScript)
            {
                Deploy();
                using var cmd = Connection.CreateCommand();
                WriteFile("After Scripts", "Populate row [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, MainDb, Table("row").Split('.')[^1], rows, "id,w",
                    mergeUpdate: mergeType.Contains("Update", StringComparison.Ordinal), mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: false, tokenizeScripts: false, mergeFilter: null,
                    mySqlServerVersionNum: Convert.ToInt32(Scalar("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)"), CultureInfo.InvariantCulture)));
            }
            Deploy(deliverData: !byScript);
        }

        Deliver("[{\"id\":1,\"w\":1,\"x\":1},{\"id\":2,\"w\":1,\"x\":1}]");
        Deliver("[{\"id\":1,\"w\":1,\"x\":5},{\"id\":1,\"w\":2,\"x\":6}]");

        Assert.That(new[] { "id = 1 AND w = 1 AND x = 5", "id = 1 AND w = 2 AND x = 6", "1 = 1" }.Select(w => Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {Table("row")} WHERE {w}"), CultureInfo.InvariantCulture)),
            Is.EqualTo(new long[] { mergeType == "Insert" ? 0 : 1, 1, mergeType == "Insert/Update/Delete" ? 2 : 3 }));
    }

    [Test]
    public void ATimestampWithAZone_IsStoredAsTheMomentItNames([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values(null, "+02:00", "-05:30")] string timeZone)
    {
        WritePackage("");
        WriteTimes("TIMESTAMP(3)", mergeType, """
            [ { "id": 1, "at": "2026-12-31T10:00:00Z" }, { "id": 2, "at": "2026-12-31T10:00:00+01:00" }, { "id": 3, "at": "2026-12-31 10:00:00.1234 -05:30" },
              { "id": 4, "at": "2026-12-31 10:00:00" }, { "id": 5, "at": null }, { "id": 6, "at": "2027-01-01T00:00\u002B14:00", "w": 6 } ]
            """, timeZone);

        Deploy(deliverData: true);

        void AssertTheMoments()
        {
            AssertTheMoment(1, 0);
            AssertTheMoment(2, -3600);
            AssertTheMoment(3, 19800.123m);
            AssertTheMoment(4, timeZone switch { null => Convert.ToDecimal(Scalar($"SELECT UNIX_TIMESTAMP('2026-12-31 10:00:00') - {TenOClock}"), System.Globalization.CultureInfo.InvariantCulture), "+02:00" => -7200, _ => 19800 });
            AssertTheMoment(6, 0);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 5 AND at IS NULL) OR (id = 6 AND w = 6)"), Is.EqualTo(2));
        }
        AssertTheMoments();
        // The same moments, some of them in another zone.
        WriteTimes("TIMESTAMP(3)", mergeType, """
            [ { "id": 1, "at": "2026-12-31T12:30:00+02:30" }, { "id": 2, "at": "2026-12-31T09:00:00z" }, { "id": 3, "at": "2026-12-31T15:30:00.1234Z" },
              { "id": 4, "at": "2026-12-31 10:00:00" }, { "id": 5, "at": null }, { "id": 6, "at": "2026-12-31T10:00:00+00:00", "w": 6 } ]
            """, timeZone);
        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);
        AssertTheMoments();
    }

    [Test]
    public void ATimestampWithAZone_FindsItsRow_WhenItIsTheMatchColumn([Values("Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        WritePackage("");
        WriteTimes("TIMESTAMP", mergeType, """[ { "id": 1, "at": "2026-12-31T10:00:00Z", "w": 1 }, { "id": 2, "at": "2026-12-31T10:00:00+01:00", "w": 1 } ]""", "+02:00", "at");
        Deploy(deliverData: true);
        WriteTimes("TIMESTAMP", mergeType, """[ { "id": 1, "at": "2026-12-31T11:00:00+01:00", "w": 2 }, { "id": 2, "at": "2026-12-31T09:00:00Z", "w": 3 } ]""", "+02:00", "at");

        Deploy(deliverData: true);

        Assert.That(Scalar($"SELECT GROUP_CONCAT(id, '|', w ORDER BY id) FROM {Table("row")}"), Is.EqualTo("1|2,2|3"));
        AssertTheMoment(1, 0);
        AssertTheMoment(2, -3600);
    }

    // What a release that left the zone out stored: the moment the time would be in the session's zone.
    [Test]
    public void ATimestampStoredWithoutItsZone_IsCorrectedByTheNextDelivery([Values("Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        WritePackage("");
        WriteTimes("TIMESTAMP", mergeType, """[ { "id": 1, "at": "2026-12-31 10:00:00" }, { "id": 2, "at": "2026-12-31 10:00:00" }, { "id": 3, "at": "2026-12-31 10:00:00" } ]""", "+02:00");
        Deploy(deliverData: true);
        AssertTheMoment(1, -7200);
        Exec($"CREATE TABLE {Table("kid")} (id INT)");
        Exec($"CREATE TRIGGER `{MainDb}`.rfd_noted AFTER UPDATE ON {Table("row")} FOR EACH ROW INSERT INTO {Table("kid")} VALUES (NEW.id)");
        WriteTimes("TIMESTAMP", mergeType, """[ { "id": 1, "at": "2026-12-31T10:00:00Z" }, { "id": 2, "at": "2026-12-31T10:00:00+01:00" }, { "id": 3, "at": "2026-12-31 10:00:00" } ]""", "+02:00");

        Deploy(deliverData: true);

        AssertTheMoment(1, 0);
        AssertTheMoment(2, -3600);
        AssertTheMoment(3, -7200);
        Assert.That(Scalar($"SELECT GROUP_CONCAT(id ORDER BY id) FROM {Table("kid")}"), Is.EqualTo("1,2"), "the rows that were updated");
    }

    // Rows that reference their own table are added first and their references filled in after.
    [Test]
    public void ATimestampWithAZone_IsStoredAsTheMomentItNames_InATableThatReferencesItself()
    {
        WritePackage("");
        void Write(string first) => WriteFile("", "row.tabledata", $$"""[ { "id": 1, "up": 2, "at": "{{first}}" }, { "id": 2, "up": 1, "at": "2026-12-31T10:00:00+01:00" } ]""");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "up", "DataType": "INT", "Nullable": true }, { "Name": "at", "DataType": "TIMESTAMP", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_rfd_row_up", "Columns": "up", "RelatedTable": "rfd_row", "RelatedColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update", "TimeZone": "+02:00" } }
            """);
        Write("2026-12-31T10:00:00Z");

        Deploy(deliverData: true);

        Assert.That(Scalar($"SELECT GROUP_CONCAT(up ORDER BY id) FROM {Table("row")}"), Is.EqualTo("2,1"));
        AssertTheMoment(1, 0);
        AssertTheMoment(2, -3600);
        Write("2026-12-31T11:00:00+01:00");
        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);
    }

    // What no TIMESTAMP holds, and a zone that is none.
    [Test]
    public void ATimestampWithAZone_IsRefused_WhenItNamesNoMomentTheColumnHolds([Values("2026-02-30T10:00:00Z", "2026-12-31T10:00:00+15:00", "1970-01-01T00:00:00Z", "1969-12-31T23:00:00-00:30")] string time, [Values("Insert", "Insert/Update")] string mergeType)
    {
        WritePackage("");
        WriteTimes("TIMESTAMP", mergeType, $"[ {{ \"id\": 1, \"at\": \"{time}\" }} ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(run.Log, Has.Some.Contains("The refused row: id = 1, row 1 of 1, column at."));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.Zero);
    }

    // A column without a zone takes the time as it is written, and a Z is no more than the end of it.
    [Test]
    public void ADatetimeThatEndsInZ_IsStoredAsWritten([Values(null, "+02:00")] string timeZone)
    {
        WritePackage("");
        WriteTimes("DATETIME", "Insert/Update", """[ { "id": 1, "at": "2026-12-31T10:00:00Z" }, { "id": 2, "at": "2026-12-31 10:00:00" } ]""", timeZone);

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE at = '2026-12-31 10:00:00'"), Is.EqualTo(2));
        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);
    }

    [Test]
    public void AnOffset_ForADatetime_IsRefusedWhereTheServerWouldLeaveItOut_AndReadAsTheServerReadsItElsewhere([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool storedWithoutIt)
    {
        WritePackage("");
        WriteTimes("DATETIME", mergeType, """[ { "id": 1, "at": "2026-12-31 10:00:00" }, { "id": 2, "at": "2026-12-31 10:00:00" } ]""");
        if (storedWithoutIt) Deploy(deliverData: true);
        WriteFile("", "row.tabledata", """[ { "id": 1, "at": "2026-12-31 10:00:00" }, { "id": 2, "at": "2026-12-31T10:00:00+01:00" } ]""");
        if (Platform != Schema.Domain.Platform.MariaDb &&
            Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 10000 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 3), '.', -1), '-', 1)") >= 80019)
        {
            // MySQL reads an offset from 8.0.19 on, and stores what the clock of the session's zone shows then.
            Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty);
            Deploy(deliverData: true);
            var stored = storedWithoutIt && mergeType == "Insert" ? "'2026-12-31 10:00:00'" : "CONVERT_TZ('2026-12-31 09:00:00', '+00:00', @@GLOBAL.time_zone)";
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2 AND at = {stored}"), Is.EqualTo(1));
            return;
        }

        // The server leaves it out of a comparison too, so the stored row looks the same as the file's.
        foreach (var whatIf in new[] { true, false })
            Assert.That(Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true).Log,
                Has.Some.Contains("row.tabledata' has a time with an offset in column 'at', in row 2. ").And.Contains("would leave out the offset of '2026-12-31T10:00:00+01:00'"), $"preview: {whatIf}");

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(storedWithoutIt ? 2 : 0));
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
