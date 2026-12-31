// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NSubstitute;
using Schema.Checkpointing;

namespace Schema.UnitTests.Checkpointing;

[TestFixture]
public class FileCheckpointManagerTests
{
    private string _tempDir;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"checkpoint_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private TrackingScope DbScope(string product = "TestProduct", string template = "Main",
        string server = "localhost", string database = "TestDB") =>
        new() { ProductName = product, TemplateName = template, Server = server, DatabaseName = database };

    private TrackingScope ProductScope(string product = "TestProduct") =>
        new() { ProductName = product };

    // How the deploy tracks a script: skip it when the checkpoint has it, otherwise run it and record it.
    private static void TrackScript(FileCheckpointManager mgr, TrackingScope scope, string slot, string scriptPath, Action work)
    {
        if (mgr.HasCompletedScript(scope, slot, scriptPath)) return;
        work();
        mgr.MarkScriptCompleted(scope, slot, scriptPath);
    }

    // A template need not be named (Template.json's Name defaults to empty), and its databases are checkpointed one by
    // one like any other's.
    [Test]
    public void AnUnnamedTemplatesDatabases_AreCheckpointedEachOnItsOwn()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var ran = new System.Collections.Generic.List<string>();

        mgr.Track(DbScope(template: "", database: "One"), "KindleForge", () => ran.Add("One"));
        mgr.Track(DbScope(template: "", database: "Two"), "KindleForge", () => ran.Add("Two"));
        mgr.Track(DbScope(template: "", database: "One"), "KindleForge", () => ran.Add("One again"));

        Assert.That(ran, Is.EqualTo(new[] { "One", "Two" }));
    }

    // Product-scope checkpoints stopped being written in 2.8; a scope that names no database is a defect.
    [Test]
    public void ANonDatabaseScope_IsRefused()
    {
        var mgr = new FileCheckpointManager(_tempDir);

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => mgr.Track(ProductScope(), "Main", () => { }));
            Assert.Throws<ArgumentException>(() => mgr.HasCompleted(ProductScope(), "Main"));
            Assert.Throws<ArgumentException>(() => mgr.ForgetStep(ProductScope(), "Main"));
            Assert.Throws<ArgumentException>(() => mgr.MarkScriptCompleted(ProductScope(), "Before", "a.sql"));
        });
    }

    // A failed deploy that undoes a finished step's work has to have the step run again when it is resumed.
    [Test]
    public void AForgottenStep_RunsAgainInTheResumedRun_AndTheOthersDoNot()
    {
        var stopped = new FileCheckpointManager(_tempDir);
        stopped.Track(DbScope(), "ModifiedTables", () => { });
        stopped.Track(DbScope(), "ValidateBaseline", () => { });

        stopped.ForgetStep(DbScope(), "ModifiedTables");

        var resumed = new FileCheckpointManager(_tempDir, adoptExisting: true);
        Assert.Multiple(() =>
        {
            Assert.That(resumed.HasCompleted(DbScope(), "ModifiedTables"), Is.False);
            Assert.That(resumed.HasCompleted(DbScope(), "ValidateBaseline"), Is.True);
        });
    }

    // The same for a script whose work the server rolled back.
    [Test]
    public void AForgottenScript_RunsAgainInTheResumedRun_AndTheOthersDoNot()
    {
        var stopped = new FileCheckpointManager(_tempDir);
        stopped.MarkScriptCompleted(DbScope(), "Before", "a.sql");
        stopped.MarkScriptCompleted(DbScope(), "Before", "b.sql");

        stopped.ForgetScript(DbScope(), "Before", "a.sql");

        var resumed = new FileCheckpointManager(_tempDir, adoptExisting: true);
        Assert.Multiple(() =>
        {
            Assert.That(resumed.HasCompletedScript(DbScope(), "Before", "a.sql"), Is.False);
            Assert.That(resumed.HasCompletedScript(DbScope(), "Before", "b.sql"), Is.True);
            Assert.Throws<ArgumentException>(() => stopped.ForgetScript(ProductScope(), "Before", "a.sql"));
        });
    }

    [Test]
    public void ForgettingAScriptThatNeverRan_WritesNoCheckpoint()
    {
        new FileCheckpointManager(_tempDir).ForgetScript(DbScope(), "Before", "a.sql");

        Assert.That(Directory.GetFiles(_tempDir), Is.Empty);
    }

    [Test]
    public void ForgettingAStepThatNeverFinished_WritesNoCheckpoint()
    {
        new FileCheckpointManager(_tempDir).ForgetStep(DbScope(), "ModifiedTables");

        Assert.That(Directory.GetFiles(_tempDir), Is.Empty);
    }

    [Test]
    public void Track_DatabaseScope_RunsActionOnFirstCall()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var ran = false;

        mgr.Track(DbScope(), "KindleForge", () => ran = true);

        Assert.That(ran, Is.True);
    }

    [Test]
    public void Track_DatabaseScope_SkipsActionOnSecondCall()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var count = 0;

        mgr.Track(DbScope(), "KindleForge", () => count++);
        mgr.Track(DbScope(), "KindleForge", () => count++);

        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public void Track_DatabaseScope_DifferentSteps_BothRun()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var count = 0;

        mgr.Track(DbScope(), "KindleForge", () => count++);
        mgr.Track(DbScope(), "ValidateBaseline", () => count++);

        Assert.That(count, Is.EqualTo(2));
    }

    [Test]
    public void Track_DatabaseScope_PersistsToDisk()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        mgr.Track(DbScope(), "KindleForge", () => { });

        var mgr2 = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        mgr2.Track(DbScope(), "KindleForge", () => ran = true);

        Assert.That(ran, Is.False);
    }

    [Test]
    public void TrackScript_DatabaseScope_RunsOnFirstCall()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var ran = false;

        TrackScript(mgr, DbScope(), "Before", "scripts/init.sql", () => ran = true);

        Assert.That(ran, Is.True);
    }

    [Test]
    public void TrackScript_DatabaseScope_SkipsOnSecondCall()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var count = 0;

        TrackScript(mgr, DbScope(), "Before", "scripts/init.sql", () => count++);
        TrackScript(mgr, DbScope(), "Before", "scripts/init.sql", () => count++);

        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public void TrackScript_DatabaseScope_DifferentSlots_BothRun()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var count = 0;

        TrackScript(mgr, DbScope(), "Before", "scripts/init.sql", () => count++);
        TrackScript(mgr, DbScope(), "After", "scripts/init.sql", () => count++);

        Assert.That(count, Is.EqualTo(2));
    }

    [Test]
    public void TrackScript_DatabaseScope_PersistsToDisk()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        TrackScript(mgr, DbScope(), "Object", "views/MyView.sql", () => { });

        var mgr2 = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        TrackScript(mgr2, DbScope(), "Object", "views/MyView.sql", () => ran = true);

        Assert.That(ran, Is.False);
    }

    [Test]
    public void DeleteCheckpoints_RemovesAllFilesForProduct()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        mgr.Track(DbScope(), "KindleForge", () => { });
        // A product checkpoint a 2.7 run left behind goes with them.
        var legacy = Path.Join(_tempDir, "TestProduct.product.checkpoint");
        File.WriteAllText(legacy, "# SchemaQuench Product Checkpoint");

        mgr.DeleteCheckpoints("TestProduct");

        var mgr2 = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var count = 0;
        mgr2.Track(DbScope(), "KindleForge", () => count++);

        Assert.That(count, Is.EqualTo(1));
        Assert.That(File.Exists(legacy), Is.False, "the 2.7 product checkpoint is removed");
    }

    // A plain run deleted every checkpoint of the product, so a failed deploy to one database lost its resume point to a
    // plain deploy of the same product to another.
    [Test]
    public void DeleteCheckpointsOfThisRun_KeepsAnotherTargetsResumePoint()
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(DbScope(database: "TenantA"), "ModifiedTables", () => { });
        var plain = new FileCheckpointManager(_tempDir, adoptExisting: false);
        plain.Track(DbScope(database: "TenantB"), "ModifiedTables", () => { });
        plain.DeleteCheckpointsOfThisRun("TestProduct");

        var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ranA = false;
        var ranB = false;
        resume.Track(DbScope(database: "TenantA"), "ModifiedTables", () => ranA = true);
        resume.Track(DbScope(database: "TenantB"), "ModifiedTables", () => ranB = true);

        Assert.Multiple(() =>
        {
            Assert.That(ranA, Is.False, "the failed target resumes");
            Assert.That(ranB, Is.True, "the plain run's own target starts fresh");
            Assert.That(resume.ResumedAny, Is.True);
        });
    }

    [Test]
    public void APlainRun_DiscardsAStaleCheckpointOfItsOwnTarget_WhenItReachesIt()
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(DbScope(), "ModifiedTables", () => { });
        var plain = new FileCheckpointManager(_tempDir, adoptExisting: false);
        Assert.That(plain.HasCompleted(DbScope(), "ModifiedTables"), Is.False);

        var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        resume.Track(DbScope(), "ModifiedTables", () => ran = true);

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.True, "a resume after the plain run does not take up the older run's steps");
            Assert.That(resume.ResumedAny, Is.False);
        });
    }

    [Test]
    public void DatabaseCheckpoint_ParseFormat_RoundTrip()
    {
        var checkpoint = new DatabaseCheckpoint
        {
            ProductName = "MyProduct",
            TemplateName = "Main",
            Server = "localhost",
            DatabaseName = "TestDB",
            StartedAt = new DateTime(2026, 4, 11, 10, 30, 0)
        };
        checkpoint.AddStep("KindleForge");
        checkpoint.AddStep("ValidateBaseline");
        checkpoint.AddCompletedScript(DatabaseScriptSlot.Setup, "setup/enable-cdc.sql");
        checkpoint.AddCompletedScript(DatabaseScriptSlot.Before, "scripts/init.sql");
        checkpoint.AddCompletedScript(DatabaseScriptSlot.Object, "views/MyView.sql");

        var formatted = FileCheckpointManager.FormatDatabaseCheckpoint(checkpoint);
        var parsed = FileCheckpointManager.ParseDatabaseCheckpoint(formatted, "MyProduct", "Main", "localhost", "TestDB");

        Assert.That(parsed.HasCompletedStep("KindleForge"), Is.True);
        Assert.That(parsed.HasCompletedStep("ValidateBaseline"), Is.True);
        Assert.That(parsed.HasCompletedScript(DatabaseScriptSlot.Setup, "setup/enable-cdc.sql"), Is.True, "D13: a resumed run skips the Setup scripts that succeeded");
        Assert.That(parsed.HasCompletedScript(DatabaseScriptSlot.Before, "scripts/init.sql"), Is.True);
        Assert.That(parsed.HasCompletedScript(DatabaseScriptSlot.Object, "views/MyView.sql"), Is.True);
        Assert.That(parsed.StartedAt, Is.EqualTo(new DateTime(2026, 4, 11, 10, 30, 0)));
    }

    // A checkpoint's start time is UTC, as the deployment summary's times are, and reads back as UTC.
    [Test]
    public void ANewCheckpoint_RecordsItsStartInUtc()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var checkpoint = new DatabaseCheckpoint { ProductName = "P", TemplateName = "Main", Server = "s", DatabaseName = "d" };

        var formatted = FileCheckpointManager.FormatDatabaseCheckpoint(checkpoint);
        var parsed = FileCheckpointManager.ParseDatabaseCheckpoint(formatted, "P", "Main", "s", "d");

        Assert.Multiple(() =>
        {
            Assert.That(formatted, Does.Match(@"# Started: \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z"));
            Assert.That(parsed.StartedAt.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(parsed.StartedAt, Is.InRange(before, DateTime.UtcNow.AddSeconds(1)));
        });
    }

    // A file system that keeps case holds both files, and each deploys its own object.
    [Test]
    public void TwoScriptsWhoseNamesDifferOnlyInCase_AreEachRun_AndEachSkippedByAResume()
    {
        const string upper = "Templates/Main/Views/Vw.sql", lower = "Templates/Main/Views/vw.sql";
        var ran = new List<string>();
        var first = new FileCheckpointManager(_tempDir);
        foreach (var path in new[] { lower, upper }) TrackScript(first, DbScope(), "Object", path, () => ran.Add(path));
        Assert.That(ran, Is.EqualTo(new[] { lower, upper }), "the first run");

        ran.Clear();
        var resumed = new FileCheckpointManager(_tempDir, adoptExisting: true);
        foreach (var path in new[] { lower, upper }) TrackScript(resumed, DbScope(), "Object", path, () => ran.Add(path));
        Assert.That(ran, Is.Empty, "a resume");
    }

    // On Windows and macOS the path's spelling is not the file's identity: a checkpoint holding the old one still counts.
    [Test]
    public void AScriptRespelledOnlyInCase_IsTheSameOneToAResume_WhereTheFolderIgnoresCase()
    {
        var folder = Path.Join(_tempDir, "Views");
        Directory.CreateDirectory(folder);
        var first = new FileCheckpointManager(_tempDir);
        first.MarkScriptCompleted(DbScope(), "Object", Path.Join(folder, "Vw.sql"));

        var resumed = new FileCheckpointManager(_tempDir, adoptExisting: true);

        Assert.That(resumed.HasCompletedScript(DbScope(), "Object", Path.Join(_tempDir, "views", "vw.sql")), Is.EqualTo(Directory.Exists(Path.Join(_tempDir, "views"))));
    }

    [Test]
    public void TrackScript_NormalizesBackslashes()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        var count = 0;

        TrackScript(mgr, DbScope(), "Before", @"scripts\init.sql", () => count++);
        TrackScript(mgr, DbScope(), "Before", "scripts/init.sql", () => count++);

        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public void Track_DatabaseScope_CorruptedCheckpointFile_ReturnsFreshCheckpoint()
    {
        var scope = DbScope();

        var mgr = new FileCheckpointManager(_tempDir);
        mgr.Track(scope, "KindleForge", () => { });

        var checkpointFile = Directory.GetFiles(_tempDir, "*.checkpoint")
            .Single(f => !f.EndsWith(".product.checkpoint"));
        File.WriteAllText(checkpointFile, "THIS IS NOT VALID CHECKPOINT CONTENT @@##!!");

        var mgr2 = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        mgr2.Track(scope, "KindleForge", () => ran = true);

        Assert.That(ran, Is.True, "Corrupted checkpoint should be silently discarded, causing the step to run again");
    }

    [Test]
    public void Complete_WhenNoExistingCheckpoints_DoesNotThrow()
    {
        var mgr = new FileCheckpointManager(_tempDir);

        Assert.DoesNotThrow(() => mgr.DeleteCheckpoints("TestProduct"));
    }

    [Test]
    public void Track_DatabaseScope_AfterComplete_RunsAgain()
    {
        var dbScope = DbScope();

        var mgr = new FileCheckpointManager(_tempDir);
        mgr.Track(dbScope, "KindleForge", () => { });
        mgr.DeleteCheckpoints("TestProduct");

        var mgr2 = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var count = 0;
        mgr2.Track(dbScope, "KindleForge", () => count++);

        Assert.That(count, Is.EqualTo(1), "the step runs again after DeleteCheckpoints cleaned up");
    }

    [Test]
    public void Constructor_CreatesDirectoryIfMissing()
    {
        var newDir = Path.Combine(_tempDir, "subdir");
        Assert.That(Directory.Exists(newDir), Is.False);

        _ = new FileCheckpointManager(newDir);

        Assert.That(Directory.Exists(newDir), Is.True);
    }

    [Test]
    public void Constructor_ThrowsOnNullDirectory()
    {
        Assert.Throws<ArgumentNullException>(() => new FileCheckpointManager(null));
    }

    [Test]
    public void DefaultConstructor_UsesTempDirectory()
    {
        var product = $"TestProduct_{Guid.NewGuid():N}";
        var folder = FileCheckpointManager.DefaultDirectory;
        var mgr = new FileCheckpointManager();
        try
        {
            mgr.Track(new TrackingScope { ProductName = product, TemplateName = "Main", Server = "s", DatabaseName = "d" }, "Step1", () => { });

            Assert.That(Directory.GetFiles(folder, $"{product}.*.checkpoint"), Has.Length.EqualTo(1));
        }
        finally
        {
            // The folder is the machine's own: a file left here is one a later --ResumeQuench of a same-named target takes up.
            foreach (var file in Directory.GetFiles(folder, $"{product}.*")) File.Delete(file);
        }
        Assert.That(Directory.GetFiles(folder, $"{product}.*"), Is.Empty);
    }

    // The integration suites set the override for their whole run, so a deploy that names no checkpoint folder writes to
    // the run's own folder and leaves nothing in the machine's for a later --ResumeQuench to take up.
    [Test]
    public void WhileTheDefaultFolderIsOverridden_TheDefaultManagerWritesThere_AndClearingItRestoresTheMachineFolder()
    {
        var product = $"TestProduct_{Guid.NewGuid():N}";
        var folder = Path.Join(Path.GetTempPath(), $"checkpoint-override-{Guid.NewGuid():N}");
        var machine = Path.Join(Path.GetTempPath(), "schemaquench-checkpoints");
        var saved = FileCheckpointManager.DefaultDirectoryOverride;
        FileCheckpointManager.DefaultDirectoryOverride = folder;
        try
        {
            new FileCheckpointManager().Track(new TrackingScope { ProductName = product, TemplateName = "Main", Server = "s", DatabaseName = "d" }, "Step1", () => { });

            Assert.Multiple(() =>
            {
                Assert.That(FileCheckpointManager.DefaultDirectory, Is.EqualTo(folder));
                Assert.That(Directory.GetFiles(folder, $"{product}.*.checkpoint"), Has.Length.EqualTo(1));
                Assert.That(Directory.Exists(machine) ? Directory.GetFiles(machine, $"{product}.*") : [], Is.Empty);
            });
        }
        finally
        {
            FileCheckpointManager.DefaultDirectoryOverride = saved;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Assert.That(FileCheckpointManager.DefaultDirectory, Is.EqualTo(saved ?? machine));
    }

    [Test]
    public void GetFromFactory_ReturnsICheckpointingInstance()
    {
        var checkpointing = FileCheckpointManager.GetFromFactory();

        Assert.That(checkpointing, Is.Not.Null);
        Assert.That(checkpointing, Is.InstanceOf<ICheckpointing>());
    }

    [Test]
    public void HasCompleted_DatabaseScope_MatchesTrack()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        Assert.That(mgr.HasCompleted(DbScope(), "KindleForge"), Is.False);

        mgr.Track(DbScope(), "KindleForge", () => { });

        Assert.That(mgr.HasCompleted(DbScope(), "KindleForge"), Is.True);
        Assert.That(mgr.HasCompleted(DbScope(), "ValidateBaseline"), Is.False);
    }

    [Test]
    public void GetDatabaseCheckpointSummary_NoCheckpoint_ReturnsEmpty()
    {
        var mgr = new FileCheckpointManager(_tempDir);

        var summary = mgr.GetDatabaseCheckpointSummary(DbScope());

        Assert.That(summary.HasAnyCompleted, Is.False);
        Assert.That(summary, Is.EqualTo(DatabaseCheckpointSummary.Empty));
    }

    [Test]
    public void GetDatabaseCheckpointSummary_WithCompletions_CountsStepsAndScripts()
    {
        var mgr = new FileCheckpointManager(_tempDir);
        mgr.Track(DbScope(), "KindleForge", () => { });
        mgr.Track(DbScope(), "ValidateBaseline", () => { });
        TrackScript(mgr, DbScope(), "Before", "init.sql", () => { });
        TrackScript(mgr, DbScope(), "Object", "views/v1.sql", () => { });
        TrackScript(mgr, DbScope(), "Object", "views/v2.sql", () => { });

        var summary = mgr.GetDatabaseCheckpointSummary(DbScope());

        Assert.That(summary.HasAnyCompleted, Is.True);
        Assert.That(summary.CompletedSteps, Is.EqualTo(2));
        Assert.That(summary.TotalCompletedScripts, Is.EqualTo(3));
    }

    [Test]
    public void GetDatabaseCheckpointSummary_ProductScope_ReturnsEmpty()
    {
        var mgr = new FileCheckpointManager(_tempDir);

        var summary = mgr.GetDatabaseCheckpointSummary(ProductScope());

        Assert.That(summary, Is.EqualTo(DatabaseCheckpointSummary.Empty));
    }

    // Two runs at once that share a product, template, server name and database share these files. A run that is
    // not resuming must not take another run's progress for its own, or it skips steps it never ran and exits 0.
    [Test]
    public void Track_DatabaseScope_WhenNotResuming_RunsAStepAnotherRunRecorded()
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(DbScope(), "ForeignKeys", () => { });

        var mgr = new FileCheckpointManager(_tempDir, adoptExisting: false);
        var ran = false;
        mgr.Track(DbScope(), "ForeignKeys", () => ran = true);

        Assert.That(ran, Is.True, "a step recorded by another run was skipped");
    }

    [Test]
    public void TrackScript_DatabaseScope_WhenNotResuming_RunsAScriptAnotherRunRecorded()
    {
        TrackScript(new FileCheckpointManager(_tempDir, adoptExisting: false), DbScope(), "After", "seed.sql", () => { });

        var mgr = new FileCheckpointManager(_tempDir, adoptExisting: false);
        var ran = false;
        TrackScript(mgr, DbScope(), "After", "seed.sql", () => ran = true);

        Assert.That(ran, Is.True, "a script recorded by another run was skipped");
    }

    [Test]
    public void CheckpointSummaries_WhenNotResuming_ReportNothingFromAnotherRun()
    {
        var other = new FileCheckpointManager(_tempDir, adoptExisting: false);
        other.Track(DbScope(), "ModifiedTables", () => { });

        var mgr = new FileCheckpointManager(_tempDir, adoptExisting: false);

        Assert.That(mgr.GetDatabaseCheckpointSummary(DbScope()), Is.EqualTo(DatabaseCheckpointSummary.Empty));
    }

    [Test]
    public void Track_WhenResuming_SkipsWhatTheEarlierRunCompleted()
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(DbScope(), "ForeignKeys", () => { });

        var mgr = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        mgr.Track(DbScope(), "ForeignKeys", () => ran = true);

        Assert.That(ran, Is.False, "a resumed run repeated a completed step");
        Assert.That(mgr.GetDatabaseCheckpointSummary(DbScope()).CompletedSteps, Is.EqualTo(1));
    }

    // #869: 2026.12.0 left the file of a run that finished, and 2.8 and earlier could leave one a --WhatIf wrote. Neither can
    // be told from a failed run's file, so a resume does not take up a file of an earlier format: it deploys that database
    // in full, which is what a run without --ResumeQuench does, and names the file it set aside.
    [TestCase("# Format: 2", "2026.12.0")]
    [TestCase(null, "2.8")]
    public void ResumingFromACheckpointOfAnEarlierFormat_DoesNotTakeItUp_AndSaysWhichFile(string formatLine, string writer)
    {
        var progress = NSubstitute.Substitute.For<log4net.ILog>();
        Schema.Utility.LogFactory.Register("ProgressLog", progress);
        try
        {
            var writerRun = new FileCheckpointManager(_tempDir, adoptExisting: false);
            writerRun.StampRunId(Guid.NewGuid());
            writerRun.Track(DbScope(), "ModifiedTables", () => { });
            var file = Directory.GetFiles(_tempDir, "*.checkpoint").Single();
            File.WriteAllLines(file, File.ReadAllLines(file).Select(l => l.StartsWith("# Format:") ? formatLine : l).Where(l => l != null));

            var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
            var ran = false;
            resume.Track(DbScope(), "ModifiedTables", () => ran = true);

            Assert.Multiple(() =>
            {
                Assert.That(ran, Is.True, $"a step recorded in a {writer} file was skipped");
                Assert.That(resume.ResumedAny, Is.False, "the run reports a resume it did not make");
                Assert.That(resume.ResumedRunId, Is.Null, "the run names the earlier run as the one it resumed");
            });
            progress.Received(1).Warn(NSubstitute.Arg.Is<object>(o => o.ToString()!.Contains(file) && o.ToString()!.Contains("not resumed")));
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    [Test]
    public void ResumingFromACurrentCheckpoint_TakesItUp_WithoutAWarning()
    {
        var progress = NSubstitute.Substitute.For<log4net.ILog>();
        Schema.Utility.LogFactory.Register("ProgressLog", progress);
        try
        {
            new FileCheckpointManager(_tempDir, adoptExisting: false).Track(DbScope(), "ModifiedTables", () => { });
            Assert.That(File.ReadAllText(Directory.GetFiles(_tempDir, "*.checkpoint").Single()), Does.Contain("# Format: 3"));

            var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
            Assert.That(resume.HasCompleted(DbScope(), "ModifiedTables"), Is.True);
            Assert.That(resume.ResumedAny, Is.True);
            progress.DidNotReceive().Warn(NSubstitute.Arg.Any<object>());
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    // Two engines on one host are two servers. A failed run against one left the file a resume against the other took up,
    // skipping its steps on a server they never ran on; and a plain run against the other deleted the first one's resume point.
    [Test]
    public void TwoServersOnOneHost_DifferingByPort_KeepSeparateCheckpoints()
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(PortScope("1433"), "ModifiedTables", () => { });

        var other = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        other.Track(PortScope("1434"), "ModifiedTables", () => ran = true);

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.True, "a step recorded for the server on 1433 was skipped on the one on 1434");
            Assert.That(other.ResumedAny, Is.False);
            Assert.That(Directory.GetFiles(_tempDir, "*.checkpoint"), Has.Length.EqualTo(2));
        });

        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(PortScope("1434"), "ModifiedTables", () => { });
        Assert.That(new FileCheckpointManager(_tempDir, adoptExisting: true).HasCompleted(PortScope("1433"), "ModifiedTables"), Is.True,
            "a plain run on 1434 removed the resume point of the server on 1433");
    }

    private static TrackingScope Named(string product = "Shop", string template = "Main", string server = "host", string database = "App", string schema = "") =>
        new() { ProductName = product, TemplateName = template, Server = server, DatabaseName = database, SchemaName = schema };

    // #985, #975: the disk may ignore case, and a dot in a name is also what separates two of them.
    private static readonly TestCaseData[] TwoScopesOneFileNameWouldHold =
    [
        new TestCaseData(Named(), Named(product: "shop")).SetArgDisplayNames("products"),
        new TestCaseData(Named(), Named(template: "main")).SetArgDisplayNames("templates"),
        new TestCaseData(Named(), Named(database: "app")).SetArgDisplayNames("databases"),
        new TestCaseData(Named(schema: "Sales"), Named(schema: "sales")).SetArgDisplayNames("schemas"),
        new TestCaseData(Named(product: "Shop.Web", template: "Main"), Named(product: "Shop", template: "Web.Main")).SetArgDisplayNames("a dot")
    ];

    [TestCaseSource(nameof(TwoScopesOneFileNameWouldHold))]
    public void TwoScopes_KeepTheirOwnProgress(TrackingScope first, TrackingScope second)
    {
        new FileCheckpointManager(_tempDir, adoptExisting: false).Track(first, "ModifiedTables", () => { });

        var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
        var ran = false;
        resume.Track(second, "ModifiedTables", () => ran = true);
        resume.DeleteCheckpointsOfThisRun(second.ProductName);

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.True, "a step recorded for the first was skipped for the second");
            Assert.That(new FileCheckpointManager(_tempDir, adoptExisting: true).HasCompleted(first, "ModifiedTables"), Is.True,
                "the second's run removed the first's progress");
        });
    }

    [Test]
    public void DeletingAProductsCheckpoints_KeepsThoseOfAProductNamedNearlyTheSame()
    {
        var manager = new FileCheckpointManager(_tempDir, adoptExisting: false);
        foreach (var product in new[] { "Shop", "shop", "Shop.Web" })
            manager.Track(Named(product: product), "ModifiedTables", () => { });

        manager.DeleteCheckpoints("Shop");

        var after = new FileCheckpointManager(_tempDir, adoptExisting: true);
        Assert.Multiple(() =>
        {
            Assert.That(after.HasCompleted(Named(product: "Shop"), "ModifiedTables"), Is.False);
            Assert.That(after.HasCompleted(Named(product: "shop"), "ModifiedTables"), Is.True);
            Assert.That(after.HasCompleted(Named(product: "Shop.Web"), "ModifiedTables"), Is.True);
        });
    }

    [Test]
    public void TheServersSpelling_ChangesOnlyTheCaseOfTheFileName()
    {
        static string For(string server) => FileCheckpointManager.DatabaseCheckpointFileName("Shop", "Main", server, "App", "");

        Assert.That(For("sql01"), Is.EqualTo(For("SQL01")).IgnoreCase.And.Not.EqualTo(For("sql02")).IgnoreCase);
    }

    // The name 2026.12.0 and earlier gave the file.
    [TestCase("Shop", true)]
    [TestCase("shop", false)]
    public void AFileAnEarlierReleaseNamed_IsSetAside_WhereItIsThisProducts(string writtenFor, bool setAside)
    {
        var progress = NSubstitute.Substitute.For<log4net.ILog>();
        Schema.Utility.LogFactory.Register("ProgressLog", progress);
        try
        {
            var file = Path.Join(_tempDir, "Shop.Main.host.App..checkpoint");
            File.WriteAllText(file, $"# SchemaQuench Database Checkpoint\n# Format: 2\n# Product: {writtenFor}\n# Template: Main\n# Server: host\n# Database: App\n\n[Completed Steps]\nModifiedTables\n");

            var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
            Assert.That(resume.HasCompleted(Named(), "ModifiedTables"), Is.False);

            Assert.That(File.Exists(file), Is.EqualTo(!setAside));
            progress.Received(setAside ? 1 : 0).Warn(NSubstitute.Arg.Is<object>(o => o.ToString()!.Contains(file) && o.ToString()!.Contains("not resumed")));
        }
        finally
        {
            Schema.Utility.LogFactory.Clear();
        }
    }

    private static TrackingScope PortScope(string port) =>
        new() { ProductName = "TestProduct", TemplateName = "Main", Server = "host", Port = port, DatabaseName = "TestDB" };

    // 1.4 run identity: a resumed run's summary names the run whose checkpoint it took up.
    [Test]
    public void AResume_ReportsTheRunIdTheCheckpointWasWrittenBy_AndTheFileThenCarriesTheResumingRunsId()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var writer = new FileCheckpointManager(_tempDir, adoptExisting: false);
        writer.StampRunId(first);
        writer.Track(DbScope(), "ModifiedTables", () => { });

        var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);
        resume.StampRunId(second);
        resume.Track(DbScope(), "ForeignKeys", () => { });

        Assert.That(resume.ResumedRunId, Is.EqualTo(first));
        Assert.That(File.ReadAllText(Directory.GetFiles(_tempDir, "*.checkpoint").Single()), Does.Contain($"# RunId: {second}"));
    }

    [Test]
    public void ACheckpointWrittenBefore29HasNoRunId_AndStillResumes_WithANullResumedRunId()
    {
        var writer = new FileCheckpointManager(_tempDir, adoptExisting: false);
        writer.StampRunId(Guid.NewGuid());
        writer.Track(DbScope(), "ModifiedTables", () => { });
        var file = Directory.GetFiles(_tempDir, "*.checkpoint").Single();
        File.WriteAllLines(file, File.ReadAllLines(file).Where(l => !l.StartsWith("# RunId:")));

        var resume = new FileCheckpointManager(_tempDir, adoptExisting: true);

        Assert.That(resume.HasCompleted(DbScope(), "ModifiedTables"), Is.True);
        Assert.That(resume.ResumedAny, Is.True);
        Assert.That(resume.ResumedRunId, Is.Null);
    }

    [Test]
    public void ARunThatIsNotResuming_HasNoResumedRunId()
    {
        var writer = new FileCheckpointManager(_tempDir, adoptExisting: false);
        writer.StampRunId(Guid.NewGuid());
        writer.Track(DbScope(), "ModifiedTables", () => { });

        var next = new FileCheckpointManager(_tempDir, adoptExisting: false);
        next.Track(DbScope(), "ModifiedTables", () => { });

        Assert.That(next.ResumedRunId, Is.Null);
    }
}
