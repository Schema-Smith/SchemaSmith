// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A changed unique index or unique constraint is replaced by the indexes step in one transaction, with the foreign keys
/// that use it, so stored rows the new one refuses leave the old one and its foreign keys in force. The modified-tables
/// step records it in SchemaSmith.PendingIndexSwaps, so a deploy resumed at the indexes step still replaces it.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class UniqueKeySwapTests : ObjectScriptDeployFixture
{
    private const string Parent = "uks_parent", Child = "uks_child", UniqueKey = "ux_uks_parent", Key = "fk_uks_child_parent";
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private string _checkpointDir = "";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "UniqueKeySwapProduct";

    private string Qualified(string name) => $"[{MainDb}].[dbo].[{name}]";

    [SetUp]
    public void StartClean()
    {
        DropThem();
        _checkpointDir = Path.Join(Path.GetTempPath(), $"Checkpoint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_checkpointDir);
    }

    [TearDown]
    public void DropThem()
    {
        foreach (var t in new[] { Child, Parent })
            Exec($"IF OBJECT_ID(N'{Qualified(t)}', N'U') IS NOT NULL DROP TABLE {Qualified(t)}");
        Exec($"DELETE FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Parent}'");
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    /// <param name="key">The unique key's columns and options, as the index's JSON after its name.</param>
    private void WriteTables(string key)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Parent}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "INT", "Nullable": false },
                           { "Name": "[b]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                           { "Name": "[{{UniqueKey}}]", "Unique": true, {{key}} } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[pa]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "ForeignKeys": [ { "Name": "[{{Key}}]", "Columns": "[pa]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[a]" } ] }
            """);
    }

    private void DeployedWithRows(string key, string rows)
    {
        WritePackage(Folders, "Between");
        WriteFile("Between", "noop.sql", "SELECT 1;");
        WriteTables(key);
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, a, b) VALUES {rows}");
        Exec($"INSERT INTO {Qualified(Child)} (id, pa) VALUES (1, 1)");
    }

    private string KeyShape() => Scalar(
        $"SELECT CASE WHEN si.is_unique_constraint = 1 THEN 'constraint:' ELSE 'index:' END + " +
        $"STUFF((SELECT ',' + CASE WHEN ic.is_included_column = 1 THEN '+' ELSE '' END + c.[name] FROM [{MainDb}].sys.index_columns ic " +
        $"JOIN [{MainDb}].sys.columns c ON c.[object_id] = ic.[object_id] AND c.column_id = ic.column_id " +
        $"WHERE ic.[object_id] = si.[object_id] AND ic.index_id = si.index_id ORDER BY ic.is_included_column, ic.key_ordinal, c.[name] FOR XML PATH('')), 1, 1, '') " +
        $"FROM [{MainDb}].sys.indexes si WHERE si.[object_id] = OBJECT_ID(N'{Qualified(Parent)}') AND si.[name] = '{UniqueKey}'")?.ToString();

    private long ForeignKeyCount() =>
        Count($"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'{Qualified(Child)}') AND [name] = '{Key}'");

    private long PendingRows() => Count($"SELECT COUNT(*) FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Parent}'");

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    [Test]
    public void AChangedUniqueKeyAForeignKeyUses_TheRowsBreak_KeepsTheKeyAndTheForeignKey()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 7)");
        WriteTables("\"IndexColumns\": \"[b]\"");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b, so the deploy fails: " + string.Join(" | ", run.Log));
            Assert.That(KeyShape(), Is.EqualTo("index:a"), "the old key stays as it was");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the foreign key on it stays");
            Assert.That(Refused($"INSERT INTO {Qualified(Child)} (id, pa) VALUES (2, 99)"), Is.True, "the foreign key still refuses a row with no parent");
            Assert.That(Refused($"INSERT INTO {Qualified(Parent)} (id, a, b) VALUES (3, 1, 8)"), Is.True, "the old key still refuses a repeated a");
        });
    }

    [Test]
    public void AChangedUniqueKeyAForeignKeyUses_TheRowsFit_IsReplaced_AndTheForeignKeyPutBack()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 8)");
        WriteTables("\"IndexColumns\": \"[a]\", \"IncludeColumns\": \"[b]\"");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:a,+b"), "the key as declared");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the foreign key is put back");
            Assert.That(Refused($"INSERT INTO {Qualified(Child)} (id, pa) VALUES (2, 99)"), Is.True, "and enforced");
            Assert.That(run.Log, Has.Some.Contains($"Replacing index [dbo].[{Parent}].[{UniqueKey}] in one transaction"));
            Assert.That(PendingRows(), Is.Zero, "the replaced key leaves nothing pending");
        });
    }

    [Test]
    public void AChangedUniqueConstraintTheRowsBreak_KeepsTheOldConstraint()
    {
        DeployedWithRows("\"UniqueConstraint\": true, \"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 7)");
        WriteTables("\"UniqueConstraint\": true, \"IndexColumns\": \"[b]\"");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(KeyShape(), Is.EqualTo("constraint:a"), "the old constraint stays as it was");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the foreign key on it stays");
        });
    }

    // An index-only template replaces a changed unique key by the same one-transaction unit. A key a foreign key uses is
    // kept as it is there, so these tables have none. The legacy encoding runs the procedure's XML twin.
    private static IReadOnlyDictionary<string, string> Encoding(bool legacy) =>
        legacy ? new Dictionary<string, string> { ["Target:CompatEncoding"] = "legacy" } : null;

    private void IndexOnlyWithRows(string rows, string newKey)
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", rows);
        Exec($"DROP TABLE {Qualified(Child)}");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", Folders, "Between");
        WriteTables(newKey);
        File.Delete(Path.Join(TemplateDir, "Tables", Child + ".json"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_AChangedUniqueKeyTheRowsBreak_KeepsTheOldKey(bool legacy)
    {
        IndexOnlyWithRows("(1, 1, 7), (2, 2, 7)", "\"IndexColumns\": \"[b]\"");

        var run = Deploy(expectSuccess: false, settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(KeyShape(), Is.EqualTo("index:a"), "the old key stays as it was");
            Assert.That(Refused($"INSERT INTO {Qualified(Parent)} (id, a, b) VALUES (3, 1, 8)"), Is.True, "and still refuses a repeated a");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_AChangedUniqueKeyTheRowsFit_IsReplaced(bool legacy)
    {
        IndexOnlyWithRows("(1, 1, 7), (2, 2, 8)", "\"IndexColumns\": \"[b]\"");

        var run = Deploy(settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:b"), "the key as declared");
            Assert.That(run.Log, Has.Some.Contains($"Replacing index [dbo].[{Parent}].[{UniqueKey}] in one transaction"));
        });
    }

    [Test]
    public void AResumedDeploy_ReplacesTheUniqueKeyTheStoppedRunLeftForTheIndexesStep()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 8)");
        WriteTables("\"IndexColumns\": \"[a]\", \"IncludeColumns\": \"[b]\"");
        WriteFile("Between", "stop.sql", "SELECT * FROM dbo.uks_no_such_table;");

        var stopped = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.That(stopped.Failure, Is.Not.Null, "the between script stops the first run: " + string.Join(" | ", stopped.Log));
        Assert.That(KeyShape(), Is.EqualTo("index:a"), "the stopped run left the key for the indexes step");

        WriteFile("Between", "stop.sql", "SELECT 1;");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:a,+b"), "the resumed run replaced the key as declared");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1));
            Assert.That(PendingRows(), Is.Zero);
        });
    }

    [Test]
    public void ThePreview_ShowsTheReplaceAsOneUnit_ChangesNothing_AndLeavesNothingPending()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 8)");
        WriteTables("\"IndexColumns\": \"[a]\", \"IncludeColumns\": \"[b]\"");

        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"Replacing index [dbo].[{Parent}].[{UniqueKey}] in one transaction"), "the preview shows the replace");
            Assert.That(run.Log.Count(l => l.Contains($"Dropping index [dbo].[{Parent}].[{UniqueKey}]")), Is.Zero, "and no separate drop");
            Assert.That(KeyShape(), Is.EqualTo("index:a"), "nothing changed");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1));
            Assert.That(PendingRows(), Is.Zero, "the preview's list goes with it");
        });
    }
}
