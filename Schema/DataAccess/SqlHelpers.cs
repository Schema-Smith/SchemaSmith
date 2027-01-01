// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace Schema.DataAccess;

public static class SqlHelpers
{
    public static List<string> SplitIntoBatches(string script)
    {
        var batches = new List<string>();
        var lines = (script + "\nGO") // make sure we end with a GO
            .Replace("\r\n", "\n").Replace("\r", "\n") // normalize line endings
            .Split(new[] { '\n' }, StringSplitOptions.None);
        var batch = new StringBuilder();
        var inMultiLine = false;
        var inIdentifier = false;
        var inString = false;
        var inString2 = false;
        foreach (var line in lines)
        {
            if (IsBatchTerminator(line, ref inString, ref inString2, ref inMultiLine, ref inIdentifier))
            {
                var batchStr = batch.ToString();
                if (string.IsNullOrWhiteSpace(batchStr)) continue; // Skip empty batches
                batches.Add(batchStr);
                batch.Clear();
            }
            else
            {
                batch.AppendLine(line);
            }
        }

        if (!string.IsNullOrWhiteSpace(batch.ToString()) && batch.Length > 0)
            throw new Exception("Batch Parsing Failed: " + (inString ? "Unterminated single quote string" : inString2 ? "Unterminated double quote string" : inMultiLine ? "Unterminated comment" : inIdentifier ? "Unterminated identifier" : ""));
        return batches;
    }


    private static readonly SearchValues<char> Openers = SearchValues.Create("'\"[-/");

    // Handle strings in comments and comments in strings while hunting for batch terminators. One pass, without copies: a
    // data script can have all its rows on one line.
    private static bool IsBatchTerminator(string line, ref bool inString, ref bool inString2, ref bool inMultiLine, ref bool inIdentifier)
    {
        var from = 0; // what follows the last string, name or comment that closed
        var end = line.Length;
        for (var at = 0; at < end;)
        {
            if (inString || inString2 || inMultiLine || inIdentifier)
            {
                var close = inIdentifier ? ClosingBracket(line, at) : line.IndexOf(inString ? "'" : inString2 ? "\"" : "*/", at, StringComparison.Ordinal);
                if (close < 0) return false;
                at = from = close + (inMultiLine ? 2 : 1);
                inString = inString2 = inMultiLine = inIdentifier = false;
                continue;
            }

            var next = line.AsSpan(at).IndexOfAny(Openers);
            if (next < 0) break;
            at += next;
            var twice = at + 1 < end ? line[at + 1] : '\0';
            if (line[at] == '-' && twice == '-') end = at;
            else if (line[at] == '/' && twice == '*') (inMultiLine, at) = (true, at + 2);
            else
            {
                inString = line[at] == '\'';
                inString2 = line[at] == '"';
                inIdentifier = line[at] == '[';
                at++;
            }
        }

        return !inString && !inString2 && !inMultiLine && !inIdentifier && line.AsSpan(from, end - from).Trim("\t ").Equals("GO", StringComparison.OrdinalIgnoreCase);
    }

    // The ] that ends a bracketed name; ]] inside one is a literal ]. -1 when the name goes on past the line.
    private static int ClosingBracket(string line, int from)
    {
        var at = line.IndexOf(']', from);
        while (at > -1 && at + 1 < line.Length && line[at + 1] == ']')
            at = line.IndexOf(']', at + 2);
        return at;
    }
}
