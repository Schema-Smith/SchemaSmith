// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A case-insensitive Turkish database (Turkish_100_CI_AS), where "int" and "İNT" are one type name and "kimlik" and
/// "KİMLİK" one column name. Keywords and types are read under a binary collation; whether two names are one object is
/// the database's own rule. Run at compatibility level 120 too, where the deploy reads the package as XML: the two paths
/// store what they read differently, and a value read under the binary collation must not keep it in either.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture(IngestEncoding.Json)]
[TestFixture(IngestEncoding.Xml)]
public class TurkishCaseInsensitiveDeployTests(IngestEncoding encoding) : ObjectScriptDeployFixture
{
    private readonly string _database = "turkish_ci_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "TurkishCaseInsensitive";

    protected override void BeforeConnecting()
    {
        RunOnMaster($"CREATE DATABASE [{_database}] COLLATE Turkish_100_CI_AS");
        if (encoding == IngestEncoding.Xml) RunOnMaster($"ALTER DATABASE [{_database}] SET COMPATIBILITY_LEVEL = 120");
    }

    // A deploy that took the other path would pass every assertion here and prove nothing about the path under test.
    private DeployResult DeployOnTheEncodingUnderTest()
    {
        var result = Deploy();
        Assert.That(result.Log, Has.Some.Contains($"model ingest encoding: {encoding}"), "the deploy read the package on the path under test");
        return result;
    }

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

    // The server's UPPER made LEGACY_CARDİNALİTY_ESTİMATİON of it, which is no configuration, so the setting was not applied.
    [Test]
    public void AScopedConfigurationNamedInLowerCase_IsSet()
    {
        WritePackage("");
        File.WriteAllText(Path.Join(TemplateDir, "DatabaseSettings.json"),
            """{ "Settings": [ { "Kind": "ScopedConfiguration", "Name": "legacy_cardinality_estimation", "Value": "ON", "Fix": true, "OnDrift": "Warn" } ] }""");

        var run = Deploy();

        Assert.That(Scalar("SELECT CAST(value AS INT) FROM sys.database_scoped_configurations WHERE name = N'LEGACY_CARDINALITY_ESTIMATION'"), Is.EqualTo(1),
            string.Join(" | ", run.Log));
    }

    // Extraction before 2026.12 upper-cased a system type's name under the database collation, so a package extracted
    // from this database holds İNT, BİGİNT and DATETİME. They must read as the types the catalog holds.
    [Test]
    public void TypesExtractedFromATurkishDatabase_DeployOnce_AndTheSecondDeployChangesNothing()
    {
        Exec("DROP TABLE IF EXISTS [dbo].[tk_types]");
        WritePackage("");
        WriteFile("Tables", "dbo.tk_types.json", """
            { "Schema": "[dbo]", "Name": "[tk_types]",
              "Columns": [ { "Name": "[id]", "DataType": "İNT", "Nullable": false },
                           { "Name": "[big]", "DataType": "BİGİNT", "Nullable": true },
                           { "Name": "[at]", "DataType": "DATETİME", "Nullable": true },
                           { "Name": "[flag]", "DataType": "BİT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_tk_types]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        DeployOnTheEncodingUnderTest();
        var second = DeployOnTheEncodingUnderTest();

        Assert.Multiple(() =>
        {
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_types') AND TYPE_NAME(system_type_id) IN ('int', 'bigint', 'datetime', 'bit')"),
                Is.EqualTo(4), "the four columns hold the types declared");
        });
    }

    // The suite's own database is case-sensitive, where the shared test of this refuses.
    [Test]
    public void ADroppedColumnAcceptedInAnotherCase_IsAccepted()
    {
        Exec("DROP TABLE IF EXISTS [dbo].[tk_accept]");
        WritePackage("");
        static string Json(string more) => $$"""{ "Schema": "[dbo]", "Name": "[tk_accept]", "Columns": [ { "Name": "[a]", "DataType": "INT", "Nullable": true }{{more}} ] }""";
        WriteFile("Tables", "dbo.tk_accept.json", Json(""", { "Name": "[b]", "DataType": "INT", "Nullable": true }"""));
        Deploy();
        Exec("INSERT [dbo].[tk_accept] (a, b) VALUES (1, 7)");

        WriteFile("Tables", "dbo.tk_accept.json", Json(""));
        Deploy(settings: new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail", ["Target:AcceptDestructive"] = "dbo.TK_ACCEPT.B" });

        Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_accept') AND name = 'b'"), Is.EqualTo(0));
        Exec("DROP TABLE [dbo].[tk_accept]");
    }

    // The key column exists as KİMLİK and the package says kimlik: one column in this database, so the key and its index
    // are the declared ones and nothing is rebuilt.
    [Test]
    public void ANameInTheOtherTurkishCase_IsTheSameColumn()
    {
        Exec("DROP TABLE IF EXISTS [dbo].[tk_names]");
        Exec("CREATE TABLE [dbo].[tk_names] ([KİMLİK] INT NOT NULL CONSTRAINT [pk_tk_names] PRIMARY KEY CLUSTERED, [İSİM] NVARCHAR(20) NULL)");
        Exec("CREATE INDEX [ix_tk_names_isim] ON [dbo].[tk_names] ([İSİM])");
        WritePackage("");
        WriteFile("Tables", "dbo.tk_names.json", """
            { "Schema": "[dbo]", "Name": "[tk_names]",
              "Columns": [ { "Name": "[kimlik]", "DataType": "INT", "Nullable": false },
                           { "Name": "[isim]", "DataType": "NVARCHAR(20)", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_tk_names]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[kimlik]" },
                           { "Name": "[ix_tk_names_isim]", "IndexColumns": "[isim]" } ] }
            """);

        var first = DeployOnTheEncodingUnderTest();
        var second = DeployOnTheEncodingUnderTest();

        Assert.Multiple(() =>
        {
            Assert.That(first.Audit.Where(r => r.Action == "dropped").Select(r => $"{r.ObjectType} {r.ObjectName}"), Is.Empty,
                $"adopting the table dropped what it already held: {first.DescribeAudit()}");
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_names')"), Is.EqualTo(2), "two columns, not twins");
        });
    }
}
