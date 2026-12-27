// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.MySQL;

/// <summary>MySQL leg of <see cref="DatabaseNameCaseSharedTests"/>.</summary>
[Category("MySQL")]
[Category("Integration")]
[TestFixture]
[NonParallelizable] // creates and drops its own database
public class DatabaseNameCaseTests : DatabaseNameCaseSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
}
