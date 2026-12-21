// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The scripts under scripts/ pull no image: a moving tag pulled mid-run tests something nobody chose. Every docker run
/// says --pull never, nothing runs docker pull, and a script that builds an image first checks the images its
/// Dockerfile builds from (scripts/require-images.sh).
/// </summary>
[TestFixture]
public class ScriptsPullNoImageTests
{
    private static readonly Regex DockerRun = new(@"\bdocker\s+run\b(?!\s+--pull\s+never\b)", RegexOptions.CultureInvariant);
    private static readonly Regex DockerPull = new(@"\bdocker\s+(image\s+)?pull\b", RegexOptions.CultureInvariant);
    private static readonly Regex DockerBuild = new(@"\bdocker\s+(buildx\s+)?build\b", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Extensions = new(StringComparer.Ordinal) { ".sh", ".py", ".mjs" };

    private static IEnumerable<string> Scripts() =>
        Directory.EnumerateFiles(Path.Join(RepoSources.Root, "scripts"), "*", SearchOption.AllDirectories)
            .Where(f => Extensions.Contains(Path.GetExtension(f)) || Path.GetFileName(f) == "pre-push")
            .OrderBy(f => f, StringComparer.Ordinal);

    // Code lines only: a comment may name the commands it forbids.
    private static IEnumerable<(string File, int Line, string Text)> CodeLines(string file) =>
        File.ReadAllLines(file)
            .Select((text, i) => (File: Path.GetRelativePath(RepoSources.Root, file).Replace('\\', '/'), Line: i + 1, Text: text))
            .Where(l => !l.Text.TrimStart().StartsWith('#'));

    private static List<string> Offenders(Regex pattern) =>
        Scripts().SelectMany(CodeLines).Where(l => pattern.IsMatch(l.Text)).Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();

    [Test]
    public void TheCensusFindsTheScripts()
    {
        Assert.That(Scripts().Count(f => File.ReadAllText(f).Contains("docker run --pull never", StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(9),
            "the census reads the scripts that start containers; fewer means it is looking in the wrong place");
    }

    [Test]
    public void EveryDockerRun_SaysPullNever() =>
        Assert.That(Offenders(DockerRun), Is.Empty, "a docker run without --pull never downloads an image that is not here");

    [Test]
    public void NoScript_PullsAnImage() =>
        Assert.That(Offenders(DockerPull), Is.Empty, "the scripts pull nothing: check with ss_require_images instead");

    // The floor sweep reads the ceiling's version from the local copy of each `latest`, so it first asks the registry
    // whether that copy is still the one served; a stale copy would report a moved ceiling as covered.
    [Test]
    public void TheCeilingCheck_AsksTheRegistryWhetherTheLocalLatestIsCurrent_BeforeReadingItsVersion()
    {
        var sweep = File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "run-floor-sweep.sh"));
        var start = sweep.IndexOf("assert_latest_is_covered() {", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "the floor sweep's ceiling check");
        var body = sweep[start..sweep.IndexOf("\n}", start, StringComparison.Ordinal)];
        var check = body.IndexOf("ss_latest_is_current \"$img:latest\"", StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(check, Is.GreaterThanOrEqualTo(0), body);
            Assert.That(check, Is.LessThan(body.IndexOf("docker run", StringComparison.Ordinal)), "before the version is read");
            Assert.That(File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "require-images.sh")),
                        Does.Contain("ss_latest_is_current() {").And.Contain("docker buildx imagetools inspect"), "it asks the registry's manifest");
        });
    }

    [Test]
    public void EveryDockerBuild_ChecksItsBaseImagesFirst()
    {
        var unguarded = Scripts()
            .Where(f => CodeLines(f).Any(l => DockerBuild.IsMatch(l.Text)) && !File.ReadAllText(f).Contains("ss_dockerfile_bases", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoSources.Root, f).Replace('\\', '/'))
            .ToList();
        Assert.That(unguarded, Is.Empty, "docker build pulls a missing base image: check ss_dockerfile_bases with ss_require_images first");
    }
}
