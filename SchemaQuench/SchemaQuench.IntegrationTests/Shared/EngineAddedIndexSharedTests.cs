// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB create an index for a foreign key whose columns no declared index covers, named after the key. The
/// package never declares it, so a redeploy must not read it as an index removed from the package (or one to rebuild),
/// even on a table that drops the indexes its package does not declare: dropping it is refused by the engine or takes
/// the key's index away.
/// </summary>
[NonParallelizable]
public abstract class EngineAddedIndexSharedTests : ObjectScriptDeployFixture
{
    private const string Parent = "eai_parent", Child = "eai_child";

    [SetUp]
    public void Package()
    {
        DropThem();
        WritePackage("");
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "`{{Parent}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"} ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "`{{Child}}`", "DropIndexesRemovedFromProduct": true,
              "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`pid`","DataType":"INT","Nullable":true} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"} ],
              "ForeignKeys": [ { "Name": "`fk_eai`", "Columns": "`pid`", "RelatedTable": "`{{Parent}}`", "RelatedColumns": "`id`" } ] }
            """);
    }

    [TearDown]
    public void DropThem() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`, `{MainDb}`.`{Parent}`");

    private string ChildIndexes() => Scalar(
        $"SELECT GROUP_CONCAT(DISTINCT INDEX_NAME ORDER BY INDEX_NAME) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}'")?.ToString();

    [TestCase(false, TestName = "Engine-added FK index, default settings")]
    [TestCase(true, TestName = "Engine-added FK index, DropUnknownIndexes")]
    public void TheIndexTheEngineAddsForAForeignKey_IsLeftAlone_ByEveryLaterDeploy(bool dropUnknownIndexes)
    {
        Deploy(dropUnknownIndexes: dropUnknownIndexes);
        var afterFirst = ChildIndexes();
        // The control: an index added out of band, which DropUnknownIndexes must drop and the default must keep.
        Exec($"CREATE INDEX ix_oob ON `{MainDb}`.`{Child}` (id, pid)");
        var second = Deploy(expectSuccess: false, dropUnknownIndexes: dropUnknownIndexes);
        var third = Deploy(expectSuccess: false, dropUnknownIndexes: dropUnknownIndexes);

        // Under DropUnknownIndexes the engine's index is named as not declared and then kept for its key, on every deploy
        // (as 2.8.0 did); anything else touching it, or the key, is a change nobody asked for.
        string[] Touching(DeployResult r) =>
            r.Log.Where(l => l != null && l.Contains(Child, StringComparison.Ordinal)
                             && (l.Contains("index", StringComparison.OrdinalIgnoreCase) || l.Contains("foreign key", StringComparison.OrdinalIgnoreCase))
                             && !(dropUnknownIndexes && (l.Contains("Drop index not declared for this deploy: " + Child + ".fk_eai", StringComparison.Ordinal)
                                                         || l.Contains("Kept index " + Child + ".fk_eai: a foreign key needs it", StringComparison.Ordinal)))).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(afterFirst, Does.Contain("fk_eai"), "setup: the engine added the key's index");
            Assert.That(second.Failure?.Error, Is.Null, "the second deploy failed");
            Assert.That(Touching(second).Where(l => !l.Contains("ix_oob", StringComparison.Ordinal)), Is.Empty, "the second deploy touched the engine's index or the key");
            Assert.That(third.Failure?.Error, Is.Null, "the third deploy failed");
            Assert.That(Touching(third), Is.Empty, "the third deploy touched the engine's index or the key");
            Assert.That((ChildIndexes() ?? "").Split(','), Is.EquivalentTo(dropUnknownIndexes ? afterFirst.Split(',') : afterFirst.Split(',').Append("ix_oob")),
                dropUnknownIndexes ? "the out-of-band index was not dropped, or the engine's was" : "an index changed under the default settings");
            Assert.That(Scalar($"SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{MainDb}' AND CONSTRAINT_NAME = 'fk_eai'")?.ToString(),
                Is.EqualTo("1"), "the key is still there");
        });
    }
}
