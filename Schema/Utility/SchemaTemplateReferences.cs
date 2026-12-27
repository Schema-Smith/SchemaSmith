// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.Utility;

/// <summary>
/// A reference in a rewritten expression that names no schema, so it cannot be told apart from a shared object.
/// <see cref="Label"/> names the property as SchemaTongs' audit prints it (<c>Column.ComputedExpression 'Total'</c>),
/// <see cref="Path"/> locates it in the object (<c>Columns[Total].ComputedExpression</c>), and <see cref="Lines"/> holds
/// the text of each line of the expression that has one.
/// </summary>
public sealed record UnqualifiedSchemaReference(string Label, string Path, IReadOnlyList<string> Lines);

/// <summary>
/// Turns an object read from one tenant schema into the schema template's form: every reference to that schema, in
/// every place a table, domain type, materialized view, indexed view or module body names it, becomes the
/// <c>{{SchemaName}}</c> token the deploy replaces with each tenant's name. The token is written quoted as the engine
/// quotes a name (<see cref="Token"/>), so a tenant whose name needs quoting deploys.
/// <para>
/// The engine's own rules decide what is the source schema: on SQL Server a name in any case (as spelled where the database keeps case apart), bracketed, quoted or bare;
/// on PostgreSQL an unquoted name in any case (it folds to lowercase) and a quoted one only as spelled. A string
/// literal or a comment is never changed, a T-SQL variable or temporary table named like the schema is not the schema,
/// and neither is a name inside one delimited identifier (<c>[acme.x]</c>).
/// </para>
/// <para>
/// The object is changed in place, and its own <c>Schema</c> is set to null (the deploy fills it with the token); a
/// reference to another schema is left as written. Rewriting an object that already holds the token, quoted or bare,
/// leaves it as it is. On MySQL and MariaDB, which have no schema templates, every method leaves its input unchanged.
/// An instance holds only the platform and the schema name, so it is safe to share across threads; it needs no
/// connection and no settings.
/// </para>
/// <para>
/// A reference that names no schema (<c>FROM Orders</c>) is left exactly as written and reported, never qualified with
/// the token: which schema it reaches is decided at deploy time by the session's default schema or search path and by
/// which objects exist, none of which the text carries, and qualifying a shared object's name would point every tenant
/// at a copy of its own that does not exist.
/// </para>
/// <para>
/// Every expression a table, domain type or view holds, its data types included, is rewritten exactly as
/// <see cref="RewriteBody"/> rewrites that text alone, so one expression taken from a tenant gets the same result as the
/// whole object. What only the object-level call does is the object's own <c>Schema</c> and the properties that hold a
/// schema name rather than an expression: a foreign key's related schema, a history table's and a ledger view's schema
/// (each cleared when it is the source schema; see <see cref="IsSourceSchema"/>) and an edge's node tables
/// (<see cref="WithoutSourceSchema"/>).
/// </para>
/// </summary>
public sealed class SchemaTemplateReferences
{
    private readonly Platform _platform;
    private readonly string _sourceSchema;
    private readonly bool _applies;
    private readonly bool _ignoreCase;

    /// <param name="sourceSchema">The schema the object was read from, bare or in the engine's own delimiters: brackets on
    /// SQL Server, double quotes on PostgreSQL. Blank or whitespace means no schema template, and nothing is rewritten.</param>
    /// <param name="databaseKeepsCaseApart">For SQL Server: true where the source database's collation tells <c>acme</c> from
    /// <c>Acme</c> (<see cref="SqlServerNameCase.KeptApart"/>), so a name in another case is another schema's.</param>
    public SchemaTemplateReferences(Platform platform, string sourceSchema, bool databaseKeepsCaseApart = false)
    {
        _ignoreCase = platform.GetBasePlatform() == Platform.SqlServer && !databaseKeepsCaseApart;
        _platform = platform;
        _sourceSchema = Identifier.Unwrap(sourceSchema ?? "", platform) ?? "";
        _applies = !string.IsNullOrWhiteSpace(_sourceSchema) && platform.GetBasePlatform() is Platform.SqlServer or Platform.PostgreSQL;
    }

    /// <summary>Rewrites <paramref name="table"/> in place for a schema template read from <paramref name="sourceSchema"/>.</summary>
    public static IReadOnlyList<UnqualifiedSchemaReference> Tokenize(Table table, Platform platform, string sourceSchema) =>
        new SchemaTemplateReferences(platform, sourceSchema).Rewrite(table);

    /// <summary>Rewrites one expression or SQL text for a schema template read from <paramref name="sourceSchema"/>.</summary>
    public static SqlBodyRewriterResult Tokenize(string text, Platform platform, string sourceSchema) =>
        new SchemaTemplateReferences(platform, sourceSchema).RewriteBody(text);

    /// <summary>The token as written where it names an object: <c>[{{SchemaName}}]</c> on SQL Server, <c>"{{SchemaName}}"</c> elsewhere.</summary>
    public string Token => _platform.GetBasePlatform() == Platform.SqlServer
        ? $"[{SchemaDefaultResolver.SchemaNameToken}]"
        : $"\"{SchemaDefaultResolver.SchemaNameToken}\"";

    /// <summary>Whether <paramref name="schema"/>, with or without its delimiters, names the source schema as the engine compares names.</summary>
    public bool IsSourceSchema(string schema) =>
        _applies && string.Equals(Identifier.Unwrap(schema, _platform), _sourceSchema,
            _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>An expression, a module body or any SQL text, with the 1-based lines that hold a reference naming no schema.</summary>
    public SqlBodyRewriterResult RewriteBody(string body) =>
        _applies
            ? SqlBodyRewriter.Rewrite(body, _sourceSchema, _ignoreCase, Token,
                _platform.GetBasePlatform() == Platform.PostgreSQL)
            : new SqlBodyRewriterResult { Body = body ?? "", UnqualifiedReferenceLines = Array.Empty<int>() };

    /// <summary><c>[acme].[Person]</c> becomes <c>[Person]</c> when acme is the source schema; anything else is kept as written.</summary>
    public string WithoutSourceSchema(string qualifiedName)
    {
        var (prefix, _) = Identifier.SplitQualifiedName(qualifiedName, _platform);
        if (prefix == null || !IsSourceSchema(prefix)) return qualifiedName;
        // The name keeps its delimiters, so one with a dot in it still reads as one name.
        var inBrackets = false;
        for (var i = 0; i < qualifiedName.Length; i++)
        {
            var c = qualifiedName[i];
            if (inBrackets)
            {
                if (c != ']') continue;
                if (i + 1 < qualifiedName.Length && qualifiedName[i + 1] == ']') i++;
                else inBrackets = false;
            }
            else if (c == '[') inBrackets = true;
            else if (c == '.') return qualifiedName[(i + 1)..].TrimStart();
        }
        return qualifiedName;
    }

    /// <summary>Rewrites a table: its expressions, its user-defined types, and its keys, history table, ledger view and edge nodes.</summary>
    public IReadOnlyList<UnqualifiedSchemaReference> Rewrite(Table table)
    {
        var found = new List<UnqualifiedSchemaReference>();
        if (!_applies || table == null) return found;
        string Expr(string value, string label, string path) => Expression(value, label, path, found);

        foreach (var check in table.CheckConstraints ?? Enumerable.Empty<CheckConstraint>())
            check.Expression = Expr(check.Expression, $"CheckConstraint '{check.Name}'", $"CheckConstraints[{check.Name}].Expression");
        foreach (var col in table.Columns ?? Enumerable.Empty<Column>())
        {
            col.Default = Expr(col.Default, $"Column.Default '{col.Name}'", $"Columns[{col.Name}].Default");
            // A user-defined type in the source schema ([acme].[Phone], acme.customer_tier) is each tenant's own type.
            col.DataType = Expr(col.DataType, $"Column.DataType '{col.Name}'", $"Columns[{col.Name}].DataType");
        }

        switch (table)
        {
            case SqlServerTable ss:
                ss.Schema = null;
                foreach (var fk in ss.ForeignKeys.OfType<SqlServerForeignKey>())
                    if (IsSourceSchema(fk.RelatedTableSchema)) fk.RelatedTableSchema = null;
                // Left out, the history table and the ledger view take the table's schema, which is the tenant's.
                if (IsSourceSchema(ss.HistoryTableSchema)) ss.HistoryTableSchema = null;
                if (ss.LedgerView != null && IsSourceSchema(ss.LedgerView.Schema)) ss.LedgerView.Schema = null;
                // An edge's node tables are extracted schema-qualified; unqualified, they are looked up in the edge's own schema.
                foreach (var clause in (ss.EdgeConstraints ?? []).SelectMany(e => e.Clauses ?? []))
                {
                    clause.FromTable = WithoutSourceSchema(clause.FromTable);
                    clause.ToTable = WithoutSourceSchema(clause.ToTable);
                }
                foreach (var col in ss.Columns.OfType<SqlServerColumn>())
                {
                    col.CheckExpression = Expr(col.CheckExpression, $"Column.CheckExpression '{col.Name}'", $"Columns[{col.Name}].CheckExpression");
                    col.ComputedExpression = Expr(col.ComputedExpression, $"Column.ComputedExpression '{col.Name}'", $"Columns[{col.Name}].ComputedExpression");
                }
                foreach (var idx in ss.Indexes.OfType<SqlServerIndex>())
                    idx.FilterExpression = Expr(idx.FilterExpression, $"Index.FilterExpression '{idx.Name}'", $"Indexes[{idx.Name}].FilterExpression");
                foreach (var stat in ss.Statistics ?? Enumerable.Empty<Schema.Domain.SqlServer.Statistic>())
                    stat.FilterExpression = Expr(stat.FilterExpression, $"Statistic.FilterExpression '{stat.Name}'", $"Statistics[{stat.Name}].FilterExpression");
                break;
            case PostgreSqlTable pg:
                pg.Schema = null;
                foreach (var fk in pg.ForeignKeys.OfType<PostgreSqlForeignKey>())
                    if (IsSourceSchema(fk.RelatedTableSchema)) fk.RelatedTableSchema = null;
                foreach (var col in pg.Columns.OfType<PostgreSqlColumn>())
                {
                    col.GenerationExpression = Expr(col.GenerationExpression, $"Column.GenerationExpression '{col.Name}'", $"Columns[{col.Name}].GenerationExpression");
                    col.CheckExpression = Expr(col.CheckExpression, $"Column.CheckExpression '{col.Name}'", $"Columns[{col.Name}].CheckExpression");
                }
                foreach (var idx in pg.Indexes.OfType<PostgreSqlIndex>())
                    RewriteIndex(idx, "Indexes", found);
                foreach (var ex in pg.ExcludeConstraints ?? Enumerable.Empty<ExcludeConstraint>())
                {
                    ex.FilterExpression = Expr(ex.FilterExpression, $"ExcludeConstraint.FilterExpression '{ex.Name}'", $"ExcludeConstraints[{ex.Name}].FilterExpression");
                    foreach (var element in ex.ExcludeColumns ?? [])
                        element.Column = Expr(element.Column, $"ExcludeConstraint.ExcludeColumns '{ex.Name}'", $"ExcludeConstraints[{ex.Name}].ExcludeColumns");
                }
                foreach (var stat in pg.Statistics ?? Enumerable.Empty<Schema.Domain.PostgreSQL.Statistic>())
                    stat.StatisticsColumns = Expr(stat.StatisticsColumns, $"Statistic.StatisticsColumns '{stat.Name}'", $"Statistics[{stat.Name}].StatisticsColumns");
                foreach (var policy in pg.Policies ?? Enumerable.Empty<PostgreSqlPolicy>())
                {
                    policy.UsingExpression = Expr(policy.UsingExpression, $"Policy.UsingExpression '{policy.Name}'", $"Policies[{policy.Name}].UsingExpression");
                    policy.WithCheckExpression = Expr(policy.WithCheckExpression, $"Policy.WithCheckExpression '{policy.Name}'", $"Policies[{policy.Name}].WithCheckExpression");
                }
                if (pg.Partitioning != null)
                    pg.Partitioning.Expression = Expr(pg.Partitioning.Expression, "Partitioning.Expression", "Partitioning.Expression");
                break;
        }
        return found;
    }

    /// <summary>Rewrites a PostgreSQL domain type: its base type, default and checks.</summary>
    public IReadOnlyList<UnqualifiedSchemaReference> Rewrite(PostgreSqlDomainType domainType)
    {
        var found = new List<UnqualifiedSchemaReference>();
        if (!_applies || domainType == null) return found;
        domainType.Schema = null;
        domainType.DataType = Expression(domainType.DataType, $"DomainType.DataType '{domainType.Name}'", "DataType", found);
        domainType.Default = Expression(domainType.Default, $"DomainType.Default '{domainType.Name}'", "Default", found);
        foreach (var check in domainType.CheckConstraints ?? [])
            check.Expression = Expression(check.Expression, $"DomainType.CheckConstraints '{check.Name}'", $"CheckConstraints[{check.Name}].Expression", found);
        return found;
    }

    /// <summary>Rewrites a PostgreSQL materialized view: its definition and its indexes.</summary>
    public IReadOnlyList<UnqualifiedSchemaReference> Rewrite(PostgreSqlMaterializedView view)
    {
        var found = new List<UnqualifiedSchemaReference>();
        if (!_applies || view == null) return found;
        view.Schema = null;
        view.Definition = Expression(view.Definition, $"MaterializedView.Definition '{view.Name}'", "Definition", found);
        foreach (var idx in view.Indexes ?? new List<PostgreSqlIndex>())
            RewriteIndex(idx, "Indexes", found);
        return found;
    }

    /// <summary>Rewrites a SQL Server indexed view: its definition and its indexes' filters.</summary>
    public IReadOnlyList<UnqualifiedSchemaReference> Rewrite(SqlServerIndexedView view)
    {
        var found = new List<UnqualifiedSchemaReference>();
        if (!_applies || view == null) return found;
        view.Schema = null;
        view.Definition = Expression(view.Definition, $"IndexedView.Definition '{view.Name}'", "Definition", found);
        foreach (var idx in view.Indexes ?? new List<SqlServerIndex>())
            idx.FilterExpression = Expression(idx.FilterExpression, $"Index.FilterExpression '{idx.Name}'", $"Indexes[{idx.Name}].FilterExpression", found);
        return found;
    }

    // An index's columns can be expressions on PostgreSQL (lower(email), acme.normalize(code)).
    private void RewriteIndex(PostgreSqlIndex idx, string collection, List<UnqualifiedSchemaReference> found)
    {
        idx.FilterExpression = Expression(idx.FilterExpression, $"Index.FilterExpression '{idx.Name}'", $"{collection}[{idx.Name}].FilterExpression", found);
        idx.IndexColumns = Expression(idx.IndexColumns, $"Index.IndexColumns '{idx.Name}'", $"{collection}[{idx.Name}].IndexColumns", found);
    }

    private string Expression(string value, string label, string path, List<UnqualifiedSchemaReference> found)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var result = RewriteBody(value);
        if (result.UnqualifiedReferenceLines.Count > 0)
        {
            var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            found.Add(new UnqualifiedSchemaReference(label, path,
                result.UnqualifiedReferenceLines.Select(n => n >= 1 && n <= lines.Length ? lines[n - 1].Trim() : "").ToList().AsReadOnly()));
        }
        return result.Body;
    }
}
