// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
public class FirstDeployTests : FirstDeploySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
}
