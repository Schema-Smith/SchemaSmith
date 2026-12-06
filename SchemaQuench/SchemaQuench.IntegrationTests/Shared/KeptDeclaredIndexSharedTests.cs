// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: a declared index change the deploy leaves unapplied because a foreign key outside the package needs
/// the index is a warning, as on SQL Server and PostgreSQL, so a pipeline that fails on warnings fails on every engine.
/// Covers a changed index and one removed from the package. (The index the engine made for a key is information:
/// EngineAddedIndexTests.)
/// </summary>
[NonParallelizable]
public abstract class KeptDeclaredIndexSharedTests : ObjectScriptDeployFixture
{
    private const string Parent = "kdi_parent", Child = "kdi_child";

    private string ParentJson(string codeIndexColumns, bool withAltIndex) => $$"""
        { "Name": "`{{Parent}}`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`code`","DataType":"INT","Nullable":false},
            {"Name":"`alt`","DataType":"INT","Nullable":false}, {"Name":"`other`","DataType":"INT","Nullable":false} ],
          "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"},
                       {"Name":"`uq_code`","Unique":true,"IndexColumns":"{{codeIndexColumns}}"}{{(withAltIndex ? """, {"Name":"`uq_alt`","Unique":true,"IndexColumns":"`alt`"}""" : "")}} ] }
        """;

    [SetUp]
    public void AParentWithDeclaredKeysAnotherTableReferences()
    {
        DropThem();
        WritePackage("");
        WriteFile("Tables", Parent + ".json", ParentJson("`code`", withAltIndex: true));
        Deploy();
        // Outside the package: keys on the declared unique indexes.
        Exec($"CREATE TABLE `{MainDb}`.`{Child}` (id INT PRIMARY KEY, pcode INT NOT NULL, palt INT NOT NULL, "
             + $"CONSTRAINT fk_kdi_code FOREIGN KEY (pcode) REFERENCES `{MainDb}`.`{Parent}` (code), "
             + $"CONSTRAINT fk_kdi_alt FOREIGN KEY (palt) REFERENCES `{MainDb}`.`{Parent}` (alt))");
    }

    [TearDown]
    public void DropThem() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`, `{MainDb}`.`{Parent}`");

    private string IndexColumns(string index) => Scalar(
        $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Parent}' AND INDEX_NAME = '{index}'")?.ToString();

    [Test]
    public void ADeclaredIndexChangeOrRemovalAForeignKeyBlocks_IsKept_WithAWarningNamingIt()
    {
        WriteFile("Tables", Parent + ".json", ParentJson("`other`,`code`", withAltIndex: false));

        var result = Deploy(expectSuccess: false);
        // A line the run classifies as a warning is logged as one (the "WARNING:" lead is the classification, not the text).
        var warnings = result.Log.Where(l => l != null && l.StartsWith("WARN ", StringComparison.Ordinal)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null, "the deploy stopped instead of keeping the indexes");
            Assert.That(IndexColumns("uq_code"), Is.EqualTo("code"), "the changed index is kept as it is");
            Assert.That(IndexColumns("uq_alt"), Is.EqualTo("alt"), "the removed index is kept");
            Assert.That(warnings, Has.Some.Contains($"Kept index {Parent}.uq_code unchanged: a foreign key needs its current columns"),
                "the kept change is not a warning: " + string.Join(" | ", result.Log.Where(l => l != null && l.Contains("Kept"))));
            Assert.That(warnings, Has.Some.Contains($"Kept index {Parent}.uq_alt: a foreign key needs it"),
                "the kept removal is not a warning: " + string.Join(" | ", result.Log.Where(l => l != null && l.Contains("Kept"))));
        });
    }
}
