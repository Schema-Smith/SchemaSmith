// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Isolators;

namespace Schema.Domain;

/// <summary>
/// Finds the folders of a template whose scripts and declarations nothing reads, such as <c>Event/</c> for <c>Events/</c>.
/// The deploy took what they declare for removed, without a word. Only a folder that holds .sql or .json files counts, and
/// one with a file the package names (a data delivery's content, a file token) is read.
/// </summary>
internal sealed class UnreadFolders(Platform platform, string templateRoot, string shownAs)
{
    public const string Code = "SS-FILE-NAME-005";

    // What SchemaTongs writes for a person to read, and what people keep beside a package for the same purpose.
    private static readonly HashSet<string> NotPackageContent = new(StringComparer.OrdinalIgnoreCase) { "Logs", "Docs", "Doc", "Documentation" };

    private readonly IDirectory _directory = ProductDirectoryWrapper.GetFromFactory();

    /// <param name="scriptFolders">The template's script folders, as it reads them.</param>
    /// <param name="files">The files the package names, relative to the template; one may hold a token.</param>
    public List<LoadNotice> Notices(IEnumerable<string> scriptFolders, IEnumerable<string> files)
    {
        var declared = scriptFolders.Select(Normal).ToList();
        // A script folder that is the template folder itself reads everything below it.
        if (declared.Contains("") || !_directory.Exists(templateRoot)) return [];
        // The engine's own folders are left alone also where the template does not declare them: leaving one out is a choice.
        var known = declared.Concat(PackageSpelling.ObjectFolders(platform)).Concat(Template.GetDefaultTemplateFolders(platform).Select(f => f.FolderPath))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var named = files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => AnyToken(Normal(f))).ToList();
        return In("", known, named).ToList();
    }

    private IEnumerable<LoadNotice> In(string parent, List<string> known, List<Regex> named)
    {
        foreach (var folder in (_directory.GetDirectories(Path.Join(templateRoot, parent), "*", SearchOption.TopDirectoryOnly) ?? [])
                     .Select(d => Path.GetFileName(d.TrimEnd('/', '\\'))).Order(StringComparer.Ordinal))
        {
            var path = parent == "" ? folder : $"{parent}/{folder}";
            if (folder.StartsWith('.') || folder.StartsWith('_') || NotPackageContent.Contains(folder) || known.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            // MigrationScripts/ holds the script folder MigrationScripts/Before: what lies beside that one is looked at by itself.
            if (known.Any(k => k.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var notice in In(path, known, named)) yield return notice;
                continue;
            }
            var all = (_directory.GetFiles(Path.Join(templateRoot, path), "*", SearchOption.AllDirectories) ?? [])
                .Select(f => Normal(Path.GetRelativePath(templateRoot, f))).ToList();
            var content = all.Count(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            if (content == 0 || all.Any(f => named.Any(n => n.IsMatch(f)))) continue;
            var meant = Meant(folder, Beside(parent, known));
            yield return new LoadNotice(Code, Path.Join(templateRoot, path),
                $"Nothing reads the folder '{shownAs}/{path}', so the {content} .sql and .json file(s) in it are not deployed, and what they define counts as missing from the package. "
                + (meant == null ? "Declare it in the template's ScriptFolders" : $"Did you mean '{meant}'? Rename it, declare it in the template's ScriptFolders")
                + ", move it out of the template, or start its name with '_' if it is meant to be left out.", NotApplied: true);
        }
    }

    // The names a folder in this place could have had.
    private static IEnumerable<string> Beside(string parent, List<string> known) =>
        known.Where(k => parent == "" || k.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase))
            .Select(k => k[(parent == "" ? 0 : parent.Length + 1)..].Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase);

    // Two slips at most, and fewer than half the letters: Event is Events, and Jobs is not Rules.
    internal static string Meant(string folder, IEnumerable<string> names)
    {
        var written = Letters(folder);
        var closest = names.Select(n => (Name: n, Slips: Slips(written, Letters(n)))).OrderBy(n => n.Slips).ThenBy(n => n.Name, StringComparer.Ordinal).FirstOrDefault();
        return closest.Name != null && closest.Slips <= 2 && closest.Slips * 2 < written.Length ? closest.Name : null;
    }

    private static string Letters(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // The edit distance: letters added, left out or changed.
    private static int Slips(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var change = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(change, Math.Min(row[j], row[j - 1]) + 1);
            }
        }
        return row[b.Length];
    }

    private static string Normal(string path) =>
        string.Join('/', (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."));

    // The value of a token in a path is known only at the target, so it stands for any text.
    private static Regex AnyToken(string path) =>
        new("^" + string.Join(".*", Regex.Split(path, @"\{\{.*?\}\}", RegexOptions.CultureInvariant).Select(Regex.Escape)) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
