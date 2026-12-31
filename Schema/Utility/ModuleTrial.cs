// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>
/// What lets a server of the MySQL family read a script's new definition before the script drops the old one: the script's
/// SET statements and its CREATE, the CREATE under a name of its own where the text allows the name to be changed.
/// </summary>
public sealed class ModuleTrial
{
    public const string Name = "SchemaSmith_Check";

    /// <param name="Text">The statement as the script has it.</param>
    /// <param name="Creates">The kind of module the statement creates; null for a SET.</param>
    /// <param name="Renamed">The CREATE under the check's name; null when its text cannot be told from what follows it.</param>
    /// <param name="Copied">A trigger's CREATE under the check's name on a copy of its table; null for anything else.</param>
    public sealed record Step(string Text, ModuleKind? Creates = null, string Renamed = null, CopyTrial Copied = null);

    /// <param name="On">The CREATE on a table of the name given.</param>
    /// <param name="PlacedBy">The trigger it FOLLOWS or PRECEDES, which is not on the copy and is left out of the CREATE; null for none.</param>
    public sealed record CopyTrial(Func<string, string> On, string Timing, string Event, string PlacedBy);

    public ModuleScriptIdentity Module { get; private init; }
    public IReadOnlyList<Step> Steps { get; private init; }
    public bool CanBeRenamed => Steps.All(s => s.Creates == null || s.Renamed != null);

    private static readonly Regex Head = new(@"\A[\s\u001f]*(?<word>\w+)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Nesting = new(@"\bEND\s+(?:IF|LOOP|REPEAT|WHILE|FOR)\b|(?<close>\bEND\b(?:\s+CASE\b)?)|(?<open>\b(?:BEGIN|CASE)\b)|(?<end>;)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex OracleDeclarations = new(@"\b(?:AS|IS|DECLARE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex OrReplace = new(@"\bOR\s+REPLACE\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TriggerHead = new(
        $@"\G\s*(?<timing>\w+)\s+(?<event>\w+)\s+ON\s+(?<table>{ModuleScriptIdentity.MySqlToken}(?:\s*\.\s*{ModuleScriptIdentity.MySqlToken})?)\s+FOR\s+EACH\s+ROW\b(?:\s+(?<place>(?:FOLLOWS|PRECEDES)\s+(?<other>{ModuleScriptIdentity.MySqlToken})))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PackageEnd = new(@"\bEND\b[^;]*;?\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Null when the script does not drop and create one trigger, routine, package or event, or runs something else before
    /// its CREATE: such a script is not run in part.
    /// </summary>
    /// <param name="name">What the check's own object is called.</param>
    public static ModuleTrial Of(IReadOnlyList<string> batches, Platform platform, string name = Name)
    {
        if (platform.GetBasePlatform() != Platform.MySQL || ModuleScriptIdentity.Parse(batches, platform) is not { } module
            || module.Kind == ModuleKind.View || !ModuleScriptIdentity.DropsModule(batches, platform)) return null;

        var steps = new List<Step>();
        var creates = batches.Sum(b => ModuleScriptIdentity.CreatesIn(b, platform).Count);
        var created = 0;
        foreach (var batch in batches)
        {
            var scan = ModuleScriptIdentity.BlankForScan(batch);
            for (var from = 0; from < scan.Length;)
            {
                var head = Head.Match(scan[from..]);
                var end = scan.IndexOf(';', from);
                if (end < 0) end = scan.Length;
                if (!head.Success)
                {
                    if (scan[from..end].Trim().Length > 0) return null;
                }
                else switch (head.Groups["word"].Value.ToUpperInvariant())
                {
                    case "SET":
                        steps.Add(new Step(batch[from..end].Trim()));
                        break;
                    case "CREATE":
                        if (++created > creates) break;
                        end = EndOfCreate(scan, from, module.Kind, platform, out var whole);
                        if (end < 0 || Create(batch[from..end], module, platform, whole, name) is not { } step) return null;
                        steps.Add(step);
                        break;
                    case "DROP" when created == 0 && ModuleScriptIdentity.Drops([batch[from..end]], module, platform):
                        break;
                    default:
                        if (created < creates) return null;
                        break;
                }
                from = end + 1;
            }
        }
        return created == creates ? new ModuleTrial { Module = module, Steps = steps } : null;
    }

    // Where the CREATE that starts at from ends; whole is false when it cannot be told, and then what is returned runs to the
    // end of the batch.
    private static int EndOfCreate(string scan, int from, ModuleKind kind, Platform platform, out bool whole)
    {
        whole = true;
        if (kind is ModuleKind.Package or ModuleKind.PackageBody) return PackageEnd.IsMatch(scan[from..]) ? scan.Length : -1;
        var depth = 0;
        var nested = false;
        foreach (Match token in Nesting.Matches(scan, from))
        {
            if (token.Groups["open"].Success) { depth++; nested = true; }
            else if (token.Groups["close"].Success) depth--;
            else if (token.Groups["end"].Success && depth <= 0)
            {
                if (scan[(token.Index + 1)..].Trim(' ', '\t', '\r', '\n', ';').Length == 0) return token.Index;
                // Under ORACLE mode declarations stand before the BEGIN, each with its semicolon.
                var declares = platform == Platform.MariaDb && !nested && OracleDeclarations.IsMatch(scan[from..token.Index]);
                if (!declares && scan[..from].Trim().Length > 0) return token.Index;
                whole = false;
                return scan.Length;
            }
        }
        return scan.Length;
    }

    private static Step Create(string text, ModuleScriptIdentity module, Platform platform, bool whole, string name)
    {
        if (ModuleScriptIdentity.CreatesIn(text, platform) is not [var create]) return null;
        // The kept text takes the place of nothing: over the module that is there, OR REPLACE would.
        var over = OrReplace.Match(text[..create.NameStart]) is { Success: true } replace ? text.Remove(replace.Index, replace.Length) : text;
        if (!whole || create.Kind == ModuleKind.Event) return new Step(over.Trim(), create.Kind);

        var renamed = text;
        // Under ORACLE mode a routine and a package may repeat their name after the last END, and the two have to agree; a
        // block's own label does so too, and stays.
        var scan = ModuleScriptIdentity.BlankForScan(text, keepQuotedNames: true);
        var quoted = $"(?:`{Regex.Escape(module.Name.Replace("`", "``"))}`|\"{Regex.Escape(module.Name.Replace("\"", "\"\""))}\"|(?<![\\w$`\"]){Regex.Escape(module.Name)})";
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (create.Kind != ModuleKind.Trigger && !Regex.IsMatch(scan, $@"{quoted}\s*:", options)
            && Regex.Match(scan, $@"\bEND\s+(?:[^\s;]+\s*\.\s*)?(?<name>{quoted})\s*;?\s*\z", options) is { Success: true } last)
            renamed = Splice(renamed, last.Groups["name"].Index, last.Groups["name"].Length, name);
        renamed = Splice(renamed, create.NameStart, create.NameLength, name);
        return new Step(over.Trim(), create.Kind, WithoutOrReplace(renamed, create.NameStart),
            create.Kind == ModuleKind.Trigger && TriggerHead.Match(scan, create.NameStart + create.NameLength) is { Success: true } head ? OnCopy(text, create.NameStart, create.NameLength, head, name) : null);
    }

    private static string WithoutOrReplace(string text, int nameStart) => OrReplace.Replace(text[..nameStart], "", 1).TrimStart() + text[nameStart..].TrimEnd();

    private static CopyTrial OnCopy(string text, int nameStart, int nameLength, Match head, string name)
    {
        var (table, place, other) = (head.Groups["table"], head.Groups["place"], head.Groups["other"]);
        if (place.Success) text = text.Remove(place.Index, place.Length);
        return new CopyTrial(copy => WithoutOrReplace(Splice(Splice(text, table.Index, table.Length, copy), nameStart, nameLength, name), nameStart), head.Groups["timing"].Value, head.Groups["event"].Value, place.Success ? Bare(other.Value) : null);
    }

    internal static string Bare(string name) => name[0] is '`' or '"' ? name[1..^1].Replace(new string(name[0], 2), name[..1], StringComparison.Ordinal) : name;

    private static string Splice(string text, int at, int length, string name) => $"{text[..at]}`{name}`{text[(at + length)..]}";
}
