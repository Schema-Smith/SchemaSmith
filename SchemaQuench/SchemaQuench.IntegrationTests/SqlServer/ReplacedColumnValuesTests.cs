// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>A column that changes between ordinary and computed gets other values: a key never does, and no other does unsaid.</summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class ReplacedColumnValuesTests : ObjectScriptDeployFixture
{
    private const string Parent = "rcv_parent";
    private const string Child = "rcv_child";
    private const string Plain = "\"DataType\": \"INT\", \"Nullable\": false";
    private const string Computed = "\"DataType\": \"INT\", \"Nullable\": false, \"ComputedExpression\": \"[n]*(100)\", \"Persisted\": true";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection(FixtureSetup.MainDb);
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ReplacedColumnValuesProduct";

    [SetUp]
    [TearDown]
    public void DropThem() => Exec($"IF OBJECT_ID('dbo.{Child}') IS NOT NULL DROP TABLE dbo.{Child}; IF OBJECT_ID('dbo.{Parent}') IS NOT NULL DROP TABLE dbo.{Parent}");

    private static Dictionary<string, string> Policy(string policy) => new() { ["Target:DestructiveChangePolicy"] = policy };

    [Test]
    public void AKeyColumn_IsNotReplaced_WhateverThePolicy([Values] bool madeComputed, [Values("none", "declared", "by hand")] string child,
        [Values("PrimaryKey", "UniqueConstraint")] string key)
    {
        WritePackage("");
        WriteParent(madeComputed ? Plain : Computed, key);
        if (child == "declared") WriteChild();
        Deploy();
        Exec(madeComputed ? $"INSERT dbo.{Parent} (v, n) VALUES (200, 7), (700, 2)" : $"INSERT dbo.{Parent} (n) VALUES (2), (7)");
        if (child == "by hand") Exec($"CREATE TABLE dbo.{Child} (cid INT NOT NULL PRIMARY KEY, tid INT NULL CONSTRAINT FK_{Child} REFERENCES dbo.{Parent} (v))");
        if (child != "none") Exec($"INSERT dbo.{Child} (cid, tid) VALUES (1, 200)");
        var before = Values();
        WriteParent(madeComputed ? Computed : Plain + ", \"Default\": \"((0))\"", key);

        foreach (var policy in new[] { "allow", "warn" })
        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, expectSuccess: false, settings: Policy(policy));

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure?.Error ?? "not refused", Does.Contain($"[dbo].[{Parent}].[v]").And.Contain("is a key"), $"{policy}, preview {whatIf}: {run.Failure?.Error}");
                Assert.That(Values(), Is.EqualTo(before));
                Assert.That(Count($"SELECT COUNT(*) FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID('dbo.{Parent}')"), Is.EqualTo(1));
                if (child != "none") Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_{Child}' AND is_not_trusted = 0"), Is.EqualTo(1));
            });
        }
    }

    [Test]
    public void AComputedKeyMadeOrdinary_KeepsItsValues_InARebuild()
    {
        WritePackage("");
        WriteParent(Computed, "PrimaryKey");
        WriteChild();
        Deploy();
        Exec($"INSERT dbo.{Parent} (n) VALUES (2), (7); INSERT dbo.{Child} (cid, tid) VALUES (1, 200)");
        WriteParent(Plain, "PrimaryKey", "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" },");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Values(), Is.EqualTo("200:2,700:7"));
            Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'v', 'IsComputed')"), Is.Zero);
            Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_{Child}' AND is_not_trusted = 0"), Is.EqualTo(1));
        });
    }

    // A rebuild works the expression out again too, so it is no way through.
    [Test]
    public void AComputedKeyWithAnotherExpression_IsRefusedWhereAValueWouldChange([Values] bool rebuilt, [Values] bool overANewColumn)
    {
        WritePackage("");
        WriteParent(Computed, "PrimaryKey");
        WriteChild();
        Deploy();
        Exec($"INSERT dbo.{Parent} (n) VALUES (2), (7); INSERT dbo.{Child} (cid, tid) VALUES (1, 200)");
        WriteParent(Computed.Replace("[n]*(100)", overANewColumn ? "[n]*(100)+[m]" : "(900)-[n]*(100)"), "PrimaryKey", rebuilt ? "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }," : "",
                    overANewColumn ? """, { "Name": "[m]", "DataType": "INT", "Nullable": false, "Default": "((1))" }""" : "");

        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, expectSuccess: false);

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure?.Error ?? "not refused", Does.Contain($"[dbo].[{Parent}].[v]").And.Contain("another expression"), $"preview {whatIf}");
                Assert.That(Values(), Is.EqualTo("200:2,700:7"));
                Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_{Child}' AND is_not_trusted = 0"), Is.EqualTo(1));
            });
        }
    }

    [Test]
    public void AComputedKeyWithAnotherExpressionAndTheSameValues_IsChanged()
    {
        WritePackage("");
        WriteParent(Computed, "PrimaryKey");
        WriteChild();
        Deploy();
        Exec($"INSERT dbo.{Parent} (n) VALUES (2), (7); INSERT dbo.{Child} (cid, tid) VALUES (1, 200)");
        WriteParent(Computed.Replace("[n]*(100)", "[n]*(50)*(2)"), "PrimaryKey");

        Deploy(whatIf: true);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Values(), Is.EqualTo("200:2,700:7"));
            Assert.That(Scalar($"SELECT [definition] FROM sys.computed_columns WHERE [object_id] = OBJECT_ID('dbo.{Parent}')")?.ToString(), Does.Contain("(50)"));
            Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_{Child}' AND is_not_trusted = 0"), Is.EqualTo(1));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AKeyColumnOfAnEmptyTable_IsReplaced(bool madeComputed)
    {
        WritePackage("");
        WriteParent(madeComputed ? Plain : Computed, "PrimaryKey");
        Deploy();
        WriteParent(madeComputed ? Computed : Plain, "PrimaryKey");

        Deploy();

        Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'v', 'IsComputed')"), Is.EqualTo(madeComputed ? 1 : 0));
    }

    [Test]
    public void AComputedColumnMadeOrdinary_IsADestructiveChange([Values] bool persisted)
    {
        WritePackage("");
        WriteParent($"\"DataType\": \"INT\", \"Nullable\": true, \"ComputedExpression\": \"[n]*(100)\"{(persisted ? ", \"Persisted\": true" : "")}", null);
        Deploy();
        Exec($"INSERT dbo.{Parent} (n) VALUES (2), (7)");
        WriteParent("\"DataType\": \"INT\", \"Nullable\": true", null);

        var refused = Deploy(expectSuccess: false, settings: Policy("fail"));
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error ?? "not refused", Does.Contain($"dbo.{Parent}.v replaced (computed -> INT)"), refused.Failure?.Error);
            Assert.That(Values(), Is.EqualTo("200:2,700:7"));
        });
        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, settings: Policy("warn"));
            Assert.Multiple(() =>
            {
                Assert.That(run.Log, Has.Some.Contains($"dbo.{Parent}.v replaced (computed -> INT)"), $"preview {whatIf}");
                Assert.That(run.Audit.Where(r => r.Action == "destructive").Select(r => r.ObjectName), Is.EqualTo(new[] { $"dbo.{Parent}.v" }), $"preview {whatIf}");
            });
        }
        Assert.That(Count($"SELECT COUNT(*) FROM dbo.{Parent} WHERE v IS NULL"), Is.EqualTo(2));
    }

    private const string Xml = "{ \"Name\": \"[v]\", \"DataType\": \"XML\", \"Nullable\": true }";
    private const string ColumnSet = "{ \"Name\": \"[v]\", \"DataType\": \"XML\", \"Nullable\": true, \"IsColumnSet\": true }";
    private const string Sparse = "{ \"Name\": \"[a]\", \"DataType\": \"INT\", \"Nullable\": true, \"Sparse\": true }";

    [Test]
    public void AnXmlColumnMadeAColumnSet_IsADestructiveChange([Values] bool rebuilt)
    {
        WritePackage("");
        WriteColumns(Xml);
        Deploy();
        Exec($"INSERT dbo.{Parent} (n, v) VALUES (2, '<a>2</a>'), (7, '<a>7</a>')");
        WriteColumns(ColumnSet, rebuilt);

        AssertRefusedUnderFail_AndListedUnderWarn("XML -> column set", "2=<a>2</a>,7=<a>7</a>");
    }

    [Test]
    public void AColumnSetMadeAnXmlColumn_IsADestructiveChange_UnlessARebuildCopiesIt()
    {
        WritePackage("");
        WriteColumns($"{Sparse}, {ColumnSet}");
        Deploy();
        Exec($"INSERT dbo.{Parent} (n, a) VALUES (2, 20), (7, 70)");
        WriteColumns($"{Sparse}, {Xml}", rebuilt: true);

        var rebuilt = Deploy(settings: Policy("fail"));

        Assert.That(XmlValues(), Is.EqualTo("2=<a>20</a>,7=<a>70</a>"));
        Assert.That(rebuilt.Audit.Where(r => r.Action == "destructive"), Is.Empty);

        Exec($"DROP TABLE dbo.{Parent}");
        WriteColumns($"{Sparse}, {ColumnSet}");
        Deploy();
        Exec($"INSERT dbo.{Parent} (n, a) VALUES (2, 20), (7, 70)");
        WriteColumns($"{Sparse}, {Xml}");

        AssertRefusedUnderFail_AndListedUnderWarn("column set -> XML", "2=<a>20</a>,7=<a>70</a>");
        Assert.That(Count($"SELECT SUM(a) FROM dbo.{Parent}"), Is.EqualTo(90));
    }

    // SQL Server adds no column set to a table that has a sparse column (1734), and the preview said nothing of it.
    [TestCase("made one", false)]
    [TestCase("made one", true)]
    [TestCase("new", false)]
    public void AColumnSetForATableThatHasASparseColumn_IsRefusedAndNothingChanges(string set, bool sparseIsNew)
    {
        WritePackage("");
        WriteColumns(sparseIsNew ? Xml : $"{Xml}, {Sparse}");
        Deploy();
        Exec($"INSERT dbo.{Parent} (n, v) VALUES (2, '<a>2</a>'), (7, '<a>7</a>')");
        WriteColumns(set == "new" ? $"{Xml}, {Sparse}, {ColumnSet.Replace("[v]", "[v2]")}" : $"{ColumnSet}, {Sparse}");

        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, expectSuccess: false);

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure?.Error ?? "not refused", Does.Contain($"[dbo].[{Parent}].[{(set == "new" ? "v2" : "v")}]").And.Contain("sparse column"), $"preview {whatIf}: {run.Failure?.Error}");
                Assert.That(XmlValues(), Is.EqualTo("2=<a>2</a>,7=<a>7</a>"));
            });
        }
    }

    // The way out the refusal names: the refused deploy has added the sparse column by then.
    [Test]
    public void AColumnSetRefusedBesideANewSparseColumn_DeploysUnderANewNameOnceThatColumnIsDropped()
    {
        WritePackage("");
        WriteColumns(Xml);
        Deploy();
        Exec($"INSERT dbo.{Parent} (n, v) VALUES (2, '<a>2</a>'), (7, '<a>7</a>')");
        WriteColumns($"{ColumnSet}, {Sparse}");
        var refused = Deploy(expectSuccess: false);
        Assert.That(refused.Failure?.Error ?? "not refused", Does.Contain("one this deploy just added included, has to be dropped first"));

        Exec($"ALTER TABLE dbo.{Parent} DROP COLUMN a");
        WriteColumns($"{Xml}, {Sparse}, {ColumnSet.Replace("[v]", "[v2]")}");
        Deploy();
        Exec($"UPDATE dbo.{Parent} SET a = n * 10");

        Assert.That(XmlValues(), Is.EqualTo("2=<a>2</a>,7=<a>7</a>"));
        Assert.That(Scalar($"SELECT CONVERT(NVARCHAR(100), v2) FROM dbo.{Parent} WHERE n = 2"), Is.EqualTo("<a>20</a>"));
    }

    private void AssertRefusedUnderFail_AndListedUnderWarn(string change, string values)
    {
        var refused = Deploy(expectSuccess: false, settings: Policy("fail"));
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error ?? "not refused", Does.Contain($"dbo.{Parent}.v replaced ({change})"), refused.Failure?.Error);
            Assert.That(XmlValues(), Is.EqualTo(values));
        });
        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, settings: Policy("warn"));
            Assert.Multiple(() =>
            {
                Assert.That(run.Log, Has.Some.Contains($"dbo.{Parent}.v replaced ({change})"), $"preview {whatIf}");
                Assert.That(run.Audit.Where(r => r.Action == "destructive").Select(r => r.ObjectName), Is.EqualTo(new[] { $"dbo.{Parent}.v" }), $"preview {whatIf}");
            });
        }
    }

    private string XmlValues() => Scalar($"SELECT STUFF((SELECT ',' + CONVERT(VARCHAR(20), n) + '=' + ISNULL(CONVERT(VARCHAR(100), v), 'NULL') FROM dbo.{Parent} ORDER BY n FOR XML PATH(''), TYPE).value('.', 'VARCHAR(400)'), 1, 1, '')")?.ToString();

    private void WriteColumns(string columns, bool rebuilt = false) => WriteFile("Tables", $"dbo.{Parent}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Parent}}]", {{(rebuilt ? "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }," : "")}}
          "Columns": [ { "Name": "[n]", "DataType": "INT", "Nullable": false }, {{columns}} ] }
        """);

    private string Values() => Scalar($"SELECT STUFF((SELECT ',' + CONVERT(VARCHAR(20), v) + ':' + CONVERT(VARCHAR(20), n) FROM dbo.{Parent} ORDER BY v FOR XML PATH('')), 1, 1, '')")?.ToString();

    private void WriteParent(string v, string key, string table = "", string moreColumns = "") => WriteFile("Tables", $"dbo.{Parent}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Parent}}]", {{table}}
          "Columns": [ { "Name": "[v]", {{v}} }, { "Name": "[n]", "DataType": "INT", "Nullable": true }{{moreColumns}} ]
          {{(key == null ? "" : $$""", "Indexes": [ { "Name": "[K_{{Parent}}]", "{{key}}": true, "Unique": true, "IndexColumns": "[v]" } ]""")}} }
        """);

    private void WriteChild() => WriteFile("Tables", $"dbo.{Child}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Child}}]",
          "Columns": [ { "Name": "[cid]", "DataType": "INT", "Nullable": false }, { "Name": "[tid]", "DataType": "INT", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[cid]" } ],
          "ForeignKeys": [ { "Name": "[FK_{{Child}}]", "Columns": "[tid]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[v]" } ] }
        """);
}
