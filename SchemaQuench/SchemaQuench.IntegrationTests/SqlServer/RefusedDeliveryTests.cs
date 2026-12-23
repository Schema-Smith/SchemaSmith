// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class RefusedDeliveryTests : RefusedDeliverySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "RefusedDeliveryProduct";

    protected override string Identity(string name) => $"\"Schema\": \"dbo\", \"Name\": \"rfd_{name}\"";
    protected override string PrimaryKey(string name) => $"pk_rfd_{name}";
    protected override string Related(string name) => $"\"RelatedTableSchema\": \"dbo\", \"RelatedTable\": \"rfd_{name}\"";
    protected override string DateTimeType => "DATETIME2(0)";
    protected override string Table(string name) => $"[{MainDb}].[dbo].[rfd_{name}]";
    protected override string DropSql(string name) => $"IF OBJECT_ID(N'{Table(name)}', N'U') IS NOT NULL DROP TABLE {Table(name)}";

    protected override void CreateTrigger(string name) =>
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[{name}] ON [dbo].[rfd_row] AFTER INSERT AS RETURN'");
    protected override void DisableTrigger(string name) => Exec($"ALTER TABLE {Table("row")} DISABLE TRIGGER [{name}]");
    protected override string TriggerStates() =>
        $"{Scalar($"SELECT MIN([name] + '=' + CAST(is_disabled AS CHAR(1))) + ', ' + MAX([name] + '=' + CAST(is_disabled AS CHAR(1))) FROM [{MainDb}].sys.triggers WHERE [name] LIKE 'rfd[_]%'")}";
}
