// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// ALTER COLUMN needs the indexes and foreign keys on a column off while it runs, and the indexes step puts them back.
/// Stored rows that the declared unique index or foreign key refuses under the column's new definition, or a NULL in a
/// column declared NOT NULL under one, are found before anything is dropped: the deploy stops with the column and every
/// key as they were, and the log names each key and its row count.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class KeysOnAChangingColumnTests : ObjectScriptDeployFixture
{
    private const string Parent = "kcc_p", Child = "kcc_c", CaseSensitive = "Latin1_General_CS_AS", CaseInsensitive = "Latin1_General_CI_AS";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "KeysOnAChangingColumnProduct";

    private string Qualified(string name) => $"[{MainDb}].[dbo].[{name}]";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        foreach (var t in new[] { Child, Parent })
            Exec($"IF OBJECT_ID(N'{Qualified(t)}', N'U') IS NOT NULL DROP TABLE {Qualified(t)}");
    }

    /// <summary>The declared column definitions; each test changes one and leaves the rest as deployed.</summary>
    private sealed record Shape(string UCollation = CaseSensitive, string DType = "DATETIME2", bool NNullable = true,
                                string KCollation = CaseInsensitive, string RType = "INT", bool RNullable = true, string RRelated = "[id]",
                                string NType = "INT", string ChildKCollation = null, bool KeepUndeclaredKeys = false);

    private void WriteTables(Shape s)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Parent}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[u]", "DataType": "VARCHAR(10)", "Collation": "{{s.UCollation}}", "Nullable": true },
                           { "Name": "[d]", "DataType": "{{s.DType}}", "Nullable": true },
                           { "Name": "[n]", "DataType": "{{s.NType}}", "Nullable": {{(s.NNullable ? "true" : "false")}} },
                           { "Name": "[k]", "DataType": "VARCHAR(10)", "Collation": "{{s.KCollation}}", "Nullable": false },
                           { "Name": "[big]", "DataType": "BIGINT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                           { "Name": "[ux_{{Parent}}_u]", "Unique": true, "IndexColumns": "[u]" },
                           { "Name": "[ux_{{Parent}}_d]", "Unique": true, "IndexColumns": "[d]" },
                           { "Name": "[ux_{{Parent}}_n]", "Unique": true, "IndexColumns": "[n]" },
                           { "Name": "[ux_{{Parent}}_k]", "Unique": true, "IndexColumns": "[k]" },
                           { "Name": "[ux_{{Parent}}_big]", "Unique": true, "IndexColumns": "[big]" } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",{{(s.KeepUndeclaredKeys ? " \"DropForeignKeysRemovedFromProduct\": false," : "")}}
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[pk]", "DataType": "VARCHAR(10)", "Collation": "{{s.ChildKCollation ?? s.KCollation}}", "Nullable": true },
                           { "Name": "[r]", "DataType": "{{s.RType}}", "Nullable": {{(s.RNullable ? "true" : "false")}} } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "ForeignKeys": [ { "Name": "[fk_{{Child}}_p]", "Columns": "[pk]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[k]" },
                               { "Name": "[fk_{{Child}}_r]", "Columns": "[r]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "{{s.RRelated}}" } ] }
            """);
    }

    // Parent rows: u 'a'/'A' (distinct only case-sensitively), d two times on one day, n NULL/1, k 'A'/'B', big 100/200.
    // Child rows: pk 'a' (matches 'A' only case-insensitively) with r 1, and a row with both NULL.
    private void Deployed(string childRows = "(1, 'a', 1), (2, NULL, NULL)", Shape shape = null)
    {
        WritePackage("");
        WriteTables(shape ?? new Shape());
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, u, d, n, k, big) VALUES (1, 'a', '2026-01-01T10:00:00', NULL, 'A', 100), (2, 'A', '2026-01-01T11:00:00', 1, 'B', 200)");
        Exec($"INSERT INTO {Qualified(Child)} (id, pk, r) VALUES {childRows}");
    }

    private string ColumnType(string table, string column) => Scalar(
        $"SELECT TYPE_NAME(c.user_type_id) + ISNULL(' ' + c.collation_name, '') + CASE WHEN c.is_nullable = 1 THEN ' NULL' ELSE ' NOT NULL' END " +
        $"FROM [{MainDb}].sys.columns c WHERE c.[object_id] = OBJECT_ID(N'{Qualified(table)}') AND c.[name] = '{column}'")?.ToString();

    private bool IndexExists(string index) => Count(
        $"SELECT COUNT(*) FROM [{MainDb}].sys.indexes WHERE [object_id] = OBJECT_ID(N'{Qualified(Parent)}') AND [name] = '{index}'") == 1;

    private bool ForeignKeyExists(string key) => Count(
        $"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'{Qualified(Child)}') AND [name] = '{key}'") == 1;

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    private static string Log(DeployResult run) => string.Join(" | ", run.Log);

    [Test]
    public void AUniqueIndex_TheTypeChangeMakesRowsRepeat_KeepsTheColumnAndTheIndex()
    {
        Deployed();

        WriteTables(new Shape(DType: "DATE"));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows fall on one day: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[ux_{Parent}_d] as declared: 2 row(s)"), Log(run));
            Assert.That(ColumnType(Parent, "d"), Is.EqualTo("datetime2 NULL"), "the column as it was");
            Assert.That(IndexExists($"ux_{Parent}_d"), Is.True, "and the index on it");
        });
    }

    [Test]
    public void AUniqueIndex_TheCollationChangeMakesRowsRepeat_KeepsTheColumnAndTheIndex()
    {
        Deployed();

        WriteTables(new Shape(UCollation: CaseInsensitive));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "'a' and 'A' are one value case-insensitively: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[ux_{Parent}_u] as declared: 2 row(s)"), Log(run));
            Assert.That(ColumnType(Parent, "u"), Is.EqualTo($"varchar {CaseSensitive} NULL"), "the column as it was");
            Assert.That(IndexExists($"ux_{Parent}_u"), Is.True, "and the index on it");
            Assert.That(Refused($"INSERT INTO {Qualified(Parent)} (id, u, k) VALUES (3, 'a', 'C')"), Is.True, "which still refuses a repeat");
        });
    }

    [Test]
    public void AUniqueIndex_ANullInAColumnDeclaredNotNull_KeepsTheColumnAndTheIndex()
    {
        Deployed();

        WriteTables(new Shape(NNullable: false));
        Assert.That(Deploy(whatIf: true).WouldFail(), Is.EqualTo($"column [dbo].[{Parent}].[n]: 1 row(s) hold NULL"));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "a row holds NULL in n: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[{Parent}].[n] as declared NOT NULL: 1 row(s)"), Log(run));
            Assert.That(ColumnType(Parent, "n"), Is.EqualTo("int NULL"), "the column as it was");
            Assert.That(IndexExists($"ux_{Parent}_n"), Is.True, "and the index on it");
        });
    }

    [Test]
    public void AForeignKey_TheCollationChangeLeavesARowWithoutItsParent_KeepsTheColumnsAndTheKey()
    {
        Deployed();

        WriteTables(new Shape(KCollation: CaseSensitive));
        Assert.That(Deploy(whatIf: true).WouldFail(), Is.EqualTo($"foreignKey [dbo].[{Child}].[fk_{Child}_p]: 1 row(s) have no matching row in [dbo].[{Parent}]"));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "'a' matches 'A' only case-insensitively: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[fk_{Child}_p] as declared: 1 row(s)"), Log(run));
            Assert.That(ColumnType(Child, "pk"), Is.EqualTo($"varchar {CaseInsensitive} NULL"), "the columns as they were");
            Assert.That(ColumnType(Parent, "k"), Is.EqualTo($"varchar {CaseInsensitive} NOT NULL"));
            Assert.That(ForeignKeyExists($"fk_{Child}_p"), Is.True, "and the key");
            Assert.That(IndexExists($"ux_{Parent}_k"), Is.True, "and the index it references");
        });
    }

    [Test]
    public void AForeignKey_ATypeChangeWithTheKeyRepointed_KeepsTheColumnAndTheOldKey()
    {
        Deployed();

        WriteTables(new Shape(RType: "BIGINT", RRelated: "[big]"));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "no parent has big = 1: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[fk_{Child}_r] as declared: 1 row(s)"), Log(run));
            Assert.That(ColumnType(Child, "r"), Is.EqualTo("int NULL"), "the column as it was");
            Assert.That(ForeignKeyExists($"fk_{Child}_r"), Is.True, "and the old key");
            Assert.That(Refused($"INSERT INTO {Qualified(Child)} (id, r) VALUES (3, 9)"), Is.True, "which still refuses an orphan");
        });
    }

    [Test]
    public void AForeignKey_ANullInAColumnDeclaredNotNull_KeepsTheColumnAndTheKey()
    {
        Deployed();

        WriteTables(new Shape(RNullable: false));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "a child row holds NULL in r: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[{Child}].[r] as declared NOT NULL: 1 row(s)"), Log(run));
            Assert.That(ColumnType(Child, "r"), Is.EqualTo("int NULL"), "the column as it was");
            Assert.That(ForeignKeyExists($"fk_{Child}_r"), Is.True, "and the key");
        });
    }

    // SQL Server refuses a foreign key whose two sides differ in type (1778) or collation (1757), so a referenced column
    // that changes while the referencing one does not cannot get its keys back: no row breaks them, the add does.
    [Test]
    public void AForeignKey_TheReferencedColumnChangesTypeAndTheReferencingOneDoesNot_KeepsTheColumnAndTheKey()
    {
        Deployed(shape: new Shape(RRelated: "[n]"));

        WriteTables(new Shape(RRelated: "[n]", NType: "BIGINT"));
        var preview = Deploy(expectSuccess: false, whatIf: true);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure?.Error, Does.Contain($"[fk_{Child}_r]: its columns would differ in type"), "no row decides it, so the preview fails too: " + Log(preview));
            Assert.That(run.Failure, Is.Not.Null, "an int key cannot reference a bigint column: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[fk_{Child}_r] as declared"), Log(run));
            Assert.That(ColumnType(Parent, "n"), Is.EqualTo("int NULL"), "the column as it was");
            Assert.That(ForeignKeyExists($"fk_{Child}_r"), Is.True, "and the key");
            Assert.That(Refused($"INSERT INTO {Qualified(Child)} (id, r) VALUES (3, 9)"), Is.True, "which still refuses an orphan");
        });
    }

    [Test]
    public void AForeignKey_TheReferencedColumnChangesCollationAndTheReferencingOneDoesNot_KeepsTheColumnAndTheKey()
    {
        Deployed("(1, 'A', 1), (2, NULL, NULL)");

        WriteTables(new Shape(KCollation: CaseSensitive, ChildKCollation: CaseInsensitive));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the key's two sides would differ in collation: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[fk_{Child}_p] as declared"), Log(run));
            Assert.That(ColumnType(Parent, "k"), Is.EqualTo($"varchar {CaseInsensitive} NOT NULL"), "the column as it was");
            Assert.That(ForeignKeyExists($"fk_{Child}_p"), Is.True, "and the key");
        });
    }

    private string ComputedTable(string collation) =>
        "{ \"Schema\": \"[dbo]\", \"Name\": \"[" + Parent + "]\", " +
        "\"Columns\": [ { \"Name\": \"[id]\", \"DataType\": \"INT\", \"Nullable\": false }, " +
        "{ \"Name\": \"[u]\", \"DataType\": \"VARCHAR(10)\", \"Collation\": \"" + collation + "\", \"Nullable\": true }, " +
        "{ \"Name\": \"[cu]\", \"DataType\": \"VARCHAR(10)\", \"Nullable\": true, \"ComputedExpression\": \"[u] + ''\", \"Persisted\": true } ], " +
        "\"Indexes\": [ { \"Name\": \"[pk_" + Parent + "]\", \"PrimaryKey\": true, \"Unique\": true, \"Clustered\": true, \"IndexColumns\": \"[id]\" }, " +
        "{ \"Name\": \"[ux_" + Parent + "_cu]\", \"Unique\": true, \"IndexColumns\": \"[cu]\" } ] }";

    [Test]
    public void AUniqueIndexOnAComputedColumn_TheChangeMakesItsValuesRepeat_KeepsTheColumnAndTheIndex()
    {
        WritePackage("");
        WriteFile("Tables", Parent + ".json", ComputedTable(CaseSensitive));
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, u) VALUES (1, 'a'), (2, 'A')");

        WriteFile("Tables", Parent + ".json", ComputedTable(CaseInsensitive));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "'a' and 'A' repeat case-insensitively: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[ux_{Parent}_cu] as declared"), Log(run));
            Assert.That(ColumnType(Parent, "u"), Is.EqualTo($"varchar {CaseSensitive} NULL"), "the column as it was");
            Assert.That(IndexExists($"ux_{Parent}_cu"), Is.True, "and the index");
        });
    }

    // A foreign key the package does not declare, on a table that keeps such keys, still has to come off for its column's
    // change; it goes back on after.
    [Test]
    public void AnUndeclaredForeignKeyOnAChangingColumn_IsPutBack()
    {
        Deployed("(1, 'A', 1), (2, NULL, 1)", new Shape(KeepUndeclaredKeys: true));
        Exec($"ALTER TABLE {Qualified(Child)} ADD CONSTRAINT [fk_{Child}_hand] FOREIGN KEY ([r]) REFERENCES {Qualified(Parent)} ([n])");

        WriteTables(new Shape(RNullable: false, KeepUndeclaredKeys: true));
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(Child, "r"), Is.EqualTo("int NOT NULL"), "the change is made: " + Log(run));
            Assert.That(ForeignKeyExists($"fk_{Child}_hand"), Is.True, "and the key it had to take off is back");
            Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].sys.foreign_keys WHERE [name] = 'fk_{Child}_hand' AND is_not_trusted = 0"), Is.EqualTo(1),
                "trusted, as it was");
        });
    }

    // A kept key that could not come back is refused by name before anything changes, as a declared one is.
    [Test]
    public void AnUndeclaredForeignKeyThatCouldNotComeBack_KeepsTheColumnAndTheKey()
    {
        Deployed(shape: new Shape(KeepUndeclaredKeys: true));
        Exec($"ALTER TABLE {Qualified(Child)} ADD CONSTRAINT [fk_{Child}_hand] FOREIGN KEY ([r]) REFERENCES {Qualified(Parent)} ([n])");

        WriteTables(new Shape(NType: "BIGINT", KeepUndeclaredKeys: true));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "an int key cannot reference a bigint column: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"[fk_{Child}_hand] as declared"), Log(run));
            Assert.That(ColumnType(Parent, "n"), Is.EqualTo("int NULL"), "the column as it was");
            Assert.That(ForeignKeyExists($"fk_{Child}_hand"), Is.True, "and the key");
            Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = 'fk_{Child}_hand'"), Is.EqualTo(0),
                "with nothing recorded to put back");
        });
    }

    // On a table that drops the keys the package does not declare (the default), such a key is dropped, not put back.
    [Test]
    public void AnUndeclaredForeignKeyOnAChangingColumn_OnATableThatDropsThem_IsDroppedAndNotPutBack()
    {
        Deployed("(1, 'A', 1), (2, NULL, 1)");
        Exec($"ALTER TABLE {Qualified(Child)} ADD CONSTRAINT [fk_{Child}_hand] FOREIGN KEY ([r]) REFERENCES {Qualified(Parent)} ([n])");

        WriteTables(new Shape(RNullable: false));
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(Child, "r"), Is.EqualTo("int NOT NULL"), "the change is made: " + Log(run));
            Assert.That(ForeignKeyExists($"fk_{Child}_hand"), Is.False, "the undeclared key is dropped");
            Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].SchemaSmith.RebuildSetAsideForeignKeys WHERE [KeyName] = 'fk_{Child}_hand'"), Is.EqualTo(0),
                "and nothing waits to put it back");
        });
    }

    [Test]
    public void TheRowsFit_EveryChangeIsMade()
    {
        Deployed("(1, 'A', 1), (2, NULL, 2)");
        Exec($"UPDATE {Qualified(Parent)} SET u = 'b', d = '2026-01-02', n = 2 WHERE id = 2");
        Exec($"UPDATE {Qualified(Parent)} SET n = 1 WHERE id = 1");

        WriteTables(new Shape(UCollation: CaseInsensitive, DType: "DATE", NNullable: false, KCollation: CaseSensitive, RNullable: false));
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(Parent, "u"), Is.EqualTo($"varchar {CaseInsensitive} NULL"), Log(run));
            Assert.That(ColumnType(Parent, "d"), Is.EqualTo("date NULL"));
            Assert.That(ColumnType(Parent, "n"), Is.EqualTo("int NOT NULL"));
            Assert.That(ColumnType(Child, "pk"), Is.EqualTo($"varchar {CaseSensitive} NULL"));
            Assert.That(ColumnType(Child, "r"), Is.EqualTo("int NOT NULL"));
            foreach (var index in new[] { "u", "d", "n", "k" })
                Assert.That(IndexExists($"ux_{Parent}_{index}"), Is.True, index);
            Assert.That(ForeignKeyExists($"fk_{Child}_p") && ForeignKeyExists($"fk_{Child}_r"), Is.True, "both keys back");
        });
    }

    [Test]
    public void ThePreview_WarnsOfTheRefusal_AndChangesNothing()
    {
        Deployed();

        WriteTables(new Shape(UCollation: CaseInsensitive));
        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"Would refuse unique index [dbo].[{Parent}].[ux_{Parent}_u] as declared: 2 row(s)"), Log(run));
            Assert.That(run.WouldFail(), Is.EqualTo($"index [dbo].[{Parent}].[ux_{Parent}_u]: 2 row(s) share a key value"));
            Assert.That(ColumnType(Parent, "u"), Is.EqualTo($"varchar {CaseSensitive} NULL"), "nothing changed");
            Assert.That(IndexExists($"ux_{Parent}_u"), Is.True);
        });
    }

    // A full-text index's key index cannot be replaced in a transaction (full-text DDL refuses one), so a changed key
    // index is checked the same way before anything is dropped: rows that repeat a value of the declared key stop the
    // deploy with the full-text index and its key as they were.
    private const string FtTable = "kcc_ft";

    private void WriteFullTextTable(string keyColumns)
    {
        WriteFile("Tables", FtTable + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{FtTable}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[code]", "DataType": "INT", "Nullable": false },
                           { "Name": "[body]", "DataType": "NVARCHAR(200)", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{FtTable}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                           { "Name": "[ux_{{FtTable}}_key]", "Unique": true, "IndexColumns": "{{keyColumns}}" } ],
              "FullTextIndex": { "FullTextCatalog": "[FT_Catalog]", "KeyIndex": "[ux_{{FtTable}}_key]", "ChangeTracking": "OFF", "Columns": "[body]" } }
            """);
    }

    private string FullTextKey() => Scalar(
        $"SELECT i.[name] + ':' + STUFF((SELECT ',' + COL_NAME(ic.[object_id], ic.column_id) FROM [{MainDb}].sys.index_columns ic " +
        $"WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id AND ic.is_included_column = 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, '') " +
        $"FROM [{MainDb}].sys.fulltext_indexes fi JOIN [{MainDb}].sys.indexes i ON i.[object_id] = fi.[object_id] AND i.index_id = fi.unique_index_id " +
        $"WHERE fi.[object_id] = OBJECT_ID(N'{Qualified(FtTable)}')")?.ToString();

    // Index-only templates run the procedure's twins; the legacy encoding runs the XML one.
    [TestCase("full", false)]
    [TestCase("full", true)]
    [TestCase("indexOnly", false)]
    [TestCase("indexOnly", true)]
    [TestCase("indexOnlyLegacy", false)]
    public void AFullTextKeyIndex_ChangedToAKeyTheRowsRepeat_KeepsItAndTheFullTextIndex(string template, bool rowsFit)
    {
        if (Count("SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS INT)") != 1) Assert.Ignore("full-text search is not installed");
        if (template == "indexOnlyLegacy") UseTheLegacyEncodingDatabase();
        Exec($"IF OBJECT_ID(N'{Qualified(FtTable)}', N'U') IS NOT NULL DROP TABLE {Qualified(FtTable)}");
        try
        {
            WritePackage("");
            WriteFullTextTable("[id]");
            Deploy();
            Exec($"INSERT INTO {Qualified(FtTable)} (id, code, body) VALUES (1, 7, N'one'), (2, {(rowsFit ? 8 : 7)}, N'two')");

            if (template != "full") WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
            WriteFullTextTable("[code]");
            var run = Deploy(expectSuccess: rowsFit);

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure is null, Is.EqualTo(rowsFit), Log(run));
                Assert.That(FullTextKey(), Is.EqualTo(rowsFit ? $"ux_{FtTable}_key:code" : $"ux_{FtTable}_key:id"), "the full-text index on its key");
                if (!rowsFit)
                    Assert.That(run.Log, Has.Some.Contains($"[ux_{FtTable}_key] as declared: 2 row(s)"), Log(run));
            });
        }
        finally
        {
            Exec($"IF OBJECT_ID(N'{Qualified(FtTable)}', N'U') IS NOT NULL DROP TABLE {Qualified(FtTable)}");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ThePreview_OfAnIndexOnlyFullTextKeyChange_WarnsOfTheRefusal_AndChangesNothing(bool legacyEncoding)
    {
        if (Count("SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS INT)") != 1) Assert.Ignore("full-text search is not installed");
        if (legacyEncoding) UseTheLegacyEncodingDatabase();
        Exec($"IF OBJECT_ID(N'{Qualified(FtTable)}', N'U') IS NOT NULL DROP TABLE {Qualified(FtTable)}");
        try
        {
            WritePackage("");
            WriteFullTextTable("[id]");
            Deploy();
            Exec($"INSERT INTO {Qualified(FtTable)} (id, code, body) VALUES (1, 7, N'one'), (2, 7, N'two')");

            WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
            WriteFullTextTable("[code]");
            var run = Deploy(whatIf: true);

            Assert.Multiple(() =>
            {
                Assert.That(run.Log, Has.Some.Contains($"Would refuse unique index [dbo].[{FtTable}].[ux_{FtTable}_key] as declared: 2 row(s)"), Log(run));
                Assert.That(run.WouldFail(), Is.EqualTo($"index [dbo].[{FtTable}].[ux_{FtTable}_key]: 2 row(s) share a key value"));
                Assert.That(FullTextKey(), Is.EqualTo($"ux_{FtTable}_key:id"), "nothing changed");
            });
        }
        finally
        {
            Exec($"IF OBJECT_ID(N'{Qualified(FtTable)}', N'U') IS NOT NULL DROP TABLE {Qualified(FtTable)}");
        }
    }
}
