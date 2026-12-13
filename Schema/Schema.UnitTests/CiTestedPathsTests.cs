// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// Whether CI runs for a change is decided by one list, .github/ci-tested-paths.txt. CI's own trigger cannot read a file,
/// so it carries a copy, and these tests hold the copies to the list. They also hold every tracked top-level path to a
/// decision: a new directory lands on neither side by default, and that is the drift that had already happened once.
/// </summary>
[TestFixture]
public class CiTestedPathsTests
{
    private static string RepoFile(params string[] parts) => Path.Join([RepoSources.Root, .. parts]);

    private static (List<string> Tested, List<string> Untested) ReadList()
    {
        var (tested, untested, _) = ReadSections();
        return (tested, untested);
    }

    private static (List<string> Tested, List<string> Untested, List<string> UnitTested) ReadSections()
    {
        var tested = new List<string>();
        var untested = new List<string>();
        var unitTested = new List<string>();
        List<string> section = null;
        foreach (var raw in File.ReadAllLines(RepoFile(".github", "ci-tested-paths.txt")))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line == "[tested]") { section = tested; continue; }
            if (line == "[untested]") { section = untested; continue; }
            if (line == "[unit-tested]") { section = unitTested; continue; }
            section?.Add(line);
        }
        return (tested, untested, unitTested);
    }

    // The `paths:` list that follows each trigger in a workflow, in order.
    private static List<List<string>> TriggerCopies(string workflow = "continuous-integration.yml")
    {
        var lines = File.ReadAllLines(RepoFile(".github", "workflows", workflow));
        var copies = new List<List<string>>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i] != "    paths:") continue;
            var copy = new List<string>();
            for (var j = i + 1; j < lines.Length && lines[j].StartsWith("      - '"); j++)
                copy.Add(lines[j].Trim()[3..^1]);
            copies.Add(copy);
        }
        return copies;
    }

    [Test]
    public void BothCiTriggers_CarryTheTestedList_AndNoIgnoreList()
    {
        var (tested, _) = ReadList();
        var copies = TriggerCopies();
        var workflow = File.ReadAllText(RepoFile(".github", "workflows", "continuous-integration.yml"));
        Assert.Multiple(() =>
        {
            Assert.That(copies, Has.Count.EqualTo(2), "a paths list on the push trigger and on the pull_request trigger");
            foreach (var copy in copies)
                Assert.That(copy, Is.EqualTo(tested), "the trigger's paths, in order, are .github/ci-tested-paths.txt's [tested] lines");
            Assert.That(workflow, Does.Not.Contain("paths-ignore"), "an ignore list is wrong by default for every new file");
        });
    }

    [Test]
    public void FilesOnlyUnitTestsRead_RunTheirTestsAlone_NotTheMatrix()
    {
        var (tested, _, unitTested) = ReadSections();
        var copies = TriggerCopies("ci-doc-contract.yml");
        var workflow = File.ReadAllText(RepoFile(".github", "workflows", "ci-doc-contract.yml"));
        Assert.Multiple(() =>
        {
            Assert.That(unitTested, Does.Contain("docs/end-user/reference/*.md"),
                "CapabilityDocumentationTests and SettingsDocumentationTests read the reference pages");
            Assert.That(unitTested.Intersect(tested), Is.Empty, "a file only unit tests read does not start the full matrix");
            Assert.That(copies, Has.Count.EqualTo(2), "a paths list on the push trigger and on the pull_request trigger");
            foreach (var copy in copies)
                Assert.That(copy, Is.EqualTo(unitTested), "the trigger's paths, in order, are .github/ci-tested-paths.txt's [unit-tested] lines");
            Assert.That(workflow, Does.Contain("--filter \"FullyQualifiedName~CapabilityDocumentationTests|FullyQualifiedName~SettingsDocumentationTests|FullyQualifiedName~BreakingChangesDataTests\""),
                "the workflow runs the tests that read those files");
        });
    }

    [Test]
    public void TheCompanionAndTheReleaseGate_ReadTheList()
    {
        var companion = File.ReadAllText(RepoFile(".github", "workflows", "ci-docs-only-companion.yml"));
        var release = File.ReadAllText(RepoFile(".github", "workflows", "release.yml"));
        var walkBack = File.ReadAllText(RepoFile("scripts", "release-gate", "trusted-shas.sh"));
        const string call = "python3 scripts/ci_path_filter.py .github/ci-tested-paths.txt";
        Assert.Multiple(() =>
        {
            Assert.That(companion, Does.Contain(call), "the companion's gate asks the list");
            Assert.That(companion, Does.Not.Contain("    paths:").And.Not.Contain("paths-ignore"),
                "and starts on every pull request, so its trigger cannot disagree with CI's");
            Assert.That(release, Does.Contain("bash scripts/release-gate/trusted-shas.sh"), "the release gate walks back with the script");
            Assert.That(walkBack, Does.Contain("FILTER=\"$HERE/../ci_path_filter.py\"").And.Contain("LIST=\"$HERE/../../.github/ci-tested-paths.txt\""),
                "which asks the list");
        });
    }

    [Test]
    public void EveryTrackedTopLevelPath_IsOnOneSide()
    {
        var (tested, untested) = ReadList();
        var testedTops = tested.Where(p => !p.StartsWith('!') && !p.StartsWith('*'))
            .Select(p => p.Split('/')[0]).ToHashSet(StringComparer.Ordinal);
        var tops = GitLsFiles().Select(f => f.Split('/')[0]).Distinct(StringComparer.Ordinal).ToList();
        Assert.That(tops, Has.Count.GreaterThan(10), "git ls-files listed the repository");
        Assert.Multiple(() =>
        {
            Assert.That(tops.Where(t => !testedTops.Contains(t) && !untested.Contains(t)), Is.Empty,
                "a tracked top-level path on neither list in .github/ci-tested-paths.txt: decide whether CI reads it");
            Assert.That(untested.Where(u => testedTops.Contains(u) && !IsOnlyPartlyTested(u, tested)), Is.Empty,
                "a path listed as untested whose files are all tested");
        });
    }

    // docs, scripts and .github are untested apart from the files CI reads, which [tested] names one by one.
    private static bool IsOnlyPartlyTested(string top, List<string> tested) =>
        !tested.Contains(top + "/**");

    [Test]
    public void TheMatcher_PassesItsSelfTest()
    {
        var (exit, output) = Python(RepoFile("scripts", "ci_path_filter.py"), "--selftest");
        Assert.That(exit, Is.EqualTo(0), output);
    }

    private static List<string> GitLsFiles()
    {
        var psi = new ProcessStartInfo("git", "ls-files")
        {
            WorkingDirectory = RepoSources.Root, RedirectStandardOutput = true, UseShellExecute = false
        };
        using var process = Process.Start(psi)!;
        var files = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()).ToList();
        process.WaitForExit();
        return files;
    }

    // Windows puts a placeholder named python3 on PATH that starts, says Python was not found and ends with an error.
    [Test]
    public void APythonThatStartsButDoesNotRun_IsPassedOverForTheNextName()
    {
        using var placeholder = new PlaceholderCommand();
        Assert.That(FirstPythonThatRuns(placeholder.Path, Interpreter), Is.EqualTo(Interpreter));
    }

    [Test]
    public void WhenNoNameRuns_TheFailureNamesEachAndSaysWhatItDid()
    {
        using var placeholder = new PlaceholderCommand();
        var failure = Assert.Throws<InvalidOperationException>(() => FirstPythonThatRuns(placeholder.Path, "ss-no-such-python"));
        Assert.That(failure.Message, Does.Contain(placeholder.Path).And.Contain("Python was not found").And.Contain("ss-no-such-python"));
    }

    private sealed class PlaceholderCommand : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("ss-python-").FullName;

        public string Path { get; }

        public PlaceholderCommand()
        {
            Path = System.IO.Path.Join(_folder, OperatingSystem.IsWindows() ? "python3.cmd" : "python3");
            File.WriteAllText(Path, OperatingSystem.IsWindows()
                ? "@echo Python was not found 1>&2\r\n@exit /b 9009\r\n"
                : "#!/bin/sh\necho Python was not found >&2\nexit 49\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => Directory.Delete(_folder, true);
    }

    private static readonly Lazy<string> FoundInterpreter = new(() => FirstPythonThatRuns("python3", "python"));
    private static string Interpreter => FoundInterpreter.Value;

    // Asked its version first, so a script's own failure is never taken for an interpreter that does not run.
    private static string FirstPythonThatRuns(params string[] names)
    {
        var tried = new List<string>();
        foreach (var name in names)
        {
            try
            {
                var (exit, output) = Run(name, "--version");
                if (exit == 0 && output.StartsWith("Python 3", StringComparison.Ordinal)) return name;
                tried.Add($"{name} (exit {exit}: {output.Trim()})");
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                tried.Add($"{name} ({e.Message})");
            }
        }
        throw new InvalidOperationException("No Python 3 runs here, and these tests need one. Tried " + string.Join(", ", tried));
    }

    internal static (int Exit, string Output) Python(params string[] args) => Run(Interpreter, args);

    private static (int Exit, string Output) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
