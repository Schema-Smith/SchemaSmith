// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Schema.Domain;

namespace Schema.Utility;

/// <summary>PackageBody is a MariaDB package body whose script does not create the package's specification.</summary>
public enum ModuleKind { View, Function, Procedure, Trigger, Event, Package, PackageBody }

/// <summary>
/// The one module a script creates, read from its CREATE statement (or, on SQL Server, the ALTER that carries the body
/// in the legacy guarded-stub form), so the deploy can ask the engine how it renders that object. A script with no
/// such statement, with more than one, or creating something the engine's rendering does not cover has no identity
/// and always runs. String literals are blanked first, so a stub inside EXEC('...') is not a second statement.
/// </summary>
public sealed class ModuleScriptIdentity
{
    public ModuleKind Kind { get; init; }
    /// <summary>The object's schema; null on the MySQL family, where the database is the schema.</summary>
    public string Schema { get; init; }
    public string Name { get; init; }
    /// <summary>For a trigger: the table it is on, which is also where its schema comes from on PostgreSQL.</summary>
    public string TableSchema { get; init; }
    public string TableName { get; init; }
    /// <summary>For a function or procedure: its argument list as written, which on PostgreSQL is part of which one it is.</summary>
    public string Arguments { get; init; }
    /// <summary>True when the script creates a MariaDB package's body, on its own or after the specification.</summary>
    public bool CreatesPackageBody { get; init; }
    /// <summary>What the same batch creates after this module. It counts for whether the script is unchanged, and for nothing else.</summary>
    internal IReadOnlyList<ModuleScriptIdentity> Later { get; init; } = [];

    private const string SqlServerToken = @"(\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\w$#@]+)";
    private const string PostgreSqlToken = @"(""(?:[^""]|"""")+""|[\w$]+)";
    internal const string MySqlToken = @"(`(?:[^`]|``)+`|""(?:[^""]|"""")+""|[\w$]+)";

    private static readonly Regex SqlServerCreate = new(
        $@"(?<!\w)(?:CREATE\s+(?:OR\s+ALTER\s+)?|ALTER\s+)(?<kind>PROC|PROCEDURE|FUNCTION|VIEW|TRIGGER)\s+(?<name>{SqlServerToken}(\s*\.\s*{SqlServerToken})?)(?<rest>[\s\S]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PostgreSqlCreate = new(
        $@"(?<!\w)CREATE\s+(OR\s+REPLACE\s+)?(CONSTRAINT\s+)?(?<kind>PROCEDURE|FUNCTION|VIEW|TRIGGER)\s+(?<name>{PostgreSqlToken}(\s*\.\s*{PostgreSqlToken})?)(?<rest>[\s\S]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MySqlCreate = new(
        $@"(?<!\w)CREATE\s+(OR\s+REPLACE\s+)?(ALGORITHM\s*=\s*\w+\s+)?(DEFINER\s*=\s*\S+\s+)?(SQL\s+SECURITY\s+\w+\s+)?(AGGREGATE\s+)?(?<kind>PROCEDURE|FUNCTION|VIEW|TRIGGER|EVENT)\s+(?<name>{MySqlToken}(\s*\.\s*{MySqlToken})?)(?<rest>[\s\S]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Packages are MariaDB's alone; MySQL has none.
    private static readonly Regex MariaDbCreate = new(
        MySqlCreate.ToString().Replace("TRIGGER|EVENT", @"TRIGGER|EVENT|PACKAGE\s+BODY|PACKAGE", StringComparison.Ordinal),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SqlServerDrop = new(
        $@"(?<!\w)DROP\s+(?<kind>PROC|PROCEDURE|FUNCTION|VIEW|TRIGGER)\s+(?:IF\s+EXISTS\s+)?(?<name>{SqlServerToken}(\s*\.\s*{SqlServerToken})?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PostgreSqlDrop = new(
        $@"(?<!\w)DROP\s+(?<kind>PROCEDURE|FUNCTION|VIEW|TRIGGER)\s+(?:IF\s+EXISTS\s+)?(?<name>{PostgreSqlToken}(\s*\.\s*{PostgreSqlToken})?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MySqlDrop = new(
        $@"(?<!\w)DROP\s+(?<kind>PROCEDURE|FUNCTION|VIEW|TRIGGER|EVENT)\s+(?:IF\s+EXISTS\s+)?(?<name>{MySqlToken}(\s*\.\s*{MySqlToken})?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MariaDbDrop = new(
        MySqlDrop.ToString().Replace("TRIGGER|EVENT", @"TRIGGER|EVENT|PACKAGE\s+BODY|PACKAGE", StringComparison.Ordinal),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static ModuleScriptIdentity Parse(IReadOnlyList<string> batches, Platform platform)
    {
        var basePlatform = platform.GetBasePlatform();
        if (CreatePattern(platform) is not { } pattern) return null;

        var matches = batches
            .Select(b => BlankLiteralsAndComments(b ?? "", basePlatform == Platform.MySQL))
            .SelectMany(b => pattern.Matches(b).Cast<Match>())
            .ToList();
        // A package is two statements, its specification and its body, and one module.
        var createsPackageBody = matches.Any(m => KindOf(m.Groups["kind"].Value) == ModuleKind.PackageBody);
        if (matches.Count == 2 && KindOf(matches[0].Groups["kind"].Value) == ModuleKind.Package && KindOf(matches[1].Groups["kind"].Value) == ModuleKind.PackageBody
            && SplitName(matches[0].Groups["name"].Value, basePlatform) is var (_, specification) && SplitName(matches[1].Groups["name"].Value, basePlatform) is var (_, body)
            && string.Equals(specification, body, StringComparison.OrdinalIgnoreCase))
            matches.RemoveAt(1);
        return matches.Count != 1 ? null : Of(matches[0], basePlatform, createsPackageBody, LaterIn(batches, matches[0], pattern, basePlatform));
    }

    // The pattern takes a batch to its end, so a second CREATE in it is no second match.
    private static List<ModuleScriptIdentity> LaterIn(IReadOnlyList<string> batches, Match first, Regex pattern, Platform basePlatform)
    {
        var later = new List<ModuleScriptIdentity>();
        // A SQL Server module runs to the end of its batch, and each PostgreSQL statement is a batch of its own.
        if (basePlatform != Platform.MySQL) return later;
        var text = batches.Select(b => BlankLiteralsAndComments(b ?? "", mySqlFamily: true)).First(b => pattern.IsMatch(b));
        for (var match = first; ;)
        {
            var end = EndOfDefinition(text, match, basePlatform);
            // Where a body with a BEGIN ends cannot be told, but no stored program creates another one, only a view.
            var bodyMayGoOn = end == text.Length;
            match = pattern.Match(text, bodyMayGoOn ? match.Groups["rest"].Index : end);
            while (match.Success && bodyMayGoOn && KindOf(match.Groups["kind"].Value) == ModuleKind.View) match = pattern.Match(text, match.Groups["rest"].Index);
            if (!match.Success) return later;
            if (KindOf(match.Groups["kind"].Value) is not (ModuleKind.Package or ModuleKind.PackageBody)) later.Add(Of(match, basePlatform, false, []));
        }
    }

    private static ModuleScriptIdentity Of(Match match, Platform basePlatform, bool createsPackageBody, IReadOnlyList<ModuleScriptIdentity> later)
    {
        var kind = KindOf(match.Groups["kind"].Value);
        var (schema, name) = SplitName(match.Groups["name"].Value, basePlatform);
        string tableSchema = null, tableName = null;
        if (kind == ModuleKind.Trigger)
        {
            var on = Regex.Match(match.Groups["rest"].Value, $@"\bON\s+(?<table>{(basePlatform == Platform.SqlServer ? SqlServerToken : basePlatform == Platform.PostgreSQL ? PostgreSqlToken : MySqlToken)}(\s*\.\s*{(basePlatform == Platform.SqlServer ? SqlServerToken : basePlatform == Platform.PostgreSQL ? PostgreSqlToken : MySqlToken)})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (on.Success) (tableSchema, tableName) = SplitName(on.Groups["table"].Value, basePlatform);
            // A PostgreSQL trigger lives in its table's schema and is never schema-qualified itself.
            if (basePlatform == Platform.PostgreSQL) schema = tableSchema;
        }

        return new ModuleScriptIdentity { Kind = kind, Schema = schema, Name = name, TableSchema = tableSchema, TableName = tableName,
            Arguments = kind is ModuleKind.Function or ModuleKind.Procedure ? ArgumentList(match.Groups["rest"].Value) : null,
            CreatesPackageBody = createsPackageBody, Later = later };
    }

    /// <summary>The CREATE statements of a batch: the kind each creates, and where the object's own name stands.</summary>
    internal static IReadOnlyList<(ModuleKind Kind, int NameStart, int NameLength)> CreatesIn(string batch, Platform platform)
    {
        var basePlatform = platform.GetBasePlatform();
        var token = basePlatform switch { Platform.SqlServer => SqlServerToken, Platform.PostgreSQL => PostgreSqlToken, _ => MySqlToken };
        return CreatePattern(platform).Matches(BlankLiteralsAndComments(batch ?? "", basePlatform == Platform.MySQL)).Select(m =>
        {
            var name = m.Groups["name"];
            var last = Regex.Matches(name.Value, token)[^1];
            return (KindOf(m.Groups["kind"].Value), name.Index + last.Index, last.Length);
        }).ToList();
    }

    /// <summary>A MySQL-family batch with comments and strings blanked, and what stands in quoted names too, every character in its place.</summary>
    internal static string BlankForScan(string batch, bool keepQuotedNames = false)
    {
        var text = BlankLiteralsAndComments(batch ?? "", mySqlFamily: true);
        return keepQuotedNames ? text : QuotedNames.Replace(text, m => m.Value[0] + new string('_', m.Length - 2) + m.Value[0]);
    }

    private static readonly Regex QuotedNames = new(@"`(?:[^`]|``)*`|""(?:[^""\\]|""""|\\.)*""", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    private static string ArgumentList(string rest)
    {
        var text = rest.TrimStart();
        if (!text.StartsWith('(')) return "";
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return Regex.Replace(text[1..i], @"\s+", " ").Trim();
        }
        return "";
    }

    /// <summary>
    /// The batch without the definitions of the modules it creates: what is left runs when the batch does. A definition whose
    /// end cannot be told from its text is left in from its first semicolon on.
    /// </summary>
    public static string StatementsThatRun(string batch, Platform platform)
    {
        if (batch == null || CreatePattern(platform) is not { } pattern || !batch.Contains("CREATE", StringComparison.OrdinalIgnoreCase)
                && !batch.Contains("ALTER", StringComparison.OrdinalIgnoreCase)) return batch;
        var basePlatform = platform.GetBasePlatform();
        var statements = new System.Text.StringBuilder();
        var from = 0;
        var text = BlankLiteralsAndComments(batch, basePlatform == Platform.MySQL);
        while (pattern.Match(text, from) is { Success: true } match)
        {
            statements.Append(batch, from, match.Index - from);
            from = EndOfDefinition(text, match, basePlatform);
        }
        return statements.Append(batch, from, batch.Length - from).ToString();
    }

    private static int EndOfDefinition(string text, Match create, Platform basePlatform)
    {
        // SQL Server: a module's text runs to the end of its batch.
        if (basePlatform == Platform.SqlServer) return text.Length;
        var from = create.Groups["rest"].Index;
        if (basePlatform == Platform.PostgreSQL && DollarQuoted.Match(text, from) is { Success: true } body && text.IndexOf(';', from, body.Index - from) < 0)
            from = body.Index + body.Length;
        var end = text.IndexOf(';', from);
        // MySQL: a routine with a BEGIN holds semicolons, and DELIMITER gives it a batch of its own.
        return end < 0 || (basePlatform == Platform.MySQL && KindOf(create.Groups["kind"].Value) != ModuleKind.View && Begin.IsMatch(text[from..end]))
            ? text.Length : end;
    }

    private static readonly Regex DollarQuoted = new(@"\$(?<tag>(?:[A-Za-z_]\w*)?)\$[\s\S]*?\$\k<tag>\$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Begin = new(@"\bBEGIN\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static Regex CreatePattern(Platform platform) => platform.GetBasePlatform() switch
    {
        Platform.SqlServer => SqlServerCreate,
        Platform.PostgreSQL => PostgreSqlCreate,
        Platform.MySQL => platform == Platform.MariaDb ? MariaDbCreate : MySqlCreate,
        _ => null
    };

    // String literals and comments are blanked before the CREATE is looked for: a CREATE inside either is not the module.
    // A header comment showing how to schedule a procedure with CREATE EVENT was taken for the script's module, so the
    // script never stamped and ran on every deploy. One pass, so a quote inside a comment and a comment marker inside a
    // string are both left as text; the MySQL family also has # comments and backslash escapes inside strings.
    private static string BlankLiteralsAndComments(string sql, bool mySqlFamily) => Blank(sql, mySqlFamily, literals: true);

    /// <summary>The batch with its comments blanked and its string literals left in.</summary>
    public static string WithoutComments(string batch, Platform platform) => Blank(batch ?? "", platform.GetBasePlatform() == Platform.MySQL, literals: false);

    private static string Blank(string sql, bool mySqlFamily, bool literals)
    {
        var chars = sql.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var ch = chars[i];
            var next = i + 1 < chars.Length ? chars[i + 1] : '\0';
            int end;
            var literal = false;
            if (ch == '\'' || (ch == 'N' && next == '\'' && !mySqlFamily))
            {
                literal = true;
                end = ch == 'N' ? i + 2 : i + 1;
                while (end < chars.Length)
                {
                    if (mySqlFamily && chars[end] == '\\') { end += 2; continue; }
                    if (chars[end] == '\'')
                    {
                        if (end + 1 < chars.Length && chars[end + 1] == '\'') { end += 2; continue; }
                        end++;
                        break;
                    }
                    end++;
                }
            }
            else if ((ch == '-' && next == '-') || (ch == '#' && mySqlFamily))
            {
                end = i;
                while (end < chars.Length && chars[end] != '\n') end++;
            }
            else if (ch == '/' && next == '*')
            {
                var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = close < 0 ? chars.Length : close + 2;
            }
            else
            {
                i++;
                continue;
            }
            end = Math.Min(end, chars.Length);
            for (var k = literal && !literals ? end : i; k < end; k++)
                if (chars[k] != '\n' && chars[k] != '\r') chars[k] = ' ';
            i = end;
        }
        return new string(chars);
    }

    /// <summary>
    /// True when the script drops the module it creates. Such a script takes the module's grants with it, so the
    /// quench captures them before it runs and puts them back after. String literals are left in on purpose: a DROP
    /// inside an EXEC string still drops, and capturing when nothing was lost costs nothing, while missing a drop
    /// loses the grants.
    /// </summary>
    public static bool DropsModule(IReadOnlyList<string> batches, Platform platform) =>
        Parse(batches, platform) is { } identity && Drops(batches, identity, platform);

    internal static bool Drops(IReadOnlyList<string> batches, ModuleScriptIdentity identity, Platform platform)
    {
        var basePlatform = platform.GetBasePlatform();
        var pattern = basePlatform switch
        {
            Platform.SqlServer => SqlServerDrop,
            Platform.PostgreSQL => PostgreSqlDrop,
            Platform.MySQL => platform == Platform.MariaDb ? MariaDbDrop : MySqlDrop,
            _ => null
        };
        if (pattern == null) return false;
        // A quoted PostgreSQL identifier keeps its case; the other engines do not distinguish.
        var comparison = basePlatform == Platform.PostgreSQL ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return batches.SelectMany(b => pattern.Matches(b ?? "").Cast<Match>())
            .Any(m => IsSameKind(KindOf(m.Groups["kind"].Value), identity.Kind)
                      && string.Equals(SplitName(m.Groups["name"].Value, basePlatform).Name, identity.Name, comparison));
    }

    // Dropping a package drops its body, and either drop takes grants the script's halves had.
    private static bool IsSameKind(ModuleKind dropped, ModuleKind created) =>
        dropped == created || dropped is ModuleKind.Package or ModuleKind.PackageBody && created is ModuleKind.Package or ModuleKind.PackageBody;

    private static ModuleKind KindOf(string word) => word.ToUpperInvariant() switch
    {
        "PROC" or "PROCEDURE" => ModuleKind.Procedure,
        "FUNCTION" => ModuleKind.Function,
        "VIEW" => ModuleKind.View,
        "TRIGGER" => ModuleKind.Trigger,
        "EVENT" => ModuleKind.Event,
        "PACKAGE" => ModuleKind.Package,
        _ => ModuleKind.PackageBody
    };

    private static (string Schema, string Name) SplitName(string qualified, Platform basePlatform)
    {
        var token = basePlatform switch { Platform.SqlServer => SqlServerToken, Platform.PostgreSQL => PostgreSqlToken, _ => MySqlToken };
        var parts = Regex.Matches(qualified, token).Select(m => m.Value).ToArray();
        var name = Unquote(parts[^1], basePlatform);
        var schema = parts.Length > 1 ? Unquote(parts[^2], basePlatform) : basePlatform switch
        {
            Platform.SqlServer => "dbo",
            Platform.PostgreSQL => "public",
            _ => null
        };
        return (schema, name);
    }

    private static string Unquote(string token, Platform basePlatform)
    {
        token = token.Trim();
        if (token.Length >= 2 && ((token[0] == '[' && token[^1] == ']') || (token[0] == '"' && token[^1] == '"') || (token[0] == '`' && token[^1] == '`')))
            return token[1..^1].Replace("]]", "]").Replace("\"\"", "\"").Replace("``", "`");
        // An unquoted PostgreSQL identifier folds to lower case; the other engines keep it as written.
        return basePlatform == Platform.PostgreSQL ? token.ToLowerInvariant() : token;
    }
}
