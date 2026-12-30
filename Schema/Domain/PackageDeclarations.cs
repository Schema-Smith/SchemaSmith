// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.Domain;

/// <summary>One declaration of an object in a template's JSON.</summary>
/// <param name="Kind">The kind, as a message names it.</param>
/// <param name="Owner">The declaration it is part of (a table, a view, a domain type), or null for one with a file of its own.
/// Two declarations are of one object only within one owner.</param>
/// <param name="OwnerLabel">The owner as a message names it; null without one.</param>
/// <param name="Schema">The schema of an object with a file of its own, where the engine has schemas.</param>
/// <param name="Name">The name as the catalog holds it; empty for a kind that has none, of which a table takes one.</param>
/// <param name="File">Relative to the package; null for a template not loaded from disk.</param>
/// <param name="Gates">Every ShouldApplyExpression that has to be true for it to apply: its owner's and its own.</param>
internal sealed record DeclaredObject(string Kind, object Owner, string OwnerLabel, string Schema, string Name, string File, IReadOnlyList<string> Gates);

/// <summary>
/// Every object a template's JSON declares, by kind, for a check that two declarations are not of one object. A new
/// list of named things in the domain model belongs here; PackageDeclarationsTests fails until it is.
/// </summary>
internal static class PackageDeclarations
{
    /// <summary>Follows the file of a check that a PostgreSQL column's CheckExpression makes.</summary>
    internal const string FromCheckExpression = " (CheckExpression of column ";

    public const string Table = "table";
    public const string Column = "column";
    public const string Index = "index";
    public const string ForeignKey = "foreign key";
    public const string CheckConstraint = "check constraint";
    public const string Statistic = "statistic";
    public const string XmlIndex = "XML index";
    public const string SpatialIndex = "spatial index";
    public const string JsonIndex = "JSON index";
    public const string EdgeConstraint = "edge constraint";
    public const string FullTextIndex = "full-text index";
    public const string ExcludeConstraint = "exclude constraint";
    public const string Policy = "policy";
    public const string Period = "period";
    public const string IndexedView = "indexed view";
    public const string IndexedViewIndex = "indexed view index";
    public const string MaterializedView = "materialized view";
    public const string MaterializedViewIndex = "materialized view index";
    public const string EnumType = "enum type";
    public const string DomainType = "domain type";
    public const string DomainCheck = "domain check constraint";
    public const string Sequence = "sequence";
    public const string Event = "event";

    private static readonly string[] EveryEngine = [Table, Column, Index, ForeignKey, CheckConstraint];

    /// <summary>The kinds the package format declares for <paramref name="platform"/>.</summary>
    public static IReadOnlyList<string> Kinds(Platform platform) => platform switch
    {
        Platform.SqlServer => [.. EveryEngine, Statistic, XmlIndex, SpatialIndex, JsonIndex, EdgeConstraint, FullTextIndex, IndexedView, IndexedViewIndex, Sequence],
        Platform.PostgreSQL => [.. EveryEngine, Statistic, ExcludeConstraint, Policy, EnumType, DomainType, DomainCheck, MaterializedView, MaterializedViewIndex, Sequence],
        Platform.MariaDb => [.. EveryEngine, FullTextIndex, Event, Period, Sequence],
        _ => [.. EveryEngine, FullTextIndex, Event]
    };

    /// <summary>The kinds a run that quenches only a template's indexes works on.</summary>
    public static readonly IReadOnlyCollection<string> TableIndexKinds = [Index, XmlIndex, SpatialIndex, JsonIndex, FullTextIndex];

    /// <summary>The tables and what they hold.</summary>
    public static IEnumerable<DeclaredObject> InTables(Template template) => template.Tables.SelectMany(t => InTable(template, t));

    /// <summary>The objects declared outside the Tables folder.</summary>
    public static IEnumerable<DeclaredObject> OutsideTables(Template template)
    {
        var enums = template.EnumTypes.Select(e => TopLevel(EnumType, e, e.Schema, e.Name, e.ShouldApplyExpression));
        var domains = template.DomainTypes.SelectMany(d => Owner(TopLevel(DomainType, d, d.Schema, d.Name, d.ShouldApplyExpression), d,
            (d.CheckConstraints ?? []).Select(c => (DomainCheck, c.Name, (string)null))));
        var sequences = template.Sequences.Select(s => TopLevel(Sequence, s, s.Schema, s.Name, s.ShouldApplyExpression))
            .Concat(template.SqlServerSequences.Select(s => TopLevel(Sequence, s, s.Schema, s.Name, s.ShouldApplyExpression)))
            .Concat(template.MariaDbSequences.Select(s => TopLevel(Sequence, s, null, s.Name, s.ShouldApplyExpression)));
        var materializedViews = template.MaterializedViews.SelectMany(v => Owner(TopLevel(MaterializedView, v, v.Schema, v.Name, v.ShouldApplyExpression), v,
            (v.Indexes ?? []).Select(i => (MaterializedViewIndex, i.Name, i.ShouldApplyExpression))));
        var indexedViews = template.IndexedViews.SelectMany(v => Owner(TopLevel(IndexedView, v, v.Schema, v.Name, v.ShouldApplyExpression), v,
            (v.Indexes ?? []).Select(i => (IndexedViewIndex, i.Name, i.ShouldApplyExpression))));
        var events = template.Events.Select(e => TopLevel(Event, e, null, e.Name, e.ShouldApplyExpression));
        return enums.Concat(domains).Concat(sequences).Concat(materializedViews).Concat(indexedViews).Concat(events);

        DeclaredObject TopLevel(string kind, object declaration, string schema, string name, string gate) =>
            new(kind, null, null, Plain(schema), Plain(name), template.FileRelativeToPackage(declaration), Gates(gate));
    }

    public static DeclaredObject OfTable(Template template, Table table) =>
        new(Table, null, null, Plain((table as IDeliverableTable)?.Schema), Plain(table.Name),
            template.FileRelativeToPackage(table), Gates(table.ShouldApplyExpression));

    private static IEnumerable<DeclaredObject> InTable(Template template, Table table)
    {
        var self = OfTable(template, table);
        var parts = (table.Columns ?? []).Select(c => (Column, c.Name, c.ShouldApplyExpression))
            .Concat((table.Indexes ?? []).Select(i => (Index, i.Name, i.ShouldApplyExpression)))
            .Concat((table.ForeignKeys ?? []).Select(f => (ForeignKey, f.Name, f.ShouldApplyExpression)))
            .Concat((table.CheckConstraints ?? []).Select(c => (CheckConstraint, c.Name, c.ShouldApplyExpression)));
        parts = table switch
        {
            SqlServerTable t => parts.Concat((t.Statistics ?? []).Select(s => (Statistic, s.Name, s.ShouldApplyExpression)))
                .Concat((t.XmlIndexes ?? []).Select(x => (XmlIndex, x.Name, x.ShouldApplyExpression)))
                .Concat((t.SpatialIndexes ?? []).Select(x => (SpatialIndex, x.Name, x.ShouldApplyExpression)))
                .Concat((t.JsonIndexes ?? []).Select(x => (JsonIndex, x.Name, x.ShouldApplyExpression)))
                .Concat((t.EdgeConstraints ?? []).Select(e => (EdgeConstraint, e.Name, e.ShouldApplyExpression)))
                .Concat((t.FullTextIndex ?? []).Select(f => (FullTextIndex, "", f.ShouldApplyExpression))),
            PostgreSqlTable t => parts.Concat((t.Statistics ?? []).Select(s => (Statistic, s.Name, s.ShouldApplyExpression)))
                .Concat((t.ExcludeConstraints ?? []).Select(e => (ExcludeConstraint, e.Name, e.ShouldApplyExpression)))
                .Concat((t.Policies ?? []).Select(p => (Policy, p.Name, p.ShouldApplyExpression))),
            MySqlTable t => parts.Concat((t.FullTextIndexes ?? []).Select(f => (FullTextIndex, f.Name, f.ShouldApplyExpression)))
                .Concat(((t as MariaDbTable)?.Periods ?? []).Select(p => (Period, p.Name, (string)null))),
            _ => parts
        };
        var declared = Owner(self, table, parts);
        return table is PostgreSqlTable
            ? declared.Concat(ColumnChecks(table).SelectMany(c => Owner(self, table, [(CheckConstraint, c.Name, c.Column.ShouldApplyExpression)]).Skip(1)
                .Select(d => d with { File = $"{d.File}{FromCheckExpression}'{Plain(c.Column.Name)}')" })))
            : declared;
    }

    /// <summary>On PostgreSQL a column's CheckExpression is a check of the table's, under a name the deploy makes from the two.</summary>
    public static IEnumerable<(string Name, PostgreSqlColumn Column)> ColumnChecks(Table table) =>
        (table.Columns ?? []).OfType<PostgreSqlColumn>().Where(c => !string.IsNullOrWhiteSpace(c.CheckExpression))
            .Select(c => ($"CK_{Plain(table.Name)}_{Plain(c.Name)}", c));

    private static IEnumerable<DeclaredObject> Owner(DeclaredObject self, object declaration, IEnumerable<(string Kind, string Name, string Gate)> parts)
    {
        var label = $"{self.Kind} {(string.IsNullOrEmpty(self.Schema) ? "" : self.Schema + ".")}{self.Name}";
        return new[] { self }.Concat(parts.Select(p => new DeclaredObject(p.Kind, declaration, label, null, Plain(p.Name), self.File, [.. self.Gates, .. Gates(p.Gate)])));
    }

    private static IReadOnlyList<string> Gates(string gate) => string.IsNullOrWhiteSpace(gate) ? [] : [gate];

    // As the catalog holds it: one level of the engine's quoting undone.
    public static string Plain(string name)
    {
        var text = TableVisibilityCheck.Unquote(name) ?? "";
        return text.Length > 1 && text[0] == '`' && text[^1] == '`' ? text[1..^1].Replace("``", "`") : text;
    }
}
