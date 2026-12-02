// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A case-insensitive Turkish database (Turkish_100_CI_AS), where "int" and "İNT" are one type name and "kimlik" and
/// "KİMLİK" one column name. Keywords and types are read under a binary collation; whether two names are one object is
/// the database's own rule.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class TurkishCaseInsensitiveDeployTests : ObjectScriptDeployFixture
{
    private readonly string _database = "turkish_ci_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "TurkishCaseInsensitive";

    protected override void BeforeConnecting() => RunOnMaster($"CREATE DATABASE [{_database}] COLLATE Turkish_100_CI_AS");

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        RunOnMaster($"IF DB_ID('{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}] END");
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

        Deploy();
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_types') AND TYPE_NAME(system_type_id) IN ('int', 'bigint', 'datetime', 'bit')"),
                Is.EqualTo(4), "the four columns hold the types declared");
        });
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

        var first = Deploy();
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(first.Audit.Where(r => r.Action == "dropped").Select(r => $"{r.ObjectType} {r.ObjectName}"), Is.Empty,
                $"adopting the table dropped what it already held: {first.DescribeAudit()}");
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.tk_names')"), Is.EqualTo(2), "two columns, not twins");
        });
    }
}
