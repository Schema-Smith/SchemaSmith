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

    // A kept index is a warning only where this product declared it, and a record of a table apart in case is not this one's.
    [Test]
    public void AKeptIndexRecordedForATableApartInCase_IsNotReportedAsThisTables()
    {
        Deploy();
        var foldsNames = Convert.ToInt32(Scalar("SELECT @@lower_case_table_names")) > 0;
        var twin = Child.ToUpperInvariant();
        void Record(string table) => Exec($"INSERT INTO `{MainDb}`.SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName) VALUES ('{ProductName}', '', '{MainDb}', 'INDEX', '{table}.fk_eai')");
        void Forget() => Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ObjectName IN ('{Child}.fk_eai', '{twin}.fk_eai')");
        static string Kept(DeployResult r) => r.Log.SingleOrDefault(l => l != null && l.Contains($"Kept index {Child}.fk_eai: a foreign key needs it", StringComparison.Ordinal));
        try
        {
            if (!foldsNames) Exec($"CREATE TABLE `{MainDb}`.`{twin}` (Id INT PRIMARY KEY)");
            Record(twin);
            var twins = Kept(Deploy(expectSuccess: false, dropUnknownIndexes: true));
            Forget();
            Record(Child);
            var own = Kept(Deploy(expectSuccess: false, dropUnknownIndexes: true));
            Assert.Multiple(() =>
            {
                Assert.That(twins, foldsNames ? Does.StartWith("WARN ") : Is.Not.Null.And.Not.StartsWith("WARN "), "the record is the other table's");
                Assert.That(own, Does.StartWith("WARN "), "the control: the record is this table's");
            });
        }
        finally
        {
            Forget();
            if (!foldsNames) Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{twin}`");
        }
    }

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

        // Under DropUnknownIndexes the engine's index is reported once, as kept for its key; it is not first announced as a
        // drop that is then not performed (2.8.0 printed both). Anything else touching it, or the key, is a change nobody asked for.
        string[] Touching(DeployResult r) =>
            r.Log.Where(l => l != null && l.Contains(Child, StringComparison.Ordinal)
                             && (l.Contains("index", StringComparison.OrdinalIgnoreCase) || l.Contains("foreign key", StringComparison.OrdinalIgnoreCase))
                             && !(dropUnknownIndexes && l.Contains("Kept index " + Child + ".fk_eai: a foreign key needs it", StringComparison.Ordinal))).ToArray();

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
