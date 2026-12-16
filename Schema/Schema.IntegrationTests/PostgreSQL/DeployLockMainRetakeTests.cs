// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class DeployLockMainRetakeTests : DeployLockMainRetakeSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
}
