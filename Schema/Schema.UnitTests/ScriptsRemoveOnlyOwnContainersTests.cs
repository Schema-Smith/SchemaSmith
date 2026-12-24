// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The sweeps give their containers fixed names, so a name says which leg a container is and not whose: a script that
/// removes by name ends another run's server under its tests. Each run labels what it starts and removes by that label
/// (ss_remove_own, scripts/require-images.sh). A script whose names carry the run's own stamp may remove by name.
/// </summary>
[TestFixture]
public class ScriptsRemoveOnlyOwnContainersTests
{
    private const string Helper = "require-images.sh";
    private static readonly string[] StampedNames = ["run-linux-leg.sh", "run-suite-processes.sh"];
    private static readonly Regex Removal = new(@"\bdocker\s+(container\s+)?rm\b", RegexOptions.CultureInvariant);

    // A command continued with a backslash is one line here, and a comment is none.
    private static IEnumerable<string> Commands(string file) =>
        Regex.Replace(string.Join("\n", File.ReadAllLines(file).Where(l => !l.TrimStart().StartsWith('#'))), @"\\\n\s*", " ").Split('\n');

    private static string[] Scripts() =>
        Directory.EnumerateFiles(Path.Join(RepoSources.Root, "scripts"), "*.sh", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static string[] WithOwnLabel() =>
        Scripts().Where(f => Path.GetFileName(f) != Helper && Commands(f).Any(c => c.Contains("ss_remove_own", StringComparison.Ordinal))).ToArray();

    [Test]
    public void TheCensusFindsTheSweeps() =>
        Assert.That(WithOwnLabel().Select(Path.GetFileName), Is.SupersetOf(new[]
        {
            "run-floor-sweep.sh", "run-modern-band-sweep.sh", "run-server-settings-legs.sh", "run-datadir-sweep.sh", "run-encryption-sweep.sh", "run-pgvector-leg.sh"
        }));

    [Test]
    public void NoScript_RemovesAContainerByAFixedName()
    {
        var removals = Scripts().Where(f => Path.GetFileName(f) != Helper && !StampedNames.Contains(Path.GetFileName(f)))
            .SelectMany(f => Commands(f).Where(c => Removal.IsMatch(c)).Select(c => $"{Path.GetFileName(f)}: {c.Trim()}"));
        Assert.That(removals, Is.Empty, "remove with ss_remove_own: a container of this name can be another run's");
    }

    [Test]
    public void AScriptThatMayRemoveByName_StampsItsNames()
    {
        Assert.Multiple(() =>
        {
            foreach (var name in StampedNames)
                Assert.That(File.ReadAllText(Path.Join(RepoSources.Root, "scripts", name)), Does.Match(@"(engine|name)=""?[\w-]+-(\$leg-)?\$(stamp|\$|\(date)"), name);
        });
    }

    [Test]
    public void EveryServerASweepStarts_CarriesTheRunsLabel()
    {
        var unlabelled = WithOwnLabel()
            .SelectMany(f => Commands(f).Where(c => c.Contains("docker run ", StringComparison.Ordinal) && c.Contains(" -d ", StringComparison.Ordinal)
                                                    && !c.Contains("--label \"$SS_RUN_LABEL\"", StringComparison.Ordinal))
                .Select(c => $"{Path.GetFileName(f)}: {c.Trim()}"));
        Assert.That(unlabelled, Is.Empty, "ss_remove_own would leave these running");
    }
}
