// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class OwnershipRefusalTests : OwnershipRefusalSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string Quote(string name) => $"`{name}`";
    protected override string TableSchema => MainDb;

    protected override long IndexCount(string index) => Count(
        $"SELECT COUNT(DISTINCT INDEX_NAME) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = 'ownership_refusal_probe' AND INDEX_NAME = '{index}'");

    protected override void ClearOwnership(string first, string second) =>
        TransientRetry.Run(() => Exec($"DELETE FROM SchemaSmith_ProductOwnership WHERE ProductName IN ('{first}', '{second}')"));
}
