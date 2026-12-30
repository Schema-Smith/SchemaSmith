// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// A trigger that a script creates on a table, or on PostgreSQL a rule. A table rebuild drops both with the old table, so the
/// deploy has to know which of them a script creates again afterwards. Schema is the table's; null on the MySQL family.
/// </summary>
internal sealed record TableTrigger(string Kind, string Schema, string Table, string Name)
{
    private const string SqlServerToken = @"(?:\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\w$#@]+)";
    private const string MySqlToken = @"(?:`(?:[^`]|``)+`|""(?:[^""]|"""")+""|[\w$]+)";

    // Inside a string too: a script may create its trigger through EXEC.
    private static readonly Regex SqlServerCreate = Create(SqlServerToken, @"(?:OR\s+ALTER\s+)?", "");
    private static readonly Regex MySqlCreate = Create(MySqlToken, @"(?:OR\s+REPLACE\s+)?(?:DEFINER\s*=\s*(?:(?!TRIGGER\b)\S+\s+)+)?", @"(?:IF\s+NOT\s+EXISTS\s+)?");

    private static readonly Regex Rule = new(@"(?<!\w)CREATE\s+(?:OR\s+REPLACE\s+)?RULE\s[^;]*(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Harmless = new(@"(?<!\w)(?:DROP\s+(?:TRIGGER|RULE)\s[^;\r\n]*|SET\s[^;\r\n]*|IF\s+OBJECT_ID\s*\([^)]*\)\s+IS\s+NOT\s+NULL)|;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CreatesOnlyOnce = new(@"(?<!\w)CREATE\s+(?:AGGREGATE\s+|DEFINER\s*=\s*\S+\s+)?(?:FUNCTION|PROCEDURE|PROC|VIEW)\s",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static IReadOnlyList<TableTrigger> CreatedBy(SqlScript script, Platform platform)
    {
        var batches = script.Batches.Select(b => ModuleScriptIdentity.WithoutComments(b, platform)).ToList();
        if (platform.GetBasePlatform() == Platform.PostgreSQL)
            return PostgreSqlAttachment.In(batches).Where(a => a.Kind is "trigger" or "rule").Select(a => new TableTrigger(a.Kind, a.Schema, a.Table, a.Name)).ToList();
        var sqlServer = platform.GetBasePlatform() == Platform.SqlServer;
        return batches.SelectMany(b => (sqlServer ? SqlServerCreate : MySqlCreate).Matches(b))
            .Select(m => new TableTrigger("trigger", sqlServer ? Bare(FirstOf(m, "tableSchema", "schema") ?? "dbo") : null, Bare(m.Groups["table"].Value), Bare(m.Groups["name"].Value)))
            .ToList();
    }

    /// <summary>
    /// True when a second run of the script in one deploy does nothing but create the trigger again: it holds no statement
    /// besides that, and any function it also creates is replaced, not created anew.
    /// </summary>
    internal static bool CanRunAgain(SqlScript script, Platform platform)
    {
        if (CreatedBy(script, platform).Select(t => (t.Schema, t.Table)).Distinct().Count() != 1) return false;
        return script.Batches.Select(b => ModuleScriptIdentity.WithoutComments(b, platform)).All(batch =>
            !CreatesOnlyOnce.IsMatch(batch) && Harmless.Replace(Rule.Replace(ModuleScriptIdentity.StatementsThatRun(batch, platform), " "), " ").Trim().Length == 0);
    }

    /// <summary>Whether the audit's name for a rebuilt table is this trigger's table.</summary>
    internal bool IsOn(string auditedTable, Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => string.Equals(auditedTable, $"[{Schema.Replace("]", "]]")}].[{Table.Replace("]", "]]")}]", StringComparison.OrdinalIgnoreCase),
        Platform.PostgreSQL => auditedTable == $"{Schema}.{Table}",
        _ => string.Equals(auditedTable, Table, StringComparison.OrdinalIgnoreCase)
    };

    private static Regex Create(string token, string beforeTrigger, string afterTrigger) => new(
        $@"(?<!\w)CREATE\s+{beforeTrigger}TRIGGER\s+{afterTrigger}(?:(?<schema>{token})\s*\.\s*)?(?<name>{token})\s[^;]*?\bON\s+(?:(?<tableSchema>{token})\s*\.\s*)?(?<table>{token})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string FirstOf(Match match, params string[] groups) => groups.Select(g => match.Groups[g]).FirstOrDefault(g => g.Success)?.Value;

    private static string Bare(string token) => token[0] switch
    {
        '[' => token[1..^1].Replace("]]", "]"),
        '"' => token[1..^1].Replace("\"\"", "\""),
        '`' => token[1..^1].Replace("``", "`"),
        _ => token
    };
}
