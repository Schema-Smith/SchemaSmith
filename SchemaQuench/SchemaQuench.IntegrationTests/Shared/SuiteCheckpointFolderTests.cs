// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Checkpointing;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The integration suites left the checkpoint files of their failed deploys in the machine's folder, where a later
/// --ResumeQuench of a same-named target takes them up. Each suite that deploys now has a folder of its own for the run.
/// </summary>
[Category("NoDatabase")]
public class SuiteCheckpointFolderTests
{
    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Join(root, ".git"))) root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        return root;
    }

    [Test]
    public void ThisSuitesDeploys_WriteToTheRunsOwnFolder_NotTheMachines()
    {
        Assert.That(FileCheckpointManager.DefaultDirectory, Does.StartWith(SuiteCheckpointFolder.Root + Path.DirectorySeparatorChar)
            .And.Contain("SchemaQuench-"));
    }

    [TestCase("SchemaQuench/SchemaQuench.IntegrationTests/BorrowedDatabaseCleanup.cs")]
    [TestCase("DataTongs/DataTongs.IntegrationTests/BorrowedDatabaseCleanup.cs")]
    [TestCase("SchemaTongs/SchemaTongs.IntegrationTests/BorrowedDatabaseCleanup.cs")]
    public void EverySuiteThatDeploys_GivesItsRunAFolder_AndRemovesIt(string path)
    {
        var text = File.ReadAllText(Path.Join(RepoRoot(), path));
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("[SetUpFixture]"));
            Assert.That(text, Does.Contain("SuiteCheckpointFolder.Begin("));
            Assert.That(text, Does.Contain("SuiteCheckpointFolder.End()"));
        });
    }

    // A test that builds the machine's path itself reads or writes the folder the suites must leave alone.
    [Test]
    public void NoIntegrationTest_NamesTheMachinesCheckpointFolder()
    {
        var root = RepoRoot();
        var naming = Directory.GetDirectories(root, "*.IntegrationTests", SearchOption.AllDirectories)
            .Where(d => !d.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !d.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(d => Directory.GetFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f) != nameof(SuiteCheckpointFolderTests) + ".cs")
            .Where(f => File.ReadAllText(f).Contains("schemaquench-checkpoints", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f))
            .ToList();
        Assert.That(naming, Is.Empty);
    }
}
