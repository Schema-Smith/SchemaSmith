// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// The custom-property tokens of a table, indexed-view or materialized-view file, resolved per object the way the deploy
/// resolves them (<c>Table.ResolveScriptTokensInTableComponentScripts</c>, and the view twins in <c>Template.Load</c>):
/// the script tokens that are not query tokens, then the owning table's or view's names with their prefix, then the
/// component's own names bare. The first entry whose name matches wins, without case. Only the fields the deploy
/// substitutes are read.
/// <list type="bullet">
/// <item><c>SS-TOK-006</c>: a token that resolves to nothing on its object, though SS-TOK-001 counts it as defined
/// somewhere. The deploy refuses it in a ShouldApplyExpression, and leaves it as written anywhere else.</item>
/// <item><c>SS-TOK-007</c>: two entries in one object's list share a name, so the first silently wins.</item>
/// <item><c>SS-TOK-008</c>: a property no token can reach, because a reference to it would not parse as one token.</item>
/// </list>
/// </summary>
public sealed class CustomPropertyTokenCheck : ISchemaCheck
{
    private const string ElsewhereCode = "SS-TOK-006";
    private const string CollisionCode = "SS-TOK-007";
    private const string UnreachableCode = "SS-TOK-008";
    private const string Category = "Token";

    // Resolved after load (SchemaName per iteration, the version tokens per target), so present in every object's scope.
    private static readonly HashSet<string> LaterTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "SchemaName", "ServerMajorVersion", "CompatibilityLevel"
    };

    private const string Gate = "ShouldApplyExpression";
    private const string RootKey = "";

    // Where the deploy substitutes custom-property tokens, by component (the root's own key is ""), exactly as the
    // TableTokenReplace calls in Table, SqlServerTable, PostgreSqlTable, MySqlTable and Template.Load do. A component or
    // field not listed is never substituted, so it is not read.
    private static Dictionary<string, string[]> SubstitutedFields(Platform platform, string prefix)
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { [RootKey] = [Gate] };
        if (prefix == "IndexedView.") { map["Indexes"] = [Gate]; return map; }
        if (prefix == "MaterializedView.") { map["Indexes"] = [Gate, "FilterExpression"]; return map; }

        map["CheckConstraints"] = [Gate, "Expression"];
        map["ForeignKeys"] = [Gate];
        switch (platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                map["Columns"] = [Gate, "Default", "CheckExpression", "ComputedExpression"];
                map["Indexes"] = [Gate, "FilterExpression"];
                map["XmlIndexes"] = [Gate];
                map["SpatialIndexes"] = [Gate];
                map["JsonIndexes"] = [Gate];
                map["Statistics"] = [Gate, "FilterExpression"];
                map["FullTextIndex"] = [Gate];
                map["EdgeConstraints"] = [Gate];
                break;
            case Platform.PostgreSQL:
                map["Columns"] = [Gate, "Default", "GenerationExpression", "CheckExpression"];
                map["Indexes"] = [Gate, "FilterExpression"];
                map["Statistics"] = [Gate];
                map["ExcludeConstraints"] = [Gate, "FilterExpression"];
                map["Policies"] = [Gate, "UsingExpression", "WithCheckExpression"];
                break;
            default:
                // A MariaDB column also declares a CheckExpression; a MySQL column has none.
                map["Columns"] = platform == Platform.MariaDb ? [Gate, "Default", "GenerationExpression", "CheckExpression"] : [Gate, "Default", "GenerationExpression"];
                map["Indexes"] = [Gate];
                map["FullTextIndexes"] = [Gate];
                break;
        }
        return map;
    }

    /// <summary>A script token in the list an object resolves against, and where it is given ("the script token 'X' in Product.json").</summary>
    public sealed record ScriptToken(string Name, string Source);

    /// <summary>
    /// What one object's tokens are resolved against: the platform, the script tokens in the order the deploy builds them
    /// (query tokens set aside, see <see cref="ScriptTokensFor"/>), the query-token names, and every name defined somewhere
    /// in the package with where (see <see cref="DefinedNames"/>).
    /// </summary>
    public sealed record ObjectTokenContext(Platform Platform, IReadOnlyList<ScriptToken> ScriptTokens, IReadOnlyCollection<string> QueryTokens,
        IReadOnlyDictionary<string, string> DefinedElsewhere);

    /// <summary>The prefix a table, indexed-view or materialized-view object's own names take: "Table.", "IndexedView." or "MaterializedView.".</summary>
    public static readonly IReadOnlyList<string> ObjectPrefixes = ["Table.", "IndexedView.", "MaterializedView."];

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var dir = ProductDirectoryWrapper.GetFromFactory();
        var file = ProductFileWrapper.GetFromFactory();
        if (!dir.Exists(ctx.PackagePath)) return [];

        var objectFiles = new List<(string Path, JObject Root, string Prefix)>();
        var packageFiles = new List<(string Location, JObject Json, bool HoldsScriptTokens)>();
        foreach (var path in dir.GetFiles(ctx.PackagePath, "*.json", SearchOption.AllDirectories))
        {
            if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".json-schemas")) continue;
            if (Parse(file, path) is not { } root) continue;
            packageFiles.Add((path, root, HoldsScriptTokens(ctx.PackagePath, path)));
            if (ObjectPrefixFor(ctx.PackagePath, path) is { } objectPrefix) objectFiles.Add((path, root, objectPrefix));
        }

        var definedSomewhere = DefinedNames(packageFiles);
        var scriptTokenCache = new Dictionary<string, (IReadOnlyList<ScriptToken> InScope, IReadOnlyCollection<string> Query)>(StringComparer.OrdinalIgnoreCase);
        var platform = ctx.Product?.Platform ?? ctx.Platform;
        var findings = new List<Finding>();
        foreach (var (path, root, prefix) in objectFiles)
        {
            var (scriptTokens, queryTokens) = ScriptTokensOf(ctx.PackagePath, path, file, scriptTokenCache);
            findings.AddRange(CheckObject(root, prefix, path, new ObjectTokenContext(platform, scriptTokens, queryTokens, definedSomewhere)));
        }
        return findings;
    }

    /// <summary>
    /// SS-TOK-006, -007 and -008 for one table, indexed-view or materialized-view object, exactly as <see cref="Run"/> reports
    /// them for that object's file. Needs no file system. <paramref name="prefix"/> is one of <see cref="ObjectPrefixes"/>;
    /// <paramref name="location"/> is what each finding's Location carries (the file path in Run). A name defined in the same
    /// file is recognised by <paramref name="location"/> matching the location <see cref="DefinedNames"/> recorded for it.
    /// </summary>
    public static IReadOnlyList<Finding> CheckObject(JObject json, string prefix, string location, ObjectTokenContext context)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(context);
        if (context.ScriptTokens == null || context.QueryTokens == null || context.DefinedElsewhere == null)
            throw new ArgumentException("ScriptTokens, QueryTokens and DefinedElsewhere must all be set (empty is fine).", nameof(context));
        if (!ObjectPrefixes.Contains(prefix)) throw new ArgumentException($"'{prefix}' is not one of {string.Join(", ", ObjectPrefixes)}.", nameof(prefix));
        var path = location ?? "";
        var root = json;
        var scriptTokens = context.ScriptTokens.ToList();
        var queryTokens = context.QueryTokens.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Names are matched without case; a dictionary that matches with case is copied, the first spelling of a name kept.
        var definedSomewhere = context.DefinedElsewhere is Dictionary<string, string> d && d.Comparer.Equals(StringComparer.OrdinalIgnoreCase)
            ? d
            : CaseInsensitive(context.DefinedElsewhere);
        var findings = new List<Finding>();
        var fields = SubstitutedFields(context.Platform, prefix);
        var objectName = Get(root, "Name") is JValue { Value: string name } ? name : Path.GetFileNameWithoutExtension(path);
        var rootNames = Paths(Get(root, "Extensions")).ToList();

        foreach (var (token, display) in rootNames)
        {
            if (!Reachable(token))
                findings.Add(Unreachable(path, objectName, display, token, ""));
            else if (!Reachable(prefix + token))
                findings.Add(Unreachable(path, objectName, display, prefix + token,
                    prefix == "Table." ? " The table's own gate can still read it bare; no component can." : ""));
        }

        // A table's own gate reads its names bare; a view's reads them only with its prefix.
        var rootScope = scriptTokens
            .Concat(rootNames.Select(n => new ScriptToken(prefix == "Table." ? n.Token : prefix + n.Token, $"{objectName} Extensions '{n.Display}'")))
            .ToList();
        findings.AddRange(Collisions(path, objectName, rootScope, 0));
        findings.AddRange(Unresolved(path, objectName, "", root, fields[RootKey], rootScope, definedSomewhere, queryTokens));

        var inherited = rootNames.Select(n => new ScriptToken(prefix + n.Token, $"{objectName} Extensions '{n.Display}'")).ToList();
        foreach (var (key, componentLocation, component) in Components(root, fields))
        {
            var ownNames = Paths(Get(component, "Extensions")).ToList();
            var componentName = $"{objectName} {componentLocation}";
            foreach (var (token, display) in ownNames.Where(n => !Reachable(n.Token)))
                findings.Add(Unreachable(path, componentName, display, token, ""));
            var scope = scriptTokens.Concat(inherited)
                .Concat(ownNames.Select(n => new ScriptToken(n.Token, $"{componentName} Extensions '{n.Display}'"))).ToList();
            // The script tokens and the object's own names were compared once, above.
            findings.AddRange(Collisions(path, componentName, scope, scriptTokens.Count + inherited.Count));
            findings.AddRange(Unresolved(path, componentName, componentLocation, component, fields[key], scope, definedSomewhere, queryTokens));
        }
        return findings;
    }

    // A reference is the text between {{ and the next }}, kept when it is under 100 characters and on one line
    // (TokenHelper.GetTokensFromString), so a name holding a newline or }}, ending in }, or that long, is never read whole.
    /// <summary>Whether a custom property of this name (in the form it is read) can be reached by a token.</summary>
    public static bool Reachable(string tokenName) =>
        tokenName != null && tokenName.Length < 100 && !tokenName.Contains('\n') && !tokenName.Contains("}}") && !tokenName.EndsWith('}');

    private static Finding Unreachable(string path, string owner, string display, string form, string note) =>
        new(Severity.Warning, UnreachableCode, Category, path,
            $"{owner}: custom property '{Escape(display)}' cannot be reached by a token: '{{{{{Escape(form)}}}}}' does not read as one token " +
            $"(a token is under 100 characters, on one line, and holds no '}}}}' and no closing '}}').{note} Rename it.");

    // Entries from index `from` on are compared with everything before them; the first entry of a name is the one a deploy uses.
    private static IEnumerable<Finding> Collisions(string path, string owner, List<ScriptToken> scope, int from)
    {
        var first = new Dictionary<string, ScriptToken>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < scope.Count; i++)
        {
            if (first.TryGetValue(scope[i].Name, out var winner))
            {
                if (i >= from)
                    yield return new Finding(Severity.Warning, CollisionCode, Category, path,
                        $"{owner}: '{{{{{Escape(scope[i].Name)}}}}}' is given by both {winner.Source} and {scope[i].Source} (names are matched " +
                        $"without case); a deploy uses {winner.Source}. Rename one.");
                continue;
            }
            first[scope[i].Name] = scope[i];
        }
    }

    private static IEnumerable<Finding> Unresolved(string path, string owner, string location, JObject obj, string[] fields, List<ScriptToken> scope,
        Dictionary<string, string> definedSomewhere, HashSet<string> queryTokens)
    {
        var resolves = new HashSet<string>(scope.Select(e => e.Name).Concat(LaterTokens), StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.Properties())
        {
            if (prop.Value.Type != JTokenType.String || !fields.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)) continue;
            var gate = prop.Name.Equals(Gate, StringComparison.OrdinalIgnoreCase);
            foreach (var token in TokenHelper.GetTokensFromString((string)prop.Value))
            {
                if (resolves.Contains(token) || !definedSomewhere.TryGetValue(token, out var where) || !reported.Add(token)) continue;
                var field = location.Length == 0 ? prop.Name : $"{location}.{prop.Name}";
                var refused = gate && UnresolvedGateTokens.IsToken(token);
                var consequence = refused ? "A deploy refuses the package."
                    : gate ? "The deploy leaves the text as written, so the gate reads as false and what it gates is not declared."
                    : "The deploy leaves the text as written, and the expression reaches the server that way.";
                var advice = queryTokens.Contains(token)
                    ? $"'{token}' is a query token, and query tokens reach scripts, never a table's or view's expressions. Use a plain " +
                      "script token or a custom property instead."
                    : string.Equals(where, path, StringComparison.OrdinalIgnoreCase)
                    ? "It is a property of this file at another level: a table's or view's own property is read with its prefix " +
                      "(Table., IndexedView., MaterializedView.) from a component, and bare only in a table's own gate; a component's own " +
                      "property is read bare, in that component only. Correct the prefix or move the property."
                    : $"'{token}' is given in {where}, not here. Declare it here (an empty value is enough) or correct the name.";
                yield return new Finding(refused ? Severity.Error : Severity.Warning, ElsewhereCode, Category, path,
                    $"{owner}: '{{{{{token}}}}}' in {field} has no value on this object. {advice} {consequence}");
            }
        }
    }

    // The components whose fields the deploy substitutes, each reading its own Extensions bare: every object in a listed array
    // below the root, and a listed object (a SQL Server full-text index declared as one object, or each variant in its array).
    private static IEnumerable<(string Key, string Location, JObject Component)> Components(JObject root, Dictionary<string, string[]> fields)
    {
        foreach (var prop in root.Properties().Where(p => p.Name.Length > 0 && fields.ContainsKey(p.Name)))
        {
            if (prop.Value is JArray array)
                for (var i = 0; i < array.Count; i++)
                    if (array[i] is JObject item)
                        yield return (prop.Name, $"{prop.Name}[{i}] {Label(item)}".TrimEnd(), item);
            if (prop.Value is JObject child)
                yield return (prop.Name, prop.Name, child);
        }
    }

    private static string Label(JObject item) => Get(item, "Name") is JValue { Value: string name } ? $"'{name}'" : "";

    // The deploy reads package JSON without regard to the case of a key.
    private static JToken Get(JObject obj, string key) => obj.GetValue(key, StringComparison.OrdinalIgnoreCase);

    // The names an Extensions block gives, flattened as Table.GetCustomTokens flattens them, in file order.
    /// <summary>The token names an Extensions block gives, flattened as the deploy flattens them, in file order.</summary>
    public static IReadOnlyList<string> Names(JToken extensions) => Paths(extensions).Select(p => p.Token).ToList();

    // Each name with the path it was written at: a nested one reads "a > b", so it is told from a flat "a.b".
    private static IEnumerable<(string Token, string Display)> Paths(JToken extensions, string baseName = "", string baseDisplay = "")
    {
        if (extensions is not JObject obj) yield break;
        foreach (var prop in obj.Properties())
        {
            if (prop.Value.Type == JTokenType.Object)
                foreach (var nested in Paths(prop.Value, $"{baseName}{prop.Name}.", $"{baseDisplay}{prop.Name} > "))
                    yield return nested;
            else
                yield return (baseName + prop.Name, baseDisplay + prop.Name);
        }
    }

    // The script tokens an object file resolves against: its template's (the nearest Template.json above it) and the product's.
    private static (IReadOnlyList<ScriptToken> InScope, IReadOnlyCollection<string> Query) ScriptTokensOf(string packagePath, string objectFile, IFile file,
        Dictionary<string, (IReadOnlyList<ScriptToken>, IReadOnlyCollection<string>)> cache)
    {
        var folder = Path.GetDirectoryName(objectFile) ?? packagePath;
        if (cache.TryGetValue(folder, out var cached)) return cached;

        var templateFile = TemplateFileFor(packagePath, objectFile, file.Exists);
        var productFile = Path.Join(packagePath, "Product.json");
        var result = ScriptTokensFor(templateFile != null ? Parse(file, templateFile) : null, file.Exists(productFile) ? Parse(file, productFile) : null);
        cache[folder] = result;
        return result;
    }

    /// <summary>
    /// The script tokens an object resolves against, as Template.Load builds the list: the template's over the product's
    /// (ProductName among them; a name both give is the template's), then TemplateName. Query tokens are set aside after that
    /// merge -- they reach scripts, never a table's or view's expressions -- so a template's query token hides the product's
    /// plain token of that name too; their names come back as Query. Either document may be null.
    /// </summary>
    public static (IReadOnlyList<ScriptToken> InScope, IReadOnlyCollection<string> Query) ScriptTokensFor(JObject template, JObject product)
    {
        var merged = new List<(ScriptToken Token, bool Query)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(JObject json, string label)
        {
            if (json == null || Get(json, "ScriptTokens") is not JObject tokens) return;
            foreach (var p in tokens.Properties().Where(p => seen.Add(p.Name)))
            {
                var value = p.Value.Type == JTokenType.String ? (string)p.Value : "";
                var query = value.StartsWith("<*Query*>", StringComparison.OrdinalIgnoreCase) || value.StartsWith("<*QueryFile*>", StringComparison.OrdinalIgnoreCase);
                merged.Add((new ScriptToken(p.Name, $"the script token '{p.Name}' in {label}"), query));
            }
        }
        Add(template, "Template.json");
        Add(product, "Product.json");
        foreach (var builtIn in new[] { "ProductName", "TemplateName" }.Where(seen.Add))
            merged.Add((new ScriptToken(builtIn, $"the built-in {builtIn}"), false));

        return (merged.Where(m => !m.Query).Select(m => m.Token).ToList(),
            merged.Where(m => m.Query).Select(m => m.Token.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every name SS-TOK-001 counts as defined, with the location of the first document, in the order given, that defines it:
    /// each Extensions name anywhere in a document, in every form (bare and with each object prefix), and, where
    /// <c>HoldsScriptTokens</c> is set, each ScriptTokens key, query tokens included. Run passes every package JSON file
    /// outside .json-schemas in directory-listing order, with <c>HoldsScriptTokens</c> set where <see cref="HoldsScriptTokens"/>
    /// says so; a name two documents define reports whichever comes first. Matched without case.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DefinedNames(IEnumerable<(string Location, JObject Json, bool HoldsScriptTokens)> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var defined = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (location, json, holdsScriptTokens) in documents)
        {
            if (json == null) continue;
            foreach (var name in TokenCheck.FindExtensionsTokenNames(json))
            foreach (var prefix in TokenCheck.ExtensionsPrefixes)
                defined.TryAdd(prefix + name, location ?? "");
            if (holdsScriptTokens && Get(json, "ScriptTokens") is JObject tokens)
                foreach (var token in tokens.Properties())
                    defined.TryAdd(token.Name, location ?? "");
        }
        return defined;
    }

    /// <summary>
    /// The prefix a package file's object takes ("Table.", "IndexedView.", "MaterializedView."), or null when the file is
    /// not a table or view: decided by its nearest folder of a known kind (Tables, Indexed Views, Materialized Views), as Run decides it.
    /// </summary>
    public static string ObjectPrefixFor(string packagePath, string jsonFilePath) =>
        JsonSchemaCheck.MapFileToType(packagePath, jsonFilePath) switch
        {
            "tables" => "Table.",
            "indexedviews" => "IndexedView.",
            "materializedviews" => "MaterializedView.",
            _ => null
        };

    /// <summary>Whether a package file's ScriptTokens count (a Product.json or Template.json outside a component folder), as Run decides it.</summary>
    public static bool HoldsScriptTokens(string packagePath, string jsonFilePath) =>
        JsonSchemaCheck.MapFileToType(packagePath, jsonFilePath) is "products" or "templates";

    /// <summary>
    /// The Template.json an object file belongs to, as Run finds it: the nearest one in the file's folder or above, no higher
    /// than the package root; null when there is none. <paramref name="fileExists"/> answers for a path.
    /// </summary>
    public static string TemplateFileFor(string packagePath, string objectFile, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        for (var f = Path.GetDirectoryName(objectFile); f != null && f.Length >= packagePath.Length; f = Path.GetDirectoryName(f))
        {
            var candidate = Path.Join(f, "Template.json");
            if (fileExists(candidate)) return candidate;
        }
        return null;
    }

    private static Dictionary<string, string> CaseInsensitive(IReadOnlyDictionary<string, string> source)
    {
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, where) in source) copy.TryAdd(name, where);
        return copy;
    }

    private static JObject Parse(IFile file, string path)
    {
        try { return JObject.Parse(file.ReadAllText(path)); }
        catch (Newtonsoft.Json.JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string Escape(string name) => name.Replace("\r", "\\r").Replace("\n", "\\n");
}
