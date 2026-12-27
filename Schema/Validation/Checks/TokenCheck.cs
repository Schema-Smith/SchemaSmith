// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// Text-level <c>{{Token}}</c> lint across the RAW package files, not the loaded domain model.
/// <c>Template.Load</c> resolves known tokens IN PLACE during load (<see cref="Schema.Domain.Table.
/// ResolveScriptTokensInTableComponentScripts"/> and friends), so a post-load scan of the domain
/// model can no longer distinguish a token definition from a reference — only the raw files on
/// disk still show both sides. This check therefore reads <see cref="ValidationContext.PackagePath"/>
/// as text via the same Product File/Directory isolators <c>Template.Load</c> itself uses,
/// never the loaded <c>Product</c>/<c>Template</c> objects.
/// <para>
/// SAFETY VALVE (critical for trust): the DEFINED-token set is built to be over-inclusive rather
/// than exact. Built-ins, every <c>ScriptTokens</c> key found in any <c>Product.json</c>/
/// <c>Template.json</c>, and every Extensions-derived name (in ALL of its bare/"Table."/
/// "MaterializedView."/"IndexedView."-prefixed forms — <see cref="Schema.Domain.Table.
/// GetCustomTokens"/>'s exact prefix depends on which object owns the Extensions block, which
/// this raw-text scan cannot always re-derive) all count as defined. A linter that flags a
/// legitimately-defined token is worse than one that misses a few, so uncertainty always resolves
/// to "assume defined" here — false negatives are the deliberately chosen failure mode.
/// </para>
/// </summary>
public sealed class TokenCheck : ISchemaCheck
{
    private const string UndefinedCode = "SS-TOK-001";
    private const string MalformedCode = "SS-TOK-002";
    private const string UnusedCode = "SS-TOK-003";
    private const string BareSchemaNameCode = "SS-TOK-005";
    private const string ObjectTokenInProductScriptCode = "SS-TOK-009";
    private const string Category = "Token";

    // Built-in / context tokens are always present after Template.Load regardless of what
    // Product.json / Template.json declare — confirmed from source, not guessed:
    //  - ProductName            Schema/Domain/Product.cs:            product.ScriptTokens.Add("ProductName", product.Name);
    //  - TemplateName           Schema/Domain/Template.cs:            tokens.Add(new("TemplateName", Name ?? "UNSPECIFIED"));
    //  - TableSchema            Schema/Domain/Template.cs:            tokens.Add(new("TableSchema", TableSchema...));
    //  - MaterializedViewSchema Schema/Domain/Template.cs:            tokens.Add(new("MaterializedViewSchema", ...));
    //  - IndexedViewSchema      Schema/Domain/Template.cs:            tokens.Add(new("IndexedViewSchema", ...));
    //  - SchemaName             Schema/Domain/SchemaDefaultResolver.cs: SchemaNameToken = "{{SchemaName}}"
    //                           (substituted per-iteration during schema-template fan-out)
    //  - repo_path              Schema/Domain/Product.cs:35: BranchNameFile defaults to
    //                           "{{repo_path}}/.git/HEAD"
    //  - BranchName             reserved token resolved outside the CLI's static view
    //                           (branch-name derivation), alongside repo_path above
    //  - ServerMajorVersion     SchemaQuench/DatabaseQuench.cs: PrepareVersionScriptTokens (A1) — the
    //                           detected target server major version, resolved per-target in Phase B
    //  - CompatibilityLevel     SchemaQuench/DatabaseQuench.cs: PrepareVersionScriptTokens (A1) — the
    //                           SQL Server database compatibility level (falls back to the server
    //                           version off SQL Server), resolved per-target in Phase B
    //  - TableXml / MaterializedViewXml / IndexedViewXml   Schema/Domain/Template.cs: XML twins of the
    //                           *Schema tokens (A2), for shredding the model as XML on the legacy SQL Server tier
    //  - EventSchema / DomainTypeSchema / EnumTypeSchema / SequenceSchema   Schema/Domain/Template.cs: the
    //                           declared events, domain types, enum types and sequences as JSON
    private static readonly HashSet<string> BuiltInTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProductName", "TemplateName", "SchemaName", "TableSchema", "MaterializedViewSchema", "IndexedViewSchema",
        "TableXml", "MaterializedViewXml", "IndexedViewXml",
        "EventSchema", "DomainTypeSchema", "EnumTypeSchema", "SequenceSchema",
        "repo_path", "BranchName", "ServerMajorVersion", "CompatibilityLevel"
    };

    // Table.GetCustomTokens(Extensions, baseName) prefixes an Extensions block's names with
    // "" (a table's own ShouldApplyExpression), "Table." (table-owned Extensions reachable from
    // child column/check/fk/index scripts), "MaterializedView.", or "IndexedView." depending on
    // which object owns the block — a raw-text scan can't always tell which, so every prefix is
    // accepted for every Extensions-derived name (safety valve).
    internal static readonly string[] ExtensionsPrefixes = { "", "Table.", "MaterializedView.", "IndexedView." };

    // A well-formed "{{...}}" whose contents aren't a valid token identifier isn't a token
    // reference at all — e.g. Postgres's 2-D text-array literal syntax
    // '{{ns,http://schemas.example.com/ns}}'::text[] contains commas/colons/slashes that no
    // real token name would ever have. Dots are allowed for the Extensions "Table."/
    // "MaterializedView."/"IndexedView." prefixed forms. Only applies to undefined-token
    // detection (SS-TOK-001) — a genuinely unmatched "{{" is still flagged by SS-TOK-002
    // regardless of what's inside it.
    private static readonly Regex TokenIdentifierPattern = new(@"^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.Compiled);

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var dir = ProductDirectoryWrapper.GetFromFactory();
        var file = ProductFileWrapper.GetFromFactory();

        if (!dir.Exists(ctx.PackagePath)) return Enumerable.Empty<Finding>();

        var jsonFiles = dir.GetFiles(ctx.PackagePath, "*.json", SearchOption.AllDirectories)
            .Where(f => !IsUnderJsonSchemasDir(f))
            .ToList();
        var sqlFiles = dir.GetFiles(ctx.PackagePath, "*.sql", SearchOption.AllDirectories)
            .Where(f => !IsUnderJsonSchemasDir(f))
            .ToList();

        var defined = new HashSet<string>(BuiltInTokens, StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // First occurrence wins — good enough for a "does this exist anywhere" unused check;
        // the location just needs to point somewhere useful, not enumerate every definition site.
        var scriptTokenSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var jsonFile in jsonFiles)
        {
            var text = SafeReadText(file, jsonFile);
            if (text == null) continue;

            var root = SafeParseJObject(text);
            if (root == null) continue;

            var isProductOrTemplate = JsonSchemaCheck.MapFileToType(ctx.PackagePath, jsonFile) is "products" or "templates";

            if (isProductOrTemplate && root[JsonText.Key(root, "ScriptTokens")] is JObject scriptTokens)
            {
                foreach (var prop in scriptTokens.Properties())
                {
                    defined.Add(prop.Name);
                    declared.Add(prop.Name);
                    if (!scriptTokenSources.ContainsKey(prop.Name))
                        scriptTokenSources[prop.Name] = jsonFile;
                }
            }

            foreach (var extName in FindExtensionsTokenNames(root))
            foreach (var prefix in ExtensionsPrefixes)
                defined.Add(prefix + extName);
        }

        var findings = new List<Finding>();
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var flaggedUndefined = new HashSet<(string File, string Token)>();

        foreach (var scannedFile in jsonFiles.Concat(sqlFiles))
        {
            var text = SafeReadText(file, scannedFile);
            if (text == null) continue;

            if (HasUnmatchedOpenBrace(text))
                findings.Add(new Finding(Severity.Error, MalformedCode, Category, scannedFile,
                    $"Contains an unmatched '{{{{' with no closing '}}}}'."));

            foreach (var token in TokenHelper.GetTokensFromString(text))
            {
                // A REFERENCE is whatever the resolver would substitute, so the reference set uses the
                // resolver's own rule and nothing narrower. Filtering it by TokenIdentifierPattern reported a
                // token named "My Token" as never referenced (SS-TOK-003) while the deploy substituted it.
                referenced.Add(token);
                if (string.Equals(token, SchemaNameToken, StringComparison.OrdinalIgnoreCase) && !declared.Contains(token)
                    && OutsideASchemaTemplate(scannedFile, ctx) is { } template && flaggedUndefined.Add((scannedFile, token)))
                {
                    findings.Add(new Finding(Severity.Error, UndefinedCode, Category, scannedFile,
                        $"References '{{{{{token}}}}}', which has a value only in a schema template (one with a SchemaIdentificationScript); template '{template}' is not one, so the deploy would run the text as written."));
                    continue;
                }
                if (defined.Contains(token)) continue;
                // The identifier filter belongs HERE and only here: it keeps text that merely looks like a
                // token -- a PostgreSQL array literal '{{ns,http://...}}' -- out of UNDEFINED detection.
                if (!TokenIdentifierPattern.IsMatch(token)) continue;
                if (!flaggedUndefined.Add((scannedFile, token))) continue;
                findings.Add(new Finding(Severity.Error, UndefinedCode, Category, scannedFile,
                    $"References undefined token '{{{{{token}}}}}'."));
            }
        }

        foreach (var (name, sourceFile) in scriptTokenSources)
        {
            if (referenced.Contains(name)) continue;
            findings.Add(new Finding(Severity.Warning, UnusedCode, Category, sourceFile,
                $"ScriptTokens entry '{name}' (defined in {sourceFile}) is never referenced anywhere in the package."));
        }

        if (ctx.Product is { } product && product.Platform.GetBasePlatform() is Domain.Platform.SqlServer or Domain.Platform.PostgreSQL)
        {
            var postgres = product.Platform == Domain.Platform.PostgreSQL;
            foreach (var sqlFile in sqlFiles.Where(f => TemplateHolding(f, ctx) is { IsSchemaTemplate: true }))
                if (SafeReadText(file, sqlFile) is { } sql && FirstBareSchemaName(sql, product.Platform) is { } line)
                    findings.Add(new Finding(Severity.Warning, BareSchemaNameCode, Category, sqlFile,
                        $"Line {line}: '{{{{SchemaName}}}}' is not quoted where it names an object, so a tenant whose name needs quoting -- " +
                        (postgres ? "one with a capital letter, such as \"TenantB\" --" : "one with a space or a hyphen --") +
                        $" is not found. Write it {(postgres ? "\"{{SchemaName}}\"" : "[{{SchemaName}}]")}, or quote the whole name it is part of."));
        }

        findings.AddRange(ObjectTokensInProductScripts(ctx.Product, file));
        return findings;
    }

    // The tags are resolved against a template's loaded objects, and a product-level script runs outside every template.
    private static IEnumerable<Finding> ObjectTokensInProductScripts(Domain.Product product, IFile file)
    {
        if (product == null) yield break;
        var objectTokens = (product.ScriptTokens ?? []).Where(t => TokenHelper.IsObjectTag(t.Value)).ToList();
        if (objectTokens.Count == 0) yield break;

        foreach (var script in (product.ScriptFolders ?? []).SelectMany(f => f.Scripts))
            foreach (var token in Used(SafeReadText(file, script.FilePath)))
                yield return Warn(script.LogPath, "Uses", token);

        var productFile = SafeReadText(file, product.FilePath) is { } json ? SafeParseJObject(json) : null;
        foreach (var name in new[] { nameof(product.ValidationScript), nameof(product.BaselineValidationScript), nameof(product.VersionStampScript) })
            foreach (var token in Used(productFile?.GetValue(name, StringComparison.OrdinalIgnoreCase)?.ToString()))
                yield return Warn(LongPathSupport.StripLongPathPrefix(product.FilePath), $"{name} uses", token);

        IEnumerable<KeyValuePair<string, string>> Used(string text)
        {
            var used = TokenHelper.GetTokensFromString(text ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            return objectTokens.Where(t => used.Contains(t.Key));
        }

        static Finding Warn(string location, string uses, KeyValuePair<string, string> token) =>
            new(Severity.Warning, ObjectTokenInProductScriptCode, Category, location,
                $"{uses} '{{{{{token.Key}}}}}', whose value '{token.Value}' names an object of a template. A product-level script runs outside " +
                "every template, so the token does not stand for that object there. Move the script into the template that declares the object.");
    }

    // Comments, string literals and quoted identifiers are blanked; a token left over names an object unquoted. Brackets
    // quote only on SQL Server (PostgreSQL arrays use them).
    private static readonly Regex SqlServerNonCode = new(
        @"--[^\r\n]*|/\*[\s\S]*?\*/|N?'(?:[^']|'')*'|""(?:[^""]|"""")*""|\[(?:[^\]]|\]\])*\]", RegexOptions.Compiled);
    private static readonly Regex SchemaNameReference = new(@"\{\{SchemaName\}\}", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // PostgreSQL, read left to right so a $ inside a string or a comment opens nothing: a comment, an E'' string (backslash
    // escapes), a string, a quoted name, or a dollar-quoted string. A dollar-quoted string is a body when AS or DO opens it,
    // comments between them allowed (CREATE FUNCTION ... AS $$ ... $$, DO $$ ... $$), and is read as code; any other
    // ($m$...$m$ in a RAISE, a format string) is a string, inside a body as much as outside.
    private static readonly Regex PostgreSqlNonCode = new(
        @"(?<skip>--[^\r\n]*|/\*[\s\S]*?\*/|\b[Ee]'(?:[^'\\]|\\.|'')*'|(?:\b[Nn])?'(?:[^']|'')*'|""(?:[^""]|"""")*"")" +
        @"|(?<dollar>\$(?<tag>(?:[A-Za-z_]\w*)?)\$(?<body>[\s\S]*?)\$\k<tag>\$)", RegexOptions.Compiled);
    private static readonly Regex OpensABody = new(@"\b(?:AS|DO)(?:\s+|--[^\n]*\n|/\*[\s\S]*?\*/)*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Blank(string text) => new(text.Select(c => c is '\r' or '\n' ? c : ' ').ToArray());

    private static string PostgreSqlCode(string sql) =>
        PostgreSqlNonCode.Replace(sql, m =>
        {
            if (m.Groups["skip"].Success || !OpensABody.IsMatch(sql[..m.Index])) return Blank(m.Value);
            var body = m.Groups["body"];
            return m.Value[..(body.Index - m.Index)] + PostgreSqlCode(body.Value) + m.Value[(body.Index - m.Index + body.Length)..];
        });

    /// <summary>
    /// The 1-based line of the first <c>{{SchemaName}}</c> in <paramref name="sql"/> that names an object unquoted -- outside
    /// comments, strings and quoted names -- or null when there is none. Text only: no package, connection or settings.
    /// </summary>
    public static int? FirstBareSchemaName(string sql, Domain.Platform platform)
    {
        if (string.IsNullOrEmpty(sql)) return null;
        var code = platform.GetBasePlatform() == Domain.Platform.PostgreSQL ? PostgreSqlCode(sql) : SqlServerNonCode.Replace(sql, m => Blank(m.Value));
        var match = SchemaNameReference.Match(code);
        return match.Success ? code[..match.Index].Count(c => c == '\n') + 1 : null;
    }

    private const string SchemaNameToken = "SchemaName";

    // The name of the regular template whose folder holds the file, or null (a schema template's file, or one outside any
    // template folder, which keeps the safety valve).
    private static string OutsideASchemaTemplate(string file, ValidationContext ctx) =>
        TemplateHolding(file, ctx) is { IsSchemaTemplate: false } regular ? regular.Name : null;

    // The template whose folder holds the file, the innermost when folders nest; null for a file outside every template.
    private static Domain.Template TemplateHolding(string file, ValidationContext ctx)
    {
        static string Normal(string p) => (p ?? "").Replace('\\', '/').TrimEnd('/');
        var path = Normal(file);
        return ctx.Templates?
            .Where(t => !string.IsNullOrEmpty(t.FilePath))
            .Select(t => (Template: t, Dir: Normal(Path.GetDirectoryName(LongPathSupport.StripLongPathPrefix(t.FilePath)))))
            .Where(x => x.Dir.Length > 0 && path.StartsWith(x.Dir + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Dir.Length)
            .Select(x => x.Template)
            .FirstOrDefault();
    }

    private static string SafeReadText(IFile file, string path)
    {
        try
        {
            return file.Exists(path) ? file.ReadAllText(path) : null;
        }
        catch
        {
            // Unreadable file — safety valve applies here too: skip rather than crash the whole
            // `--Validate` run over one bad file.
            return null;
        }
    }

    private static JObject SafeParseJObject(string text)
    {
        try
        {
            return JsonText.ParseObject(text);
        }
        catch
        {
            // Malformed JSON is not this check's concern (JSON-schema validation / package load
            // already surfaces that) — skip rather than guess at partial content.
            return null;
        }
    }

    private static bool IsUnderJsonSchemasDir(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals(".json-schemas", StringComparison.OrdinalIgnoreCase));

    // Mirrors TokenHelper.GetTokensFromString's own "{{" / "}}" scan, but flips the "no closing
    // found" case (which GetTokensFromString silently treats as end-of-tokens) into a positive
    // malformed signal. One finding per file regardless of how many unmatched braces it contains
    // — enough to point the user at the file without flooding them with duplicate findings.
    private static bool HasUnmatchedOpenBrace(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var pos = 0;
        while (true)
        {
            var open = text.IndexOf("{{", pos, StringComparison.Ordinal);
            if (open < 0) return false;
            var close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) return true;
            pos = close + 2;
        }
    }

    // Walks the whole JSON document looking for any "Extensions" object property at any depth
    // (table-level, column-level, index-level, etc.) and collects the leaf names it would produce
    // as tokens — mirrors Table.GetCustomTokens/ProcessJObject's own recursive dotted-name
    // construction, but only needs the resulting KEY names, not resolved values.
    internal static IEnumerable<string> FindExtensionsTokenNames(JToken node)
    {
        switch (node)
        {
            case JObject obj:
                foreach (var prop in obj.Properties())
                {
                    if (prop.Name.Equals("Extensions", StringComparison.OrdinalIgnoreCase) && prop.Value is JObject extObj)
                    {
                        foreach (var name in CollectNames(extObj, ""))
                            yield return name;
                    }
                    else
                    {
                        foreach (var name in FindExtensionsTokenNames(prop.Value))
                            yield return name;
                    }
                }
                break;
            case JArray arr:
                foreach (var item in arr)
                foreach (var name in FindExtensionsTokenNames(item))
                    yield return name;
                break;
        }
    }

    private static IEnumerable<string> CollectNames(JObject obj, string baseName)
    {
        foreach (var prop in obj.Properties())
        {
            if (prop.Value is JObject nested)
            {
                foreach (var name in CollectNames(nested, $"{baseName}{prop.Name}."))
                    yield return name;
            }
            else
            {
                yield return $"{baseName}{prop.Name}";
            }
        }
    }
}
