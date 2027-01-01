// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class ForeignKeyRefusalTests : ForeignKeyRefusalMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string SecondaryDb => FixtureSetup.SecondaryDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "ForeignKeyRefusalProduct";
    protected override bool TakesAKeyColumnChangeOnline => Count("SELECT SchemaSmith_ServerVersionNum()") >= 1102;

    protected override string NonStandardKeyIgnoreReason => "MariaDB takes a key on any index that begins with its columns.";
}
