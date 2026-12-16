// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class KindleRefusalTests : KindleRefusalSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
}
