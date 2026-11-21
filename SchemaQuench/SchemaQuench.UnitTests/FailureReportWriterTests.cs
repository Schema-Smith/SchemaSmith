// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class FailureReportWriterTests
{
    [Test]
    public void Render_NoFailures_ReturnsEmpty()
    {
        Assert.That(FailureReportWriter.Render(new List<FailureRecord>()), Is.Empty);
    }

    [Test]
    public void Render_GroupsByPhase_AndShowsHeaderCount()
    {
        var records = new List<FailureRecord>
        {
            new("BeforeScripts", "[primary]", "bad before script",
                new[] { "running before.sql", "ERROR 1064" }, null),
            new("Template:TenantSchema", "[primary].[acme_db] [Schema: acme]", "quench failed",
                new[] { "creating table x", "deadlock" }, "SchemaQuench - conv primary.acme_db.acme.sql"),
        };

        var report = FailureReportWriter.Render(records);

        Assert.That(report, Does.Contain("2 failure(s)"));
        Assert.That(report, Does.Contain("[BeforeScripts]"));
        Assert.That(report, Does.Contain("[primary]"));
        Assert.That(report, Does.Contain("[Template:TenantSchema]"));
        Assert.That(report, Does.Contain("[Schema: acme]"));
        Assert.That(report, Does.Contain("deadlock"));
        Assert.That(report, Does.Contain("SchemaQuench - conv primary.acme_db.acme.sql"));
    }

    [Test]
    public void Render_NoContextTail_RendersNoneCaptured()
    {
        var records = new List<FailureRecord>
        {
            new("Validate", "Product", "min version failed", new string[0], null),
        };
        Assert.That(FailureReportWriter.Render(records), Does.Contain("none captured"));
    }

    // A deploy refused for another deploy's lock ran no SQL, and its card still said to rerun with --WriteDebugSql.
    [Test]
    public void Render_ADeployLockRefusal_OffersNoDebugSql()
    {
        var records = new List<FailureRecord>
        {
            new("Template:Main", "[primary].[Db]", "Another deploy of product 'Orders' (template 'Main') is running against Db.", new string[0], null, "deployLocked"),
        };

        Assert.That(FailureReportWriter.Render(records), Does.Not.Contain("Debug SQL"));
    }

    // A failed baseline's context repeated the log's hint under the entry's own Debug SQL line, which already gives it.
    [Test]
    public void Render_WithoutAFile_SaysHowToGetItOnce()
    {
        var records = new List<FailureRecord>
        {
            new("Template:Main", "[primary].[Db]", "Invalid baseline for this release",
                new[] { "  Validate Baseline", "    " + DebugSql.HowToGetIt("C:/work"), "FAILED to quench:", "Invalid baseline for this release" }, null),
        };

        var report = FailureReportWriter.Render(records);

        Assert.Multiple(() =>
        {
            Assert.That(report, Does.Contain("Debug SQL: rerun with --WriteDebugSql to write it"));
            Assert.That(report.Split("--WriteDebugSql").Length - 1, Is.EqualTo(1), report);
            Assert.That(report, Does.Contain("  Validate Baseline").And.Contain("Context (last 3 lines):"), "the rest of the context stays");
        });
    }
}
