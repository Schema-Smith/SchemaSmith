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

    private const string SqlServerToken = @"(\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\w$#@]+)";
    private const string PostgreSqlToken = @"(""(?:[^""]|"""")+""|[\w$]+)";
    private const string MySqlToken = @"(`(?:[^`]|``)+`|""(?:[^""]|"""")+""|[\w$]+)";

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
        var pattern = basePlatform switch
        {
            Platform.SqlServer => SqlServerCreate,
            Platform.PostgreSQL => PostgreSqlCreate,
            Platform.MySQL => platform == Platform.MariaDb ? MariaDbCreate : MySqlCreate,
            _ => null
        };
        if (pattern == null) return null;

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
        if (matches.Count != 1) return null;

        var match = matches[0];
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
            CreatesPackageBody = createsPackageBody };
    }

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

    // String literals and comments are blanked before the CREATE is looked for: a CREATE inside either is not the module.
    // A header comment showing how to schedule a procedure with CREATE EVENT was taken for the script's module, so the
    // script never stamped and ran on every deploy. One pass, so a quote inside a comment and a comment marker inside a
    // string are both left as text; the MySQL family also has # comments and backslash escapes inside strings.
    private static string BlankLiteralsAndComments(string sql, bool mySqlFamily)
    {
        var chars = sql.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var ch = chars[i];
            var next = i + 1 < chars.Length ? chars[i + 1] : '\0';
            int end;
            if (ch == '\'' || (ch == 'N' && next == '\'' && !mySqlFamily))
            {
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
            for (var k = i; k < end; k++)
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
    public static bool DropsModule(IReadOnlyList<string> batches, Platform platform)
    {
        var identity = Parse(batches, platform);
        if (identity == null) return false;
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
