// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class RestoredKeyPreviewTests : RestoredKeyPreviewSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ExtraTableJson => "";
    protected override string Int => "INT";
    protected override void PlantRecord(bool forDelivery) => Exec($"""
        INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared)
        VALUES (DATABASE(), '{Child}', '{Key}', DATABASE(), '{Parent}', '["parent_id"]', '["id"]', 'RESTRICT', 'RESTRICT', 0)
        """);
    protected override void ForgetRecord() => Exec($"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE KeyName = '{Key}'");
    protected override string KeyCountSql => $"SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = DATABASE() AND CONSTRAINT_NAME = '{Key}'";
}
