// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A clustered primary key that changes to nonclustered on other columns, while the table gains a new clustered index:
/// the new clustered index needs the slot the key holds, and the key's replace must still leave the old key in force
/// when the stored rows refuse the new one.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class ClusteredKeySwapTests : ObjectScriptDeployFixture
{
    private const string Table = "cks_t", Key = "pk_cks_t", Clustered = "cix_cks_t_d";
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ClusteredKeySwapProduct";

    private string Qualified => $"[{MainDb}].[dbo].[{Table}]";

    [SetUp]
    [TearDown]
    public void DropIt()
    {
        Exec($"IF OBJECT_ID(N'{Qualified}', N'U') IS NOT NULL DROP TABLE {Qualified}");
        Exec($"DELETE FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Table}'");
    }

    // How the template runs: as part of a table deploy, or index-only, whose legacy encoding runs the procedure's XML twin.
    public enum Path { Tables, IndexOnly, IndexOnlyLegacy }

    private static IReadOnlyDictionary<string, string> Settings(Path path) =>
        path == Path.IndexOnlyLegacy ? new Dictionary<string, string> { ["Target:CompatEncoding"] = "legacy" } : null;

    private void WriteTable(bool changed)
    {
        var indexes = changed
            ? $$"""
              { "Name": "[{{Key}}]", "PrimaryKey": true, "Unique": true, "Clustered": false, "IndexColumns": "[code]" },
              { "Name": "[{{Clustered}}]", "Clustered": true, "IndexColumns": "[d]" }
              """
            : $$"""{ "Name": "[{{Key}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" }""";
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[code]", "DataType": "INT", "Nullable": false },
                           { "Name": "[d]", "DataType": "DATE", "Nullable": false } ],
              "Indexes": [ {{indexes}} ] }
            """);
    }

    private void DeployedWithRows(string rows, Path path)
    {
        WritePackage(Folders, "Between");
        WriteFile("Between", "noop.sql", "SELECT 1;");
        WriteTable(changed: false);
        Deploy();
        Exec($"INSERT INTO {Qualified} (id, code, d) VALUES {rows}");
        if (path != Path.Tables) WritePackageWith(", \"IndexOnlyTableQuenches\": true", Folders, "Between");
        WriteTable(changed: true);
    }

    private string IndexShape(string name) => Scalar(
        $"SELECT si.type_desc + ':' + CASE WHEN si.is_primary_key = 1 THEN 'pk:' ELSE '' END + " +
        $"STUFF((SELECT ',' + c.[name] FROM [{MainDb}].sys.index_columns ic JOIN [{MainDb}].sys.columns c ON c.[object_id] = ic.[object_id] AND c.column_id = ic.column_id " +
        $"WHERE ic.[object_id] = si.[object_id] AND ic.index_id = si.index_id AND ic.key_ordinal > 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, '') " +
        $"FROM [{MainDb}].sys.indexes si WHERE si.[object_id] = OBJECT_ID(N'{Qualified}') AND si.[name] = '{name}'")?.ToString();

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    [TestCase(Path.Tables)]
    [TestCase(Path.IndexOnly)]
    [TestCase(Path.IndexOnlyLegacy)]
    public void AClusteredKeyMadeNonclusteredOnColumnsTheRowsRepeat_WithANewClusteredIndex_KeepsTheOldKey(Path path)
    {
        DeployedWithRows("(1, 5, '2026-01-01'), (2, 5, '2026-01-02')", path);

        var run = Deploy(expectSuccess: false, settings: Settings(path));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code, so the deploy fails: " + string.Join(" | ", run.Log));
            Assert.That(IndexShape(Key), Is.EqualTo("CLUSTERED:pk:id"), "the old key stays as it was");
            Assert.That(Refused($"INSERT INTO {Qualified} (id, code, d) VALUES (1, 9, '2026-01-03')"), Is.True,
                "the old key still refuses a repeated id");
        });
    }

    [TestCase(Path.Tables)]
    [TestCase(Path.IndexOnly)]
    [TestCase(Path.IndexOnlyLegacy)]
    public void AClusteredKeyMadeNonclustered_WithANewClusteredIndex_TheRowsFit_EndsAsDeclared(Path path)
    {
        DeployedWithRows("(1, 5, '2026-01-01'), (2, 6, '2026-01-02')", path);

        var run = Deploy(settings: Settings(path));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, string.Join(" | ", run.Log));
            Assert.That(IndexShape(Key), Is.EqualTo("NONCLUSTERED:pk:code"));
            Assert.That(IndexShape(Clustered), Is.EqualTo("CLUSTERED:d"));
        });
    }
}
