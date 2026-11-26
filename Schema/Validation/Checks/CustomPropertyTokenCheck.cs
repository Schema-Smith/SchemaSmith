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
/// somewhere. The deploy leaves it as written.</item>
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

    private sealed record Entry(string Name, string Source);

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var dir = ProductDirectoryWrapper.GetFromFactory();
        var file = ProductFileWrapper.GetFromFactory();
        if (!dir.Exists(ctx.PackagePath)) return [];

        var objectFiles = new List<(string Path, JObject Root, string Prefix)>();
        // What SS-TOK-001 counts as defined, and the first file that defines it: every Extensions name in every form, and
        // every script token, query tokens included.
        var definedSomewhere = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in dir.GetFiles(ctx.PackagePath, "*.json", SearchOption.AllDirectories))
        {
            if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".json-schemas")) continue;
            if (Parse(file, path) is not { } root) continue;
            foreach (var name in TokenCheck.FindExtensionsTokenNames(root))
            foreach (var prefix in TokenCheck.ExtensionsPrefixes)
                definedSomewhere.TryAdd(prefix + name, path);
            var type = JsonSchemaCheck.MapFileToType(ctx.PackagePath, path);
            if (type is "products" or "templates" && Get(root, "ScriptTokens") is JObject tokens)
                foreach (var token in tokens.Properties())
                    definedSomewhere.TryAdd(token.Name, path);
            var objectPrefix = type switch
            {
                "tables" => "Table.",
                "indexedviews" => "IndexedView.",
                "materializedviews" => "MaterializedView.",
                _ => null
            };
            if (objectPrefix != null) objectFiles.Add((path, root, objectPrefix));
        }

        var scriptTokenCache = new Dictionary<string, (List<Entry> InScope, HashSet<string> Query)>(StringComparer.OrdinalIgnoreCase);
        var platform = ctx.Product?.Platform ?? ctx.Platform;
        var findings = new List<Finding>();
        foreach (var (path, root, prefix) in objectFiles)
        {
            var (scriptTokens, queryTokens) = ScriptTokens(ctx.PackagePath, path, file, scriptTokenCache);
            var fields = SubstitutedFields(platform, prefix);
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
                .Concat(rootNames.Select(n => new Entry(prefix == "Table." ? n.Token : prefix + n.Token, $"{objectName} Extensions '{n.Display}'")))
                .ToList();
            findings.AddRange(Collisions(path, objectName, rootScope, 0));
            findings.AddRange(Unresolved(path, objectName, "", root, fields[RootKey], rootScope, definedSomewhere, queryTokens));

            var inherited = rootNames.Select(n => new Entry(prefix + n.Token, $"{objectName} Extensions '{n.Display}'")).ToList();
            foreach (var (key, location, component) in Components(root, fields))
            {
                var ownNames = Paths(Get(component, "Extensions")).ToList();
                var componentName = $"{objectName} {location}";
                foreach (var (token, display) in ownNames.Where(n => !Reachable(n.Token)))
                    findings.Add(Unreachable(path, componentName, display, token, ""));
                var scope = scriptTokens.Concat(inherited)
                    .Concat(ownNames.Select(n => new Entry(n.Token, $"{componentName} Extensions '{n.Display}'"))).ToList();
                // The script tokens and the object's own names were compared once, above.
                findings.AddRange(Collisions(path, componentName, scope, scriptTokens.Count + inherited.Count));
                findings.AddRange(Unresolved(path, componentName, location, component, fields[key], scope, definedSomewhere, queryTokens));
            }
        }
        return findings;
    }

    // A reference is the text between {{ and the next }}, kept when it is under 100 characters and on one line
    // (TokenHelper.GetTokensFromString), so a name holding a newline or }}, ending in }, or that long, is never read whole.
    internal static bool Reachable(string tokenName) =>
        tokenName.Length < 100 && !tokenName.Contains('\n') && !tokenName.Contains("}}") && !tokenName.EndsWith('}');

    private static Finding Unreachable(string path, string owner, string display, string form, string note) =>
        new(Severity.Warning, UnreachableCode, Category, path,
            $"{owner}: custom property '{Escape(display)}' cannot be reached by a token: '{{{{{Escape(form)}}}}}' does not read as one token " +
            $"(a token is under 100 characters, on one line, and holds no '}}}}' and no closing '}}').{note} Rename it.");

    // Entries from index `from` on are compared with everything before them; the first entry of a name is the one a deploy uses.
    private static IEnumerable<Finding> Collisions(string path, string owner, List<Entry> scope, int from)
    {
        var first = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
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

    private static IEnumerable<Finding> Unresolved(string path, string owner, string location, JObject obj, string[] fields, List<Entry> scope,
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
                var consequence = gate
                    ? "The deploy leaves the text as written, so the gate reads as false and what it gates is not declared."
                    : "The deploy leaves the text as written, and the expression reaches the server that way.";
                var advice = queryTokens.Contains(token)
                    ? $"'{token}' is a query token, and query tokens reach scripts, never a table's or view's expressions. Use a plain " +
                      "script token or a custom property instead."
                    : string.Equals(where, path, StringComparison.OrdinalIgnoreCase)
                    ? "It is a property of this file at another level: a table's or view's own property is read with its prefix " +
                      "(Table., IndexedView., MaterializedView.) from a component, and bare only in a table's own gate; a component's own " +
                      "property is read bare, in that component only. Correct the prefix or move the property."
                    : $"'{token}' is given in {where}, not here. Declare it here (an empty value is enough) or correct the name.";
                yield return new Finding(Severity.Warning, ElsewhereCode, Category, path,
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
    internal static IEnumerable<string> Names(JToken extensions) => Paths(extensions).Select(p => p.Token);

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

    // As Template.Load builds the list a table resolves against: the template's script tokens over the product's (ProductName
    // among them; a name both give is the template's), then TemplateName. Query tokens are set aside after that merge -- they
    // reach scripts, never the table payload -- so a template's query token hides the product's plain token of that name too.
    private static (List<Entry> InScope, HashSet<string> Query) ScriptTokens(string packagePath, string objectFile, IFile file,
        Dictionary<string, (List<Entry>, HashSet<string>)> cache)
    {
        var folder = Path.GetDirectoryName(objectFile) ?? packagePath;
        if (cache.TryGetValue(folder, out var cached)) return cached;

        var merged = new List<(Entry Entry, bool Query)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string templateFile = null;
        for (var f = folder; f != null && f.Length >= packagePath.Length; f = Path.GetDirectoryName(f))
        {
            var candidate = Path.Join(f, "Template.json");
            if (file.Exists(candidate)) { templateFile = candidate; break; }
        }
        void Add(string jsonFile, string label)
        {
            if (jsonFile == null || !file.Exists(jsonFile) || Parse(file, jsonFile) is not { } json || Get(json, "ScriptTokens") is not JObject tokens) return;
            foreach (var p in tokens.Properties().Where(p => seen.Add(p.Name)))
            {
                var value = p.Value.Type == JTokenType.String ? (string)p.Value : "";
                var query = value.StartsWith("<*Query*>", StringComparison.OrdinalIgnoreCase) || value.StartsWith("<*QueryFile*>", StringComparison.OrdinalIgnoreCase);
                merged.Add((new Entry(p.Name, $"the script token '{p.Name}' in {label}"), query));
            }
        }
        Add(templateFile, "Template.json");
        Add(Path.Join(packagePath, "Product.json"), "Product.json");
        foreach (var builtIn in new[] { "ProductName", "TemplateName" }.Where(seen.Add))
            merged.Add((new Entry(builtIn, $"the built-in {builtIn}"), false));

        var result = (merged.Where(m => !m.Query).Select(m => m.Entry).ToList(),
            merged.Where(m => m.Query).Select(m => m.Entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        cache[folder] = result;
        return result;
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
