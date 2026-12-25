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

    private string KeyDefinition(string key = Key) => Scalar(
        $"SELECT CONCAT(COLUMN_NAME, '->', REFERENCED_COLUMN_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND CONSTRAINT_NAME = '{key}' AND REFERENCED_TABLE_NAME IS NOT NULL")?.ToString();

    private string IndexColumns(string index = Key) => Scalar(
        $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND INDEX_NAME = '{index}'")?.ToString();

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

    // Two keys of one table changed together. An index that goes in the same step serves nothing: FK_fko2's index held
    // the column FK_fko moved to, so FK_fko's own was kept, and FK_fko could not be added once FK_fko2's was dropped.
    [TestCase("pid", "pk2", false, "pk2", "pid", TestName = "TwoKeysTradeColumns_TheSecondsIndexUndeclared")]
    [TestCase("pid", "pk2", true, "pk2", "pid", TestName = "TwoKeysTradeColumns_BothIndexesDeclared")]
    [TestCase("pid", "pk2", false, "pk2", "pk3", TestName = "AKeyTakesTheColumnAnotherLeaves_TheSecondsIndexUndeclared")]
    [TestCase("pid", "pk2", true, "pk2", "pk3", TestName = "AKeyTakesTheColumnAnotherLeaves_BothIndexesDeclared")]
    public void TwoKeysChangedTogether_DeployInOneRun(string first, string second, bool secondIndexDeclared, string firstTo, string secondTo)
    {
        WriteTwoKeys(first, second, secondIndexDeclared);
        Deploy();
        WriteTwoKeys(firstTo, secondTo, secondIndexDeclared);

        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That((KeyDefinition(), KeyDefinition(Key + "2")), Is.EqualTo((firstTo + "->id", secondTo + "->id")));
            Assert.That((IndexColumns(), IndexColumns(Key + "2")), Is.EqualTo((firstTo, secondTo)));
        });
        var again = Deploy();
        Assert.That(again.Log.Where(l => l != null && l.Contains(Key)), Is.Empty, "a second deploy says nothing about the keys or their indexes");
    }

    // The package still declares the first key's index on the column the key left. The key needs the one the server made, so
    // each later deploy keeps that and says so, as 2.8.0 did: never idle, and nothing changes.
    [TestCase("pid", TestName = "TwoKeysTradeColumns_TheFirstsIndexStillDeclaredOnTheOld")]
    [TestCase("pk3", TestName = "AKeyTakesTheColumnAnotherLeaves_ItsIndexStillDeclaredOnTheOld")]
    public void TwoKeysChangedTogether_WithAnIndexLeftOnTheOldColumn_DeployAndStay(string secondTo)
    {
        WriteTwoKeys("pid", "pk2", false);
        Deploy();
        WriteTwoKeys("pk2", secondTo, false, firstIndex: "pid");

        for (var deploy = 1; deploy <= 3; deploy++)
        {
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That((KeyDefinition(), KeyDefinition(Key + "2")), Is.EqualTo(("pk2->id", secondTo + "->id")), $"the keys after deploy {deploy}");
                Assert.That((IndexColumns(), IndexColumns(Key + "2")), Is.EqualTo(("pk2", secondTo)), $"their indexes after deploy {deploy}");
            });
        }
    }

    // The second key keeps its column, and its declared index with it, so the first key has that one to use.
    [Test]
    public void AChangedKeyAnotherChangedKeysIndexServes_KeepsBothIndexes()
    {
        WriteTwoKeys("pid", "pk2", true);
        Deploy();
        WriteTwoKeys("pk2", "pk2", true, firstIndex: "pid", deleteAction: "CASCADE");

        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That((KeyDefinition(), KeyDefinition(Key + "2")), Is.EqualTo(("pk2->id", "pk2->id")));
            Assert.That((IndexColumns(), IndexColumns(Key + "2")), Is.EqualTo(("pid", "pk2")));
        });
    }

    // The second key stays on its column and is changed another way, and only the server has an index for it.
    [TestCase("pk2", TestName = "AKeyJoinsAnotherChangedKeysColumn_ItsIndexMovedToo")]
    [TestCase("pid", TestName = "AKeyJoinsAnotherChangedKeysColumn_ItsIndexStillDeclaredOnTheOld")]
    public void AKeyMovedToTheColumnOfAnotherChangedKey_Deploys(string firstIndex)
    {
        WriteTwoKeys("pid", "pk2", false);
        Deploy();
        WriteTwoKeys("pk2", "pk2", false, firstIndex, "CASCADE");

        Deploy();
        Assert.That((KeyDefinition(), KeyDefinition(Key + "2")), Is.EqualTo(("pk2->id", "pk2->id")));
        // The declared index comes back on the next deploy, as in 2.8.0, and the one after that has nothing to do.
        Deploy();
        Assert.That(IndexColumns(), Is.EqualTo(firstIndex));
        var third = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That((KeyDefinition(), KeyDefinition(Key + "2")), Is.EqualTo(("pk2->id", "pk2->id")), "later deploys keep both keys");
            Assert.That(third.Log.Where(l => l != null && l.Contains(Key)), Is.Empty);
        });
    }

    // The server makes one index for keys on one column and names it after the last one added, so the order the keys are
    // added in shows in the database. Dictionary order, as in 2026.12.0: "_" before a digit.
    [Test]
    public void TwoKeysOnOneColumn_AreAddedInDictionaryOrder_SoTheServerNamesItsIndexAsBefore()
    {
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "`{{Child}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`pid`","DataType":"INT","Nullable":true} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"} ],
              "ForeignKeys": [ {"Name":"`{{Key}}1`","Columns":"`pid`","RelatedTable":"`{{Parent}}`","RelatedColumns":"`id`"},
                {"Name":"`{{Key}}_b`","Columns":"`pid`","RelatedTable":"`{{Parent}}`","RelatedColumns":"`id`"} ] }
            """);

        Deploy();
        Assert.That((IndexColumns(Key + "_b"), IndexColumns(Key + "1")), Is.EqualTo(("", "pid")));
    }

    private void WriteTwoKeys(string first, string second, bool secondIndexDeclared, string firstIndex = null, string deleteAction = "NO ACTION") =>
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "`{{Child}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`pid`","DataType":"INT","Nullable":true},
                {"Name":"`pk2`","DataType":"INT","Nullable":true}, {"Name":"`pk3`","DataType":"INT","Nullable":true} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"}, {"Name":"`{{Key}}`","IndexColumns":"`{{firstIndex ?? first}}`"}
                {{(secondIndexDeclared ? $$""", {"Name":"`{{Key}}2`","IndexColumns":"`{{second}}`"}""" : "")}} ],
              "ForeignKeys": [ {"Name":"`{{Key}}`","Columns":"`{{first}}`","RelatedTable":"`{{Parent}}`","RelatedColumns":"`id`"},
                {"Name":"`{{Key}}2`","Columns":"`{{second}}`","RelatedTable":"`{{Parent}}`","RelatedColumns":"`id`","DeleteAction":"{{deleteAction}}"} ] }
            """);
}
