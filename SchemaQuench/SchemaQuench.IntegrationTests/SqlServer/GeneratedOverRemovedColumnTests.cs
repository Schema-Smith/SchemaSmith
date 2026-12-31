// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class GeneratedOverRemovedColumnTests : GeneratedOverRemovedColumnSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string SchemaJson => "\"Schema\": \"dbo\",";
    protected override string SchemaPrefix => "dbo.";
    protected override string PrimaryKeyName => "pk_gor_t";
    protected override string GeneratedJson(string expression) => $$"""{ "Name": "tag_x", "ComputedExpression": "{{expression}}" }""";
    protected override string AddGeneratedByHand => $"ALTER TABLE dbo.{Table} ADD tag_x AS (tag * 2)";
}
