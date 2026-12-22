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
    private const string Late = "uks_zlate";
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
        foreach (var t in new[] { Child, Late, Parent })
            Exec($"IF OBJECT_ID(N'{Qualified(t)}', N'U') IS NOT NULL DROP TABLE {Qualified(t)}");
        Exec($"DELETE FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Parent}'");
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    /// <param name="key">The unique key's columns and options, as the index's JSON after its name.</param>
    private void WriteTables(string key, string related = "[a]", string online = null)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Parent}}]",{{(online == null ? "" : $" \"OnlineApply\": \"{online}\",")}}
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "INT", "Nullable": false },
                           { "Name": "[b]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                           { "Name": "[{{UniqueKey}}]", "Unique": true, {{key}} } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[pa]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "ForeignKeys": [ { "Name": "[{{Key}}]", "Columns": "[pa]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "{{related}}" } ] }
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

    // The replace commits with its table; a later failure in the same step (here a new unique index on another table
    // over repeated values) must not leave the tables that reference the replaced key without their foreign keys.
    private void WriteLateTable(bool withIndex) => WriteFile("Tables", Late + ".json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Late}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[v]", "DataType": "INT", "Nullable": false } ],
          "Indexes": [ { "Name": "[pk_{{Late}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" }{{(withIndex ? $", {{ \"Name\": \"[ux_{Late}_v]\", \"Unique\": true, \"IndexColumns\": \"[v]\" }}" : "")}} ] }
        """);

    [Test]
    public void AReplacedKey_ALaterFailureInTheStep_LeavesTheForeignKeysOnIt()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 8)");
        WriteLateTable(withIndex: false);
        Deploy();
        Exec($"INSERT INTO {Qualified(Late)} (id, v) VALUES (1, 5), (2, 5)");

        WriteTables("\"IndexColumns\": \"[a]\", \"IncludeColumns\": \"[b]\"");
        WriteLateTable(withIndex: true);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the late unique index meets repeated values: " + string.Join(" | ", run.Log));
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the declared foreign key on the replaced key is in force");
            Assert.That(Refused($"INSERT INTO {Qualified(Child)} (id, pa) VALUES (2, 99)"), Is.True, "and refuses an orphan");
        });

        Exec($"DELETE FROM {Qualified(Late)} WHERE id = 2");
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:a,+b"), "the next run makes the change");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1));
        });
    }

    // A key that moves to other columns takes its foreign key with it: the old one cannot come back on the new key, so the
    // foreign-key step creates the declared one.
    [Test]
    public void AKeyMovedToOtherColumns_WithItsForeignKey_IsReplaced()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 7), (2, 2, 8)");
        Exec($"UPDATE {Qualified(Child)} SET pa = NULL");
        WriteTables("\"IndexColumns\": \"[b]\"", related: "[b]");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:b"), "the key as declared: " + string.Join(" | ", run.Log));
            Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_key_columns fkc JOIN [{MainDb}].sys.foreign_keys fk ON fk.[object_id] = fkc.constraint_object_id " +
                              $"WHERE fk.[name] = '{Key}' AND COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) = 'b'"), Is.EqualTo(1), "and the foreign key on its new column");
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

    private void IndexOnlyWithRows(string rows, string newKey, string online = null)
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", rows);
        Exec($"DROP TABLE {Qualified(Child)}");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", Folders, "Between");
        WriteTables(newKey, online: online);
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

    // A replace holds the table to the end of its transaction, so it is not online: Prefer builds it plain and says why,
    // Require refuses it before anything changes. The legacy encoding runs the XML twin.
    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_PreferOnline_AChangedUniqueKey_IsReplacedPlain_AndSaysWhy(bool legacy)
    {
        IndexOnlyWithRows("(1, 1, 7), (2, 2, 8)", "\"IndexColumns\": \"[b]\"", online: "Prefer");

        var run = Deploy(settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:b"), "the key as declared");
            Assert.That(run.Log, Has.Some.Contains($"[{UniqueKey}] (offline: a changed unique key is replaced in one transaction"), string.Join(" | ", run.Log));
            Assert.That(run.Log, Has.None.Contains("ONLINE = ON"), "built with the plain statement");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_RequireOnline_AChangedUniqueKey_IsRefusedBeforeItIsReplaced(bool legacy)
    {
        IndexOnlyWithRows("(1, 1, 7), (2, 2, 8)", "\"IndexColumns\": \"[b]\"", online: "Require");

        var run = Deploy(expectSuccess: false, settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, string.Join(" | ", run.Log));
            Assert.That(string.Join(" | ", run.Log) + run.Failure, Does.Contain("cannot be built online").And.Contain($"[{UniqueKey}] (a changed unique key is replaced in one transaction"));
            Assert.That(KeyShape(), Is.EqualTo("index:a"), "the key as it was");
        });
    }

    [Test]
    public void ARefusedReplace_StaysPending_AndTheResumedDeployReplacesTheKeyOnceTheRowsFit()
    {
        DeployedWithRows("\"IndexColumns\": \"[a]\"", "(1, 1, 1), (2, 2, 1)");
        WriteTables("\"IndexColumns\": \"[b]\"", related: "[b]");

        var refused = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", refused.Log));
            Assert.That(KeyShape(), Is.EqualTo("index:a"), "the old key stays");
            Assert.That(PendingRows(), Is.EqualTo(1), "the refused replace is still owed");
        });

        Exec($"UPDATE {Qualified(Parent)} SET b = 2 WHERE id = 2");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(KeyShape(), Is.EqualTo("index:b"), "the resumed run replaced the key as declared");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1));
            Assert.That(PendingRows(), Is.Zero);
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
