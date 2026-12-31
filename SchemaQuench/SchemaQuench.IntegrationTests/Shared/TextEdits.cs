// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
using System.Text.RegularExpressions;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>A test's edit of a script or a file. An edit that finds nothing leaves the test running on the unchanged text, so it fails here.</summary>
internal static class TextEdits
{
    public static string Edited(this string text, string old, string replacement)
    {
        Assert.That(text, Does.Contain(old), "setup: the text to edit holds what the test replaces");
        return text.Replace(old, replacement);
    }

    public static string EditedByPattern(this string text, string pattern, string replacement, int count = -1)
    {
        Assert.That(text, Does.Match(pattern), "setup: the text to edit holds what the test replaces");
        return new Regex(pattern).Replace(text, replacement, count);
    }
}
