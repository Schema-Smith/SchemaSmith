// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class OlderReleaseScriptWarningTests : OlderReleaseScriptWarningSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";

    [OneTimeSetUp]
    public void RequireDelivery()
    {
        if (Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 8)
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
    }
}
