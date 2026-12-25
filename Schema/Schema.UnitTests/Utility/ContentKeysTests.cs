// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class ContentKeysTests
{
    private static readonly string[] Columns = ["Id", "Name", "Shape"];

    [Test]
    public void AJsonKeyInAnotherCase_TakesItsColumnsSpelling_AndTheValuesKeepTheirText()
    {
        const string data = "[ {\"id\": 1.50, \"NAME\" : \"name\\\"x\", \"shape.stsrid\":4326},\n {\"Id\":2,\"name\":{\"name\":[1,\"id\"]}} ]";

        Assert.That(ContentKeys.Align(data, false, Columns, "T1"),
            Is.EqualTo("[ {\"Id\": 1.50, \"Name\" : \"name\\\"x\", \"Shape.STSrid\":4326},\n {\"Id\":2,\"Name\":{\"name\":[1,\"id\"]}} ]"));
    }

    [Test]
    public void AnXmlKeyInAnotherCase_TakesItsColumnsSpelling_AndTheValuesKeepTheirText()
    {
        const string data = "<rows><row><c n=\"id\">1</c><c n=\"name\"> a &amp; name\n&#xD;</c></row></rows>";

        Assert.That(ContentKeys.Align(data, true, Columns, "T1"),
            Is.EqualTo("<rows><row><c n=\"Id\">1</c><c n=\"Name\"> a &amp; name\n&#xD;</c></row></rows>"));
    }

    [TestCase("[{\"Id\":1,\"Name\":\"a\"}]", false)]
    [TestCase("[{\"Id\":1,\"other\":\"a\"}]", false)]
    [TestCase("[]", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    [TestCase("[{\"id\":1", false)]
    [TestCase("<rows>\r\n  <row><c n=\"Id\">1</c></row>\r\n</rows>", true)]
    [TestCase("<rows><row>", true)]
    public void AFileWithNothingToAlign_IsReturnedAsItIs(string data, bool isXml) =>
        Assert.That(ContentKeys.Align(data, isXml, Columns, "T1"), Is.SameAs(data));

    [Test]
    public void AnEscapedKey_IsReadAsTheNameItSpells() =>
        Assert.That(ContentKeys.Align("[{\"n\\u0061me\":1}]", false, Columns, "T1"), Is.EqualTo("[{\"Name\":1}]"));

    [Test]
    public void AColumnNameHoldingQuotes_IsWrittenAsValidJson() =>
        Assert.That(ContentKeys.Align("[{\"a\\\"b\":1}]", false, ["A\"B"], "T1"), Is.EqualTo("[{\"A\\\"B\":1}]"));

    [TestCase("[{\"Id\":1},{\"Name\":\"a\",\"name\":\"b\"}]", false)]
    [TestCase("[{\"Id\":1},{\"NAME\":\"a\",\"name\":\"b\"}]", false)]
    [TestCase("<rows><row/><row><c n=\"Name\">a</c><c n=\"name\">b</c></row></rows>", true)]
    public void TwoKeysOfOneRowForOneColumn_AreRefusedByName(string data, bool isXml)
    {
        var refusal = Assert.Throws<DataException>(() => ContentKeys.Align(data, isXml, Columns, "dbo.T1"));

        Assert.That(refusal!.Message, Does.Contain("dbo.T1").And.Contain("row 2").And.Contain("'name'").And.Contain("column 'Name'"));
    }

    [Test]
    public void TwoSpellingsInDifferentRows_AreOneColumn() =>
        Assert.That(ContentKeys.Align("[{\"Name\":\"a\"},{\"name\":\"b\"}]", false, Columns, "T1"), Is.EqualTo("[{\"Name\":\"a\"},{\"Name\":\"b\"}]"));

    [Test]
    public void AKeyThatFitsTwoColumns_IsRefusedByName_AndAnExactOneIsNot()
    {
        string[] twins = ["Name", "NAME"];
        var refusal = Assert.Throws<DataException>(() => ContentKeys.Align("[{\"name\":\"a\"}]", false, twins, "T1"));

        Assert.That(refusal!.Message, Does.Contain("'name'").And.Contain("'Name'").And.Contain("'NAME'"));
        Assert.That(ContentKeys.Align("[{\"NAME\":\"a\"}]", false, twins, "T1"), Is.EqualTo("[{\"NAME\":\"a\"}]"));
        Assert.That(ContentKeys.Align("[{\"NAME\":\"a\",\"Name\":\"b\"}]", false, twins, "T1"), Is.EqualTo("[{\"NAME\":\"a\",\"Name\":\"b\"}]"));
    }
}
