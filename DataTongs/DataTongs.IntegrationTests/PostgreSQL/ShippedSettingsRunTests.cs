// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using DataTongs.IntegrationTests.Shared;
using NUnit.Framework;
using Schema.Domain;
using Schema.IntegrationTests.PostgreSQL;

namespace DataTongs.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class ShippedSettingsRunTests : ShippedSettingsRunSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string Database => FixtureSetup.MainDb;
    protected override string DatabaseConnectionString => FixtureSetup.GetMainDbConnectionString();
}
