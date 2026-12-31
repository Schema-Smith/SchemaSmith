// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class GeneratedOverRemovedColumnTests : GeneratedOverRemovedColumnSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string SchemaJson => "\"Schema\": \"public\",";
    protected override string SchemaPrefix => "public.";
    protected override string PrimaryKeyName => "pk_gor_t";
    protected override string GeneratedJson(string expression) => $$"""{ "Name": "tag_x", "DataType": "integer", "Nullable": true, "Generated": "ALWAYS", "GenerationExpression": "{{expression}}" }""";
    protected override string AddGeneratedByHand => $"ALTER TABLE public.{Table} ADD tag_x integer GENERATED ALWAYS AS (tag * 2) STORED";
}
