// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.SqlServer;

// B6: the index-only quench dropped a system-versioned table's primary key without suspending versioning first, so a
// changed key failed with 13557 ("Could not drop constraint"); the full quench has always suspended it.
[Category("SqlServer")]
[Parallelizable(scope: ParallelScope.Self)]
public class IndexOnlyQuench_TemporalPrimaryKeyTests : BaseTableQuenchTests
{
    // The full deploy declares the columns too; the period pair it leaves as it is when undeclared.
    private const string FullDeployColumns = """

            "IsTemporal": true, "HistoryTableSchema": "[dbo]", "HistoryTableName": "[{0}_History]",
            "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[Code]", "DataType": "INT", "Nullable": false } ],
        """;

    private static string Json(string table, string keyColumns, bool indexOnly) => $$"""
[
  {
    "Schema": "[dbo]",
    "Name": "[{{table}}]",{{(indexOnly ? "" : FullDeployColumns.Replace("{0}", table))}}
    "Indexes": [
      { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "{{keyColumns}}" }
    ]
  }
]
""";

    // A changed key is replaced in one transaction by the indexes step, and versioning is suspended for it the same way.
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public void ChangingTheKeyOfASystemVersionedTable_KeepsItsHistory(bool indexOnly, bool rowsFit)
    {
        var table = $"IdxTemporal_{Guid.NewGuid().ToString("N")[..8]}";
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT)";
        if (Convert.ToInt32(cmd.ExecuteScalar()) < 13) Assert.Ignore("system-versioned tables arrive in SQL Server 2016");
        try
        {
            cmd.CommandText = $@"
CREATE TABLE [dbo].[{table}] (
  [Id] INT NOT NULL, [Code] INT NOT NULL,
  [ValidFrom] DATETIME2 GENERATED ALWAYS AS ROW START NOT NULL, [ValidTo] DATETIME2 GENERATED ALWAYS AS ROW END NOT NULL,
  PERIOD FOR SYSTEM_TIME ([ValidFrom], [ValidTo]),
  CONSTRAINT [PK_{table}] PRIMARY KEY CLUSTERED ([Id]))
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [dbo].[{table}_History]));
INSERT [dbo].[{table}] ([Id], [Code]) VALUES (1, 1), (2, 5);
UPDATE [dbo].[{table}] SET [Code] = 2 WHERE [Id] = 1;" + (rowsFit ? "" : $" UPDATE [dbo].[{table}] SET [Code] = 2 WHERE [Id] = 2;");
            cmd.ExecuteNonQuery();

            if (rowsFit)
                Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, Json(table, "[Code]", indexOnly), indexOnly: indexOnly));
            else
                Assert.That(() => RunTableQuenchProc(cmd, Json(table, "[Code]", indexOnly), indexOnly: indexOnly), Throws.Exception, "two rows share Code");

            cmd.CommandText = $"SELECT STRING_AGG(COL_NAME(ic.[object_id], ic.column_id), ',') FROM sys.index_columns ic JOIN sys.indexes i ON i.[object_id] = ic.[object_id] AND i.index_id = ic.index_id WHERE i.[object_id] = OBJECT_ID('dbo.{table}') AND i.is_primary_key = 1";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo(rowsFit ? "Code" : "Id"), rowsFit ? "the key has its new shape" : "the old key stays");
            cmd.CommandText = $"SELECT OBJECT_NAME(history_table_id) FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.{table}') AND temporal_type = 2";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo($"{table}_History"),
                rowsFit ? "versioning is back on, against the same history table" : "a refused replace leaves versioning on");
            cmd.CommandText = $"SELECT COUNT(*) FROM [dbo].[{table}_History]";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(rowsFit ? 1 : 2), "the history rows survived");
        }
        finally
        {
            cmd.CommandText = $@"IF OBJECTPROPERTY(OBJECT_ID('dbo.{table}'), 'TableTemporalType') = 2 ALTER TABLE [dbo].[{table}] SET (SYSTEM_VERSIONING = OFF);
DROP TABLE IF EXISTS [dbo].[{table}]; DROP TABLE IF EXISTS [dbo].[{table}_History];";
            cmd.ExecuteNonQuery();
        }
    }
}
