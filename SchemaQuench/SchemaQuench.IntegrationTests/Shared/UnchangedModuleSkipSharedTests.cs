// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An object script whose text and whose module the server still renders as last applied is not re-run. Every
/// engine: deploy a view, a function, a procedure and a trigger twice; the second deploy runs none of them; a hand
/// change on the server brings that one back; a text change in the package brings that one back; an [ALWAYS] script
/// and the setting turned off run everything. The subclass supplies the engine's DDL.
/// </summary>
[NonParallelizable]
public abstract class UnchangedModuleSkipSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "UnchangedSkipProduct";
    /// <summary>The table JSON the trigger needs, in the engine's table-file shape.</summary>
    protected abstract string TableJson { get; }
    /// <summary>Folder-relative script files: Views/, Functions/, Procedures/, Triggers/.</summary>
    protected abstract Dictionary<string, string> Scripts { get; }
    /// <summary>A statement that changes the deployed view on the server behind SchemaSmith's back.</summary>
    protected abstract string AlterViewByHand { get; }
    /// <summary>The function script with a changed body.</summary>
    protected abstract string ChangedFunctionScript { get; }
    protected abstract string[] DropStatements { get; }
    /// <summary>One batch that creates f_unchanged and then f_second, returning 1, and what makes f_second return 9. On SQL Server and PostgreSQL a batch creates one module.</summary>
    protected virtual (string Script, string AlterTheSecond)? TwoInOneBatch => null;

    // Each test starts from no objects: a dropped module renders as nothing, so its stamp cannot match.
    [SetUp]
    public void SetUp()
    {
        Exec(DropOverView);
        foreach (var drop in DropStatements) Exec(drop);
        WritePackage(Scripts);
    }

    [OneTimeTearDown]
    public void DropObjects()
    {
        Exec(DropOverView);
        foreach (var drop in DropStatements) Exec(drop);
    }

    // A target database's connect that failed said only the provider's text -- "The operation has timed out" for a stall --
    // under "Begin Quench", naming neither the target nor that it was the connect. A refused login fails at the same open.
    [Test]
    public void AFailedConnect_NamesTheEngineTheTargetAndThatItWasTheConnect()
    {
        var result = Deploy(expectSuccess: false, login: ("schemasmith_no_such_user", "not-the-password"));
        var expected = $"Unable to connect to {Platform.ToDisplayName()} at 127.0.0.1 [Database: {MainDb}] with user schemasmith_no_such_user: ";
        Assert.That(result.Log.Where(l => l != null && l.StartsWith("ERROR")), Has.Some.Contains(expected),
            string.Join("\n", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
    }

    // SQL Server took a baseline script's error as the answer "no": the engine error was logged, then "Invalid baseline for
    // this release", which reads as a refusal of a database that was never checked. The other engines surfaced the error.
    [Test]
    public void ABaselineScriptThatFails_ReportsTheEngineError_NotAnInvalidBaseline()
    {
        var templatePath = Path.Join(TemplateDir, "Template.json");
        File.WriteAllText(templatePath, File.ReadAllText(templatePath).Replace("\"ScriptFolders\"",
            "\"BaselineValidationScript\": \"SELECT COUNT(*) FROM schemasmith_no_such_version_table\", \"ScriptFolders\""));

        var errors = Deploy(expectSuccess: false).Log.Where(l => l != null && l.StartsWith("ERROR")).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Some.Contains("schemasmith_no_such_version_table"), "the engine's error is reported");
            Assert.That(errors, Has.None.Contains("Invalid baseline"), string.Join("\n", errors));
        });
    }

    [Test]
    public void SecondDeploy_RunsNoModule_HandChangeAndTextChangeBringTheirScriptBack()
    {
        var first = Deploy().Outcomes;
        Assert.That(first.Values, Is.All.EqualTo(ScriptOutcome.Applied), "first deploy: " + Describe(first));

        var secondRun = Deploy();
        var second = secondRun.Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(second.Values, Is.All.EqualTo(ScriptOutcome.Unchanged), "an unchanged package must not re-run any module: " + Describe(second));
            // The documented line, on an ordinary deploy: it was written only on the retry pass, which a skipped script never reaches.
            foreach (var folder in second.Keys)
                Assert.That(secondRun.Log.Any(l => l != null && l.Contains("Unchanged, not re-run:") && l.Contains(folder)), Is.True,
                    $"the {folder} script says it was not re-run; log: " + string.Join(" | ", secondRun.Log));
        });

        Exec(AlterViewByHand);
        var third = Deploy().Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(third["Views"], Is.EqualTo(ScriptOutcome.Applied), "a view changed on the server must be re-applied: " + Describe(third));
            Assert.That(third.Where(kv => kv.Key != "Views").Select(kv => kv.Value), Is.All.EqualTo(ScriptOutcome.Unchanged), Describe(third));
        });

        var changed = new Dictionary<string, string>(Scripts) { ["Functions"] = ChangedFunctionScript };
        WritePackage(changed);
        var fourth = Deploy().Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(fourth["Functions"], Is.EqualTo(ScriptOutcome.Applied), "a function whose text changed must be re-applied: " + Describe(fourth));
            Assert.That(fourth.Where(kv => kv.Key != "Functions").Select(kv => kv.Value), Is.All.EqualTo(ScriptOutcome.Unchanged), Describe(fourth));
        });

        var fifth = Deploy().Outcomes;
        Assert.That(fifth.Values, Is.All.EqualTo(ScriptOutcome.Unchanged), "the re-applied function must be stamped again: " + Describe(fifth));
    }

    [Test]
    public void TheSecondModuleOfABatch_ChangedByHand_BringsTheScriptBack()
    {
        if (TwoInOneBatch is not var (script, alterTheSecond)) { Assert.Ignore("A batch creates one module here."); return; }
        WritePackage(new Dictionary<string, string>(Scripts) { ["Functions"] = script });
        Deploy();
        var unchanged = Deploy().Outcomes;
        foreach (var statement in alterTheSecond.Split('\n')) Exec(statement);

        var preview = Deploy(whatIf: true).Outcomes;
        var run = Deploy().Outcomes;
        var value = Count("SELECT f_second()");
        var again = Deploy().Outcomes;

        Assert.Multiple(() =>
        {
            Assert.That(unchanged["Functions"], Is.EqualTo(ScriptOutcome.Unchanged), "a script that creates two is still skipped");
            Assert.That((preview["Functions"], run["Functions"]), Is.EqualTo((ScriptOutcome.Applied, ScriptOutcome.Applied)));
            Assert.That(value, Is.EqualTo(1), "the package's definition is back");
            Assert.That(again["Functions"], Is.EqualTo(ScriptOutcome.Unchanged));
        });
    }

    // After an upgrade nothing has changed on the server, so a drift check before the first deploy must not say that it has.
    [Test]
    public void AStampOfTheFirstModuleOnly_IsNoStampOfTheBatch()
    {
        if (TwoInOneBatch is not var (script, _)) { Assert.Ignore("A batch creates one module here."); return; }
        const string ofTheScript = "WHERE ScriptPath LIKE '%Functions%'";
        Exec($"DELETE FROM SchemaSmith_ScriptStamp {ofTheScript}");
        WritePackage(new Dictionary<string, string>(Scripts) { ["Functions"] = script.Replace("CREATE FUNCTION `f_second`() RETURNS INT DETERMINISTIC RETURN 1", "SET @second = 1") });
        Deploy();
        var ofTheFirst = Scalar($"SELECT DefinitionHash FROM SchemaSmith_ScriptStamp {ofTheScript}");
        WritePackage(new Dictionary<string, string>(Scripts) { ["Functions"] = script });
        Deploy();
        Assert.That(Count("SELECT f_second()"), Is.EqualTo(1), "setup: the batch creates both");
        Exec($"UPDATE SchemaSmith_ScriptStamp SET DefinitionHash = '{ofTheFirst}' {ofTheScript}");

        var drift = RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" });
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(drift.ExitCode, Is.Zero, drift.Describe());
            Assert.That(drift.Report.Unverifiable.Select(u => u.Reason), Does.Contain("notStamped"), drift.Describe());
            Assert.That(RanReasons(run), Is.EquivalentTo(new Dictionary<string, string> { ["Functions"] = "notStamped" }));
            Assert.That(Deploy().Outcomes["Functions"], Is.EqualTo(ScriptOutcome.Unchanged));
        });
    }

    // A view takes its table's columns when it is created, so its text and its rendering stayed as stamped while the
    // table grew: a SELECT * view skipped as unchanged never showed a column the same deploy added.
    [Test]
    public void ASelectStarView_PicksUpAColumnTheSameDeployAddsToItsTable_AndIsStampedAgain()
    {
        var starView = Scripts["Views"].Replace("SELECT x FROM", "SELECT * FROM").Replace("select `x` from", "select * from");
        Assert.That(starView, Is.Not.EqualTo(Scripts["Views"]), "setup: the view must read every column");
        var scripts = new Dictionary<string, string>(Scripts) { ["Views"] = starView };

        WritePackage(scripts);
        Deploy();
        Assert.That(Deploy().Outcomes["Views"], Is.EqualTo(ScriptOutcome.Unchanged), "setup: the view is stamped");
        Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(2), "setup");

        WritePackage(scripts, tableJson: WidenedTableJson());
        var third = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(3), "the view shows the column its table gained: " + third.Describe());
            Assert.That(third.Outcomes["Views"], Is.EqualTo(ScriptOutcome.Applied));
        });

        var fourth = Deploy().Outcomes;
        Assert.That(fourth.Values, Is.All.EqualTo(ScriptOutcome.Unchanged), "the re-run view is stamped again: " + Describe(fourth));
    }

    // The audit row that says which table changed was read up to the first dot or parenthesis of the table's own name.
    [TestCase("unchanged_t (old)")]
    [TestCase("unchanged_t.old")]
    public void ASelectStarView_OverATableWithADotOrAParenthesisInItsName_PicksUpTheColumnToo(string table)
    {
        var quoted = Platform switch { Platform.SqlServer => $"[dbo].[{table}]", Platform.PostgreSQL => $"\"public\".\"{table}\"", _ => $"`{table}`" };
        var plainRef = Platform switch { Platform.SqlServer => "dbo.unchanged_t", Platform.PostgreSQL => "public.unchanged_t", _ => "`unchanged_t`" };
        var starView = Regex.Replace(Scripts["Views"], @"SELECT `?x`? FROM " + Regex.Escape(plainRef), $"SELECT * FROM {quoted}", RegexOptions.IgnoreCase);
        Assert.That(starView, Does.Contain($"SELECT * FROM {quoted}"), "setup: the view reads every column of the table");
        string Odd(string json) => new Regex("unchanged_t").Replace(json, table, 1).Replace("PK_unchanged_t", "PK_odd").Replace("pk_unchanged_t", "pk_odd");
        try
        {
            WritePackage(Scripts);
            WriteFile("Tables", "odd.json", Odd(TableJson));
            WriteFile("Views", "v_unchanged_over.sql", starView.Replace("v_unchanged", "v_unchanged_over"));
            Deploy();
            Deploy();
            Assert.That(ViewColumns("v_unchanged_over"), Is.EqualTo(2), "setup");

            WriteFile("Tables", "odd.json", Odd(WidenedTableJson()));
            var third = Deploy();
            Assert.That(ViewColumns("v_unchanged_over"), Is.EqualTo(3), "the view shows the column its table gained: " + third.Describe());
        }
        finally
        {
            Exec(DropOverView);
            Exec($"DROP TABLE IF EXISTS {quoted}");
        }
    }

    // A view over that view keeps the old column list too, though its text may name no table the deploy changed. One that
    // also reads the table is found with the view it reads, and it sorts first: it must still be re-created after it.
    [TestCase(false)]
    [TestCase(true)]
    public void AViewOverASelectStarView_PicksUpTheColumnToo(bool readsTheTableToo)
    {
        var starView = Scripts["Views"].Replace("SELECT x FROM", "SELECT * FROM").Replace("select `x` from", "select * from");
        var tableRef = Platform switch { Platform.SqlServer => "dbo.unchanged_t", Platform.PostgreSQL => "public.unchanged_t", _ => "`unchanged_t`" };
        var viewRef = tableRef.Replace("unchanged_t", "v_unchanged");
        var overView = Regex.Replace(starView.Replace("v_unchanged", "v_unchanged_over"), @"\* FROM " + Regex.Escape(tableRef),
            $"v.* FROM {viewRef} v" + (readsTheTableToo ? $" WHERE EXISTS (SELECT 1 FROM {tableRef})" : ""), RegexOptions.IgnoreCase);
        Assert.That(overView, Does.Contain($"FROM {viewRef} v"), "setup: the second view reads the first");
        var scripts = new Dictionary<string, string>(Scripts) { ["Views"] = starView };

        WritePackage(scripts);
        WriteFile("Views", "v_unchanged_over.sql", overView);
        Deploy();
        Deploy();
        Assert.That(ViewColumns("v_unchanged_over"), Is.EqualTo(2), "setup");

        WritePackage(scripts, tableJson: WidenedTableJson());
        WriteFile("Views", "v_unchanged_over.sql", overView);
        var third = Deploy();
        Assert.That(ViewColumns("v_unchanged_over"), Is.EqualTo(3), "the view over the view shows the column too: " + third.Describe());
    }

    // An edited view runs before its table changes, so it took the old columns, and was then stamped with them for good.
    [Test]
    public void AnEditedSelectStarView_FollowsAColumnTheSameDeployDrops_AndIsReportedOnce()
    {
        var starView = Scripts["Views"].Replace("SELECT x FROM", "SELECT * FROM").Replace("select `x` from", "select * from");
        var scripts = new Dictionary<string, string>(Scripts) { ["Views"] = starView };
        WritePackage(scripts);
        Deploy();
        Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(2), "setup");

        var narrowed = Regex.Replace(TableJson, @",\s*\{ ""Name"": ""\[?`?w\]?`?""[^}]*\}", "");
        Assert.That(narrowed, Is.Not.EqualTo(TableJson), "setup: the table loses a column");
        scripts["Views"] = "-- edited\n" + starView;
        WritePackage(scripts, tableJson: narrowed);
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(1), "the view shows what its table has: " + second.Describe());
            Assert.That(second.Audit.Count(r => r.Action == "ran" && FolderOf(r.ObjectName) == "Views"), Is.EqualTo(1), "one row for a view that ran twice");
        });
        Assert.That(Deploy().Outcomes["Views"], Is.EqualTo(ScriptOutcome.Unchanged), "stamped as it is now");
    }

    // The first object pass runs before the tables, so an edited view was created there without a column the same deploy
    // adds, and was stamped: no later deploy gave it the column.
    [Test]
    public void AnEditedSelectStarView_PicksUpAColumnTheSameDeployAdds_AndIsReportedOnce()
    {
        var starView = Scripts["Views"].Replace("SELECT x FROM", "SELECT * FROM").Replace("select `x` from", "select * from");
        var scripts = new Dictionary<string, string>(Scripts) { ["Views"] = starView };
        WritePackage(scripts);
        Deploy();
        Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(2), "setup");

        scripts["Views"] = "-- edited\n" + starView;
        WritePackage(scripts, tableJson: WidenedTableJson());
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(3), "the view shows the column its table gained: " + second.Describe());
            Assert.That(second.Audit.Count(r => r.Action == "ran" && FolderOf(r.ObjectName) == "Views"), Is.EqualTo(1), "one row for a view that ran twice");
        });
        Assert.That(Deploy().Outcomes["Views"], Is.EqualTo(ScriptOutcome.Unchanged), "stamped as it is now");
    }

    // A plain CREATE VIEW that ran before its table changed cannot run again over the view it made: the run says so.
    [Test]
    public void AnEditedPlainCreateView_OverATableTheSameDeployChanges_IsWarnedAbout()
    {
        WritePackage(Scripts);
        Deploy();
        Exec(DropOverView.Replace("v_unchanged_over", "v_unchanged"));
        var plain = Regex.Replace(Scripts["Views"], @"\bCREATE OR (ALTER|REPLACE)\b", "CREATE", RegexOptions.IgnoreCase);
        Assert.That(plain, Is.Not.EqualTo(Scripts["Views"]), "setup: the script cannot run twice");
        var narrowed = Regex.Replace(TableJson, @",\s*\{ ""Name"": ""\[?`?w\]?`?""[^}]*\}", "");

        WritePackage(new Dictionary<string, string>(Scripts) { ["Views"] = plain }, tableJson: narrowed);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(run.Log.Where(l => l != null && l.StartsWith("WARN") && l.Contains("it cannot run twice")).ToList(), Has.Count.EqualTo(1).And.All.Contain("v_unchanged"), run.Describe());
            Assert.That(ViewColumns("v_unchanged"), Is.EqualTo(1), "the view is there");
        });
    }

    private string WidenedTableJson()
    {
        var widened = Regex.Replace(TableJson, @"\{ ""Name"": ""(\[?`?)w(\]?`?)"", ""DataType"": ""([^""]+)"", ""Nullable"": true \}",
            m => m.Value + $@", {{ ""Name"": ""{m.Groups[1].Value}z{m.Groups[2].Value}"", ""DataType"": ""{m.Groups[3].Value}"", ""Nullable"": true }}");
        Assert.That(widened, Is.Not.EqualTo(TableJson), "setup: the table gains a column");
        return widened;
    }

    private long ViewColumns(string view)
    {
        var schema = Platform switch { Platform.SqlServer => "dbo", Platform.PostgreSQL => "public", _ => MainDb };
        return Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{schema}' AND TABLE_NAME = '{view}'");
    }

    private string DropOverView => Platform switch
    {
        Platform.SqlServer => "DROP VIEW IF EXISTS [dbo].[v_unchanged_over]",
        Platform.PostgreSQL => "DROP VIEW IF EXISTS public.v_unchanged_over",
        _ => "DROP VIEW IF EXISTS `v_unchanged_over`"
    };

    [Test]
    public void AlwaysMarker_Sentinel_RunScriptsTwice_AndTheSettingOff_RunEveryTime()
    {
        WritePackage(Scripts, viewFileName: "v_unchanged [ALWAYS].sql");
        Deploy();
        var second = Deploy().Outcomes;
        Assert.That(second["Views"], Is.EqualTo(ScriptOutcome.Applied), "an [ALWAYS] script runs every time: " + Describe(second));

        var sentinel = new Dictionary<string, string>(Scripts) { ["Views"] = "-- SchemaSmith: AlwaysRun\n" + Scripts["Views"] };
        WritePackage(sentinel);
        Deploy();
        var third = Deploy().Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(third["Views"], Is.EqualTo(ScriptOutcome.Applied), "a script carrying the AlwaysRun sentinel runs every time: " + Describe(third));
            Assert.That(third.Where(kv => kv.Key != "Views").Select(kv => kv.Value), Is.All.EqualTo(ScriptOutcome.Unchanged), Describe(third));
        });

        WritePackage(Scripts);
        Deploy();
        var twice = Deploy(runTwice: true).Outcomes;
        Assert.That(twice.Values, Is.All.EqualTo(ScriptOutcome.Applied), "RunScriptsTwice runs every script: " + Describe(twice));
        var off = Deploy(skipUnchanged: false).Outcomes;
        Assert.That(off.Values, Is.All.EqualTo(ScriptOutcome.Applied), "with SkipUnchangedObjects off every script runs: " + Describe(off));
    }

    [Test]
    public void CustomFolderWithoutObjectType_RunsEveryTime()
    {
        WritePackage(Scripts, customFolder: true);
        Deploy();
        var second = Deploy().Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(second["Custom"], Is.EqualTo(ScriptOutcome.Applied), "a script from a folder declared without an ObjectType is not stamped: " + Describe(second));
            Assert.That(second.Where(kv => kv.Key != "Custom").Select(kv => kv.Value), Is.All.EqualTo(ScriptOutcome.Unchanged), Describe(second));
        });
    }

    [Test]
    public void WhatIf_ReportsUnchangedScripts_WouldReapplyAHandChange_AndStampsNothing()
    {
        WritePackage(Scripts);
        Deploy();
        var unchanged = Deploy(whatIf: true);
        var whatIf = unchanged.Outcomes;
        Assert.That(whatIf.Values, Is.All.EqualTo(ScriptOutcome.Unchanged), "WhatIf after a deploy reports every module unchanged: " + Describe(whatIf));

        Exec(AlterViewByHand);
        var preview = Deploy(whatIf: true);
        var afterHandChange = preview.Outcomes;
        Assert.Multiple(() =>
        {
            Assert.That(afterHandChange["Views"], Is.EqualTo(ScriptOutcome.Applied), "WhatIf would re-apply a view changed on the server: " + Describe(afterHandChange));
            Assert.That(afterHandChange.Where(kv => kv.Key != "Views").Select(kv => kv.Value), Is.All.EqualTo(ScriptOutcome.Unchanged), Describe(afterHandChange));
            Assert.That(unchanged.Log.Count(l => l.Contains("does not send object scripts")), Is.Zero, "nothing would run, so nothing is untried");
            Assert.That(preview.Log.Count(l => l.Contains("does not send object scripts")), Is.EqualTo(1), string.Join("\n", preview.Log));
        });

        var real = Deploy().Outcomes;
        Assert.That(real["Views"], Is.EqualTo(ScriptOutcome.Applied), "WhatIf wrote no stamp, so the real deploy still sees the hand change: " + Describe(real));
    }

    // Which modules a run would skip and which it would run again was reported; why one runs again was not: an edited
    // script and a module changed on the server both read as a modify.
    [Test]
    public void EveryModuleThatRunsAgain_SaysWhy_InTheRunTheWhatIfAndTheDriftCheck()
    {
        WritePackage(Scripts);
        var first = Deploy();
        Assert.That(RanReasons(first), Is.EquivalentTo(new Dictionary<string, string>
            { ["Views"] = "missing", ["Functions"] = "missing", ["Procedures"] = "missing", ["Triggers"] = "missing" }), "a first deploy creates every module");

        Exec(AlterViewByHand);
        WritePackage(new Dictionary<string, string>(Scripts) { ["Functions"] = ChangedFunctionScript });
        var expected = new Dictionary<string, string> { ["Views"] = "serverChanged", ["Functions"] = "scriptChanged" };

        // The deploy above kindled; MySQL and MariaDB refuse a drift check that would kindle outside a transaction.
        var drift = RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" });
        var driftReasons = drift.Report.Targets.SelectMany(t => t.Changes).Where(c => c.ObjectType == "modules")
            .ToDictionary(c => FolderOf(c.ObjectName), c => c.Reason);
        Assert.That(driftReasons, Is.EquivalentTo(expected), "the drift check: " + drift.Describe());

        var whatIf = Deploy(whatIf: true);
        var whatIfReasons = whatIf.WhatIf.Where(w => w.Category == WhatIfCategory.Apply && w.Reason != null)
            .ToDictionary(w => FolderOf(w.Script), w => w.Reason);
        Assert.That(whatIfReasons, Is.EquivalentTo(expected), "the WhatIf");

        Assert.That(RanReasons(Deploy()), Is.EquivalentTo(expected), "the deploy");

        WritePackage(Scripts, viewFileName: "v_unchanged [ALWAYS].sql");
        Deploy();
        Assert.That(RanReasons(Deploy()), Is.EquivalentTo(new Dictionary<string, string> { ["Views"] = "alwaysName" }), "an [ALWAYS] script");
    }

    // The summary is shared and compared between runs: a script is named by its path in the package, never by the folder
    // this machine keeps the package in.
    [Test]
    public void AScriptIsNamedByItsPathInThePackage_InTheDeployTheWhatIfAndTheDriftCheck()
    {
        WritePackage(Scripts);
        var deploy = Deploy();
        Exec(AlterViewByHand);
        var whatIf = Deploy(whatIf: true);
        var drift = RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false" });

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Audit.Where(r => r.Action == "ran").Select(r => r.ObjectName),
                Has.Member("Templates/Main/Procedures/p_unchanged.sql"), "the deploy's audit");
            Assert.That(whatIf.WhatIf.Where(w => w.Category == WhatIfCategory.Apply).Select(w => w.Script),
                Has.Member("Templates/Main/Views/v_unchanged.sql"), "the WhatIf");
            Assert.That(drift.Report.Targets.SelectMany(t => t.Changes).Where(c => c.ObjectType == "modules").Select(c => c.ObjectName),
                Has.Member("Templates/Main/Views/v_unchanged.sql"), "the drift check: " + drift.Describe());
            Assert.That(deploy.Audit.Select(r => r.ObjectName).Concat(whatIf.WhatIf.Select(w => w.Script)),
                Has.None.Contains(Path.GetFileName(PackageDir)), "no machine folder in any name");
        });
    }

    // A shared summary's failures named a script by the path the run was given, the user's folder included.
    [Test]
    public void AFailedScript_IsNamedByItsPathInThePackage_InTheFailureRecord()
    {
        WritePackage(new Dictionary<string, string>(Scripts) { ["Procedures"] = "SELECT no_such_column FROM no_such_table_anywhere;" });

        var run = Deploy(expectSuccess: false);

        var error = run.Failure?.Error;
        Assert.That(error, Is.Not.Null, "the deploy failed");
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("'Templates/Main/Procedures/p_unchanged.sql'"), "the script by its path in the package");
            Assert.That(error, Does.Not.Contain(Path.GetFileName(PackageDir)), "no machine folder");
        });
    }

    private static string FolderOf(string scriptPath) => Path.GetFileName(Path.GetDirectoryName(scriptPath.Replace('\\', '/')) ?? "");

    private static Dictionary<string, string> RanReasons(DeployResult result) =>
        result.Audit.Where(r => r.Action == "ran").ToDictionary(r => FolderOf(r.ObjectName), r => r.Reason);

    private static string Describe(Dictionary<string, ScriptOutcome> outcomes) => string.Join(", ", outcomes.Select(kv => $"{kv.Key}={kv.Value}"));

    private void WritePackage(Dictionary<string, string> scripts, string viewFileName = "v_unchanged.sql", bool customFolder = false, string tableJson = null)
    {
        // A folder declared without an ObjectType: the design's opt-out for scripts with side effects.
        var customFolderJson = customFolder ? """, { "FolderPath": "Custom", "QuenchSlot": "Objects" }""" : "";
        WritePackage("""
            { "FolderPath": "Functions", "QuenchSlot": "Objects", "ObjectType": "Functions" }, { "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" },
            { "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }, { "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Triggers" }
            """ + customFolderJson,
            "Views", "Functions", "Procedures", "Triggers", "Custom");
        WriteFile("Tables", "unchanged_t.json", tableJson ?? TableJson);
        WriteFile("Views", viewFileName, scripts["Views"]);
        WriteFile("Functions", "f_unchanged.sql", scripts["Functions"]);
        WriteFile("Procedures", "p_unchanged.sql", scripts["Procedures"]);
        WriteFile("Triggers", "tr_unchanged.sql", scripts["Triggers"]);
        if (customFolder) WriteFile("Custom", "p_custom.sql", scripts["Procedures"]);
    }
}
