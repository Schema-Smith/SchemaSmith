// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Schema.Domain;

namespace Schema.UnitTests.PackageFormat;

// breaking-changes.json is the data form of the CHANGELOG's Breaking entries: what in a package shows a release's old
// form and how to rewrite it, for anything that has to recognise or upgrade an older package. It ships inside the
// Schema package. A Breaking entry with no row, or a row whose entry is gone, fails here.
[TestFixture]
public class BreakingChangesDataTests
{
    private static JArray Rows()
    {
        using var stream = typeof(Product).Assembly.GetManifestResourceStream("Schema.PackageFormat.breaking-changes.json");
        Assert.That(stream, Is.Not.Null, "breaking-changes.json is embedded in the Schema assembly");
        using var reader = new StreamReader(stream!);
        return (JArray)JObject.Parse(reader.ReadToEnd())["changes"]!;
    }

    // The bold lead of every entry under a "### Breaking" heading, without its issue references and final full stop.
    private static List<string> ChangelogBreakingLeads()
    {
        var leads = new List<string>();
        var inBreaking = false;
        foreach (var line in File.ReadAllLines(Path.Join(RepoSources.Root, "CHANGELOG.md")))
        {
            if (line.StartsWith("### ")) inBreaking = line[4..].StartsWith("Breaking");
            else if (line.StartsWith("## ")) inBreaking = false;
            else if (inBreaking && line.StartsWith("- **")) leads.Add(Lead(line));
        }
        return leads;
    }

    private static string Lead(string bullet)
    {
        var bold = bullet[4..bullet.IndexOf("**", 4, System.StringComparison.Ordinal)];
        return Regex.Replace(bold, @"\s*—\s*#\d+(,\s*#\d+)*\.?$", "").TrimEnd('.');
    }

    [Test]
    public void EveryChangelogBreakingEntry_HasARow_AndEveryRowAnEntry()
    {
        var leads = ChangelogBreakingLeads();
        var entries = Rows().Select(r => (string)r["entry"]).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(leads, Is.Not.Empty, "setup: the CHANGELOG's Breaking entries were found");
            Assert.That(leads.Except(entries), Is.Empty, "a Breaking entry with no row in Schema/PackageFormat/breaking-changes.json");
            Assert.That(entries.Except(leads), Is.Empty, "a row whose CHANGELOG entry no longer exists (or whose lead changed)");
            Assert.That(entries, Is.Unique);
        });
    }

    [Test]
    public void EveryPackageFormatRow_SaysWhereTheOldFormShows_AndHowToRewriteIt()
    {
        static bool NoList(JToken token) => token is not JArray list || list.Count == 0;
        var incomplete = Rows().Where(r => (bool)r["packageFormat"])
            .Where(r => new[] { "where", "fingerprint", "rewrite" }.Any(k => string.IsNullOrWhiteSpace((string)r[k]))
                        || NoList(r["properties"]) || NoList(r["platforms"]))
            .Select(r => (string)r["entry"]);
        Assert.That(incomplete, Is.Empty);
    }

    [Test]
    public void APlatformNamed_IsOneThePackageCanDeclare()
    {
        var named = Rows().SelectMany(r => (r["platforms"] as JArray)?.Select(p => (string)p) ?? []).Distinct();
        Assert.That(named, Is.SubsetOf(new[] { nameof(Platform.SqlServer), nameof(Platform.PostgreSQL), nameof(Platform.MySQL), nameof(Platform.MariaDb) }));
    }
}
