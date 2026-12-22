// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// A sweep that writes HEAD's commit into its record refuses an uncommitted tree, before it runs anything: otherwise the
/// record names a commit for results measured on something else.
/// </summary>
[TestFixture]
public class SweepRecordScriptsTests
{
    private const string Stamp = "SWEEP_SHA=\"$(git rev-parse --short HEAD)\"";
    private const string Guard = "if [ -n \"$(git status --porcelain)\" ]; then";

    private static string[] Stamping() =>
        Directory.EnumerateFiles(Path.Join(RepoSources.Root, "scripts"), "*.sh", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains(Stamp, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

    [Test]
    public void TheCensusFindsTheSweeps() =>
        Assert.That(Stamping().Select(Path.GetFileName), Is.SupersetOf(new[] { "run-genuine-sweep.sh", "run-datadir-sweep.sh", "run-modern-band-sweep.sh" }));

    [Test]
    public void EverySweepThatRecordsACommit_RefusesAnUncommittedTree_BeforeItStarts()
    {
        var unguarded = Stamping().Where(f =>
        {
            // Code lines only: a comment may name a command before the guard.
            var text = string.Join("\n", File.ReadAllLines(f).Where(l => !l.TrimStart().StartsWith('#')));
            var guard = text.IndexOf(Guard, StringComparison.Ordinal);
            var guardEnd = guard < 0 ? -1 : text.IndexOf("\nfi", guard, StringComparison.Ordinal);
            return guard < 0 || guard < text.IndexOf(Stamp, StringComparison.Ordinal)
                   || !text[guard..guardEnd].Contains("exit 2", StringComparison.Ordinal)
                   || text.IndexOf("docker ", StringComparison.Ordinal) is var docker && docker >= 0 && docker < guard
                   || text.IndexOf("dotnet ", StringComparison.Ordinal) is var dotnet && dotnet >= 0 && dotnet < guard;
        }).Select(f => Path.GetRelativePath(RepoSources.Root, f)).ToList();
        Assert.That(unguarded, Is.Empty, "these record a commit without refusing an uncommitted tree first");
    }
}
