// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.MySQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
// A catalog read across the shared database opens the tables another fixture is changing and fails with error 1684
// while that DDL runs. Rebuilds hold their shadow and old tables under DDL longest, so they run alone.
[NonParallelizable]
public class RebuildTablePreservationTests : RebuildTablePreservationSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string MainDbName => FixtureSetup.MainDb;
}
