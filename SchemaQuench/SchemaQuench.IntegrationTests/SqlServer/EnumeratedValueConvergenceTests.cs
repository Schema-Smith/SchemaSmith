// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
// The suite database takes a case-sensitive collation (ForeignCollation), so a value compared exactly under the
// database collation fails here as it would for a user with a case-sensitive database.
[NonParallelizable]
public class EnumeratedValueConvergenceTests : EnumeratedValueConvergenceSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    private static (string, string, string) Table(string name, string columns, string rest = "") => ("Tables", $"dbo.{name}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{name}}]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }{{columns}} ],
          "Indexes": [ { "Name": "[pk_{{name}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ]{{rest}} }
        """);

    private static string Drop(params string[] tables) => "DROP TABLE IF EXISTS " + string.Join(", ", tables.Select(t => "[dbo].[" + t + "]"));

    private int MajorVersion() => Convert.ToInt32(Scalar("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))"));

    private ConvergenceCase ForeignKeyCase() =>
        new("ForeignKey DeleteAction 'cascade', UpdateAction 'no action'",
            [Table("cc_fk_parent", ""),
             Table("cc_fk_child", """, { "Name": "[parent_id]", "DataType": "INT", "Nullable": true }""",
                 """, "ForeignKeys": [ { "Name": "[cc_fk_child_parent]", "Columns": "[parent_id]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[cc_fk_parent]", "RelatedColumns": "[id]", "DeleteAction": "cascade", "UpdateAction": "no action" } ]""")],
            [Drop("cc_fk_child", "cc_fk_parent")],
            Holds: "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'cc_fk_child_parent' AND delete_referential_action = 1 AND update_referential_action = 0");

    private static string TableWhere(string table, string condition) => $"SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID('dbo.{table}') AND {condition}";

    protected override IEnumerable<ConvergenceCase> Cases()
    {
        yield return ForeignKeyCase();
        yield return new("Column DataType 'int', 'integer', 'bigint' in lower and upper case",
            [Table("cc_ints", """, { "Name": "[a]", "DataType": "int", "Nullable": true }, { "Name": "[b]", "DataType": "integer", "Nullable": true }, { "Name": "[c]", "DataType": "bigint", "Nullable": true }, { "Name": "[d]", "DataType": "INTEGER", "Nullable": true }, { "Name": "[e]", "DataType": "BIGINT", "Nullable": true }, { "Name": "[f]", "DataType": "Int", "Nullable": true }""")],
            [Drop("cc_ints")],
            Holds: "SELECT CASE WHEN COUNT(*) = 6 THEN 1 ELSE 0 END FROM sys.columns WHERE object_id = OBJECT_ID('dbo.cc_ints') AND name IN ('a', 'b', 'c', 'd', 'e', 'f') AND TYPE_NAME(system_type_id) = CASE WHEN name IN ('c', 'e') THEN 'bigint' ELSE 'int' END");
        yield return new("Table GraphType 'node'",
            [Table("cc_node", "", """, "GraphType": "node" """)],
            [Drop("cc_node")],
            SkipReason: () => MajorVersion() < 14 ? "graph tables need SQL Server 2017" : null,
            Holds: TableWhere("cc_node", "is_node = 1"));
        yield return new("EdgeConstraint DeleteAction 'cascade', GraphType 'edge'",
            [("Tables", "dbo.cc_edge.json", """
                { "Schema": "[dbo]", "Name": "[cc_edge]", "GraphType": "edge", "Columns": [ { "Name": "[since]", "DataType": "DATE", "Nullable": true } ],
                  "EdgeConstraints": [ { "Name": "[ec_cc_edge]", "Clauses": [ { "FromTable": "[dbo].[cc_person]", "ToTable": "[dbo].[cc_city]" } ], "DeleteAction": "cascade" } ] }
                """)],
            [Drop("cc_edge"), Drop("cc_person", "cc_city")],
            SkipReason: () => MajorVersion() < 15 ? "edge constraints need SQL Server 2019" : null,
            Setup: ["CREATE TABLE dbo.cc_person (id INT NOT NULL) AS NODE; CREATE TABLE dbo.cc_city (id INT NOT NULL) AS NODE;"],
            Holds: "SELECT COUNT(*) FROM sys.edge_constraints WHERE name = 'ec_cc_edge' AND delete_referential_action = 1");
        yield return new("Table Ledger 'appendonly'",
            [Table("cc_ledger", "", """, "Ledger": "appendonly" """)],
            [Drop("cc_ledger")],
            SkipReason: () => MajorVersion() < 16 ? "ledger tables need SQL Server 2022" : null,
            Holds: TableWhere("cc_ledger", "ledger_type = 3")); // 3 is APPEND_ONLY_LEDGER_TABLE; 2 is an updatable one
        yield return new("Table Ledger 'UPDATABLE', GeneratedAlways 'transactionidstart'/'TransactionIdEnd'/'sequencenumberstart'/'SEQUENCENUMBEREND'",
            [Table("cc_uledger", """
                , { "Name": "[tx_start]", "DataType": "BIGINT", "Nullable": false, "GeneratedAlways": "transactionidstart", "Hidden": true }
                , { "Name": "[tx_end]", "DataType": "BIGINT", "Nullable": true, "GeneratedAlways": "TransactionIdEnd", "Hidden": true }
                , { "Name": "[seq_start]", "DataType": "BIGINT", "Nullable": false, "GeneratedAlways": "sequencenumberstart", "Hidden": true }
                , { "Name": "[seq_end]", "DataType": "BIGINT", "Nullable": true, "GeneratedAlways": "SEQUENCENUMBEREND", "Hidden": true }
                """, """, "Ledger": "UPDATABLE" """)],
            [Drop("cc_uledger")],
            SkipReason: () => MajorVersion() < 16 ? "ledger tables need SQL Server 2022" : null,
            Holds: "SELECT CASE WHEN COUNT(*) = 4 THEN 1 ELSE 0 END FROM sys.columns WHERE object_id = OBJECT_ID('dbo.cc_uledger') AND generated_always_type BETWEEN 7 AND 10");
        yield return new("Column GeneratedAlways 'rowstart' and 'ROWEND'",
            [Table("cc_temporal", """
                , { "Name": "[sys_start]", "DataType": "DATETIME2(7)", "Nullable": false, "GeneratedAlways": "rowstart", "Hidden": true }
                , { "Name": "[sys_end]", "DataType": "DATETIME2(7)", "Nullable": false, "GeneratedAlways": "ROWEND", "Hidden": true }
                """, """, "IsTemporal": true """)],
            ["""
             DECLARE @history NVARCHAR(400) = (SELECT QUOTENAME(SCHEMA_NAME(h.schema_id)) + '.' + QUOTENAME(h.name) FROM sys.tables t
                 JOIN sys.tables h ON h.object_id = t.history_table_id WHERE t.object_id = OBJECT_ID('dbo.cc_temporal'));
             IF @history IS NOT NULL BEGIN ALTER TABLE dbo.cc_temporal SET (SYSTEM_VERSIONING = OFF); EXEC('DROP TABLE ' + @history); END;
             DROP TABLE IF EXISTS dbo.cc_temporal;
             """],
            Holds: TableWhere("cc_temporal", "temporal_type = 2"));
        yield return new("Column EncryptionType 'deterministic' and 'Randomized'",
            [Table("cc_ae", """
                , { "Name": "[ssn]", "DataType": "CHAR(11)", "Nullable": true, "Collation": "Latin1_General_BIN2", "EncryptionType": "deterministic", "EncryptionKey": "cc_cek", "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" }
                , { "Name": "[note]", "DataType": "NVARCHAR(50)", "Nullable": true, "EncryptionType": "Randomized", "EncryptionKey": "cc_cek", "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" }
                """)],
            [Drop("cc_ae"), "IF EXISTS (SELECT 1 FROM sys.column_encryption_keys WHERE name = N'cc_cek') DROP COLUMN ENCRYPTION KEY [cc_cek]",
             "IF EXISTS (SELECT 1 FROM sys.column_master_keys WHERE name = N'cc_cmk') DROP COLUMN MASTER KEY [cc_cmk]"],
            SkipReason: () => MajorVersion() < 13 ? "Always Encrypted needs SQL Server 2016" : null,
            // Idempotent, so a run killed before its cleanup does not fail the next one's setup.
            Setup: ["IF NOT EXISTS (SELECT 1 FROM sys.column_master_keys WHERE name = N'cc_cmk') CREATE COLUMN MASTER KEY [cc_cmk] WITH (KEY_STORE_PROVIDER_NAME = N'MSSQL_CERTIFICATE_STORE', KEY_PATH = N'CurrentUser/My/0123456789ABCDEF')",
                    "IF NOT EXISTS (SELECT 1 FROM sys.column_encryption_keys WHERE name = N'cc_cek') CREATE COLUMN ENCRYPTION KEY [cc_cek] WITH VALUES (COLUMN_MASTER_KEY = [cc_cmk], ALGORITHM = 'RSA_OAEP', ENCRYPTED_VALUE = 0x016E0000016300)"],
            Holds: "SELECT CASE WHEN COUNT(*) = 2 THEN 1 ELSE 0 END FROM sys.columns WHERE object_id = OBJECT_ID('dbo.cc_ae') AND ((name = 'ssn' AND encryption_type = 1) OR (name = 'note' AND encryption_type = 2))");
        yield return new("XmlIndex SecondaryIndexType 'path', 'Value', 'PROPERTY'",
            [Table("cc_xml", """, { "Name": "[doc]", "DataType": "XML", "Nullable": true }""",
                """, "XmlIndexes": [ { "Name": "[pxml_cc_xml]", "IsPrimary": true, "Column": "[doc]" }, { "Name": "[sxml_cc_xml_p]", "IsPrimary": false, "Column": "[doc]", "PrimaryIndex": "[pxml_cc_xml]", "SecondaryIndexType": "path" }, { "Name": "[sxml_cc_xml_v]", "IsPrimary": false, "Column": "[doc]", "PrimaryIndex": "[pxml_cc_xml]", "SecondaryIndexType": "Value" }, { "Name": "[sxml_cc_xml_r]", "IsPrimary": false, "Column": "[doc]", "PrimaryIndex": "[pxml_cc_xml]", "SecondaryIndexType": "PROPERTY" } ]""")],
            [Drop("cc_xml")],
            Holds: "SELECT CASE WHEN COUNT(*) = 3 THEN 1 ELSE 0 END FROM sys.xml_indexes WHERE object_id = OBJECT_ID('dbo.cc_xml') AND secondary_type IN ('P', 'V', 'R')");
        yield return new("SpatialIndex Tessellation 'geometry_grid', Grids 'low'/'Medium'/'HIGH', CompressionType 'page'",
            [Table("cc_geo", """, { "Name": "[shape]", "DataType": "GEOMETRY", "Nullable": true }""",
                """, "SpatialIndexes": [ { "Name": "[sx_cc_geo]", "Column": "[shape]", "Tessellation": "geometry_grid", "BoundingBox": { "XMin": 0, "YMin": 0, "XMax": 500, "YMax": 200 }, "Grids": { "Level1": "low", "Level2": "Medium", "Level3": "HIGH", "Level4": "medium" }, "CompressionType": "page" } ]""")],
            [Drop("cc_geo")],
            // A spatial index's rows sit in an internal table, so its compression is not in sys.partitions under the index's id.
            Holds: "SELECT COUNT(*) FROM sys.spatial_index_tessellations WHERE object_id = OBJECT_ID('dbo.cc_geo') AND tessellation_scheme = 'GEOMETRY_GRID' AND level_1_grid_desc = 'LOW' AND level_2_grid_desc = 'MEDIUM' AND level_3_grid_desc = 'HIGH'");
        yield return new("JsonIndex CompressionType 'page'",
            [Table("cc_json", """, { "Name": "[doc]", "DataType": "JSON", "Nullable": true }""",
                """, "JsonIndexes": [ { "Name": "[jx_cc_json]", "Column": "[doc]", "Paths": [ "$.a" ], "CompressionType": "page" } ]""")],
            [Drop("cc_json")],
            SkipReason: () => MajorVersion() < 17 ? "JSON indexes need SQL Server 2025" : null,
            Holds: "SELECT COUNT(*) FROM sys.indexes i JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id WHERE i.name = 'jx_cc_json' AND p.data_compression_desc = 'PAGE'");
    }
}
