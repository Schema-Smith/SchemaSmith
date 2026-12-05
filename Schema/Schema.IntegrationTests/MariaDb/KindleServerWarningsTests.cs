// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.MariaDb;

/// <summary>MariaDb leg of <see cref="KindleServerWarningsSharedTests"/>.</summary>
[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
[NonParallelizable] // creates and drops its own database
public class KindleServerWarningsTests : KindleServerWarningsSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
}
