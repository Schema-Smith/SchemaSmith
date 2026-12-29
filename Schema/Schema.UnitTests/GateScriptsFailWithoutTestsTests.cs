// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// dotnet test exits 0 when its filter matches no test, and so does a run whose binaries another run is rewriting. A script
/// that records a gate reads that exit code, so its runs ask for an error instead.
/// </summary>
[TestFixture]
public class GateScriptsFailWithoutTestsTests
{
    private const string Setting = "RunConfiguration.TreatNoTestsAsError=true";

    private static string[] Commands(string file) =>
        Regex.Replace(string.Join("\n", File.ReadAllLines(file).Where(l => !l.TrimStart().StartsWith('#'))), @"\\\n\s*", " ").Split('\n');

    private static string[] RecordingScripts() =>
        Directory.GetFiles(Path.Join(RepoSources.Root, "scripts"), "*.sh")
            .Where(f => Commands(f).Any(c => Regex.IsMatch(c, @"\bgate_record\s+[^({\s]")) && Commands(f).Any(IsRun)).ToArray();

    private static bool IsRun(string command) =>
        Regex.IsMatch(command, @"\bdotnet test\b") && !command.Contains("--list-tests", StringComparison.Ordinal);

    [Test]
    public void TheCensusFindsTheScriptsThatRecordAGate() =>
        Assert.That(RecordingScripts().Select(Path.GetFileName), Is.SupersetOf(new[]
        {
            "run-gate.sh", "run-floor-sweep.sh", "run-linux-leg.sh", "run-server-settings-legs.sh", "run-sqlserver-shards.sh", "run-suite-processes.sh"
        }));

    [Test]
    public void EveryRunOfAScriptThatRecordsAGate_FailsWhenItMatchesNoTest() =>
        Assert.That(RecordingScripts().SelectMany(f => Commands(f).Where(c => IsRun(c) && !c.Contains(Setting, StringComparison.Ordinal))
            .Select(c => $"{Path.GetFileName(f)}: {c.Trim()}")), Is.Empty, $"pass {Setting} after --");
}
