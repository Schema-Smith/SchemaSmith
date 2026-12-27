// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Utility;

namespace Schema.Isolators;

/// <summary>
/// Where the disk keeps case apart, finds what a package names whatever its case, so a package means the same there as on
/// Windows and in a .zip. Only names inside the package are matched so, never the folders above it.
/// </summary>
internal static class PackagePaths
{
    private const string ProductFile = "Product.json";

    /// <summary>The folders a path names: itself, and each one that differs from it only in case, the exact one first.</summary>
    public static IReadOnlyList<string> Folders(IDirectory directory, string path)
    {
        if (string.IsNullOrEmpty(path) || FileSystemCase.IsIgnoredIn(path) || !InPackage(directory, path, out var root, out var names))
            return directory.Exists(path) ? [path] : [];

        List<string> folders = [root];
        foreach (var name in names)
            folders = folders.SelectMany(f => Named(directory.GetDirectories(f, "*", SearchOption.TopDirectoryOnly), name, () => directory.Exists(Path.Join(f, name)), Path.Join(f, name))).ToList();
        return folders;
    }

    /// <summary>The file a path names: the exact one, or else one that differs from it only in case. Null when there is none.</summary>
    public static string File(IDirectory directory, IFile file, string path)
    {
        if (file.Exists(path)) return path;
        if (string.IsNullOrEmpty(path) || FileSystemCase.IsIgnoredIn(Path.GetDirectoryName(path)) || !InPackage(directory, path, out var root, out var names) || names.Count == 0)
            return null;
        return Folders(directory, Path.Join([root, .. names[..^1]]))
            .SelectMany(f => directory.GetFiles(f, "*", SearchOption.TopDirectoryOnly) ?? [])
            .Where(f => Path.GetFileName(f).Equals(names[^1], StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).FirstOrDefault();
    }

    private static IEnumerable<string> Named(string[] found, string name, Func<bool> exists, string exact)
    {
        var alike = (found ?? []).Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        // "..", and a folder a listing does not show.
        if (alike.All(f => Path.GetFileName(f) != name) && exists()) return [exact];
        return alike.OrderBy(f => Path.GetFileName(f) != name).ThenBy(f => f, StringComparer.Ordinal);
    }

    // The package's root is the nearest folder above that holds Product.json and a Templates folder; the names are what follows
    // it. Tables/product.json is the file of a table called product, so a folder with that file alone is the root only when
    // none above it has both.
    private static bool InPackage(IDirectory directory, string path, out string root, out List<string> names)
    {
        List<string> below = [];
        (string Root, List<string> Names)? nearest = null;
        for (root = path; !string.IsNullOrEmpty(root); root = Path.GetDirectoryName(root))
        {
            if (Holds(directory, root, out var templates))
            {
                nearest ??= (root, [.. below]);
                if (templates)
                {
                    names = below;
                    return true;
                }
            }
            below.InsertRange(0, Path.GetFileName(root).Split('\\', StringSplitOptions.RemoveEmptyEntries));
        }
        (root, names) = nearest ?? (null, []);
        return nearest != null;
    }

    // A folder above the package may not be this account's to list.
    private static bool Holds(IDirectory directory, string folder, out bool templates)
    {
        templates = false;
        try
        {
            if (!directory.Exists(folder) || (directory.GetFiles(folder, ProductFile, SearchOption.TopDirectoryOnly) ?? []).Length == 0) return false;
            templates = (directory.GetDirectories(folder, "*", SearchOption.TopDirectoryOnly) ?? []).Any(d => Path.GetFileName(d).Equals("Templates", StringComparison.OrdinalIgnoreCase));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
