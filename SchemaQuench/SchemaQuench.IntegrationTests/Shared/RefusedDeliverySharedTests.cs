// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A row the table refuses fails the delivery by name and leaves nothing of it behind (#880, #881), and a value is stored
/// as a plain INSERT stores it or refused as a plain INSERT refuses it (#882), on every engine.
/// </summary>
[NonParallelizable]
public abstract class RefusedDeliverySharedTests : ObjectScriptDeployFixture
{
    protected override bool ExpectedFailuresMustFail => true;

    private const string Prefix = "rfd_";

    protected virtual string Identity(string name) => $"\"Name\": \"{Prefix}{name}\"";
    protected virtual string PrimaryKey(string name) => "PRIMARY";
    protected virtual string Related(string name) => $"\"RelatedTable\": \"{Prefix}{name}\"";
    protected virtual string DateTimeType => "DATETIME";
    protected virtual string BinaryType => "BINARY(4)";
    protected virtual string DropForeignKeyWord => "CONSTRAINT";
    protected abstract string Table(string name);
    protected virtual string DropSql(string name) => $"DROP TABLE IF EXISTS {Table(name)}";

    // The tables stay from one refusal case to the next: a refused delivery leaves them as they were, and each case starts
    // from the same one row. Any other test drops them first.
    private bool _tablesStand;

    private static bool IsARefusalCase => TestContext.CurrentContext.Test.MethodName == nameof(ARowTheTableRefuses_FailsTheDeliveryByName_AndNothingIsStored);

    [SetUp]
    [TearDown]
    public void DropTablesUnlessTheNextCaseUsesThem()
    {
        if (!_tablesStand || !IsARefusalCase || TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Failed) DropTables();
    }

    [OneTimeTearDown]
    public void DropTables()
    {
        _tablesStand = false;
        foreach (var name in new[] { "row", "parent" })
            if (Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_NAME = '{Prefix}{name}' AND CONSTRAINT_NAME = 'fk_{Prefix}{name}_ref'") > 0)
                Exec($"ALTER TABLE {Table(name)} DROP {DropForeignKeyWord} fk_{Prefix}{name}_ref");
        foreach (var name in new[] { "kid", "row", "parent", "TWIN", "twin" }) Exec(DropSql(name));
    }

    // RefusedDeliveryMySqlFamilySharedTests has the one of MySQL and MariaDB.
    [Test]
    public void AnOffset_ForATimeWithoutAZone_IsRefusedWhereTheServerWouldLeaveItOut_AndAZIsLeftOut([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool xml, [Values("+01:00", "-05:30")] string offset)
    {
        if (Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("Its own test.");
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "{{DateTimeType}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}"{{(xml ? ", \"ContentEncoding\": \"Xml\"" : "")}} } }
            """);
        void Rows(string second) => WriteFile("", "row.tabledata", xml
            ? $"<rows><row><c n=\"id\">1</c><c n=\"at\">2026-12-31T10:00:00</c></row><row><c n=\"id\">2</c><c n=\"at\">{second}</c></row></rows>"
            : $"[ {{ \"id\": 1, \"at\": \"2026-12-31T10:00:00\" }}, {{ \"id\": 2, \"at\": \"{second}\" }} ]");

        Rows("2026-12-31T10:00:00" + offset);
        if (xml && Platform == Platform.SqlServer)
        {
            // Out of XML it stores the moment in UTC.
            Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty);
            Deploy(deliverData: true);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2 AND at = '2026-12-31T{(offset[0] == '+' ? "09:00" : "15:30")}:00'"), Is.EqualTo(1));
            return;
        }
        // The preview comes before the table, and then before a change to its rows.
        WriteFile("Tables", "parent.json", $$"""
            { {{Identity("parent")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("parent")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "parent.tabledata", "MergeType": "Insert" } }
            """);
        WriteFile("", "parent.tabledata", "[ { \"id\": 1 } ]");
        void AssertRefused()
        {
            foreach (var whatIf in new[] { true, false })
                Assert.That(Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true).Log,
                    Has.Some.Contains("row.tabledata' has a time with an offset in column 'at', in row 2. ").And.Contains($"would leave out the offset of '2026-12-31T10:00:00{offset}'"), $"preview: {whatIf}");
        }
        AssertRefused();
        Assert.That(new[] { Count($"SELECT COUNT(*) FROM {Table("row")}"), Count($"SELECT COUNT(*) FROM {Table("parent")}") }, Is.All.Zero, "no table is delivered, the other one included");

        Rows("2026-12-31T10:00:00Z");
        Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty);
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE at = '2026-12-31T10:00:00'"), Is.EqualTo(2));
        Rows("2026-12-31T10:00:00" + offset);
        AssertRefused();
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE at = '2026-12-31T10:00:00'"), Is.EqualTo(2));
    }

    // The preview goes by the column as the package declares it. Only the server knows what a column of MySQL or MariaDB takes from its table.
    [Test]
    public void ACharacterThatTheColumnLacks_IsForetoldByThePreview([Values("Insert", "Insert/Update")] string mergeType, [Values] bool tableIsThere)
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL) Assert.Ignore("A PostgreSQL column holds what its database does, and the server refuses any other character.");
        var isMySql = Platform.GetBasePlatform() == Platform.MySQL;
        void Write(string column, string table = "") => WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}{{table}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "s", {{column}}, "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}" } }
            """);
        void Rows(string second) => WriteFile("", "row.tabledata", $"[ {{ \"id\": 1, \"s\": \"caf\u00e9\" }}{(second == null ? "" : $", {{ \"id\": 2, \"s\": \"{second}\" }}")} ]");
        string[] narrow = isMySql ? ["\"DataType\": \"VARCHAR(10)\", \"CharacterSet\": \"latin1\"", "\"DataType\": \"VARCHAR(10)\", \"Collation\": \"latin1_swedish_ci\""]
            : ["\"DataType\": \"VARCHAR(10)\"", "\"DataType\": \"VARCHAR(10)\", \"Collation\": \"Latin1_General_CI_AS\""];
        WritePackage("");
        foreach (var column in narrow)
        {
            DropTables();
            Write(column);
            if (tableIsThere)
            {
                Rows(null);
                Deploy(deliverData: true);
            }
            Rows("\u041f");

            var preview = Deploy(whatIf: true, deliverData: true);
            var refused = Deploy(expectSuccess: false, deliverData: true);

            Assert.That(preview.WouldFail(), Does.Match(@"^dataDelivery .*rfd_row: Content file '.*row\.tabledata' has a character in column s of the row where id = 2 that the column's (code page|character set) does not have"), column);
            Assert.That(preview.Log, Has.Some.Match("^WARN .*The deploy would fail\\. Content file "), column);
            Assert.That(string.Join("\n", refused.Log), Does.Contain("The refused row: id = 2, row 2 of 2, column s."), column);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(tableIsThere ? 1 : 0), column);
        }

        if (isMySql && !tableIsThere)
        {
            DropTables();
            Write("\"DataType\": \"VARCHAR(10)\"", ", \"CharacterSet\": \"latin1\"");
            Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty, "the preview cannot know it");
            Assert.That(string.Join("\n", Deploy(expectSuccess: false, deliverData: true).Log), Does.Contain("The refused row: id = 2, row 2 of 2, column s."));
        }

        // The same run makes the column one that has it.
        Write(isMySql ? "\"DataType\": \"VARCHAR(10)\", \"CharacterSet\": \"utf8mb4\"" : "\"DataType\": \"NVARCHAR(10)\"");
        Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty);
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(2));
    }

    // It names the same moment as a Z, and PostgreSQL writes a time with a zone that way.
    [Test]
    public void AZeroOffset_ForATimeWithoutAZone_IsLeftOutAsAZIs([Values("Insert", "Insert/Update")] string mergeType, [Values] bool xml, [Values("+00:00", "-00:00")] string offset)
    {
        var isMySql = Platform.GetBasePlatform() == Platform.MySQL;
        if (isMySql && offset[0] == '-' && Platform == Platform.MySQL) Assert.Ignore("MySQL has no -00:00.");
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "{{DateTimeType}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}"{{(xml ? ", \"ContentEncoding\": \"Xml\"" : "")}} } }
            """);
        WriteFile("", "row.tabledata", xml ? $"<rows><row><c n=\"id\">1</c><c n=\"at\">2026-12-31T10:00:00{offset}</c></row></rows>" : $"[ {{ \"id\": 1, \"at\": \"2026-12-31T10:00:00{offset}\" }} ]");

        Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty);
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE at = '2026-12-31T10:00:00'"), Is.EqualTo(1));
        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);
    }

    // The server fills such a column, and its value in the file is ignored whatever it holds.
    [Test]
    public void AValueForAComputedColumn_IsIgnored_WithAnOffsetOrACharacterTheColumnLacks([Values("Insert", "Insert/Update")] string mergeType, [Values] bool offset)
    {
        var (at, text) = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ("\"DataType\": \"DATETIME2(0)\", \"ComputedExpression\": \"DATEADD(DAY, 1, [at])\"", "\"DataType\": \"VARCHAR(10)\", \"ComputedExpression\": \"CAST([id] AS VARCHAR(10))\""),
            Platform.PostgreSQL => ("\"DataType\": \"TIMESTAMP(0)\", \"GenerationExpression\": \"at + '1 day'::interval\"", "\"DataType\": \"VARCHAR(10)\", \"GenerationExpression\": \"id::varchar\""),
            _ => ("\"DataType\": \"DATETIME\", \"GenerationExpression\": \"`at` + INTERVAL 1 DAY\"", "\"DataType\": \"VARCHAR(10)\", \"CharacterSet\": \"latin1\", \"GenerationExpression\": \"CONCAT(`id`, 'x')\"")
        };
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "{{DateTimeType}}", "Nullable": true },
                { "Name": "c", {{at}}, "Nullable": true }, { "Name": "s", {{text}}, "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}" } }
            """);
        foreach (var id in new[] { 1, 2 })
        {
            WriteFile("", "row.tabledata", $"[ {{ \"id\": {id}, \"at\": \"2026-12-30T10:00:00\", {(offset ? "\"c\": \"2026-12-31T10:00:00+01:00\"" : "\"s\": \"\u041f\"")} }} ]");

            Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty, $"before row {id}");
            Deploy(deliverData: true);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE c = '2026-12-31T10:00:00'"), Is.EqualTo(id));
        }
    }

    // Two tables that reference each other are filled in two passes. Both files are read before the first, so neither table gets a row.
    [Test]
    public void AnOffset_ForATimeWithoutAZone_IsRefusedBeforeTheFirstOfTwoPasses()
    {
        if (Platform.GetBasePlatform() == Platform.MySQL) Assert.Ignore("Its own test.");
        WritePackage("");
        foreach (var (name, other) in new[] { ("row", "parent"), ("parent", "row") })
        {
            WriteFile("Tables", $"{name}.json", $$"""
                { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "ref", "DataType": "INT", "Nullable": true }, { "Name": "at", "DataType": "{{DateTimeType}}", "Nullable": true } ],
                  "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ { "Name": "fk_rfd_{{name}}_ref", "Columns": "ref", {{Related(other)}}, "RelatedColumns": "id" } ],
                  "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "Insert/Update" } }
                """);
            WriteFile("", $"{name}.tabledata", """[ { "id": 1, "ref": 1, "at": "2026-12-31T10:00:00+01:00" } ]""");
        }

        foreach (var whatIf in new[] { true, false })
        {
            var said = string.Join("\n", Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true).Log);
            Assert.That(said, Does.Contain("row.tabledata' has a time with an offset").And.Contain("parent.tabledata' has a time with an offset").And.Not.Contain("pass 1"), $"preview: {whatIf}");
        }
        Assert.That(new[] { Count($"SELECT COUNT(*) FROM {Table("row")}"), Count($"SELECT COUNT(*) FROM {Table("parent")}") }, Is.All.Zero);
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
        Exec(OneRow);
    }

    protected virtual bool ServerKeepsCaseApart => true;

    // The deliveries were counted off by table name whatever its case, so the second of two such tables was never delivered,
    // at exit 0; and one referencing the other read as a table referencing itself.
    [Test]
    public void TwoTablesWhoseNamesDifferOnlyInCase_EachGetTheirRows()
    {
        if (!ServerKeepsCaseApart) Assert.Ignore("This server folds table names, so the two are one table and the package is refused.");
        void WriteTwin(string name, string file, string rows, string foreignKey)
        {
            WriteFile("Tables", file + ".json", $$"""
                { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "ref", "DataType": "INT", "Nullable": false } ],
                  "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ]{{foreignKey}},
                  "DataDelivery": { "ContentFile": "{{file}}.tabledata", "MergeType": "Insert/Update" } }
                """);
            WriteFile("", file + ".tabledata", rows);
        }
        WritePackage("");
        WriteTwin("twin", "lower", "[ { \"id\": 1, \"ref\": 0 }, { \"id\": 2, \"ref\": 0 } ]", "");
        WriteTwin("TWIN", "upper", "[ { \"id\": 7, \"ref\": 2 } ]",
            $", \"ForeignKeys\": [ {{ \"Name\": \"fk_{Prefix}twin\", \"Columns\": \"ref\", {Related("twin")}, \"RelatedColumns\": \"id\" }} ]");

        var run = Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("twin")}"), Is.EqualTo(2), "rfd_twin: " + string.Join(" | ", run.Log));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("TWIN")}"), Is.EqualTo(1), "rfd_TWIN");
        });
    }

    private string OneRow => $"INSERT INTO {Table("row")} (id, u, n) VALUES (1, 1, 1)";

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
        if (_tablesStand)
        {
            foreach (var name in new[] { "row", "parent" }) Exec($"DELETE FROM {Table(name)}");
            Exec(OneRow);
        }
        else
        {
            DeployWithOneRow();
            _tablesStand = true;
        }
        // The first case runs the whole deploy for each merge type. The tables are as declared by then, so the others deliver
        // without comparing them again.
        var wholeDeploy = values == (string)((object[])Refusals[0])[0];
        foreach (var mergeType in new[] { "Insert", "Insert/Update", "Insert/Update/Delete" })
        {
            WriteTables(mergeType, $"[ {{ \"id\": 3, \"u\": 3, \"n\": 3 }}, {{ \"id\": 2, {values} }}, {{ \"id\": 1, \"u\": 1, \"n\": 9 }} ]");

            var run = Deploy(expectSuccess: false, deliverData: true, updateTables: wholeDeploy);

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

    // Read as no value, the key sent every row to NULL, and the delete then took the rows the table had, #923.
    [Test]
    public void AKeySpelledInAnotherCaseThanItsColumn_IsThatColumn()
    {
        DeployWithOneRow();
        WriteTables("Insert/Update/Delete", "[ { \"ID\": 1, \"U\": 5, \"N\": 9 }, { \"ID\": 2, \"U\": 6, \"N\": 2 } ]");

        Deploy(deliverData: true);

        Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u=5 n=9"));
    }

    [Test]
    public void ARowWithTwoSpellingsOfOneColumn_IsRefusedWithTheRowsKept()
    {
        DeployWithOneRow();
        WriteTables("Insert/Update/Delete", "[ { \"id\": 1, \"u\": 5, \"U\": 6, \"n\": 9 } ]");

        var refused = Deploy(expectSuccess: false, deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(string.Join("\n", refused.Log), Does.Contain("more than one key for column 'u'"));
            Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
        });
    }

    // The merge script DataTongs writes for the table, deployed with its data changed by hand after it was written.
    private DeployResult DeployGeneratedScript(bool tokenized, bool isXml, (string Json, string Xml) rows, bool expectSuccess, Func<string, string> edit,
        int writtenOnMySqlVersion = 0, Func<string, string> editScript = null, string existingRows = null)
    {
        const string token = Prefix + "row.tabledata";
        var basePlatform = Platform.GetBasePlatform();
        if (basePlatform == Platform.MySQL && tokenized && isXml) Assert.Ignore("DataTongs writes no such script for MySQL and MariaDB.");
        WritePackageWith($", \"ScriptTokens\": {{ \"{token}\": \"<*File*>{token}\" }}", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteTables(null, null);
        var data = isXml ? rows.Xml : rows.Json;
        WriteFile("", token, tokenized ? edit(data) : data);
        Deploy();
        Exec(existingRows ?? OneRow);

        using var cmd = Connection.CreateCommand();
        var script = MergeScriptHelper.BuildMergeScript(Platform, cmd,
            basePlatform switch { Platform.SqlServer => "dbo", Platform.PostgreSQL => "public", _ => MainDb }, Prefix + "row", data,
            basePlatform switch { Platform.SqlServer => "[id]", Platform.PostgreSQL => "\"id\"", _ => "`id`" },
            mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: tokenized, mergeFilter: null,
            pgServerVersionNum: basePlatform == Platform.PostgreSQL ? (int)Count("SELECT current_setting('server_version_num')::int / 10000") : 0,
            mySqlServerVersionNum: writtenOnMySqlVersion > 0 ? writtenOnMySqlVersion : basePlatform == Platform.MySQL ? (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") : 0,
            contentEncoding: isXml ? "Xml" : "Json", contentFileToken: token);
        if (editScript != null) script = editScript(script);
        WriteFile("After Scripts", "Populate row.sql", tokenized ? script : edit(script));
        return Deploy(expectSuccess: expectSuccess);
    }

    // Each script of a slot runs on one session: a transaction the failed one leaves open would take the later one's work with it.
    [Test]
    public void AfterAGeneratedScriptThatFails_TheNextScriptIsStored_AndNoRowOfTheFailedOne([Values] bool tokenized)
    {
        const string changed = "[{\"id\":1,\"u\":5,\"n\":9},{\"id\":2,\"u\":6,\"n\":2}]";
        var run = DeployGeneratedScript(tokenized, false, (changed, null), false,
            s => s.EditedByPattern(@"""n"":""?2""?\}", "\"n\":null}"), editScript: s =>
        {
            WriteFile("After Scripts", "Then another.sql", $"INSERT INTO {Table("row")} (id, u, n) VALUES (40, 40, 40)");
            return s;
        });

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure?.Error, Does.Contain("Populate row.sql"), string.Join("\n", run.Log));
            Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u=1 n=1"));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 40"), Is.EqualTo(1), "the next script's row");
        });
    }

    private static readonly (string, string) TwoRows = ("[{\"id\":1,\"u\":5,\"n\":9},{\"id\":2,\"u\":6,\"n\":2}]",
        "<rows><row><c n=\"id\">1</c><c n=\"u\">5</c><c n=\"n\">9</c></row><row><c n=\"id\">2</c><c n=\"u\">6</c><c n=\"n\">2</c></row></rows>");

    // The engines read a key exactly, so the column was set to NULL at exit 0.
    [Test]
    public void AGeneratedScriptWhoseDataSpellsAKeyInAnotherCase_IsRefusedBeforeAnyRowChanges([Values] bool tokenized, [Values] bool isXml)
    {
        var refused = DeployGeneratedScript(tokenized, isXml, TwoRows, expectSuccess: false,
            text => text.EditedByPattern("(?<=\"|<c n=\")u(?=\":|\">)", "U", 1));   // one row: two NULLs would break the unique index

        var error = refused.Log.FirstOrDefault(l => l != null && l.Contains("has the key 'U'"));
        Assert.Multiple(() =>
        {
            Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
            Assert.That(error, Is.Not.Null, string.Join("\n", refused.Log));
            Assert.That(error, Does.Contain("only as 'u'"));
            Assert.That(error, Does.Contain(tokenized ? Prefix + "row.tabledata" : "Populate row.sql"));
        });
    }

    // The engines read these as no rows, or as a row of NULLs, and a deleting delivery emptied the table at exit 0.
    [Test]
    public void AContentFileThatIsNotAListOfRows_IsRefused_AndTheTableKeepsItsRow()
    {
        DeployWithOneRow();
        foreach (var (content, encoding) in new[]
                 {
                     ("{\"id\":1,\"u\":5,\"n\":9}", "Json"), ("null", "Json"), ("[null]", "Json"), ("[{\"id\":1,\"u\":5,\"n\":9}", "Json"),
                     ("<table><row><c n=\"id\">1</c></row></table>", "Xml"), ("<rows xmlns=\"urn:x\"><row><c n=\"id\">1</c></row></rows>", "Xml"),
                 })
        {
            WriteTables("Insert/Update/Delete", content, $", \"ContentEncoding\": \"{encoding}\"");
            foreach (var whatIf in new[] { true, false })
            {
                var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

                Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"), $"{content}, whatIf {whatIf}");
                Assert.That(run.Log, Has.Some.Contains("row.tabledata").And.Contains($"{encoding} content file"), $"{content}, whatIf {whatIf}");
            }
        }

        WriteTables("Insert/Update/Delete", "[]");
        Deploy(deliverData: true, updateTables: false);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.Zero, "an empty list is a list, and this delivery deletes");
    }

    // A row without its key matched no row of the table. On MySQL and MariaDB a deleting delivery then emptied it, at exit 0.
    [Test]
    public void ARowWithoutItsKey_IsRefusedInPreviewAndDeploy_AndTheTableKeepsItsRow()
    {
        DeployWithOneRow();
        foreach (var (content, encoding, says) in new[]
                 {
                     ("[{},{}]", "Json", Platform == Platform.SqlServer ? "has no column at all in row 1 and in 1 more" : "holds 2 row(s), and none of them has a column"),
                     ("[{\"id\":1,\"u\":5,\"n\":9},{\"u\":6,\"n\":2}]", "Json", "has no value for 'id' (missing or null), which its rows are matched by and which cannot be NULL, in row 2"),
                     ("[{\"id\":null,\"u\":5,\"n\":9}]", "Json", "has no value for 'id'"),
                     ("<rows><row/><row/></rows>", "Xml", "has no column at all in row 1 and in 1 more"),
                     ("<rows><row><c n=\"id\">1</c><c n=\"n\">9</c></row><row><c n=\"n\">2</c></row></rows>", "Xml", "has no value for 'id'"),
                 })
            foreach (var mergeType in new[] { "Insert/Update", "Insert/Update/Delete" })
            {
                WriteTables(mergeType, content, $", \"ContentEncoding\": \"{encoding}\"");
                foreach (var whatIf in new[] { true, false })
                {
                    var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

                    Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"), $"{content}, {mergeType}, whatIf {whatIf}");
                    Assert.That(run.Log, Has.Some.Contains("row.tabledata").And.Contains(says), $"{content}, {mergeType}, whatIf {whatIf}");
                }
            }
    }

    [Test]
    public void AGeneratedScriptWithARowWithoutItsKey_IsRefused_AndTheTableKeepsItsRow([Values] bool tokenized, [Values] bool ofAnEarlierRelease,
        [Values("[{},{}]", "[{\"id\":1,\"u\":5,\"n\":9},{\"u\":6,\"n\":2}]")] string data)
    {
        var refused = DeployGeneratedScript(tokenized, isXml: false, TwoRows, expectSuccess: false,
            text => text.EditedByPattern(@"\[\{""id"".*?\}\]", data),   // MariaDB before 10.6 is given the numbers as strings
            editScript: script => ofAnEarlierRelease ? script.EditedByPattern(@"/\*ss-content-keys:[^*]+\*/", "") : script);
        var afterDeploy = RowsStored();
        var preview = Deploy(whatIf: true, expectSuccess: false);

        var says = Does.Contain("Unable to quench").And.Contain("No row was changed.").And.Match("has no column at all in row 1|none of them has a column|has no value for 'id'.* in row 2");
        Assert.Multiple(() =>
        {
            Assert.That(afterDeploy, Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
            Assert.That(refused.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", refused.Log));
            Assert.That(preview.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", preview.Log));
        });
    }

    // A preview does not run the queries, so what such a token will hold is the deploy's to judge. Any other token stays as it is.
    [Test]
    public void AGeneratedScriptWhoseDataIsAToken_IsRefusedInAPreview_UnlessAQueryGivesTheTokenItsValue([Values] bool aQueryGivesIt)
    {
        DeployGeneratedScript(tokenized: false, isXml: false, TwoRows, expectSuccess: aQueryGivesIt, text => text.EditedByPattern(@"\[\{""id"".*?\}\]", "{{RowsOfTheRun}}"),
            editScript: script =>
            {
                if (aQueryGivesIt)
                    WritePackageWith(", \"ScriptTokens\": { \"rowsoftherun\": \"<*Query*>SELECT '[{\\\"id\\\":1,\\\"u\\\":5,\\\"n\\\":9}]'\" }", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
                return script;
            });
        var afterDeploy = RowsStored();
        var preview = Deploy(whatIf: true, expectSuccess: aQueryGivesIt);

        var says = Does.Contain("Unable to quench").And.Contain("Populate row.sql holds text that is not valid Json").And.Contain("No row was changed.");
        Assert.Multiple(() =>
        {
            Assert.That(afterDeploy, Is.EqualTo(aQueryGivesIt ? "1 row(s), row 1 is u=5 n=9" : "1 row(s), row 1 is u=1 n=1"));
            Assert.That(preview.Log.Where(l => l != null), aQueryGivesIt ? Has.None.Contains("Unable to quench") : Has.Some.Matches(says), string.Join("\n", preview.Log));
        });
    }

    [Test]
    public void APreviewOfAScript_ForATableTheDatabaseLacks_GoesByItsFile_AndWarnsWithoutOne()
    {
        DeployGeneratedScript(tokenized: false, isXml: false, TwoRows, expectSuccess: false,
            text => text.EditedByPattern(@"\[\{""id"".*?\}\]", "[{\"id\":1,\"u\":5,\"n\":9},{\"u\":6,\"n\":2}]"));
        DropTables();
        var declared = Deploy(whatIf: true, expectSuccess: false);
        File.Delete(Path.Join(TemplateDir, "Tables", "row.json"));
        var undeclared = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(declared.Log.Where(l => l != null), Has.Some.Contains("Unable to quench").And.Match("has no value for 'id'.* in row 2"), string.Join("\n", declared.Log));
            Assert.That(undeclared.Log.Where(l => l != null), Has.Exactly(1).StartsWith("WARN ").And.Contains("is not checked for rows without their key"), string.Join("\n", undeclared.Log));
        });
    }

    // Xml, and SQL Server's Json, leave a NULL out, so there such a file can be right: it is delivered, with a warning.
    [Test]
    public void RowsWithoutAColumn_ForATableOfNullableColumns([Values("Json", "Xml")] string encoding)
    {
        var refused = encoding == "Json" && Platform != Platform.SqlServer;
        DeployWithOneRow();
        void Write(string rows)
        {
            WriteFile("Tables", "loose.json", $$"""
                { {{Identity("loose")}}, "Columns": [ { "Name": "a", "DataType": "INT", "Nullable": true }, { "Name": "b", "DataType": "INT", "Nullable": true } ]
                  {{(rows == null ? "" : $$""", "DataDelivery": { "ContentFile": "loose.tabledata", "MergeType": "Insert/Update/Delete", "MatchColumns": "a", "ContentEncoding": "{{encoding}}" }""")}} }
                """);
            if (rows != null) WriteFile("", "loose.tabledata", rows);
        }
        Write(null);
        Deploy();
        Exec($"INSERT INTO {Table("loose")} (a, b) VALUES (1, 1)");
        try
        {
            Write(encoding == "Json" ? "[{},{}]" : "<rows><row/><row/></rows>");
            foreach (var whatIf in new[] { true, false })
            {
                var run = Deploy(expectSuccess: !refused, whatIf: whatIf, deliverData: true, updateTables: false);

                Assert.That(run.Log.Where(l => l != null), refused ? Has.Some.Contains("loose.tabledata").And.Contains("holds 2 row(s), and none of them has a column")
                    : Has.Exactly(1).StartsWith("WARN ").And.Contains("loose.tabledata").And.Contains("has no column in any of its rows"), $"whatIf {whatIf}: {string.Join("\n", run.Log)}");
                if (refused || whatIf) Assert.That(Count($"SELECT COUNT(*) FROM {Table("loose")} WHERE a = 1 AND b = 1"), Is.EqualTo(1), $"whatIf {whatIf}");
            }
            if (refused) return;
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("loose")} WHERE a = 1"), Is.Zero, "the delivery deletes");
        }
        finally
        {
            Exec($"DROP TABLE {Table("loose")}");
        }
    }

    // The server fills such a key on MySQL and MariaDB. The MERGE of the others compares it, and failed on a column its source does not have.
    [Test]
    public void AFileWithoutTheKeyTheServerFills_IsDeliveredOnTheMySqlFamily_AndRefusedElsewhere([Values] bool generated, [Values] bool tableIsNew)
    {
        var delivered = Platform.GetBasePlatform() == Platform.MySQL;
        var key = !generated ? "\"DataType\": \"INT\", \"Default\": \"7\"" : Platform switch
        {
            Platform.SqlServer => "\"DataType\": \"INT IDENTITY(7, 1)\"",
            Platform.PostgreSQL => "\"DataType\": \"SERIAL\"",
            _ => "\"DataType\": \"INT\", \"AutoIncrement\": true"
        };
        DeployWithOneRow();
        void Write(string delivery) => WriteFile("Tables", "keyed.json", $$"""
            { {{Identity("keyed")}}, "Columns": [ { "Name": "k", {{key}}, "Nullable": false }, { "Name": "w", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("keyed")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "k" } ]{{delivery}} }
            """);
        if (!tableIsNew)
        {
            Write("");
            Deploy();
        }
        Write(""", "DataDelivery": { "ContentFile": "keyed.tabledata", "MergeType": "Insert/Update" }""");
        WriteFile("", "keyed.tabledata", "[{\"w\":5}]");
        try
        {
            // Both are looked at: a preview that says the wrong thing does not hide what the deploy does.
            Assert.Multiple(() =>
            {
                foreach (var whatIf in new[] { true, false })
                {
                    var run = Deploy(expectSuccess: delivered, whatIf: whatIf, deliverData: true);

                    if (!delivered) Assert.That(run.Log, Has.Some.Contains("keyed.tabledata").And.Contains("has no value for 'k'"), $"whatIf {whatIf}: {string.Join("\n", run.Log)}");
                }
                Assert.That(Count($"SELECT COUNT(*) FROM {Table("keyed")} WHERE k > 0 AND w = 5"), Is.EqualTo(delivered ? 1 : 0));
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS {Table("keyed")}");
        }
    }

    // Rows of one key that match no row of the table are all new. Without an index on the key, MariaDB 10.2 looked at the refusal before the match.
    [Test]
    public void TwoRowsOfOneKeyThatIsNotInTheTable_AreBothDelivered()
    {
        DeployWithOneRow();
        WriteFile("Tables", "loose.json", $$"""
            { {{Identity("loose")}}, "Columns": [ { "Name": "a", "DataType": "INT", "Nullable": true }, { "Name": "b", "DataType": "INT", "Nullable": true } ] }
            """);
        Deploy();
        try
        {
            Exec($"INSERT INTO {Table("loose")} (a, b) VALUES (1, 1)");
            WriteFile("Tables", "loose.json", $$"""
                { {{Identity("loose")}}, "Columns": [ { "Name": "a", "DataType": "INT", "Nullable": true }, { "Name": "b", "DataType": "INT", "Nullable": true } ],
                  "DataDelivery": { "ContentFile": "loose.tabledata", "MergeType": "Insert/Update", "MatchColumns": "a" } }
                """);
            WriteFile("", "loose.tabledata", "[{\"a\":1,\"b\":2},{\"a\":5,\"b\":5},{\"a\":5,\"b\":6}]");

            Deploy(deliverData: true, updateTables: false);

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("loose")} WHERE (a = 1 AND b = 2) OR (a = 5 AND b IN (5, 6))"), Is.EqualTo(3));
        }
        finally
        {
            Exec($"DROP TABLE {Table("loose")}");
        }
    }

    // PostgreSQL, MySQL and MariaDB write a NULL out, SQL Server leaves it out: a row is delivered as it was written either way.
    [Test]
    public void ARowWithSomeColumnsNull_IsDeliveredAsWritten()
    {
        DeployWithOneRow();
        foreach (var row in new[] { "{\"id\":1,\"u\":null,\"n\":9}", "{\"id\":1,\"n\":9}" })
        {
            Exec($"DELETE FROM {Table("row")} WHERE id = 2");
            Exec($"UPDATE {Table("row")} SET u = 1, n = 1");
            WriteTables("Insert/Update/Delete", $"[{row},{{\"id\":2,\"u\":6,\"n\":2}}]");
            Deploy(deliverData: true, updateTables: false);

            Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u= n=9"), row);
        }
    }

    // SQL Server stored it as NULL over the bytes already there, or as other bytes, at exit 0.
    [Test]
    public void ABinaryValueThatIsNotBase64_IsRefused_AndTheBytesStay([Values("Json", "Xml")] string encoding)
    {
        DeployWithOneRow();
        var bytes = Platform.GetBasePlatform() == Platform.PostgreSQL ? "'\\x01020304'" : "0x01020304";
        Exec($"UPDATE {Table("row")} SET b = {bytes} WHERE id = 1");
        string Rows(string value) => encoding == "Json" ? $"[{{\"id\":1,\"u\":5,\"n\":9,\"b\":{value}}}]"
            : $"<rows><row><c n=\"id\">1</c><c n=\"u\">5</c><c n=\"n\">9</c><c n=\"b\">{value.Trim('"').Replace("\\n", "\n")}</c></row></rows>";

        foreach (var value in new[] { "\"0x1234\"", "\"!!!!\"", "\"AB==\"", "\"AQIDAQID=\"", "12345678" }.Where(v => encoding == "Json" || v[0] == '"'))
        {
            WriteTables("Insert/Update", Rows(value), $", \"ContentEncoding\": \"{encoding}\"");
            foreach (var whatIf in new[] { true, false })
            {
                var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

                Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE n = 1 AND b = {bytes}"), Is.EqualTo(1), $"{value}, whatIf {whatIf}");
                Assert.That(run.Log, Has.Some.Contains("row.tabledata").And.Contains("binary column 'b' that is not Base64, in row 1"), $"{value}, whatIf {whatIf}");
            }
        }

        WriteTables("Insert/Update", Rows("\"BQYH\\nCA==\""), $", \"ContentEncoding\": \"{encoding}\"");
        Deploy(deliverData: true, updateTables: false);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE n = 9 AND b = {bytes.Replace("01020304", "05060708")}"), Is.EqualTo(1), "a line break inside Base64 is not part of the value");
    }

    // The script of an earlier release names its binary columns only where it decodes them.
    [Test]
    public void AGeneratedScriptWithABinaryValueThatIsNotBase64_IsRefused([Values] bool isXml, [Values] bool ofAnEarlierRelease)
    {
        var rows = ("[{\"id\":1,\"u\":5,\"n\":9,\"b\":\"AQIDBA==\"}]", "<rows><row><c n=\"id\">1</c><c n=\"u\">5</c><c n=\"n\">9</c><c n=\"b\">AQIDBA==</c></row></rows>");

        var refused = DeployGeneratedScript(tokenized: false, isXml, rows, expectSuccess: false, text => text.Edited("AQIDBA==", "0x1234"),
            editScript: script => ofAnEarlierRelease ? script.EditedByPattern(@"/\*ss-content-keys:[^*]+\*/", "") : script);

        Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
        Assert.That(refused.Log, Has.Some.Contains("Populate row.sql has a value for the binary column 'b' that is not Base64"), string.Join("\n", refused.Log));
    }

    // The value was left out and the row stored without it, at exit 0. "w" is a computed column of the same type: it is not
    // delivered whatever its type, and its value stays ignored.
    protected void AValueForAColumnADeliveryCannotWrite_IsRefused(string type, string computed, string value)
    {
        DeployWithOneRow();
        Exec($"ALTER TABLE {Table("row")} ADD v {type}");
        Exec($"ALTER TABLE {Table("row")} ADD w {computed}");
        foreach (var whatIf in new[] { true, false })
        {
            WriteTables("Insert/Update", $"[{{\"id\":1,\"u\":5,\"n\":9}},{{\"id\":2,\"u\":6,\"n\":2,\"v\":{value}}}]");
            var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

            Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"), $"whatIf {whatIf}");
            Assert.That(run.Log, Has.Some.Contains("row.tabledata").And.Contains("column 'v'").And.Contains("in row 2"), string.Join("\n", run.Log));
        }

        WriteTables("Insert/Update", $"[{{\"id\":1,\"u\":5,\"n\":9,\"v\":null,\"w\":{value}}}]");
        Deploy(deliverData: true, updateTables: false);
        Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=5 n=9"));
    }

    [Test]
    public void AGeneratedScriptWhoseDataIsNotAListOfRows_IsRefused_AndTheTableKeepsItsRow([Values] bool ofAnEarlierRelease,
        [Values("{\"id\":1,\"u\":5,\"n\":9}", "null")] string data)
    {
        var refused = DeployGeneratedScript(tokenized: true, isXml: false, TwoRows, expectSuccess: false, _ => data, editScript: script =>
        {
            Assert.That(script, Does.Contain("/*ss-content-keys:"), "setup: this release's script has the comment");
            return ofAnEarlierRelease ? script.EditedByPattern(@"/\*ss-content-keys:[^*]+\*/", "") : script;
        });
        var preview = Deploy(whatIf: true, expectSuccess: false);

        var says = Does.Contain("Unable to quench").And.Contain(ofAnEarlierRelease ? "Populate row.sql holds" : Prefix + "row.tabledata holds");
        Assert.Multiple(() =>
        {
            Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
            Assert.That(refused.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", refused.Log));
            Assert.That(preview.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", preview.Log));
        });
    }

    // Before PostgreSQL 17 the delete is a statement of its own with a second copy of the data. Spoiled there, the rows were
    // updated before the server refused the copy, or all deleted.
    protected void AScriptOfAnEarlierReleaseWhoseSecondCopyIsNotAListOfRows_IsRefused_AndTheTableKeepsItsRow(string second)
    {
        const string row = "[{\"id\":1,\"n\":9,\"u\":5}]";
        static string Spoil(string copy)
        {
            var script = File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderRelease", "2026.12.0", "PostgreSQL-DataScript.sql"));
            Assert.That(Regex.Count(script, Regex.Escape(row)), Is.EqualTo(2), "setup: the script holds the data twice");
            var at = script.LastIndexOf(row, StringComparison.Ordinal);
            return script[..at] + copy + script[(at + row.Length)..];
        }

        var refused = DeployGeneratedScript(tokenized: false, isXml: false, (row, null), expectSuccess: false, _ => Spoil(second));
        var afterDeploy = RowsStored();
        var preview = Deploy(whatIf: true, expectSuccess: false);

        var says = Does.Contain("Unable to quench").And.Contain("Populate row.sql holds").And.Contain("No row was changed.");
        Assert.Multiple(() =>
        {
            Assert.That(afterDeploy, Is.EqualTo("1 row(s), row 1 is u=1 n=1"));
            Assert.That(refused.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", refused.Log));
            Assert.That(preview.Log.Where(l => l != null), Has.Some.Matches(says), string.Join("\n", preview.Log));
        });

        Exec($"DELETE FROM {Table("row")}");
        DeployGeneratedScript(tokenized: false, isXml: false, (row, null), expectSuccess: true, _ => Spoil(row));
        Assert.That(RowsStored(), Is.EqualTo("1 row(s), row 1 is u=5 n=9"), "the unspoiled script is deployed");
    }

    [Test]
    public void AGeneratedScriptWhoseRowsLeaveAKeyOutOrHoldOneMore_IsDeployed()
    {
        DeployGeneratedScript(tokenized: true, isXml: false, ("[{\"id\":1,\"n\":9,\"note\":\"x\"},{\"id\":2,\"u\":6,\"n\":2}]", null),
            expectSuccess: true, text => text);

        Assert.That(RowsStored(), Is.EqualTo("2 row(s), row 1 is u= n=9"));
    }

    // A server bug of MySQL 8.0.11 and 8.0.12 (not of 8.0.13, 8.0.16, 8.0.17 or 8.0.22): COUNT(*) OVER (PARTITION BY ...) over
    // rows that hold long text repeats some of them and loses as many at the end. 1,500 rows were updated as 1,494, at exit 0.
    [Test]
    public void DataOverManyRowsTheTableHolds_ChangesEveryOne([Values] bool generatedScript)
    {
        var ids = Enumerable.Range(1, 1500).ToList();
        var rows = "[" + string.Join(",", ids.Select(i => $"{{\"id\":{i},\"u\":{i},\"n\":{i + 1},\"s\":\"{i:x3}\"}}")) + "]";
        var held = string.Join(";\n", ids.Chunk(1000).Select(c => $"INSERT INTO {Table("row")} (id, u, n, s) VALUES " + string.Join(", ", c.Select(i => $"({i}, {i}, 0, 'old')"))));

        if (generatedScript)
            DeployGeneratedScript(tokenized: true, isXml: false, (rows, null), expectSuccess: true, text => text, existingRows: held);
        else
        {
            WritePackage("");
            WriteTables(null, null);
            Deploy();
            Exec(held);
            WriteTables("Insert/Update", rows);
            Deploy(deliverData: true);
        }

        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SELECT id, CONCAT(u, ' ', n, ' ', s) FROM {Table("row")}";
        var stored = new Dictionary<int, string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) stored[reader.GetInt32(0)] = reader.GetString(1);
        Assert.That(ids.Where(i => stored.GetValueOrDefault(i) != $"{i} {i + 1} {i:x3}"), Is.Empty, "the rows whose values are not the file's");
    }

    // MariaDB 10.6 on ends a recursive query after 1,000 steps without an error, and MySQL 8.0 with one. A deleting script that
    // numbered its rows one step at a time then deleted the rows it had not reached.
    protected void AScriptWrittenForMariaDb104_DeliversEveryRow(bool writtenByAnEarlierRelease)
    {
        const string now = MergeScriptHelper.RowSequenceMySql, before = MergeScriptHelper.OneStepRowSequenceMySql;
        var rows = "[" + string.Join(",", Enumerable.Range(1, 1100).Select(i => $"{{\"id\":{i},\"n\":{i}}}")) + "]";

        DeployGeneratedScript(tokenized: true, isXml: false, (rows, null), expectSuccess: true, text => text, writtenOnMySqlVersion: 1004, script =>
        {
            Assert.That(script, Does.Contain(now), "the row source under test");
            return writtenByAnEarlierRelease ? script.Edited(now, before) : script;
        });

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = n"), Is.EqualTo(1100));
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

    /// <summary>Fails when <paramref name="redeliver"/> writes to the row.</summary>
    protected abstract void AssertRedeliveryTouchesNothing(Action redeliver, string table, int id);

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

    // The child row comes first, so a delivery that wrote row by row would meet it before its parent.
    [TestCase("Insert")]
    [TestCase("Insert/Update")]
    public void RowsThatReferenceEachOther_ArriveTogether(string mergeType)
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "boss", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_rfd_self", "Columns": "boss", {{Related("row")}}, "RelatedColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "{{mergeType}}" } }
            """);
        WriteFile("", "row.tabledata", "[ { \"id\": 1, \"boss\": 3 }, { \"id\": 2, \"boss\": 1 }, { \"id\": 3, \"boss\": 2 } ]");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (id = 1 AND boss = 3) OR (id = 2 AND boss = 1) OR (id = 3 AND boss = 2)"), Is.EqualTo(3));
    }

    private void WriteCycle(string rowRows, string parentRows, string settings = "")
    {
        foreach (var (name, other, rows) in new[] { ("row", "parent", rowRows), ("parent", "row", parentRows) })
        {
            WriteFile("Tables", $"{name}.json", $$"""
                { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "ref", "DataType": "INT", "Nullable": true }, { "Name": "n", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ { "Name": "fk_rfd_{{name}}_ref", "Columns": "ref", {{Related(other)}}, "RelatedColumns": "id" } ],
                  "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "Insert"{{settings}} } }
                """);
            WriteFile("", $"{name}.tabledata", rows);
        }
    }

    [Test]
    public void AnInsertOnlyRow_KeepsItsReferenceToARowDeliveredWithIt() => AnInsertOnlyChildAndItsParentArrive();

    protected void AnInsertOnlyChildAndItsParentArrive()
    {
        WritePackage("");
        WriteTables("Insert", "[ { \"id\": 2, \"n\": 2, \"pid\": 1 } ]");
        WriteFile("Tables", "parent.json", $$"""
            { {{Identity("parent")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("parent")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "parent.tabledata", "MergeType": "Insert" } }
            """);
        WriteFile("", "parent.tabledata", "[ { \"id\": 1 } ]");

        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2 AND pid = 1"), Is.EqualTo(1));
    }

    // Row 1 of each table was there first: what it holds, a NULL reference included, is its owner's.
    [Test]
    public void AnInsertOnlyCycle_FillsTheRowsItAdds_AndLeavesTheOthersAlone()
    {
        WritePackage("");
        WriteCycle("[]", "[]");
        Deploy(deliverData: true);
        foreach (var name in new[] { "row", "parent" }) Exec($"INSERT INTO {Table(name)} (id, n) VALUES (1, 100)");
        const string rows = "[ { \"id\": 1, \"ref\": 2, \"n\": 1 }, { \"id\": 2, \"ref\": 3, \"n\": 2 }, { \"id\": 3, \"ref\": 1, \"n\": 3 }, { \"id\": 4, \"ref\": null, \"n\": 4 } ]";
        WriteCycle(rows, rows);

        for (var i = 1; i <= 2; i++)
        {
            Deploy(deliverData: true);

            foreach (var name in new[] { "row", "parent" })
            {
                Assert.That(Count($"SELECT COUNT(*) FROM {Table(name)}"), Is.EqualTo(4), $"{name}, deploy {i}");
                Assert.That(Count($"SELECT COUNT(*) FROM {Table(name)} WHERE id = 1 AND ref IS NULL AND n = 100"), Is.EqualTo(1), $"{name}: the row that was there, deploy {i}");
                Assert.That(Count($"SELECT COUNT(*) FROM {Table(name)} WHERE (id = 2 AND ref = 3) OR (id = 3 AND ref = 1) OR (id = 4 AND ref IS NULL)"), Is.EqualTo(3), $"{name}: the rows it added, deploy {i}");
            }
        }
    }

    // Left in the table with a NULL reference, the rows would be skipped by every later deploy.
    [Test]
    public void AnInsertOnlyCycle_WhoseReferenceIsRefused_StoresNothing()
    {
        WritePackage("");
        WriteCycle("[]", "[]");
        Deploy(deliverData: true);
        Exec($"INSERT INTO {Table("row")} (id, n) VALUES (1, 100)");
        WriteCycle("[ { \"id\": 1, \"ref\": 2 }, { \"id\": 2, \"ref\": 2 } ]", "[ { \"id\": 2, \"ref\": 2 }, { \"id\": 3, \"ref\": 77 } ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        var log = string.Join(" | ", run.Log);
        Assert.That(run.Failure, Is.Not.Null, log);
        Assert.That(log, Does.Contain("None of the rows this deploy added to"));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("parent")}"), Is.Zero, log);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(1), log);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 1 AND ref IS NULL AND n = 100"), Is.EqualTo(1), "the row that was there");

        WriteCycle("[ { \"id\": 2, \"ref\": 2 } ]", "[ { \"id\": 2, \"ref\": 2 }, { \"id\": 3, \"ref\": 1 } ]");
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("parent")} WHERE (id = 2 AND ref = 2) OR (id = 3 AND ref = 1)"), Is.EqualTo(2), "corrected, it arrives");
    }

    /// <summary>A trigger on the table that refuses to have a row deleted.</summary>
    protected virtual void CreateTriggerThatRefusesDeletes(string table) { }

    [Test]
    public void AnInsertOnlyCycle_WithItsTriggersOff_IsTakenBackWithThemOff()
    {
        if (!HasMergeDisableTriggers) Assert.Ignore("MySQL and MariaDB cannot disable a trigger.");
        WritePackage("");
        WriteCycle("[]", "[]");
        Deploy(deliverData: true);
        foreach (var name in new[] { "row", "parent" }) CreateTriggerThatRefusesDeletes(name);
        WriteCycle("[ { \"id\": 2, \"ref\": 2 } ]", "[ { \"id\": 2, \"ref\": 77 } ]", ", \"MergeDisableTriggers\": true");

        var run = Deploy(expectSuccess: false, deliverData: true);

        var log = string.Join(" | ", run.Log);
        Assert.That(log, Does.Contain("None of the rows this deploy added to"));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}") + Count($"SELECT COUNT(*) FROM {Table("parent")}"), Is.Zero, log);
        foreach (var name in new[] { "row", "parent" })
        {
            Exec($"INSERT INTO {Table(name)} (id) VALUES (5)");
            Assert.Catch<DbException>(() => Exec($"DELETE FROM {Table(name)} WHERE id = 5"), $"{name}: the trigger is back on");
        }
    }

    // A row of another table holds one of them, so none can go; the log says what they were left with.
    [Test]
    public void AnInsertOnlyCycle_WhoseReferenceIsRefused_SaysSoWhenItsRowsCannotBeTakenBack()
    {
        WritePackage("");
        WriteCycle("[]", "[]");
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "rid", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("kid")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_rfd_kid", "Columns": "rid", {{Related("row")}}, "RelatedColumns": "id" } ],
              "DataDelivery": { "ContentFile": "kid.tabledata", "MergeType": "Insert" } }
            """);
        WriteFile("", "kid.tabledata", "[]");
        Deploy(deliverData: true);
        WriteCycle("[ { \"id\": 2, \"ref\": 2 } ]", "[ { \"id\": 2, \"ref\": 77 } ]");
        WriteFile("", "kid.tabledata", "[ { \"id\": 1, \"rid\": 2 } ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        var log = string.Join(" | ", run.Log);
        Assert.That(run.Failure, Is.Not.Null, log);
        Assert.That(log, Does.Contain("could not be taken back").And.Contain("ref NULL where it was not filled"));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 2 AND ref = 2"), Is.EqualTo(1), "its reference was filled, and stays");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("parent")} WHERE id = 2 AND ref IS NULL"), Is.EqualTo(1), log);
    }

    [Test]
    public void ACompositeKeyWithABinaryPart_IsMatchedOnBoth()
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "b", "DataType": "{{BinaryType.Replace("(4)", "(16)")}}", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "n", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "b,k" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        const string one = "AAECAwQFBgcICQoLDA0ODw==", two = "AAECAwQFBgcICQoLDA0OEA==";
        WriteFile("", "row.tabledata", $"[ {{ \"b\": \"{one}\", \"k\": 1, \"n\": 1 }}, {{ \"b\": \"{one}\", \"k\": 2, \"n\": 2 }}, {{ \"b\": \"{two}\", \"k\": 1, \"n\": 3 }} ]");
        Deploy(deliverData: true);
        WriteFile("", "row.tabledata", $"[ {{ \"b\": \"{one}\", \"k\": 1, \"n\": 10 }}, {{ \"b\": \"{two}\", \"k\": 1, \"n\": 3 }}, {{ \"b\": \"{two}\", \"k\": 2, \"n\": 4 }} ]");
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(3), "one row left, one came");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE (k = 1 AND n IN (10, 3)) OR (k = 2 AND n = 4)"), Is.EqualTo(3));
    }

    // Cut to the column's length, the delivered key is the stored one: the row would be updated, or kept from the delete.
    [Test]
    public void AKeyLongerThanItsColumn_IsRefused_AndTheRowItStartsWithIsUntouched()
    {
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "c", "DataType": "VARCHAR(5)", "Nullable": false }, { "Name": "n", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "c" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("", "row.tabledata", "[ { \"c\": \"abcde\", \"n\": 1 } ]");
        Deploy(deliverData: true);
        WriteFile("", "row.tabledata", "[ { \"c\": \"abcdef\", \"n\": 2 } ]");

        var run = Deploy(expectSuccess: false, deliverData: true);

        Assert.That(run.Log.FirstOrDefault(l => l != null && l.Contains("Error delivering")), Does.Contain("abcdef"), string.Join(" | ", run.Log));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE c = 'abcde' AND n = 1"), Is.EqualTo(1));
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
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, deliverData: true));
            // The deploy tries the delivery again on a new connection where the driver gives it one, so each try is ended.
            var ended = 0;
            for (var sw = Stopwatch.StartNew(); !deploy.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(60); Thread.Sleep(100))
            {
                cmd.CommandText = WaitingSessionSql();
                var session = cmd.ExecuteScalar();
                if (session is null or DBNull) continue;
                ServerSession.End(end, Platform, Convert.ToInt64(session));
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

        var run = Deploy(expectSuccess: succeeds, deliverData: true);

        Assert.That(run.Log.Any(l => l != null && l.Contains("Error delivering")), Is.EqualTo(!succeeds));
        Assert.That(TriggerStates(), Is.EqualTo(before));
        Assert.That(before, Does.Contain("rfd_on").And.Contain("rfd_off"));
    }
}
