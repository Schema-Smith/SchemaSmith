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
}
