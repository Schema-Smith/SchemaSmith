// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.UnitTests.Delivery;

[TestFixture]
public class LostOffsetsTests
{
    private static string Problem(Platform platform, string type, string content, bool isXml = false) =>
        LostOffsets.Problem(platform, null, "s", "t", [new PostgreSqlColumn { Name = "at", DataType = type }], content, isXml);

    [TestCase(Platform.SqlServer, "DATETIME2(3)", "2026-12-31T10:00:00+01:00")]
    [TestCase(Platform.SqlServer, "[sys].[datetime2]", "2026-12-31 10:00:00.1234567 -05:30")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31T10:00:00+01:00")]
    [TestCase(Platform.PostgreSQL, "TIMESTAMP(3) WITHOUT TIME ZONE", "2026-12-31 10:00-05")]
    [TestCase(Platform.PostgreSQL, "pg_catalog.timestamp without time zone", "2026-12-31 10:00:00.5+0530")]
    [TestCase(Platform.PostgreSQL, "timestamp(3)[]", "{2026-12-31T10:00:00+01}")]
    [TestCase(Platform.PostgreSQL, "timestamp[]", "{2026-12-31 10:00:00+00,2026-12-31 10:00:00+01}")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31 10:00:00+00:30")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31 10:00:00-0030")]
    [TestCase(Platform.MySQL, "datetime", "2026-12-31T10:00:00+00:30")]
    [TestCase(Platform.MySQL, "datetime(6)", "2026-12-31T10:00:00+01:00")]
    [TestCase(Platform.MariaDb, "DATETIME", "2026-12-31 10:00:00.5-05:30")]
    [TestCase(Platform.MariaDb, "DATE", "2026-12-31T00:00:00+01:00")]
    [TestCase(Platform.MariaDb, "DATE", "2026-12-31+01:00")]
    [TestCase(Platform.MySQL, "TIME(3)", "10:00:00.5-05:30")]
    public void AnOffset_IsRefused_WhereTheColumnHoldsNoZone(Platform platform, string type, string value)
    {
        Assert.That(Problem(platform, type, $$"""[{"at":null},{"at":"{{value}}"}]"""), Does.StartWith("has a time with an offset in column 'at', in row 2. ").And.Contains($"would leave out the offset of '{value}'. Take the offset off the value."));
        Assert.That(Problem(platform, type, $$"""[{"at":"{{value.Replace("+", "\\u002B")}}"},{"at":"{{value}}"}]"""), Does.Contain("in row 1, and 1 more. ").And.EndsWith("off the values."), "an escaped sign");
        Assert.That(Problem(platform, type, $"<rows><row><c n=\"at\">{value.Replace("+", "&#43;")}</c></row></rows>", isXml: true),
            platform == Platform.SqlServer ? Is.Null : Does.Contain("in row 1. "), "XML, out of which SQL Server reads the offset");
    }

    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00Z")]
    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00")]
    [TestCase(Platform.SqlServer, "datetime", "2026-12-31T10:00:00Z")]
    [TestCase(Platform.SqlServer, "smalldatetime", "2026-12-31")]
    [TestCase(Platform.SqlServer, "datetimeoffset", "2026-12-31T10:00:00+01:00")]
    [TestCase(Platform.SqlServer, "nvarchar(40)", "10:00:00+01:00")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31 10:00:00z")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31")]
    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00+00:00")]
    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00.5 -00:00")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31 10:00:00+00")]
    [TestCase(Platform.PostgreSQL, "timestamp", "2026-12-31 10:00:00-0000")]
    [TestCase(Platform.PostgreSQL, "timestamp[]", "{2026-12-31 10:00:00+00:00,2026-12-31 11:00:00+00:00:00}")]
    [TestCase(Platform.MySQL, "datetime", "2026-12-31T10:00:00+00:00")]
    [TestCase(Platform.MariaDb, "datetime", "2026-12-31 10:00:00-00:00")]
    [TestCase(Platform.MariaDb, "date", "2026-12-31T00:00:00Z")]
    [TestCase(Platform.MySQL, "time", "10:00:00+00:00")]
    [TestCase(Platform.PostgreSQL, "timestamptz", "2026-12-31 10:00:00+01")]
    [TestCase(Platform.PostgreSQL, "timestamp(3) with time zone", "2026-12-31 10:00:00+01")]
    [TestCase(Platform.PostgreSQL, "timestamp with time zone[]", "{2026-12-31 10:00:00+01}")]
    [TestCase(Platform.PostgreSQL, "timetz", "10:00:00+01")]
    [TestCase(Platform.PostgreSQL, "mine.timestamp", "2026-12-31 10:00:00+01")]
    [TestCase(Platform.MySQL, "timestamp", "2026-12-31T10:00:00+01:00")]
    [TestCase(Platform.MySQL, "datetime", "2026-12-31T10:00:00Z")]
    [TestCase(Platform.MySQL, "datetime", "10:00:00+01:00")]
    public void AnyOtherValue_IsLeft(Platform platform, string type, string value) =>
        Assert.That(Problem(platform, type, $$"""[{"other":"10:00:00+01:00","at":"{{value}}"}]"""), Is.Null);

    [Test]
    public void APreviewGoesByThePackage_AndByTheServerForWhatThePackageDoesNotSay()
    {
        Dictionary<string, string> onServer = new() { ["wasText"] = "text", ["was"] = "timestamp", ["own"] = "timestamp", ["undeclared"] = "_timestamp" };
        List<IDeliverableColumn> declared = [new PostgreSqlColumn { Name = "wasText", DataType = "timestamp" }, new PostgreSqlColumn { Name = "was", DataType = "timestamptz" },
            new PostgreSqlColumn { Name = "own", DataType = "mine.moment" }, new PostgreSqlColumn { Name = "new", DataType = "timestamp(0)" }];

        Assert.That(LostOffsets.ColumnsWithoutAZone(Platform.PostgreSQL, onServer, declared).Keys, Is.EquivalentTo(new[] { "wasText", "own", "undeclared", "new" }));
        Assert.That(LostOffsets.ColumnsWithoutAZone(Platform.PostgreSQL, onServer, null).Keys, Is.EquivalentTo(new[] { "was", "own", "undeclared" }), "a deploy goes by the server");
    }

    [TestCase(Platform.SqlServer, "FROM OPENJSON(@v_json) WITH ( [s] nvarchar(9), [a]]t] datetime2(0) )", "a]t")]
    [TestCase(Platform.SqlServer, "WITH ( [at] DATETIME2 '$.\"at\"')", "at")]
    [TestCase(Platform.PostgreSQL, "SELECT (elem ->> 'at')::timestamp(0) without time zone AS \"at\", (elem ->> 'z')::timestamp with time zone AS \"z\"", "at")]
    [TestCase(Platform.SqlServer, "WITH ( [b] nvarchar(9), [at] time )", "at")]
    [TestCase(Platform.PostgreSQL, "ELSE STRING_TO_ARRAY((elem ->> 'at'), ',')::timestamp(0) without time zone[] END AS \"at\"", "at")]
    [TestCase(Platform.PostgreSQL, "COLUMNS \"at\" time(3) without time zone PATH 'c'", "at")]
    [TestCase(Platform.PostgreSQL, "COLUMNS \"at\" timestamp PATH 'c[@n=\"at\"]'", "at")]
    [TestCase(Platform.MySQL, "IF(JSON_TYPE(_ss_jt.`at`) = 'NULL', NULL, CAST(JSON_UNQUOTE(_ss_jt.`at`) AS DATETIME)) AS `at`", "at")]
    [TestCase(Platform.MySQL, "CAST(SchemaSmith_JsonScalarStr(_ss_jt.`at`) AS DATETIME(3)) AS `at`, CAST(x AS CHAR) AS `b`", "at")]
    [TestCase(Platform.MySQL, "JSON_TABLE(@json_data, '$[*]' COLUMNS ( `at` DATETIME(6) PATH '$.at'))", "at")]
    [TestCase(Platform.MariaDb, "JSON_TABLE(@json_data, '$[*]' COLUMNS ( `at` timestamp PATH '$.at'))", "at")]
    [TestCase(Platform.SqlServer, "WITH ( [at] [dbo].[datetime2ish], [b] nvarchar(40), [c] datetimes )", null)]
    [TestCase(Platform.PostgreSQL, "SELECT (elem ->> 'at')::timestamp(0) with time zone AS \"at\", (elem ->> 'b')::timestamptz AS \"b\", (elem ->> 'c')::mine.timestamp AS \"c\"", null)]
    [TestCase(Platform.MySQL, "SELECT SchemaSmith_JsonScalarStr(_ss_jt.`at`) AS `at`, CAST(x AS CHAR) AS `b`", null)]
    [TestCase(Platform.MySQL, "CAST(x AS CHAR) AS `at`, CAST(JSON_UNQUOTE(x) AS DATE)) AS `b`", "b")]
    [TestCase(Platform.MySQL, "COLUMNS ( `c` TIME(3) PATH '$.c')", "c")]
    public void AScript_IsHeldToTheTypeItReadsWith_AndNotWhereThatIsNotFound(Platform platform, string statements, string column)
    {
        var rows = "[{" + string.Join(",", new[] { "at", "a]t", "b", "c", "z" }.Select(c => $"\"{c}\":\"2026-12-31T10:00:00+01:00\"")) + "}]";

        Assert.That(LostOffsets.InScript(platform, null, null, null, null, statements, rows, false).Problem, column == null ? Is.Null : Does.StartWith($"has a time with an offset in column '{column}', in row 1. The script reads it as a type that holds no time zone,"));
        Assert.That(LostOffsets.InScript(platform, null, null, null, null, statements, rows.Replace("+01:00", "+00:00"), false).Problem, Is.Null);
    }

    [Test]
    public void AColumnTheServerFills_IsDeclaredAsOne()
    {
        IDeliverableColumn[] filled = [new SqlServerColumn { Name = "c", ComputedExpression = "[a]+1" }, new SqlServerColumn { Name = "c", GeneratedAlways = "RowStart" }, new PostgreSqlColumn { Name = "c", GenerationExpression = "a + 1" },
            new MySqlColumn { Name = "c", GenerationExpression = "`a` + 1" }, new MariaDbColumn { Name = "c", GenerationExpression = "`a` + 1" }];

        Assert.That(filled.Select(c => c.IsFilledByServer), Is.All.True);
        Assert.That(new IDeliverableColumn[] { new SqlServerColumn(), new PostgreSqlColumn(), new MySqlColumn() }.Select(c => c.IsFilledByServer), Is.All.False);
        Assert.That(DeliveredTypes.Declared(Platform.SqlServer, [new SqlServerColumn { Name = "c", DataType = "SQL_VARIANT", ComputedExpression = "CAST(1 AS SQL_VARIANT)" }]).Unwritable, Is.Empty);
    }

    [TestCase("8.0.18", false)]
    [TestCase("8.0.19", true)]
    [TestCase("9.7.0", true)]
    [TestCase("5.7.44-log", false)]
    [TestCase("11.4.2-MariaDB-ubu2404", false)]
    public void MySql_ReadsAnOffsetFromARelease(string serverVersion, bool reads) => Assert.That(LostOffsets.ReadsOffsetsMySql(serverVersion), Is.EqualTo(reads));

    [Test]
    public void AnyOffset_IsRefused_WhereSqlServerRefusesIt([Values("DATETIME", "[sys].[smalldatetime]")] string type, [Values("+01:00", "-05:30")] string offset) =>
        Assert.That(Problem(Platform.SqlServer, type, $$"""[{"at":"2026-12-31T10:00:00{{offset}}"}]"""), Is.EqualTo(
            $"has a time with an offset in column 'at', in row 1. A {(type == "DATETIME" ? type : "SMALLDATETIME")} column holds no time zone, and SQL Server refuses '2026-12-31T10:00:00{offset}' for it. Take the offset off the value."));

    [TestCase("DATETIME", "2026-12-31T10:00:00+00:00", "2026-12-31T10:00:00")]
    [TestCase("smalldatetime", "2026-12-31 10:00 -00:00", "2026-12-31 10:00")]
    [TestCase("DATETIME", "2026-12-31T10:00:00Z", null)]
    [TestCase("DATETIME", "2026-12-31T10:00:00+01:00", null)]
    [TestCase("DATETIME2", "2026-12-31T10:00:00+00:00", null)]
    public void AZeroOffset_IsTakenOff_WhereSqlServerWouldRefuseIt(string type, string value, string written)
    {
        string Rows(string at) => $$"""[ {"at": "{{at}}", "s": "{{value}}"} ]""";

        Assert.That(LostOffsets.WithoutZeroOffsets(Platform.SqlServer, null, "s", "t", [new SqlServerColumn { Name = "at", DataType = type }, new SqlServerColumn { Name = "s", DataType = "NVARCHAR(40)" }], Rows(value), false), Is.EqualTo(Rows(written ?? value)));
    }

    [TestCase(Platform.SqlServer, "[at] NVARCHAR(50)", "DATETIME2(3)", "the offset is left out, and '2026-12-31T10:00:00+01:00' is stored as '2026-12-31T10:00:00'")]
    [TestCase(Platform.SqlServer, "Src.n.value(N'(c)[1]','NVARCHAR(50)') AS [at]", "DATETIME2", "the offset is left out")]
    [TestCase(Platform.SqlServer, "[at] NVARCHAR(50)", "DATETIMEOFFSET", null)]
    [TestCase(Platform.SqlServer, "[at] NVARCHAR(50)", "NVARCHAR(50)", null)]
    [TestCase(Platform.PostgreSQL, "(elem ->> 'at')::timestamp with time zone AS \"at\"", "timestamp(0)", "what is stored is that moment in the deploying session's time zone")]
    [TestCase(Platform.PostgreSQL, "\"at\" timestamp(3) with time zone PATH 'c'", "timestamp without time zone", "A session in UTC stores a UTC time as written")]
    [TestCase(Platform.PostgreSQL, "(elem ->> 'at')::timestamptz AS \"at\"", "timestamptz", null)]
    [TestCase(Platform.PostgreSQL, "(elem ->> 'at')::timestamptz AS \"at\"", "text", null)]
    public void AScriptFromAColumnWithAZone_IsWarnedOf_WhereTheTargetHoldsNone(Platform platform, string statements, string target, string said)
    {
        List<IDeliverableColumn> declared = [platform == Platform.SqlServer ? new SqlServerColumn { Name = "at", DataType = target } : new PostgreSqlColumn { Name = "at", DataType = target }];

        var (problem, warning) = LostOffsets.InScript(platform, null, "s", "t", declared, statements, """[{"at":"2026-12-31T10:00:00+01:00"}]""", false);

        Assert.That(problem, Is.Null);
        Assert.That(warning, said == null ? Is.Null : Does.Contain(said));
        foreach (var utc in new[] { "+00:00", "Z" })
            Assert.That(LostOffsets.InScript(platform, null, "s", "t", declared, statements, $$"""[{"at":"2026-12-31T10:00:00{{utc}}"}]""", false).Warning,
                said != null && platform == Platform.PostgreSQL ? Does.Contain(said) : Is.Null, utc);
        Assert.That(LostOffsets.InScript(platform, null, "s", "t", declared, statements, """[{"at":"2026-12-31T10:00:00"}]""", false).Warning, Is.Null);
    }
}
