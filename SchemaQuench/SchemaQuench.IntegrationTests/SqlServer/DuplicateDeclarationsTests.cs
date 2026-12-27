// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class DuplicateDeclarationsTests : DuplicateDeclarationsSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    private string _foldingDatabase;
    protected override string MainDb => _foldingDatabase ?? FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "DuplicateDeclarationsProduct";
    protected override string TableSchema => "dbo";

    // An XML index and a spatial index both need a clustered primary key.
    protected override JObject PrimaryKey(string table)
    {
        var key = base.PrimaryKey(table);
        key["Clustered"] = true;
        return key;
    }

    // The database's collation decides, for every kind alike. The suite's is case- and accent-sensitive.
    protected override IReadOnlyCollection<string> OneNameWhateverTheCase => _foldingDatabase == null ? [] : Kinds.Select(k => k.Name).ToList();
    protected override IReadOnlyCollection<string> OneNameWhateverTheAccent => OneNameWhateverTheCase;

    [Test]
    public void TwoFullTextIndexesOnOneTable_AreRefusedWhenBothApply()
    {
        var full = new Kind("full-text index", halves => [TableFile(TableOf("full-text index"), "FullTextIndex", halves.Select(h => new JObject
        {
            ["Columns"] = h.Content == 0 ? "x" : "y", ["FullTextCatalog"] = "c", ["KeyIndex"] = $"PK_{TableOf("full-text index")}", ["ShouldApplyExpression"] = h.Gate
        }), [Column("x", "NVARCHAR(100)"), Column("y", "NVARCHAR(100)")])]);
        Write([full], _ => [new("", "1 = 1", 0), new("", "2 = 2", 1)]);

        var refused = Deploy(expectSuccess: false);

        Assert.That(string.Join("\n", refused.Log), Does.Contain("full-text index").And.Contain("declared 2 times").And.Contain("1 = 1").And.Contain("2 = 2"));
        Assert.That(ObjectCount(), Is.Zero, "a refused deploy must not create anything");
    }

    // The refusal comes before the helpers are installed, so a database of its own costs its CREATE and DROP alone.
    [Test]
    public void InADatabaseThatFoldsCaseAndAccents_BothPairsAreRefused_AndNothingIsCreated()
    {
        var database = $"{FixtureSetup.MainDb}_folds";
        Exec($"CREATE DATABASE [{database}] COLLATE Latin1_General_CI_AI");
        _foldingDatabase = database;
        try
        {
            Connection.ChangeDatabase(database);
            AssertPairs(k => (Plain(k), Plain(k).Replace("Nme", "nme")), OneNameWhateverTheCase);
            AssertPairs(k => (Plain(k), Plain(k).Replace("Nme", "Nmé")), OneNameWhateverTheAccent);
            Assert.That(Count("SELECT COUNT(*) FROM sys.schemas WHERE name = 'SchemaSmith'"), Is.Zero, "nor may it install the helpers");
            Assert.That(Deploy(expectSuccess: false).Log, Has.None.Contains("ChangeAudit"), "the refusal is the only error: a table not installed yet is not looked for");
        }
        finally
        {
            _foldingDatabase = null;
            Connection.ChangeDatabase(FixtureSetup.MainDb);
            using var command = Connection.CreateCommand();
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, database);
        }
    }

    // Needs SQL Server 2025 and a preview feature the suite's database does not turn on. A full-text index has no name:
    // SQL Server holds one per table; two are refused in a test of their own.
    protected override IReadOnlyList<string> KnownGaps => ["JSON index", "full-text index"];

    protected override IReadOnlyList<Kind> Kinds =>
    [
        .. KindsOfEveryEngine(),
        InTable("statistic", "Statistics", h => h.Json(("Columns", h.Content == 0 ? "a" : "b"))),
        InTable("XML index", "XmlIndexes", h => h.Json(("Column", "x"), ("PrimaryIndex", $"{Prefix}_px"), ("SecondaryIndexType", h.Content == 0 ? "PATH" : "VALUE")),
            () => [Column("x", "XML")], before: new JObject { ["Name"] = $"{Prefix}_px", ["IsPrimary"] = true, ["Column"] = "x" }),
        InTable("spatial index", "SpatialIndexes", h => h.Json(("Column", "g"), ("Tessellation", "GEOMETRY_AUTO_GRID"),
            ("BoundingBox", new JObject { ["XMin"] = 0, ["YMin"] = 0, ["XMax"] = 100 + h.Content, ["YMax"] = 100 })), () => [Column("g", "GEOMETRY")]),
        new("edge constraint", halves =>
        [
            Node("n1"), Node("n2"),
            new DeclaredFile("Tables", TableOf("edge constraint"), new JObject
            {
                ["Schema"] = "dbo", ["Name"] = TableOf("edge constraint"), ["GraphType"] = "Edge", ["Columns"] = new JArray(Column("w")),
                ["EdgeConstraints"] = new JArray(halves.Select(h => h.Json(("Clauses", new JArray(new JObject
                {
                    ["FromTable"] = $"dbo.{Prefix}_t_n{1 + h.Content}", ["ToTable"] = $"dbo.{Prefix}_t_n{2 - h.Content}"
                })))))
            })
        ]),
        new("indexed view", halves =>
        [
            TableFile($"{Prefix}_t_viewed"),
            .. halves.Select((h, i) =>
            {
                var view = h.Json(("Schema", "dbo"), ("Definition", $"SELECT id, {(h.Content == 0 ? "a" : "b")} AS v FROM dbo.{Prefix}_t_viewed"),
                    ("Indexes", new JArray(new JObject { ["Name"] = $"{Prefix}_cx{i}", ["Clustered"] = true, ["Unique"] = true, ["IndexColumns"] = "id" })));
                return new DeclaredFile("Indexed Views", $"{Prefix}_view{i}", view);
            })
        ]),
        new("indexed view index", halves =>
        [
            TableFile($"{Prefix}_t_viewed"),
            new DeclaredFile("Indexed Views", $"{Prefix}_owner_view", new JObject
            {
                ["Schema"] = "dbo", ["Name"] = $"{Prefix}_owner_view", ["Definition"] = $"SELECT id, a, b FROM dbo.{Prefix}_t_viewed",
                ["Indexes"] = new JArray(new[] { new JObject { ["Name"] = $"{Prefix}_cx", ["Clustered"] = true, ["Unique"] = true, ["IndexColumns"] = "id" } }
                    .Concat(halves.Select(h => h.Json(("IndexColumns", h.Content == 0 ? "a" : "b")))))
            })
        ]),
        InFiles("sequence", "Sequences", h => h.Json(("Increment", h.Content + 1)))
    ];

    private DeclaredFile Node(string name)
    {
        var node = TableFile($"{Prefix}_t_{name}");
        node.Json["GraphType"] = "Node";
        return node;
    }

    protected override long ObjectCount() => Count($"SELECT COUNT(*) FROM sys.objects WHERE name LIKE '{Prefix}%'");

    // Views before the tables they read, foreign keys and edge tables before the tables they point at.
    protected override void DropObjects()
    {
        Exec($"""
            DECLARE @s NVARCHAR(MAX) = N'';
            SELECT @s += N'DROP VIEW ' + QUOTENAME(name) + N';' FROM sys.views WHERE name LIKE '{Prefix}%';
            SELECT @s += N'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';' FROM sys.foreign_keys WHERE OBJECT_NAME(parent_object_id) LIKE '{Prefix}%';
            SELECT @s += N'DROP TABLE ' + QUOTENAME(name) + N';' FROM sys.tables WHERE name LIKE '{Prefix}%' ORDER BY is_edge DESC;
            SELECT @s += N'DROP SEQUENCE ' + QUOTENAME(name) + N';' FROM sys.sequences WHERE name LIKE '{Prefix}%';
            EXEC(@s);
            """);
    }
}
