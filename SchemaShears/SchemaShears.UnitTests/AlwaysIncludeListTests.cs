// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using NUnit.Framework;
using SchemaShears;

namespace SchemaShears.UnitTests;

[TestFixture]
public class AlwaysIncludeListTests
{
    private string _root;
    private string _source;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), "shears-" + System.Guid.NewGuid().ToString("N"));
        _source = Path.Join(_root, "product");
        var procs = Path.Join(_source, "Templates", "Main", "Procedures");
        Directory.CreateDirectory(procs);
        File.WriteAllText(Path.Join(procs, "SchemaSmith.CustomTableDrop.sql"), "x");
        File.WriteAllText(Path.Join(procs, "SchemaSmith.CustomTableRestore.sql"), "x");
        File.WriteAllText(Path.Join(_source, "Product.json"), "{}");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Expand_NullPath_ReturnsEmpty()
    {
        Assert.That(AlwaysIncludeList.Expand(null, _source), Is.Empty);
    }

    [Test]
    public void Expand_ConfigFileItselfMissing_Throws()
    {
        var cfg = Path.Join(_root, "does-not-exist.txt");

        var ex = Assert.Throws<PatchBuildException>(() => AlwaysIncludeList.Expand(cfg, _source));
        Assert.That(ex.Message, Does.Contain("Always-include file not found"));
    }

    [Test]
    public void Expand_DirectoryEntry_ExpandsToAllFilesBeneath()
    {
        var cfg = Path.Join(_root, "always.txt");
        File.WriteAllText(cfg, "Templates/Main/Procedures\n");

        var result = AlwaysIncludeList.Expand(cfg, _source);

        Assert.That(result, Is.EquivalentTo(new[]
        {
            Path.Join("Templates", "Main", "Procedures", "SchemaSmith.CustomTableDrop.sql"),
            Path.Join("Templates", "Main", "Procedures", "SchemaSmith.CustomTableRestore.sql")
        }));
    }

    // An entry that climbed out of the source was copied to <Output>/../x, outside the patch. The manifest already refuses
    // the same paths.
    [Test]
    public void Expand_AnEntryOutsideTheSource_IsRefused()
    {
        File.WriteAllText(Path.Join(_root, "outside.sql"), "x");
        var cfg = Path.Join(_root, "always.txt");
        foreach (var entry in new[] { "../outside.sql", "Templates/../../outside.sql", Path.Join(_root, "outside.sql") })
        {
            File.WriteAllText(cfg, entry + "\n");
            var ex = Assert.Throws<PatchBuildException>(() => AlwaysIncludeList.Expand(cfg, _source), entry);
            Assert.That(ex!.Message, Does.Contain("must name a file inside the source"), entry);
        }
    }

    [Test]
    public void Expand_FileEntry_IncludedAsIs()
    {
        var cfg = Path.Join(_root, "always.txt");
        File.WriteAllText(cfg, "Templates/Main/Procedures/SchemaSmith.CustomTableDrop.sql\n");

        var result = AlwaysIncludeList.Expand(cfg, _source);

        Assert.That(result.Single(), Is.EqualTo(Path.Join("Templates", "Main", "Procedures", "SchemaSmith.CustomTableDrop.sql")));
    }

    [Test]
    public void Expand_MissingEntry_Throws()
    {
        var cfg = Path.Join(_root, "always.txt");
        File.WriteAllText(cfg, "Templates/Main/DoesNotExist\n");

        Assert.Throws<PatchBuildException>(() => AlwaysIncludeList.Expand(cfg, _source));
    }

    [Test]
    public void Expand_BlankLinesAndComments_AreSkipped()
    {
        var cfg = Path.Join(_root, "always.txt");
        File.WriteAllText(cfg, "# a comment\n\n   \nTemplates/Main/Procedures/SchemaSmith.CustomTableDrop.sql\n");

        var result = AlwaysIncludeList.Expand(cfg, _source);

        Assert.That(result.Single(), Is.EqualTo(
            Path.Join("Templates", "Main", "Procedures", "SchemaSmith.CustomTableDrop.sql")));
    }
}
