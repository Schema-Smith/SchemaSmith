// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class RestoredKeyPreviewTests : RestoredKeyPreviewSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ExtraTableJson => "\"Schema\": \"public\",";
    protected override string Int => "integer";
    protected override void PlantRecord(bool forDelivery) => Exec($"""
        INSERT INTO "SchemaSmith"."RebuildSetAsideForeignKeys" ("ChildSchema", "ChildTable", "KeyName", "ParentSchema", "ParentTable",
            "ChildColumnNames", "ReferencedColumnNames", "DeleteAction", "UpdateAction", "MatchType", "IsDeferrable", "InitiallyDeferred", "WasTrusted", "Declared", "ForDelivery")
        VALUES ('public', '{Child}', '{Key}', 'public', '{Parent}', '["parent_id"]', '["id"]', 'NO ACTION', 'NO ACTION', 'SIMPLE', FALSE, FALSE, TRUE, FALSE, {forDelivery})
        """);
    protected override void ForgetRecord() => Exec($"DELETE FROM \"SchemaSmith\".\"RebuildSetAsideForeignKeys\" WHERE \"KeyName\" = '{Key}'");
    protected override string KeyCountSql => $"SELECT COUNT(*) FROM pg_constraint WHERE conname = '{Key}'";
}
