// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs;

/// <summary>
/// Where an extracted table should be written, and whether it is an ungated emit. <see cref="ExistingSchema"/> is the
/// <c>Schema</c> the matched file declares, as written, so a refresh can keep the file's form.
/// </summary>
public sealed record TableResolution(string WritePath, bool UngatedEmit, string ExistingSchema = "");

/// <summary>
/// Resolves the write target for an extracted table by CONTENT identity (Schema + Name) against the
/// existing files in a Tables/ folder, rather than by computed filename. When a logical table has a
/// variant SET on disk, the extracted shape is attributed to its active variant (gate evaluated
/// against the source) — refreshing that variant's file — or written to the bare canonical name as an
/// ungated emit when no single variant is active, so validation (SS-DUP-001) surfaces the drift.
/// The shared <see cref="ExtractionFileIndex"/> stays filename-keyed because it also indexes scripts.
/// </summary>
public sealed class TableFileResolver
{
    private readonly string _tablesDir;
    private readonly bool _isSchemaTemplate;
    private readonly Func<string, bool> _isVariantActive;
    private readonly Platform _platform;
    private readonly Dictionary<(string Schema, string Name), List<TableFileEntry>> _byIdentity = new(IdentityComparer.Instance);
    // The table each file holds, on disk before the run or written by it. Any disk may ignore case, so the names here do.
    private readonly Dictionary<string, (string Schema, string Name)> _holds = new(StringComparer.OrdinalIgnoreCase);

    private sealed record TableFileEntry(string Path, string Gate, string VariantName, string DeclaredSchema);

    public TableFileResolver(string tablesDir, Platform platform, bool isSchemaTemplate, Func<string, bool> isVariantActive)
    {
        _tablesDir = tablesDir;
        _isSchemaTemplate = isSchemaTemplate;
        _isVariantActive = isVariantActive;
        _platform = platform;

        var directory = DirectoryWrapper.GetFromFactory();
        if (!directory.Exists(tablesDir)) return;

        foreach (var path in directory.GetFiles(tablesDir, "*.json", SearchOption.AllDirectories))
        {
            Table table;
            try { table = JsonHelper.TableLoad(path, platform); }
            // Unreadable or invalid JSON is the loader's and --Validate's concern, not ours; anything else is a defect.
            catch (JsonException) { continue; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if (table == null || string.IsNullOrWhiteSpace(table.Name)) continue;

            // Schema-template files are schema-scrubbed on extraction, so identity is name-only there.
            // Identifiers load quoted ([dbo], `Widget`); normalize so they match the unquoted query.
            var declaredSchema = (table as IDeliverableTable)?.Schema ?? "";
            var key = (_isSchemaTemplate ? "" : IdentitySchema(declaredSchema), TableFileName.NormalizeIdentifier(table.Name));
            if (!_byIdentity.TryGetValue(key, out var entries))
                _byIdentity[key] = entries = new List<TableFileEntry>();
            entries.Add(new TableFileEntry(path, table.ShouldApplyExpression ?? "", table.VariantName ?? "", declaredSchema));
            _holds[path] = key;
        }
    }

    public TableResolution Resolve(string schema, string name)
    {
        // A bare (schema-less) canonical name is produced whenever the content carries no schema —
        // schema-template packages (scrubbed) OR a table whose schema is the platform default and is
        // therefore omitted from content (PostgreSQL public, MySQL no-schema). This mirrors the
        // SS-FILE-NAME-003 check, which derives its canonical name with the same empty-schema test,
        // so extraction output and validation agree by construction.
        var schemaLess = _isSchemaTemplate || string.IsNullOrEmpty(schema);
        var key = (_isSchemaTemplate ? "" : IdentitySchema(schema), TableFileName.NormalizeIdentifier(name));
        var matches = _byIdentity.TryGetValue(key, out var entries) ? entries : new List<TableFileEntry>();

        if (matches.Count == 0)
            return new TableResolution(FreeFileFor(key, TableFileName.Canonical(schema, name, "", schemaLess)), UngatedEmit: false);

        if (matches.Count == 1)
        {
            // A file named for the table in another case is renamed to match it (Paul, 2026-11-10). Writing the new spelling
            // over it would keep the old name on Windows and macOS and leave two files on Linux, so the old one goes first.
            var canonical = Path.Join(Path.GetDirectoryName(matches[0].Path) ?? _tablesDir, TableFileName.Canonical(schema, name, "", schemaLess));
            var existingName = Path.GetFileName(matches[0].Path);
            if (string.Equals(existingName, Path.GetFileName(canonical), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(existingName, Path.GetFileName(canonical), StringComparison.Ordinal))
            {
                FileWrapper.GetFromFactory().Delete(matches[0].Path);
                return new TableResolution(canonical, UngatedEmit: false, matches[0].DeclaredSchema);
            }
            return new TableResolution(matches[0].Path, UngatedEmit: false, matches[0].DeclaredSchema);
        }

        // Variant set: attribute the extracted shape to the active variant, or emit ungated.
        var decision = VariantAttribution.Decide(matches, e => e.Gate, _isVariantActive);
        return decision.Action == VariantAction.RefreshActive
            ? new TableResolution(matches[decision.ActiveIndex].Path, UngatedEmit: false, matches[decision.ActiveIndex].DeclaredSchema)
            : new TableResolution(Path.Join(_tablesDir, TableFileName.Canonical(schema, name, "", schemaLess)), UngatedEmit: true);
    }

    // A dot is legal in a name and also separates the names, so [a].[b.c] and [a.b].[c] come to one file name: the second
    // table is numbered, as a script whose name differs only in case from another's is.
    private string FreeFileFor((string Schema, string Name) table, string fileName)
    {
        var path = Path.Join(_tablesDir, fileName);
        var n = 1;
        while (_holds.TryGetValue(path, out var held) && !IdentityComparer.Instance.Equals(held, table))
            path = Path.Join(_tablesDir, ExtractionFileIndex.Suffixed(fileName, ++n));
        _holds[path] = table;
        return path;
    }

    /// <summary>
    /// Two tables whose names differ only in case would be written to one file, and one of them lost (on Windows and macOS
    /// the two files cannot coexist), so the extraction is refused, naming them, before anything is written.
    /// </summary>
    public static void RefuseCaseOnlyNames(IEnumerable<(string Schema, string Name)> tables, bool isSchemaTemplate)
    {
        var clashes = tables
            .GroupBy(t => (Schema: isSchemaTemplate ? "" : (t.Schema ?? "").ToLowerInvariant(), Name: t.Name.ToLowerInvariant()))
            .Where(g => g.Select(t => (isSchemaTemplate ? "" : t.Schema ?? "", t.Name)).Distinct().Count() > 1)
            .Select(g => string.Join(" and ", g.Select(t => string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}").Distinct(StringComparer.Ordinal)))
            .ToList();
        if (clashes.Count > 0)
            throw new RunFailedException("Tables whose names differ only in case cannot each have a file of their own: "
                                         + string.Join("; ", clashes) + ". Nothing was extracted. Rename one of each pair, or leave the pair out by listing the other objects in ObjectList, which ignores case.");
    }

    // PostgreSQL extraction omits the default schema from content, while a hand-written or demo package often
    // declares it. Both name the same table; keyed apart, a re-extract wrote a duplicate beside the original.
    private string IdentitySchema(string schema)
    {
        var normalized = TableFileName.NormalizeIdentifier(schema);
        return _platform.GetBasePlatform() == Platform.PostgreSQL
               && string.Equals(normalized, _platform.GetDefaultSchema(), StringComparison.Ordinal)
            ? ""
            : normalized;
    }

    private sealed class IdentityComparer : IEqualityComparer<(string Schema, string Name)>
    {
        public static readonly IdentityComparer Instance = new();

        public bool Equals((string Schema, string Name) a, (string Schema, string Name) b) =>
            string.Equals(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Schema, string Name) k) =>
            HashCode.Combine(k.Schema.ToLowerInvariant(), k.Name.ToLowerInvariant());
    }
}
