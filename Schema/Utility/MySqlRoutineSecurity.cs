// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Text.RegularExpressions;

namespace Schema.Utility;

/// <summary>
/// MySQL and MariaDB: every routine a script creates, made to run with the caller's rights. A routine with no SQL SECURITY
/// clause runs with its definer's, so the clause is added where it is missing and DEFINER is turned to INVOKER where it is
/// written. The characteristics sit between the parameter list (and a function's RETURNS) and the body, which in every
/// kindled routine starts on a line of its own with BEGIN or RETURN.
/// </summary>
public static partial class MySqlRoutineSecurity
{
    [GeneratedRegex(@"\bCREATE\s+(?:DEFINER\s*=\s*\S+\s+)?(?:PROCEDURE|FUNCTION)\s+`?SchemaSmith_\w+`?\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoutineStart();

    [GeneratedRegex(@"\n[ \t]*(?:BEGIN|RETURN)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BodyStart();

    [GeneratedRegex(@"\bSQL\s+SECURITY\s+DEFINER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Definer();

    [GeneratedRegex(@"\bSQL\s+SECURITY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnySecurity();

    public static string Invoker(string script)
    {
        var position = 0;
        while (RoutineStart().Match(script, position) is { Success: true } start)
        {
            var close = MatchingParenthesis(script, start.Index + start.Length - 1);
            if (close < 0) break;
            var body = BodyStart().Match(script, close);
            if (!body.Success) break;
            var header = script[(close + 1)..body.Index];
            var rewritten = Definer().IsMatch(header) ? Definer().Replace(header, "SQL SECURITY INVOKER")
                : AnySecurity().IsMatch(header) ? header
                : header + "\nSQL SECURITY INVOKER";
            script = script[..(close + 1)] + rewritten + script[body.Index..];
            position = close + 1 + rewritten.Length;
        }
        return script;
    }

    private static int MatchingParenthesis(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }
}
