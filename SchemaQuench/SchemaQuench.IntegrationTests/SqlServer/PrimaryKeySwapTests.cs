// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A changed primary key or clustered index is replaced by the indexes step, with the table's other replaces, in one
/// transaction, so stored rows the new one refuses leave the old ones, their foreign keys and the table's XML indexes in
/// force. Runs the published tool: each step is its own command, so a refusal cannot undo an earlier step.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class PrimaryKeySwapTests : ObjectScriptDeployFixture
{
    private const string Table = "pks_t", Child = "pks_child", PrimaryKey = "pk_pks_t", UniqueA = "ux_pks_t_a", XmlIndex = "pxml_pks_t", Key = "fk_pks_child_t";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "PrimaryKeySwapProduct";

    private string Qualified(string name) => $"[{MainDb}].[dbo].[{name}]";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        foreach (var t in new[] { Child, Table })
            Exec($"IF OBJECT_ID(N'{Qualified(t)}', N'U') IS NOT NULL DROP TABLE {Qualified(t)}");
        Exec($"DELETE FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Table}'");
    }

    /// <param name="primaryKey">The primary key's columns and clustering.</param>
    /// <param name="uniqueA">The other unique index's columns and clustering.</param>
    /// <param name="xmlIndex">Whether the table declares a primary XML index, which needs the clustered primary key.</param>
    /// <param name="foreignKey">Whether the child declares a foreign key on the primary key's id.</param>
    private void WriteTables((string Columns, bool Clustered) primaryKey, (string Columns, bool Clustered) uniqueA, bool xmlIndex = false, bool foreignKey = false)
    {
        var xml = xmlIndex ? $$""", "XmlIndexes": [ { "Name": "[{{XmlIndex}}]", "IsPrimary": true, "Column": "[x]" } ]""" : "";
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[code]", "DataType": "INT", "Nullable": false },
                           { "Name": "[a]", "DataType": "INT", "Nullable": false }, { "Name": "[x]", "DataType": "XML", "Nullable": true } ],
              "Indexes": [ { "Name": "[{{PrimaryKey}}]", "PrimaryKey": true, "Unique": true, "Clustered": {{(primaryKey.Clustered ? "true" : "false")}}, "IndexColumns": "{{primaryKey.Columns}}" },
                           { "Name": "[{{UniqueA}}]", "Unique": true, "Clustered": {{(uniqueA.Clustered ? "true" : "false")}}, "IndexColumns": "{{uniqueA.Columns}}" } ]{{xml}} }
            """);
        var fk = foreignKey ? $$""", "ForeignKeys": [ { "Name": "[{{Key}}]", "Columns": "[tid]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Table}}]", "RelatedColumns": "[id]" } ]""" : "";
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[tid]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ]{{fk}} }
            """);
    }

    private void DeployedWithRows((string, bool) primaryKey, (string, bool) uniqueA, bool xmlIndex = false, bool foreignKey = false)
    {
        WritePackage("");
        WriteTables(primaryKey, uniqueA, xmlIndex, foreignKey);
        Deploy();
        Exec($"INSERT INTO {Qualified(Table)} (id, code, a, x) VALUES (1, 7, 1, N'<r/>'), (2, 7, 2, N'<r/>')");
        Exec($"INSERT INTO {Qualified(Child)} (id, tid) VALUES (1, 1)");
    }

    // "clustered:id" -- the index's clustering and key columns, or null when it is gone.
    private string Shape(string index) => Scalar(
        $"SELECT LOWER(si.type_desc) + ':' + STUFF((SELECT ',' + c.[name] FROM [{MainDb}].sys.index_columns ic " +
        $"JOIN [{MainDb}].sys.columns c ON c.[object_id] = ic.[object_id] AND c.column_id = ic.column_id " +
        $"WHERE ic.[object_id] = si.[object_id] AND ic.index_id = si.index_id AND ic.is_included_column = 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, '') " +
        $"FROM [{MainDb}].sys.indexes si WHERE si.[object_id] = OBJECT_ID(N'{Qualified(Table)}') AND si.[name] = '{index}'")?.ToString();

    private bool IsPrimaryKey(string index) => Count(
        $"SELECT COUNT(*) FROM [{MainDb}].sys.indexes WHERE [object_id] = OBJECT_ID(N'{Qualified(Table)}') AND [name] = '{index}' AND is_primary_key = 1") == 1;

    private long XmlIndexCount() => Count($"SELECT COUNT(*) FROM [{MainDb}].sys.xml_indexes WHERE [object_id] = OBJECT_ID(N'{Qualified(Table)}')");

    private long ForeignKeyCount() => Count($"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'{Qualified(Child)}')");

    private long PendingRows() => Count($"SELECT COUNT(*) FROM [{MainDb}].SchemaSmith.PendingIndexSwaps WHERE [TableName] = N'{Table}'");

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AChangedPrimaryKeyTheRowsBreak_KeepsTheOldOneAndTheForeignKeyOnIt(bool clustered)
    {
        DeployedWithRows(("[id]", clustered), ("[a]", !clustered), foreignKey: true);

        WriteTables(("[code]", clustered), ("[a]", !clustered), foreignKey: true);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code: " + string.Join(" | ", run.Log));
            Assert.That(Shape(PrimaryKey), Is.EqualTo((clustered ? "clustered" : "nonclustered") + ":id"), "the old primary key stays as it was");
            Assert.That(IsPrimaryKey(PrimaryKey), Is.True);
            Assert.That(Refused($"INSERT INTO {Qualified(Table)} (id, code, a) VALUES (1, 9, 9)"), Is.True, "and refuses a duplicate id");
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the foreign key on it stays");
            CaughtErrorHint.AssertNamesTheStepAndTheCauses(run.Failure, run.Log, "indexes and keys");
        });
    }

    [Test]
    public void AChangedPrimaryKeyTheRowsFit_IsReplaced_AndTheForeignKeyPutBack()
    {
        DeployedWithRows(("[id]", true), ("[a]", false), foreignKey: true);

        WriteTables(("[id]", false), ("[a]", true), foreignKey: true);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Shape(PrimaryKey), Is.EqualTo("nonclustered:id"), "the declared primary key");
            Assert.That(Shape(UniqueA), Is.EqualTo("clustered:a"), "and the clustered index moved to the other key");
            Assert.That(IsPrimaryKey(PrimaryKey), Is.True);
            Assert.That(ForeignKeyCount(), Is.EqualTo(1), "the foreign key is back");
            Assert.That(PendingRows(), Is.Zero, "nothing left pending");
            Assert.That(Deploy().Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType is "index" or "constraint" or "foreignKey"), "and the next deploy changes nothing");
        });
    }

    [Test]
    public void TheClusteredIndexMovingToAKeyTheRowsBreak_KeepsBothOldKeys()
    {
        DeployedWithRows(("[id]", true), ("[a]", false));

        WriteTables(("[id]", false), ("[code]", true));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code: " + string.Join(" | ", run.Log));
            Assert.That(Shape(PrimaryKey), Is.EqualTo("clustered:id"), "the primary key as it was");
            Assert.That(Shape(UniqueA), Is.EqualTo("nonclustered:a"), "the unique index as it was");
            Assert.That(Refused($"INSERT INTO {Qualified(Table)} (id, code, a) VALUES (3, 8, 1)"), Is.True, "which still refuses a duplicate a");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AClusteredPrimaryKeyWithAnXmlIndex_IsReplacedOrKept_WithTheXmlIndex(bool rowsFit)
    {
        DeployedWithRows(("[id]", true), ("[a]", false), xmlIndex: true);
        if (rowsFit) Exec($"UPDATE {Qualified(Table)} SET code = id");

        WriteTables(("[code]", true), ("[a]", false), xmlIndex: true);
        var run = Deploy(expectSuccess: rowsFit);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure is null, Is.EqualTo(rowsFit), string.Join(" | ", run.Log));
            Assert.That(Shape(PrimaryKey), Is.EqualTo(rowsFit ? "clustered:code" : "clustered:id"));
            Assert.That(XmlIndexCount(), Is.EqualTo(1), "the XML index is there either way");
        });
    }

    // The replace takes a clustered key's XML index off inside its transaction; one a script before the step already
    // dropped is created as missing, not dropped a second time.
    [Test]
    public void AScriptBeforeTheStepDroppedTheXmlIndex_TheClusteredKeyIsStillReplaced()
    {
        DeployedWithRows(("[id]", true), ("[a]", false), xmlIndex: true);
        Exec($"UPDATE {Qualified(Table)} SET code = id");

        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Between", "dropxml.sql", $"IF EXISTS (SELECT 1 FROM sys.xml_indexes WHERE [name] = '{XmlIndex}') DROP INDEX [{XmlIndex}] ON dbo.{Table};");
        WriteTables(("[code]", true), ("[a]", false), xmlIndex: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Shape(PrimaryKey), Is.EqualTo("clustered:code"), string.Join(" | ", run.Log));
            Assert.That(XmlIndexCount(), Is.EqualTo(1), "the XML index is back");
        });
    }

    [Test]
    public void ThePreview_ShowsTheReplace_AndChangesNothing()
    {
        DeployedWithRows(("[id]", true), ("[a]", false), foreignKey: true);

        WriteTables(("[id]", false), ("[a]", true), foreignKey: true);
        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"DROP CONSTRAINT [{PrimaryKey}]"), string.Join("\n", run.Log));
            Assert.That(run.Log, Has.Some.Contains($"DROP INDEX [{UniqueA}]"));
            Assert.That(run.Log, Has.Some.Contains("BEGIN TRANSACTION"));
            Assert.That(Shape(PrimaryKey), Is.EqualTo("clustered:id"), "nothing changed");
            Assert.That(Shape(UniqueA), Is.EqualTo("nonclustered:a"));
            Assert.That(ForeignKeyCount(), Is.EqualTo(1));
            Assert.That(PendingRows(), Is.Zero, "and nothing is left pending");
        });
    }

    // An index-only template replaces the same way, by its own procedure; the legacy encoding runs that procedure's XML
    // twin. A key a foreign key uses is kept as it is there, so the child declares none.
    private static IReadOnlyDictionary<string, string> Encoding(bool legacy) =>
        legacy ? new Dictionary<string, string> { ["Target:CompatEncoding"] = "legacy" } : null;

    private void IndexOnlyWithRows((string, bool) primaryKey, (string, bool) uniqueA, bool xmlIndex = false)
    {
        DeployedWithRows(("[id]", true), ("[a]", false), xmlIndex);
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
        WriteTables(primaryKey, uniqueA, xmlIndex);
        File.Delete(Path.Join(TemplateDir, "Tables", Child + ".json"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_AChangedPrimaryKeyTheRowsBreak_KeepsTheOldOne(bool legacy)
    {
        IndexOnlyWithRows(("[code]", true), ("[a]", false));

        var run = Deploy(expectSuccess: false, settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code: " + string.Join(" | ", run.Log));
            Assert.That(Shape(PrimaryKey), Is.EqualTo("clustered:id"), "the old primary key stays as it was");
            Assert.That(Refused($"INSERT INTO {Qualified(Table)} (id, code, a) VALUES (1, 9, 9)"), Is.True, "and refuses a duplicate id");
            CaughtErrorHint.AssertNamesTheStepAndTheCauses(run.Failure, run.Log, "indexes and keys");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexOnlyTemplate_TheClusteredIndexMovingToTheOtherKey_IsReplaced(bool legacy)
    {
        IndexOnlyWithRows(("[id]", false), ("[a]", true));

        Deploy(settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(Shape(PrimaryKey), Is.EqualTo("nonclustered:id"));
            Assert.That(Shape(UniqueA), Is.EqualTo("clustered:a"));
            Assert.That(IsPrimaryKey(PrimaryKey), Is.True);
        });
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public void AnIndexOnlyTemplate_AClusteredPrimaryKeyWithAnXmlIndex_IsReplacedOrKept_WithTheXmlIndex(bool legacy, bool rowsFit)
    {
        IndexOnlyWithRows(("[code]", true), ("[a]", false), xmlIndex: true);
        if (rowsFit) Exec($"UPDATE {Qualified(Table)} SET code = id");

        var run = Deploy(expectSuccess: rowsFit, settings: Encoding(legacy));

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure is null, Is.EqualTo(rowsFit), string.Join(" | ", run.Log));
            Assert.That(Shape(PrimaryKey), Is.EqualTo(rowsFit ? "clustered:code" : "clustered:id"));
            Assert.That(XmlIndexCount(), Is.EqualTo(1), "the XML index is there either way");
        });
    }
}
