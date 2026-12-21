// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using log4net;
using log4net.Config;
using log4net.Repository.Hierarchy;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>
/// Each tool's own log configuration, switched to LogFormat json: every line any of its loggers writes, to its log files
/// and to the console, is a JSON object, and lines the tool prints itself go to standard error.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ToolLogFormatTests
{
    private string _logDir;

    [SetUp]
    public void SetUp() => _logDir = Path.Join(Path.GetTempPath(), $"toollogs-{Guid.NewGuid():N}");

    [TearDown]
    public void TearDown()
    {
        ConfigHelper.ApplyLogFormat(LogManager.CreateRepository($"reset-{Guid.NewGuid():N}"), null, null);
        if (Directory.Exists(_logDir)) Directory.Delete(_logDir, true);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Join(dir.FullName, "SchemaSmith.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static JObject Parse(string line) =>
        JsonConvert.DeserializeObject<JObject>(line, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;

    [TestCase("SchemaQuench")]
    [TestCase("SchemaTongs")]
    [TestCase("DataTongs")]
    [TestCase("SchemaShears")]
    public void EveryLineOfTheToolsLogs_IsJson(string tool)
    {
        var configFile = Path.Join(RepoRoot(), tool, "Log4Net.config");
        var loggers = XDocument.Load(configFile).Descendants("logger").Select(l => (string)l.Attribute("name")).ToList();
        Assert.That(loggers, Does.Contain("ProgressLog"), $"{tool}'s log configuration");

        Directory.CreateDirectory(_logDir);
        GlobalContext.Properties["LogPath"] = _logDir;
        GlobalContext.Properties["LogSuffix"] = "";
        var repository = (Hierarchy)LogManager.CreateRepository($"{tool}-{Guid.NewGuid():N}");
        XmlConfigurator.Configure(repository, new FileInfo(configFile));
        RunContext.Start(tool);
        var stdout = new StringWriter();
        var old = Console.Out;
        Console.SetOut(stdout);
        try
        {
            ConfigHelper.ApplyLogFormat(repository, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["LogFormat"] = "json" }).Build(), null);
            foreach (var name in loggers)
            {
                var log = LogManager.GetLogger(repository.Name, name);
                log.Info($"{name} info");
                log.Error($"{name} error\nsecond line", new InvalidOperationException("boom"));
            }
        }
        finally
        {
            Console.SetOut(old);
            repository.Shutdown();
        }

        var files = Directory.GetFiles(_logDir);
        Assert.That(files, Is.Not.Empty, "log files written");
        var lines = files.SelectMany(File.ReadAllLines).Concat(stdout.ToString().Split('\n'))
            .Where(l => l.Length > 0).ToList();
        Assert.That(lines, Has.Count.GreaterThanOrEqualTo(loggers.Count * 2));
        foreach (var line in lines)
        {
            var json = Parse(line);
            Assert.That((string)json["tool"], Is.EqualTo(tool), line);
            Assert.That((string)json["runId"], Is.EqualTo(RunContext.Id.ToString()), line);
        }
    }

    // #617: once standard output is redirected the console's colours are gone, so a warning read exactly like progress.
    [TestCase("SchemaQuench")]
    [TestCase("SchemaTongs")]
    [TestCase("DataTongs")]
    [TestCase("SchemaShears")]
    public void AWarningOrAnErrorLine_SaysItsLevel_OnTheConsoleAndInTheProgressLog(string tool)
    {
        var configFile = Path.Join(RepoRoot(), tool, "Log4Net.config");
        Directory.CreateDirectory(_logDir);
        GlobalContext.Properties["LogPath"] = _logDir;
        GlobalContext.Properties["LogSuffix"] = "";
        var repository = (Hierarchy)LogManager.CreateRepository($"{tool}-{Guid.NewGuid():N}");
        XmlConfigurator.Configure(repository, new FileInfo(configFile));
        var stdout = new StringWriter();
        var old = Console.Out;
        Console.SetOut(stdout);
        try
        {
            var log = LogManager.GetLogger(repository.Name, "ProgressLog");
            log.Info("[db]      Quenching x.sql");
            log.Warn("[db]      Unresolved token: {{name}}");
            log.Warn("[db]      " + LevelPrefixConverter.WithoutWarningPrefix("  WARNING: Kept dbo.T.IX as it is"));
            log.Error("the run stopped");
            log.Error(LevelPrefixConverter.ReleasedFailedLead + "Settings file not found");
        }
        finally
        {
            Console.SetOut(old);
            repository.Shutdown();
        }

        var progress = File.ReadAllLines(Path.Join(_logDir, $"{tool} - Progress.log"));
        var console = stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
        foreach (var (name, lines) in new[] { ("progress log", progress), ("console", console) })
            Assert.That(lines.Select(l => l[(l.IndexOf(" - ", StringComparison.Ordinal) + 3)..]), Is.EqualTo(new[]
            {
                "[db]      Quenching x.sql",
                "WARNING: [db]      Unresolved token: {{name}}",
                "WARNING: [db]        Kept dbo.T.IX as it is",
                "ERROR: the run stopped",
                // The exit-2 line as released: its own lead, no level prefix in front of it.
                "FAILED: Settings file not found",
            }), $"{tool}'s {name}");
    }

    // Every logger a tool configures, on every sink it writes (each log file and the console): a warning says WARNING: once,
    // an error says ERROR: once, and a line at any other level says neither.
    [TestCase("SchemaQuench")]
    [TestCase("SchemaTongs")]
    [TestCase("DataTongs")]
    [TestCase("SchemaShears")]
    public void OnEverySink_AWarningSaysWarningOnce_AnErrorSaysErrorOnce_AndProgressSaysNeither(string tool)
    {
        var configFile = Path.Join(RepoRoot(), tool, "Log4Net.config");
        var loggers = XDocument.Load(configFile).Descendants("logger").Select(l => (string)l.Attribute("name")).ToList();
        Directory.CreateDirectory(_logDir);
        GlobalContext.Properties["LogPath"] = _logDir;
        GlobalContext.Properties["LogSuffix"] = "";
        var repository = (Hierarchy)LogManager.CreateRepository($"{tool}-{Guid.NewGuid():N}");
        XmlConfigurator.Configure(repository, new FileInfo(configFile));
        var stdout = new StringWriter();
        var old = Console.Out;
        Console.SetOut(stdout);
        try
        {
            foreach (var name in loggers)
            {
                var log = LogManager.GetLogger(repository.Name, name);
                log.Info($"{name}-info-mark");
                log.Warn($"{name}-warn-mark");
                log.Error($"{name}-error-mark");
            }
        }
        finally
        {
            Console.SetOut(old);
            repository.Shutdown();
        }

        var sinks = Directory.GetFiles(_logDir).Select(f => (Sink: Path.GetFileName(f), Lines: File.ReadAllLines(f)))
            .Append((Sink: "console", Lines: stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray())).ToList();
        Assert.That(sinks.Count, Is.GreaterThan(1), "log files written");
        Assert.Multiple(() =>
        {
            foreach (var (sink, lines) in sinks)
            foreach (var line in lines.Where(l => l.Contains("-mark")))
            {
                var (warnings, errors) = (Occurrences(line, "WARNING: "), Occurrences(line, "ERROR: "));
                var expected = line.Contains("-warn-mark") ? (1, 0) : line.Contains("-error-mark") ? (0, 1) : (0, 0);
                Assert.That((warnings, errors), Is.EqualTo(expected), $"{tool}, {sink}: {line}");
            }
            foreach (var name in loggers)
                Assert.That(sinks.Any(s => s.Lines.Any(l => l.Contains($"{name}-error-mark"))), Is.True, $"{tool}: the {name} logger reached a sink");
        });
    }

    private static int Occurrences(string text, string word) => (text.Length - text.Replace(word, "").Length) / word.Length;

    // The layout already puts WARNING: or ERROR: in front of a line at that level, so a message that says it too (or says
    // FAILED or EXCEPTION) prints two severity words.
    // Anywhere in the message, and through the tools' own helpers (SafeProgressLogWarn, logError and the like). The named
    // exceptions are released markers inside a sentence, not severity prefixes: readers, scripts, the docs and the training
    // search for them, so they keep their wording.
    private static readonly string[] ReleasedMarkers =
    [
        "FAILED to quench:", "*** FAILED [Template:", "Pre-flight FAILED: ", "**CONNECTION FAILED**",
        "One or more database quenches FAILED", "Database enumeration FAILED for template", "Schema discovery FAILED for template",
        "Database existence check FAILED for", "Database provisioning FAILED for",
    ];

    [Test]
    public void NoToolLogsAWarningThatCarriesItsOwnWarningPrefix()
    {
        var doubled = SourceLines()
            .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l.Text,
                @"\b\w*(Warn|Warning|Error|Fatal)(Format)?\s*\(\s*\$?@?""[^""]*\b(WARNING|ERROR|FAILED|EXCEPTION)\b"))
            .Where(l => !ReleasedMarkers.Any(l.Text.Contains))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();

        Assert.That(doubled, Is.Empty);
    }

    // The other side: a line that calls itself a warning or an error but is logged at Info carries no level, so the console
    // colour, --ExitNonZeroOnWarning and the JSON log's level all miss it.
    [Test]
    public void NoToolLogsAWarningOrAnErrorAtInfo()
    {
        var unlevelled = SourceLines()
            .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l.Text,
                @"(\.Info(Format)?|\bSafeProgressLog|\bProgressLog|\blog|\bLog)\s*\(\s*\$?@?""\s*(\{[^}""]*\}\s*)?(WARNING|ERROR)\s*:"))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();

        Assert.That(unlevelled, Is.Empty);
    }

    private static IEnumerable<(string File, int Line, string Text)> SourceLines() =>
        new[] { "SchemaQuench", "SchemaTongs", "DataTongs", "SchemaShears", "Schema" }
            .SelectMany(tool => Directory.GetFiles(Path.Join(RepoRoot(), tool), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"Tests{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .SelectMany(f => JoinSplitCalls(File.ReadAllLines(f)).Select(l => (File: Path.GetRelativePath(RepoRoot(), f), l.Line, l.Text))));

    // A call that ends its line at the open parenthesis carries its message on the next line; read the two as one.
    private static IEnumerable<(int Line, string Text)> JoinSplitCalls(string[] lines) =>
        lines.Select((line, i) => (Line: i + 1, Text: line.TrimEnd().EndsWith('(') && i + 1 < lines.Length ? line.TrimEnd() + lines[i + 1].Trim() : line));

    [Test]
    public void ALineTheToolPrintsItself_GoesToStandardErrorUnderJson_AndToStandardOutputOtherwise()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (oldOut, oldError) = (Console.Out, Console.Error);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            ConsoleOutput.Line("plain run");
            ConfigHelper.ApplyLogFormat(LogManager.CreateRepository($"json-{Guid.NewGuid():N}"), new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["LogFormat"] = "json" }).Build(), null);
            ConsoleOutput.Line("json run");
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }

        Assert.That(stdout.ToString(), Does.Contain("plain run").And.Not.Contain("json run"));
        Assert.That(stderr.ToString(), Does.Contain("json run"));
    }
}
