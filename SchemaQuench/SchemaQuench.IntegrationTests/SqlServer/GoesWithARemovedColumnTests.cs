// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class GoesWithARemovedColumnTests : GoesWithARemovedColumnSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection(FixtureSetup.MainDb);
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "GoesWithARemovedColumnProduct";
    protected override string Drop(string table) => $"IF OBJECT_ID('dbo.{table}') IS NOT NULL DROP TABLE dbo.{table}";
}
