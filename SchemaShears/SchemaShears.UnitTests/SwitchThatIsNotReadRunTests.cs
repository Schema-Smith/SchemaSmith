// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace SchemaShears.UnitTests;

/// <summary>
/// The built tool, started as a user starts it, on switches it does not read. Compiled into each tool's unit test project
/// (linked there), and run against the tool that project tests.
/// </summary>
public class SwitchThatIsNotReadRunTests
{
    private const string Secret = "Zq7NotARealOne";
    // SchemaShears' --Source is a folder, not a section.
    private static string[] TypedPasswords() =>
        new[] { "Target", "Target:ConnectionProperties", Tool == "SchemaShears" ? "Nope" : "Source" }.Select(s => $"--{s}:Password:{Secret}").ToArray();

    private static readonly string Tool = typeof(SwitchThatIsNotReadRunTests).Assembly.GetName().Name!.Split('.')[0];

    // A password typed with a ':' before it was printed as typed, on the console and in the log files.
    [TestCaseSource(nameof(TypedPasswords))]
    public void APasswordTypedAfterAColon_IsShownNowhere(string typed)
    {
        var (exitCode, output, logs) = Run(typed);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(output, Does.Contain("Password:***"), "the switch is still echoed");
            Assert.That(logs, Does.Contain("Password:***"), "and logged");
            Assert.That(output + logs, Does.Not.Contain(Secret));
        });
    }

    [Test]
    public void AValueForAWholeSection_StopsTheRun()
    {
        var (exitCode, output, _) = Run("--LogHygiene:LogTokens:false");
        Assert.That(exitCode, Is.EqualTo(2));
        Assert.That(output, Does.Contain($"which {Tool} does not read. Nothing was run. Name the setting and put '=' before its value: --LogHygiene:LogTokens=<value>"));
    }

    [Test]
    public void ASwitchNothingReads_IsWarnedAbout() =>
        Assert.That(Run("--Nope=1").Output, Does.Contain($"Configuration key 'Nope' is not read by {Tool} and will have no effect."));

    private static (int ExitCode, string Output, string Logs) Run(string typed)
    {
        var folder = Path.Join(Path.GetTempPath(), $"switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            foreach (var argument in new[] { Path.Join(AppContext.BaseDirectory, $"{Tool}.dll"), typed, $"--LogPath:{folder}" }) start.ArgumentList.Add(argument);
            // A session's own settings must not reach the tool.
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("SmithySettings_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);
            // Nor the developer's user secrets, which a Debug build reads from the first of these that is set: a switch that only warns lets the run go on.
            foreach (var home in new[] { "APPDATA", "HOME", "DOTNET_USER_SECRETS_FALLBACK_DIR" }) start.Environment[home] = folder;
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd() + errors.Result;
            Assert.That(process.WaitForExit(60_000), Is.True, "the tool exits");
            return (process.ExitCode, output, string.Join("\n", Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText)));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
