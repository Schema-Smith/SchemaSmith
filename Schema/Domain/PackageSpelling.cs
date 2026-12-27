// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Isolators;

namespace Schema.Domain;

/// <summary>
/// Names what a package holds under another spelling than the one it is looked for by. It is read all the same, but a release
/// before this one did not find it on Linux, so a deploy says so and <c>--Validate</c> warns.
/// </summary>
internal sealed class PackageSpelling(string root)
{
    public const string Code = "SS-FILE-NAME-004";

    private readonly IDirectory _directory = ProductDirectoryWrapper.GetFromFactory();
    private readonly Dictionary<string, List<string>> _names = [];

    /// <summary>The names <see cref="Template"/> and <see cref="Product"/> look for themselves, beside the script folders they declare.</summary>
    public static IEnumerable<string> ObjectFolders(Platform platform)
    {
        yield return "Tables";
        if (platform == Platform.SqlServer) yield return "Indexed Views";
        if (platform.GetBasePlatform() == Platform.MySQL) yield return "Events";
        if (platform == Platform.PostgreSQL)
        {
            yield return "Materialized Views";
            yield return "Domain Types";
            yield return "Enum Types";
        }
        if (platform != Platform.MySQL) yield return "Sequences";
    }

    /// <summary>Paths below the package's root, as the package or its layout spells them.</summary>
    public List<LoadNotice> Notices(IEnumerable<string> folders, IEnumerable<string> files)
    {
        var (folderPaths, filePaths) = (Inside(folders), Inside(files));
        var folderNames = folderPaths.Concat(filePaths.Select(FolderOf)).SelectMany(Upwards).ToHashSet(StringComparer.Ordinal);
        var fileNames = filePaths.ToHashSet(StringComparer.Ordinal);
        var notices = new List<LoadNotice>();
        foreach (var name in folderNames.Order(StringComparer.Ordinal))
            notices.AddRange(Others(name, folderNames, isFile: false).Where(f => LeafOf(f) != LeafOf(name)).Select(f => ReadAs(f, name, "folder")));
        foreach (var name in fileNames.Order(StringComparer.Ordinal))
        {
            var found = Others(name, fileNames, isFile: true);
            if (found.Count > 0 && LeafOf(found[0]) != LeafOf(name)) notices.Add(ReadAs(found[0], name, "file"));
            // Only one of them can be the file of that name.
            notices.AddRange(found.Skip(1).Select(f => new LoadNotice(Code, Path.Join(root, f), $"The file '{f}' is not read, because '{found[0]}' is there too. Delete one of them.", NotApplied: true)));
        }
        return notices.DistinctBy(n => n.Location).ToList();
    }

    private LoadNotice ReadAs(string found, string name, string kind) =>
        new(Code, Path.Join(root, found), $"The {kind} '{found}' is read as '{name}'. Rename it to match: a release before 2027.1.0 does not find it on Linux.");

    // What is there under a name, less what the package looks for by its own spelling.
    private List<string> Others(string name, HashSet<string> names, bool isFile) =>
        Found(name, isFile).Where(f => LeafOf(f) == LeafOf(name) || !names.Contains($"{FolderOf(name)}/{LeafOf(f)}".TrimStart('/'))).ToList();

    // A rooted path, and one that leaves the package, is found as it is written.
    private static List<string> Inside(IEnumerable<string> paths) =>
        paths.Where(p => !string.IsNullOrWhiteSpace(p) && !Path.IsPathRooted(p)).Select(p => p.Replace('\\', '/').Trim('/'))
            .Where(p => !p.Split('/').Contains("..")).ToList();

    private static IEnumerable<string> Upwards(string folder)
    {
        for (; folder != ""; folder = FolderOf(folder)) yield return folder;
    }

    private static string LeafOf(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string FolderOf(string path) => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : "";

    private List<string> Found(string name, bool isFile)
    {
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> found = [""];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var files = isFile && i == parts.Length - 1;
            found = found.SelectMany(f => In(f, files).Where(n => n.Equals(part, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n != part).ThenBy(n => n, StringComparer.Ordinal).Select(n => f == "" ? n : $"{f}/{n}")).ToList();
        }
        return found;
    }

    private List<string> In(string folder, bool files)
    {
        var key = $"{(files ? "f" : "d")}:{folder}";
        if (_names.TryGetValue(key, out var names)) return names;
        // A .zip package's own root is an empty path, which its listing does not take.
        var path = Path.Join(root, folder) is { Length: > 0 } p ? p : "/";
        var entries = !_directory.Exists(path) ? [] : files ? _directory.GetFiles(path, "*", SearchOption.TopDirectoryOnly) : _directory.GetDirectories(path, "*", SearchOption.TopDirectoryOnly);
        return _names[key] = (entries ?? []).Select(e => Path.GetFileName(e.TrimEnd('/'))).ToList();
    }
}
