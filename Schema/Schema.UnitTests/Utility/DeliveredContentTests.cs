// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Delivery;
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
}
