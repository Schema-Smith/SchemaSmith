// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.MariaDb;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
// A rebuild holds its shadow and old tables under DDL for long stretches, and a catalog read another fixture makes
// across the shared database opens them and fails with error 1684 until its retries run out. So rebuilds run alone.
[NonParallelizable]
public class RebuildTablePreservationTests : RebuildTablePreservationSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string MainDbName => FixtureSetup.MainDb;
}
