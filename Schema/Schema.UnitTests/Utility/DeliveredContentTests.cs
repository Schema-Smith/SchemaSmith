// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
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

    // The run can still change the table, or create it.
    [TestCase("id", "", "id", "[{\"id\":1},{\"w\":2}]", true, TestName = "Preview_AKeyTheServerHasNotNull")]
    [TestCase("id", "id", "id", "[{\"id\":1},{\"w\":2}]", false, TestName = "Preview_AKeyThePackageMakesNullable")]
    [TestCase("", "", "id", "[{\"id\":1},{\"w\":2}]", true, TestName = "Preview_ANewTable_AKeyOneRowLacks")]
    [TestCase("", "", "id", "[{\"w\":1},{\"w\":2}]", false, TestName = "Preview_ANewTable_AKeyTheServerMayFill")]
    [TestCase("", "", null, "[{\"id\":1},{\"w\":2}]", false, TestName = "Preview_ANewTable_WithoutNamedMatchColumns")]
    public void APreview_AsksOnlyForWhatTheDeployWillAskFor(string onServer, string declaredNullable, string match, string content, bool refused)
    {
        var columns = new[] { "id", "w" }.Select(n => (IDeliverableColumn)new Column(n, n == "w" || n == declaredNullable)).ToList();
        var needs = RowNeeds.ForPreview(Platform.MySQL, columns, match, Needs(onServer, "", onServer));

        Assert.That(DeliveredContent.RowProblem(content, false, Platform.MySQL, needs), refused ? Does.Contain("no value for 'id'") : Is.Null);
    }

    private sealed record Column(string Name, bool Nullable) : IDeliverableColumn;
}
