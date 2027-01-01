// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class ForeignKeyRefusalTests : ForeignKeyRefusalMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string SecondaryDb => FixtureSetup.SecondaryDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "ForeignKeyRefusalProduct";
    protected override bool TakesAKeyColumnChangeOnline => false;

    protected override string NonStandardKeyIgnoreReason =>
        IsOn(ServerNonStandardKeySetting()) ? null : "This server takes a key on a non-unique index (restrict_fk_on_non_standard_key arrived on in MySQL 8.4).";
}
