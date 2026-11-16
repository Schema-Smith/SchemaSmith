// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Parallelizable(scope: ParallelScope.Self)]
public class TableQuench_DropIndexesTests : BaseTableQuenchTests
{
    // Two-phase: an index must be product-OWNED to take the removed-from-product path (a DDL-created
    // index would read as "unknown", a different axis). Phase 1 quenches the index into existence
    // (stamping ProductName ownership); phase 2 removes it from the JSON. IdxSuppressed sets
    // DropIndexesRemovedFromProduct:false -> survives; IdxControl omits it -> dropped by absence.
    // @DropUnknownIndexes is 0 throughout, so only the removed-from-product path can fire.
    [Test]
    public void TableQuench_ShouldSuppressIndexDropWhenTableFlagIsFalse()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM sys.indexes WHERE [name] = 'IX_IdxSuppressed_Val' AND [object_id] = OBJECT_ID('dbo.IdxSuppressed')) THEN 1 ELSE 0 END AS BIT)";
        Assert.That(cmd.ExecuteScalar() as bool?, Is.True, "IX_IdxSuppressed_Val should still exist (suppressed by table flag).");

        cmd.CommandText = "SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM sys.indexes WHERE [name] = 'IX_IdxControl_Val' AND [object_id] = OBJECT_ID('dbo.IdxControl')) THEN 1 ELSE 0 END AS BIT)";
        Assert.That(cmd.ExecuteScalar() as bool?, Is.False, "IX_IdxControl_Val should be gone (dropped by absence).");

        conn.Close();
    }

    // DropUnknownIndexes is for indexes SchemaSmith never created. An index the product created and then removed is the
    // DropIndexesRemovedFromProduct path's, and a table that turns that off keeps it: the unknown pass dropped it anyway.
    // Index-only deploys take the same decision (IndexOnlyQuench).
    [TestCase(false)]
    [TestCase(true)]
    public void DropUnknownIndexes_LeavesAnOwnedIndexToTheTablesFlag_AndStillDropsAHandMadeOne(bool indexOnly)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        bool Exists(string index)
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM sys.indexes WHERE [name] = '{index}' AND [object_id] = OBJECT_ID('dbo.IdxOwnedUnknown')";
            return (int)cmd.ExecuteScalar()! > 0;
        }
        try
        {
            RunTableQuenchProc(cmd, """
                [ { "Schema": "[dbo]", "Name": "[IdxOwnedUnknown]",
                    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                    "Indexes": [ { "Name": "[PK_IdxOwnedUnknown]", "PrimaryKey": true, "IndexColumns": "[Id]" },
                                 { "Name": "[IX_IdxOwnedUnknown_Val]", "IndexColumns": "[Val]" } ] } ]
                """);
            cmd.CommandText = "CREATE INDEX IX_IdxOwnedUnknown_Hand ON dbo.IdxOwnedUnknown (Id, Val)";
            cmd.ExecuteNonQuery();

            RunTableQuenchProc(cmd, """
                [ { "Schema": "[dbo]", "Name": "[IdxOwnedUnknown]", "DropIndexesRemovedFromProduct": false,
                    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                    "Indexes": [ { "Name": "[PK_IdxOwnedUnknown]", "PrimaryKey": true, "IndexColumns": "[Id]" } ] } ]
                """, indexOnly: indexOnly, dropUnknownIndexes: true);

            Assert.Multiple(() =>
            {
                Assert.That(Exists("IX_IdxOwnedUnknown_Val"), Is.True, "the product's own index is kept by the table's DropIndexesRemovedFromProduct: false");
                Assert.That(Exists("IX_IdxOwnedUnknown_Hand"), Is.False, "an index SchemaSmith never created is still unknown, and dropped");
            });
        }
        finally
        {
            cmd.CommandText = "DROP TABLE IF EXISTS dbo.IdxOwnedUnknown";
            cmd.ExecuteNonQuery();
        }
    }

    [OneTimeSetUp]
    public void Setup()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        // Phase 1 — quench the tables WITH their nonclustered index (creates + stamps ownership).
        var withIndex = """
            [
            {
                "Schema": "[dbo]", "Name": "[IdxSuppressed]",
                "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                "Indexes": [
                    { "Name": "[PK_IdxSuppressed]", "PrimaryKey": true, "IndexColumns": "[Id]" },
                    { "Name": "[IX_IdxSuppressed_Val]", "IndexColumns": "[Val]" }
                ]
            },
            {
                "Schema": "[dbo]", "Name": "[IdxControl]",
                "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                "Indexes": [
                    { "Name": "[PK_IdxControl]", "PrimaryKey": true, "IndexColumns": "[Id]" },
                    { "Name": "[IX_IdxControl_Val]", "IndexColumns": "[Val]" }
                ]
            }
            ]
            """;
        RunTableQuenchProc(cmd, withIndex);

        // Phase 2 — remove the nonclustered index from both. IdxSuppressed protects its own.
        var withoutIndex = """
            [
            {
                "Schema": "[dbo]", "Name": "[IdxSuppressed]",
                "DropIndexesRemovedFromProduct": false,
                "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                "Indexes": [ { "Name": "[PK_IdxSuppressed]", "PrimaryKey": true, "IndexColumns": "[Id]" } ]
            },
            {
                "Schema": "[dbo]", "Name": "[IdxControl]",
                "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Val]", "DataType": "INT", "Nullable": true } ],
                "Indexes": [ { "Name": "[PK_IdxControl]", "PrimaryKey": true, "IndexColumns": "[Id]" } ]
            }
            ]
            """;
        RunTableQuenchProc(cmd, withoutIndex);

        conn.Close();
    }
}
