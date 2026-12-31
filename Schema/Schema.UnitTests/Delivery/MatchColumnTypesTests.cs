// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using NUnit.Framework;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.PostgreSQL;

namespace Schema.UnitTests.Delivery;

[TestFixture]
public class MatchColumnTypesTests
{
    private static Dictionary<string, string> Types(string type) => new(StringComparer.OrdinalIgnoreCase) { ["id"] = "int", ["k"] = type };

    [TestCase(Platform.PostgreSQL, "money", "money")]
    [TestCase(Platform.PostgreSQL, "json", "json")]
    [TestCase(Platform.PostgreSQL, "_box", "box[]")]
    [TestCase(Platform.PostgreSQL, "composite", "composite")]
    [TestCase(Platform.SqlServer, "sql_variant", "sql_variant")]
    [TestCase(Platform.SqlServer, "xml", "xml")]
    [TestCase(Platform.SqlServer, "timestamp", "rowversion")]
    public void AColumnOfThisType_IsRefused_NamingItAndItsType(Platform platform, string type, string named) =>
        Assert.That(MatchColumnTypes.Problem(platform, ["id", "K"], Types(type)), Is.EqualTo(
            $"its rows cannot be found by column 'K': a column of type {named} cannot be a match column. Name other columns in MatchColumns, or in KeyColumns for DataTongs."));

    [TestCase(Platform.PostgreSQL, "jsonb")]
    [TestCase(Platform.PostgreSQL, "xid")]
    [TestCase(Platform.PostgreSQL, "_money")]
    [TestCase(Platform.SqlServer, "hierarchyid")]
    [TestCase(Platform.MySQL, "json")]
    [TestCase(Platform.MySQL, "vector")]
    [TestCase(Platform.MariaDb, "geometry")]
    public void AnyOtherType_IsNot(Platform platform, string type) => Assert.That(MatchColumnTypes.Problem(platform, ["id", "k", "unknown"], Types(type)), Is.Null);

    // The run may still change a column the package declares; what a type of the user's own is, only the server knows.
    [TestCase("int", "money", null)]
    [TestCase("money", "int4", "money")]
    [TestCase("json[]", "text", "json[]")]
    [TestCase("public.pair", "composite", "composite")]
    [TestCase("pair", "composite", "composite")]
    [TestCase("numeric(10,2)", "money", null)]
    public void APreview_GoesByThePackage(string declared, string onServer, string refused)
    {
        var types = MatchColumnTypes.ForPreview(Platform.PostgreSQL, [new PostgreSqlColumn { Name = "\"k\"", DataType = declared }], Types(onServer));

        Assert.That(MatchColumnTypes.Problem(Platform.PostgreSQL, ["k"], types), refused == null ? Is.Null : Does.Contain($"a column of type {refused} cannot"));
    }
}
