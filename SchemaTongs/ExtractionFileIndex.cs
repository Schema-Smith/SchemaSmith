// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using log4net;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs;

public class ExtractionFileIndex
{
    private readonly ILog _log = LogFactory.GetLogger("ProgressLog");
    private readonly Dictionary<string, List<string>> _fileIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _writtenFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _excludedFromOrphans = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);

    public void BuildIndex(string baseFolderPath)
    {
        var directory = DirectoryWrapper.GetFromFactory();
        if (!directory.Exists(baseFolderPath)) return;

        var allFiles = directory.GetFiles(baseFolderPath, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".sqlerror", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

        foreach (var filePath in allFiles)
        {
            var fileName = Path.GetFileName(filePath);
            if (!_fileIndex.TryGetValue(fileName, out var paths))
            {
                paths = [];
                _fileIndex[fileName] = paths;
            }
            paths.Add(filePath);
        }
    }

    public string FindExistingPath(string fileName)
    {
        if (!_fileIndex.TryGetValue(fileName, out var paths))
        {
            if (fileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                var errorVariant = Path.ChangeExtension(fileName, ".sqlerror");
                if (_fileIndex.TryGetValue(errorVariant, out var errorPaths) && errorPaths.Count == 1)
                    return errorPaths[0];
            }
            return null;
        }

        if (paths.Count == 1) return paths[0];

        // Where the file system tells case apart, a file of another spelling is another object's.
        var sameSpelling = paths.Where(p => Path.GetFileName(p) == fileName).ToList();
        if (sameSpelling.Count == 1) return sameSpelling[0];

        var folders = string.Join(", ", paths.Select(Path.GetDirectoryName));
        _log.Warn($"Found {fileName} in multiple subfolders: {folders} — writing to base folder");
        return null;
    }

    /// <summary>The name~2.sql an earlier extraction gave this spelling, where the plain name's file is another spelling's.</summary>
    public string SuffixedNameFor(string fileName)
    {
        if (!Spellings(fileName, out var plain) || plain.Contains(fileName)) return null;
        for (var n = 2; Spellings(Suffixed(fileName, n), out var suffixed); n++)
            if (suffixed.Contains(Suffixed(fileName, n))) return Suffixed(fileName, n);
        return null;

        bool Spellings(string name, out List<string> spellings)
        {
            spellings = _fileIndex.GetValueOrDefault(name)?.Select(Path.GetFileName).ToList();
            return spellings != null;
        }
    }

    private static string WithoutNumber(string path) => Regex.Replace(Path.GetFileNameWithoutExtension(path), "~[0-9]+$", "", RegexOptions.CultureInvariant);

    public static string Suffixed(string fileName, int n) => $"{Path.GetFileNameWithoutExtension(fileName)}~{n}{Path.GetExtension(fileName)}";

    /// <summary>
    /// The file named as its object is, for one numbered because another object's name differs from its own only in case. A
    /// name that ends in ~2 itself has no such neighbour, and comes back as it is.
    /// </summary>
    public string NamedAsItsObject(string filePath)
    {
        var plain = WithoutNumber(filePath) + Path.GetExtension(filePath);
        return plain != Path.GetFileName(filePath) && _fileIndex.TryGetValue(plain, out var neighbours) && neighbours.All(p => Path.GetFileName(p) != plain)
            ? Path.Join(Path.GetDirectoryName(filePath), plain)
            : filePath;
    }

    public void MarkWritten(string filePath)
    {
        _writtenFiles.Add(filePath);
    }

    /// <summary>Whether the run found an object for this folder: one it wrote, tried to write, or left out by name.</summary>
    public bool FoundAnObject => _writtenFiles.Count > 0 || _attempted.Count > 0 || _excludedFromOrphans.Count > 0;

    public bool WasWritten(string filePath) => _writtenFiles.Contains(filePath);

    public void ExcludeFromOrphans(string fileName)
    {
        _excludedFromOrphans.Add(fileName);
    }

    // An object this run set out to extract is in the database whatever became of its extraction (refused, failed, or
    // its file could not be written). Its file is not an orphan: only an object the run never found was removed.
    public void RetainAttempted(string fileStem)
    {
        if (!string.IsNullOrEmpty(fileStem)) _attempted.Add(fileStem);
    }

    /// <summary>Files of objects this run attempted but did not write, kept out of the orphans by the last <see cref="GetOrphans"/>.</summary>
    public List<string> RetainedAttempted { get; private set; } = [];

    public List<string> GetOrphans()
    {
        var notWritten = _fileIndex.Values
            .SelectMany(paths => paths)
            .Where(path => !_writtenFiles.Contains(path)
                        && !_excludedFromOrphans.Contains(Path.GetFileName(path)))
            .ToList();
        RetainedAttempted = notWritten.Where(path => _attempted.Contains(Path.GetFileNameWithoutExtension(path)) || _attempted.Contains(WithoutNumber(path))).ToList();
        return notWritten.Except(RetainedAttempted).ToList();
    }
}
