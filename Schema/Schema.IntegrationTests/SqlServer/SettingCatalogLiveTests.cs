// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.SqlServer;

[Category("SqlServer")]
[TestFixture]
[Category("Integration")]
public class SettingCatalogLiveTests : SettingCatalogLiveSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
}
