// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>
/// The server backs a foreign key with an index of the key's own name, and an extracted package declares that index. When
/// the key moves to other columns the index no longer serves it, and while it stays the server cannot make the one the
/// key needs ("Duplicate key name"): the deploy failed with the old key already dropped.
/// </summary>
[NonParallelizable]
public abstract class ForeignKeyOwnIndexTestBase : ObjectScriptDeployFixture
{
    private const string Parent = "fko_parent", Child = "fko_child", Key = "FK_fko";

    [SetUp]
    public void ADeployedKeyWithItsIndexDeclared()
    {
        DropThem();
        WritePackage("");
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "`{{Parent}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`k`","DataType":"INT","Nullable":false} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"}, {"Name":"`uq_k`","Unique":true,"IndexColumns":"`k`"} ] }
            """);
    }

    [TearDown]
    public void DropThem() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`, `{MainDb}`.`{Parent}`");

    private void WriteChild(string indexColumns, string keyColumn, string relatedColumn, string deleteAction = "NO ACTION") =>
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "`{{Child}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`pid`","DataType":"INT","Nullable":true},
                {"Name":"`pk2`","DataType":"INT","Nullable":true} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"}, {"Name":"`{{Key}}`","IndexColumns":"{{indexColumns}}"} ],
              "ForeignKeys": [ {"Name":"`{{Key}}`","Columns":"`{{keyColumn}}`","RelatedTable":"`{{Parent}}`","RelatedColumns":"`{{relatedColumn}}`","DeleteAction":"{{deleteAction}}"} ] }
            """);

    private string KeyDefinition() => Scalar(
        $"SELECT CONCAT(COLUMN_NAME, '->', REFERENCED_COLUMN_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND CONSTRAINT_NAME = '{Key}' AND REFERENCED_TABLE_NAME IS NOT NULL")?.ToString();

    private string IndexColumns() => Scalar(
        $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND INDEX_NAME = '{Key}'")?.ToString();

    [Test]
    public void AKeyMovedToOtherColumnsWithItsIndex_DeploysInOneRun()
    {
        WriteChild("`pid`", "pid", "id");
        Deploy();
        WriteChild("`pk2`", "pk2", "k");

        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(KeyDefinition(), Is.EqualTo("pk2->k"));
            Assert.That(IndexColumns(), Is.EqualTo("pk2"));
        });
        var second = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That((KeyDefinition(), IndexColumns()), Is.EqualTo(("pk2->k", "pk2")), "a second deploy leaves it as it is");
            Assert.That(second.Log.Where(l => l != null && l.Contains(Key)), Is.Empty, "a second deploy says nothing about the key or its index");
        });
    }

    [Test]
    public void AKeyMovedToOtherColumnsWhileItsIndexIsStillDeclaredOnTheOld_Deploys()
    {
        WriteChild("`pid`", "pid", "id");
        Deploy();
        WriteChild("`pid`", "pk2", "k");

        Deploy();
        Assert.That(KeyDefinition(), Is.EqualTo("pk2->k"));
        Deploy();
        Assert.That(KeyDefinition(), Is.EqualTo("pk2->k"), "and the next deploy keeps the key");
    }

    // The index still starts with the key's column, so it stays: dropped with the key, it was gone until the next deploy.
    [Test]
    public void AChangedKeyItsDeclaredIndexStillServes_KeepsTheIndex()
    {
        WriteChild("`pid`,`pk2`", "pid", "id");
        Deploy();
        WriteChild("`pid`,`pk2`", "pid", "id", "CASCADE");

        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Scalar($"SELECT DELETE_RULE FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND CONSTRAINT_NAME = '{Key}'"), Is.EqualTo("CASCADE"));
            Assert.That(IndexColumns(), Is.EqualTo("pid,pk2"));
        });
    }
}
