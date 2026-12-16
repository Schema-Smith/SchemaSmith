// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class PooledSessionTests : PooledSessionMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    // ConnectionReset=False is the setting that hands a pooled session back unreset.
    protected override Dictionary<string, string> Settings { get; } = new() { ["Target:ConnectionProperties:ConnectionReset"] = "False" };
    protected override string ConfigPrefix => "MariaDB";
}
