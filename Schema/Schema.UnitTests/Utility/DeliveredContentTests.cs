// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class DeliveredContentTests
{
    [TestCase("[{\"id\":1},{\"id\":2,\"V\":5}]", false, "in row 2.")]
    [TestCase("[{\"id\":1,\"v\":\"\"}]", false, "in row 1.")]
    [TestCase("\uFEFF[{\"id\":1,\"v\":null},{\"id\":2}]", false, null)]
    [TestCase("[{\"id\":1,\"w\":{\"v\":1}}]", false, null)]
    [TestCase("[{\"\\ud800\":1}]", false, null)]
    [TestCase("<rows><row><c n=\"id\">1</c><c n=\"v\">5</c></row></rows>", true, "in row 1.")]
    [TestCase("<rows><row><c n=\"id\">v</c></row></rows>", true, null)]
    public void AValueForAColumnADeliveryCannotWrite_IsNamedWithItsTypeAndRow(string content, bool isXml, string where)
    {
        var problem = DeliveredContent.UnwritableProblem(content, isXml, new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase) { ["v"] = "sql_variant" });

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
