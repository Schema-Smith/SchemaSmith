// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System;

namespace Schema.Utility;

public static class LongPathSupport
{
    private static readonly bool _isLinux = Path.DirectorySeparatorChar == '/';

    public static string MakeSafeLongFilePath(string path, bool? overrideIsLinux = null)
    {
        var isLinux = overrideIsLinux ?? _isLinux;
        // if this is running on linux there is no need to do special handling and if it already has the long path prefix or there are no path characters then there is nothing to do
        if (isLinux || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(".", StringComparison.Ordinal) || !(path.Contains(@"\") || path.Contains("/") || path.Contains(":")))
            return path;

        // Windows supports both the windows and unix style path separators... normalize to windows style for simplicity.
        // Use literal chars (not Path.*DirectorySeparatorChar) so the logic stays correct when overrideIsLinux forces
        // Windows behavior on a non-Windows runtime (unit tests / Linux CI).
        path = path.Replace('/', '\\');

        // UNC path -> \\?\UNC\server\share
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return $@"\\?\UNC\{Resolve(path.Substring(2), rootSegments: 2)}";

        // The \\?\ prefix requires a FULLY-QUALIFIED path. Only a rooted drive path (e.g. C:\dir) qualifies; a
        // relative path (e.g. "Package\Product.json") must be returned unprefixed so the File/Directory APIs resolve
        // it against the current directory. Prefixing a relative path yields "\\?\Package\..." which Windows silently
        // reports as non-existent — the root cause of relative --Source / Product:Path failing on Windows.
        // Sadly the long-path handling below is still not the default for .NET, but it makes File.Copy et al. handle
        // long path names, and it is safe for short paths too:
        //     https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation?tabs=registry
        if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            return $@"\\?\{Resolve(path, rootSegments: 1)}";

        return path;
    }

    // Windows passes a \\?\ path to the file system as written: "." and ".." are not resolved, so they must be here.
    // Path.GetFullPath is not used because it follows the runtime's rules, and the Windows logic is tested on Linux too.
    private static string Resolve(string path, int rootSegments)
    {
        var segments = path.Split('\\');
        var resolved = new List<string>(segments.Take(rootSegments));
        foreach (var segment in segments.Skip(rootSegments))
        {
            if (segment is "" or ".") continue;
            if (segment == "..")
            {
                if (resolved.Count > rootSegments) resolved.RemoveAt(resolved.Count - 1);
                continue;
            }
            resolved.Add(segment);
        }
        var result = string.Join('\\', resolved);
        return resolved.Count == rootSegments || path.EndsWith('\\') ? result + '\\' : result;
    }

    public static string StripLongPathPrefix(string path)
    {
        return path.Replace(@"\\?\UNC\", @"\\").Replace(@"\\?\", "");
    }
}
