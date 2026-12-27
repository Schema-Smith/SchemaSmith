// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Reflection;
using log4net;
using NSubstitute;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

// Two runs writing their logs to one folder at once: the second could not open the log files the first held, so its own
// progress reached only the console, and its archive took the first run's logs as if they were its own.
[NonParallelizable]
public class ConcurrentRunLogTests
{
    private string _logDir;
    private IEnvironment _environment;

    [SetUp]
    public void SetUp()
    {
        _ = typeof(ProductQuench).Assembly; // the tool assembly that embeds Log4Net.config
        _logDir = Path.Join(Path.GetTempPath(), "ss-runlogs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_logDir);
        _environment = Substitute.For<IEnvironment>();
        _environment.CommandLine.Returns($"SchemaQuench.exe --LogPath:{_logDir}");
        FactoryContainer.Register(_environment);
        LogFactory.Clear();
        WarningCounter.Reset();
    }

    [TearDown]
    public void TearDown()
    {
        LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly()).ResetConfiguration();
        ConfigHelper.LogSuffix = "";
        LogBackup.SummaryFiles = [];
        FactoryContainer.Clear();
        LogFactory.Clear();
        WarningCounter.Reset();
        Directory.Delete(_logDir, true);
    }

    [Test]
    public void AnotherRunHoldsTheLogs_ThisRunWritesItsOwn_AndArchivesOnlyThose()
    {
        var firstRunsLog = Path.Join(_logDir, "SchemaQuench - Progress.log");
        File.WriteAllText(firstRunsLog, "the first run's line" + Environment.NewLine);
        using (new FileStream(firstRunsLog, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            RunAndArchive("the second run's line");

            Assert.That(ReadShared(firstRunsLog), Does.Not.Contain("the second run's line"), "the first run's log must be left to it");
        }

        var archived = Path.Join(_logDir, "SchemaQuench.0001", "SchemaQuench - Progress.log");
        Assert.That(File.Exists(archived), Is.True, "the second run's archive must hold its progress log under the usual name");
        Assert.That(ReadShared(archived), Does.Contain("the second run's line"), "the archive must hold this run's own progress");
        Assert.That(ReadShared(archived), Does.Not.Contain("the first run's line"), "the archive must not take the other run's log");
        Assert.That(Directory.GetFiles(Path.Join(_logDir, "SchemaQuench.0001"), "*.*.log"), Is.Empty,
            "the archive's names must not carry the run's suffix");
    }

    [Test]
    public void NoOtherRunHoldsTheLogs_ThisRunUsesTheUsualNames_AndLeavesARunningOnesLogsAlone()
    {
        var runningOnesLog = Path.Join(_logDir, "SchemaQuench - Progress.4242.log");
        var endedOnesLog = Path.Join(_logDir, "SchemaQuench - Errors.777.log");
        File.WriteAllText(runningOnesLog, "a run still going" + Environment.NewLine);
        File.WriteAllText(endedOnesLog, "a run that has ended" + Environment.NewLine);
        using (new FileStream(runningOnesLog, FileMode.Open, FileAccess.Write, FileShare.Read))
            RunAndArchive("this run's line");

        Assert.That(ReadShared(Path.Join(_logDir, "SchemaQuench - Progress.log")), Does.Contain("this run's line"),
            "with no other run holding them, the run writes the usual names");
        var archived = Path.Join(_logDir, "SchemaQuench.0001", "SchemaQuench - Progress.log");
        Assert.That(ReadShared(archived), Does.Contain("this run's line"));
        Assert.That(Directory.GetFiles(Path.Join(_logDir, "SchemaQuench.0001")), Has.None.Contains("4242"),
            "a run still going keeps its logs out of this run's archive");
        Assert.That(File.Exists(runningOnesLog), Is.True, "a run still going keeps its log");
        Assert.That(File.Exists(endedOnesLog), Is.False, "a log no run holds any more is removed");
    }

    // A run that writes none (a connection test) archived the summary an earlier run had left in the folder.
    [Test]
    public void TheArchiveTakesThisRunsSummary_AndNoOtherRuns()
    {
        var earlier = Path.Join(_logDir, "SchemaQuench - Summary.json");
        File.WriteAllText(earlier, "an earlier run's");

        RunAndArchive("a run without a summary");
        Assert.That(Directory.GetFiles(Path.Join(_logDir, "SchemaQuench.0001"), "*Summary*"), Is.Empty);

        var own = ProductQuench.ResolveReportPaths(null, _logDir, "SchemaQuench", ".4242").JsonPath;
        File.WriteAllText(own, "this run's");
        LogBackup.SummaryFiles = [own];
        RunAndArchive("a run beside another");

        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(own), Is.EqualTo("SchemaQuench - Summary.4242.json"));
            Assert.That(File.ReadAllText(Path.Join(_logDir, "SchemaQuench.0002", "SchemaQuench - Summary.json")), Is.EqualTo("this run's"));
            Assert.That(File.ReadAllText(earlier), Is.EqualTo("an earlier run's"), "the other run's summary is left to it");
        });
    }

    [Test]
    public void ASummaryNamedForAnEndedRun_IsRemovedAfterADay()
    {
        var (recent, old) = (Path.Join(_logDir, "SchemaQuench - Summary.11.json"), Path.Join(_logDir, "SchemaQuench - Summary.12.md"));
        File.WriteAllText(recent, "");
        File.WriteAllText(old, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));

        RunAndArchive("a later run");

        Assert.That((File.Exists(recent), File.Exists(old)), Is.EqualTo((true, false)));
    }

    private void RunAndArchive(string line)
    {
        ConfigHelper.ConfigureLog4Net();
        var repository = LogManager.GetRepository(Assembly.GetEntryAssembly() ?? Assembly.GetCallingAssembly());
        LogManager.GetLogger(repository.Name, "ProgressLog").Info(line);
        LogBackup.BackupLogsAndExit("SchemaQuench");
        _environment.Received().Exit(0);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
