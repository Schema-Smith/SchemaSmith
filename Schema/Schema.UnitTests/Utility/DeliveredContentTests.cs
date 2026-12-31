// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Delivery;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class DeliveredContentTests
{
    // Each of these was stored as NULL or as other bytes by one engine or another.
    [TestCase("AQI", false)]
    [TestCase("0x1234", false)]
    [TestCase("!!!!", false)]
    [TestCase("AB==", false)]
    [TestCase("AQ=D", false)]
    [TestCase("AQIDAQID=", false)]
    [TestCase("====", false)]
    [TestCase("AQID\u00a0", false)]
    [TestCase("", true)]
    [TestCase("AQID", true)]
    [TestCase("AQ==", true)]
    [TestCase("AQID\nAQ ID\r\n\t", true)]
    [TestCase("0x123456", true)]
    public void ABinaryValue_HasToBeBase64(string value, bool accepted)
    {
        var types = DeliveredTypes.None();
        types.Binary.Add("b");
        var json = $"[{{\"id\":1,\"b\":null}},{{\"id\":2,\"B\":{Newtonsoft.Json.JsonConvert.ToString(value)}}}]";
        var xml = $"<rows><row><c n=\"id\">!</c></row><row><c n=\"B\">{value.Replace("\r", "&#xD;")}</c></row></rows>";

        foreach (var problem in new[] { DeliveredContent.ValueProblem(json, false, types), DeliveredContent.ValueProblem(xml, true, types) })
            Assert.That(problem, accepted ? Is.Null : Does.StartWith("has a value for the binary column 'B' that is not Base64, in row 2. "));
    }

    // SQL Server stored the number's text decoded as if it were Base64.
    [TestCase("1234")]
    [TestCase("true")]
    [TestCase("{\"a\":1}")]
    public void ABinaryValueThatIsNoText_IsNotBase64_AndTheOtherRowsAreCounted(string value)
    {
        var types = DeliveredTypes.None();
        types.Binary.UnionWith(["b", "c"]);

        Assert.That(DeliveredContent.ValueProblem($"[{{\"b\":{value},\"c\":\"!\"}},{{\"b\":\"AQID\"}},{{\"b\":{value}}},{{\"b\":\"!\"}}]", false, types),
            Does.StartWith("has a value for the binary column 'b' that is not Base64, in row 1 and in 2 more. "));
    }

    [Test]
    public void LineBreaksAreTakenOutOfBase64_AndNothingElseIsTouched() =>
        Assert.That(ContentKeys.WithoutBase64LineBreaks("\uFEFF[ {\"n\": 1.50, \"b\" : \"AQ\\r\\nID\", \"t\":\"a\\nb\"}, {\"B\":null}, {\"b\":\"AQID\"} ]", new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase) { "b" }),
            Is.EqualTo("\uFEFF[ {\"n\": 1.50, \"b\" : \"AQID\", \"t\":\"a\\nb\"}, {\"B\":null}, {\"b\":\"AQID\"} ]"));

    [TestCase("[{\"id\":1},{\"id\":2,\"V\":5}]", false, "in row 2.")]
    [TestCase("[{\"id\":1,\"v\":\"\"}]", false, "in row 1.")]
    [TestCase("\uFEFF[{\"id\":1,\"v\":null},{\"id\":2}]", false, null)]
    [TestCase("[{\"id\":1,\"w\":{\"v\":1}}]", false, null)]
    [TestCase("[{\"\\ud800\":1}]", false, null)]
    [TestCase("<rows><row><c n=\"id\">1</c><c n=\"v\">5</c></row></rows>", true, "in row 1.")]
    [TestCase("<rows><row><c n=\"id\">v</c></row></rows>", true, null)]
    public void AValueForAColumnADeliveryCannotWrite_IsNamedWithItsTypeAndRow(string content, bool isXml, string where)
    {
        var types = DeliveredTypes.None();
        types.Unwritable["v"] = "sql_variant";
        var problem = DeliveredContent.ValueProblem(content, isXml, types);

        Assert.That(problem, where == null ? Is.Null : Does.StartWith("has a value for column '").And.Contain("whose type sql_variant a delivery cannot write, " + where));
    }

    // A deleting delivery took each of these for a file without rows, or for one row of NULLs, and emptied the table.
    [TestCase("{\"Id\":1}", "holds one Json object")]
    [TestCase("null", "holds null")]
    [TestCase("5", "holds a single value")]
    [TestCase("\"[]\"", "holds a single value")]
    [TestCase("[{\"Id\":1},null]", "in row 2, a value that is not an object")]
    [TestCase("[[{\"Id\":1}]]", "in row 1, a value that is not an object")]
    [TestCase("[{\"Id\":1}] x", "holds text that is not valid Json")]
    [TestCase("[{\"Id\":1},]", "holds text that is not valid Json")]
    [TestCase("[{\"Id\":1}", "holds text that is not valid Json")]
    [TestCase("[{'Id':1}]", "holds text that is not valid Json")]
    [TestCase("", "is empty")]
    [TestCase(" \r\n", "is empty")]
    [TestCase("\uFEFF", "is empty")]
    [TestCase("<rows></rows>", "holds Xml, and its ContentEncoding is Json")]
    public void JsonThatIsNotAListOfRows_IsAProblem(string content, string says)
    {
        var problem = DeliveredContent.ShapeProblem(content, isXml: false);

        Assert.That(problem, Is.Not.Null, "nothing was refused");
        Assert.That(problem, Does.StartWith(says).Or.Contain(says));
        Assert.That(problem, Does.Contain("an array of objects, one for each row").And.Contain("written as []"));
    }

    [TestCase("<table><row/></table>", "has the root element <table>")]
    [TestCase("<Rows><row/></Rows>", "has the root element <Rows>")]
    [TestCase("<rows xmlns=\"urn:x\"><row/></rows>", "has a namespace")]
    [TestCase("<rows><row/><Row/></rows>", "has the element <Row> in <rows>")]
    [TestCase("<rows><rows><row/></rows></rows>", "has the element <rows> in <rows>")]
    [TestCase("<rows>text<row/></rows>", "has text outside a <row>")]
    [TestCase("<rows><row><Id>1</Id></row></rows>", "in row 1, something other than <c n=\"column\">")]
    [TestCase("<rows><row/><row><c>1</c></row></rows>", "in row 2, something other than <c n=\"column\">")]
    [TestCase("<rows><row>1</row></rows>", "in row 1, something other than <c n=\"column\">")]
    [TestCase("<rows><row><c n=\"a\"><b/></c></row></rows>", "in row 1, something other than <c n=\"column\">")]
    [TestCase("<rows><row>", "holds text that is not valid Xml")]
    [TestCase("", "is empty")]
    [TestCase("[]", "holds Json, and its ContentEncoding is Xml")]
    public void XmlThatIsNotAListOfRows_IsAProblem(string content, string says)
    {
        var problem = DeliveredContent.ShapeProblem(content, isXml: true);

        Assert.That(problem, Is.Not.Null, "nothing was refused");
        Assert.That(problem, Does.Contain(says));
        Assert.That(problem, Does.Contain("the root <rows>").And.Contain("written as <rows></rows>"));
    }

    [TestCase(false, "[]")]
    [TestCase(false, "[{}]")]
    [TestCase(false, "\uFEFF \r\n[{\"Id\":1,\"Name\":null,\"Doc\":[1,{\"a\":[]}]}]\r\n")]
    [TestCase(false, "[{\"Name\":\"\\ud800\"}]", TestName = "AnEscapedHalfOfASurrogatePair")]
    [TestCase(false, "[{\"Name\":\"\ud800\"}]", TestName = "ARawHalfOfASurrogatePair")]
    [TestCase(true, "<rows/>")]
    [TestCase(true, "<rows></rows>")]
    [TestCase(true, "<rows><row/></rows>")]
    [TestCase(true, "\uFEFF<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n<!-- made by hand -->\r\n<rows>\r\n  <row>\r\n    <c n=\"Id\">1</c>\r\n    <c n=\"Name\"/>\r\n    <!-- x -->\r\n    <c n=\"T\"><![CDATA[<a>]]></c>\r\n  </row>\r\n</rows>")]
    public void AListOfRows_IsNoProblem(bool isXml, string content) =>
        Assert.That(DeliveredContent.ShapeProblem(content, isXml), Is.Null);

    private static RowNeeds Needs(string notNull, string filled, string match)
    {
        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var needs = RowNeeds.None();
        needs.NotNull.UnionWith(Names(notNull));
        needs.Filled.UnionWith(Names(filled));
        return needs with { Exists = notNull.Length > 0, Match = Names(match) };
    }

    // The key was read as NULL. It matched no row, so a deleting delivery removed the rows the file was meant to keep.
    [TestCase("[{\"id\":1,\"w\":5},{\"w\":9}]", "id,w", "id", "id", "has no value for 'id' (missing or null), which its rows are matched by and which cannot be NULL, in row 2.")]
    [TestCase("[{\"w\":5},{\"id\":null,\"w\":9},{\"w\":1}]", "id", "", "id", "has no value for 'id' (missing or null), which its rows are matched by and which cannot be NULL, in row 1 and in 2 more.")]
    [TestCase("[{\"id\":1},{},{}]", "id", "id", "id", "has no column at all in row 2 and in 1 more, and the table has columns that cannot be NULL.")]
    [TestCase("[{\"code\":1},{}]", "w", "", "code", "has no column at all in row 2, and")]
    [TestCase("[{\"id\":1,\"code\":2},{\"id\":3}]", "id,code", "id", "ID,Code", "has no value for 'Code' (missing or null), which")]
    // A nullable match column can be missing, not one that cannot be NULL.
    [TestCase("[{\"id\":1},{\"w\":9}]", "w", "", "id", null)]
    [TestCase("[{\"id\":1,\"w\":null},{\"id\":2,\"w\":7}]", "id", "", "id", null)]
    [TestCase("[{\"id\":1},{\"id\":2,\"w\":7}]", "id,w", "", "id", null)]
    [TestCase("[]", "id", "", "id", null)]
    public void ARowWithoutItsKey_IsAProblem(string json, string notNull, string filled, string match, string says)
    {
        var xml = MergeScriptHelper.JsonPayloadToXml(json);
        foreach (var platform in new[] { Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb })
            foreach (var (content, isXml) in new[] { (json, false), (xml.Length == 0 ? "<rows/>" : xml, true) })
            {
                var problem = DeliveredContent.RowProblem(content, isXml, platform, Needs(notNull, filled, match));

                Assert.That(problem, says == null ? Is.Null : Does.StartWith(says).And.EndsWith("Restore the file from version control, or extract the table again."), $"{platform}, Xml {isXml}");
            }
    }

    // The merge of the MySQL family inserts such rows; the MERGE of the others compares the column, which its source does not have.
    [TestCase(Platform.SqlServer, true)]
    [TestCase(Platform.PostgreSQL, true)]
    [TestCase(Platform.MySQL, false)]
    [TestCase(Platform.MariaDb, false)]
    public void AKeyTheServerFills_ThatNoRowHas(Platform platform, bool refused)
    {
        foreach (var content in new[] { "[{\"w\":5},{\"w\":9}]", "[{\"id\":null,\"w\":5},{\"w\":9}]" })
            Assert.That(DeliveredContent.RowProblem(content, false, platform, Needs("id,w", "id", "id")), refused ? Does.StartWith("has no value for 'id'").And.Contain("in row 1 and in 1 more") : Is.Null, content);
        Assert.That(DeliveredContent.RowProblem("[{\"w\":5},{\"id\":1,\"w\":9}]", false, platform, Needs("id,w", "id", "id")), Does.Contain("in row 1."), "a row that lacks what another has");
    }

    // Only Xml, and SQL Server's Json, leave a NULL out of a row; elsewhere no table was ever written like this.
    [TestCase(Platform.SqlServer, false, false)]
    [TestCase(Platform.PostgreSQL, false, true)]
    [TestCase(Platform.MySQL, false, true)]
    [TestCase(Platform.MariaDb, false, true)]
    [TestCase(Platform.SqlServer, true, false)]
    [TestCase(Platform.PostgreSQL, true, false)]
    [TestCase(Platform.MySQL, true, false)]
    [TestCase(Platform.MariaDb, true, false)]
    public void RowsWithoutAColumn_ForATableOfNullableColumns_AreRefusedOrWarnedOf(Platform platform, bool isXml, bool refused)
    {
        var content = isXml ? "<rows><row/><row/></rows>" : "[{}, {}]";
        var problem = DeliveredContent.RowProblem(content, isXml, platform, RowNeeds.None());

        Assert.That(problem, refused ? Is.EqualTo("holds 2 row(s), and none of them has a column. Restore the file from version control, or extract the table again.") : Is.Null);
        if (refused) return;
        Assert.Multiple(() =>
        {
            Assert.That(WarningOn(platform, content, isXml, exists: true, holdsRows: true), Does.StartWith("has no column in any of its rows, so the delivery replaces the table's rows with rows of NULLs."));
            Assert.That(WarningOn(platform, content, isXml, exists: true, holdsRows: false), Is.Null, "an empty table loses nothing");
            Assert.That(WarningOn(platform, content, isXml, exists: false, holdsRows: false), Is.Null, "a preview of a table the run creates");
            Assert.That(WarningOn(platform, isXml ? "<rows><row/><row><c n=\"a\">1</c></row></rows>" : "[{},{\"a\":1}]", isXml, exists: true, holdsRows: true), Is.Null, "one row has a column");
        });
    }

    private static string WarningOn(Platform platform, string content, bool isXml, bool exists, bool holdsRows)
    {
        var command = Substitute.For<IDbCommand>();
        var columns = new DataTable();
        columns.Columns.Add("name");
        columns.Columns.Add("notnull", typeof(bool));
        columns.Columns.Add("filled", typeof(bool));
        if (exists) columns.Rows.Add("a", false, false);
        command.ExecuteReader().Returns(_ => columns.CreateDataReader());
        command.ExecuteScalar().Returns(holdsRows ? 1 : 0);
        return RowNeeds.OnServer(platform, command, "s", "t", () => []).EmptyRowsWarning(platform, command, "s", "t", content, isXml);
    }

    // The run can still make the column nullable.
    [TestCase("", true, TestName = "Preview_AKeyTheServerHasNotNull")]
    [TestCase("id", false, TestName = "Preview_AKeyThePackageMakesNullable")]
    public void APreview_AsksOnlyForWhatTheDeployWillAskFor(string declaredNullable, bool refused)
    {
        var columns = new[] { "id", "w" }.Select(n => (IDeliverableColumn)new Column(n, n == "w" || n == declaredNullable)).ToList();
        var needs = Needs("id", "", "id").ForPreview(Platform.MySQL, columns);

        Assert.That(DeliveredContent.RowProblem("[{\"id\":1},{\"w\":2}]", false, Platform.MySQL, needs), refused ? Does.Contain("no value for 'id'") : Is.Null);
    }

    // Rows as k,v,up, with _ for a space. Expected: those with a key of their own | of a shared key, told apart by v | alike in all but the reference.
    [TestCase("5,1,1 6,1,1", null, TestName = "BySharedKey_NoKeyTwice")]
    [TestCase("5,1,1 5,2,1 6,1,1", "6,1,1|5,1,1 5,2,1|", TestName = "BySharedKey_ToldApartByAnotherColumn")]
    [TestCase("5,1,1 5,1,2 5,2,3 6,1,1", "6,1,1|5,2,3|5,1,1 5,1,2", TestName = "BySharedKey_AlikeButForTheReference")]
    [TestCase("5,1,1 5,1,-", "||5,1,1 5,1,-", TestName = "BySharedKey_OneWithoutAReference")]
    [TestCase("5,1,1 5,1,1", "|5,1,1 5,1,1|", TestName = "BySharedKey_TheSameRowTwice")]
    [TestCase("5,1,1 5,1,1 5,1,2", "||5,1,1 5,1,1 5,1,2", TestName = "BySharedKey_TheSameRowTwice_AndOneThatDiffersInTheReference")]
    [TestCase("-,1,1 -,1,2", "||-,1,1 -,1,2", TestName = "BySharedKey_NullKeys")]
    [TestCase("a,1,1 A,2,2 \u00E1_,3,3 \uFF41,4,4", "|a,1,1 A,2,2 \u00E1_,3,3 \uFF41,4,4|", TestName = "BySharedKey_KeysThatACollationCallsEqual")]
    [TestCase("\u00DF,1,1 SS,2,2", "|\u00DF,1,1 SS,2,2|", TestName = "BySharedKey_SharpS")]
    [TestCase("5,1,1 5.0,2,2", "|5,1,1 5.0,2,2|", TestName = "BySharedKey_AKeyWrittenTwoWays")]
    [TestCase("5,1,1 5,1.0,2", "||5,1,1 5,1.0,2", TestName = "BySharedKey_AValueWrittenTwoWays")]
    public void TheRowsOfAKey_AreTakenApart_ByWhatTellsThemApart(string rows, string expected)
    {
        string[] names = ["k", "v", "up"];
        var values = rows.Split(' ').Select(r => names.Zip(r.Replace('_', ' ').Split(',')).Where(c => c.Second != "-").ToList()).ToList();
        var json = new JArray(values.Select(r => new JObject(r.Select(c => new JProperty(c.First, c.Second))))).ToString();
        var xml = new XElement("rows", values.Select(r => new XElement("row", r.Select(c => new XElement("c", new XAttribute("n", c.First), c.Second))))).ToString(SaveOptions.DisableFormatting);

        Assert.That(Described(DeliveredContent.BySharedKey(json, false, ["K"], ["UP"]), s => JArray.Parse(s).Select(r => names.Select(n => (string)r[n]))), Is.EqualTo(expected), "Json");
        Assert.That(Described(DeliveredContent.BySharedKey(xml, true, ["K"], ["UP"]), s => XElement.Parse(s, LoadOptions.PreserveWhitespace).Elements().Select(r => names.Select(n => r.Elements().SingleOrDefault(c => (string)c.Attribute("n") == n)?.Value))), Is.EqualTo(expected), "Xml");

        static string Described((string Own, string Shared, string Alike, string AllButAlike)? parts, Func<string, IEnumerable<IEnumerable<string>>> read) =>
            parts is not { } p ? null : string.Join("|", new[] { p.Own, p.Shared, p.Alike }.Select(s => s == null ? "" : string.Join(" ", read(s).Select(r => string.Join(",", r.Select(v => v?.Replace(' ', '_') ?? "-"))))));
    }

    private static IEnumerable<TestCaseData> HeldKeys()
    {
        static TestCaseData Case(string name, object held, long rows, string[] file, string warned) => new TestCaseData(held, rows, file, warned).SetName($"MoreRowsThanTheFile_{name}");
        yield return Case("AsMany", 5, 2, ["5", "5"], null);
        yield return Case("Fewer", 5, 2, ["5", "5", "5"], null);
        yield return Case("More", 5, 3, ["5", "5", "6"], "has 2 rows where k = 5, and the table has 3.");
        yield return Case("AKeyTheFileHasOnce", 5, 2, ["5"], "has 1 row where k = 5, and the table has 2.");
        yield return Case("AKeyTheFileDoesNotHave", 5, 2, ["6"], null);
        yield return Case("Null", DBNull.Value, 2, [null], "has 1 row where k is NULL, and the table has 2.");
        yield return Case("ANumberWithItsScale", 5.00m, 2, ["5"], "has 1 row where k = 5.00, and the table has 2.");
        yield return Case("TextInAnotherCase", "Ab ", 2, ["AB"], "has 1 row where k = Ab , and the table has 2.");
        yield return Case("TextWithAQuoteAndABackslash", "a\"\\b", 2, ["a\"\\b"], "has 1 row where k = a\"\\b, and the table has 2.");
        yield return Case("Date", new DateTime(2026, 1, 2), 2, ["2026-01-02"], "has 1 row where k = 2026-01-02, and the table has 2.");
        yield return Case("Time", new TimeSpan(1, 2, 3), 2, ["01:02:03"], "has 1 row where k = 01:02:03, and the table has 2.");
        yield return Case("Moment", new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.FromHours(1)), 2, ["2026-01-02T02:00:00Z"], "has 1 row where k = 2026-01-02 03:00:00+01:00, and the table has 2.");
        yield return Case("Bytes", new byte[] { 1, 2, 3 }, 2, ["AQID"], "has 1 row where k = AQID, and the table has 2.");
        yield return Case("Bit", true, 2, ["true", "0"], "has 1 row where k = True, and the table has 2.");
        yield return Case("Guid", Guid.Parse("5fd0b7ab-0f0e-4e0c-a2c4-0123456789ab"), 2, ["5FD0B7AB-0F0E-4E0C-A2C4-0123456789AB"], "has 1 row where k = 5fd0b7ab-0f0e-4e0c-a2c4-0123456789ab, and the table has 2.");
    }

    // A delete by key keeps every row of a key the file has.
    [TestCaseSource(nameof(HeldKeys))]
    public void MoreRowsInTheTable_ThanInTheFile_AreWarnedOf(object held, long rows, string[] file, string warned)
    {
        var json = new JArray(file.Select(k => new JObject(new JProperty("K", k)))).ToString();
        var xml = new XElement("rows", file.Select(k => new XElement("row", k == null ? null : new XElement("c", new XAttribute("n", "k"), k)))).ToString(SaveOptions.DisableFormatting);

        foreach (var warning in new[] { DeliveredContent.MoreRowsThanTheFile([json], false, ["k"], [([held], rows)]), DeliveredContent.MoreRowsThanTheFile([xml], true, ["k"], [([held], rows)]) })
            Assert.That(warning, warned == null ? Is.Null : Does.StartWith(warned + " The delivery deletes by the match columns, so it keeps them all."));
    }

    [Test]
    public void MoreRowsInTheTable_NamesOneKey_AndCountsTheOthers() =>
        Assert.That(DeliveredContent.MoreRowsThanTheFile(["[{\"a\":1,\"b\":\"x\"}]", "[{\"a\":2,\"b\":null},{\"a\":3}]"], false, ["a", "b"], [([1, "x"], 2), ([2, DBNull.Value], 3), ([3, DBNull.Value], 4), ([9, "x"], 5)]),
            Does.StartWith("has 1 row where a = 1 and b = x, and the table has 2, and more rows of 2 other keys too."));

    [Test]
    public void ARowThatIsTheOnlyOneOfAKeyOfSeveral_IsWrittenTwice()
    {
        const string json = "[{\"K\":5,\"v\":1.10},{\"K\":6,\"v\":2},{\"K\":7},{\"K\":7,\"v\":3}]";
        const string xml = "<rows><row><c n=\"k\">5</c></row><row><c n=\"k\">6</c></row></rows>";
        List<(object[], long)> held = [([5], 2), ([7], 3), ([9], 2)];

        var twice = DeliveredContent.WithRowsTwice(json, false, ["k"], held);

        Assert.Multiple(() =>
        {
            Assert.That(twice?.Content, Is.EqualTo("[{\"K\":5,\"v\":1.10},{\"K\":5,\"v\":1.10},{\"K\":6,\"v\":2},{\"K\":7},{\"K\":7,\"v\":3}]"));
            Assert.That(twice?.Warning, Does.StartWith("has 1 row where k = 5, and the table has 2, which differ from each other. "));
            Assert.That(twice?.Alone, Is.False, "7 is in the file twice");
            Assert.That(DeliveredContent.WithRowsTwice(xml, true, ["k"], held)?.Content, Is.EqualTo("<rows><row><c n=\"k\">5</c></row><row><c n=\"k\">5</c></row><row><c n=\"k\">6</c></row></rows>"));
            Assert.That(DeliveredContent.WithRowsTwice(json, false, ["k"], [([7], 3), ([9], 2)]), Is.Null);
            Assert.That(DeliveredContent.WithRowsTwice(json, false, ["k"], [([5], 2), ([6], 2)])?.Warning, Does.Contain(", and 1 other key has several such rows too."));
        });
    }

    private sealed record Column(string Name, bool Nullable) : IDeliverableColumn;
}
