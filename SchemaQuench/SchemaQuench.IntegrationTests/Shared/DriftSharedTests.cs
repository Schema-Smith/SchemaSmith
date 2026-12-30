// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// H1, through a real run of the whole product: --Drift exits 0 on a target that matches its package and 5 on one that
/// does not, naming what differs, and leaves the target as it found it. What is asserted is what a pipeline acts on: the
/// exit code, the verdict and the object named.
/// </summary>
[NonParallelizable]
public abstract class DriftSharedTests : ObjectScriptDeployFixture
{
    /// <summary>A table named <paramref name="table"/> with an id key and the given extra columns, all int.</summary>
    protected abstract string TableJson(string table, params string[] columns);
    protected abstract string TableFileName(string table);
    /// <summary>The name the change audit gives a column of the table.</summary>
    protected abstract string QualifiedColumn(string table, string column);
    protected abstract string DropTable(string table);
    protected abstract string DropColumn(string table, string column);
    protected abstract string AddColumnAndIndex(string table, string column, string index);
    // An object on the table as a package names it: every part bracketed on SQL Server, none quoted elsewhere, no database.
    protected abstract string PackageName(string table, string part);
    /// <summary>A view script that returns <paramref name="value"/>, written so it can run again.</summary>
    protected abstract string ViewScript(string view, int value);
    protected abstract string DropView(string view);
    protected abstract string StampTable { get; }
    protected abstract string DropAHelper { get; }
    /// <summary>SQL Server and PostgreSQL kindle inside a rolled-back transaction; MySQL and MariaDB cannot.</summary>
    protected virtual bool KindlesInATransaction => true;

    protected const string Table = "drift_t";
    private const string View = "drift_v";

    protected static readonly Dictionary<string, string> NoKindle = new() { ["KindleTheForge"] = "false" };

    [SetUp]
    public void ADeployedTable()
    {
        Exec(DropTable(Table));
        WritePackage("");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        Deploy();
    }

    [TearDown]
    public void DropIt()
    {
        Exec(DropView(View));
        Exec(DropTable(Table));
    }

    private void MakeTheHelpersLookStale() => Exec($"UPDATE {StampTable} SET {Q("Stamp")} = 'stale'");

    private string Q(string name) => Platform == Schema.Domain.Platform.SqlServer ? $"[{name}]" : Platform == Schema.Domain.Platform.PostgreSQL ? $"\"{name}\"" : name;

    private string StampNow() => Scalar($"SELECT {Q("Stamp")} FROM {StampTable}")?.ToString();

    private static string Unquoted(string name) => name?.Replace("[", "").Replace("]", "").Replace("`", "").Replace("\"", "");

    private static void AssertClean(DriftRun run)
    {
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Report?.Drifted, Is.False, run.Describe());
        });
    }

    private void AssertTheDroppedColumnIsDrift(DriftRun run)
    {
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
            Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("drifted"), run.Describe());
            Assert.That(run.Report?.Targets.Single().Changes.Select(c => Unquoted(c.ObjectName)), Does.Contain(QualifiedColumn(Table, "b")), run.Describe());
            Assert.That(ColumnBExists(), Is.False, "a drift check changes nothing: the column is still missing");
        });
    }

    private bool ColumnBExists() => ColumnExists("b");

    private bool ColumnExists(string column)
    {
        var schema = Platform switch
        {
            Schema.Domain.Platform.SqlServer => "'dbo'",
            Schema.Domain.Platform.PostgreSQL => "'public'",
            _ => "DATABASE()"
        };
        return Convert.ToInt32(Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = {schema} AND TABLE_NAME = '{Table}' AND COLUMN_NAME = '{column}'")) > 0;
    }

    // The shapes in which the helpers on a target are not the ones this build kindles.
    private void MakeTheHelpers(string shape)
    {
        switch (shape)
        {
            case "out of date": MakeTheHelpersLookStale(); break;
            case "unreadable": Exec($"DELETE FROM {StampTable}"); break;
            case "a routine gone": Exec(DropAHelper); break;
            default: throw new ArgumentException(shape);
        }
    }

    // Every section names an object the one way a package does, so a row can be matched to the package entry it is about.
    // The audit spelled it differently by section and engine: a bracketed column and a half-bracketed index on SQL Server,
    // a database in front of an extra column on the MySQL family.
    [Test]
    public void AnObjectAddedOutOfBand_IsNamedAsThePackageNamesIt_InEverySection()
    {
        Exec(AddColumnAndIndex(Table, "zz_hand", "ix_zz_hand"));

        var plain = RunDrift(settings: NoKindle);
        var protectedRun = RunDrift(settings: new Dictionary<string, string>(NoKindle) { ["PreventDrop"] = "true" });

        Assert.Multiple(() =>
        {
            Assert.That(plain.Report?.Targets.Single().Changes.Select(c => c.ObjectName), Does.Contain(PackageName(Table, "zz_hand")),
                "changes: " + plain.Describe());
            Assert.That(protectedRun.Report?.Extra.Select(c => c.ObjectName),
                Does.Contain(PackageName(Table, "zz_hand")).And.Contain(PackageName(Table, "ix_zz_hand")),
                "extra: " + string.Join(", ", protectedRun.Report?.Extra.Select(e => $"{e.ObjectType} {e.ObjectName}") ?? []));
        });
    }

    [Test]
    public void Tier0_AMatchingTargetIsClean_AndAColumnDroppedOutOfBandIsDrift()
    {
        var clean = RunDrift(settings: NoKindle);
        AssertClean(clean);
        Assert.That(clean.DriftTier, Is.EqualTo(0));

        Exec(DropColumn(Table, "b"));
        AssertTheDroppedColumnIsDrift(RunDrift(settings: NoKindle));
    }

    // A drift check quenches nothing, so it must not close its targets with the deploy's "Successfully Quenched".
    [Test]
    public void ADriftCheck_ClosesEachTargetWithItsOwnLine_DriftOrNot()
    {
        var clean = RunDrift(settings: NoKindle);
        Exec(DropColumn(Table, "b"));
        var drifted = RunDrift(settings: NoKindle);

        Assert.Multiple(() =>
        {
            foreach (var (name, run) in new[] { ("clean", clean), ("drifted", drifted) })
            {
                Assert.That(run.Log.Count(l => l != null && l.EndsWith("] Successfully Checked for Drift", StringComparison.Ordinal)), Is.EqualTo(1),
                    $"{name}: {run.Describe()}");
                Assert.That(run.Log.Where(l => l != null && l.Contains("Successfully Quenched", StringComparison.Ordinal)), Is.Empty, name);
            }
        });
    }

    // A database the deploy would create does not exist: the largest drift there is, not a clean target. (Guards the
    // provisioner's wouldCreate row, which is what drift counts here; the run creates nothing.)
    [Test]
    public void ADatabaseTheDeployWouldCreate_IsDrift()
    {
        var missing = $"drift_missing_{System.Guid.NewGuid().ToString("N")[..8]}";
        var run = RunDrift(settings: new Dictionary<string, string>(NoKindle)
        {
            ["Target:TemplateTargets:Main:Databases:0"] = missing,
            ["Target:TemplateTargets:Main:CreateIfMissing"] = "true",
        });

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
            Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("drifted"), run.Describe());
        });
    }

    [Test]
    public void Tier1_AMatchingTargetIsClean_AndAColumnDroppedOutOfBandIsDrift()
    {
        if (!KindlesInATransaction) Assert.Ignore("MySQL and MariaDB have no tier 1.");
        var clean = RunDrift();
        AssertClean(clean);
        Assert.That(clean.DriftTier, Is.EqualTo(1));

        Exec(DropColumn(Table, "b"));
        AssertTheDroppedColumnIsDrift(RunDrift());
    }

    // A database SchemaSmith never deployed to: no helpers, no ownership, none of the package's tables. Tier 1 kindles
    // there inside the transaction it rolls back, so the table to create is drift and the database is left with nothing
    // of SchemaSmith's in it.
    [Test]
    public void Tier1_ADatabaseNeverDeployedTo_IsDrift_AndKeepsNothing()
    {
        if (!KindlesInATransaction) Assert.Ignore("MySQL and MariaDB have no tier 1.");
        var fresh = $"drift_fresh_{Guid.NewGuid().ToString("N")[..8]}";
        Exec(Platform == Schema.Domain.Platform.SqlServer ? $"CREATE DATABASE [{fresh}]" : $"CREATE DATABASE \"{fresh}\"", DatabaseDdlTimeout.Seconds);
        try
        {
            var run = RunDrift(settings: new Dictionary<string, string> { ["Target:TemplateTargets:Main:Databases:0"] = fresh });

            Assert.Multiple(() =>
            {
                Assert.That(run.DriftTier, Is.EqualTo(1), run.Describe());
                Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
                Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("drifted"), run.Describe());
                Assert.That(run.Report?.Targets.Single().Changes.Select(c => Unquoted(c.ObjectName)), Has.Some.EndsWith(Table), run.Describe());
                Assert.That(SchemaSmithObjectsIn(fresh), Is.Zero, "the kindle was rolled back with the rest");
            });
        }
        finally
        {
            DropDatabase(fresh);
        }
    }

    private long SchemaSmithObjectsIn(string database)
    {
        if (Platform == Schema.Domain.Platform.SqlServer)
            return Count($"SELECT (SELECT COUNT(*) FROM [{database}].sys.schemas WHERE name = 'SchemaSmith') + "
                         + $"(SELECT COUNT(*) FROM [{database}].sys.objects o JOIN [{database}].sys.schemas s ON s.schema_id = o.schema_id WHERE s.name = 'SchemaSmith')");
        using var connection = Schema.DataAccess.DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection(database));
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM pg_namespace WHERE nspname = 'SchemaSmith') + "
                          + "(SELECT COUNT(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'SchemaSmith')";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void DropDatabase(string database)
    {
        if (Platform == Schema.Domain.Platform.SqlServer)
        {
            using var master = Schema.DataAccess.DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection("master"));
            master.Open();
            using var cmd = master.CreateCommand();
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, database);
            return;
        }
        Npgsql.NpgsqlConnection.ClearAllPools();
        Exec($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{database}' AND pid <> pg_backend_pid()");
        Exec($"DROP DATABASE IF EXISTS \"{database}\"", DatabaseDdlTimeout.Seconds);
    }

    // The kindle runs (the stamp says the helpers are out of date) and is rolled back with everything else.
    [Test]
    public void Tier1_LeavesTheTargetAsItFoundIt()
    {
        if (!KindlesInATransaction) Assert.Ignore("MySQL and MariaDB have no tier 1.");
        MakeTheHelpersLookStale();
        try
        {
            AssertClean(RunDrift());
            Assert.That(StampNow(), Is.EqualTo("stale"), "the kindle the drift check ran was rolled back");
        }
        finally
        {
            Deploy();
        }
    }

    [Test]
    public void Tier0_HelpersOutOfDate_FailTheTargetRatherThanAnswer()
    {
        MakeTheHelpersLookStale();
        try
        {
            var run = RunDrift(settings: NoKindle);
            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("failed"), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("out of date"), run.Describe());
            });
        }
        finally
        {
            Deploy();
        }
    }

    // An empty stamp says nothing about which release's helpers are there (a schema-only copy of an older one's database
    // brings them with it), so tier 0 refuses rather than answer from them -- the whole template and a table scope alike.
    [Test]
    public void Tier0_UnreadableStamp_FailsTheTargetRatherThanAnswer()
    {
        Exec($"DELETE FROM {StampTable}");
        try
        {
            var whole = RunDrift(settings: NoKindle);
            var scoped = RunDrift(settings: Scoped(Table));
            Assert.Multiple(() =>
            {
                foreach (var (label, run) in new[] { ("whole template", whole), ("table scope", scoped) })
                {
                    Assert.That(run.ExitCode, Is.EqualTo(2), $"{label}: {run.Describe()}");
                    Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("failed"), $"{label}: {run.Describe()}");
                    Assert.That(run.Log, Has.Some.Contains("kindle stamp is empty"), $"{label}: {run.Describe()}");
                    Assert.That(run.SummaryJson, Does.Contain("kindle stamp is empty"), $"{label}: the summary carries the reason");
                }
            });
        }
        finally
        {
            Deploy();
        }
    }

    // A copy that took the tables without the routines (mysqldump without --routines; a tables-only copy on any engine)
    // carries a current stamp over missing helpers: tier 0 refuses with the reason, and the deploy it names puts them back.
    [Test]
    public void Tier0_StampCurrentButAHelperGone_FailsTheTarget_AndADeployPutsItBack()
    {
        Exec(DropAHelper);
        try
        {
            var refused = RunDrift(settings: NoKindle);
            Deploy();
            var afterDeploy = RunDrift(settings: NoKindle);
            Assert.Multiple(() =>
            {
                Assert.That(refused.ExitCode, Is.EqualTo(2), refused.Describe());
                Assert.That(refused.Report?.Targets.Single().Status, Is.EqualTo("failed"), refused.Describe());
                Assert.That(refused.Log, Has.Some.Contains("missing although the kindle stamp is current"), refused.Describe());
                AssertClean(afterDeploy);
            });
        }
        finally
        {
            Deploy();
        }
    }

    // Without kindling a preview or a deploy runs on the helpers already there. On another version's it could fail partway
    // after an earlier step committed (an added column stayed while the next step failed) or preview the wrong thing, so it
    // refuses before changing anything.
    [TestCase("out of date")]
    [TestCase("unreadable")]
    [TestCase("a routine gone")]
    public void WithoutKindling_HelpersNotThisBuilds_PreviewAndDeployRefuse_ChangingNothing(string shape)
    {
        MakeTheHelpers(shape);
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b", "c"));
        try
        {
            var preview = RunDrift("", new Dictionary<string, string>(NoKindle) { ["WhatIfONLY"] = "true" });
            var deploy = RunDrift("", NoKindle);
            Assert.Multiple(() =>
            {
                foreach (var (label, run) in new[] { ("preview", preview), ("deploy", deploy) })
                {
                    Assert.That(run.ExitCode, Is.EqualTo(2), $"{label}: {run.Describe()}");
                    Assert.That(run.Log, Has.Some.Contains("KindleTheForge is false").And.Some.Contains("was changed"), $"{label}: {run.Describe()}");
                    Assert.That(run.SummaryJson, Does.Contain("KindleTheForge is false"), $"{label}: the summary carries the reason");
                }
                Assert.That(preview.Log, Has.Some.Contains("A preview (WhatIf)"), preview.Describe());
                Assert.That(deploy.Log, Has.Some.Contains("A deploy"), deploy.Describe());
                Assert.That(ColumnExists("c"), Is.False, "nothing was changed: the column the package adds was not added");
            });
        }
        finally
        {
            WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
            Deploy();
        }
    }

    // A datafix (UpdateTables off) calls almost none of the helpers and its least-privilege account cannot read the stamp, so
    // the check is not made: it runs as it always has, its scripts and nothing else.
    [Test]
    public void WithoutKindling_ADatafixWithUpdateTablesOff_IsNotChecked()
    {
        MakeTheHelpers("out of date");
        WritePackage("""{ "FolderPath": "Fix", "QuenchSlot": "After" }""", "Fix");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Fix", "fix.sql", "SELECT 1");
        try
        {
            var datafix = RunDrift("", new Dictionary<string, string>(NoKindle) { ["UpdateTables"] = "false" });
            Assert.Multiple(() =>
            {
                Assert.That(datafix.ExitCode, Is.EqualTo(0), datafix.Describe());
                Assert.That(datafix.Log, Has.None.Contains("KindleTheForge is false"), datafix.Describe());
            });
        }
        finally
        {
            Deploy();
        }
    }

    [Test]
    public void WithoutKindling_CurrentHelpers_TheDeployGoesAhead()
    {
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b", "c"));
        var deploy = RunDrift("", NoKindle);
        Assert.Multiple(() =>
        {
            Assert.That(deploy.ExitCode, Is.EqualTo(0), deploy.Describe());
            Assert.That(ColumnExists("c"), Is.True, deploy.Describe());
        });
    }

    [Test]
    public void AViewChangedOutOfBand_IsDrift()
    {
        Exec(DropView(View));
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""", "Views");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Views", $"{View}.sql", ViewScript(View, 1));
        Deploy();
        AssertClean(RunDrift(settings: NoKindle));

        Exec(ViewScript(View, 2));
        var run = RunDrift(settings: NoKindle);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
            Assert.That(run.Report?.Targets.Single().Changes.Select(c => c.ObjectType), Does.Contain("modules"), run.Describe());
        });
    }

    // A script no deploy can stamp (here one in an object folder that names no module) runs on every deploy, so a drift
    // check leaves it out as it does [ALWAYS] scripts: it does not make a matching target unverifiable on every run.
    [Test]
    public void AScriptNoDeployCanStamp_IsLeftOut_AndAMatchingTargetStaysClean()
    {
        WritePackage("""{ "FolderPath": "Misc", "QuenchSlot": "Objects" }""", "Misc");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Misc", "every-deploy.sql", "SELECT 1");
        Deploy();

        var run = RunDrift(settings: NoKindle);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Report?.Unverifiable, Is.Empty, run.Describe());
            Assert.That(run.Report?.Targets.Single().Status, Is.EqualTo("clean"), run.Describe());
        });
    }

    // A run-once script not yet run means this release is not deployed yet: reported, and counted only when asked.
    [Test]
    public void APendingMigration_IsReported_AndCountsOnlyWhenFailOnNamesIt()
    {
        WritePackage("""{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Before Scripts", "first.sql", "SELECT 1");
        Deploy();
        WriteFile("Before Scripts", "second.sql", "SELECT 2");

        var run = RunDrift(settings: NoKindle);
        var counted = RunDrift("--Drift --DriftFailOn:migrations", NoKindle);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Report?.PendingMigrations.Select(m => m.ObjectName), Has.Some.EndsWith("second.sql").And.None.EndsWith("first.sql"), run.Describe());
            Assert.That(counted.ExitCode, Is.EqualTo(5), counted.Describe());
        });
    }

    // Target:Tables. A second table, drifted out of band, that the scoped run must neither report nor drop: the drop
    // setting is on, so a left-out table read as removed from the package would show as a drop.
    private const string Other = "drift_u";

    private static Dictionary<string, string> Scoped(params string[] tables)
    {
        var settings = new Dictionary<string, string>(NoKindle) { ["DropTablesRemovedFromProduct"] = "true" };
        for (var i = 0; i < tables.Length; i++) settings[$"Target:Tables:{i}"] = tables[i];
        return settings;
    }

    // run.tableScope from the summary: null on a run that checked every table.
    private static string[] TableScopeOf(string summaryJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(summaryJson);
        var scope = doc.RootElement.GetProperty("run").GetProperty("tableScope");
        return scope.ValueKind == System.Text.Json.JsonValueKind.Null ? null : scope.EnumerateArray().Select(e => e.GetString()).ToArray();
    }

    // Everything the summary says but the run block, which names the table scope itself.
    private static string WhatIfSection(string summaryJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(summaryJson);
        return string.Concat(doc.RootElement.EnumerateObject().Where(p => p.Name != "run").Select(p => p.Value.ToString()));
    }

    private string QuotedEntry(string name) => Platform switch
    {
        Schema.Domain.Platform.SqlServer => $"[{name}]",
        Schema.Domain.Platform.PostgreSQL => $"\"{name}\"",
        _ => $"`{name}`"
    };

    // The table as an out-of-band statement names it.
    private string Qualified(string table) => Platform switch
    {
        Schema.Domain.Platform.SqlServer => $"dbo.{table}",
        Schema.Domain.Platform.PostgreSQL => $"public.{table}",
        _ => table
    };

    private void TwoTablesDeployed_TheFirstDriftedOutOfBand()
    {
        Exec(DropTable(Other));
        WriteFile("Tables", TableFileName(Other), TableJson(Other, "a"));
        Deploy();
        Exec(DropColumn(Table, "b"));
    }

    [Test]
    public void ATableScope_ChecksOnlyTheNamedTable_AndNeitherReportsNorDropsTheOthers()
    {
        try
        {
            TwoTablesDeployed_TheFirstDriftedOutOfBand();

            var other = RunDrift(settings: Scoped(Other));
            var drifted = RunDrift(settings: Scoped(Table));
            var whole = RunDrift(settings: Scoped());

            Assert.Multiple(() =>
            {
                Assert.That(other.ExitCode, Is.EqualTo(0), "scoped to the matching table: " + other.Describe());
                Assert.That(other.Report?.Targets.SelectMany(t => t.Changes).Select(c => Unquoted(c.ObjectName)), Has.None.Contains(Table),
                    "the left-out table is neither changed nor dropped: " + other.Describe());
                Assert.That(TableScopeOf(other.SummaryJson), Has.Length.EqualTo(1).And.Some.EndsWith(Other), "the summary says the run was scoped, and to what");
                Assert.That(other.Log, Has.Some.Contains("Scoped to 1 table(s)"), "and so does the console");
                Assert.That(drifted.ExitCode, Is.EqualTo(5), "scoped to the drifted table: " + drifted.Describe());
                Assert.That(whole.ExitCode, Is.EqualTo(5), whole.Describe());
                Assert.That(TableScopeOf(whole.SummaryJson), Is.Null, "a whole run is not marked scoped");
                Assert.That(ColumnBExists(), Is.False, "a drift check changes nothing");
            });
        }
        finally
        {
            Exec(DropTable(Other));
        }
    }

    [Test]
    public void ATableScope_OnTheCommandLine_ScopesAWhatIfTheSameWay()
    {
        try
        {
            TwoTablesDeployed_TheFirstDriftedOutOfBand();

            // Each entry in the engine's own quotes, first and last in the list, through the command-line parser.
            var other = RunDrift($"--WhatIf --Tables:{QuotedEntry(Other)}", NoKindle);
            var both = RunDrift($"--WhatIf --Tables:{QuotedEntry(Other)},{QuotedEntry(Table)}", NoKindle);
            var whole = RunDrift("--WhatIf", NoKindle);

            Assert.Multiple(() =>
            {
                Assert.That(other.ExitCode, Is.EqualTo(0), other.Describe());
                Assert.That(both.ExitCode, Is.EqualTo(0), both.Describe());
                Assert.That(TableScopeOf(other.SummaryJson), Has.Length.EqualTo(1).And.Some.EndsWith(Other), other.SummaryJson);
                Assert.That(TableScopeOf(both.SummaryJson), Has.Length.EqualTo(2).And.Some.EndsWith(Other).And.Some.EndsWith(Table), both.SummaryJson);
                Assert.That(WhatIfSection(whole.SummaryJson), Does.Contain(Table), "unscoped, the preview lists the drifted table's change");
                Assert.That(WhatIfSection(both.SummaryJson), Does.Contain(Table), "with it in scope, so does the scoped preview");
                Assert.That(WhatIfSection(other.SummaryJson), Does.Not.Contain(Table), "left out, it is not listed");
                Assert.That(ColumnBExists(), Is.False, "a preview changes nothing");
            });
        }
        finally
        {
            Exec(DropTable(Other));
        }
    }

    // A scoped run checks the named table's indexes and keys, not only its columns. A key added out of band from the named
    // table to a left-out one is the named table's drift; scoped to the left-out table, it is not looked at.
    [Test]
    public void ATableScope_ChecksTheNamedTablesIndexesAndKeys_IncludingAKeyToALeftOutTable()
    {
        try
        {
            Exec(DropTable(Other));
            WriteFile("Tables", TableFileName(Other), TableJson(Other, "a"));
            Deploy();
            var settings = new Dictionary<string, string>(Scoped(Table)) { ["DropUnknownIndexes"] = "true" };

            Exec(Platform == Schema.Domain.Platform.SqlServer || Platform == Schema.Domain.Platform.PostgreSQL
                ? $"CREATE INDEX ix_drift_hand ON {Qualified(Table)} (a)" : $"CREATE INDEX ix_drift_hand ON {Table} (a)");
            var index = RunDrift(settings: settings);
            // With DropUnknownIndexes off (the default) a deploy leaves a database-only index alone, so neither a scoped nor a
            // whole-template drift reports it.
            var indexLeftAloneScoped = RunDrift(settings: Scoped(Table));
            var indexLeftAloneWhole = RunDrift(settings: NoKindle);
            Exec(Platform == Schema.Domain.Platform.SqlServer ? $"DROP INDEX ix_drift_hand ON dbo.{Table}"
                : Platform == Schema.Domain.Platform.PostgreSQL ? "DROP INDEX public.ix_drift_hand" : $"DROP INDEX ix_drift_hand ON {Table}");

            Exec($"ALTER TABLE {Qualified(Table)} ADD CONSTRAINT fk_drift_hand FOREIGN KEY (a) REFERENCES {Qualified(Other)} (id)");
            var key = RunDrift(settings: Scoped(Table));
            var keyFromTheOtherSide = RunDrift(settings: Scoped(Other));

            Assert.Multiple(() =>
            {
                Assert.That(index.ExitCode, Is.EqualTo(5), "an index added out of band: " + index.Describe());
                Assert.That(index.Report?.Targets.SelectMany(t => t.Changes).Select(c => c.ObjectName), Has.Some.Contains("ix_drift_hand"), index.Describe());
                Assert.That(indexLeftAloneScoped.ExitCode, Is.EqualTo(0), "DropUnknownIndexes off, scoped: " + indexLeftAloneScoped.Describe());
                Assert.That(indexLeftAloneWhole.ExitCode, Is.EqualTo(0), "DropUnknownIndexes off, whole template: " + indexLeftAloneWhole.Describe());
                Assert.That(key.ExitCode, Is.EqualTo(5), "a key added out of band: " + key.Describe());
                Assert.That(key.Report?.Targets.SelectMany(t => t.Changes).Select(c => c.ObjectName), Has.Some.Contains("fk_drift_hand"), key.Describe());
                Assert.That(keyFromTheOtherSide.ExitCode, Is.EqualTo(0), "the key belongs to the left-out table: " + keyFromTheOtherSide.Describe());
            });
        }
        finally
        {
            Exec(DropTable(Table));
            Exec(DropTable(Other));
        }
    }

    // One string, as SmithySettings_Target__Tables gives it, is a comma list: never ignored into a check of every table.
    [Test]
    public void ATableScopeGivenAsOneString_IsReadAsAList()
    {
        var run = RunDrift(settings: new Dictionary<string, string>(NoKindle) { ["Target:Tables"] = $" {Table} " });
        // Given both ways (a settings file and an environment variable), the array wins over the string.
        var both = RunDrift(settings: new Dictionary<string, string>(NoKindle) { ["Target:Tables"] = "no_such_table", ["Target:Tables:0"] = Table });
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(TableScopeOf(run.SummaryJson), Has.Length.EqualTo(1).And.Some.EndsWith(Table), run.SummaryJson);
            Assert.That(both.ExitCode, Is.EqualTo(0), both.Describe());
            Assert.That(TableScopeOf(both.SummaryJson), Has.Length.EqualTo(1).And.Some.EndsWith(Table), both.SummaryJson);
        });
    }

    // The WhatIfONLY setting is the same preview as the switch, so it takes a table scope; a deploy is refused only without it.
    [Test]
    public void ATableScope_WithTheWhatIfOnlySetting_IsAPreview()
    {
        var run = RunDrift("", new Dictionary<string, string>(Scoped(Table)) { ["WhatIfONLY"] = "true" });
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(run.Refusal, Is.Null, run.Describe());
            Assert.That(TableScopeOf(run.SummaryJson), Has.Length.EqualTo(1).And.Some.EndsWith(Table), run.SummaryJson);
        });
    }

    // Two templates in one database, and the scope names only the first one's table: the second is not run, and its table,
    // which the product owns, must not read as dropped from the package in the first one's deploy.
    [Test]
    public void ATableScope_LeavingASiblingTemplateWithNoTable_NeitherReportsNorDropsItsTables()
    {
        try
        {
            Exec(DropTable(Other));
            File.WriteAllText(Path.Join(PackageDir, "Product.json"), $$"""
                { "Name": "{{ProductName}}", "Platform": "{{Platform}}", "TemplateOrder": [ "Main", "Audit" ] }
                """);
            var audit = Path.Join(PackageDir, "Templates", "Audit");
            Directory.CreateDirectory(Path.Join(audit, "Tables"));
            File.WriteAllText(Path.Join(audit, "Template.json"), $$"""
                { "Name": "Audit", "DatabaseIdentificationScript": "SELECT '{{MainDb}}'", "ScriptFolders": [] }
                """);
            File.WriteAllText(Path.Join(audit, "Tables", TableFileName(Other)), TableJson(Other, "a"));
            var deployed = RunDrift("", NoKindle);
            Assert.That(deployed.ExitCode, Is.EqualTo(0), "the two-template deploy: " + deployed.Describe());

            var scoped = RunDrift(settings: Scoped(Table));
            Assert.Multiple(() =>
            {
                Assert.That(scoped.ExitCode, Is.EqualTo(0), scoped.Describe());
                Assert.That(scoped.Report?.Targets.SelectMany(t => t.Changes).Select(c => Unquoted(c.ObjectName)), Has.None.Contains(Other), scoped.Describe());
                Assert.That(scoped.Log, Has.Some.Contains("Audit has no table in scope"), "the emptied template is not run");
            });
        }
        finally
        {
            Exec(DropTable(Other));
        }
    }

    // A gate naming a custom property that only ANOTHER table declares: the token stays as written, the gate reads as
    // false, and the deploy drops the column it gates. --Validate cannot catch it package-wide (SS-TOK-001 sees the name
    // declared somewhere); SS-TOK-006 resolves it per object and warns.
    [Test]
    public void AGateNamingAPropertyOfAnotherTable_IsRefusedByTheDeployAndByValidate_AndTheColumnStays()
    {
        try
        {
            Exec(DropTable(Other));
            WriteFile("Tables", TableFileName(Other), System.Text.RegularExpressions.Regex.Replace(TableJson(Other, "a"),
                @"(""Name"": ""[\[`]?" + Other + @"[\]`]?"",)", m => m.Value + @" ""Extensions"": { ""Tier"": ""Hot"" },"));
            Deploy();
            Assert.That(ColumnBExists(), Is.True, "deployed as declared first");

            var gated = System.Text.RegularExpressions.Regex.Replace(TableJson(Table, "a", "b"),
                @"(""Name"": ""\[?b\]?"",)", m => m.Value + @" ""ShouldApplyExpression"": ""'{{Table.Tier}}' = 'Hot'"",");
            // The control: with Tier on the table itself, the same gate is true and the column stays.
            WriteFile("Tables", TableFileName(Table), System.Text.RegularExpressions.Regex.Replace(gated,
                @"(""Name"": ""[\[`]?" + Table + @"[\]`]?"",)", m => m.Value + @" ""Extensions"": { ""Tier"": ""Hot"" },"));
            Deploy();
            Assert.That(ColumnBExists(), Is.True, "the gate reads its own table's Tier");

            WriteFile("Tables", TableFileName(Table), gated);
            IReadOnlyList<Schema.Validation.Finding> findings;
            lock (Schema.Isolators.FactoryContainer.SharedLockObject)
            {
                var saved = Schema.Isolators.FactoryContainer.Resolve<Microsoft.Extensions.Configuration.IConfigurationRoot>();
                Schema.Isolators.FactoryContainer.Register<Microsoft.Extensions.Configuration.IConfigurationRoot>(
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                        .AddInMemoryCollection(new Dictionary<string, string> { ["SchemaPackagePath"] = PackageDir }!).Build());
                try
                {
                    findings = new Schema.Validation.SchemaPackageValidator(Schema.Validation.PackageLoader.LoadPackage,
                        Schema.Validation.ValidationCheckRegistry.Default()).Validate(PackageDir).Findings.ToList();
                }
                finally
                {
                    Schema.Isolators.FactoryContainer.Register(saved);
                }
            }
            var refused = RunDrift("");

            Assert.Multiple(() =>
            {
                Assert.That(refused.ExitCode, Is.EqualTo(2), refused.Describe());
                Assert.That(ColumnBExists(), Is.True, "refused before anything changes");
                Assert.That(findings.Where(f => f.Code == "SS-TOK-001"), Is.Empty, "the name is declared somewhere, so the package-wide check passes it");
                Assert.That(findings.Where(f => f.Code == "SS-TOK-006" && f.Severity == Schema.Validation.Severity.Error).Select(f => f.Message),
                    Has.Some.Contains("{{Table.Tier}}").And.Some.Contains("ShouldApplyExpression"), string.Join("\n", findings.Select(f => $"{f.Code} {f.Message}")));
            });
        }
        finally
        {
            Exec(DropTable(Other));
        }
    }

    // A column's CheckExpression takes a custom-property token on every engine that has one (MySQL columns have none): the
    // deployed constraint holds the value, not the token, which PostgreSQL and MariaDB used to send as written.
    [Test]
    public void AColumnCheckExpression_TakesACustomPropertyToken()
    {
        if (Platform == Schema.Domain.Platform.MySQL) Assert.Ignore("A MySQL column declares no CheckExpression.");
        if (Platform == Schema.Domain.Platform.MariaDb
            && System.Text.RegularExpressions.Regex.Match(Scalar("SELECT VERSION()")?.ToString() ?? "", @"^(\d+)\.(\d+)\.(\d+)") is { Success: true } v
            && int.Parse(v.Groups[1].Value) * 10000 + int.Parse(v.Groups[2].Value) * 100 + int.Parse(v.Groups[3].Value) < 100222)
            Assert.Ignore("MariaDB keeps CHECK constraints, and lists them in information_schema.CHECK_CONSTRAINTS, from 10.2.22.");
        var (json, query) = Platform switch
        {
            Schema.Domain.Platform.SqlServer => ("""
                { "Schema": "[dbo]", "Name": "[tok_chk]", "Extensions": { "Limit": "9" },
                  "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[amount]", "DataType": "INT", "Nullable": true, "CheckExpression": "[amount] < {{Table.Limit}}" } ],
                  "Indexes": [ { "Name": "[PK_tok_chk]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
                """, "SELECT MAX(definition) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.tok_chk')"),
            Schema.Domain.Platform.PostgreSQL => ("""
                { "Schema": "public", "Name": "tok_chk", "Extensions": { "Limit": "9" },
                  "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "amount", "DataType": "integer", "Nullable": true, "CheckExpression": "amount < {{Table.Limit}}" } ],
                  "Indexes": [ { "Name": "pk_tok_chk", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                """, "SELECT string_agg(pg_get_constraintdef(oid), ' ') FROM pg_constraint WHERE conrelid = 'public.tok_chk'::regclass AND contype = 'c'"),
            _ => ("""
                { "Name": "tok_chk", "Extensions": { "Limit": "9" },
                  "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "amount", "DataType": "INT", "Nullable": true, "CheckExpression": "amount < {{Table.Limit}}" } ],
                  "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "IndexColumns": "id" } ] }
                """, "SELECT GROUP_CONCAT(CHECK_CLAUSE) FROM information_schema.CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'tok_chk'")
        };
        Exec(DropTable("tok_chk"));
        try
        {
            WriteFile("Tables", TableFileName("tok_chk"), json);
            Deploy();
            Assert.That(Scalar(query)?.ToString(), Does.Match(@"<\s*\(?9\b").And.Not.Contain("{{"), "the constraint holds the property's value");
        }
        finally
        {
            Exec(DropTable("tok_chk"));
        }
    }

    // A MySQL or MariaDB full-text index's gate takes a custom-property token: true keeps the index, false leaves it undeclared
    // and drops it. Before, the token stayed as written, so the gate was always false.
    [Test]
    public void AFullTextIndexGate_TakesACustomPropertyToken()
    {
        if (KindlesInATransaction) Assert.Ignore("A full-text index gate of this shape is MySQL and MariaDB.");
        static string Json(string keep) => """
            { "Name": "tok_ft", "Extensions": { "Keep": "KEEP" },
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "body", "DataType": "TEXT", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "IndexColumns": "id" } ],
              "FullTextIndexes": [ { "Name": "ft_tok", "Columns": "body", "ShouldApplyExpression": "'{{Table.Keep}}' = 'yes'" } ] }
            """.Replace("KEEP", keep);
        long Indexes() => Count("SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'tok_ft' AND INDEX_NAME = 'ft_tok'");
        Exec(DropTable("tok_ft"));
        try
        {
            WriteFile("Tables", TableFileName("tok_ft"), Json("yes"));
            Deploy();
            var kept = Indexes();
            WriteFile("Tables", TableFileName("tok_ft"), Json("no"));
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(kept, Is.GreaterThan(0), "the gate read the table's Keep = yes");
                Assert.That(Indexes(), Is.Zero, "Keep = no: the gate is false and the index is no longer declared");
            });
        }
        finally
        {
            Exec(DropTable("tok_ft"));
        }
    }

    // A SQL Server edge constraint's gate takes a custom-property token, as every other gate does.
    [Test]
    public void AnEdgeConstraintGate_TakesACustomPropertyToken()
    {
        if (Platform != Schema.Domain.Platform.SqlServer) Assert.Ignore("Edge constraints are SQL Server.");
        if (Convert.ToInt32(Scalar("SELECT CONVERT(INT, SERVERPROPERTY('ProductMajorVersion'))")) < 15) Assert.Ignore("Edge constraints are SQL Server 2019.");
        static string Json(string keep) => """
            { "Schema": "[dbo]", "Name": "[tok_edge]", "GraphType": "Edge", "Extensions": { "Keep": "KEEP" },
              "Columns": [ { "Name": "[Since]", "DataType": "DATE", "Nullable": true } ],
              "EdgeConstraints": [ { "Name": "[EC_tok]", "Clauses": [ { "FromTable": "[dbo].[tok_person]", "ToTable": "[dbo].[tok_city]" } ],
                                     "ShouldApplyExpression": "'{{Table.Keep}}' = 'yes'" } ] }
            """.Replace("KEEP", keep);
        long Constraints() => Count("SELECT COUNT(*) FROM sys.edge_constraints WHERE parent_object_id = OBJECT_ID('dbo.tok_edge')");
        const string drop = "DROP TABLE IF EXISTS dbo.tok_edge; DROP TABLE IF EXISTS dbo.tok_person; DROP TABLE IF EXISTS dbo.tok_city;";
        Exec(drop);
        Exec("CREATE TABLE dbo.tok_person ([Id] INT NOT NULL) AS NODE; CREATE TABLE dbo.tok_city ([Id] INT NOT NULL) AS NODE;");
        try
        {
            WriteFile("Tables", TableFileName("tok_edge"), Json("yes"));
            Deploy();
            var kept = Constraints();
            WriteFile("Tables", TableFileName("tok_edge"), Json("no"));
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(kept, Is.EqualTo(1), "the gate read the table's Keep = yes");
                Assert.That(Constraints(), Is.Zero, "Keep = no: the gate is false and the constraint is no longer declared");
            });
        }
        finally
        {
            Exec(drop);
        }
    }

    // A typo must never read as a clean check of the whole template.
    [Test]
    public void ATableScopeNamingNoTable_IsRefused_NamingTheEntry()
    {
        var run = RunDrift(settings: Scoped(Table, "no_such_table"));
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("no_such_table").And.Some.Contains("Target:Tables"), run.Describe());
            Assert.That(run.Report?.Drifted ?? false, Is.False, run.Describe());
            Assert.That(TableScopeOf(run.SummaryJson), Is.EqualTo(new[] { Table, "no_such_table" }),
                "a refused run is still marked scoped, with the entries as given");
        });
    }

    [Test]
    public void ATableScopeOnADeploy_IsRefused()
    {
        var run = RunDrift("", Scoped(Table));
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Refusal, Does.Contain("Target:Tables").And.Contain("--Drift"), run.Describe());
        });
    }

    // A scoped run runs no script: a view changed out of band is not the named table's drift.
    [Test]
    public void ATableScope_LeavesTheScriptsOut()
    {
        Exec(DropView(View));
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""", "Views");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Views", $"{View}.sql", ViewScript(View, 1));
        Deploy();
        Exec(ViewScript(View, 2));

        var scoped = RunDrift(settings: Scoped(Table));
        var whole = RunDrift(settings: Scoped());
        Assert.Multiple(() =>
        {
            Assert.That(scoped.ExitCode, Is.EqualTo(0), scoped.Describe());
            Assert.That(whole.ExitCode, Is.EqualTo(5), "the same target unscoped: " + whole.Describe());
        });
    }

    // A server setting declared at a value the shared server does not have, with Fix on: a whole drift check counts it. Only
    // read, never changed, since a drift check changes nothing.
    private string DriftedServerSetting() => Platform switch
    {
        Schema.Domain.Platform.SqlServer => """{ "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "47" }""",
        Schema.Domain.Platform.PostgreSQL => """{ "Kind": "Parameter", "Name": "log_min_duration_statement", "Value": "2468" }""",
        _ => """{ "Kind": "Variable", "Name": "max_connections", "Value": "1234" }"""
    };

    // The product's own Before scripts and its server settings say nothing about a table: a scoped run reads neither.
    [Test]
    public void ATableScope_LeavesTheServerSettingsAndTheProductScriptsOut()
    {
        File.WriteAllText(System.IO.Path.Join(PackageDir, "Product.json"), $$"""
            { "Name": "{{ProductName}}", "Platform": "{{Platform}}", "TemplateOrder": [ "Main" ],
              "ScriptFolders": [ { "FolderPath": "Product Before", "QuenchSlot": "Before" } ] }
            """);
        System.IO.Directory.CreateDirectory(System.IO.Path.Join(PackageDir, "Product Before"));
        File.WriteAllText(System.IO.Path.Join(PackageDir, "Product Before", "marker.sql"), "SELECT 1");
        File.WriteAllText(System.IO.Path.Join(PackageDir, "ServerSettings.json"),
            $$"""{ "Settings": [ {{DriftedServerSetting().TrimEnd('}')}}, "Fix": true, "OnDrift": "Warn" } ] }""");

        var scopedDrift = RunDrift(settings: Scoped(Table));
        var wholeDrift = RunDrift(settings: Scoped());
        var scopedWhatIf = RunDrift($"--WhatIf --Tables:{Table}", NoKindle);
        var wholeWhatIf = RunDrift("--WhatIf", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(wholeDrift.ExitCode, Is.EqualTo(5), "unscoped, the server setting is drift: " + wholeDrift.Describe());
            Assert.That(scopedDrift.ExitCode, Is.EqualTo(0), "scoped, it is not read: " + scopedDrift.Describe());
            Assert.That(scopedWhatIf.ExitCode, Is.EqualTo(0), scopedWhatIf.Describe());
            Assert.That(wholeWhatIf.ExitCode, Is.EqualTo(0), wholeWhatIf.Describe());
            Assert.That(wholeWhatIf.Log, Has.Some.Contains("Before Product"), "unscoped, the product's Before scripts are previewed");
            Assert.That(scopedWhatIf.Log, Has.None.Contains("Before Product"), "scoped, they are not");
        });
    }

    /// <summary>
    /// A type a column can be declared as, made by an object script: its idempotent create script under two different texts,
    /// the column's DataType, and how to drop it. Null on MySQL and MariaDB, which have no user-defined types.
    /// </summary>
    protected virtual (string Script1, string Script2, string DataType, string Drop)? ScriptedType => null;

    // A named table whose column is of a type a script makes. The scoped run skips the script, which has changed since the
    // deploy: the table must still compare clean, neither a false difference nor a failure.
    [Test]
    public void ATableScope_OverATypeAScriptMakes_ComparesTheTableClean()
    {
        if (ScriptedType == null) Assert.Ignore("MySQL and MariaDB have no user-defined types.");
        var type = ScriptedType.Value;
        try
        {
            Exec(DropTable(Table));
            Exec(type.Drop);
            WritePackage("""{ "FolderPath": "Types", "QuenchSlot": "Objects" }""", "Types");
            WriteFile("Types", "drift_type.sql", type.Script1);
            WriteFile("Tables", TableFileName(Table), System.Text.RegularExpressions.Regex.Replace(TableJson(Table, "a"),
                @"(""Name"": ""\[?a\]?"", ""DataType"": "")[^""]+""", m => m.Groups[1].Value + type.DataType + "\""));
            Deploy();
            WriteFile("Types", "drift_type.sql", type.Script2);

            var scoped = RunDrift(settings: Scoped(Table));
            Assert.That(scoped.ExitCode, Is.EqualTo(0), scoped.Describe());
        }
        finally
        {
            Exec(DropTable(Table));
            Exec(type.Drop);
        }
    }

    [Test]
    public void DriftAndWhatIfTogether_AreRefused()
    {
        var run = RunDrift("--Drift --WhatIf", NoKindle);
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2));
            Assert.That(run.Refusal, Does.Contain("--WhatIf"));
        });
    }

    [Test]
    public void WithKindlingOn_AnEngineWithoutTier1_IsRefusedNamingTheWaysOut()
    {
        if (KindlesInATransaction) Assert.Ignore("SQL Server and PostgreSQL kindle in a transaction.");
        var run = RunDrift();
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2));
            Assert.That(run.Refusal, Does.Contain("KindleTheForge").And.Contain("Target:DriftHelperDatabase"));
        });
    }

    // Tier 2 (MySQL, MariaDB): the helpers live in a database of their own, which the test makes and drops.
    private string MakeHelperDatabase()
    {
        var name = $"drift_helper_{Guid.NewGuid():N}"[..24];
        Exec($"CREATE DATABASE `{name}`");
        return name;
    }

    private static Dictionary<string, string> Helper(string database) => new() { ["Target:DriftHelperDatabase"] = database };

    [Test]
    public void Tier2_AMatchingTargetIsClean_AndAColumnDroppedOutOfBandIsDrift()
    {
        if (KindlesInATransaction) Assert.Ignore("Tier 2 is for MySQL and MariaDB.");
        var helper = MakeHelperDatabase();
        try
        {
            var clean = RunDrift(settings: Helper(helper));
            AssertClean(clean);
            Assert.That(clean.DriftTier, Is.EqualTo(2));

            Exec(DropColumn(Table, "b"));
            AssertTheDroppedColumnIsDrift(RunDrift(settings: Helper(helper)));
        }
        finally
        {
            Exec($"DROP DATABASE IF EXISTS `{helper}`");
        }
    }

    [Test]
    public void Tier2_AHelperDatabaseInAnotherCase_IsTheTargetOnlyWhereTheServerFoldsNames()
    {
        if (KindlesInATransaction) Assert.Ignore("Tier 2 is for MySQL and MariaDB.");
        // MariaDB 10.6.8 empties a database whose name differs in case from a dropped one and sorts after it (MDEV-28802): the one dropped is
        // the later one, in lower case.
        var helper = MainDb.ToLowerInvariant() == MainDb ? MainDb.ToUpperInvariant() : MainDb.ToLowerInvariant();
        if (Count("SELECT @@lower_case_table_names") > 0)
        {
            Assert.That(RunDrift(settings: Helper(helper)).Log, Has.Some.Contains("is the target itself"));
            return;
        }
        Exec($"CREATE DATABASE `{helper}`");
        try
        {
            AssertClean(RunDrift(settings: Helper(helper)));
        }
        finally
        {
            Exec($"DROP DATABASE IF EXISTS `{helper}`");
        }
    }

    // The kindle goes to the helper database, and the target's stamps, run migrations and ownership come with it: a
    // stamped view, a migration already run and an owned table all read as they are on the target.
    [Test]
    public void Tier2_KindlesIntoTheHelper_AndReadsTheTargetsState()
    {
        if (KindlesInATransaction) Assert.Ignore("Tier 2 is for MySQL and MariaDB.");
        Exec(DropView(View));
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }, { "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""",
            "Views", "Before Scripts");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Views", $"{View}.sql", ViewScript(View, 1));
        WriteFile("Before Scripts", "first.sql", "SELECT 1");
        Deploy();
        MakeTheHelpersLookStale();
        // So only the helper database's copy can answer.
        Exec($"DROP PROCEDURE IF EXISTS `{MainDb}`.SchemaSmith_ModifiedTableQuench");
        var helper = MakeHelperDatabase();
        try
        {
            var run = RunDrift(settings: Helper(helper));
            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
                Assert.That(run.Report?.PendingMigrations, Is.Empty, run.Describe());
                Assert.That(run.Report?.Unverifiable, Is.Empty, run.Describe());
                Assert.That(StampNow(), Is.EqualTo("stale"), "nothing was kindled into the target");
                Assert.That(Count($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{helper}'"), Is.GreaterThan(0),
                    "the helpers went to the helper database");
            });
        }
        finally
        {
            Exec($"DROP DATABASE IF EXISTS `{helper}`");
            Deploy();
        }
    }

    [Test]
    public void Tier2_AHelperDatabaseThatIsNotThere_FailsTheTargetSayingSo()
    {
        if (KindlesInATransaction) Assert.Ignore("Tier 2 is for MySQL and MariaDB.");
        var run = RunDrift(settings: Helper("drift_helper_missing"));
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("drift_helper_missing").And.Some.Contains("does not create it"), run.Describe());
        });
    }
}
