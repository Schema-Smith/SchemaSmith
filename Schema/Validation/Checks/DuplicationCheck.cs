// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.Delivery;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.Validation.Checks;

/// <summary>
/// Flags accidental same-name duplicates at every level (column, index, foreign key, check
/// constraint, platform-specific variant-bearing collections, table, and product-level template
/// order) while treating legitimate <c>ShouldApplyExpression</c>-gated variant sets as valid.
/// Mirrors the variant-set definition <see cref="Schema.Utility.ImportTableHelper"/> already uses
/// for re-import preservation (same-named entries, Count() > 1) so this check is consistent with
/// the rest of the codebase's understanding of "variant set."
/// <para>Static limitation: this check cannot verify that a group's gates are mutually
/// <em>exclusive</em> — that requires evaluating the predicates against a live database. Presence
/// of gating on every member is all a load-time check can verify.</para>
/// </summary>
public sealed class DuplicationCheck : ISchemaCheck
{
    private const string DuplicateCode = "SS-DUP-001";
    private const string MissingVariantNameCode = "SS-DUP-VAR-002";
    private const string TypeNameCode = "SS-DUP-003";
    private const string CaseCode = "SS-DUP-004";
    private const string Category = "Duplicate";

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var findings = new List<Finding>();

        foreach (var template in ctx.Templates)
        {
            foreach (var table in template.Tables)
                findings.AddRange(CheckTableLevels(template, table));
            var names = NameComparer(ctx.Platform);

            // Per-template: table-name collisions, keyed by schema-qualified identity so two
            // explicitly-different-schema tables sharing a bare name are not false positives.
            // Schema templates share the literal "{{SchemaName}}" token across every table, so
            // name collisions within one template are still caught.
            findings.AddRange(CheckNamedGroup(
                template.Tables,
                TableIdentity,
                t => t.ShouldApplyExpression,
                t => t.VariantName,
                "table",
                $"Template '{template.Name}'",
                names,
                CaseRule(ctx.Platform)));

            findings.AddRange(CheckModeledObjects(template, names, CaseRule(ctx.Platform)));
            if (ctx.Platform == Platform.PostgreSQL) findings.AddRange(CheckPostgreSqlTypeNames(template, names));
        }

        // Per-product: TemplateOrder has no gate concept — any repeated name is unconditionally
        // an error. Reused via the same generic helper by passing an always-blank gate, which
        // forces every group of size > 1 down the "not all gated" (Error) path.
        findings.AddRange(CheckNamedGroup(
            ctx.Product.TemplateOrder ?? new List<string>(),
            name => name,
            _ => "",
            _ => null,
            "template",
            $"Product '{ctx.Product.Name}' / TemplateOrder",
            StringComparer.OrdinalIgnoreCase));

        return findings;
    }

    private static IEnumerable<Finding> CheckTableLevels(Template template, Table table)
    {
        var location = $"Template '{template.Name}' / Table '{table.Name}'";
        var names = CoherenceCheck.NameComparer(table);
        var findings = new List<Finding>();
        // On MySQL and MariaDB these names never tell case apart, whatever the server's setting.
        var caseRule = table is SqlServerTable ? CaseRule(Platform.SqlServer) : null;

        findings.AddRange(CheckNamedGroup(table.Columns, c => c.Name, c => c.ShouldApplyExpression, c => c.VariantName, "column", location, names, caseRule));
        findings.AddRange(CheckNamedGroup(table.Indexes, i => i.Name, i => i.ShouldApplyExpression, i => i.VariantName, "index", location, names, caseRule));
        findings.AddRange(CheckNamedGroup(table.ForeignKeys, f => f.Name, f => f.ShouldApplyExpression, f => f.VariantName, "foreign key", location, names, caseRule));
        findings.AddRange(CheckNamedGroup(table.CheckConstraints, c => c.Name, c => c.ShouldApplyExpression, c => c.VariantName, "check constraint", location, names, caseRule));

        switch (table)
        {
            case SqlServerTable ssTable:
                findings.AddRange(CheckNamedGroup(ssTable.XmlIndexes, x => x.Name, x => x.ShouldApplyExpression, x => x.VariantName, "XML index", location, names, caseRule));
                findings.AddRange(CheckNamedGroup(ssTable.SpatialIndexes, x => x.Name, x => x.ShouldApplyExpression, x => x.VariantName, "spatial index", location, names, caseRule));
                findings.AddRange(CheckNamedGroup(ssTable.JsonIndexes, x => x.Name, x => x.ShouldApplyExpression, x => x.VariantName, "JSON index", location, names, caseRule));
                findings.AddRange(CheckNamedGroup(ssTable.Statistics, s => s.Name, s => s.ShouldApplyExpression, s => s.VariantName, "statistic", location, names, caseRule));
                // SqlServer FullTextIndex has no Name property (hand-authored conditional config —
                // see ImportTableHelper's own comment on the same limitation) — skipped, nothing to
                // group same-name entries on.
                break;
            case PostgreSqlTable pgTable:
                findings.AddRange(CheckNamedGroup(pgTable.Statistics, s => s.Name, s => s.ShouldApplyExpression, s => s.VariantName, "statistic", location, names, caseRule));
                findings.AddRange(CheckNamedGroup(pgTable.ExcludeConstraints, e => e.Name, e => e.ShouldApplyExpression, e => e.VariantName, "exclude constraint", location, names, caseRule));
                // #570: two that both apply fail the deploy with 42710.
                findings.AddRange(CheckNamedGroup(pgTable.Policies, p => p.Name, p => p.ShouldApplyExpression, p => p.VariantName, "policy", location, names, caseRule));
                break;
            case MySqlTable myTable:
                findings.AddRange(CheckNamedGroup(myTable.FullTextIndexes, f => f.Name, f => f.ShouldApplyExpression, f => f.VariantName, "full-text index", location, names, caseRule));
                break;
        }

        return findings;
    }

    // Declared objects outside Tables/ get the same rule. Their Schema is already resolved by load
    // (SchemaDefaultResolver), so an explicit "public" and an omitted schema are correctly one identity.
    private static IEnumerable<Finding> CheckModeledObjects(Template template, StringComparer names, string caseRule)
    {
        var location = $"Template '{template.Name}'";
        return CheckNamedGroup(template.EnumTypes, e => Qualified(e.Schema, e.Name), e => e.ShouldApplyExpression, e => e.VariantName, "enum type", location, names, caseRule)
            .Concat(CheckNamedGroup(template.DomainTypes, d => Qualified(d.Schema, d.Name), d => d.ShouldApplyExpression, d => d.VariantName, "domain type", location, names, caseRule))
            .Concat(CheckNamedGroup(template.Sequences, s => Qualified(s.Schema, s.Name), s => s.ShouldApplyExpression, s => s.VariantName, "sequence", location, names, caseRule))
            .Concat(CheckNamedGroup(template.MariaDbSequences, s => s.Name, s => s.ShouldApplyExpression, s => s.VariantName, "sequence", location, names, caseRule))
            .Concat(CheckNamedGroup(template.SqlServerSequences, s => Qualified(s.Schema, s.Name), s => s.ShouldApplyExpression, s => s.VariantName, "sequence", location, names, caseRule))
            .Concat(CheckNamedGroup(template.MaterializedViews, v => Qualified(v.Schema, v.Name), v => v.ShouldApplyExpression, v => v.VariantName, "materialized view", location, names, caseRule))
            .Concat(CheckNamedGroup(template.IndexedViews, v => Qualified(v.Schema, v.Name), v => v.ShouldApplyExpression, v => v.VariantName, "indexed view", location, names, caseRule))
            .Concat(CheckNamedGroup(template.Events, e => e.Name, e => e.ShouldApplyExpression, e => e.VariantName, "event", location, names));
    }

    // PostgreSQL holds two names per schema that different kinds share. A type name: each enum and domain type, and the row
    // type of every table and materialized view (and of a sequence on older versions: 12 gives one, 17 does not). A relation name: each table,
    // materialized view, sequence and index, an index's name being the schema's, not its table's. Two declarations that take
    // one of those names fail the deploy, in every schema a template deploys to: 42710 for a type, 42P07 for a relation.
    // Views and composite types, which take them too, are scripts, which this check does not read.
    private sealed record PgName(string Kind, string Name, string Gate, string Owner = null);

    private static IEnumerable<Finding> CheckPostgreSqlTypeNames(Template template, StringComparer names)
    {
        var location = $"Template '{template.Name}'";
        var enums = template.EnumTypes.Select(e => new PgName("enum type", Qualified(e.Schema, e.Name), e.ShouldApplyExpression));
        var domains = template.DomainTypes.Select(d => new PgName("domain type", Qualified(d.Schema, d.Name), d.ShouldApplyExpression));
        var tables = template.Tables.Select(t => new PgName("table", TableIdentity(t), t.ShouldApplyExpression)).ToList();
        var views = template.MaterializedViews.Select(v => new PgName("materialized view", Qualified(v.Schema, v.Name), v.ShouldApplyExpression)).ToList();
        var sequences = template.Sequences.Select(s => new PgName("sequence", Qualified(s.Schema, s.Name), s.ShouldApplyExpression)).ToList();
        var indexes = template.Tables.SelectMany(t => t.Indexes.Select(i => new PgName("index", Qualified((t as IDeliverableTable)?.Schema, i.Name),
                          i.ShouldApplyExpression ?? t.ShouldApplyExpression, t.Name)))
            .Concat(template.MaterializedViews.SelectMany(v => (v.Indexes ?? []).Select(i => new PgName("index", Qualified(v.Schema, i.Name),
                          i.ShouldApplyExpression ?? v.ShouldApplyExpression, v.Name))));

        foreach (var finding in Clashes(enums.Concat(domains).Concat(tables).Concat(views), "type", "42710", Severity.Error))
            yield return finding;
        foreach (var finding in Clashes(tables.Concat(views).Concat(sequences).Concat(indexes), "relation", "42P07", Severity.Error))
            yield return finding;
        foreach (var finding in Clashes(enums.Concat(domains).Concat(sequences), "type on the PostgreSQL versions where a sequence still has a row type (12 does, 17 does not)", "42710",
                     Severity.Warning, mustInclude: "sequence"))
            yield return finding;

        // A group clashes when it holds two kinds, or two indexes of different owners; two of one kind are SS-DUP-001's.
        IEnumerable<Finding> Clashes(IEnumerable<PgName> objects, string space, string error, Severity severity, string mustInclude = null)
        {
            foreach (var group in objects.Where(o => !string.IsNullOrWhiteSpace(o.Name)).GroupBy(o => o.Name, names))
            {
                var members = group.ToList();
                var kinds = members.Select(o => o.Kind).Distinct().ToList();
                var indexOwners = members.Where(o => o.Kind == "index").Select(o => o.Owner).Distinct(names).Count();
                if (kinds.Count < 2 && indexOwners < 2) continue;
                if (mustInclude != null && !kinds.Contains(mustInclude)) continue;
                if (members.All(o => !string.IsNullOrWhiteSpace(o.Gate))) continue;
                var named = members.Select(o => o.Owner == null ? $"the {o.Kind}" : $"the {o.Kind} on '{o.Owner}'").ToList();
                var what = string.Join(", ", named[..^1]) + " and " + named[^1];
                var quantity = named.Count == 2 ? "both" : "all";
                yield return new Finding(severity, TypeNameCode, Category, location,
                    $"{char.ToUpperInvariant(what[0])}{what[1..]} at {location} are {quantity} named '{group.Key}', and PostgreSQL holds that " +
                    $"name once per schema as a {space}: the second to be created fails with {error}. Rename one.");
            }
        }
    }

    // PostgreSQL deploys every name quoted, so names that differ only in case are two objects there (as CoherenceCheck
    // compares them); the other engines fold case.
    private static StringComparer NameComparer(Platform platform) =>
        platform == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    // What decides whether two names that differ only in case are one, where that is the database's or the server's to say.
    private static string CaseRule(Platform platform) => platform switch
    {
        Platform.SqlServer => "a database with a case-sensitive collation holds both; one with a case-insensitive collation reads them as one name",
        Platform.MySQL or Platform.MariaDb => "a server with lower_case_table_names 0 holds both; one with 1 or 2 reads them as one name",
        _ => null
    };

    // A blank name stays blank so CheckNamedGroup's blank-name filter still drops it.
    private static string Qualified(string schema, string name) =>
        string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(schema) ? name : $"{schema}.{name}";

    // IDeliverableTable.Schema is resolved uniformly across platforms (SchemaDefaultResolver fills
    // "dbo"/"public"/the "{{SchemaName}}" token; MySqlTable's explicit interface implementation
    // always returns null), so casting to the interface gives one schema-qualification path for
    // all three platforms instead of a per-platform switch.
    internal static string TableIdentity(Table table)
    {
        var schema = (table as IDeliverableTable)?.Schema;
        return string.IsNullOrEmpty(schema) ? table.Name : $"{schema}.{table.Name}";
    }

    /// <summary>
    /// Groups <paramref name="items"/> by <paramref name="name"/> (compared as the engine compares them, blank names
    /// ignored) and applies the ShouldApply-aware duplication rule to every group of size > 1:
    /// every member gated → valid variant set (warn if any lacks a VariantName label); any member
    /// ungated → accidental duplicate (Error).
    /// </summary>
    private static IEnumerable<Finding> CheckNamedGroup<T>(
        IEnumerable<T> items,
        Func<T, string> name,
        Func<T, string> gate,
        Func<T, string> variantName,
        string level,
        string location,
        StringComparer names,
        string caseRule = null)
    {
        var groups = items
            .Where(i => !string.IsNullOrWhiteSpace(name(i)))
            .GroupBy(i => name(i), names);

        foreach (var group in groups)
        {
            var members = group.ToList();
            if (members.Count <= 1) continue;

            var allGated = members.All(m => !string.IsNullOrWhiteSpace(gate(m)));
            var spellings = members.GroupBy(name, StringComparer.Ordinal).ToList();
            if (!allGated && caseRule != null && spellings.Count > 1
                && spellings.All(s => s.Count() == 1 || s.All(m => !string.IsNullOrWhiteSpace(gate(m)))))
            {
                yield return new Finding(Severity.Warning, CaseCode, Category, location,
                    $"The {level} names {string.Join(" and ", spellings.Select(s => $"'{s.Key}'"))} at {location} differ only in case: {caseRule}, and this package cannot be deployed there.");
                continue;
            }
            if (!allGated)
            {
                yield return new Finding(Severity.Error, DuplicateCode, Category, location,
                    $"Duplicate {level} name '{group.Key}' at {location} — {members.Count} entries share this name and at least one is not gated by ShouldApplyExpression.");
                continue;
            }

            if (members.Any(m => string.IsNullOrWhiteSpace(variantName(m))))
            {
                yield return new Finding(Severity.Warning, MissingVariantNameCode, Category, location,
                    $"Variant set '{group.Key}' ({level}) at {location} has {members.Count} gated entries but not all specify VariantName — label each for clarity.");
            }
        }
    }
}
