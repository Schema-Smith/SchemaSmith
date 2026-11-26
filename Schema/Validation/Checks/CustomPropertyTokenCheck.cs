// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// The custom-property tokens of a table, indexed-view or materialized-view file, resolved per object the way the deploy
/// resolves them (<c>Table.ResolveScriptTokensInTableComponentScripts</c>, and the view twins in <c>Template.Load</c>):
/// script tokens first, then the owning table's or view's names with their prefix, then the component's own names bare.
/// The first entry whose name matches wins, without case.
/// <list type="bullet">
/// <item><c>SS-TOK-006</c>: a token that resolves to nothing on its object but names a property declared on another
/// object. The deploy leaves it as written, so a gate reads as false. SS-TOK-001, package-wide, cannot see it.</item>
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

    // Present for every table and view whatever the package declares; resolved at load or per target.
    private static readonly HashSet<string> ContextTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProductName", "TemplateName", "SchemaName", "ServerMajorVersion", "CompatibilityLevel", "repo_path", "BranchName"
    };

    private sealed record Entry(string Name, string Source);

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var dir = ProductDirectoryWrapper.GetFromFactory();
        var file = ProductFileWrapper.GetFromFactory();
        if (!dir.Exists(ctx.PackagePath)) return [];

        var objectFiles = new List<(string Path, JObject Root, string Prefix)>();
        foreach (var path in dir.GetFiles(ctx.PackagePath, "*.json", SearchOption.AllDirectories))
        {
            var prefix = JsonSchemaCheck.MapFileToType(ctx.PackagePath, path) switch
            {
                "tables" => "Table.",
                "indexedviews" => "IndexedView.",
                "materializedviews" => "MaterializedView.",
                _ => null
            };
            if (prefix == null || Parse(file, path) is not { } root) continue;
            objectFiles.Add((path, root, prefix));
        }

        // Every name an Extensions block gives, in every form, and the first file that gives it.
        var declaredSomewhere = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, root, prefix) in objectFiles)
        {
            foreach (var name in Names(root["Extensions"]))
            {
                declaredSomewhere.TryAdd(name, path);
                declaredSomewhere.TryAdd(prefix + name, path);
            }
            foreach (var (_, component) in Components(root))
            foreach (var name in Names(component["Extensions"]))
                declaredSomewhere.TryAdd(name, path);
        }

        var findings = new List<Finding>();
        foreach (var (path, root, prefix) in objectFiles)
        {
            var scriptTokens = ScriptTokens(ctx.PackagePath, path, dir, file);
            var objectName = (string)root["Name"] ?? Path.GetFileNameWithoutExtension(path);
            var rootNames = Paths(root["Extensions"]).ToList();

            foreach (var (name, display) in rootNames.Where(n => !Reachable(n.Token) || !Reachable(prefix + n.Token)))
                findings.Add(Unreachable(path, objectName, display, Reachable(name) ? prefix + name : name));

            // A table's own expressions read its names bare; a view's read them only with its prefix.
            var rootScope = scriptTokens
                .Concat(rootNames.Select(n => new Entry(prefix == "Table." ? n.Token : prefix + n.Token, $"{objectName} Extensions '{n.Display}'")))
                .ToList();
            findings.AddRange(Collisions(path, objectName, rootScope));
            findings.AddRange(Unresolved(path, objectName, "", root, rootScope, declaredSomewhere));

            var inherited = rootNames.Select(n => new Entry(prefix + n.Token, $"{objectName} Extensions '{n.Display}'")).ToList();
            foreach (var (location, component) in Components(root))
            {
                var ownNames = Paths(component["Extensions"]).ToList();
                var componentName = $"{objectName} {location}";
                foreach (var (name, display) in ownNames.Where(n => !Reachable(n.Token)))
                    findings.Add(Unreachable(path, componentName, display, name));
                var scope = scriptTokens.Concat(inherited)
                    .Concat(ownNames.Select(n => new Entry(n.Token, $"{componentName} Extensions '{n.Display}'"))).ToList();
                // The script tokens and the object's own names were compared once, above.
                findings.AddRange(Collisions(path, componentName, scope, skip: scriptTokens.Count + inherited.Count));
                findings.AddRange(Unresolved(path, componentName, location, component, scope, declaredSomewhere));
            }
        }
        return findings;
    }

    // A reference is the text between {{ and the next }}, kept when it is under 100 characters and on one line
    // (TokenHelper.GetTokensFromString), so a name holding a newline or }}, ending in }, or that long, is never read whole.
    internal static bool Reachable(string tokenName) =>
        tokenName.Length < 100 && !tokenName.Contains('\n') && !tokenName.Contains("}}") && !tokenName.EndsWith('}');

    private static Finding Unreachable(string path, string owner, string name, string form) =>
        new(Severity.Warning, UnreachableCode, Category, path,
            $"{owner}: custom property '{Escape(name)}' cannot be reached by a token: '{{{{{Escape(form)}}}}}' does not read as one token " +
            "(a token is under 100 characters, on one line, and holds no '}}' and no closing '}'). Rename it.");

    private static IEnumerable<Finding> Collisions(string path, string owner, List<Entry> scope, int skip = 0)
    {
        for (var i = Math.Max(skip, 1); i < scope.Count; i++)
        {
            var winner = scope.Take(i).FirstOrDefault(e => e.Name.Equals(scope[i].Name, StringComparison.OrdinalIgnoreCase));
            if (winner == null) continue;
            yield return new Finding(Severity.Warning, CollisionCode, Category, path,
                $"{owner}: '{{{{{Escape(scope[i].Name)}}}}}' is given by both {winner.Source} and {scope[i].Source} (names are matched without case); " +
                $"a deploy uses {winner.Source}. Rename one.");
        }
    }

    private static IEnumerable<Finding> Unresolved(string path, string owner, string location, JObject obj, List<Entry> scope,
        Dictionary<string, string> declaredSomewhere)
    {
        var resolves = new HashSet<string>(scope.Select(e => e.Name).Concat(ContextTokens), StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.Properties())
        {
            if (prop.Value.Type != JTokenType.String || prop.Name == "Extensions") continue;
            foreach (var token in TokenHelper.GetTokensFromString((string)prop.Value))
            {
                if (resolves.Contains(token) || !declaredSomewhere.TryGetValue(token, out var where) || !reported.Add(token)) continue;
                var field = location.Length == 0 ? prop.Name : $"{location}.{prop.Name}";
                yield return new Finding(Severity.Warning, ElsewhereCode, Category, path,
                    $"{owner}: '{{{{{token}}}}}' in {field} names no custom property of this object; '{token}' is declared in {where}. " +
                    "The deploy leaves the text as written, so a gate reads as false. Declare the property here (an empty value is enough) " +
                    "or correct the name.");
            }
        }
    }

    // The objects inside the file whose expressions read their own Extensions bare: every object in an array below the root,
    // and any object property of one of those (a full-text index variant). The root's own scalars belong to the root.
    private static IEnumerable<(string Location, JObject Component)> Components(JObject root)
    {
        foreach (var prop in root.Properties().Where(p => p.Name != "Extensions"))
        {
            if (prop.Value is JArray array)
                for (var i = 0; i < array.Count; i++)
                    if (array[i] is JObject item)
                        yield return ($"{prop.Name}[{i}] {Label(item)}".TrimEnd(), item);
            if (prop.Value is JObject child && child.Properties().Any(p => p.Value.Type == JTokenType.String))
                yield return (prop.Name, child);
        }
    }

    private static string Label(JObject item) => item["Name"] is JValue { Value: string name } ? $"'{name}'" : "";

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

    // The template's script tokens, then the product's, as the deploy builds the list.
    private static List<Entry> ScriptTokens(string packagePath, string objectFile, IDirectory dir, IFile file)
    {
        var entries = new List<Entry> { new("ProductName", "the built-in ProductName"), new("TemplateName", "the built-in TemplateName") };
        var folder = Path.GetDirectoryName(objectFile);
        while (folder != null && folder.Length >= packagePath.Length)
        {
            foreach (var name in new[] { "Template.json", "Product.json" })
            {
                var candidate = Path.Join(folder, name);
                if (!file.Exists(candidate) || Parse(file, candidate)?["ScriptTokens"] is not JObject tokens) continue;
                entries.AddRange(tokens.Properties().Select(p => new Entry(p.Name, $"the script token '{p.Name}' in {name}")));
            }
            folder = Path.GetDirectoryName(folder);
        }
        // Product.json and Template.json both declaring a name is a script-token question, not a custom property's.
        return entries.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    private static JObject Parse(IFile file, string path)
    {
        try { return JObject.Parse(file.ReadAllText(path)); }
        catch (Newtonsoft.Json.JsonException) { return null; }
        catch (IOException) { return null; }
    }

    private static string Escape(string name) => name.Replace("\r", "\\r").Replace("\n", "\\n");
}
