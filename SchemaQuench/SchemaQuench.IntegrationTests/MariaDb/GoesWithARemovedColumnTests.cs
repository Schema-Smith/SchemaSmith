// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class GoesWithARemovedColumnTests : GoesWithARemovedColumnSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "GoesWithARemovedColumnProduct";
    protected override string Drop(string table) => $"DROP TABLE IF EXISTS `{MainDb}`.`{table}`";
    protected override bool HasChecks => Count($"SELECT `{MainDb}`.SchemaSmith_SupportsCheckConstraints()") == 1;
}
