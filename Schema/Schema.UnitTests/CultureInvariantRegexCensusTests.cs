// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// A case-insensitive .NET regex folds case by the current culture unless it is also culture-invariant, so on a Turkish or
/// Azerbaijani host "id" and "ID" stop matching. The culture analyzers do not look inside regex options, so this census
/// does: every IgnoreCase, and every inline (?i), in the product code carries CultureInvariant on the same line.
/// </summary>
[TestFixture]
public class CultureInvariantRegexCensusTests
{
    [Test]
    public void EveryCaseInsensitiveRegex_IsCultureInvariant()
    {
        var files = RepoSources.CSharpFiles(includeTestProjects: false);
        Assert.That(files, Is.Not.Empty, "found no product sources to scan");

        var offenders = files
            .SelectMany(file => File.ReadLines(file).Select((line, i) => (file, line, number: i + 1)))
            .Where(l => (l.line.Contains("RegexOptions.IgnoreCase") || l.line.Contains("(?i"))
                        && !l.line.Contains("RegexOptions.CultureInvariant")
                        && !l.line.TrimStart().StartsWith("//"))
            .Select(l => $"{Path.GetRelativePath(RepoSources.Root, l.file)}:{l.number}: {l.line.Trim()}")
            .ToList();

        Assert.That(offenders, Is.Empty, "case-insensitive regexes without RegexOptions.CultureInvariant:\n" + string.Join("\n", offenders));
    }

    // The analyzers refuse a comparison that leaves the culture out, not one that asks for the host's.
    [Test]
    public void NoNameOrKey_IsComparedByTheHostsCulture()
    {
        var files = RepoSources.CSharpFiles(includeTestProjects: false);
        Assert.That(files, Is.Not.Empty, "found no product sources to scan");

        var offenders = files
            .SelectMany(file => File.ReadLines(file).Select((line, i) => (file, line, number: i + 1)))
            .Where(l => (l.line.Contains("StringComparer.CurrentCulture") || l.line.Contains("StringComparison.CurrentCulture"))
                        && !l.line.TrimStart().StartsWith("//"))
            .Select(l => $"{Path.GetRelativePath(RepoSources.Root, l.file)}:{l.number}: {l.line.Trim()}")
            .ToList();

        Assert.That(offenders, Is.Empty, "a Turkish host reads \"id\" and \"ID\" as two names here:\n" + string.Join("\n", offenders));
    }
}
