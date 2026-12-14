// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using DataTongs.IntegrationTests.Shared;
using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.SqlServer;

namespace DataTongs.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class ShippedSettingsRunTests : ShippedSettingsRunSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
    protected override string Database => FixtureSetup.MainDb;
    protected override string DatabaseConnectionString => FixtureSetup.GetMainDbConnectionString();
}
