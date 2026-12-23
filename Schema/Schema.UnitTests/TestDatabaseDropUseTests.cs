// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// A SQL Server DROP DATABASE can lose a deadlock to another session's Change Data Capture work, or wait on it past its
/// time limit, and a raw one then leaks the database and fails the fixture. TestDatabaseDrop retries it.
/// </summary>
[TestFixture]
public class TestDatabaseDropUseTests
{
    // The brackets, SINGLE_USER and DB_ID are SQL Server's own; in a SqlServer folder any form is.
    private static readonly Regex SqlServerDrop = new(@"\bDROP\s+DATABASE\s+(?:IF\s+EXISTS\s+)?\[|\b(?:SINGLE_USER|DB_ID)\b.*\bDROP\s+DATABASE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnyDrop = new(@"""[^""]*\bDROP\s+DATABASE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static IEnumerable<string> RawDropsIn(string file, string text) =>
        text.Split('\n').Select(line => line.Trim())
            .Where(line => !line.StartsWith("//", StringComparison.Ordinal))
            .Where(line => SqlServerDrop.IsMatch(line) || (file.Contains("/SqlServer/", StringComparison.Ordinal) && AnyDrop.IsMatch(line)));

    private static IReadOnlyList<(string File, string Text)> Tests() =>
        RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (File: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/'), Path: path))
            .Where(f => f.File.Contains(".IntegrationTests/", StringComparison.Ordinal))
            .Select(f => (f.File, File.ReadAllText(f.Path))).ToList();

    [Test]
    public void EverySqlServerTestDatabase_IsDroppedByTheHelper()
    {
        var raw = Tests().SelectMany(f => RawDropsIn(f.File, f.Text).Select(line => (f.File, Line: line))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(raw.Count(r => r.File.EndsWith("/TestDatabaseDrop.cs", StringComparison.Ordinal)), Is.GreaterThan(0), "the search finds the helper's own drop; none means it finds nothing");
            Assert.That(raw.Where(r => !Path.GetFileName(r.File).StartsWith("TestDatabaseDrop", StringComparison.Ordinal)).Select(r => $"{r.File}: {r.Line}"), Is.Empty,
                "drop it with TestDatabaseDrop.Drop, which retries a deadlock and opens a closed connection");
        });
    }

    [TestCase("a/Shared/X.cs", "Run($\"DROP DATABASE [{db}]\");", true)]
    [TestCase("a/Shared/X.cs", "Run($\"DROP DATABASE IF EXISTS [{db}]\");", true)]
    [TestCase("a/Shared/X.cs", "Run($\"IF DB_ID('{db}') IS NOT NULL DROP DATABASE {Q(db)}\");", true)]
    [TestCase("a/SqlServer/X.cs", "Run($\"DROP DATABASE {db}\");", true)]
    [TestCase("a/Shared/X.cs", "Run($\"DROP DATABASE IF EXISTS `{db}`\");", false)]
    [TestCase("a/PostgreSQL/X.cs", "Run($\"DROP DATABASE {db}\");", false)]
    [TestCase("a/SqlServer/X.cs", "// DROP DATABASE [x] by hand", false)]
    public void TheSearch_KnowsASqlServerDrop(string file, string line, bool raw) =>
        Assert.That(RawDropsIn(file, line).Any(), Is.EqualTo(raw));
}
