// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

public class DeclaredTypeSpellingTests
{
    // Each pair is two spellings of one type, which must compare equal; the last value is the spelling both read.
    [TestCase("int", "INT4")]
    [TestCase("integer", "INT4")]
    [TestCase("int4", "INT4")]
    [TestCase("int[3]", "INT4[]")]
    [TestCase("int[][]", "INT4[]")]
    [TestCase("_int4", "INT4[]")]
    [TestCase("numeric(18,0)", "NUMERIC(18)")]
    [TestCase("decimal(18, 0)", "NUMERIC(18)")]
    [TestCase("dec(10,2)", "NUMERIC(10,2)")]
    [TestCase("numeric(18)[]", "NUMERIC(18,0)[]")]
    [TestCase("char", "CHAR(1)")]
    [TestCase("character", "CHAR(1)")]
    [TestCase("character varying(20)", "VARCHAR(20)")]
    [TestCase("bit varying(5)", "VARBIT(5)")]
    [TestCase("float(10)", "FLOAT4")]
    [TestCase("float(25)", "FLOAT8")]
    [TestCase("double precision", "FLOAT8")]
    [TestCase("boolean", "BOOL")]
    [TestCase("serial", "INT4")]
    [TestCase("bigserial", "INT8")]
    [TestCase("timestamp(3) with time zone", "TIMESTAMPTZ(3)")]
    [TestCase("time without time zone[]", "TIME[]")]
    [TestCase("text", "TEXT")]
    [TestCase("timestamp(6)", "TIMESTAMP")]
    [TestCase("timestamp(6) with time zone", "TIMESTAMPTZ")]
    [TestCase("time(6)[]", "TIME[]")]
    [TestCase("bit(1)", "BIT")]
    [TestCase("bit varying(1)", "VARBIT(1)")]
    [TestCase("float(2147483648)", "FLOAT(2147483648)")]
    public void PostgreSql(string declared, string expected) =>
        Assert.That(DeclaredTypeSpelling.Canonical(Platform.PostgreSQL, declared), Is.EqualTo(expected));

    [TestCase("INTEGER", "INT")]
    [TestCase("int(11)", "INT")]
    [TestCase("INT4 UNSIGNED", "INT UNSIGNED")]
    // The comparison strips an integer display width on both sides, so BOOL (TINYINT(1)) compares as TINYINT.
    [TestCase("bool", "TINYINT")]
    [TestCase("DEC(10, 2)", "DECIMAL(10,2)")]
    [TestCase("numeric(18)", "DECIMAL(18,0)")]
    [TestCase("decimal", "DECIMAL(10,0)")]
    [TestCase("char", "CHAR(1)")]
    [TestCase("character varying(50)", "VARCHAR(50)")]
    [TestCase("double precision", "DOUBLE")]
    [TestCase("real", "DOUBLE")]
    [TestCase("long varchar", "MEDIUMTEXT")]
    [TestCase("year(4)", "YEAR")]
    [TestCase("enum('web ','Store')", "ENUM('web','Store')")]
    [TestCase("geometrycollection", "GEOMCOLLECTION")]
    [TestCase("DATETIME(0)", "DATETIME")]
    [TestCase("time (0)", "TIME")]
    [TestCase("TIMESTAMP(3)", "TIMESTAMP(3)")]
    public void MySql(string declared, string expected) =>
        Assert.That(DeclaredTypeSpelling.Canonical(Platform.MySQL, declared), Is.EqualTo(expected));

    [Test]
    public void TheServerChangesAFewMySqlSpellings()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DeclaredTypeSpelling.Canonical(Platform.MariaDb, "geomcollection"), Is.EqualTo("GEOMETRYCOLLECTION"), "MariaDB");
            Assert.That(DeclaredTypeSpelling.Canonical(Platform.MySQL, "geometrycollection", serverVersionNum: 507), Is.EqualTo("GEOMETRYCOLLECTION"), "MySQL 5.7");
            Assert.That(DeclaredTypeSpelling.Canonical(Platform.MySQL, "real", realAsFloat: true), Is.EqualTo("FLOAT"), "REAL_AS_FLOAT");
            Assert.That(DeclaredTypeSpelling.Canonical(Platform.MariaDb, "json"), Is.EqualTo("LONGTEXT"), "MariaDB stores JSON as LONGTEXT");
        });
    }

    [Test]
    public void SqlServer_IsComparedAsWritten() =>
        Assert.That(DeclaredTypeSpelling.Canonical(Platform.SqlServer, " decimal(18,0) "), Is.EqualTo("decimal(18,0)"));
}
