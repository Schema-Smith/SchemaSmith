// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Reporting;
using SchemaQuench.Reporting;

namespace SchemaQuench.UnitTests;

/// <summary>
/// E3: proves <see cref="DeploymentSummaryText.Render"/> — the HUMAN channel twin of E2's JSON —
/// renders the required sections and, critically, pins the conditional section behaviors from the
/// plan's E3 test matrix (sections that appear/disappear based on failures/WhatIf/bottlenecks
/// presence, and the objectChanges instrumented-vs-not branch). Assertions target structural
/// substrings/section presence rather than exact full-line prose, so tests aren't brittle to
/// wording tweaks — except the literal <c>(not instrumented)</c> marker, which is pinned exactly.
/// </summary>
[TestFixture]
public class DeploymentSummaryTextTests
{
    private static DeploymentSummary WithIdentity(RunSource source, CiInfo ci, string label = null, Guid? resumes = null)
    {
        var summary = BuildFullyPopulatedSummary();
        return summary with
        {
            Run = summary.Run with
            {
                Id = Guid.Parse("5d2c1a0e-7f3b-4a55-9a0c-1c2f6f0e8b11"), Label = label, ResumesRunId = resumes, Source = source, Ci = ci,
                Package = new PackageIdentity("sha256:9b1f", 4), Host = new RunHost("BUILD01", "ACME\\svc-deploy")
            }
        };
    }

    private static string RunLine(DeploymentSummary summary) =>
        DeploymentSummaryText.Render(summary).Split('\n').SingleOrDefault(l => l.StartsWith("- Run: ", StringComparison.Ordinal));

    [Test]
    public void Render_TheRunLine_NamesTheRunLabelSourceAndPipeline()
    {
        var line = RunLine(WithIdentity(new RunSource("acme/billing-db", "4f2a9c1e0b7d", "main", "ci"),
            new CiInfo("GitHubActions", "Deploy production", "9912345678", "1", "https://x", "octocat", "production"), "2026.11.3"));

        Assert.That(line, Is.EqualTo("- Run: 5d2c1a0e · 2026.11.3 · acme/billing-db@4f2a9c1 · Deploy production #9912345678"));
    }

    [Test]
    public void Render_TheRunLine_ShowsOnlyWhatIsPresent_AndAResume()
    {
        var resumed = Guid.Parse("aaaabbbb-0000-0000-0000-000000000000");

        Assert.That(RunLine(WithIdentity(null, null)), Is.EqualTo("- Run: 5d2c1a0e"));
        Assert.That(RunLine(WithIdentity(new RunSource(null, null, "main", "git"), null)), Is.EqualTo("- Run: 5d2c1a0e · main"));
        Assert.That(RunLine(WithIdentity(new RunSource(null, "4f2a9c1e0b7d", null, "git"), null, resumes: resumed)),
            Is.EqualTo("- Run: 5d2c1a0e · 4f2a9c1 · resumes aaaabbbb"));
    }

    // A preview limited by Target:Tables says so, so a clean scoped result is never pasted as the whole template matching.
    [Test]
    public void Render_AScopedRun_SaysWhichTablesItChecked_AndAWholeRunSaysNothing()
    {
        var summary = BuildFullyPopulatedSummary();
        var scoped = DeploymentSummaryText.Render(summary with { Run = summary.Run with { TableScope = ["dbo.Orders", "dbo.Lines"] } });
        var whole = DeploymentSummaryText.Render(summary);

        Assert.Multiple(() =>
        {
            Assert.That(scoped, Does.Contain("- Scoped to 2 table(s): dbo.Orders, dbo.Lines"));
            Assert.That(whole, Does.Not.Contain("Scoped to"));
        });
    }

    // Without a final newline, `cat` of the file left the shell prompt on its last line.
    [Test]
    public void RenderFile_EndsWithExactlyOneNewline()
    {
        var text = DeploymentSummaryText.RenderFile(BuildFullyPopulatedSummary());

        Assert.That(text, Does.EndWith("\n"));
        Assert.That(text, Does.Not.EndWith("\n\n"));
    }

    // Summary.md is what gets pasted into pull requests and tickets.
    [Test]
    public void Render_NeverPrintsTheHost()
    {
        var text = DeploymentSummaryText.Render(WithIdentity(null, null));

        Assert.That(text, Does.Not.Contain("BUILD01"));
        Assert.That(text, Does.Not.Contain("svc-deploy"));
    }

    [Test]
    public void Render_NoIdentity_NoRunLine()
    {
        Assert.That(RunLine(BuildFullyPopulatedSummary()), Is.Null);
    }

    [Test]
    public void Render_Settings_OneLinePerScope_NamingEachOutcome()
    {
        var summary = BuildFullyPopulatedSummary() with
        {
            SettingOutcomes = new SettingsSummary(new SettingsScopeCounts(1, 1, 0, 0, 0, 0), new SettingsScopeCounts(0, 0, 2, 1, 1, 0))
        };

        var text = DeploymentSummaryText.Render(summary);

        Assert.That(text, Does.Contain("## Settings"));
        Assert.That(text, Does.Contain("- Server: 1 changed, 1 waiting for a restart"));
        Assert.That(text, Does.Contain("- Database: 2 drifted (not fixed), 1 fix failed, 1 cannot be fixed"));
    }

    [Test]
    public void Render_NoSettings_NoSection()
    {
        Assert.That(DeploymentSummaryText.Render(BuildFullyPopulatedSummary() with { SettingOutcomes = null }), Does.Not.Contain("## Settings"));
    }

    // A scope whose only rows count for nothing here (a setting that matched, say) has no line, not an empty one.
    [Test]
    public void Render_AScopeWithNothingToCount_HasNoLine()
    {
        var text = DeploymentSummaryText.Render(BuildFullyPopulatedSummary() with
        {
            SettingOutcomes = new SettingsSummary(new SettingsScopeCounts(0, 0, 0, 0, 0, 0), new SettingsScopeCounts(1, 0, 0, 0, 0, 0))
        });
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Not.Contain("- Server:"));
            Assert.That(text, Does.Contain("- Database: 1 changed"));
        });
    }

    private static DeploymentSummary BuildFullyPopulatedSummary()
    {
        var run = new RunInfo(
            Product: "MyProduct",
            Platform: "PostgreSQL",
            StartedUtc: new DateTime(2026, 7, 8, 14, 22, 3, DateTimeKind.Utc),
            FinishedUtc: new DateTime(2026, 7, 8, 14, 23, 31, DateTimeKind.Utc),
            DurationMs: 88214,
            Mode: RunMode.Quench,
            Outcome: RunOutcome.PartialFailure,
            ExitCode: 2,
            ResumedFromCheckpoint: false);

        var targets = new List<TargetSummary>
        {
            new(
                Server: "primary",
                Database: "TenantA",
                Schema: "sales",
                Template: "TenantSchema",
                Outcome: TargetOutcome.Success,
                DurationMs: 12044,
                Slots: new List<TargetSlotTiming> { new("ModifiedTables", 8021, 0) }),
            new(
                Server: "primary",
                Database: "TenantB",
                Schema: null,
                Template: "TenantDatabase",
                Outcome: TargetOutcome.Failed,
                DurationMs: 3000,
                Slots: new List<TargetSlotTiming>())
        };

        var migrationScripts = new List<MigrationScriptRecord>
        {
            new(
                Path: "After Scripts/01_seed.sql",
                Slot: "After",
                Template: "TenantSchema",
                Schema: "sales",
                Server: "primary",
                Database: "TenantA",
                Outcome: "Ran")
        };

        var timing = new TimingSummary(
            TotalMs: 88214,
            BySlot: new List<SlotTiming> { new("ModifiedTables", 41230, 5) },
            ByDatabase: new List<DbTiming> { new("TenantA", 12044) },
            Bottlenecks: new List<BottleneckEntry> { new("primary/TenantA [sales]", "ModifiedTables", 8021) });

        var failures = new List<FailureRecord>
        {
            new(
                Phase: "AfterScripts",
                ScopeKey: "[primary]",
                Error: "boom",
                ContextTail: new List<string> { "line 1", "line 2" },
                ArtifactPath: "SchemaQuench - After primary.public.sql")
        };

        var whatIf = new WhatIfSummary(
            WouldApply: new List<WhatIfEntry> { new("primary/TenantA", "ALTER TABLE ...") },
            WouldSkip: new List<WhatIfEntry>(),
            WouldDeliver: new List<WhatIfEntry>());

        var objectChanges = new ObjectChangeSummary(
            Instrumented: false,
            Created: new CreatedCounts(0, 0, 0, 0, 0, 0, 0, 0),
            Modified: new ModifiedCounts(0, 0),
            Dropped: new DroppedCounts(0, 0, 0, 0, 0),
            ScriptsRan: 0,
            Details: new List<ObjectChangeDetail>());

        return new DeploymentSummary(
            SchemaVersion: "1.0",
            Tool: "SchemaQuench",
            ToolVersion: "2.3.0",
            Run: run,
            Targets: targets,
            MigrationScripts: migrationScripts,
            Timing: timing,
            Failures: failures,
            WhatIf: whatIf,
            ObjectChanges: objectChanges);
    }

    // ─── Targets: 0 / 1 / N ─────────────────────────────────────────────────────

    [Test]
    public void Render_ZeroTargets_DoesNotThrow_AndShowsZeroState()
    {
        var summary = BuildFullyPopulatedSummary() with { Targets = Array.Empty<TargetSummary>() };

        string result = null;
        Assert.DoesNotThrow(() => result = DeploymentSummaryText.Render(summary));

        Assert.That(result, Does.Contain("Targets (0)"));
        Assert.That(result, Does.Contain("no targets"));
    }

    [Test]
    public void Render_OneTarget_ShowsScopeAndOutcome()
    {
        var single = new List<TargetSummary>
        {
            new(
                Server: "primary",
                Database: "TenantA",
                Schema: "sales",
                Template: "TenantSchema",
                Outcome: TargetOutcome.Success,
                DurationMs: 12044,
                Slots: new List<TargetSlotTiming>())
        };
        var summary = BuildFullyPopulatedSummary() with { Targets = single };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("primary / TenantA [sales]"));
        Assert.That(result, Does.Contain("Success"));
    }

    [Test]
    public void Render_MultipleTargets_ShowsAllDistinctScopes()
    {
        var summary = BuildFullyPopulatedSummary();

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("primary / TenantA [sales]"));
        Assert.That(result, Does.Contain("primary / TenantB"));
    }

    [Test]
    public void Render_NullSchemaTarget_RendersScopeWithoutNullOrEmptyBrackets()
    {
        var summary = BuildFullyPopulatedSummary();

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("primary / TenantB"));
        Assert.That(result, Does.Not.Contain("TenantB [null]"));
        Assert.That(result, Does.Not.Contain("TenantB []"));
    }

    // ─── Failures: present / absent ─────────────────────────────────────────────

    [Test]
    public void Render_WithFailures_ShowsFailuresSectionAndErrorText()
    {
        var summary = BuildFullyPopulatedSummary();

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("Failures"));
        Assert.That(result, Does.Contain("boom"));
    }

    [Test]
    public void Render_WithoutFailures_OmitsFailuresSection()
    {
        var summary = BuildFullyPopulatedSummary() with { Failures = Array.Empty<FailureRecord>() };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Not.Contain("Failures"));
    }

    // ─── WhatIf: present only when WhatIf != null ───────────────────────────────

    [Test]
    public void Render_WhatIfMode_ShowsWhatIfSection()
    {
        var summary = BuildFullyPopulatedSummary() with
        {
            Run = BuildFullyPopulatedSummary().Run with { Mode = RunMode.WhatIf }
        };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("WhatIf"));
    }

    [Test]
    public void Render_QuenchMode_WhatIfNull_OmitsWhatIfSection()
    {
        var summary = BuildFullyPopulatedSummary() with { WhatIf = null };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Not.Contain("WhatIf"));
    }

    [Test]
    public void Render_WithUnsupportedDowngrade_ShowsDowngradeSection()
    {
        var summary = BuildFullyPopulatedSummary() with
        {
            UnsupportedDowngrade = new UnsupportedDowngradeSummary(new[]
            {
                new UnsupportedDowngradeEntry("NULLS NOT DISTINCT (PG15)", "public.t.uq_t")
            })
        };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("Unsupported Feature Downgrades"));
        Assert.That(result, Does.Contain("NULLS NOT DISTINCT (PG15): public.t.uq_t"));
    }

    // A fleet that downgrades the same features on several targets reads like the Changes list: one heading per target,
    // shared by targets whose downgrades match, so the one target that differs stands out.
    [Test]
    public void Render_UnsupportedDowngrade_GroupsUnderAHeadingPerTarget()
    {
        var summary = BuildFullyPopulatedSummary() with
        {
            UnsupportedDowngrade = new UnsupportedDowngradeSummary(new[]
            {
                new UnsupportedDowngradeEntry("NULLS NOT DISTINCT (PG15)", "t.uq_t", "pg14", "Tenants", "beta"),
                new UnsupportedDowngradeEntry("NULLS NOT DISTINCT (PG15)", "t.uq_t", "pg14", "Tenants", "acme"),
                new UnsupportedDowngradeEntry("MERGE (PG15)", "t.m", "pg13", "Tenants", "acme"),
                new UnsupportedDowngradeEntry("NULLS NOT DISTINCT (PG15)", "t.uq_t", "pg13", "Tenants", "acme")
            })
        };

        var lines = DeploymentSummaryText.Render(summary).Split('\n');
        var section = lines.SkipWhile(l => l != "## Unsupported Feature Downgrades").Skip(2).TakeWhile(l => l.Length > 0).ToArray();

        Assert.That(section, Is.EqualTo(new[]
        {
            "### pg13 / Tenants [acme]",
            "- MERGE (PG15): t.m",
            "- NULLS NOT DISTINCT (PG15): t.uq_t",
            "### pg14 / Tenants [acme], Tenants [beta]",
            "- NULLS NOT DISTINCT (PG15): t.uq_t"
        }));
    }

    [Test]
    public void Render_Targets_SaysOnceForEachDistinctEngine()
    {
        static TargetSummary On(string database, TargetEngine engine) =>
            new("sql1", database, null, "Main", TargetOutcome.Success, 10, new List<TargetSlotTiming>(), Engine: engine);
        var at150 = new TargetEngine("16.0.4135.4", 16, null, "Standard", "Standard Edition (64-bit)", 150);
        var summary = BuildFullyPopulatedSummary() with
        {
            Run = BuildFullyPopulatedSummary().Run with { Platform = "SqlServer" },
            Targets = [On("A", at150), On("B", at150 with { CompatibilityLevel = 160 }), On("C", at150), On("D", null)]
        };

        var engineLines = DeploymentSummaryText.Render(summary).Split('\n').Where(l => l.StartsWith("- Engine:")).ToArray();

        Assert.That(engineLines, Is.EqualTo(new[]
        {
            "- Engine: SQL Server 16.0.4135.4 Standard, compatibility 150: 2 targets",
            "- Engine: SQL Server 16.0.4135.4 Standard, compatibility 160: 1 target"
        }));
    }

    [Test]
    public void Render_WithoutUnsupportedDowngrade_OmitsDowngradeSection()
    {
        var summary = BuildFullyPopulatedSummary() with { UnsupportedDowngrade = null };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Not.Contain("Unsupported Feature Downgrades"));
    }

    // ─── Bottlenecks: present only when non-empty ───────────────────────────────

    [Test]
    public void Render_BottlenecksNonEmpty_ShowsBottlenecksSubsection()
    {
        var summary = BuildFullyPopulatedSummary();

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("Bottlenecks"));
    }

    [Test]
    public void Render_BottlenecksEmpty_OmitsBottlenecksSubsection()
    {
        var summary = BuildFullyPopulatedSummary();
        summary = summary with { Timing = summary.Timing with { Bottlenecks = Array.Empty<BottleneckEntry>() } };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Not.Contain("Bottlenecks"));
    }

    // ─── Object changes: instrumented false / true ──────────────────────────────

    [Test]
    public void Render_ObjectChangesNotInstrumented_ShowsExactNotInstrumentedMarker()
    {
        var summary = BuildFullyPopulatedSummary();
        Assert.That(summary.ObjectChanges.Instrumented, Is.False, "fixture precondition");

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("(not instrumented)"));
    }

    // The preview of a deploy into a new database read "(not instrumented)" and "Would apply: 0", as if nothing would happen.
    [Test]
    public void Render_NotInstrumented_ANewDatabase_SaysItWouldBeCreatedWithEveryDeclaredObject()
    {
        var summary = BuildFullyPopulatedSummary();
        summary = summary with
        {
            ObjectChanges = summary.ObjectChanges with
            {
                Details = [new ObjectChangeDetail("database", "shop_test", "wouldCreate", Server: "localhost", Database: "shop_test")]
            }
        };

        var section = DeploymentSummaryText.Render(summary).Split("## Object Changes")[1];

        Assert.That(section, Does.Contain("Database `shop_test` on `localhost` does not exist yet: it would be created, and every object the package declares would be created in it."));
        Assert.That(section, Does.Not.Contain("(not instrumented)"));
    }

    [Test]
    public void Render_ObjectChangesInstrumented_ShowsRealCounts_NotNotInstrumentedMarker()
    {
        var summary = BuildFullyPopulatedSummary();
        summary = summary with
        {
            ObjectChanges = summary.ObjectChanges with
            {
                Instrumented = true,
                Created = new CreatedCounts(Tables: 3, Columns: 0, Indexes: 1, Constraints: 0, ForeignKeys: 0, Procedures: 0, Views: 0, Functions: 0),
                ScriptsRan = 2,
                ScriptsUnchanged = 5
            }
        };

        var result = DeploymentSummaryText.Render(summary);

        // "tables=3" (not a bare "3") so this doesn't accidentally match the fixture's unrelated
        // "3000ms" target duration — pins the actual created-tables count being rendered.
        Assert.That(result, Does.Contain("tables=3"));
        Assert.That(result, Does.Contain("Ran (object scripts): 2"));
        Assert.That(result, Does.Contain("Unchanged (object scripts): 5"));
        Assert.That(result, Does.Not.Contain("(not instrumented)"));
    }

    // ─── Scope formatting: product-folder scripts have no database ───────────────

    [Test]
    public void Render_ScriptWithEmptyDatabase_RendersServerOnly_NoDanglingSlash()
    {
        // Product-folder migration scripts are server-scoped — no template/schema/database. The
        // scope must collapse to just the server, not "primary / " with a dangling separator.
        var productScript = new List<MigrationScriptRecord>
        {
            new(Path: "Jobs/Job 1.sql", Slot: "Before Product", Template: "",
                Schema: null, Server: "primary", Database: null, Outcome: "Ran")
        };
        var summary = BuildFullyPopulatedSummary() with { MigrationScripts = productScript };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("Jobs/Job 1.sql — primary"));
        Assert.That(result, Does.Not.Contain("Jobs/Job 1.sql — primary / "));
    }

    [Test]
    public void Render_AFailedRun_ListsWhatItAppliedBeforeTheFailure_AndASuccessfulOneDoesNot()
    {
        var scripts = new List<MigrationScriptRecord>
        {
            new(Path: "Before/ran.sql", Slot: "Before", Template: "Main", Schema: null, Server: "primary", Database: "Db", Outcome: "Ran"),
            new(Path: "Before/skip.sql", Slot: "Before", Template: "Main", Schema: null, Server: "primary", Database: "Db", Outcome: "Skipped")
        };
        var details = new List<ObjectChangeDetail>
        {
            new("procedure", "dbo.usp_one", "ran"),
            new("dataDelivery", "dbo.Lookup", "delivered"),
            new("table", "dbo.T", "created"),
            new("procedure", "dbo.usp_same", "unchanged"),
            new("index", "dbo.T.ix", "wouldCreate"),
            new("check constraint", "dbo.T.ck", "downgraded")
        };
        var failed = BuildFullyPopulatedSummary() with { MigrationScripts = scripts };
        failed = failed with { ObjectChanges = failed.ObjectChanges with { Details = details } };

        var result = DeploymentSummaryText.Render(failed);
        var section = result[result.IndexOf("## Applied Before The Failure", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("\n\n", StringComparison.Ordinal)];

        Assert.Multiple(() =>
        {
            Assert.That(section, Does.StartWith("## Applied Before The Failure (4)"));
            // Written as the Changes section writes them: the name as code and a verb on every line.
            Assert.That(section, Does.Contain("- migration script `Before/ran.sql` ran"));
            Assert.That(section, Does.Contain("- procedure `dbo.usp_one` ran"));
            Assert.That(section, Does.Contain("- data `dbo.Lookup` delivered"));
            Assert.That(section, Does.Contain("- table `dbo.T` created"), "a schema change the run made is not rolled back either (#545)");
            Assert.That(section, Does.Not.Contain("skip.sql").And.Not.Contain("usp_same").And.Not.Contain("dbo.T.ix").And.Not.Contain("dbo.T.ck"));
            Assert.That(DeploymentSummaryText.Render(failed with { Run = failed.Run with { Outcome = RunOutcome.Success } }),
                Does.Not.Contain("Applied Before The Failure"));
        });
    }

    [Test]
    public void Render_SentinelSkippedScript_SaysSo_AndARanScriptDoesNot()
    {
        var scripts = new List<MigrationScriptRecord>
        {
            new(Path: "Before/skip.sql", Slot: "Before", Template: "Main", Schema: null, Server: "primary", Database: "Db", Outcome: "Skipped"),
            new(Path: "Before/ran.sql", Slot: "Before", Template: "Main", Schema: null, Server: "primary", Database: "Db", Outcome: "Ran")
        };
        var summary = BuildFullyPopulatedSummary() with { MigrationScripts = scripts };

        var result = DeploymentSummaryText.Render(summary);

        Assert.That(result, Does.Contain("Before/skip.sql — primary / Db — skipped (SHOULD NOT APPLY)"));
        Assert.That(result, Does.Contain("Before/ran.sql — primary / Db" + Environment.NewLine).Or.Contain("Before/ran.sql — primary / Db\n"));
    }

    // Course 7 M6: a five-tenant run listed "table [dbo].[ShipmentEvent] created" five times with no target, so it could not
    // say what each tenant had applied before tenant 3 failed.
    [Test]
    public void Render_AFailedFleetRun_GroupsWhatItAppliedByTarget()
    {
        var scripts = new List<MigrationScriptRecord>
        {
            new(Path: "Before/ran.sql", Slot: "Before", Template: "Main", Schema: null, Server: "srv", Database: "tenant_001", Outcome: "Ran"),
            new(Path: "Before/ran.sql", Slot: "Before", Template: "Main", Schema: null, Server: "srv", Database: "tenant_002", Outcome: "Ran")
        };
        var details = new List<ObjectChangeDetail>
        {
            new("table", "[dbo].[ShipmentEvent]", "created", Server: "srv", Database: "tenant_001"),
            new("table", "[dbo].[ShipmentEvent]", "created", Server: "srv", Database: "tenant_002"),
            new("table", "[sales].[Order]", "created", Server: "srv", Database: "tenant_002", Schema: "sales")
        };
        var failed = BuildFullyPopulatedSummary() with { MigrationScripts = scripts };
        failed = failed with { ObjectChanges = failed.ObjectChanges with { Details = details } };

        var result = DeploymentSummaryText.Render(failed).Replace("\r\n", "\n");
        var section = result[result.IndexOf("## Applied Before The Failure", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("\n\n", StringComparison.Ordinal)];

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Applied Before The Failure (5)",
            "Nothing here was rolled back. `--ResumeQuench` continues from where the run stopped.",
            "### srv / tenant_001",
            "- migration script `Before/ran.sql` ran",
            "- table `[dbo].[ShipmentEvent]` created",
            "### srv / tenant_002",
            "- migration script `Before/ran.sql` ran",
            "- table `[dbo].[ShipmentEvent]` created",
            "### srv / tenant_002 [sales]",
            "- table `[sales].[Order]` created")));
    }

    private static DeploymentSummary Succeeded(params ObjectChangeDetail[] details)
    {
        var summary = BuildFullyPopulatedSummary();
        return summary with
        {
            Run = summary.Run with { Outcome = RunOutcome.Success, ExitCode = 0 },
            ObjectChanges = summary.ObjectChanges with { Instrumented = true, Details = details }
        };
    }

    private static string ChangesSection(DeploymentSummary summary)
    {
        var result = DeploymentSummaryText.Render(summary);
        var start = result.IndexOf("## Changes", StringComparison.Ordinal);
        if (start < 0) return null;
        var section = result[start..];
        var end = section.IndexOf("\n\n", StringComparison.Ordinal);
        return end < 0 ? section : section[..end];
    }

    // With the drop hook installed the table goes to the hook, which may keep it: the summary names the hook, not a drop.
    [Test]
    public void Render_ATableTheDropHookTakes_NamesTheHook_AndAPlainDropStaysADrop()
    {
        var summary = BuildFullyPopulatedSummary() with
        {
            Destructive = new DestructiveSummary("warn", [
                new DestructiveChange("tableDrop", "dbo.Old", "SchemaSmith.CustomTableDrop", "db01", "Shop", 1200, "catalog", false, "applied"),
                new DestructiveChange("tableDrop", "dbo.Gone", null, "db01", "Shop", 1, "catalog", false, "applied")])
        };

        var result = DeploymentSummaryText.Render(summary);
        Assert.Multiple(() =>
        {
            Assert.That(result, Does.Contain("  - dbo.Old: table handed to the drop hook SchemaSmith.CustomTableDrop, about 1,200 rows -- applied"));
            Assert.That(result, Does.Contain("  - dbo.Gone: table dropped, about 1 row -- applied"));
        });
    }

    // Course 3 M7: the pull-request comment said "Created: columns=1" and nothing a reviewer could approve.
    [Test]
    public void Render_ASuccessfulRun_NamesEveryObjectItChanged_DropsFirst()
    {
        var section = ChangesSection(Succeeded(
            new ObjectChangeDetail("column", "[dbo].[Orders].[Region]", "created", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("procedure", "Procedures/GetOrders.sql", "ran", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("procedure", "Procedures/Same.sql", "unchanged", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("index", "[dbo].[Orders].[IX_Old]", "dropped", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("dataDelivery", "[dbo].[Lookup]", "delivered", Server: "db01", Database: "Shop")));

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Changes (4)",
            "### db01 / Shop",
            "- index `[dbo].[Orders].[IX_Old]` dropped",
            "- column `[dbo].[Orders].[Region]` created",
            "- procedure `Procedures/GetOrders.sql` ran",
            "- data `[dbo].[Lookup]` delivered")));
    }

    // A foreign key left to the deploy that set it aside is that deploy's change, not this one's.
    [Test]
    public void Render_AForeignKeyWaitingOnADeployStillRunning_IsNotListedAsAChange()
    {
        var section = ChangesSection(Succeeded(
            new ObjectChangeDetail("column", "[dbo].[Orders].[Region]", "created", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("foreignKey", "[dbo].[Lines].[FK_Lines_Orders]", "waiting", Server: "db01", Database: "Shop", Reason: "setAsideByARunningDeploy")));

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Changes (1)",
            "### db01 / Shop",
            "- column `[dbo].[Orders].[Region]` created")));
    }

    [Test]
    public void Render_AWhatIfRun_NamesWhatItWouldChange()
    {
        var section = ChangesSection(Succeeded(
            new ObjectChangeDetail("column", "[dbo].[Orders].[Region]", "wouldCreate", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("table", "[dbo].[Old]", "wouldDrop", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("table", "[dbo].[Orders]", "wouldRebuild", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("foreignKey", "[dbo].[fk_a]", "wouldRefuse", Server: "db01", Database: "Shop", Reason: "its columns would differ"),
            new ObjectChangeDetail("column", "[dbo].[Orders].[Total]", "wouldModify", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("dataDelivery", "[dbo].[Lookup]", "wouldDeliver", Server: "db01", Database: "Shop")));

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Changes (6)",
            "### db01 / Shop",
            "- foreignKey `[dbo].[fk_a]` would be refused: `its columns would differ`",
            "- table `[dbo].[Old]` would be dropped",
            "- table `[dbo].[Orders]` would be rebuilt",
            "- column `[dbo].[Orders].[Total]` would be modified",
            "- column `[dbo].[Orders].[Region]` would be created",
            "- data `[dbo].[Lookup]` would be delivered")));
    }

    // A fleet run makes the same change on every tenant: one heading names them, instead of the list repeating per tenant.
    [Test]
    public void Render_AFleetRun_ListsIdenticalChangesOnceUnderTheTargetsThatShareThem()
    {
        var details = Enumerable.Range(1, 5)
            .Select(n => new ObjectChangeDetail("column", "[dbo].[T].[C]", "created", Server: "srv", Database: $"tenant_{n}"))
            .Append(new ObjectChangeDetail("table", "[dbo].[Extra]", "created", Server: "srv", Database: "tenant_6"))
            .ToArray();

        var section = ChangesSection(Succeeded(details));

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Changes (6)",
            "### srv / tenant_1, tenant_2, tenant_3 and 2 more",
            "- column `[dbo].[T].[C]` created",
            "### srv / tenant_6",
            "- table `[dbo].[Extra]` created")));
    }

    // A fleet's tenants finish in any order: the heading named them as they finished, so it changed from run to run.
    [Test]
    public void Render_AFleetHeading_IsTheSameWhateverOrderTheTargetsFinishedIn()
    {
        static ObjectChangeDetail[] Run(params int[] order) => order
            .Select(n => new ObjectChangeDetail("column", "[dbo].[T].[C]", "created", Server: "srv", Database: $"tenant_00{n}"))
            .Prepend(new ObjectChangeDetail("table", "[dbo].[Extra]", "created", Server: "srv", Database: "tenant_009"))
            .ToArray();

        var first = ChangesSection(Succeeded(Run(3, 1, 4, 2, 5)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(string.Join("\n",
                "## Changes (6)",
                "### srv / tenant_001, tenant_002, tenant_003 and 2 more",
                "- column `[dbo].[T].[C]` created",
                "### srv / tenant_009",
                "- table `[dbo].[Extra]` created")));
            Assert.That(ChangesSection(Succeeded(Run(5, 2, 1, 4, 3))), Is.EqualTo(first));
        });
    }

    // Only a server every target shares is named once; otherwise each target is named in full.
    [Test]
    public void Render_AFleetHeadingAcrossServers_NamesEachTargetInFull()
    {
        var section = ChangesSection(Succeeded(
            new ObjectChangeDetail("column", "[dbo].[T].[C]", "created", Server: "srv2", Database: "tenant_1"),
            new ObjectChangeDetail("column", "[dbo].[T].[C]", "created", Server: "srv1", Database: "tenant_2"),
            new ObjectChangeDetail("column", "[sales].[T].[C]", "created", Server: "srv1", Database: "tenant_1", Schema: "sales"),
            new ObjectChangeDetail("column", "[sales].[T].[C]", "created", Server: "srv1", Database: "tenant_2", Schema: "sales")));

        Assert.That(section, Is.EqualTo(string.Join("\n",
            "## Changes (4)",
            "### srv1 / tenant_1 [sales], tenant_2 [sales]",
            "- column `[sales].[T].[C]` created",
            "### srv1 / tenant_2, srv2 / tenant_1",
            "- column `[dbo].[T].[C]` created")));
    }

    [Test]
    public void Render_AVeryLongChangeList_IsCut_AndSaysWhereTheRestAre()
    {
        var details = Enumerable.Range(1, 250)
            .Select(n => new ObjectChangeDetail("column", $"[dbo].[T].[C{n}]", "wouldCreate", Server: "srv", Database: "Db"))
            .ToArray();

        var lines = ChangesSection(Succeeded(details)).Split('\n');

        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Is.EqualTo("## Changes (250)"));
            Assert.That(lines.Count(l => l.StartsWith("- column", StringComparison.Ordinal)), Is.EqualTo(200));
            Assert.That(lines[^1], Is.EqualTo("- … and 50 more: `SchemaQuench - Summary.json` lists every one under `objectChanges.details`."));
        });
    }

    // The heading counts every target's changes; a line under five targets is five of them, so what the cut leaves out is
    // counted the same way and the two add up.
    [Test]
    public void Render_ACutFleetList_CountsWhatIsLeftAsTheHeadingDoes()
    {
        var details = Enumerable.Range(1, 5)
            .SelectMany(t => Enumerable.Range(1, 250).Select(n => new ObjectChangeDetail("column", $"[dbo].[T].[C{n}]", "created", Server: "srv", Database: $"tenant_{t}")))
            .ToArray();

        var lines = ChangesSection(Succeeded(details)).Split('\n');

        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Is.EqualTo("## Changes (1250)"));
            Assert.That(lines.Count(l => l.StartsWith("- column", StringComparison.Ordinal)), Is.EqualTo(200), "200 lines, each a change on five targets");
            Assert.That(lines[^1], Does.StartWith("- … and 250 more:"), "1250 changes, 1000 of them shown");
        });
    }

    // The section is posted as a pull-request comment: a name read as Markdown could mention someone or break the list.
    [Test]
    public void Render_AnObjectName_IsWrittenAsCode()
    {
        var section = ChangesSection(Succeeded(
            new ObjectChangeDetail("table", "[dbo].[@reviewers]", "created", Server: "db01", Database: "Shop"),
            new ObjectChangeDetail("table", "[dbo].[a`b]", "created", Server: "db01", Database: "Shop")));

        Assert.That(section.Split('\n').Skip(2), Is.EqualTo(new[] { "- table `[dbo].[@reviewers]` created", "- table ``[dbo].[a`b]`` created" }));
    }

    [Test]
    public void Render_NoChangesSection_WhenNothingChanged_NotInstrumented_OrTheRunFailed()
    {
        var unchangedOnly = Succeeded(new ObjectChangeDetail("procedure", "Procedures/Same.sql", "unchanged"));
        var changed = Succeeded(new ObjectChangeDetail("table", "[dbo].[T]", "created"));

        Assert.Multiple(() =>
        {
            Assert.That(ChangesSection(unchangedOnly), Is.Null, "nothing changed");
            Assert.That(ChangesSection(changed with { ObjectChanges = changed.ObjectChanges with { Instrumented = false } }), Is.Null, "not instrumented");
            Assert.That(ChangesSection(changed with { Run = changed.Run with { Outcome = RunOutcome.PartialFailure } }), Is.Null,
                "a failed run already lists what it applied, under Applied Before The Failure");
        });
    }
}
