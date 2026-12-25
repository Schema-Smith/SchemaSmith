// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using NSubstitute;
using NUnit.Framework;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

/// <summary>
/// Whether two file names that differ only in case are one file, which decides whether two objects can each keep a file
/// (#908) and whether a respelled script is the one a checkpoint holds.
/// </summary>
[TestFixture]
public class FileSystemCaseTests
{
    private string _folder;

    [SetUp]
    public void SetUp()
    {
        FactoryContainer.Clear();
        _folder = Path.Join(Path.GetTempPath(), $"FileSystemCase_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        Directory.Delete(_folder, true);
    }

    [Test]
    public void TheAnswer_IsWhatTheDiskDoesWithTwoSpellings()
    {
        File.WriteAllText(Path.Join(_folder, "Vw.sql"), "");

        Assert.That(FileSystemCase.IsIgnoredIn(_folder), Is.EqualTo(File.Exists(Path.Join(_folder, "vw.sql"))));
    }

    // Each kind of disk on every host: which one a test machine has is chance.
    [TestCase(true)]
    [TestCase(false)]
    public void AFolder_IsJudgedByWhetherItsOtherSpellingsAreThere(bool ignoresCase)
    {
        UseADisk(ignoresCase);

        Assert.That(FileSystemCase.IsIgnoredIn(_folder), Is.EqualTo(ignoresCase));
    }

    // "." is what an unset path setting becomes, and it has no letters: judged as typed, every disk ignored case.
    [TestCase(true)]
    [TestCase(false)]
    public void ARelativeFolder_IsJudgedByTheFolderItStandsFor(bool ignoresCase)
    {
        UseADisk(ignoresCase);

        Assert.That(FileSystemCase.IsIgnoredIn("."), Is.EqualTo(ignoresCase));
    }

    [Test]
    public void AFolderWithNoLettersInItsPath_IsJudgedByTheSystem()
    {
        var folder = OperatingSystem.IsWindows() ? @"\\10.0.0.5\1" : "/123";
        UseADisk(ignoresCase: false, folder);

        Assert.That(FileSystemCase.IsIgnoredIn(folder), Is.EqualTo(!OperatingSystem.IsLinux()));
    }

    [TestCase(null)]
    [TestCase("")]
    public void NoFolder_KeepsCase(string folder) => Assert.That(FileSystemCase.IsIgnoredIn(folder), Is.False);

    // A disk that holds the test's folder and the one the run started in, each under its own spelling.
    private void UseADisk(bool ignoresCase, params string[] more)
    {
        var folders = new HashSet<string>([_folder, ".", Path.GetFullPath("."), .. more], ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var disk = Substitute.For<IDirectory>();
        disk.Exists(Arg.Any<string>()).Returns(call => folders.Contains(call.Arg<string>()));
        FactoryContainer.Register<IDirectory>(disk);
    }
}
