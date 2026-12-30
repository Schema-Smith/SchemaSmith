// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer
{
    [TestFixture]
    [Category("SqlServer")]
    public class IndexOnlyXmlQuenchTests : BaseTableQuenchTests
    {
        private static string PayloadJson(string table) => @"[{""Schema"":""dbo"",""Name"":""" + table + @""",
            ""Indexes"":[
              {""Name"":""PK_" + table + @""",""PrimaryKey"":true,""Unique"":true,""Clustered"":true,""IndexColumns"":""Id""},
              {""Name"":""IX_" + table + @"_Label"",""Unique"":false,""Clustered"":false,""IndexColumns"":""Label DESC"",""IncludeColumns"":""Id"",""Disabled"":true}
            ]}]";

        [Test]
        public void XmlIndexOnly_ConvergesIndexesIdenticalTo_JsonIndexOnly()
        {
            const string jt = "IdxOnlyEquivJson";
            const string xt = "IdxOnlyEquivXml";
            var xmlScript = XmlTierIndexOnlyQuench();

            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);

            Cleanup(conn, jt, xt);
            try
            {
                Exec(conn, $"CREATE TABLE dbo.{jt} (Id INT NOT NULL, Label NVARCHAR(100) NULL);");
                Exec(conn, $"CREATE TABLE dbo.{xt} (Id INT NOT NULL, Label NVARCHAR(100) NULL);");
                foreach (var b in SqlServerBatchSplitter.Split(xmlScript)) Exec(conn, b);

                Exec(conn, "EXEC SchemaSmith.IndexOnlyQuench @ProductName = 'EqTest', @TableDefinitions = @p",
                    ("@p", PayloadJson(jt)));
                Exec(conn, "EXEC SchemaSmith.IndexOnlyQuenchXmlTest @ProductName = 'EqTest', @TableDefinitions = @p",
                    ("@p", ModelXmlSerializer.ToIngestXml(PayloadJson(xt), "Tables", "Table")));

                var jsonIdx = Indexes(conn, jt);
                var xmlIdx = Indexes(conn, xt);
                Assert.Multiple(() =>
                {
                    Assert.That(jsonIdx, Is.Not.Empty, "JSON IndexOnly converged no indexes");
                    Assert.That(jsonIdx, Has.Some.EndsWith("|D:1"), "the index declared Disabled is disabled");
                    Assert.That(xmlIdx, Is.EqualTo(jsonIdx), "XML IndexOnly indexes differ from JSON IndexOnly");
                });
            }
            finally
            {
                Cleanup(conn, jt, xt);
            }
        }

        [Test]
        public void XmlIndexOnly_AnEmptyDescription_RemovesTheIndexDescription()
        {
            // Description/text() is NULL for an empty element, so "" looked omitted and the description stayed.
            const string xt = "IdxOnlyDescRmXml";
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);

            Cleanup(conn, xt, xt);
            try
            {
                Exec(conn, $"CREATE TABLE dbo.{xt} (Id INT NOT NULL, Label NVARCHAR(100) NULL);");
                foreach (var b in SqlServerBatchSplitter.Split(XmlTierIndexOnlyQuench())) Exec(conn, b);

                string Deploy(string description)
                {
                    var json = @"[{""Schema"":""dbo"",""Name"":""" + xt + @""",""Indexes"":[{""Name"":""IX_" + xt + @""",""IndexColumns"":""Label""" +
                               (description == null ? "" : @",""Description"":""" + description + @"""") + "}]}]";
                    Exec(conn, "EXEC SchemaSmith.IndexOnlyQuenchXmlTest @ProductName = 'DescRm', @TableDefinitions = @p",
                        ("@p", ModelXmlSerializer.ToIngestXml(json, "Tables", "Table")));
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT CONVERT(NVARCHAR(MAX), [value]) FROM fn_listextendedproperty(N'MS_Description', N'SCHEMA', N'dbo', N'TABLE', N'{xt}', N'INDEX', N'IX_{xt}')";
                    return cmd.ExecuteScalar() as string;
                }

                Assert.That(Deploy("by label"), Is.EqualTo("by label"), "set");
                Assert.That(Deploy(null), Is.EqualTo("by label"), "omitted leaves it");
                Assert.That(Deploy(""), Is.Null, "an empty string removes it");
            }
            finally
            {
                Cleanup(conn, xt, xt);
            }
        }

        // The XML-tier procedure, kindled as the product kindles it, under a test name beside the JSON one.
        internal static string XmlTierIndexOnlyQuench() =>
            ForgeKindler.ResolveKindleScript("SchemaSmith.IndexOnlyXmlQuench.sql", Platform.SqlServer, replaceParseJson: false, replaceTableDef: false)
                .Replace("SchemaSmith.IndexOnlyQuench", "SchemaSmith.IndexOnlyQuenchXmlTest");

        private static void Cleanup(IDbConnection conn, string jt, string xt) =>
            Exec(conn, $"DROP TABLE IF EXISTS dbo.{jt}; DROP TABLE IF EXISTS dbo.{xt}; " +
                       "DROP PROCEDURE IF EXISTS SchemaSmith.IndexOnlyQuenchXmlTest;");

        // Index signature excluding the name (which embeds the differing table name): flags + type + key
        // columns (with sort direction) + include columns.
        private static List<string> Indexes(IDbConnection conn, string table)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT CONVERT(VARCHAR,i.is_primary_key) + '|' + CONVERT(VARCHAR,i.is_unique) + '|' + i.type_desc + '|K:' +
                ISNULL(STUFF((SELECT ',' + col.name + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END
                        FROM sys.index_columns ic JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                        ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, ''), '') + '|I:' +
                ISNULL(STUFF((SELECT ',' + col.name FROM sys.index_columns ic JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                        ORDER BY col.name FOR XML PATH('')), 1, 1, ''), '') + '|D:' + CONVERT(VARCHAR, i.is_disabled)
                FROM sys.indexes i WHERE i.object_id = OBJECT_ID('dbo.' + @t) AND i.type_desc <> 'HEAP'
                ORDER BY i.is_primary_key DESC, i.is_unique DESC, i.type_desc";
            AddParam(cmd, "@t", table);
            var rows = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add(reader.GetString(0));
            return rows;
        }

        private static void Exec(IDbConnection conn, string sql, params (string name, string value)[] parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in parameters) AddParam(cmd, n, v);
            TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }

        private static void AddParam(IDbCommand cmd, string name, string value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            p.DbType = DbType.String;
            cmd.Parameters.Add(p);
        }

        // Any object of the index's name was taken for its constraint, and DROP CONSTRAINT IF EXISTS then did nothing.
        [TestCase("SchemaSmith.IndexOnlyQuench")]
        [TestCase("SchemaSmith.IndexOnlyQuenchXmlTest")]
        public void ARemovedIndexNamedLikeAView_IsDropped_AndSoIsARemovedConstraint(string procedure)
        {
            const string t = "IdxOnlyViewName";
            const string view = "IX_" + t + "_Label";
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);

            void CleanUp()
            {
                Exec(conn, $"DROP VIEW IF EXISTS dbo.{view}");
                Cleanup(conn, t, t);
            }

            void Deploy(string more)
            {
                var json = @"[{""Schema"":""dbo"",""Name"":""" + t + @""",""Indexes"":[{""Name"":""PK_" + t + @""",""PrimaryKey"":true,""Unique"":true,""Clustered"":true,""IndexColumns"":""Id""}" + more + "]}]";
                Exec(conn, $"EXEC {procedure} @ProductName = 'IxView', @TableDefinitions = @p",
                    ("@p", procedure.EndsWith("XmlTest") ? ModelXmlSerializer.ToIngestXml(json, "Tables", "Table") : json));
            }

            CleanUp();
            try
            {
                Exec(conn, $"CREATE TABLE dbo.{t} (Id INT NOT NULL, Label NVARCHAR(100) NULL);");
                foreach (var b in SqlServerBatchSplitter.Split(XmlTierIndexOnlyQuench())) Exec(conn, b);
                Deploy(@",{""Name"":""" + view + @""",""IndexColumns"":""Label""},{""Name"":""UQ_" + t + @""",""Unique"":true,""UniqueConstraint"":true,""IndexColumns"":""Label,Id""}");
                Assert.That(Indexes(conn, t), Has.Count.EqualTo(3), "setup");
                Exec(conn, $"CREATE VIEW dbo.{view} AS SELECT 1 AS One");

                Deploy("");

                Assert.That(Indexes(conn, t), Has.Count.EqualTo(1).And.All.StartsWith("1|"), "only the primary key is left");
            }
            finally
            {
                CleanUp();
            }
        }
    }
}
