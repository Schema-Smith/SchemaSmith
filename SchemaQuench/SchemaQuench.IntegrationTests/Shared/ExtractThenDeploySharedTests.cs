// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// DataTongs extracts a table, the target's rows change, and SchemaQuench deploys what was extracted. Each cell is one content
/// encoding, one way to the target, one SelectColumns and one shape of data, in a table of its own, and is judged by the rows
/// the target holds afterwards. The ways are the table's DataDelivery entry in one pass (delivery) or in two, for a table that
/// references itself (twopass), and a script that reads the content file (file) or holds the rows (inline).
/// </summary>
[NonParallelizable]
public abstract class ExtractThenDeploySharedTests : ObjectScriptDeployFixture
{
    protected const string Prefix = "xtd_";
    private static readonly string[] Selections = ["all", "subset", "alias"];

    protected abstract string Quote(string name);
    protected abstract string Table(string name);
    protected virtual string SettingsSchema => "";
    protected virtual bool ScriptsReadJson => true;

    [SetUp]
    public void StartOver()
    {
        DropTables();
        WritePackage("""{ "FolderPath": "Populate", "QuenchSlot": "TableData" }""", "Populate", "Data");
        if (!HasDelivery()) Assert.Ignore("Automatic data delivery, and DataTongs scripts, need MySQL 8.0.");
    }

    [TearDown]
    public void DropTables()
    {
        foreach (var name in Selections.SelectMany(s => new[] { "blank", "leftout", "respelled" }.Select(shape => $"{s}_{shape}")).Concat(["one", "text"]))
            Exec($"DROP TABLE IF EXISTS {Table(Prefix + name)}");
    }

    private bool HasDelivery() => Platform != Platform.MySQL || Scalar("SELECT VERSION()")?.ToString()?.StartsWith("5.", StringComparison.Ordinal) != true;

    [Test]
    public void TheTargetHoldsWhatWasExtracted_AndKeepsWhatWasNot([Values("Json", "Xml")] string encoding, [Values("delivery", "twopass", "file", "inline")] string path)
    {
        // v is NULL in every extracted row, or it is left out of the extraction and has a default.
        var cells = Selections.SelectMany(s => new[]
        {
            (Name: $"{s}_blank", Select: Select(s, true, path), Source: "NULL", Expected: "1,5,NULL|2,6,NULL"),
            (Name: $"{s}_leftout", Select: Select(s, false, path), Source: "100", Expected: s == "all" ? "1,5,100|2,6,100" : "1,5,3|2,6,7")
        }).ToList();
        foreach (var cell in cells) CreateTable(cell.Name, "INT DEFAULT 7", cell.Source, path);
        if (RefusedByDataTongs(encoding, path, cells.Select(c => (c.Name, c.Select)))) return;
        foreach (var cell in cells) ChangeTheTarget(cell.Name);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            foreach (var cell in cells)
                Assert.That(Rows(cell.Name), Is.EqualTo(cell.Expected), $"{encoding}, {path}, {cell.Name}. {Errors(run)}");
        });
    }

    // Data delivery fits the key to its column. A script reads each key exactly, so SchemaQuench stops it before a row changes.
    [Test]
    public void AKeyRespelledInTheData_NeverSetsItsColumnToNull([Values("Json", "Xml")] string encoding,
        [Values("delivery", "twopass", "file", "inline")] string path, [Values("all", "subset", "alias")] string selection)
    {
        var name = $"{selection}_respelled";
        CreateTable(name, "INT DEFAULT 7", "100", path);
        if (RefusedByDataTongs(encoding, path, [(name, Select(selection, true, path))])) return;
        ChangeTheTarget(name);
        var file = Directory.GetFiles(Path.Join(TemplateDir, path == "inline" ? "Populate" : "Data")).Single();
        var written = File.ReadAllText(file);
        // A script for MySQL or MariaDB holds its rows as Json, whatever the encoding.
        var respelled = written.Replace("\"n\":", "\"N\":").Replace("<c n=\"n\">", "<c n=\"N\">");
        Assert.That(respelled, Is.Not.EqualTo(written), "setup: the key was not found in " + written);
        File.WriteAllText(file, respelled);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(name), Is.EqualTo(IsDelivery(path) ? "1,5,100|2,6,100" : "1,0,3"), Errors(run));
            Assert.That(Errors(run), IsDelivery(path) ? Is.Empty : Does.Contain("'N'").And.Contain("'n'"));
        });
    }

    // Neither can be delivered: without the key no row can be matched, and a new row has no value for the required column.
    [Test]
    public void AColumnTheDeliveryCannotDoWithout_StopsItAndChangesNoRow([Values("Json", "Xml")] string encoding,
        [Values("delivery", "twopass", "file", "inline")] string path, [Values("key", "required")] string leftOut)
    {
        CreateTable("one", leftOut == "required" ? "INT NOT NULL" : "INT DEFAULT 7", "100", path);
        if (RefusedByDataTongs(encoding, path, [("one", (leftOut == "key" ? "n, v" : "id, n") + (path == "twopass" ? ", p" : ""))])) return;
        ChangeTheTarget("one");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo("1,0,3"), Errors(run));
            Assert.That(Errors(run), Is.Not.Empty, "the deploy must say that it stopped");
        });
    }

    // The scripts after it run in the same session.
    [Test]
    public void AScriptThatStops_LeavesTheSessionAsItFoundIt([Values("file", "inline")] string path)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("Only a script for MySQL or MariaDB sets the session's time zone.");
        CreateTable("one", "INT NOT NULL", "100", path);
        Assert.That(Extract("Json", path, [("one", "id, n")]), Is.Null);
        ChangeTheTarget("one");
        CreateTable("text", "VARCHAR(80)", "'x'", path);
        WriteFile("Populate", "Zone.sql", $"UPDATE {Table(Prefix + "text")} SET v = CONCAT(@@SESSION.time_zone = @@GLOBAL.time_zone)");

        Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.That(Rows("text"), Is.EqualTo("1,5,1|2,6,1"));
    }

    // An empty string is a value and NULL is not one, and a value is not what an Xml parser makes of its spaces and line ends.
    [Test]
    public void TextArrivesAsItWasStored([Values("Json", "Xml")] string encoding, [Values("delivery", "twopass", "file", "inline")] string path)
    {
        CreateTable("text", "VARCHAR(20)", "'ab'", path);
        Exec($"UPDATE {Table(Prefix + "text")} SET v = '' WHERE id = 2");
        string[] stored = ["   ", "a\r\nb", " a ", "a\rb", "a\nb", "a\tb", "\r\n"];
        for (var i = 0; i < stored.Length; i++) Exec($"INSERT INTO {Table(Prefix + "text")} (id, n, v) VALUES ({i + 3}, 0, '{stored[i]}')");
        var before = Rows("text");
        if (RefusedByDataTongs(encoding, path, [("text", null)])) return;
        Exec($"DELETE FROM {Table(Prefix + "text")} WHERE id > 5");
        Exec($"UPDATE {Table(Prefix + "text")} SET v = 'old' WHERE id <= 5");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.That(Rows("text"), Is.EqualTo(before), $"{encoding}, {path}. {Errors(run)}");
    }

    // A script's tokens are replaced when it runs. The rows it holds are data, whatever they look like.
    [Test]
    public void TextThatLooksLikeAToken_IsStoredAsItIs([Values("Json", "Xml")] string encoding, [Values("delivery", "twopass", "file", "inline")] string path)
    {
        CreateTable("text", "VARCHAR(80)", "'{{ProductName}}'", path);
        Exec($"UPDATE {Table(Prefix + "text")} SET v = '{{{{{{ProductName}}}}}} {{' WHERE id = 2");
        Assert.That(Rows("text"), Is.EqualTo("1,5,{{ProductName}}|2,6,{{{ProductName}}} {"), "setup");
        if (RefusedByDataTongs(encoding, path, [("text", null)])) return;
        Exec($"UPDATE {Table(Prefix + "text")} SET v = 'old'");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.That(Rows("text"), Is.EqualTo("1,5,{{ProductName}}|2,6,{{{ProductName}}} {"), $"{encoding}, {path}. {Errors(run)}");
    }

    // The server's = calls these the same text. They are not what was extracted.
    [Test]
    public void AChangeOfCaseOrOfATrailingSpace_IsDelivered([Values("Json", "Xml")] string encoding, [Values("delivery", "twopass", "file", "inline")] string path)
    {
        CreateTable("text", "VARCHAR(20)", "'Smith'", path);
        Exec($"UPDATE {Table(Prefix + "text")} SET v = 'ab ' WHERE id = 2");
        if (RefusedByDataTongs(encoding, path, [("text", null)])) return;
        Exec($"UPDATE {Table(Prefix + "text")} SET v = CASE id WHEN 1 THEN 'smith' ELSE 'ab' END");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.That(Rows("text"), Is.EqualTo("1,5,Smith|2,6,ab "), $"{encoding}, {path}. {Errors(run)}");
    }

    [Test]
    public void ASelectColumnsEntryTheTableDoesNotHave_StopsTheExtraction([Values("Json", "Xml")] string encoding)
    {
        CreateTable("one", "INT", "100", "delivery");

        var refusal = Extract(encoding, "delivery", [("one", "id, n, vv")]);

        Assert.That(refusal, Does.Contain("vv").And.Contain(Prefix + "one"));
        Assert.That(Directory.GetFiles(Path.Join(TemplateDir, "Data")), Is.Empty);
    }

    [TestCase("idd")]
    [TestCase("id,nn")]
    public void AMatchColumnTheTableDoesNotHave_StopsTheDelivery(string matchColumns)
    {
        CreateTable("one", "INT", "100", "delivery");
        Deliver("one", "Insert/Update/Delete", """[{"id":1,"n":9,"v":9}]""", matchColumns);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo("1,5,100|2,6,100"));
            Assert.That(Errors(run), Does.Contain(matchColumns.Split(',')[^1]).And.Contain(Prefix + "one"));
        });
    }

    // A file that holds nothing says nothing about the rows. An empty list of rows says there are none.
    [Test]
    public void ABlankContentFile_StopsTheDelivery_AndAnEmptyListDeletesTheRows([Values("Json", "Xml")] string encoding, [Values("", "  \n", "empty list")] string content)
    {
        CreateTable("one", "INT", "100", "delivery");
        var emptyList = content == "empty list";
        Deliver("one", "Insert/Update/Delete", !emptyList ? content : encoding == "Xml" ? "<rows></rows>" : "[]", encoding: encoding);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo(emptyList ? "" : "1,5,100|2,6,100"));
            Assert.That(Errors(run), emptyList ? Is.Empty : Does.Contain(Prefix + "one"));
        });
    }

    [Test]
    public void ATableEmptiedSinceTheLastExtraction_IsNotFilledByItsOldScript([Values("Json", "Xml")] string encoding, [Values("file", "inline")] string path)
    {
        CreateTable("one", "INT", "100", path);
        if (RefusedByDataTongs(encoding, path, [("one", null)])) return;
        Exec($"DELETE FROM {Table(Prefix + "one")}");
        Assert.That(Extract(encoding, path, [("one", null)]), Is.Null);
        Assert.That(_extractionWarnings, path == "inline" ? Has.One.Contains(Prefix + "one").And.One.Contains("has no rows any more") : Is.Empty);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.Empty);
            Assert.That(Errors(run), Is.Empty);
        });
    }

    // Content written by hand has no list of its columns beside it: what a row holds is all there is to go by.
    [Test]
    public void HandWrittenRows_SetTheNullsTheyHold_AndLeaveTheRestAlone([Values("delivery", "twopass")] string path, [Values("Insert", "Insert/Update")] string mergeType)
    {
        CreateTable("one", "INT DEFAULT 7", "100", path);
        CreateTable("text", "INT DEFAULT 7", "100", path);
        Deliver("one", mergeType, """[{"id":1,"n":9,"v":null},{"id":3,"n":1,"v":null}]""");
        Deliver("text", mergeType, """[{"id":1,"n":9},{"id":3,"n":1}]""");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        var updates = mergeType == "Insert/Update";
        Assert.Multiple(() =>
        {
            Assert.That(Errors(run), Is.Empty);
            Assert.That(Rows("one"), Is.EqualTo(updates ? "1,9,NULL|2,6,100|3,1,NULL" : "1,5,100|2,6,100|3,1,NULL"));
            Assert.That(Rows("text"), Is.EqualTo(updates ? "1,9,100|2,6,100|3,1,7" : "1,5,100|2,6,100|3,1,7"));
        });
    }

    // An AUTO_INCREMENT key can be left to the server on MySQL and MariaDB. Then a row that is there as delivered is no new row.
    [TestCase("delivery", "Insert")]
    [TestCase("delivery", "Insert/Update")]
    [TestCase("twopass", "Insert/Update")]
    public void RowsWithoutTheirKey_AreAddedOnce(string path, string mergeType)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("SQL Server and PostgreSQL refuse rows without their match column.");
        CreateTable("one", "INT NULL", "100", path);
        Exec($"SET foreign_key_checks = 0; ALTER TABLE {Table(Prefix + "one")} MODIFY id INT NOT NULL AUTO_INCREMENT; SET foreign_key_checks = 1");
        Deliver("one", mergeType, """[{"n":5,"v":100},{"n":8,"v":null}]""");

        for (var i = 1; i <= 2; i++)
        {
            var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);
            Assert.That(Rows("one"), Is.EqualTo("1,5,100|2,6,100|3,8,NULL"), $"deploy {i}. {Errors(run)}");
        }
    }

    // Which of the two the row should hold is not in the data, and any pick of the server's loses the other.
    [Test]
    public void TwoRowsThatWouldChangeTheSameRow_StopTheDelivery([Values("delivery", "twopass")] string path, [Values("Json", "Xml")] string encoding,
        [Values("neither", "the first", "the second")] string isInTheTable)
    {
        CreateTable("one", "INT", "100", path);
        const string held = """{"id":1,"n":5,"v":100,"p":2}""";
        var rows = $"[{(isInTheTable == "the first" ? held : """{"id":1,"n":8,"v":1,"p":2}""")},{(isInTheTable == "the second" ? held : """{"id":1,"n":9,"v":2,"p":2}""")}]";
        Deliver("one", "Insert/Update", encoding == "Xml" ? MergeScriptHelper.JsonPayloadToXml(rows) : rows, encoding: encoding);

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo("1,5,100|2,6,100"));
            Assert.That(Errors(run), Does.Contain(Prefix + "one"));
        });
    }

    // Without strict mode an error in an UPDATE can be a warning, which left the row as it was and said nothing.
    [Test]
    public void TwoRowsThatWouldChangeTheSameRow_StopTheDeployWithoutStrictModeToo([Values("delivery", "inline")] string path)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("Only MySQL and MariaDB have a mode in which an error is a warning.");
        CreateTable("one", "INT", "100", path);
        Assert.That(Extract("Json", path, [("one", null)]), Is.Null);
        ChangeTheTarget("one");
        var file = Directory.GetFiles(Path.Join(TemplateDir, path == "inline" ? "Populate" : "Data")).Single();
        var written = File.ReadAllText(file);
        var doubled = Regex.Replace(written, "(\"id\": ?\"?)2", "${1}1");
        Assert.That(doubled, Is.Not.EqualTo(written), "setup: the second row was not found in " + written);
        File.WriteAllText(file, doubled);
        WriteFile("Populate", "A mode.sql", "SET SESSION sql_mode = ''");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo("1,0,3"));
            Assert.That(Errors(run), Does.Contain(Prefix + "one"), string.Join(" | ", run.Log));
        });
    }

    // MariaDB before 10.6 reads the rows in parts, and the two are not in one part.
    [TestCase("Insert/Update")]
    [TestCase("Insert/Update/Delete")]
    public void TwoRowsFarApartThatWouldChangeTheSameRow_StopTheDelivery(string mergeType)
    {
        CreateTable("one", "INT", "100", "delivery");
        var between = string.Concat(Enumerable.Range(10, 150).Select(i => $$"""{"id":{{i}},"n":{{i}},"v":0,"p":0},"""));
        Deliver("one", mergeType, $$"""[{"id":1,"n":8,"v":1,"p":2},{{between}}{"id":1,"n":9,"v":2,"p":2}]""");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Rows("one"), Is.EqualTo("1,5,100|2,6,100"));
            Assert.That(Errors(run), Does.Contain(Prefix + "one"));
        });
    }

    // Two keys the column's collation keeps apart are two rows, though they are in different parts and one row changes.
    [Test]
    public void ManyRowsWhoseKeysDifferInCaseOnly_AreDelivered_AndAChangedOneIsUpdated()
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("The keys' collation is set as MySQL and MariaDB spell it.");
        CreateTable("text", "VARCHAR(20)", "''", "delivery");
        Exec($"ALTER TABLE {Table(Prefix + "text")} MODIFY v VARCHAR(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL");
        static string RowsWith(int changed) => "[" + string.Join(",", Enumerable.Range(1, 160).Select(i =>
            $$"""{"id":{{i + 1000}},"n":{{(i == 1 ? changed : i)}},"v":"{{(i > 80 ? "A" + (i - 80) : "a" + i)}}","p":0}""")) + "]";

        foreach (var changed in new[] { 1, 7, 7 })
        {
            Deliver("text", "Insert/Update/Delete", RowsWith(changed), "v");
            Deploy(deliverData: true, updateTables: false);
            Assert.That(Rows("text").Split('|'), Has.Length.EqualTo(160).And.Contains($"1001,{changed},a1").And.Contains("1081,81,A1"));
        }
    }

    // The server computes such a key, so the data does not hold it, and the rows are matched by the unique index it does hold.
    [TestCase("Insert")]
    [TestCase("Insert/Update")]
    public void AGeneratedKeyColumn_DoesNotStopTheDelivery(string mergeType)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("Measured on MySQL and MariaDB, whose delivery falls back to another key.");
        CreateTable("one", "INT", "100", "delivery");
        Exec($"ALTER TABLE {Table(Prefix + "one")} DROP PRIMARY KEY, ADD UNIQUE KEY by_id (id), ADD COLUMN g INT GENERATED ALWAYS AS (id + 1) STORED, ADD UNIQUE KEY by_g (g)");
        Deliver("one", mergeType, """[{"id":1,"n":8,"v":1},{"id":3,"n":9,"v":2}]""", "g");

        for (var i = 1; i <= 2; i++)
        {
            var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);
            Assert.That(Rows("one"), Is.EqualTo(mergeType == "Insert" ? "1,5,100|2,6,100|3,9,2" : "1,8,1|2,6,100|3,9,2"), $"deploy {i}. {Errors(run)}");
        }
    }

    // The first of two passes writes a reference as NULL. In a match column that NULL matched no row, so each deploy added one.
    [TestCase("p,n", "Insert/Update")]
    [TestCase("*p,n", "Insert/Update")]
    [TestCase("p,n", "Insert")]
    [TestCase("p,n", "Insert/Update/Delete")]
    public void AReferenceTheRowsAreMatchedBy_IsNeverWrittenAsNull(string matchColumns, string mergeType)
    {
        CreateTable("text", "INT NULL", "0", "delivery");
        CreateTable("one", "INT NULL", "0", "twopass", references: "text");
        Exec($"DELETE FROM {Table(Prefix + "one")}");
        Deliver("text", "Insert/Update", """[{"id":1,"n":5,"v":0},{"id":9,"n":9,"v":9}]""");
        Deliver("one", mergeType, """[{"id":1,"n":1,"v":1,"p":9},{"id":2,"n":2,"v":2,"p":1}]""", matchColumns);

        for (var i = 1; i <= 2; i++)
        {
            var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(Errors(run), Is.Empty, $"deploy {i}");
                Assert.That(Rows("one", "p"), Is.EqualTo("9,1,1|1,2,2"), $"deploy {i}");
            });
        }
    }

    // The same where the data leaves the key to the server, and the rows are matched by a unique index that holds the reference.
    [TestCase("text")]
    [TestCase("one")]
    public void AReferenceInTheIndexTheRowsAreMatchedByInstead_IsNeverWrittenAsNull(string references)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("SQL Server and PostgreSQL refuse rows without their match column.");
        CreateTable("text", "INT NULL", "0", "delivery");
        CreateTable("one", "INT NULL", "0", "twopass", references: references);
        Exec($"SET foreign_key_checks = 0; ALTER TABLE {Table(Prefix + "one")} MODIFY id INT NOT NULL AUTO_INCREMENT, ADD UNIQUE KEY by_p_n (p, n); SET foreign_key_checks = 1");
        Deliver("text", "Insert/Update", """[{"id":1,"n":5,"v":0},{"id":2,"n":9,"v":9}]""");
        Deliver("one", "Insert/Update", """[{"n":7,"v":1,"p":2},{"n":8,"v":2,"p":1}]""");

        for (var i = 1; i <= 2; i++)
        {
            var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(Errors(run), Is.Empty, $"deploy {i}");
                Assert.That(Rows("one"), Is.EqualTo("1,5,0|2,6,0|3,7,1|4,8,2"), $"deploy {i}");
            });
        }
    }

    protected void Deliver(string name, string mergeType, string content, string matchColumns = "id", string encoding = "Json")
    {
        WriteFile("Data", name + ".tabledata", content);
        var file = Path.Join(TemplateDir, "Tables", name + ".json");
        var table = JObject.Parse(File.ReadAllText(file));
        table["DataDelivery"] = new JObject { ["ContentFile"] = $"Data/{name}.tabledata", ["MergeType"] = mergeType, ["MatchColumns"] = matchColumns, ["ContentEncoding"] = encoding };
        File.WriteAllText(file, table.ToString());
    }

    private static bool IsDelivery(string path) => path is "delivery" or "twopass";

    private string Select(string selection, bool withV, string path) => selection switch
    {
        "all" => null,
        "subset" => "id, n",
        _ => $"id, n AS {Quote("N")}"
    } is { } list ? list + (withV ? ", v" : "") + (path == "twopass" ? ", p" : "") : null;

    protected void CreateTable(string name, string typeOfV, string v, string path, string references = null)
    {
        Exec($"CREATE TABLE {Table(Prefix + name)} (id INT NOT NULL PRIMARY KEY, n INT NULL, v {typeOfV}, p INT NULL)");
        Exec($"INSERT INTO {Table(Prefix + name)} (id, n, v, p) VALUES (1, 5, {v}, 2), (2, 6, {v}, 1)");
        var definition = new JObject
        {
            ["Name"] = Prefix + name,
            ["Columns"] = new JArray(new[] { "id", "n", "v", "p" }.Select(c => new JObject { ["Name"] = c, ["DataType"] = c == "v" ? typeOfV.Split(' ')[0] : "INT", ["Nullable"] = c != "id" && !(c == "v" && typeOfV.Contains("NOT NULL")) })),
            ["ForeignKeys"] = path != "twopass" ? new JArray() : new JArray(new JObject
            {
                ["Name"] = "fk_" + name, ["Columns"] = "p", ["RelatedTable"] = Prefix + (references ?? name), ["RelatedColumns"] = "id"
            })
        };
        // MySQL and MariaDB have no schemas, and refuse a package that names one.
        if (SettingsSchema.Length > 0)
        {
            definition["Schema"] = SettingsSchema;
            foreach (var key in definition["ForeignKeys"]) key["RelatedTableSchema"] = SettingsSchema;
        }
        WriteFile("Tables", name + ".json", definition.ToString());
    }

    private void ChangeTheTarget(string name)
    {
        Exec($"DELETE FROM {Table(Prefix + name)} WHERE id = 2");
        Exec($"UPDATE {Table(Prefix + name)} SET n = 0, v = 3 WHERE id = 1");
    }

    // MySQL and MariaDB have no way to read an Xml file in a script, so DataTongs writes none and says so.
    protected bool RefusedByDataTongs(string encoding, string path, IEnumerable<(string Name, string Select)> tables)
    {
        if (encoding == "Json" && !IsDelivery(path) && !ScriptsReadJson) Assert.Ignore("A script reads Json with OPENJSON, which needs compatibility level 130. Data delivery converts it.");
        var refusal = Extract(encoding, path, tables.ToList());
        var expected = encoding == "Xml" && path == "file" && Platform.GetBasePlatform() == Platform.MySQL;
        Assert.That(refusal, expected ? Does.Contain("DeliveryEncoding is Xml") : Is.Null);
        return expected;
    }

    private readonly List<string> _extractionWarnings = [];

    private string Extract(string encoding, string path, List<(string Name, string Select)> tables)
    {
        _extractionWarnings.Clear();
        lock (FactoryContainer.SharedLockObject)
        {
            var savedConfig = FactoryContainer.Resolve<IConfigurationRoot>();
            try
            {
                var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
                var values = new Dictionary<string, string>
                {
                    ["Source:Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                    ["Source:Port"] = config[$"{ConfigPrefix}:Port"],
                    ["Source:User"] = config[$"{ConfigPrefix}:User"],
                    ["Source:Password"] = config[$"{ConfigPrefix}:Password"],
                    ["Source:Database"] = MainDb,
                    ["ContentPath"] = Path.Join(TemplateDir, "Data"),
                    ["ScriptPath"] = Path.Join(TemplateDir, "Populate"),
                    ["ShouldCast:OutputContentFiles"] = "true",
                    ["ShouldCast:OutputScripts"] = IsDelivery(path) ? "false" : "true",
                    ["ShouldCast:ConfigureDataDelivery"] = IsDelivery(path) ? "true" : "false",
                    ["ShouldCast:TokenizeScripts"] = path == "file" ? "true" : "false",
                    ["ShouldCast:MergeUpdate"] = "true",
                    ["ShouldCast:DeliveryEncoding"] = encoding
                };
                foreach (var prop in ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
                    values[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
                for (var i = 0; i < tables.Count; i++)
                {
                    values[$"Tables:{i}:Name"] = (SettingsSchema.Length == 0 ? "" : SettingsSchema + ".") + Prefix + tables[i].Name;
                    if (tables[i].Select != null) values[$"Tables:{i}:SelectColumns"] = tables[i].Select;
                }
                FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
                FactoryContainer.Unregister<IMergeScriptHelper>();
                var errors = new List<string>();
                var errorLog = Substitute.For<log4net.ILog>();
                errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)}"));
                errorLog.When(l => l.Error(Arg.Any<object>(), Arg.Any<Exception>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)} {ci.ArgAt<Exception>(1)?.Message}"));
                LogFactory.Register("ErrorLog", errorLog);
                var progressLog = Substitute.For<log4net.ILog>();
                progressLog.When(l => l.Warn(Arg.Any<object>())).Do(ci => _extractionWarnings.Add($"{ci.ArgAt<object>(0)}"));
                LogFactory.Register("ProgressLog", progressLog);
                try
                {
                    new global::DataTongs.DataTongs(Platform).CastData();
                }
                catch (RunFailedException e)
                {
                    return e.Message;
                }
                return errors.Count == 0 ? null : string.Join(" | ", errors);
            }
            finally
            {
                LogFactory.Clear();
                FactoryContainer.Register<IConfigurationRoot>(savedConfig);
            }
        }
    }

    private string Rows(string name, string first = "id")
    {
        using var command = Connection.CreateCommand();
        command.CommandText = $"SELECT {first}, n, v FROM {Table(Prefix + name)} ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(string.Join(",", Enumerable.Range(0, 3).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i).ToString()!.Replace("\r", "<CR>").Replace("\n", "<LF>"))));
        return string.Join("|", rows);
    }

    protected static string Errors(DeployResult run) => string.Join(" | ", run.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal)));
}
