// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The gate map (scripts/gate-inputs.json) says which gate a test file feeds by its folder; the gate runs a test by its
/// engine category. When the two disagree, a gate can be recorded green without ever running the changed test. Each
/// integration fixture's categories, those of its base classes and set-up fixture included, must match the folder it sits in.
/// </summary>
[TestFixture]
public class GateFolderAgreementTests
{
    internal static readonly string[] Engines = ["SqlServer", "PostgreSQL", "MySQL", "MariaDb"];

    // Folders whose fixtures no engine filter selects: the full unfiltered run, or a leg of their own, owns them.
    private static readonly string[] FullRunFolders =
        ["Shared", "CrossEngine", "Support", "Validate", "FileStream", "GenuineOldBinary", "ServerSettings", "DisposableServer"];

    private static string EnginesOf(Fixture f) => string.Join("+", Engines.Where(f.Categories.Contains));

    [Test]
    public void EveryIntegrationFixture_SitsInTheFolderOfTheGateThatRunsIt()
    {
        var fixtures = IntegrationFixtures.All.Where(f => !f.Explicit).ToList();
        var offenders = fixtures.Select(Offence).Where(o => o != null).ToList();
        offenders.AddRange(fixtures.GroupBy(f => f.Class.File)
            .Select(file => (File: file.Key, Gates: file.Select(EnginesOf).Distinct().ToList()))
            .Where(file => file.Gates.Count > 1)
            .Select(file => $"{file.File}: holds fixtures for different gates ([{string.Join("], [", file.Gates)}]); split the file"));

        Assert.That(fixtures, Has.Count.GreaterThan(500), "too few integration fixtures found; the scan is broken");
        Assert.That(offenders, Is.Empty, string.Join(Environment.NewLine, offenders));
    }

    private static string Offence(Fixture f)
    {
        var (file, folder, name, engines) = (f.Class.File, f.Class.Folder, f.Class.Name, EnginesOf(f));
        if (Engines.Contains(folder))
            return engines == folder ? null
                : $"{file}: {name} is in the {folder} folder but its engine categories are [{engines}]; " +
                  $"give it [Category(\"{folder}\")] or move it to the folder of the engine it runs on";
        if (engines.Length > 0)
            return $"{file}: {name} runs on [{engines}] but sits in '{folder}', which no engine gate's map lists; " +
                   "move it to its engine's folder";
        return FullRunFolders.Contains(folder) ? null
            : $"{file}: {name} has no engine category and sits in '{folder}'; " +
              $"give it one, or move it to one of {string.Join(", ", FullRunFolders)}";
    }
}
