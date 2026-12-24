// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Schema.Isolators;

namespace Schema.Utility;

public static class FileSystemCase
{
    /// <summary>True where two file names in this folder that differ only in case are one file, as on Windows and macOS.</summary>
    public static bool IsIgnoredIn(string folder) =>
        !string.IsNullOrEmpty(folder) && DirectoryWrapper.GetFromFactory() is var directory
        && directory.Exists(folder.ToUpperInvariant()) && directory.Exists(folder.ToLowerInvariant());
}
