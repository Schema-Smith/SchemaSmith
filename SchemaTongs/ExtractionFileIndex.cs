// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        var folders = string.Join(", ", paths.Select(Path.GetDirectoryName));
        _log.Warn($"Found {fileName} in multiple subfolders: {folders} — writing to base folder");
        return null;
    }

    public void MarkWritten(string filePath)
    {
        _writtenFiles.Add(filePath);
    }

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
        RetainedAttempted = notWritten.Where(path => _attempted.Contains(Path.GetFileNameWithoutExtension(path))).ToList();
        return notWritten.Except(RetainedAttempted).ToList();
    }
}
