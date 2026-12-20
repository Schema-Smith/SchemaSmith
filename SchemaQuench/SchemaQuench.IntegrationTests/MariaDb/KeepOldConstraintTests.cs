// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintTests : KeepOldConstraintSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "KeepOldConstraintProduct";

    protected override string PrimaryKeyName => "PRIMARY";
    protected override string PreviewedReplace => $"DROP CONSTRAINT `{Check}`, ADD CONSTRAINT";
    protected override string TableIdentityJson(string name) => $"\"Name\": \"{name}\"";
    protected override string Qualified(string name) => $"`{MainDb}`.`{name}`";
    protected override long CheckCount(string table, string check) =>
        Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{check}' AND CONSTRAINT_TYPE = 'CHECK'");
    protected override string CheckSupportIgnoreReason =>
        Count($"SELECT `{MainDb}`.SchemaSmith_SupportsCheckConstraints()") == 1 ? null : "CHECK constraints need MariaDB 10.2.22.";
}
