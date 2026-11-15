// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Text.RegularExpressions;

namespace SchemaQuench;

/// <summary>The message for a <c>BaselineValidationScript</c> that did not return true.</summary>
internal static partial class BaselineRefusal
{
    private const int ScriptLength = 200;

    // The script is quoted as written, tokens unresolved, so the author recognises it and no token value reaches the log.
    internal static string Message(string kind, string name, string scriptAsWritten)
    {
        var message = $"Invalid baseline for this release: {kind} {name}'s BaselineValidationScript did not return true";
        var script = Whitespace().Replace(scriptAsWritten ?? "", " ").Trim();
        if (script.Length == 0) return message;
        return $"{message}: {(script.Length <= ScriptLength ? script : script[..ScriptLength] + "…")}";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
