// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB name the index they make for a foreign key after the key, and let other keys use it. When the key it is
/// named after moves to other columns, the index has to stay for the others while the key needs the name for a new index.
/// </summary>
[NonParallelizable]
public abstract class ForeignKeyMoveSharedIndexSharedTests : ObjectScriptDeployFixture
{
    private const string Parent = "fkm_parent", Table = "fkm_table", Child = "fkm_child";
    private const string OnA = """{"Name":"`fkm_b`","Columns":"`a`","RelatedTable":"`fkm_parent`","RelatedColumns":"`id`"}""";
    private const string MovedToB = """{"Name":"`fkm_b`","Columns":"`b`","RelatedTable":"`fkm_parent`","RelatedColumns":"`id`"}""";
    private const string StaysOnA = """{"Name":"`fkm_a`","Columns":"`a`","RelatedTable":"`fkm_parent`","RelatedColumns":"`id`"}""";

    private string Other => MainDb + "_fkm";

    [SetUp]
    public void Package()
    {
        DropThem();
        WritePackage("");
        WriteFile("Tables", Parent + ".json", TableJson(Parent, "id,x,y", """{"Name":"`fkm_xy`","Unique":true,"IndexColumns":"`x`,`y`"}""", ""));
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP DATABASE IF EXISTS `{Other}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Parent}`");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = '{ProductName}'");
    }

    private static string TableJson(string name, string columns, string indexes, string keys, string aType = "INT") =>
        $"{{ \"Name\": \"`{name}`\", \"Columns\": ["
        + string.Join(",", columns.Split(',').Select(c => $"{{\"Name\":\"`{c}`\",\"DataType\":\"{(c == "a" ? aType : "INT")}\",\"Nullable\":{(c == "id" ? "false" : "true")}}}"))
        + "], \"Indexes\": [ {\"Name\":\"`PRIMARY`\",\"PrimaryKey\":true,\"Unique\":true,\"IndexColumns\":\"`id`\"}"
        + (indexes == "" ? "" : "," + indexes) + $" ], \"ForeignKeys\": [ {keys} ] }}";

    private void Declare(string keys, string indexes = "", string aType = "INT") =>
        WriteFile("Tables", Table + ".json", TableJson(Table, "id,a,b,c", indexes, keys, aType));

    private void DeclareChildOf(string column) =>
        WriteFile("Tables", Child + ".json", TableJson(Child, "id,x", "", $$"""{"Name":"`fkm_child_key`","Columns":"`x`","RelatedTable":"`{{Table}}`","RelatedColumns":"`{{column}}`"}"""));

    private static string Index(string name, string column) => $$"""{"Name":"`{{name}}`","IndexColumns":"`{{column}}`"}""";

    private string Keys() => Scalar(
        $"SELECT GROUP_CONCAT(k ORDER BY k SEPARATOR ' ') FROM (SELECT CONCAT(CONSTRAINT_NAME, '(', GROUP_CONCAT(COLUMN_NAME ORDER BY ORDINAL_POSITION), ')') AS k "
        + $"FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME IN ('{Table}', '{Child}') AND REFERENCED_TABLE_NAME IS NOT NULL GROUP BY TABLE_NAME, CONSTRAINT_NAME) x")?.ToString();

    private string Indexes() => Scalar(
        $"SELECT GROUP_CONCAT(k ORDER BY k SEPARATOR ' ') FROM (SELECT CONCAT(INDEX_NAME, '(', GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX), ')') AS k "
        + $"FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND INDEX_NAME <> 'PRIMARY' GROUP BY INDEX_NAME) x")?.ToString();

    private void AssertSecondDeployChangesNothing(IReadOnlyDictionary<string, string> settings = null, bool dropUnknownIndexes = false)
    {
        var (keys, indexes) = (Keys(), Indexes());
        var again = Deploy(settings: settings, dropUnknownIndexes: dropUnknownIndexes);
        Assert.Multiple(() =>
        {
            Assert.That(again.Audit.Where(r => r.ObjectName.StartsWith("fkm_", StringComparison.Ordinal)), Is.Empty, "the second deploy changed something: " + again.DescribeAudit());
            Assert.That(Keys(), Is.EqualTo(keys));
            Assert.That(Indexes(), Is.EqualTo(indexes));
        });
    }

    // The settings that keep what a package no longer declares, the one that drops what it never did, and OnlineApply.
    [TestCase("", false, TestName = "Key moves off the index another key uses, default settings")]
    [TestCase("", true, TestName = "Key moves off the index another key uses, DropUnknownIndexes")]
    [TestCase("DropForeignKeysRemovedFromProduct=false;DropIndexesRemovedFromProduct=false", false, TestName = "Key moves off the index another key uses, drops off")]
    [TestCase("OnlineApply=Require", false, TestName = "Key moves off the index another key uses, OnlineApply Require")]
    public void AKeyMovesOffTheIndexAnotherKeyUses(string settingsText, bool dropUnknownIndexes)
    {
        var settings = settingsText.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split('=')).ToDictionary(s => s[0], s => s[1]);
        Declare(StaysOnA + "," + OnA);
        Deploy();
        var shared = Indexes();

        Declare(StaysOnA + "," + MovedToB);
        Deploy(settings: settings, dropUnknownIndexes: dropUnknownIndexes);

        Assert.Multiple(() =>
        {
            Assert.That(shared, Is.EqualTo("fkm_b(a)"), "setup: the engine made one index for both keys, named after the one that moves");
            Assert.That(Keys(), Is.EqualTo("fkm_a(a) fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_a(a) fkm_b(b)"), "each key has the index the engine would have made for it alone");
        });
        AssertSecondDeployChangesNothing(settings, dropUnknownIndexes);
    }

    [TestCase(true, TestName = "Declared index moves with its key")]
    [TestCase(false, TestName = "Declared index leaves the package as its key moves")]
    public void ADeclaredIndexNamedLikeTheKeyMoves_WhileAnotherKeyUsesIt(bool stillDeclared)
    {
        Declare(StaysOnA + "," + OnA, Index("fkm_b", "a"));
        Deploy();

        Declare(StaysOnA + "," + MovedToB, stillDeclared ? Index("fkm_b", "b") : "");
        var moved = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_a(a) fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_a(a) fkm_b(b)"));
            if (stillDeclared)
                Assert.That(moved.Log.Where(l => l != null && l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains("Kept index")), Is.Empty,
                    "the index was replaced, so no line may say it was kept");
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void ADeclaredIndexThatKeepsTheKeysName_RefusesTheMove_AndBothKeysStay()
    {
        Declare(StaysOnA + "," + OnA, Index("fkm_b", "a"));
        Deploy();

        Declare(StaysOnA + "," + MovedToB, Index("fkm_b", "a"));
        var preview = Deploy(expectSuccess: false, whatIf: true);
        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure?.Error, Does.Contain($"foreignKey {Table}.fkm_b: index fkm_b has its name"), "the preview ends as the deploy does");
            Assert.That(refused.Failure?.Error, Is.Not.Null, "the key cannot be made as declared");
            Assert.That(refused.Log, Has.Some.Contains($"Foreign key {Table}.fkm_b as declared").And.Some.Contains("Declare an index that begins with (`b`)"));
            Assert.That(Keys(), Is.EqualTo("fkm_a(a) fkm_b(a)"), "a refused move took a key away");
            Assert.That(Indexes(), Is.EqualTo("fkm_b(a)"));
        });
    }

    [Test]
    public void AMultiColumnKeyMoves_WhileAnotherKeyUsesTheFirstColumnOfItsIndex()
    {
        static string Wide(string columns) => $$"""{"Name":"`fkm_b`","Columns":"{{columns}}","RelatedTable":"`{{Parent}}`","RelatedColumns":"`x`,`y`"}""";
        Declare(StaysOnA + "," + Wide("`a`,`b`"));
        Deploy();
        var shared = Indexes();

        Declare(StaysOnA + "," + Wide("`b`,`c`"));
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(shared, Is.EqualTo("fkm_b(a,b)"), "setup: one index serves both keys");
            Assert.That(Keys(), Is.EqualTo("fkm_a(a) fkm_b(b,c)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_a(a,b) fkm_b(b,c)"));
        });
        AssertSecondDeployChangesNothing();
    }

    // The server may refuse a key on a non-unique index (restrict_fk_on_non_standard_key, MySQL 8.4), and then has no such shape.
    private void SkipWhereAKeyNeedsAUniqueReference()
    {
        if (Convert.ToInt32(Scalar("SELECT COUNT(*) FROM performance_schema.global_variables WHERE VARIABLE_NAME = 'restrict_fk_on_non_standard_key' AND VARIABLE_VALUE = 'ON'")) > 0)
            Assert.Ignore("This server takes a foreign key only on a unique key.");
    }

    [TestCase(false, TestName = "Key moves off the index another table's key references")]
    [TestCase(true, TestName = "Key moves off the index another table's key references, DropUnknownIndexes")]
    public void AKeyMovesOffTheIndexAnotherTablesKeyReferences(bool dropUnknownIndexes)
    {
        if (Platform == Schema.Domain.Platform.MySQL) SkipWhereAKeyNeedsAUniqueReference();
        Declare(OnA);
        Deploy();
        DeclareChildOf("a");
        Deploy();

        Declare(MovedToB);
        var preview = Deploy(whatIf: true, dropUnknownIndexes: dropUnknownIndexes);
        Deploy(dropUnknownIndexes: dropUnknownIndexes);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.Action == "wouldRename" && r.ObjectName == $"{Table}.fkm_b_kept"), preview.DescribeAudit());
            Assert.That(Keys(), Is.EqualTo("fkm_b(b) fkm_child_key(x)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_b(b) fkm_b_kept(a)"));
        });
        AssertSecondDeployChangesNothing(dropUnknownIndexes: dropUnknownIndexes);
    }

    [Test]
    public void AKeyMovesOffTheIndexAKeyInAnotherDatabaseReferences()
    {
        if (Platform == Schema.Domain.Platform.MySQL) SkipWhereAKeyNeedsAUniqueReference();
        Declare(OnA);
        Deploy();
        Exec($"CREATE DATABASE `{Other}`");
        Exec($"CREATE TABLE `{Other}`.t (id INT PRIMARY KEY, x INT, CONSTRAINT fkm_far FOREIGN KEY (x) REFERENCES `{MainDb}`.`{Table}` (a)) ENGINE=InnoDB");

        Declare(MovedToB);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_b(b) fkm_b_kept(a)"));
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void AKeyMovesOffTheIndexASelfReferencingKeyUses()
    {
        if (Platform == Schema.Domain.Platform.MySQL) SkipWhereAKeyNeedsAUniqueReference();
        const string self = """{"Name":"`fkm_self`","Columns":"`c`","RelatedTable":"`fkm_table`","RelatedColumns":"`a`"}""";
        Declare(OnA);
        Deploy();
        Declare(OnA + "," + self);
        Deploy();

        Declare(MovedToB + "," + self);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_b(b) fkm_self(c)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_b(b) fkm_b_kept(a) fkm_self(c)"));
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void AKeyAnEarlierDeployLostThisWay_ComesBack()
    {
        Declare(StaysOnA + "," + OnA);
        Deploy();
        Exec($"ALTER TABLE `{MainDb}`.`{Table}` DROP FOREIGN KEY fkm_b");

        Declare(StaysOnA + "," + MovedToB);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_a(a) fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_a(a) fkm_b(b)"));
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void AKeyMovesAsTheTypeOfItsOldColumnChanges()
    {
        Declare(OnA);
        Deploy();

        Declare(MovedToB, aType: "BIGINT");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_b(b)"), "the index of the key's old columns goes with it");
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void AHandMadeIndexWithANewKeysName_GivesUpTheNameAndStays()
    {
        Declare("");
        Deploy();
        Exec($"CREATE INDEX fkm_b ON `{MainDb}`.`{Table}` (a)");

        Declare(MovedToB);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo("fkm_b(b)"));
            Assert.That(Indexes(), Is.EqualTo("fkm_b(b) fkm_b_kept(a)"));
        });
        AssertSecondDeployChangesNothing();
    }

    [Test]
    public void WhatIf_NamesTheRename_AndChangesNothing()
    {
        Declare(StaysOnA + "," + OnA, Index("fkm_b", "a"));
        Deploy();
        var (keys, indexes) = (Keys(), Indexes());

        Declare(StaysOnA + "," + MovedToB);
        var preview = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectType == "index" && r.Action == "wouldRename" && r.ObjectName == $"{Table}.fkm_a" && r.Detail == $"{Table}.fkm_b"),
                preview.DescribeAudit());
            Assert.That(preview.Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType == "index" && r.Action == "wouldDrop" && r.ObjectName == $"{Table}.fkm_b"),
                "the index is renamed, not dropped");
            Assert.That(preview.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectType == "foreignKey" && r.Action == "wouldCreate" && r.ObjectName == $"{Table}.fkm_b"));
            Assert.That(Keys(), Is.EqualTo(keys));
            Assert.That(Indexes(), Is.EqualTo(indexes));
        });
    }
}
