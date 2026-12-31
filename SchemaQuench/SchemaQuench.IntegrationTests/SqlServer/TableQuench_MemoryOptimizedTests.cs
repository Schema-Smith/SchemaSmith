// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// SQL Server memory-optimized (Hekaton) tables (#J1). A distinct in-memory storage engine, so its indexes
// must be declared INLINE in the CREATE TABLE -- CREATE INDEX is rejected on such a table -- and
// MEMORY_OPTIMIZED / DURABILITY cannot be ALTERed at all, so a change is refused by name, like GraphType.
//
// This fixture owns a DEDICATED database: memory-optimized tables cannot be created on a CDC-enabled
// database (they add ALTER/DROP triggers the engine forbids), and the shared _mainDb has CDC turned on by
// its own tests. So a clean database is created, kindled, and given a MEMORY_OPTIMIZED_DATA filegroup here.
[Category("SqlServer")]
[Parallelizable(scope: ParallelScope.Self)]
public class TableQuench_MemoryOptimizedTests : BaseTableQuenchTests
{
    private string _db = null!;

    [OneTimeSetUp]
    public void CreateMemoryOptimizedDatabase()
    {
        _db = $"SchemaMemOpt_{Guid.NewGuid():N}"[..40];

        using var conn = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        cmd.CommandText = "SELECT CONVERT(INT, ISNULL(SERVERPROPERTY('IsXTPSupported'), 0))";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
            Assert.Ignore("This SQL Server edition does not support memory-optimized tables (IsXTPSupported = 0).");

        // Case-sensitive like the suite's own database, so a value compared exactly would show here too.
        cmd.CommandText = $"CREATE DATABASE [{_db}] COLLATE {Schema.IntegrationTests.SqlServer.ForeignCollation.For(cmd)}";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $@"
DECLARE @v_Path NVARCHAR(500) = (SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1) FROM sys.master_files WHERE database_id = DB_ID('{_db}') AND file_id = 1);
ALTER DATABASE [{_db}] ADD FILEGROUP [MOD_fg] CONTAINS MEMORY_OPTIMIZED_DATA;
EXEC('ALTER DATABASE [{_db}] ADD FILE (NAME = ''MOD_container'', FILENAME = ''' + @v_Path + 'MOD_container'') TO FILEGROUP [MOD_fg]');";
        cmd.ExecuteNonQuery();

        conn.ChangeDatabase(_db);
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer);
        conn.Close();
    }

    [OneTimeTearDown]
    public void DropMemoryOptimizedDatabase()
    {
        if (_db == null) return;
        try
        {
            using var conn = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _db);
        }
        catch (SqlException) { /* teardown must not mask an assertion */ }
    }

    // SQL Server refuses MERGE on a memory-optimized table in every mode, so delivery to one always failed. It now takes
    // separate UPDATE, INSERT and DELETE statements, with the SNAPSHOT hint a memory-optimized table needs inside an
    // explicit transaction -- run here both ways.
    [TestCase(false, TestName = "Delivery_ToAMemoryOptimizedTable_Merges")]
    [TestCase(true, TestName = "Delivery_ToAMemoryOptimizedTable_MergesInsideATransaction")]
    public void Delivery_ToAMemoryOptimizedTable(bool inTransaction)
    {
        var table = $"MoData_{Guid.NewGuid():N}"[..20];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CREATE TABLE dbo.[{table}] (Id INT NOT NULL PRIMARY KEY NONCLUSTERED, V NVARCHAR(20) NULL) WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_AND_DATA);";
        cmd.ExecuteNonQuery();
        try
        {
            cmd.CommandText = $"INSERT dbo.[{table}] (Id, V) VALUES (1, 'a'), (9, 'z');";
            cmd.ExecuteNonQuery();

            var script = MergeScriptHelper.BuildMergeScript(Platform.SqlServer, cmd, "dbo", table,
                @"[{""Id"":1,""V"":""b""},{""Id"":2,""V"":""c""}]", "[Id]",
                mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false, mergeFilter: null);
            using (var tx = inTransaction ? conn.BeginTransaction() : null)
            {
                cmd.Transaction = tx;
                cmd.CommandText = script;
                cmd.ExecuteNonQuery();
                tx?.Commit();
                cmd.Transaction = null;
            }

            cmd.CommandText = $"SELECT STRING_AGG(CONCAT(Id, ':', V), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.[{table}]";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("1:b,2:c"));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS dbo.[{table}]";
            cmd.ExecuteNonQuery();
        }
    }

    // An append-only ledger table refuses UPDATE and DELETE, so a merge carrying either failed. Delivery to one inserts
    // the rows it lacks and reports, without changing them, the rows that differ or would have been deleted.
    [Test]
    public void Delivery_ToAnAppendOnlyLedgerTable_InsertsAndWarns()
    {
        // A pattern character in the name must reach the log as written, not be read as a format specification.
        var table = $"Ledger%d_{Guid.NewGuid():N}"[..24];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = "SELECT CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), 4) AS INT)";
        if (Convert.ToInt32(cmd.ExecuteScalar()) < 16) Assert.Ignore("Ledger tables need SQL Server 2022.");
        cmd.CommandText = $"CREATE TABLE dbo.[{table}] (Id INT NOT NULL PRIMARY KEY, V NVARCHAR(20) NULL) WITH (LEDGER = ON (APPEND_ONLY = ON));";
        cmd.ExecuteNonQuery();
        // What the deploy log shows: SQL Server's messages raised with state 100.
        var messages = new List<string>();
        conn.InfoMessage += (_, e) => messages.AddRange(e.Errors.Cast<SqlError>().Where(m => m.State == 100).Select(m => m.Message));
        try
        {
            cmd.CommandText = $"INSERT dbo.[{table}] (Id, V) VALUES (1, 'a'), (9, 'z');";
            cmd.ExecuteNonQuery();

            cmd.CommandText = MergeScriptHelper.BuildMergeScript(Platform.SqlServer, cmd, "dbo", table,
                @"[{""Id"":1,""V"":""b""},{""Id"":2,""V"":""c""}]", "[Id]",
                mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false, mergeFilter: null);
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"SELECT STRING_AGG(CONCAT(Id, ':', V), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.[{table}]";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("1:a,2:c,9:z"), "new rows inserted, existing rows untouched");
            Assert.Multiple(() =>
            {
                Assert.That(messages, Has.Some.StartsWith("1 delivered rows differ").And.Contains(table), "the row that differs is counted in the log: " + string.Join(" | ", messages));
                Assert.That(messages, Has.Some.StartsWith("1 rows of the append-only ledger table").And.Contains(table), "and so is the row a delete would have removed");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS dbo.[{table}]";
            cmd.ExecuteNonQuery();
        }
    }

    private SqlConnection Open()
    {
        var conn = (SqlConnection)DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_db);
        return conn;
    }

    [Test]
    public void MemoryOptimizedTable_DeploysWithInlineIndexes_AndRoundTrips()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOProduct_{uid}";
        var table = $"MOTable_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product);

            var extracted = GenerateTable(cmd, table);
            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT is_memory_optimized FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1),
                    "the table must actually be memory-optimized -- an inline-index CREATE that silently fell "
                    + "back to a disk table would deploy green and be wrong");
                cmd.CommandText = $"SELECT durability_desc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("SCHEMA_AND_DATA"));

                cmd.CommandText = $@"SELECT hi.bucket_count FROM sys.hash_indexes hi WHERE hi.[object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1024),
                    "the hash PK must be created inline with its bucket count");

                cmd.CommandText = $@"SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{table}') AND [name] = 'IX_{table}_Val'";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "the secondary index must be created inline");

                Assert.That(extracted.MemoryOptimized, Is.True, "extraction must round-trip the memory-optimized flag");
                Assert.That(extracted.Durability, Is.EqualTo("SCHEMA_AND_DATA"));
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // Durability cannot be altered, so a value compared exactly would refuse the second deploy rather than rebuild. This
    // fixture's database is case-sensitive (ForeignCollation), where a lower-case declaration would show it.
    [Test]
    public void LowerCaseDurability_DeploysAndASecondDeployLeavesTheTableAlone()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOLowerDurability_{uid}";
        var table = $"MOLowerDurability_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "schema_only", bucketCount: 512), productName: product);
            cmd.CommandText = $"SELECT OBJECT_ID('dbo.{table}')";
            var created = cmd.ExecuteScalar();
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "schema_only", bucketCount: 512), productName: product);
            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT durability_desc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("SCHEMA_ONLY"));
                cmd.CommandText = $"SELECT OBJECT_ID('dbo.{table}')";
                Assert.That(cmd.ExecuteScalar(), Is.EqualTo(created), "the second deploy must not re-create the table");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void SchemaOnlyDurability_DeploysAndRoundTrips()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOSchemaOnlyProduct_{uid}";
        var table = $"MOSchemaOnlyTable_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_ONLY", bucketCount: 512), productName: product);
            var extracted = GenerateTable(cmd, table);
            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT durability_desc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("SCHEMA_ONLY"),
                    "SCHEMA_ONLY must reach the engine -- getting durability wrong silently changes whether "
                    + "the rows survive a restart");
                Assert.That(extracted.Durability, Is.EqualTo("SCHEMA_ONLY"));
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void RedeployingAMemoryOptimizedTable_IsANoOp()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOIdemProduct_{uid}";
        var table = $"MOIdemTable_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product);
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product),
                "an unchanged memory-optimized table must redeploy cleanly -- the inline indexes already "
                + "exist, so the ordinary index pass must find them present rather than trying CREATE INDEX");
            cmd.CommandText = $"SELECT is_memory_optimized FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // " DESC" was taken out of the middle of a name, so the key never equalled the deployed one and every later deploy was refused.
    [Test]
    public void AKeyColumnWithDescInsideItsName_DeploysTwice()
    {
        var table = $"MODesc_{Guid.NewGuid().ToString("N")[..8]}";
        var json = $$"""
            [ { "Schema": "[dbo]", "Name": "[{{table}}]", "MemoryOptimized": true, "Durability": "SCHEMA_AND_DATA",
              "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Ship DESCription]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[Id]" },
                           { "Name": "[IX_{{table}}]", "IndexColumns": "[Ship DESCription] DESC" } ] } ]
            """;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, json, productName: table);
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, json, productName: table));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    [Test]
    public void ChangingMemoryOptimizedOnADeployedTable_IsRefused()
    {
        // There is no ALTER TABLE ... SET (MEMORY_OPTIMIZED = ON/OFF) -- it is error 102 -- so converting a
        // table in either direction is impossible. The change is refused by name, like GraphType/Ledger.
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOConvertProduct_{uid}";
        var table = $"MOConvertTable_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithDiskTable(table), productName: product);

            var ex = Assert.Throws<SqlException>(() =>
                RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product));
            Assert.Multiple(() =>
            {
                Assert.That(ex!.Message, Does.Contain(table), "the refusal must name the table");
                Assert.That(ex.Message, Does.Contain("memory"), $"and the state it refuses to change. Got: '{ex.Message}'.");
                cmd.CommandText = $"SELECT is_memory_optimized FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0),
                    "and the table must NOT have been converted -- it stays the disk table it was");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void MemoryOptimizedTable_RemovedFromProduct_IsDroppedAndOwnershipPruned()
    {
        // A memory-optimized table's ownership lives in SchemaSmith.ProductOwnership (it cannot carry the
        // ProductName extended property). This proves the full ownership lifecycle works off that table:
        // the removed table is recognised as product-owned, dropped, AND its ownership row is pruned.
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MODropProduct_{uid}";
        var anchor = $"MOAnchor_{uid}";   // a regular table keeps dbo in #SchemaList after the mem-opt table is removed
        var mo = $"MODrop_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, TwoTablePackage(anchor, mo, preventDrop: false), productName: product);
            cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "deploy must record ownership for the mem-opt table");

            RunTableQuenchProc(cmd, AnchorOnlyPackage(anchor), productName: product, dropTablesRemovedFromProduct: true);

            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT OBJECT_ID('dbo.{mo}')";
                Assert.That(cmd.ExecuteScalar(), Is.EqualTo(DBNull.Value),
                    "a mem-opt table removed from the product must be dropped -- proving ProductOwnership scoped it as owned");
                cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}'";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0),
                    "and its ownership row must be pruned -- a stale row would resurrect the table as 'removed' every later deploy");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{mo}]; DROP TABLE IF EXISTS [dbo].[{anchor}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // The table's record holds 100 characters of the product's name, so whose table it is cannot be told for certain.
    [Test]
    public void AMemoryOptimizedTableOfAProductWithALongName_StaysWhenRemoved_AndTheLogNamesIt()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOLong_{uid}_{new string('p', 100)}";
        var anchor = $"MOLongAnchor_{uid}";
        var mo = $"MOLong_{uid}";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        var said = new System.Text.StringBuilder();
        void Listen(object sender, SqlInfoMessageEventArgs e) => said.AppendLine(e.Message);

        try
        {
            RunTableQuenchProc(cmd, TwoTablePackage(anchor, mo, preventDrop: false), productName: product);
            conn.InfoMessage += Listen;
            RunTableQuenchProc(cmd, AnchorOnlyPackage(anchor), productName: product, dropTablesRemovedFromProduct: true);

            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT OBJECT_ID('dbo.{mo}')";
                Assert.That(cmd.ExecuteScalar(), Is.Not.EqualTo(DBNull.Value));
                Assert.That(said.ToString(), Does.Contain("Kept table").And.Contain(mo));
            });
        }
        finally
        {
            conn.InfoMessage -= Listen;
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{mo}]; DROP TABLE IF EXISTS [dbo].[{anchor}];";
            cmd.ExecuteNonQuery();
        }
    }

    [Test]
    public void MemoryOptimizedTable_ProtectedByPreventDrop_SurvivesRemoval()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOKeepProduct_{uid}";
        var anchor = $"MOKeepAnchor_{uid}";
        var mo = $"MOKeep_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, TwoTablePackage(anchor, mo, preventDrop: true), productName: product);
            RunTableQuenchProc(cmd, AnchorOnlyPackage(anchor), productName: product, dropTablesRemovedFromProduct: true);

            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT OBJECT_ID('dbo.{mo}')";
                Assert.That(cmd.ExecuteScalar(), Is.Not.EqualTo(DBNull.Value),
                    "PreventDrop must protect the mem-opt table from drop-by-absence, exactly as it does an extended-property-tracked table");
                cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}'";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1),
                    "and the ownership row survives, because the table still exists (the prune keys off catalog existence)");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{mo}]; DROP TABLE IF EXISTS [dbo].[{anchor}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void MemoryOptimizedTable_OwnedByAnotherProduct_IsRefused()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var productA = $"MOOwnerA_{uid}";
        var productB = $"MOOwnerB_{uid}";
        var mo = $"MOOwned_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(mo, "SCHEMA_AND_DATA", bucketCount: 1024), productName: productA);

            var ex = Assert.Throws<SqlException>(() =>
                RunTableQuenchProc(cmd, WithMemoryOptimizedTable(mo, "SCHEMA_AND_DATA", bucketCount: 1024), productName: productB));
            Assert.That(ex!.Message, Does.Contain("owned by another product"),
                "the ownership row folded in from ProductOwnership must make the cross-product guard fire for a mem-opt table too");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{mo}]; DELETE FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}';";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // The ownership row is beside the table, not on it, so it outlived a table dropped by hand and refused the next product.
    [Test]
    public void MemoryOptimizedTable_DroppedByHand_IsFreeForAnotherProduct()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var productA = $"MOGoneA_{uid}";
        var productB = $"MOGoneB_{uid}";
        var mo = $"MOGone_{uid}";
        var disk = $$"""[ { "Schema": "[dbo]", "Name": "[{{mo}}]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ] } ]""";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(mo, "SCHEMA_AND_DATA", bucketCount: 1024), productName: productA);
            cmd.CommandText = $"DROP TABLE [dbo].[{mo}]";
            cmd.ExecuteNonQuery();

            var said = new System.Collections.Generic.List<string>();
            conn.InfoMessage += (_, e) => said.Add(e.Message);
            // As a disk table: its own mark is an extended property, so a row left behind would refuse the second deploy.
            RunTableQuenchProc(cmd, disk, productName: productB);
            Assert.That(string.Join("\n", said), Does.Contain($"[{mo}] no longer exists: creating it clears the ownership record of product [{productA}]"));
            RunTableQuenchProc(cmd, disk, productName: productB);

            cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.Zero, "the dropped table's row is gone");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{mo}]; DELETE FROM SchemaSmith.ProductOwnership WHERE [TableName] = '{mo}';";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void ChangingBucketCountOnADeployedMemoryOptimizedTable_IsRefused()
    {
        // Memory-optimized inline indexes cannot be dropped/recreated by SchemaSmith's ordinary index
        // convergence (CREATE/DROP INDEX is rejected on a memory-optimized table), so a bucket-count
        // change cannot be applied. Rather than silently ignore the declared change, SchemaSmith refuses
        // it by name -- consistent with the MemoryOptimized/Durability refusals. Migrate by recreating.
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOBucketProduct_{uid}";
        var table = $"MOBucket_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;

        try
        {
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product);

            var ex = Assert.Throws<SqlException>(() =>
                RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 4096), productName: product));
            Assert.Multiple(() =>
            {
                Assert.That(ex!.Message, Does.Contain(table), "the refusal must name the table");
                Assert.That(ex.Message, Does.Contain("bucket count").IgnoreCase.Or.Contain("inline index"),
                    $"and say why. Got: '{ex.Message}'.");
                cmd.CommandText = $"SELECT hi.bucket_count FROM sys.hash_indexes hi WHERE hi.[object_id] = OBJECT_ID('dbo.{table}')";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1024),
                    "and the deployed bucket count is unchanged -- nothing was altered");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // CREATE INDEX is refused on a memory-optimized table; ALTER TABLE ... ADD INDEX is not. A deploy stopped after it took
    // an index off for a column change leaves the table without it, so the next one has to be able to add it.
    [Test]
    public void AnIndexMissingFromADeployedMemoryOptimizedTable_IsAdded()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOAddIx_{uid}";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, OneIndexMemOptTable(table), productName: $"MOAddIx_{uid}");
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: $"MOAddIx_{uid}");
            Assert.That(Indexes(cmd, table), Is.EqualTo($"IX_{table}_Val NONCLUSTERED (Val), PK_{table} NONCLUSTERED HASH unique primary key (Id)"));

            var removed = Assert.Throws<SqlException>(() => RunTableQuenchProc(cmd, OneIndexMemOptTable(table), productName: $"MOAddIx_{uid}"));
            Assert.That(removed!.Message, Does.Contain(table).And.Contain("a removed index"), "an index the package no longer declares is still refused");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // In capitals because this database keeps case apart. The DESC inside the name was read as the key's direction, so the declared index never matched the deployed one.
    [TestCase("[Ship DESCRIPTION]")]
    [TestCase("[Ship DESCRIPTION] DESC")]
    public void AnIndexOnAColumnWhoseNameHoldsDesc_RedeploysUnchanged(string key)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MODescIx_{uid}";
        var json = OneIndexMemOptTable(table)
            .Replace("""{ "Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true }""", """{ "Name": "[Ship DESCRIPTION]", "DataType": "INT", "Nullable": false }""")
            .Replace("\"BucketCount\": 1024 }", $"\"BucketCount\": 1024 }}, {{ \"Name\": \"[IX_{table}]\", \"IndexColumns\": \"{key}\" }}");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, json, productName: $"MODescIx_{uid}");
            var deployed = Indexes(cmd, table);
            Assert.That(deployed, Does.Contain("Ship DESCRIPTION"), "setup: the index is there");
            RunTableQuenchProc(cmd, json, productName: $"MODescIx_{uid}");
            Assert.That(Indexes(cmd, table), Is.EqualTo(deployed));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // This database keeps case apart, so Val and val are two columns; the change was read as none and then failed inside the engine.
    [Test]
    public void AnIndexMovedToAColumnThatDiffersOnlyInCase_IsRefusedByName()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOCaseIx_{uid}";
        string On(string column) => OneIndexMemOptTable(table)
            .Replace("""{ "Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true }""",
                """{ "Name": "[Val]", "DataType": "INT", "Nullable": false }, { "Name": "[val]", "DataType": "INT", "Nullable": false }""")
            .Replace("\"BucketCount\": 1024 }", $"\"BucketCount\": 1024 }}, {{ \"Name\": \"[IX_{table}]\", \"IndexColumns\": \"[{column}]\" }}");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, On("Val"), productName: $"MOCaseIx_{uid}");
            RunTableQuenchProc(cmd, On("Val"), productName: $"MOCaseIx_{uid}");
            var refusal = Assert.Throws<SqlException>(() => RunTableQuenchProc(cmd, On("val"), productName: $"MOCaseIx_{uid}"));
            Assert.That(refusal!.Message, Does.Contain(table).And.Contain("inline index"));
            Assert.That(Indexes(cmd, table), Does.Contain("(Val)"));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // SQL Server alters an indexed column only once its indexes are gone, and takes neither DROP INDEX nor CREATE INDEX on a
    // memory-optimized table. The indexes failed the deploy; the unique constraint came off and could not be put back.
    [Test]
    public void ChangingTheTypeOfIndexedColumnsOnAMemoryOptimizedTable_KeepsTheIndexesAndTheRows()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOType_{uid}";
        // OnlineApply is Prefer: nothing here can run online, and the record must not say it did.
        string Package(string type) => IndexedMemOptTable(table, "INT", type, "SCHEMA_AND_DATA", columnStore: true).Replace("\"MemoryOptimized\"", "\"OnlineApply\": \"Prefer\", \"MemoryOptimized\"");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, Package("INT"), productName: $"MOType_{uid}");
            var before = Indexes(cmd, table);
            Assert.That(before.Split("), "), Has.Length.EqualTo(4), "setup: a primary key, a hash index, a unique constraint and a columnstore index: " + before);
            cmd.CommandText = $"INSERT dbo.[{table}] (Id, R, U) VALUES (1, 1, 1), (2, 2, 2)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = "DELETE SchemaSmith.ChangeAudit WHERE SessionId = @@SPID";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, Package("BIGINT"), productName: $"MOType_{uid}", whatIf: true);
            Assert.That(ColumnTypes(cmd, table), Is.EqualTo("Id int, R int, U int"), "a preview changes nothing");
            cmd.CommandText = "SELECT CONCAT(SUM(CASE ActionType WHEN 'wouldDrop' THEN 1 ELSE 0 END), ' dropped, ', SUM(CASE ActionType WHEN 'wouldCreate' THEN 1 ELSE 0 END), ' created, ', SUM(CASE Mode WHEN 'online' THEN 1 ELSE 0 END), ' online') FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ObjectType IN ('index', 'constraint')";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo("3 dropped, 3 created, 0 online"), "and lists every index over a changing column, the columnstore included");

            RunTableQuenchProc(cmd, Package("BIGINT"), productName: $"MOType_{uid}");
            Assert.Multiple(() =>
            {
                Assert.That(ColumnTypes(cmd, table), Is.EqualTo("Id int, R bigint, U bigint"));
                Assert.That(Indexes(cmd, table), Is.EqualTo(before));
                cmd.CommandText = $"SELECT STRING_AGG(CONCAT(Id, ':', R, U), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.[{table}]";
                Assert.That(cmd.ExecuteScalar(), Is.EqualTo("1:11,2:22"));
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // A changed unique key is replaced in one transaction elsewhere, which SQL Server refuses here (12331).
    [Test]
    public void ReorderingAUniqueConstraintOnAMemoryOptimizedTable_Deploys()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOOrder_{uid}";
        string Package(string columns) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{table}}]", "MemoryOptimized": true,
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[A]", "DataType": "INT", "Nullable": false } ],
    "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[Id]" },
                 { "Name": "[UQ_{{table}}]", "Unique": true, "UniqueConstraint": true, "IndexColumns": "{{columns}}" } ] } ]
""";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, Package("[A],[Id]"), productName: $"MOOrder_{uid}");
            RunTableQuenchProc(cmd, Package("[Id],[A]"), productName: $"MOOrder_{uid}");
            Assert.That(Indexes(cmd, table), Does.EndWith($"UQ_{table} NONCLUSTERED unique constraint (Id,A)"));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // SQL Server alters no memory-optimized table inside a transaction, so that table changes outside the one the others have.
    [TestCase(false)]
    [TestCase(true)]
    public void AColumnChangeBesideAMemoryOptimizedTable_IsStillOneTransaction(bool rowsCollide)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        string inMemory = $"MOBeside_{uid}", onDisk = $"Disk_{uid}";
        string Package(string type, string flag) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{inMemory}}]", "MemoryOptimized": true, "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[F]", "DataType": "{{flag}}", "Nullable": false } ],
    "Indexes": [ { "Name": "[PK_{{inMemory}}]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[Id]" } ] },
  { "Schema": "[dbo]", "Name": "[{{onDisk}}]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[At]", "DataType": "{{type}}", "Nullable": false } ],
    "Indexes": [ { "Name": "[PK_{{onDisk}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id],[At]" } ] } ]
""";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        string TypeOf(string table, string column)
        {
            cmd.CommandText = $"SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.[{table}]') AND name = '{column}'";
            return cmd.ExecuteScalar()?.ToString();
        }
        try
        {
            RunTableQuenchProc(cmd, Package("DATETIME2(7)", "INT"), productName: $"MOBeside_{uid}");
            cmd.CommandText = $"CREATE UNIQUE INDEX [by hand] ON dbo.[{onDisk}] (At); INSERT dbo.[{onDisk}] VALUES (1, '2026-01-01 10:00'), (2, '2026-01-0{(rowsCollide ? 1 : 2)} 11:00')";
            cmd.ExecuteNonQuery();
            var before = Indexes(cmd, onDisk);

            var refused = Assert.Catch(() =>
            {
                RunTableQuenchProc(cmd, Package("DATE", "BIGINT"), productName: $"MOBeside_{uid}");
                throw new InvalidOperationException("deployed");
            });
            Assert.Multiple(() =>
            {
                Assert.That(refused.Message, rowsCollide ? Does.Contain("duplicate key") : Is.EqualTo("deployed"));
                Assert.That(TypeOf(inMemory, "F"), Is.EqualTo("bigint"));
                Assert.That(TypeOf(onDisk, "At"), Is.EqualTo(rowsCollide ? "datetime2" : "date"));
                Assert.That(before, Does.Contain("by hand").And.Contain("PK_"), "set-up");
                Assert.That(Indexes(cmd, onDisk), Is.EqualTo(before));
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{inMemory}], [dbo].[{onDisk}];";
            cmd.ExecuteNonQuery();
        }
    }

    // SQL Server drops neither the primary key of a durable memory-optimized table (41321) nor any table's last index (41327),
    // so nothing can change a column under one. The refusal comes before the other indexes are touched, in a preview too.
    [TestCase("SCHEMA_AND_DATA", true, "its primary key")]
    [TestCase("SCHEMA_ONLY", false, "its only index")]
    [TestCase("SCHEMA_ONLY", true, "one of its indexes, which would all have to go")]
    public void ChangingAColumnUnderAnIndexSqlServerWillNotDrop_IsRefusedBeforeAnyChange(string durability, bool otherIndexes, string named)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOKey_{uid}";
        string Package(string type) => otherIndexes ? IndexedMemOptTable(table, type, type, durability, columnStore: false) : OnlyIndexMemOptTable(table, type);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, Package("INT"), productName: $"MOKey_{uid}");
            var before = Indexes(cmd, table) + " | " + ColumnTypes(cmd, table);
            foreach (var whatIf in new[] { true, false })
            {
                var ex = Assert.Throws<SqlException>(() => RunTableQuenchProc(cmd, Package("BIGINT"), productName: $"MOKey_{uid}", whatIf: whatIf));
                Assert.That(ex!.Message, Does.Contain($"[{table}]").And.Contain($"whose definition changes, is in {named}"));
                Assert.That(Indexes(cmd, table) + " | " + ColumnTypes(cmd, table), Is.EqualTo(before));
            }
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // A SCHEMA_ONLY table may be without its primary key while another index is left.
    [Test]
    public void ChangingAPrimaryKeyColumnOfASchemaOnlyTableWithAnotherIndex_Deploys()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOPk_{uid}";
        string Package(string type) => IndexedMemOptTable(table, type, "INT", "SCHEMA_ONLY", columnStore: false);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            RunTableQuenchProc(cmd, Package("INT"), productName: $"MOPk_{uid}");
            var before = Indexes(cmd, table);
            RunTableQuenchProc(cmd, Package("BIGINT"), productName: $"MOPk_{uid}");
            Assert.That(ColumnTypes(cmd, table), Does.StartWith("Id bigint, "));
            Assert.That(Indexes(cmd, table), Is.EqualTo(before));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // The index-only quench has its own copies of the index statements, one for each encoding.
    [TestCase(false)]
    [TestCase(true)]
    public void IndexOnlyQuench_AddsAndChangesIndexesOnAMemoryOptimizedTable(bool xml)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOIdx_{uid}";
        string Package(string columns) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{table}}]",
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[Id]" },
      { "Name": "[IX_{{table}}]", "IndexColumns": "{{columns}}" },
      { "Name": "[UQ_{{table}}]", "Unique": true, "UniqueConstraint": true, "IndexColumns": "[B]", "BucketCount": 64 } ] } ]
""";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            if (xml) ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, encoding: IngestEncoding.Xml);
            cmd.CommandText = $"CREATE TABLE dbo.[{table}] (Id INT NOT NULL CONSTRAINT [PK_{table}] PRIMARY KEY NONCLUSTERED, A INT NOT NULL, B INT NOT NULL) WITH (MEMORY_OPTIMIZED = ON)";
            cmd.ExecuteNonQuery();
            foreach (var columns in new[] { "[A]", "[A],[B]" })
            {
                RunTableQuenchProc(cmd, xml ? ModelXmlSerializer.ToIngestXml(Package(columns), "Tables", "Table") : Package(columns), indexOnly: true, productName: $"MOIdx_{uid}");
                Assert.That(Indexes(cmd, table), Is.EqualTo($"IX_{table} NONCLUSTERED ({columns.Replace("[", "").Replace("]", "")}), PK_{table} NONCLUSTERED unique primary key (Id), UQ_{table} NONCLUSTERED HASH unique constraint (B)"));
            }
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
            if (xml) ForgeKindler.KindleTheForge(cmd, Platform.SqlServer);
        }
    }

    // Every index of the table with its kind and key columns, in name order.
    private static string Indexes(IDbCommand cmd, string table)
    {
        cmd.CommandText = $@"
SELECT STRING_AGG(CAST(CONCAT(i.[name] COLLATE DATABASE_DEFAULT, ' ', i.[type_desc] COLLATE DATABASE_DEFAULT,
         CASE WHEN i.is_unique = 1 THEN ' unique' END, CASE WHEN i.is_primary_key = 1 THEN ' primary key' WHEN i.is_unique_constraint = 1 THEN ' constraint' END,
         ' (', CASE WHEN i.[type] <> 5 THEN k.[Cols] END, ')') AS NVARCHAR(MAX)), ', ') WITHIN GROUP (ORDER BY i.[name] COLLATE DATABASE_DEFAULT)
  FROM sys.indexes i
  CROSS APPLY (SELECT [Cols] = STUFF((SELECT ',' + COL_NAME(c.[object_id], c.column_id) FROM sys.index_columns c
                                       WHERE c.[object_id] = i.[object_id] AND c.index_id = i.index_id ORDER BY c.key_ordinal FOR XML PATH('')), 1, 1, '')) k
 WHERE i.[object_id] = OBJECT_ID('dbo.[{table}]') AND i.[type] <> 0";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static string ColumnTypes(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"SELECT STRING_AGG(CONCAT([name] COLLATE DATABASE_DEFAULT, ' ', TYPE_NAME(user_type_id) COLLATE DATABASE_DEFAULT), ', ') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.[{table}]')";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static string IndexedMemOptTable(string table, string keyType, string type, string durability, bool columnStore) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{table}}]", "MemoryOptimized": true, "Durability": "{{durability}}",
    "Columns": [
      { "Name": "[Id]", "DataType": "{{keyType}}", "Nullable": false },
      { "Name": "[R]", "DataType": "{{type}}", "Nullable": false },
      { "Name": "[U]", "DataType": "{{type}}", "Nullable": false } ],
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[Id]" },
      { "Name": "[IR_{{table}}]", "IndexColumns": "[R]", "BucketCount": 64 },
      {{(columnStore ? $$"""{ "Name": "[CS_{{table}}]", "ColumnStore": true, "Clustered": true },""" : "")}}
      { "Name": "[UQ_{{table}}]", "Unique": true, "UniqueConstraint": true, "IndexColumns": "[U]" } ] } ]
""";

    private static string OnlyIndexMemOptTable(string table, string type) => $$"""
[ { "Schema": "[dbo]", "Name": "[{{table}}]", "MemoryOptimized": true, "Durability": "SCHEMA_ONLY",
    "Columns": [ { "Name": "[Id]", "DataType": "{{type}}", "Nullable": false } ],
    "Indexes": [ { "Name": "[IX_{{table}}]", "IndexColumns": "[Id]" } ] } ]
""";

    // A security policy comes off and back in one transaction with the column changes, but SQL Server alters no
    // memory-optimized table inside one, so a template that has both must still deploy, and says what can be read meanwhile.
    [Test]
    public void AColumnUnderASecurityPolicy_ChangesBesideAMemoryOptimizedTable()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        string disk = $"PolDisk_{uid}", mo = $"PolMo_{uid}";
        string Package(string type) => ("[" + WithDiskTable(disk).Trim('[', ']', '\r', '\n') + "," + OneIndexMemOptTable(mo).Trim('[', ']', '\r', '\n') + "]")
            .Replace("NVARCHAR(50)", type);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        void Exec(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        try
        {
            RunTableQuenchProc(cmd, Package("NVARCHAR(50)"), productName: $"Pol_{uid}");
            Exec($"CREATE FUNCTION dbo.fn_{uid}(@v NVARCHAR(100)) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @v IS NOT NULL");
            Exec($"CREATE SECURITY POLICY dbo.pol_{uid} ADD FILTER PREDICATE dbo.fn_{uid}(Val) ON dbo.[{disk}] WITH (STATE = ON, SCHEMABINDING = ON)");

            var warnings = new List<string>();
            conn.InfoMessage += (_, e) => warnings.AddRange(e.Message.Split('\n').Where(m => m.TrimStart().StartsWith("WARNING:", StringComparison.Ordinal)));
            List<string> WarningsOf(string type, bool whatIf)
            {
                warnings.Clear();
                RunTableQuenchProc(cmd, Package(type), productName: $"Pol_{uid}", whatIf: whatIf);
                return warnings.ToList();
            }

            var preview = WarningsOf("NVARCHAR(100)", whatIf: true);
            var deploy = WarningsOf("NVARCHAR(100)", whatIf: false);

            cmd.CommandText = $"SELECT CONCAT(COL_LENGTH('dbo.{disk}', 'Val'), ' ', COL_LENGTH('dbo.{mo}', 'Val'), ' ', (SELECT COUNT(*) FROM sys.security_policies WHERE [name] = 'pol_{uid}' AND is_enabled = 1))";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo("200 200 1"), "both columns changed, and the policy is in force");
            Assert.That(preview, Has.Count.EqualTo(1).And.Some.Contains($"Security policy [dbo].[pol_{uid}] would be off while the columns change"), "the preview warns");
            Assert.That(deploy, Has.Count.EqualTo(1).And.Some.Contains($"Security policy [dbo].[pol_{uid}] is off while the columns change"), "the deploy warns");

            var unchanged = WarningsOf("NVARCHAR(100)", whatIf: false);
            Exec($"ALTER SECURITY POLICY dbo.pol_{uid} WITH (STATE = OFF)");
            var disabled = WarningsOf("NVARCHAR(200)", whatIf: false);
            Assert.That(unchanged, Is.Empty, "no column changes, so the policy stays on");
            Assert.That(disabled, Is.Empty, "a disabled policy hides nothing");
        }
        finally
        {
            Exec($"DROP SECURITY POLICY IF EXISTS dbo.pol_{uid}");
            Exec($"DROP FUNCTION IF EXISTS dbo.fn_{uid}");
            Exec($"DROP TABLE IF EXISTS dbo.[{disk}], dbo.[{mo}]");
        }
    }

    // #927. With a memory-optimized table in the template the replacement has no transaction to put the column back, so the
    // refusal before the drop is all there is.
    [TestCase(false)]
    [TestCase(true)]
    public void AComputedColumnMadeNotNullWithoutADefault_IsRefusedBeforeTheDrop_WithAMemoryOptimizedTableInTheTemplate(bool onTheMemoryOptimizedTable)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        string disk = $"RepDisk_{uid}", mo = $"RepMo_{uid}", changed = onTheMemoryOptimizedTable ? mo : disk;
        const string plain = "\"Name\": \"[Val]\", \"DataType\": \"NVARCHAR(50)\",  \"Nullable\": true";
        string Package(string val)
        {
            string With(string json) => System.Text.RegularExpressions.Regex.Replace(json, "\"Name\": \"\\[Val\\]\"[^}]*", val + " ");
            string diskJson = WithDiskTable(disk), moJson = OneIndexMemOptTable(mo);
            if (onTheMemoryOptimizedTable) moJson = With(moJson); else diskJson = With(diskJson);
            return "[" + diskJson.Trim('[', ']', '\r', '\n') + "," + moJson.Trim('[', ']', '\r', '\n') + "]";
        }

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        if (onTheMemoryOptimizedTable)
        {
            cmd.CommandText = "SELECT SchemaSmith.fn_ServerMajorVersion()";
            if (Convert.ToInt32(cmd.ExecuteScalar()) < 14) Assert.Ignore("A memory-optimized table takes a computed column from SQL Server 2017.");
        }

        try
        {
            RunTableQuenchProc(cmd, Package("\"Name\": \"[Val]\", \"ComputedExpression\": \"[Id]*(2)\""), productName: $"Rep_{uid}");
            cmd.CommandText = $"INSERT dbo.[{changed}] (Id) VALUES (1)";
            cmd.ExecuteNonQuery();

            foreach (var whatIf in new[] { true, false })
            {
                var refused = Assert.Catch<SqlException>(() => RunTableQuenchProc(cmd, Package(plain.Replace("true", "false")), productName: $"Rep_{uid}", whatIf: whatIf));
                Assert.That(refused!.Message, Does.Contain($"[dbo].[{changed}].[Val]").And.Contain("without a Default"), $"whatIf {whatIf}");
                cmd.CommandText = $"SELECT [Val] FROM dbo.[{changed}]";
                Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(2), "the computed column is still there");
            }
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS dbo.[{disk}], dbo.[{mo}]";
            cmd.ExecuteNonQuery();
        }
    }

    // #929. SQL Server alters no memory-optimized table inside a transaction, so the expression is tried under another name
    // while the column and its values are still there. One that reads the column itself passes that trial and stops the drop.
    [TestCase("[no_such]*(2)", "no_such")]
    [TestCase("[Val]+N'x'", "Val")]
    public void AnOrdinaryColumnMadeComputedWithARefusedExpression_KeepsItsValues_OnAMemoryOptimizedTable(string expression, string named)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var mo = $"RepMo_{uid}";
        string With(string val) => System.Text.RegularExpressions.Regex.Replace(OneIndexMemOptTable(mo), "\"Name\": \"\\[Val\\]\"[^}]*", $"\"Name\": \"[Val]\", {val} ");
        string Computed(string expression) => With($"\"ComputedExpression\": \"{expression}\"");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = "SELECT SchemaSmith.fn_ServerMajorVersion()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) < 14) Assert.Ignore("A memory-optimized table takes a computed column from SQL Server 2017.");

        object Read(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        var columns = $"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{mo}')";
        try
        {
            RunTableQuenchProc(cmd, With("\"DataType\": \"NVARCHAR(50)\", \"Nullable\": true, \"Default\": \"N'none'\""), productName: $"Rep_{uid}");
            cmd.CommandText = $"INSERT dbo.[{mo}] (Id, Val) VALUES (1, N'kept')";
            cmd.ExecuteNonQuery();
            var before = Convert.ToInt32(Read(columns));

            var refused = Assert.Catch<SqlException>(() => RunTableQuenchProc(cmd, Computed(expression), productName: $"Rep_{uid}"));
            Assert.Multiple(() =>
            {
                Assert.That(refused!.Message, Does.Contain(named));
                Assert.That(Convert.ToInt32(Read(columns)), Is.EqualTo(before), "the trial column is gone again, and no other");
            });
            Assert.That(Read($"SELECT [Val] FROM dbo.[{mo}]"), Is.EqualTo("kept"));
            Assert.That(Read($"SELECT COUNT(*) FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID('dbo.{mo}')"), Is.EqualTo(1), "and its default");

            RunTableQuenchProc(cmd, Computed("[Id]*(2)"), productName: $"Rep_{uid}");
            Assert.That(Convert.ToInt32(Read($"SELECT [Val] FROM dbo.[{mo}]")), Is.EqualTo(2), "the corrected expression deploys");
            Assert.That(Convert.ToInt32(Read(columns)), Is.EqualTo(before));
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS dbo.[{mo}]";
            cmd.ExecuteNonQuery();
        }
    }

    // Without the transaction a killed deploy leaves the policy off, so the next one creates it again from the record the
    // first kept, but not while the deploy that took it off is still running.
    [Test]
    public void APolicyLeftOffByAKilledDeployBesideAMemoryOptimizedTable_IsCreatedAgainByTheNext()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        string disk = $"KilDisk_{uid}", held = $"KilHeld_{uid}", mo = $"KilMo_{uid}", product = $"Kil_{uid}";
        static string One(string json) => json.Trim('[', ']', '\r', '\n');
        string Package(string type) => $"[{One(WithDiskTable(disk))},{One(WithDiskTable(held))},{One(OneIndexMemOptTable(mo))}]".Replace("NVARCHAR(50)", type);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        void Exec(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        string State()
        {
            cmd.CommandText = $"SELECT CONCAT((SELECT COUNT(*) FROM sys.security_policies WHERE [name] = 'pol_{uid}' AND is_enabled = 1), ' in force, ', (SELECT COUNT(*) FROM SchemaSmith.SetAsideSecurityPolicies), ' recorded')";
            return (string)cmd.ExecuteScalar();
        }
        try
        {
            RunTableQuenchProc(cmd, Package("NVARCHAR(50)"), productName: product);
            Exec($"CREATE FUNCTION dbo.fn_{uid}(@v NVARCHAR(100)) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @v IS NOT NULL");
            Exec($"CREATE SECURITY POLICY dbo.pol_{uid} ADD FILTER PREDICATE dbo.fn_{uid}(Val) ON dbo.[{disk}] WITH (STATE = ON, SCHEMABINDING = ON)");

            using (var holder = Open())
            using (var deployer = Open())
            using (var hold = holder.BeginTransaction())
            {
                using (var read = holder.CreateCommand())
                {
                    read.Transaction = hold;
                    read.CommandText = $"SELECT COUNT(*) FROM dbo.[{held}] WITH (HOLDLOCK, TABLOCK)";
                    read.ExecuteScalar();
                }
                var stopped = Task.Run(() =>
                {
                    using var deploy = deployer.CreateCommand();
                    deploy.CommandTimeout = 300;
                    RunTableQuenchProc(deploy, Package("NVARCHAR(100)"), productName: product);
                });
                cmd.CommandText = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {deployer.ServerProcessId} AND blocking_session_id = {holder.ServerProcessId}";
                Assert.That(() => Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1).After(90).Seconds.PollEvery(100).MilliSeconds, "setup: the deploy waits for the held table");

                Exec("EXEC SchemaSmith.RestoreSetAsidePolicies");
                Assert.That(State(), Is.EqualTo("0 in force, 1 recorded"), "a running deploy's policy is left to it");

                ServerSession.End(cmd, Platform.SqlServer, deployer.ServerProcessId);
                Assert.That(() => stopped.GetAwaiter().GetResult(), Throws.InstanceOf<Exception>());
                hold.Rollback();
            }

            RunTableQuenchProc(cmd, Package("NVARCHAR(50)"), productName: product, whatIf: true);
            Assert.That(State(), Is.EqualTo("0 in force, 1 recorded"), "a preview creates nothing");

            RunTableQuenchProc(cmd, Package("NVARCHAR(100)"), productName: product);
            Assert.That(State(), Is.EqualTo("1 in force, 0 recorded"));
        }
        finally
        {
            Exec("DELETE FROM SchemaSmith.SetAsideSecurityPolicies");
            Exec($"DROP SECURITY POLICY IF EXISTS dbo.pol_{uid}");
            Exec($"DROP FUNCTION IF EXISTS dbo.fn_{uid}");
            Exec($"DROP TABLE IF EXISTS dbo.[{disk}], dbo.[{held}], dbo.[{mo}]");
        }
    }

    // ---- package builders -----------------------------------------------------

    private static string TwoTablePackage(string anchor, string mo, bool preventDrop) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{anchor}}]",
    "Columns": [
      { "Name": "[Id]", "DataType": "INT", "Nullable": false }
    ],
    "Indexes": [
      { "Name": "[PK_{{anchor}}]", "PrimaryKey": true, "IndexColumns": "[Id]" }
    ]
  },
  {
    "Schema": "[dbo]",
    "Name": "[{{mo}}]",
    "MemoryOptimized": true,
    "Durability": "SCHEMA_AND_DATA",
    "PreventDrop": {{(preventDrop ? "true" : "false")}},
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT",         "Nullable": false },
      { "Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true }
    ],
    "Indexes": [
      { "Name": "[PK_{{mo}}]", "PrimaryKey": true, "IndexColumns": "[Id]", "BucketCount": 1024 }
    ]
  }
]
""";

    private static string AnchorOnlyPackage(string anchor) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{anchor}}]",
    "Columns": [
      { "Name": "[Id]", "DataType": "INT", "Nullable": false }
    ],
    "Indexes": [
      { "Name": "[PK_{{anchor}}]", "PrimaryKey": true, "IndexColumns": "[Id]" }
    ]
  }
]
""";

    private static string WithDiskTable(string table) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT",          "Nullable": false },
      { "Name": "[Val]", "DataType": "NVARCHAR(50)",  "Nullable": true }
    ],
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "IndexColumns": "[Id]" }
    ]
  }
]
""";

    // SS-125. 2014's In-Memory OLTP takes no foreign key, CHECK, UNIQUE or (max) column on a memory-optimized table (2016)
    // and no computed column (2017), and cannot alter one afterwards. Only an Enterprise 2014 can host the table at all
    // (Express refuses it with 534, probed), so the gate runs here under the version override, before any DDL, and the
    // server never sees the statement.
    [TestCase(12, new[] { "foreign keys", "CHECK constraints", "UNIQUE indexes or constraints", "max-length columns", "computed columns" })]
    [TestCase(13, new[] { "computed columns" })]
    public void AMemoryOptimizedTableDeclaringWhatTheVersionLacks_IsRefusedByName(int major, string[] named)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOGateProduct_{uid}";
        var table = $"MOGate_{uid}";
        var json = $$"""
[
  { "Schema": "[dbo]", "Name": "[{{table}}_P]", "MemoryOptimized": true, "Durability": "SCHEMA_AND_DATA",
    "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ],
    "Indexes": [ { "Name": "[PK_{{table}}_P]", "PrimaryKey": true, "IndexColumns": "[Id]" } ] },
  { "Schema": "[dbo]", "Name": "[{{table}}]", "MemoryOptimized": true, "Durability": "SCHEMA_AND_DATA",
    "Columns": [
      { "Name": "[Id]", "DataType": "INT", "Nullable": false },
      { "Name": "[ParentId]", "DataType": "INT", "Nullable": false },
      { "Name": "[Code]", "DataType": "INT", "Nullable": false, "CheckExpression": "[Code] > 0" },
      { "Name": "[Notes]", "DataType": "NVARCHAR(MAX)", "Nullable": true },
      { "Name": "[Twice]", "DataType": "INT", "ComputedExpression": "[Code] * 2" }
    ],
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "IndexColumns": "[Id]" },
      { "Name": "[UX_{{table}}_Code]", "Unique": true, "IndexColumns": "[Code]" }
    ],
    "ForeignKeys": [ { "Name": "[FK_{{table}}_P]", "Columns": "[ParentId]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{table}}_P]", "RelatedColumns": "[Id]" } ] }
]
""";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            cmd.CommandText = $"SET CONTEXT_INFO 0x53534F56{major:X8}";
            cmd.ExecuteNonQuery();
            var ex = Assert.Throws<SqlException>(() => RunTableQuenchProc(cmd, json, productName: product));
            cmd.CommandText = $"SELECT COUNT(*) FROM sys.tables WHERE [name] LIKE 'MOGate[_]{uid}%'";
            var created = Convert.ToInt32(cmd.ExecuteScalar());
            // The table's own list, "[dbo].[t] (a, b)": the message's closing advice names computed columns too.
            var marker = $"dbo].[{table}] (";
            var at = ex!.Message.IndexOf(marker, StringComparison.Ordinal);
            var listed = at < 0 ? "" : ex.Message[(at + marker.Length)..ex.Message.IndexOf(')', at + marker.Length)];
            Assert.Multiple(() =>
            {
                Assert.That(ex.Message, Does.Contain($"SQL Server {major}"));
                Assert.That(listed.Split(", "), Is.EquivalentTo(named),
                    $"the table's list was '{listed}' in: {ex.Message}");
                Assert.That(ex.Message, Does.Not.Contain($"dbo].[{table}_P]"), "the parent declares none of them");
                Assert.That(created, Is.Zero, "refused before any DDL");
            });
        }
        finally
        {
            cmd.CommandText = $"SET CONTEXT_INFO 0x0; DROP TABLE IF EXISTS [dbo].[{table}]; DROP TABLE IF EXISTS [dbo].[{table}_P];";
            cmd.ExecuteNonQuery();
        }
    }

    [Test]
    public void AMemoryOptimizedTableDeclaringNoneOfThem_StillDeploysUnderThe2014Gate()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"MOGateOkProduct_{uid}";
        var table = $"MOGateOk_{uid}";
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            cmd.CommandText = "SET CONTEXT_INFO 0x53534F560000000C";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, WithMemoryOptimizedTable(table, "SCHEMA_AND_DATA", bucketCount: 1024), productName: product);
            cmd.CommandText = $"SELECT is_memory_optimized FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}')";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1));
        }
        finally
        {
            cmd.CommandText = $"SET CONTEXT_INFO 0x0; DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    private static string WithMemoryOptimizedTable(string table, string durability, int bucketCount) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",
    "MemoryOptimized": true,
    "Durability": "{{durability}}",
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT",          "Nullable": false },
      { "Name": "[Val]", "DataType": "NVARCHAR(50)",  "Nullable": true }
    ],
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "IndexColumns": "[Id]", "BucketCount": {{bucketCount}} },
      { "Name": "[IX_{{table}}_Val]", "IndexColumns": "[Val]" }
    ]
  }
]
""";

    private static string OneIndexMemOptTable(string table) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",
    "MemoryOptimized": true,
    "Durability": "SCHEMA_AND_DATA",
    "Columns": [
      { "Name": "[Id]",  "DataType": "INT",         "Nullable": false },
      { "Name": "[Val]", "DataType": "NVARCHAR(50)", "Nullable": true }
    ],
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "IndexColumns": "[Id]", "BucketCount": 1024 }
    ]
  }
]
""";

    // SS-055. A memory-optimized table built by hand -- a hash primary key, a unique constraint, a unique index, a range
    // index and a clustered columnstore -- must deploy from its own extraction and then redeploy as a no-op. The inline
    // builder wrote the columnstore as NONCLUSTERED (), a syntax error, and wrote the unique constraint as an index.
    [Test]
    public void AHandBuiltMemoryOptimizedTable_DeploysFromItsOwnExtraction_AndRedeploysUnchanged()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var table = $"MOHand_{uid}";
        var product = $"MOHandProduct_{uid}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            cmd.CommandText = $@"CREATE TABLE dbo.{table} (
                Id INT NOT NULL CONSTRAINT PK_{table} PRIMARY KEY NONCLUSTERED HASH WITH (BUCKET_COUNT = 64),
                Code INT NOT NULL, Ref INT NOT NULL, Val INT NULL,
                CONSTRAINT UQ_{table}_Code UNIQUE NONCLUSTERED (Code),
                INDEX UX_{table}_Ref UNIQUE NONCLUSTERED (Ref),
                INDEX IX_{table}_Val NONCLUSTERED (Val),
                INDEX CCI_{table} CLUSTERED COLUMNSTORE) WITH (MEMORY_OPTIMIZED = ON)";
            cmd.ExecuteNonQuery();
            var built = IndexShape(cmd, table);
            var package = "[" + GenerateTableJsonText(cmd, table) + "]";

            cmd.CommandText = $"DROP TABLE dbo.{table}";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, package, productName: product);
            Assert.That(IndexShape(cmd, table), Is.EqualTo(built), "the first deploy of the extraction must create the same indexes");

            RunTableQuenchProc(cmd, package, productName: product);
            Assert.That(IndexShape(cmd, table), Is.EqualTo(built), "and the redeploy must find nothing to change");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS [dbo].[{table}];";
            cmd.ExecuteNonQuery();
        }
    }

    // Each index as name:kind:unique:constraint, in name order.
    private static string IndexShape(IDbCommand cmd, string table)
    {
        cmd.CommandText = $@"SELECT STRING_AGG(CONCAT(i.[name] COLLATE DATABASE_DEFAULT, ':', i.type_desc COLLATE DATABASE_DEFAULT, ':', i.is_unique, ':', i.is_unique_constraint | i.is_primary_key), ';')
                                    WITHIN GROUP (ORDER BY i.[name])
                               FROM sys.indexes i WHERE i.[object_id] = OBJECT_ID('dbo.{table}') AND i.index_id > 0";
        return cmd.ExecuteScalar() as string;
    }

    private static string GenerateTableJsonText(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"EXEC [SchemaSmith].GenerateTableJSON @p_Schema = 'dbo', @p_Table = '{table}'";
        using var reader = TransientRetry.Run(() => cmd.ExecuteReader());
        var json = new StringBuilder();
        while (reader.Read()) json.Append(reader.GetString(0)).Append("\r\n");
        return json.ToString();
    }

    private static SqlServerTable GenerateTable(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"EXEC [SchemaSmith].GenerateTableJSON @p_Schema = 'dbo', @p_Table = '{table}'";
        using var reader = TransientRetry.Run(() => cmd.ExecuteReader());
        var json = string.Empty;
        while (reader.Read()) json += $"{reader.GetString(0)}\r\n";
        return (SqlServerTable)PlatformDeserializer.DeserializeTable(json, Platform.SqlServer);
    }
}
