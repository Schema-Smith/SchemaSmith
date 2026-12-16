// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;

namespace Schema.Utility;

/// <summary>The <c>[ALWAYS]</c> file-name marker that makes a run-once script run on every deploy.</summary>
public static class AlwaysMarker
{
    public const string Marker = "[ALWAYS]";

    public static bool RunsEveryTime(string scriptName) =>
        Path.GetFileNameWithoutExtension(scriptName).EndsWith(Marker, StringComparison.Ordinal);

    /// <summary>The name carries the marker in some form, but not the one that counts.</summary>
    public static bool IsMisplaced(string scriptName) =>
        !RunsEveryTime(scriptName) && Path.GetFileNameWithoutExtension(scriptName).Contains(Marker, StringComparison.OrdinalIgnoreCase);
}
