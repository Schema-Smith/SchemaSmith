// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class GeneratedOverRemovedColumnTests : GeneratedOverRemovedColumnSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string GeneratedJson(string expression) => $$"""{ "Name": "tag_x", "DataType": "int", "Nullable": true, "Generated": "STORED", "GenerationExpression": "{{expression}}" }""";
    protected override string AddGeneratedByHand => $"ALTER TABLE {Table} ADD tag_x INT AS (tag * 2) STORED";

    // A virtual column beside a stored one, which reads another generated column and sorts after it by name, and an index on it.
    [Test]
    public void TwoGeneratedColumns_OneReadsTheOther_BothAreDropped()
    {
        WritePackage("");
        WriteFile("Tables", "gor_t.json", Pair(true));
        Deploy();
        WriteFile("Tables", "gor_t.json", Pair(false));

        var deploy = Deploy();

        Assert.That(Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Table}'"), Is.EqualTo(2), deploy.DescribeAudit());
    }

    private static string Pair(bool generated) => $$"""
        { "Name": "{{Table}}",
          "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "tag", "DataType": "int", "Nullable": true }
            {{(generated ? """, { "Name": "tag_x", "DataType": "int", "Nullable": true, "Generated": "STORED", "GenerationExpression": "tag * 2" }, { "Name": "tag_y", "DataType": "int", "Nullable": true, "Generated": "VIRTUAL", "GenerationExpression": "tag_x + 1" }""" : "")}} ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }{{(generated ? """, { "Name": "ix_tag_y", "IndexColumns": "tag_y" }""" : "")}} ] }
        """;
}
