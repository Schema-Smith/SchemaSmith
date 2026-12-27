// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SchemaQuench;

/// <summary>
/// A trigger or rule on a table, or a publication, that a PostgreSQL script creates or, for a publication, alters. A script
/// may hold several, and inside a DO block.
/// </summary>
internal sealed record PostgreSqlAttachment(string Kind, string Schema, string Table, string Name)
{
    private const string Token = @"(?:""(?:[^""]|"""")+""|[\w$]+)";

    private const string TableName = $@"(?:(?<schema>{Token})\s*\.\s*)?(?<table>{Token})";

    private static readonly Regex OnTable = new(
        $@"(?<!\w)CREATE\s+(?:OR\s+REPLACE\s+)?(?:(?:CONSTRAINT\s+)?(?<kind>TRIGGER)\s+(?<name>{Token})\s[^;]*?\bON\s+{TableName}|(?<kind>RULE)\s+(?<name>{Token})\s+AS\s+ON\s+\w+\s+TO\s+{TableName})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Publication = new(
        $@"(?<!\w)(?:CREATE|ALTER)\s+PUBLICATION\s+(?<name>{Token})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static IEnumerable<PostgreSqlAttachment> In(IEnumerable<string> batches)
    {
        foreach (var text in batches.Select(b => b ?? ""))
        {
            foreach (Match match in OnTable.Matches(text))
                yield return new PostgreSqlAttachment(match.Groups["kind"].Value.ToLowerInvariant(), match.Groups["schema"].Success ? Bare(match.Groups["schema"].Value) : "public",
                    Bare(match.Groups["table"].Value), Bare(match.Groups["name"].Value));
            foreach (Match match in Publication.Matches(text))
                yield return new PostgreSqlAttachment("publication", "", "", Bare(match.Groups["name"].Value));
        }
    }

    // As the change audit names it: schema.table.name, or for a publication its name and the table that left it.
    internal bool IsNamed(string kind, string auditName) =>
        kind == Kind && (Kind == "publication" ? auditName.StartsWith(Name + " ", StringComparison.Ordinal) : auditName == $"{Schema}.{Table}.{Name}");

    private static string Bare(string token) => token.StartsWith('"') ? token[1..^1].Replace("\"\"", "\"") : token.ToLowerInvariant();
}
