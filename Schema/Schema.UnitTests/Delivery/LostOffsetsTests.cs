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
    public void AnOffset_IsRefused_WhereTheColumnHoldsNoZone(Platform platform, string type, string value)
    {
        Assert.That(Problem(platform, type, $$"""[{"at":null},{"at":"{{value}}"}]"""), Does.StartWith("has a time with an offset in column 'at', in row 2. ").And.Contains($"would leave out the offset of '{value}'. Take the offset off the value."));
        Assert.That(Problem(platform, type, $$"""[{"at":"{{value.Replace("+", "\\u002B")}}"},{"at":"{{value}}"}]"""), Does.Contain("in row 1, and 1 more. ").And.EndsWith("off the values."), "an escaped sign");
        Assert.That(Problem(platform, type, $"<rows><row><c n=\"at\">{value.Replace("+", "&#43;")}</c></row></rows>", isXml: true),
            platform == Platform.SqlServer ? Is.Null : Does.Contain("in row 1. "), "XML, out of which SQL Server reads the offset");
    }

    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00Z")]
    [TestCase(Platform.SqlServer, "datetime2", "2026-12-31T10:00:00")]
    [TestCase(Platform.SqlServer, "datetime", "2026-12-31T10:00:00+01:00")]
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

        Assert.That(LostOffsets.ColumnsWithoutAZone(Platform.PostgreSQL, onServer, declared), Is.EquivalentTo(new[] { "wasText", "own", "undeclared", "new" }));
        Assert.That(LostOffsets.ColumnsWithoutAZone(Platform.PostgreSQL, onServer, null), Is.EquivalentTo(new[] { "was", "own", "undeclared" }), "a deploy goes by the server");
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
}
