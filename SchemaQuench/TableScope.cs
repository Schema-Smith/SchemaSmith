// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>
/// The tables a preview is limited to (<c>Target:Tables</c>, <c>--Tables</c>). Each entry names a table as the package
/// declares it, <c>Name</c> or <c>Schema.Name</c>, bare or in the engine's own quotes; a schema template's table is
/// <c>{{SchemaName}}.Name</c>. An exact spelling wins; without one, case is ignored.
/// </summary>
public sealed class TableScope
{
    private readonly Platform _platform;

    public TableScope(IEnumerable<string> entries, Platform platform)
    {
        _platform = platform;
        Entries = (entries ?? []).Select(e => e?.Trim()).Where(e => !string.IsNullOrEmpty(e)).Distinct().ToList();
    }

    public IReadOnlyList<string> Entries { get; }

    public bool IsScoped => Entries.Count > 0;

    /// <summary>The tables the last <see cref="Apply"/> kept, as <c>Schema.Name</c> in the package's own spelling.</summary>
    public IReadOnlyList<string> Matched { get; private set; } = [];

    /// <summary>
    /// The <c>--Tables</c> list as given, or null without the switch. On PostgreSQL a double quote delimits a name, so the
    /// raw value is read (the usual reading trims quotes from both ends). On Linux and macOS .NET rebuilds the command line
    /// from the arguments and writes a quote inside one as <c>\"</c>, which is undone here.
    /// </summary>
    public static IReadOnlyList<string> FromCommandLine(Platform platform)
    {
        if (!CommandLineParser.ContainsSwitch("Tables")) return null;
        var value = platform.GetBasePlatform() == Platform.PostgreSQL
            ? CommandLineParser.SwitchesAndValues["Tables"]?.Trim()
            : CommandLineParser.ValueOfSwitch("Tables");
        // The argument's own closing quote is trimmed with the escaped one before it, leaving a lone backslash at the end.
        if (value?.EndsWith('\\') == true) value = value[..^1] + "\"";
        return SplitList(value?.Replace("\\\"", "\""), platform);
    }

    /// <summary>
    /// Splits a command-line list at its commas, except a comma inside a quoted name (<c>[a,b]</c> on SQL Server,
    /// <c>"a,b"</c> on PostgreSQL, <c>`a,b`</c> on MySQL and MariaDB).
    /// </summary>
    public static IReadOnlyList<string> SplitList(string value, Platform platform)
    {
        var (open, close) = Delimiters(platform);
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var text = value ?? "";
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            // ]] inside a bracketed name is a ], not its end.
            if (quoted && c == close && open != close && i + 1 < text.Length && text[i + 1] == close)
            {
                current.Append(c).Append(c);
                i++;
                continue;
            }
            if (!quoted && c == open) quoted = true;
            else if (quoted && c == close) quoted = false;
            if (!quoted && c == ',')
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        parts.Add(current.ToString());
        return parts.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
    }

    /// <summary>
    /// Keeps only the named tables in each template and returns, by template name, the tables it left out. Changes
    /// nothing and returns the entries that named no table when any did.
    /// </summary>
    public IReadOnlyList<string> Apply(IReadOnlyList<Template> templates, out Dictionary<string, List<Table>> leftOut)
    {
        leftOut = new Dictionary<string, List<Table>>(StringComparer.OrdinalIgnoreCase);
        var all = templates.SelectMany(t => t.Tables.Select(table => (Template: t, Table: table))).ToList();
        var kept = new HashSet<Table>();
        var unmatched = new List<string>();
        foreach (var entry in Entries)
        {
            var (schema, name) = Identifier.SplitQualifiedName(entry, _platform);
            var exact = all.Where(t => Names(t.Table, schema, name, StringComparison.Ordinal)).ToList();
            var matches = exact.Count > 0 ? exact : all.Where(t => Names(t.Table, schema, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) unmatched.Add(entry);
            foreach (var match in matches) kept.Add(match.Table);
        }
        if (unmatched.Count > 0) return unmatched;

        foreach (var template in templates)
        {
            var dropped = template.Tables.Where(t => !kept.Contains(t)).ToList();
            leftOut[template.Name] = dropped;
            if (dropped.Count == 0) continue;
            template.Tables.RemoveAll(dropped.Contains);
            template.TableSchema = JArray.FromObject(template.Tables).ToString();
        }
        Matched = all.Where(t => kept.Contains(t.Table)).Select(t => Display(t.Table)).Distinct().ToList();
        return [];
    }

    public static string SchemaOf(Table table) => table switch { SqlServerTable s => s.Schema, PostgreSqlTable p => p.Schema, _ => "" } ?? "";

    // A package may write a name in its engine's quotes ("[Orders]"); an entry is compared with the name inside them.
    private bool Names(Table table, string schema, string name, StringComparison comparison) =>
        string.Equals(Identifier.Unwrap(table.Name, _platform), name, comparison)
        && (schema == null || string.Equals(Identifier.Unwrap(SchemaOf(table), _platform), schema, comparison));

    // Bare where that reads one way; a part holding a dot, comma, space or quote keeps the engine's quotes, so "dbo.odd.name"
    // never stands for [dbo].[odd.name], and the result can be given back as an entry.
    private string Display(Table table)
    {
        var name = Quoted(Identifier.Unwrap(table.Name, _platform));
        return Identifier.Unwrap(SchemaOf(table), _platform) is { Length: > 0 } schema ? $"{Quoted(schema)}.{name}" : name;
    }

    private string Quoted(string part)
    {
        var (open, close) = Delimiters(_platform);
        if (open == '\0' || part == SchemaDefaultResolver.SchemaNameToken || !part.Any(c => c is '.' or ',' or '"' or '[' or ']' or '`' || char.IsWhiteSpace(c)))
            return part;
        return $"{open}{part.Replace(close.ToString(), $"{close}{close}")}{close}";
    }

    private static (char Open, char Close) Delimiters(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => ('[', ']'),
        Platform.PostgreSQL => ('"', '"'),
        Platform.MySQL => ('`', '`'),
        _ => ('\0', '\0')
    };
}
