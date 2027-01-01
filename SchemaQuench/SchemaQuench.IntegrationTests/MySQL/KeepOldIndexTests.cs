// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldIndexTests : KeepOldIndexSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "KeepOldIndexProduct";
    protected override bool HasFunctionalIndexes => Count($"SELECT `{MainDb}`.SchemaSmith_ServerVersionNum() >= 800 AND `{MainDb}`.SchemaSmith_IndexKeyPartsUnsupported('(CAST(`title` AS SIGNED))') = 0") == 1;
}
