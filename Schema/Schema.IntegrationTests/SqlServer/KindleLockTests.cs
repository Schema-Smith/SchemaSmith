// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.SqlServer;

// Holds the kindle lock on the shared database, so nothing else runs beside it.
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class KindleLockTests : KindleLockSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
}
