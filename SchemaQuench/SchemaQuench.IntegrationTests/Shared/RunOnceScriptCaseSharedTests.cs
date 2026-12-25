// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A run-once script is known by its path. A path respelled only in case is the same script, and must not run again; two
/// scripts apart only by case are two, and both run or neither does. The pair comes from a zip, which holds both on any disk.
/// </summary>
public abstract class RunOnceScriptCaseSharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "RunOnceCaseProduct";

    /// <summary>Whether the run-once table in the main database can hold two paths that differ only in case.</summary>
    protected virtual bool TheRecordKeepsCaseApart => false;

    private string Owner => Platform.GetBasePlatform() switch { Platform.SqlServer => "dbo.", Platform.PostgreSQL => "public.", _ => "" };
    private string RanTable => Owner + "run_once_case_ran";

    private string RunOnceTable => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "SchemaSmith.CompletedMigrationScripts",
        Platform.PostgreSQL => "\"SchemaSmith\".\"CompletedMigrationScripts\"",
        _ => $"`{MainDb}`.SchemaSmith_CompletedMigrationScripts",
    };

    private string Quoted(string column) => Platform.GetBasePlatform() == Platform.PostgreSQL ? $"\"{column}\"" : column;

    [SetUp]
    public void StartWithNothingRun()
    {
        Cleanup();
        Exec($"CREATE TABLE {RanTable} (what VARCHAR(20))");
    }

    [TearDown]
    public void Cleanup()
    {
        Exec($"DROP TABLE IF EXISTS {RanTable}");
        foreach (var view in new[] { "RunOnceCase", "runoncecase" }) Exec($"DROP VIEW IF EXISTS {Owner}{NameOf(view)}");
        try { Exec($"DELETE FROM {RunOnceTable} WHERE {Quoted("ProductName")} = '{ProductName}'"); }
        catch (System.Data.Common.DbException) { /* the database was never kindled */ }
    }

    private string NameOf(string name) => Platform.GetBasePlatform() == Platform.PostgreSQL ? $"\"{name}\"" : name;

    private List<string> Values(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values.OrderBy(v => v, StringComparer.Ordinal).ToList();
    }

    private List<string> Ran() => Values($"SELECT what FROM {RanTable}");
    private List<string> Recorded() => Values($"SELECT {Quoted("ScriptPath")} FROM {RunOnceTable} WHERE {Quoted("ProductName")} = '{ProductName}'");
    private string Says(string what) => $"INSERT INTO {RanTable} (what) VALUES ('{what}');";

    [Test]
    public void ARunOnceScriptWhosePathChangedOnlyInCase_DoesNotRunAgain([Values("Migs/fix.sql", "migs/Fix.sql")] string respelled)
    {
        WriteScript("Migs/Fix.sql");
        Deploy();
        Assert.That(Ran(), Is.EqualTo(new[] { "once" }), "setup: the first deploy runs the script");

        WriteScript(respelled);
        var preview = Deploy(whatIf: true);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Log, Has.Some.Contains("SKIP (previously quenched)"), "the preview does not list it as a script that would run");
            Assert.That(preview.Log, Has.Some.Contains("Migs/Fix.sql").And.Some.Contains(respelled), "the preview names both spellings");
            Assert.That(Recorded(), Is.EqualTo(new[] { "Migs/Fix.sql" }), "a preview changes no record");
        });

        var next = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(next.Log, Has.Some.Contains($"'{respelled}' has already run, recorded as 'Migs/Fix.sql'"));
            Assert.That(Ran(), Is.EqualTo(new[] { "once" }), "the script ran again");
            Assert.That(Recorded(), Is.EqualTo(new[] { respelled }), "the record takes the new spelling");
        });

        var after = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Ran(), Is.EqualTo(new[] { "once" }), "the script ran on a later deploy");
            Assert.That(after.Log, Has.None.Contains("recorded as"), "said once, not on every deploy");
        });
    }

    // The clean-up of obsolete records looked for the gated-off script under its present spelling only.
    [Test]
    public void ARunOnceScriptRespelledWhileItsFolderIsGatedOff_DoesNotRunAgain()
    {
        WriteScript("Migs/Fix.sql", gate: 1);
        Deploy();
        WriteScript("Migs/fix.sql", gate: 0);
        Deploy();
        Assert.That(Recorded(), Is.EqualTo(new[] { "Migs/Fix.sql" }), "the record outlasts the deploy its folder is off for");

        WriteScript("Migs/fix.sql", gate: 1);
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Ran(), Is.EqualTo(new[] { "once" }), "the script ran again");
            Assert.That(Recorded(), Is.EqualTo(new[] { "Migs/fix.sql" }), "the record takes the new spelling");
        });
    }

    private void WriteScript(string path, int? gate = null)
    {
        var parts = path.Split('/');
        var expression = gate == null ? "" : $", \"ShouldApplyExpression\": \"SELECT {gate}\"";
        WritePackage($$"""{ "FolderPath": "{{parts[0]}}", "QuenchSlot": "Before"{{expression}} }""", parts[0]);
        WriteFile(parts[0], parts[1], Says("once"));
    }

    [Test]
    public void TwoRunOnceScriptsApartOnlyByCase_BothRunOnce_OrTheDeployIsRefusedBeforeAnythingRuns()
    {
        WritePackage("""{ "FolderPath": "Migs", "QuenchSlot": "Before" }""", "Migs");
        var zipped = new Dictionary<string, string> { ["Migs/Fix.sql"] = Says("upper"), ["Migs/fix.sql"] = Says("lower") };

        var preview = DeployZipped(zipped, whatIf: true);
        var first = DeployZipped(zipped);
        if (TheRecordKeepsCaseApart)
        {
            var second = DeployZipped(zipped);
            Assert.Multiple(() =>
            {
                Assert.That(new[] { preview, first, second }.Select(d => d.Failure), Is.All.Null);
                Assert.That(Ran(), Is.EqualTo(new[] { "lower", "upper" }), "each ran, and once");
                Assert.That(Recorded(), Is.EqualTo(new[] { "Migs/Fix.sql", "Migs/fix.sql" }));
            });
            return;
        }

        Assert.Multiple(() =>
        {
            foreach (var (run, deploy) in new[] { ("preview", preview), ("deploy", first) })
                Assert.That(string.Join("\n", deploy.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal))),
                    Does.Contain("'Migs/Fix.sql'").And.Contain("'Migs/fix.sql'").And.Contain("Nothing in this database was changed"), run);
            Assert.That(Ran(), Is.Empty, "neither script ran");
        });
    }

    // No difference in case: MySQL's and MariaDB's key holds the first 200 characters of the path. From a zip, for its long names.
    [Test]
    public void TwoRunOnceScriptsWhosePathsPartAfter200Characters_BothRunOnce_OrTheDeployIsRefused()
    {
        WritePackage("""{ "FolderPath": "Migs", "QuenchSlot": "Before" }""", "Migs");
        var shared = "Migs/" + new string('y', 200);
        var zipped = new Dictionary<string, string> { [shared + "_1.sql"] = Says("one"), [shared + "_2.sql"] = Says("two") };

        var first = DeployZipped(zipped);
        DeployZipped(zipped);

        var refused = Platform.GetBasePlatform() == Platform.MySQL;
        Assert.Multiple(() =>
        {
            Assert.That(first.Log.Any(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal) && l.Contains("first 200 characters") && l.Contains(shared + "_2.sql")), Is.EqualTo(refused));
            Assert.That(Ran(), Is.EqualTo(refused ? Array.Empty<string>() : new[] { "one", "two" }));
        });
    }

    // The switched-off script counts: once its folder is switched on, the record of one would replace the other's.
    [Test]
    public void ARunOnceScriptSwitchedOffByItsFolder_StillCountsAsOneOfThePair()
    {
        WritePackage("""{ "FolderPath": "Migs", "QuenchSlot": "Before" }, { "FolderPath": "Off", "QuenchSlot": "Before", "ShouldApplyExpression": "SELECT 0" }""", "Migs");
        var template = Path.Join(TemplateDir, "Template.json");
        File.WriteAllText(template, File.ReadAllText(template).Replace("\"Off\"", "\"migs\""));

        var deploy = DeployZipped(new Dictionary<string, string> { ["Migs/Fix.sql"] = Says("on"), ["migs/Fix.sql"] = Says("off") });

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Log.Any(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal) && l.Contains("'Migs/Fix.sql' and 'migs/Fix.sql'")), Is.EqualTo(!TheRecordKeepsCaseApart));
            Assert.That(Ran(), Is.EqualTo(TheRecordKeepsCaseApart ? new[] { "on" } : Array.Empty<string>()));
        });
    }

    [Test]
    public void TwoObjectScriptsApartOnlyByCase_EachRunWithTheirOwnText()
    {
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects" }""", "Views");
        // Names the server always keeps apart, so the test is of the files and not of the objects.
        string View(string name) => $"CREATE {(Platform.GetBasePlatform() == Platform.SqlServer ? "OR ALTER" : "OR REPLACE")} VIEW {Owner}{name} AS SELECT 1 AS one";
        try
        {
            DeployZipped(new Dictionary<string, string> { ["Views/Vw.sql"] = View("run_once_case_a"), ["Views/vw.sql"] = View("run_once_case_b") });
            Assert.That(Values("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME LIKE 'run\\_once\\_case\\__'"
                               .Replace("\\", Platform.GetBasePlatform() == Platform.SqlServer ? "" : "\\")),
                Is.EqualTo(new[] { "run_once_case_a", "run_once_case_b" }));
        }
        finally
        {
            foreach (var view in new[] { "run_once_case_a", "run_once_case_b" }) Exec($"DROP VIEW IF EXISTS {Owner}{view}");
        }
    }

    private DeployResult DeployZipped(Dictionary<string, string> scripts, bool whatIf = false)
    {
        var zip = PackageDir + ".zip";
        ZipFile.CreateFromDirectory(PackageDir, zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            foreach (var (path, text) in scripts)
            {
                using var writer = new StreamWriter(archive.CreateEntry("Templates/Main/" + path).Open());
                writer.Write(text);
            }
        lock (FactoryContainer.SharedLockObject)
            try
            {
                return Deploy(whatIf: whatIf, expectSuccess: false, settings: new Dictionary<string, string> { ["SchemaPackagePath"] = zip });
            }
            finally
            {
                (FactoryContainer.Resolve<ZipFileWrapper>() as IDisposable)?.Dispose();
                FactoryContainer.Unregister<ZipFileWrapper>();
                FactoryContainer.Unregister<ZipDirectoryWrapper>();
                File.Delete(zip);
            }
    }
}
