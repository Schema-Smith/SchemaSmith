// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// Names with accented letters in mixed case, in a database with an ordinary case-insensitive collation. The deploy
/// upper- and lower-cases under a binary collation, which keeps the case rules of the letters but none of the database's
/// matching rules; a name the database treats as the same object must still be read as the same object. Run at
/// compatibility level 120 too, where the deploy reads the package as XML.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture(IngestEncoding.Json)]
[TestFixture(IngestEncoding.Xml)]
public class AccentedNameDeployTests(IngestEncoding encoding) : ObjectScriptDeployFixture
{
    private readonly string _database = "accented_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "AccentedNames";

    protected override void BeforeConnecting()
    {
        RunOnMaster($"CREATE DATABASE [{_database}] COLLATE SQL_Latin1_General_CP1_CI_AS");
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

    private const string Declared = """
        { "Schema": "[dbo]", "Name": "[Größe_Äpfel]",
          "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[Résumé]", "DataType": "NVARCHAR(20)", "Nullable": true },
                       { "Name": "[ÉtatCivil]", "DataType": "int", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_Größe_Äpfel]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" },
                       { "Name": "[IX_Résumé]", "IndexColumns": "[Résumé]" },
                       { "Name": "[ix_ÉtatCivil]", "IndexColumns": "[ÉtatCivil] DESC" } ] }
        """;

    // Names here ignore case, so only a string's case changes what a view returns, #944.
    [Test]
    public void AnIndexedViewInAnotherCase_IsRebuiltOnlyWhereAStringChanged()
    {
        void View(string text) => WriteFile("Indexed Views", "dbo.iv_case.json", $$"""
            { "Schema": "[dbo]", "Name": "[iv_case]", "Definition": "{{text}}",
              "Indexes": [ { "Name": "[ix_iv_case]", "Unique": true, "Clustered": true, "IndexColumns": "[Id]" } ] }
            """);
        WritePackage("", "Indexed Views");
        WriteFile("Tables", "dbo.iv_base.json", """{ "Schema": "[dbo]", "Name": "[iv_base]", "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false } ] }""");
        View("SELECT Id, 'Open' AS St FROM dbo.iv_base");
        try
        {
            DeployOnTheEncodingUnderTest();
            var first = Scalar("SELECT OBJECT_ID(N'dbo.iv_case')");
            View("select id, 'Open' as St from dbo.IV_Base");
            DeployOnTheEncodingUnderTest();
            var recased = Scalar("SELECT OBJECT_ID(N'dbo.iv_case')");
            View("SELECT Id, 'OPEN' AS St FROM dbo.iv_base");
            DeployOnTheEncodingUnderTest();

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.Not.EqualTo(DBNull.Value), "setup: the view was created");
                Assert.That(recased, Is.EqualTo(first), "keywords and names in another case are the same view");
                Assert.That(Convert.ToString(Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.iv_case'))")), Does.Contain("'OPEN'"), "a string in another case is another view");
            });
        }
        finally
        {
            Exec("DROP VIEW IF EXISTS dbo.iv_case; DROP TABLE IF EXISTS dbo.iv_base");
        }
    }

    [Test]
    public void AccentedMixedCaseNames_DeployOnce_AndTheSecondDeployChangesNothing()
    {
        Exec("DROP TABLE IF EXISTS [dbo].[Größe_Äpfel]");
        WritePackage("");
        WriteFile("Tables", "dbo.Größe_Äpfel.json", Declared);

        DeployOnTheEncodingUnderTest();
        var second = DeployOnTheEncodingUnderTest();

        Assert.Multiple(() =>
        {
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Größe_Äpfel') AND name IN (N'Id', N'Résumé', N'ÉtatCivil')"),
                Is.EqualTo(3), "the three columns, as declared");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Größe_Äpfel') AND name IN (N'PK_Größe_Äpfel', N'IX_Résumé', N'ix_ÉtatCivil')"),
                Is.EqualTo(3), "the three indexes, as declared");
        });
    }

    // The objects already exist with their accented letters in the other case. A case-insensitive database holds them as
    // the same objects, so the deploy must adopt them rather than create twins or rebuild them.
    [Test]
    public void ExistingObjectsInTheOtherCase_AreTheDeclaredOnes()
    {
        Exec("DROP TABLE IF EXISTS [dbo].[Größe_Äpfel]");
        Exec("CREATE TABLE [dbo].[GRÖßE_äPFEL] ([ID] INT NOT NULL CONSTRAINT [PK_Größe_Äpfel] PRIMARY KEY CLUSTERED, [rÉsumÉ] NVARCHAR(20) NULL, [éTATcIVIL] INT NULL)");
        Exec("CREATE INDEX [IX_RÉSUMÉ] ON [dbo].[GRÖßE_äPFEL] ([rÉsumÉ])");
        Exec("CREATE INDEX [IX_ÉTATCIVIL] ON [dbo].[GRÖßE_äPFEL] ([éTATcIVIL] DESC)");
        WritePackage("");
        WriteFile("Tables", "dbo.Größe_Äpfel.json", Declared);

        DeployOnTheEncodingUnderTest();
        var second = DeployOnTheEncodingUnderTest();

        Assert.Multiple(() =>
        {
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.tables WHERE name = N'Größe_Äpfel'"), Is.EqualTo(1), "one table, not twins");
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Größe_Äpfel') AND type > 0"), Is.EqualTo(3), "three indexes, not twins");
        });
        Exec("DROP TABLE IF EXISTS [dbo].[Größe_Äpfel]");
    }
}
