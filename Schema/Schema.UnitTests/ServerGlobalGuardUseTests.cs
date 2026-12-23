// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The integration suite runs as several processes per engine, so a test that sets a MySQL or MariaDB global needs
/// ServerGlobalGuard: [NonParallelizable] does not reach another process. The fixtures for throwaway servers are exempt;
/// each has its server to itself.
/// </summary>
[TestFixture]
public class ServerGlobalGuardUseTests
{
    private static readonly Regex SetGlobal = new(@"""\s*SET\s+(?:GLOBAL\s+|PERSIST\s+|@@GLOBAL\.|@@PERSIST\.)(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Guarded = new(@"ServerGlobalGuard\.(Exclusive|Variable|Set)\([^;]*?""(\w+)""", RegexOptions.CultureInvariant);

    private static readonly Regex SetByTheGuard = new(@"ServerGlobalGuard\.Set\([^;]*?""(\w+)""", RegexOptions.CultureInvariant);

    private sealed record Setter(string File, string Variable, string Text);

    internal static bool IsUnguarded(string variable, string text) =>
        !Guarded.Matches(text).Any(m => m.Groups[2].Value.Equals(variable, StringComparison.OrdinalIgnoreCase));

    internal static bool LacksItsCategory(string text) =>
        text.Contains("ServerGlobalGuard.Exclusive(", StringComparison.Ordinal) && !text.Contains("[Category(\"ServerGlobal\")]", StringComparison.Ordinal);

    private static IReadOnlyList<Setter> Setters() =>
        RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (Path: path, File: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/')))
            .Where(f => f.File.Contains(".IntegrationTests/", StringComparison.Ordinal)
                        && !f.File.Contains("/ServerSettings/", StringComparison.Ordinal) && !f.File.Contains("/DisposableServer/", StringComparison.Ordinal))
            .Select(f => (f.File, Text: File.ReadAllText(f.Path)))
            .SelectMany(f => SetGlobal.Matches(f.Text).Concat(SetByTheGuard.Matches(f.Text)).Select(m => new Setter(f.File, m.Groups[1].Value, f.Text)))
            .DistinctBy(s => (s.File, s.Variable))
            .ToList();

    [Test]
    public void TheCensusFindsTheSetters() =>
        Assert.That(Setters().Select(s => s.Variable).Distinct().Count(), Is.GreaterThanOrEqualTo(6),
            "the census reads the fixtures that set a global; fewer means it is looking in the wrong place");

    [Test]
    public void EveryTestThatSetsAGlobal_TakesTheGuardForIt() =>
        Assert.That(Setters().Where(s => IsUnguarded(s.Variable, s.Text)).Select(s => $"{s.File}: {s.Variable}"), Is.Empty,
            "take ServerGlobalGuard.Exclusive when the value breaks other tests, ServerGlobalGuard.Variable when only another setter can");

    [Test]
    public void AFixtureThatMustBeAlone_CarriesTheCategoryTheRunnerReads() =>
        Assert.That(Setters().Where(s => LacksItsCategory(s.Text)).Select(s => s.File).Distinct(), Is.Empty,
            "without [Category(\"ServerGlobal\")] the runner starts it beside the processes it waits for");

    // The runner compares these globals around each engine's processes: a killed setter leaves its value behind.
    [Test]
    public void TheRunnerReadsBackEveryGlobalATestSets()
    {
        var planner = File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "suite_processes.py"));
        var listed = planner[planner.IndexOf("SERVER_GLOBALS = (", StringComparison.Ordinal)..];
        listed = listed[..listed.IndexOf(')', StringComparison.Ordinal)];
        Assert.That(Setters().Select(s => s.Variable).Distinct().Where(v => !listed.Contains($"\"{v}\"", StringComparison.Ordinal)), Is.Empty,
            "add it to SERVER_GLOBALS in scripts/suite_processes.py");
    }

    [Test]
    public void TheChecks_CatchAMissingGuardAndAMissingCategory()
    {
        const string guarded = "ServerGlobalGuard.Exclusive(Platform.MySQL, cs, \"some_global\");";
        Assert.Multiple(() =>
        {
            Assert.That(IsUnguarded("some_global", "Exec(\"SET GLOBAL some_global = 1\");"), Is.True);
            Assert.That(IsUnguarded("other_global", guarded), Is.True, "a guard for one variable covers no other");
            Assert.That(IsUnguarded("some_global", guarded), Is.False);
            Assert.That(LacksItsCategory(guarded), Is.True);
            Assert.That(LacksItsCategory("[Category(\"ServerGlobal\")]" + guarded), Is.False);
        });
    }
}
