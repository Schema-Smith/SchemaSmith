// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class ExtractThenDeployTests : ExtractThenDeploySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDb";
    protected override string ProductName => "ExtractThenDeployProduct";
    protected override string Quote(string name) => "`" + name.Replace("`", "``") + "`";
    protected override string Table(string name) => $"`{MainDb}`.`{name}`";
}
