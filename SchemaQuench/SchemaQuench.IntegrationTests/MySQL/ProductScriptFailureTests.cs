// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.MySQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[TestFixture]
public class ProductScriptFailureTests : ProductScriptFailureSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string ProductPlatformFolder => "MySQL";
    protected override IConfigurationRoot Config => FixtureSetup.Config;
    protected override string AdminConnectionString => FixtureSetup.ConnectionString;
    protected override string MainDb => FixtureSetup.MainDb;
}
