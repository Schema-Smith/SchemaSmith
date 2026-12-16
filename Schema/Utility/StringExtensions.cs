// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Text.RegularExpressions;
using System;
using System.IO;

namespace Schema.Utility;

public static class StringExtensions
{
    public static bool ContainsIgnoringCase(this string source, string s) => source.IndexOf(s, StringComparison.InvariantCultureIgnoreCase) >= 0;

    public static bool EndsWithIgnoringCase(this string source, string s) => source.EndsWith(s, StringComparison.InvariantCultureIgnoreCase);

    // The invariant culture is the same on every host, so this is not the host-culture hazard CA1309 guards; unlike an
    // ordinal comparison it matches a composed é to a decomposed one, which a package zipped on macOS can carry.
#pragma warning disable CA1309
    public static bool EqualsIgnoringCase(this string source, string s) => source.Equals(s, StringComparison.InvariantCultureIgnoreCase);
#pragma warning restore CA1309

    public static int IndexOfIgnoringCase(this string source, string s) => source.IndexOf(s, StringComparison.InvariantCultureIgnoreCase);

    public static int IndexOfIgnoringCase(this string source, string s, int startIndex) => source.IndexOf(s, startIndex, StringComparison.InvariantCultureIgnoreCase);

    public static bool StartsWithIgnoringCase(this string source, string s) => source.StartsWith(s, StringComparison.InvariantCultureIgnoreCase);

    public static string ReplaceIgnoringCase(this string source, string find, string replace) => Regex.Replace(source, Regex.Escape(find), replace, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Unquote(this string value)
    {
        var result = value.Trim();
        if (result.StartsWith("\"", StringComparison.Ordinal) && result.EndsWith("\"", StringComparison.Ordinal))
            return result.Trim('"');
        return value;
    }

    public static Stream ToStream(this string str)
    {
        return new MemoryStream(System.Text.Encoding.UTF8.GetBytes(str));
    }
}
