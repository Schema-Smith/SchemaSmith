// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintTests : KeepOldConstraintSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "KeepOldConstraintProduct";

    protected override string PrimaryKeyName(string table) => "PRIMARY";
    protected override string PreviewedReplace => $"DROP CHECK `{Check}`, ADD CONSTRAINT";
    protected override string TableIdentityJson(string name) => $"\"Name\": \"{name}\"";
    protected override string Qualified(string name) => $"`{MainDb}`.`{name}`";
    protected override long CheckCount(string table, string check) =>
        Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{check}' AND CONSTRAINT_TYPE = 'CHECK'");
    protected override long IndexCount(string table, string index) =>
        Count($"SELECT COUNT(DISTINCT INDEX_NAME) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND INDEX_NAME = '{index}'");
    protected override bool ChangedKeyComesOffForRows => false;
    protected override string DropIndexSql(string table, string index) => $"ALTER TABLE {Qualified(table)} DROP INDEX `{index}`";
    protected override long ForeignKeyCount(string table, string key) =>
        Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{key}' AND CONSTRAINT_TYPE = 'FOREIGN KEY'");
    protected override string CheckSupportIgnoreReason =>
        Count($"SELECT `{MainDb}`.SchemaSmith_SupportsCheckConstraints()") == 1 ? null : "CHECK constraints need MySQL 8.0.16.";
    protected override string DropCheckClause => "DROP CHECK";
}
