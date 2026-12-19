// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using SchemaShears;

namespace SchemaShears.UnitTests;

[TestFixture]
public class DropSuppressionStampTests
{
    private string _dir;
    private string _productJson;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Join(Path.GetTempPath(), "shears-suppress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _productJson = Path.Join(_dir, "Product.json");
        File.WriteAllText(_productJson, "{ \"Name\": \"Acme\", \"SomeFutureUnknownProperty\": 7 }");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_dir, recursive: true);

    // A patch leaves out most of the product's migrations; pruning their run-once records would run them all again on the
    // next full deploy. No drop category allows it.
    [TestCase]
    [TestCase("Tables", "Columns", "Indexes")]
    public void Apply_AlwaysTurnsMigrationPruningOff(params string[] allowDrops)
    {
        DropSuppressionStamp.Apply(_productJson, allowDrops);

        Assert.That(JObject.Parse(File.ReadAllText(_productJson))["PruneObsoleteMigrationTracking"]?.Value<bool>(), Is.False);
    }

    [Test]
    public void Apply_EmptyAllowDrops_StampsAllSevenFlagsFalse()
    {
        DropSuppressionStamp.Apply(_productJson, Array.Empty<string>());

        var json = JObject.Parse(File.ReadAllText(_productJson));
        Assert.Multiple(() =>
        {
            Assert.That(json["DropTablesRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropColumnsRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropUnknownIndexes"]!.Value<bool>(), Is.False);
            Assert.That(json["DropForeignKeysRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropCheckConstraintsRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropExcludeConstraintsRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropStatisticsRemovedFromProduct"]!.Value<bool>(), Is.False);
            // Defaults on in the product, so leaving it unstamped dropped indexes removed from the patch's tables.
            Assert.That(json["DropIndexesRemovedFromProduct"]?.Value<bool>(), Is.False,
                "an index removed from an included table must not be dropped by a patch that suppresses all drops");
        });
    }

    [Test]
    public void Apply_AllowIndexes_LeavesBothIndexFlagsUnstamped()
    {
        DropSuppressionStamp.Apply(_productJson, new[] { "Indexes" });

        var json = JObject.Parse(File.ReadAllText(_productJson));
        Assert.Multiple(() =>
        {
            Assert.That(json["DropUnknownIndexes"], Is.Null);
            Assert.That(json["DropIndexesRemovedFromProduct"], Is.Null);
            Assert.That(json["DropColumnsRemovedFromProduct"]!.Value<bool>(), Is.False);
        });
    }

    [Test]
    [TestCase("Columns")]
    [TestCase("columns")]
    public void Apply_AllowColumns_OmitsColumnsFlag_StampsOtherSixFalse(string allowedCategory)
    {
        DropSuppressionStamp.Apply(_productJson, new[] { allowedCategory });

        var json = JObject.Parse(File.ReadAllText(_productJson));
        Assert.Multiple(() =>
        {
            Assert.That(json["DropColumnsRemovedFromProduct"], Is.Null,
                "DropColumnsRemovedFromProduct should NOT be stamped when Columns is in allowDrops");

            Assert.That(json["DropTablesRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropUnknownIndexes"]!.Value<bool>(), Is.False);
            Assert.That(json["DropForeignKeysRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropCheckConstraintsRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropExcludeConstraintsRemovedFromProduct"]!.Value<bool>(), Is.False);
            Assert.That(json["DropStatisticsRemovedFromProduct"]!.Value<bool>(), Is.False);
        });
    }

    // #841: a patch that carried some of a template's indexed or materialized views dropped the others.
    [TestCase(false)]
    [TestCase(true)]
    public void Apply_StampsTheViewsFlagFalse_UnlessViewsAreAllowed(bool allowViews)
    {
        DropSuppressionStamp.Apply(_productJson, allowViews ? new[] { "Views" } : Array.Empty<string>());

        var json = JObject.Parse(File.ReadAllText(_productJson));
        if (allowViews)
            Assert.That(json["DropViewsRemovedFromProduct"], Is.Null, "--AllowDrops Views leaves the views flag unstamped");
        else
            Assert.That(json["DropViewsRemovedFromProduct"]?.Value<bool>(), Is.False,
                "a view the patch does not carry must not be dropped by a patch that suppresses all drops");
    }

    [Test]
    public void Apply_PreservesExistingUnrelatedProperties()
    {
        DropSuppressionStamp.Apply(_productJson, Array.Empty<string>());

        var json = JObject.Parse(File.ReadAllText(_productJson));
        Assert.Multiple(() =>
        {
            Assert.That(json["Name"]!.Value<string>(), Is.EqualTo("Acme"));
            Assert.That(json["SomeFutureUnknownProperty"]!.Value<int>(), Is.EqualTo(7));
        });
    }

    [Test]
    public void Apply_UnknownCategory_ThrowsPatchBuildException()
    {
        var ex = Assert.Throws<PatchBuildException>(() =>
            DropSuppressionStamp.Apply(_productJson, new[] { "Widgets" }));
        Assert.That(ex!.Message, Does.Contain("Widgets"));
    }

    [Test]
    public void Apply_MissingFile_ThrowsPatchBuildException()
    {
        Assert.Throws<PatchBuildException>(() =>
            DropSuppressionStamp.Apply(Path.Join(_dir, "nope.json"), Array.Empty<string>()));
    }

    // The stamp used to write every flag on every engine. DropExcludeConstraintsRemovedFromProduct is PostgreSQL
    // only and DropStatisticsRemovedFromProduct is SQL Server and PostgreSQL only, so a patch of any other
    // product failed --Validate with SS-JSON-001 before it ever reached a server.
    [TestCase("SqlServer", false, true, true)]
    [TestCase("PostgreSQL", true, true, true)]
    [TestCase("MySQL", false, false, false)]
    [TestCase("MariaDb", false, false, false)]
    [TestCase("mysql", false, false, false)]
    public void Apply_StampsOnlyTheFlagsTheProductsPlatformAccepts(string platform, bool expectExclude, bool expectStatistics, bool expectViews)
    {
        File.WriteAllText(_productJson, "{ \"Name\": \"Acme\", \"Platform\": \"" + platform + "\" }");

        DropSuppressionStamp.Apply(_productJson, Array.Empty<string>());

        var json = JObject.Parse(File.ReadAllText(_productJson));
        Assert.Multiple(() =>
        {
            Assert.That(json["DropExcludeConstraintsRemovedFromProduct"] != null, Is.EqualTo(expectExclude), "exclude-constraint flag");
            Assert.That(json["DropStatisticsRemovedFromProduct"] != null, Is.EqualTo(expectStatistics), "statistics flag");
            Assert.That(json["DropViewsRemovedFromProduct"] != null, Is.EqualTo(expectViews), "views flag");
            Assert.That(json["DropTablesRemovedFromProduct"]!.Value<bool>(), Is.False, "an every-engine flag is still stamped");
            Assert.That(json["DropCheckConstraintsRemovedFromProduct"]!.Value<bool>(), Is.False);
        });
    }
}
