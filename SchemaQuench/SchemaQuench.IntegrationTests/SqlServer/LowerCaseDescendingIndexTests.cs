// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// The direction in IndexColumns is a word of the language, so it counts in any case. In a case-sensitive database, as the
/// suite's are, "desc" was read as part of the column's name, and "asc" was in any case and any database.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class LowerCaseDescendingIndexTests : ObjectScriptDeployFixture
{
    private const string Table = "lcd_t", View = "lcd_v";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "LowerCaseDescending";

    [TearDown]
    public void DropThem()
    {
        Exec($"IF OBJECT_ID(N'dbo.{View}', N'V') IS NOT NULL DROP VIEW dbo.{View}");
        Exec($"IF OBJECT_ID(N'dbo.{Table}', N'U') IS NOT NULL DROP TABLE dbo.{Table}");
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void AnIndexDeclaredWithItsDirectionInAnyCase_TakesIt_AndDeploysOnce(bool legacyEncoding, bool indexOnly)
    {
        if (legacyEncoding) UseTheLegacyEncodingDatabase();
        Assert.That(Scalar("SELECT CASE WHEN 'a' = 'A' COLLATE DATABASE_DEFAULT THEN 1 ELSE 0 END"), Is.Zero, "the database keeps case apart");
        if (indexOnly)
        {
            Exec($"CREATE TABLE dbo.{Table} (id INT NOT NULL, Code INT NOT NULL)");
            WritePackageWith(", \"IndexOnlyTableQuenches\": true", "", "Indexed Views");
        }
        else
        {
            WritePackage("", "Indexed Views");
            WriteFile("Indexed Views", $"dbo.{View}.json", $$"""
                { "Schema": "[dbo]", "Name": "[{{View}}]", "Definition": "SELECT id, Code FROM dbo.{{Table}}",
                  "Indexes": [ { "Name": "[cx_lcd]", "Unique": true, "Clustered": true, "IndexColumns": "[id] ASC, [Code] desc" } ] }
                """);
        }
        WriteFile("Tables", $"dbo.{Table}.json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[Code]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[ix_lcd]", "IndexColumns": "[Code] desc, [id] asc" }, { "Name": "[ix_lcd_asc]", "IndexColumns": "[id] ASC" } ] }
            """);

        Deploy();
        var second = Deploy();

        Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
        Assert.That(DescendingKeys("ix_lcd"), Is.EqualTo("Code"));
        if (!indexOnly) Assert.That(DescendingKeys("cx_lcd"), Is.EqualTo("Code"));
    }

    private object DescendingKeys(string index) => Scalar(
        "SELECT c.[name] FROM sys.indexes i JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.is_descending_key = 1 " +
        $"JOIN sys.columns c ON c.[object_id] = ic.[object_id] AND c.column_id = ic.column_id WHERE i.[name] = '{index}'");
}
