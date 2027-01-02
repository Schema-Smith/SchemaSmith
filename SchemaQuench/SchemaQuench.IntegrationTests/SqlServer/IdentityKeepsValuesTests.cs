// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>A column of a table with rows that becomes an identity: its values stay, or nothing changes.</summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class IdentityKeepsValuesTests : ObjectScriptDeployFixture
{
    private const string Parent = "idkv_parent";
    private const string Child = "idkv_child";
    private const string Identity = "INT IDENTITY(1,1)";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection(FixtureSetup.MainDb);
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "IdentityKeepsValuesProduct";

    [SetUp]
    [TearDown]
    public void DropThem() => Exec($"IF OBJECT_ID('dbo.{Child}') IS NOT NULL DROP TABLE dbo.{Child}; IF OBJECT_ID('dbo.{Parent}') IS NOT NULL DROP TABLE dbo.{Parent}");

    [Test]
    public void AKeyColumnThatBecomesAnIdentity_KeepsItsValuesAndItsChildren([Values] bool putBack, [Values("none", "declared", "by hand")] string child)
    {
        WritePackage("");
        WriteParent(putBack ? Identity : "INT");
        if (child == "declared") WriteChild();
        Deploy();
        Exec(putBack
            ? $"SET IDENTITY_INSERT dbo.{Parent} ON; INSERT dbo.{Parent} (id, w) VALUES (2, 'two'), (3, 'three'), (7, 'seven'); SET IDENTITY_INSERT dbo.{Parent} OFF"
            : $"INSERT dbo.{Parent} (id, w) VALUES (2, 'two'), (3, 'three'), (7, 'seven')");
        if (child == "by hand") Exec($"CREATE TABLE dbo.{Child} (cid INT NOT NULL PRIMARY KEY, tid INT NULL CONSTRAINT FK_{Child} REFERENCES dbo.{Parent} (id))");
        if (child != "none") Exec($"INSERT dbo.{Child} (cid, tid) VALUES (102, 2), (103, 3)");
        if (putBack)
        {
            WriteParent("INT");
            Deploy();
        }
        WriteParent(Identity);

        var preview = Deploy(whatIf: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Ids(), Is.EqualTo("2=two,3=three,7=seven"));
            Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'id', 'IsIdentity')"), Is.EqualTo(1));
            if (child != "none") Assert.That(Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_{Child}' AND is_not_trusted = 0 AND is_disabled = 0"), Is.EqualTo(1));
            Assert.That(preview.Log.Concat(run.Log).Where(l => l.Contains("without its values")), Is.Empty);
            Assert.That(preview.Log, Has.Some.Contains("becomes an identity"));
            Assert.That(run.Log, Has.Some.Contains("becomes an identity"));
        });
        Exec($"INSERT dbo.{Parent} (w) VALUES ('next')");
        Assert.That(Count($"SELECT id FROM dbo.{Parent} WHERE w = 'next'"), Is.EqualTo(8));
        Assert.That(Deploy().Audit.Where(a => a.ObjectName.Contains("idkv_")), Is.Empty);
    }

    [Test]
    public void ADescendingIdentity_GoesOnBelowTheLowestValue()
    {
        WritePackage("");
        WriteParent("INT");
        Deploy();
        Exec($"INSERT dbo.{Parent} (id, w) VALUES (-1, 'a'), (-7, 'b')");
        WriteParent("INT IDENTITY(-1,-1)");

        Deploy();
        Exec($"INSERT dbo.{Parent} (w) VALUES ('next')");

        Assert.That(Ids(), Is.EqualTo("-8=next,-7=b,-1=a"));
    }

    // What the package does not declare, and this deploy keeps, would go with the old table.
    [TestCase("an undeclared column", "DropColumnsRemovedFromProduct")]
    [TestCase("an undeclared index", "DropUnknownIndexes")]
    [TestCase("an undeclared column", "PreventDrop")]
    [TestCase("an empty value", null)]
    public void WhereTheValuesCannotBeKept_TheDeployIsRefusedAndNothingChanges(string with, string kept)
    {
        WritePackage("");
        WriteParent("INT", nullable: with == "an empty value");
        Deploy();
        Exec($"INSERT dbo.{Parent} (id, w) VALUES (2, 'two'), (7, 'seven')");
        if (with == "an undeclared column") Exec($"ALTER TABLE dbo.{Parent} ADD extra INT NULL");
        if (with == "an undeclared index") Exec($"CREATE INDEX ix_hand ON dbo.{Parent} (w)");
        if (with == "an empty value") Exec($"INSERT dbo.{Parent} (w) VALUES ('none')");
        WriteParent(Identity, withKey: with != "an empty value");
        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, expectSuccess: false, preventDrop: kept == "PreventDrop", keepColumns: kept == "DropColumnsRemovedFromProduct");

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure?.Error, Does.Contain(Parent), $"preview {whatIf}: {run.Failure?.Error}");
                Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'id', 'IsIdentity')"), Is.Zero);
                Assert.That(Count($"SELECT COUNT(*) FROM dbo.{Parent} WHERE id IN (2, 7)"), Is.EqualTo(2));
            });
        }
    }

    [Test]
    public void WithPreventDropAndNothingUndeclared_TheValuesAreKept()
    {
        WritePackage("");
        WriteParent("INT");
        Deploy();
        Exec($"INSERT dbo.{Parent} (id, w) VALUES (2, 'two'), (7, 'seven')");
        WriteParent(Identity);

        Deploy(preventDrop: true);

        Assert.That(Ids(), Is.EqualTo("2=two,7=seven"));
    }

    // Nothing to keep: the server numbers the rows.
    [TestCase(false)]
    [TestCase(true)]
    public void AColumnWithoutValues_IsNumbered(bool rows)
    {
        WritePackage("");
        WriteParent("INT", nullable: true);
        Deploy();
        Exec($"CREATE INDEX ix_hand ON dbo.{Parent} (w)");
        if (rows) Exec($"INSERT dbo.{Parent} (w) VALUES ('a'), ('b')");
        WriteParent(Identity);

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(DISTINCT id) FROM dbo.{Parent}"), Is.EqualTo(rows ? 2 : 0));
            Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'id', 'IsIdentity')"), Is.EqualTo(1));
        });
    }

    // The side that only changes type is checked against what the package gives the other, not against what is there.
    [Test]
    public void AKeyThatBecomesAWiderIdentity_GoesWithAChildThatWidensToo([Values] bool toIdentity)
    {
        WritePackage("");
        WriteParent(toIdentity ? "INT" : Identity);
        WriteChild();
        Deploy();
        WriteRows(toIdentity);
        WriteParent(toIdentity ? "BIGINT IDENTITY(1,1)" : "BIGINT");
        WriteChild("BIGINT");

        Deploy(whatIf: true);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Ids(), Is.EqualTo("2=two,3=three,7=seven"));
            Assert.That(Count($"SELECT COLUMNPROPERTY(OBJECT_ID('dbo.{Parent}'), 'id', 'IsIdentity')"), Is.EqualTo(toIdentity ? 1 : 0));
            Assert.That(Types(), Is.EqualTo("bigint,bigint"));
            Assert.That(ForeignKeys(), Is.EqualTo(1));
        });
    }

    [Test]
    public void AKeyThatBecomesAWiderIdentity_IsRefusedWhileItsChildKeepsTheOldType([Values] bool toIdentity)
    {
        WritePackage("");
        WriteParent(toIdentity ? "INT" : Identity);
        WriteChild();
        Deploy();
        WriteRows(toIdentity);
        WriteParent(toIdentity ? "BIGINT IDENTITY(1,1)" : "BIGINT");

        var preview = Deploy(whatIf: true, expectSuccess: false);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure, Is.Not.Null, "the preview is refused");
            Assert.That(preview.Log, Has.Some.Contains($"FK_{Child}").And.Contains("differ in type"));
            Assert.That(run.Failure, Is.Not.Null, "the deploy is refused");
            Assert.That(Ids(), Is.EqualTo("2=two,3=three,7=seven"));
            Assert.That(Types(), Is.EqualTo("int,int"));
            Assert.That(ForeignKeys(), Is.EqualTo(1));
        });
    }

    // SQL Server changes neither on an existing column, and the key was dropped and created on every deploy for nothing.
    [Test]
    public void AnotherSeedOrIncrement_IsLeftAlone_AndNamed([Values("INT IDENTITY(100,1)", "INT IDENTITY(1, 5)")] string declared)
    {
        WritePackage("");
        WriteParent(Identity);
        WriteChild();
        Deploy();
        WriteRows(plain: false);
        WriteParent(declared);
        var keys = Keys();

        var preview = Deploy(whatIf: true);
        var run = Deploy();
        var drift = RunDrift();

        Assert.Multiple(() =>
        {
            foreach (var log in new[] { preview.Log, run.Log })
                Assert.That(log, Has.Some.StartsWith("WARN").And.Contains($"[dbo].[{Parent}].[id]").And.Contains("IDENTITY(1,1)").And.Contains(declared[4..].Replace(" ", "")).And.Contains("RebuildPolicy"));
            Assert.That(Keys(), Is.EqualTo(keys), "the key and the foreign key are the ones that were there");
            Assert.That(run.Audit.Where(r => r.ObjectName.Contains(Parent)), Is.Empty, run.DescribeAudit());
            Assert.That(drift.ExitCode, Is.EqualTo(5), drift.Describe());
            Assert.That(drift.SummaryJson, Does.Contain($"{Parent}].[id]"));
        });
    }

    [Test]
    public void AnotherSeed_IsSetByARebuild_AndTheValuesStay()
    {
        WritePackage("");
        WriteParent(Identity);
        WriteChild();
        Deploy();
        WriteRows(plain: false);
        WriteParent("INT IDENTITY(100,10)", policy: "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" },");

        var preview = Deploy(whatIf: true);
        var run = Deploy();
        var again = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log.Concat(run.Log).Concat(again.Log).Where(l => l.Contains("IDENTITY(1,1)") && l.StartsWith("WARN")), Is.Empty);
            Assert.That(Scalar($"SELECT CONVERT(VARCHAR(20), seed_value) + '/' + CONVERT(VARCHAR(20), increment_value) FROM sys.identity_columns WHERE [object_id] = OBJECT_ID('dbo.{Parent}')"), Is.EqualTo("100/10"));
            Assert.That(ForeignKeys(), Is.EqualTo(1));
            Assert.That(again.Audit.Where(r => r.ObjectName.Contains(Parent)), Is.Empty, again.DescribeAudit());
        });
        Exec($"INSERT dbo.{Parent} (w) VALUES ('next')");
        Assert.That(Ids(), Is.EqualTo("2=two,3=three,7=seven,17=next"));
    }

    private string Keys() => Scalar($"SELECT STUFF((SELECT ',' + name + ':' + CONVERT(VARCHAR(20), [object_id]) FROM sys.objects WHERE parent_object_id IN (OBJECT_ID('dbo.{Parent}'), OBJECT_ID('dbo.{Child}')) ORDER BY name FOR XML PATH('')), 1, 1, '')")?.ToString();

    private void WriteRows(bool plain)
    {
        var insert = $"INSERT dbo.{Parent} (id, w) VALUES (2, 'two'), (3, 'three'), (7, 'seven')";
        Exec(plain ? insert : $"SET IDENTITY_INSERT dbo.{Parent} ON; {insert}; SET IDENTITY_INSERT dbo.{Parent} OFF");
        Exec($"INSERT dbo.{Child} (cid, tid) VALUES (102, 2), (103, 3)");
    }

    private string Types() => Scalar($"SELECT TYPE_NAME(p.user_type_id) + ',' + TYPE_NAME(c.user_type_id) FROM sys.columns p CROSS JOIN sys.columns c WHERE p.[object_id] = OBJECT_ID('dbo.{Parent}') AND p.[name] = 'id' AND c.[object_id] = OBJECT_ID('dbo.{Child}') AND c.[name] = 'tid'")?.ToString();

    private long ForeignKeys() => Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('dbo.{Child}') AND is_not_trusted = 0 AND is_disabled = 0");

    private string Ids() => Scalar($"SELECT STUFF((SELECT ',' + CONVERT(VARCHAR(20), id) + '=' + w FROM dbo.{Parent} ORDER BY id FOR XML PATH('')), 1, 1, '')")?.ToString();

    private void WriteParent(string type, bool nullable = false, bool withKey = true, string policy = "") => WriteFile("Tables", $"dbo.{Parent}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Parent}}]", {{policy}}
          "Columns": [ { "Name": "[id]", "DataType": "{{type}}", "Nullable": {{(nullable ? "true" : "false")}} }, { "Name": "[w]", "DataType": "VARCHAR(10)", "Nullable": true } ]
          {{(nullable || !withKey ? "" : $$""", "Indexes": [ { "Name": "[PK_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ]""")}} }
        """);

    private void WriteChild(string type = "INT") => WriteFile("Tables", $"dbo.{Child}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Child}}]",
          "Columns": [ { "Name": "[cid]", "DataType": "INT", "Nullable": false }, { "Name": "[tid]", "DataType": "{{type}}", "Nullable": true } ],
          "Indexes": [ { "Name": "[PK_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[cid]" } ],
          "ForeignKeys": [ { "Name": "[FK_{{Child}}]", "Columns": "[tid]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[id]" } ] }
        """);
}
