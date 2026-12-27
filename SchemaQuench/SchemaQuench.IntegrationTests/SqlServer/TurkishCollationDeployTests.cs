// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A database whose collation upper-cases i to a dotted I (Turkish). The deploy upper-cases declared values it reads in any
/// case, and under the database collation "no action" became "NO ACTİON" and "deterministic" "DETERMİNİSTİC", which SQL
/// Server rejects. On the XML path (compatibility level 120) the same values are stored by SELECT ... INTO, where a
/// binary-collated fold became the column's collation and failed against the database's.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture(IngestEncoding.Json)]
[TestFixture(IngestEncoding.Xml)]
public class TurkishCollationDeployTests(IngestEncoding encoding) : ObjectScriptDeployFixture
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "TurkishCollation";

    protected override void BeforeConnecting()
    {
        RunOnMaster($"CREATE DATABASE [{_database}] COLLATE Turkish_100_CS_AS");
        if (encoding == IngestEncoding.Xml) RunOnMaster($"ALTER DATABASE [{_database}] SET COMPATIBILITY_LEVEL = 120");
    }

    // A deploy that took the other path would pass every assertion here and prove nothing about the path under test.
    private void DeployOnTheEncodingUnderTest() =>
        Assert.That(Deploy().Log, Has.Some.Contains($"model ingest encoding: {encoding}"), "the deploy read the package on the path under test");

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Connection.Close();
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database);
    }

    private void RunOnMaster(string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    }

    // This database keeps names apart by case, so accepting one table no longer accepts its twin, #925.
    [Test]
    public void UnderFail_AcceptingATable_DoesNotAcceptTheOneApartOnlyInCase()
    {
        static string Table(string name) => $$"""{ "Schema": "[dbo]", "Name": "[{{name}}]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ] }""";
        static Dictionary<string, string> Accept(string names) => new() { ["Target:DestructiveChangePolicy"] = "fail", ["Target:AcceptDestructive"] = names };
        // The other tests' tables would leave the package here too, and be refused with these.
        Exec("DROP TABLE IF EXISTS dbo.tk_child; DROP TABLE IF EXISTS dbo.tk_parent; DROP TABLE IF EXISTS dbo.tk_ae");
        WritePackage("");
        WriteFile("Tables", "upper.json", Table("tk_Twin"));
        WriteFile("Tables", "lower.json", Table("tk_twin"));
        WriteFile("Tables", "stays.json", Table("tk_stays"));
        Deploy();
        Exec("INSERT dbo.tk_twin (id) VALUES (1)");
        // One table stays declared: a template that declares none runs no table step, so nothing would be removed.
        WritePackage("");
        WriteFile("Tables", "stays.json", Table("tk_stays"));
        try
        {
            var refused = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Accept("dbo.tk_Twin"));
            Assert.Multiple(() =>
            {
                Assert.That(refused.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                    Is.EquivalentTo(new[] { "dbo.tk_Twin notApplied", "dbo.tk_twin refused" }));
                Assert.That(Count("SELECT COUNT(*) FROM dbo.tk_twin"), Is.EqualTo(1), "the table that was not named keeps its row");
            });

            Deploy(dropRemovedTables: true, settings: Accept("dbo.tk_Twin; dbo.tk_twin"));
            Assert.That(Count("SELECT COUNT(*) FROM sys.tables WHERE [name] IN (N'tk_Twin', N'tk_twin')"), Is.Zero, "both named, both dropped");
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS dbo.tk_Twin; DROP TABLE IF EXISTS dbo.tk_twin; DROP TABLE IF EXISTS dbo.tk_stays");
        }
    }

    [Test]
    public void ALowerCaseEncryptionType_DeploysAndIsStoredAsThatType()
    {
        if (Convert.ToInt32(Scalar("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))")) < 13) Assert.Ignore("Always Encrypted needs SQL Server 2016.");
        Exec("IF NOT EXISTS (SELECT 1 FROM sys.column_master_keys WHERE name = N'tk_cmk') CREATE COLUMN MASTER KEY [tk_cmk] WITH (KEY_STORE_PROVIDER_NAME = N'MSSQL_CERTIFICATE_STORE', KEY_PATH = N'CurrentUser/My/0123456789ABCDEF')");
        Exec("IF NOT EXISTS (SELECT 1 FROM sys.column_encryption_keys WHERE name = N'tk_cek') CREATE COLUMN ENCRYPTION KEY [tk_cek] WITH VALUES (COLUMN_MASTER_KEY = [tk_cmk], ALGORITHM = 'RSA_OAEP', ENCRYPTED_VALUE = 0x016E0000016300)");
        WritePackage("");
        WriteFile("Tables", "dbo.tk_ae.json", """
            { "Schema": "[dbo]", "Name": "[tk_ae]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[ssn]", "DataType": "CHAR(11)", "Nullable": true, "Collation": "Latin1_General_BIN2", "EncryptionType": "deterministic", "EncryptionKey": "tk_cek", "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" },
                           { "Name": "[note]", "DataType": "NVARCHAR(50)", "Nullable": true, "EncryptionType": "randomized", "EncryptionKey": "tk_cek", "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" } ],
              "Indexes": [ { "Name": "[pk_tk_ae]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        DeployOnTheEncodingUnderTest();

        Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_ae') AND ((name = 'ssn' AND encryption_type = 1) OR (name = 'note' AND encryption_type = 2))"),
            Is.EqualTo(2), "ssn deterministic and note randomized, as declared");
    }

    [Test]
    public void ALowerCaseAction_DeploysAndIsStoredAsTheAction()
    {
        WritePackage("");
        WriteFile("Tables", "dbo.tk_parent.json", """
            { "Schema": "[dbo]", "Name": "[tk_parent]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_tk_parent]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        WriteFile("Tables", "dbo.tk_child.json", """
            { "Schema": "[dbo]", "Name": "[tk_child]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[parent_id]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_tk_child]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "ForeignKeys": [ { "Name": "[tk_child_parent]", "Columns": "[parent_id]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[tk_parent]", "RelatedColumns": "[id]", "DeleteAction": "cascade", "UpdateAction": "no action" } ] }
            """);

        DeployOnTheEncodingUnderTest();
        DeployOnTheEncodingUnderTest();

        Assert.That(Scalar("SELECT delete_referential_action_desc + ':' + update_referential_action_desc FROM sys.foreign_keys WHERE name = 'tk_child_parent'"),
            Is.EqualTo("CASCADE:NO_ACTION"));
    }
}
