// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using Schema.Isolators;

namespace Schema.Utility;

public static class FileSystemCase
{
    /// <summary>True where two file names in this folder that differ only in case are one file, as on Windows and macOS.</summary>
    public static bool IsIgnoredIn(string folder)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        var path = Path.GetFullPath(folder);
        string upper = path.ToUpperInvariant(), lower = path.ToLowerInvariant();
        // A path with no letters has no second spelling to try.
        if (string.Equals(upper, lower, StringComparison.Ordinal)) return !OperatingSystem.IsLinux();
        var directory = DirectoryWrapper.GetFromFactory();
        return directory.Exists(upper) && directory.Exists(lower);
    }
}
