// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Tool = DataTongs.DataTongs;

namespace DataTongs.UnitTests;

// #843: SQL Server 2008 R2 to 2014 has no conversion that writes 17 digits, so the float's bytes are read and written here.
[TestFixture]
public class SqlServerFloatBytesTests
{
    // The text style 3 gives on SQL Server 2016 and later, so a package is the same whichever version it came from.
    [TestCase(0.1 + 0.2, "3.0000000000000004e-001")]
    [TestCase(0.3, "2.9999999999999999e-001")]
    [TestCase(-1.7976931348623157E+308, "-1.7976931348623157e+308")]
    [TestCase(5E-324, "4.9406564584124654e-324")]
    [TestCase(0.0, "0.0000000000000000e+000")]
    [TestCase((double)3.4028235E+38f, "3.4028234663852886e+038")]
    public void AFloatReadAsItsBytes_IsWrittenWithEveryDigit(double value, string expected)
    {
        var read = $"<rows><row><c n=\"F\">{Tool.FloatMark}{BitConverter.DoubleToInt64Bits(value):X16}</c></row></rows>";

        var written = Tool.WriteFloatBytes(read);

        Assert.That(written, Is.EqualTo($"<rows><row><c n=\"F\">{expected}</c></row></rows>"));
        Assert.That(double.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(value), "the text reads back as the same value");
    }

    [Test]
    public void TextThatOnlyLooksLikeBytes_IsLeftAsItIs()
    {
        const string rows = "<rows><row><c n=\"S\">3FD3333333333334</c></row></rows>";
        Assert.That(Tool.WriteFloatBytes(rows), Is.EqualTo(rows));
    }

    [TestCase("float")]
    [TestCase("real")]
    public void AServerWithoutTheExactConversion_IsAskedForTheBytes(string type)
    {
        var column = new Tool.ColumnInfo { Name = "F", DataType = type };
        Assert.Multiple(() =>
        {
            Assert.That(Tool.BuildSqlServerXmlValueFragment(column, exactFloatText: false),
                Is.EqualTo($"(N'F', '{Tool.FloatMark}' + CONVERT(VARCHAR(16), CAST(CAST(t.[F] AS FLOAT) AS BINARY(8)), 2))"));
            Assert.That(Tool.BuildSqlServerXmlValueFragment(column), Does.Contain("AS FLOAT), 3)"));
        });
    }
}
