// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RestoredKeyPreviewTests : RestoredKeyPreviewSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ExtraTableJson => "\"Schema\": \"dbo\",";
    protected override string Int => "INT";
    protected override void PlantRecord(bool forDelivery) => Exec($"""
        INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable],
            [ChildColumnNames], [ReferencedColumnNames], [DeleteAction], [UpdateAction], [WasTrusted], [WasEnabled], [Declared], [ForDelivery])
        VALUES ('dbo', '{Child}', '{Key}', 'dbo', '{Parent}', '<c i="1">parent_id</c>', '<c i="1">id</c>', 'NO ACTION', 'NO ACTION', 1, 1, 0, {(forDelivery ? 1 : 0)})
        """);
    protected override void ForgetRecord() => Exec($"DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = '{Key}'");
    protected override string KeyCountSql => $"SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = '{Key}'";
}
