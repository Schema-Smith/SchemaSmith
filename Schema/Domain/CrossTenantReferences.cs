// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace Schema.Domain;

/// <summary>
/// The schemas a schema template's declarations name outright rather than through <c>{{SchemaName}}</c>: a foreign
/// key's <c>RelatedTableSchema</c>, and the schema a column's, domain type's or sequence's <c>DataType</c> is qualified
/// with. One that is also a tenant of the same template in the same database makes every tenant's copy reach into that
/// tenant. The deploy warns of it once the tenants are discovered; <c>--Validate</c> can see it only when the tenant is
/// written into the <c>SchemaIdentificationScript</c>.
/// <para>An object's own <c>Schema</c> is not a reference here: a schema template refuses any value but
/// <c>{{SchemaName}}</c> when it loads (<see cref="SchemaDefaultResolver"/>), so no object can be pinned to a tenant.</para>
/// </summary>
public static class CrossTenantReferences
{
    public enum ReferenceKind { ForeignKey, DataType }

    /// <param name="Schema">The schema named, as the engine stores it: unwrapped, and on PostgreSQL lowercased when written unquoted.</param>
    /// <param name="Location">Where it is, in the shape a <c>--Validate</c> finding names a location ("Table 'Orders' / FK 'FK_Orders'").</param>
    /// <param name="Description">Where it is, in prose, with the file a table is declared in.</param>
    /// <param name="Declared">The declaration as written ("RelatedTableSchema 'acme'").</param>
    public sealed record SchemaReference(ReferenceKind Kind, string Schema, string Location, string Description, string Declared);

    public static bool AppliesTo(Platform platform) => platform is Platform.SqlServer or Platform.PostgreSQL;

    /// <summary>
    /// How the engine compares schema names: SQL Server ignores case; PostgreSQL keeps a name as stored, which is exact
    /// once the declaration's quoting is accounted for.
    /// </summary>
    public static StringComparer SchemaComparer(Platform platform) =>
        platform == Platform.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static IEnumerable<SchemaReference> References(Template template)
    {
        var platform = template.Product?.Platform ?? Platform.Unknown;
        if (!template.IsSchemaTemplate || !AppliesTo(platform)) yield break;

        foreach (var table in template.Tables)
        {
            var file = template.TableFileRelativeToPackage(table);
            var owner = $"table '{table.Name}'{(file == null ? "" : $" ({file})")}";
            foreach (var fk in table.ForeignKeys)
            {
                var related = fk switch
                {
                    SqlServerForeignKey s => s.RelatedTableSchema,
                    PostgreSqlForeignKey p => p.RelatedTableSchema,
                    _ => null
                };
                if (LiteralSchema(related, platform) is { } schema)
                    yield return new SchemaReference(ReferenceKind.ForeignKey, schema, $"Table '{table.Name}' / FK '{fk.Name}'",
                        $"foreign key '{fk.Name}' on {owner}", $"RelatedTableSchema '{related}'");
            }
            foreach (var column in table.Columns)
                if (DataTypeSchema(column.DataType, platform) is { } schema)
                    yield return new SchemaReference(ReferenceKind.DataType, schema, $"Table '{table.Name}' / Column '{column.Name}'",
                        $"column '{column.Name}' of {owner}", $"DataType '{column.DataType}'");
        }

        foreach (var domain in template.DomainTypes)
            if (DataTypeSchema(domain.DataType, platform) is { } schema)
                yield return new SchemaReference(ReferenceKind.DataType, schema, $"Domain Type '{domain.Name}'",
                    $"domain type '{domain.Name}' (Domain Types)", $"DataType '{domain.DataType}'");

        var sequences = template.Sequences.Select(s => (s.Name, s.DataType))
            .Concat(template.SqlServerSequences.Select(s => (s.Name, s.DataType)));
        foreach (var (name, dataType) in sequences)
            if (DataTypeSchema(dataType, platform) is { } schema)
                yield return new SchemaReference(ReferenceKind.DataType, schema, $"Sequence '{name}'",
                    $"sequence '{name}' (Sequences)", $"DataType '{dataType}'");
    }

    /// <summary>
    /// The deploy's warnings for one database: each reference that names one of <paramref name="tenants"/>, the schemas
    /// this template deploys to there. Nothing for no tenants, since nothing deploys.
    /// </summary>
    public static IEnumerable<string> Warnings(Template template, IReadOnlyCollection<string> tenants)
    {
        var platform = template.Product?.Platform ?? Platform.Unknown;
        var tenantSet = new HashSet<string>(tenants.Where(t => !string.IsNullOrWhiteSpace(t)), SchemaComparer(platform));
        foreach (var reference in References(template))
        {
            if (!tenantSet.TryGetValue(reference.Schema, out var tenant)) continue;
            var reach = tenantSet.Count == 1
                ? $"'{tenant}' is the only tenant this template deploys to in this database, so it deploys as intended today; " +
                  $"once a second tenant is added, that tenant's copy will reach into '{tenant}' instead of its own schema"
                : $"'{tenant}' is also a tenant this template deploys to in this database, so every other tenant's copy reaches into '{tenant}' instead of its own schema";
            yield return $"Template '{template.Name}': the {reference.Description} names schema '{reference.Schema}' ({reference.Declared}). " +
                         $"{reach}. {Fixes(reference.Kind, tenant)}";
        }
    }

    /// <summary>The two ways out, for a message about a reference that names <paramref name="tenant"/>.</summary>
    public static string Fixes(ReferenceKind kind, string tenant) =>
        (kind == ReferenceKind.ForeignKey
            ? "Remove RelatedTableSchema so each tenant's key references the table in its own schema"
            : $"Qualify the type with {SchemaDefaultResolver.SchemaNameToken} so each tenant uses its own") +
        $" (or keep what is shared in a schema that is not a tenant), or exclude '{tenant}' from the template's SchemaIdentificationScript.";

    // A value that is a token -- {{SchemaName}}, or one resolved per iteration -- is not a schema named outright.
    private static string LiteralSchema(string value, Platform platform)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("{{")) return null;
        var parts = SplitTopLevel(value.Trim(), platform);
        return parts.Count == 1 ? AsStored(parts[0], platform, foldUnquoted: false) : null;
    }

    /// <summary>
    /// The schema a <c>DataType</c> is qualified with (<c>acme.customer_tier</c>, <c>[acme].[Phone]</c>,
    /// <c>"Acme".tier[]</c>), or null when it has none. Only the type name is read -- what follows it, from a length or
    /// precision to <c>IDENTITY(1,1)</c> -- is not, and nothing is parsed as an expression.
    /// </summary>
    public static string DataTypeSchema(string dataType, Platform platform)
    {
        if (string.IsNullOrWhiteSpace(dataType) || dataType.Contains("{{")) return null;
        var parts = SplitTopLevel(TypeName(dataType.Trim(), platform), platform);
        return parts.Count >= 2 ? AsStored(parts[^2], platform, foldUnquoted: true) : null;
    }

    // The type name: everything before the first space or '(' outside delimiters, without a PostgreSQL array suffix.
    private static string TypeName(string dataType, Platform platform)
    {
        var (open, close) = Delimiters(platform);
        var inName = false;
        var end = dataType.Length;
        for (var i = 0; i < dataType.Length; i++)
        {
            var c = dataType[i];
            if (inName)
            {
                if (c == close && i + 1 < dataType.Length && dataType[i + 1] == close) { i++; continue; }
                if (c == close) inName = false;
                continue;
            }
            if (c == open) { inName = true; continue; }
            if (c == '(' || char.IsWhiteSpace(c) || (platform == Platform.PostgreSQL && c == '[')) { end = i; break; }
        }
        return dataType[..end];
    }

    // The parts between dots outside delimiters, each still as written.
    private static List<string> SplitTopLevel(string value, Platform platform)
    {
        var (open, close) = Delimiters(platform);
        var parts = new List<string>();
        var start = 0;
        var inName = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (inName)
            {
                if (c == close && i + 1 < value.Length && value[i + 1] == close) { i++; continue; }
                if (c == close) inName = false;
                continue;
            }
            if (c == open) inName = true;
            else if (c == '.')
            {
                parts.Add(value[start..i]);
                start = i + 1;
            }
        }
        parts.Add(value[start..]);
        return parts;
    }

    // As the engine stores the name: delimiters removed. PostgreSQL folds an unquoted name in a DataType to lowercase,
    // since the type reaches the DDL as written; the deploy always quotes RelatedTableSchema, so that is kept as declared.
    private static string AsStored(string part, Platform platform, bool foldUnquoted)
    {
        part = part.Trim();
        var (open, close) = Delimiters(platform);
        if (part.Length >= 2 && part[0] == open && part[^1] == close)
            return part[1..^1].Replace(new string(close, 2), close.ToString());
        return foldUnquoted && platform == Platform.PostgreSQL ? part.ToLowerInvariant() : part;
    }

    private static (char Open, char Close) Delimiters(Platform platform) =>
        platform == Platform.PostgreSQL ? ('"', '"') : ('[', ']');

    /// <summary>
    /// The single-quoted string literals <paramref name="sql"/> selects (a doubled quote is one quote): one right after
    /// <c>SELECT</c>, or an item of a list that <c>SELECT</c> or <c>VALUES</c> opens. A literal compared with, matched
    /// against or passed to a function is a filter, not a tenant, and a discovery script that keeps a shared schema out
    /// names it that way. Comments are skipped; the script is not otherwise interpreted.
    /// </summary>
    public static IEnumerable<string> SelectedLiterals(string sql)
    {
        if (string.IsNullOrEmpty(sql)) yield break;
        // One entry per open parenthesis: the clause last opened at that depth, and whether the parenthesis is a VALUES row.
        var depths = new Stack<(string Clause, bool Row)>();
        depths.Push((null, false));
        string previous = null;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c)) continue;
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var lineEnd = sql.IndexOf('\n', i);
                if (lineEnd < 0) yield break;
                i = lineEnd;
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var commentEnd = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (commentEnd < 0) yield break;
                i = commentEnd + 1;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i + 1 < sql.Length && (char.IsLetterOrDigit(sql[i + 1]) || sql[i + 1] == '_')) i++;
                var word = sql[start..(i + 1)].ToUpperInvariant();
                // SQL Server's N'...' prefix belongs to the literal that follows it.
                if (word == "N" && i + 1 < sql.Length && sql[i + 1] == '\'') continue;
                if (Clauses.Contains(word)) depths.Push((word, depths.Pop().Row));
                previous = word;
                continue;
            }
            if (c == '(')
            {
                depths.Push((null, previous == "VALUES" || (previous == "," && depths.Peek().Clause == "VALUES")));
                previous = "(";
                continue;
            }
            if (c == ')')
            {
                if (depths.Count > 1) depths.Pop();
                previous = ")";
                continue;
            }
            if (c != '\'')
            {
                previous = c.ToString();
                continue;
            }

            var literal = new StringBuilder();
            var closed = false;
            for (i++; i < sql.Length; i++)
            {
                if (sql[i] != '\'') { literal.Append(sql[i]); continue; }
                if (i + 1 < sql.Length && sql[i + 1] == '\'') { literal.Append('\''); i++; continue; }
                closed = true;
                break;
            }
            var (clause, row) = depths.Peek();
            var selected = previous == "SELECT" || (previous is "," or "(" && row) || (previous == "," && clause == "SELECT");
            if (closed && selected) yield return literal.ToString();
            previous = "'";
        }
    }

    // The words that start a clause, so a comma after one of them separates that clause's items.
    private static readonly HashSet<string> Clauses =
        ["SELECT", "VALUES", "FROM", "WHERE", "ON", "JOIN", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "WITH"];

    internal static string RelativeToPackage(Template template, string file)
    {
        var packageDir = Path.GetDirectoryName(template.Product?.FilePath ?? "");
        return string.IsNullOrEmpty(packageDir) ? file : Path.GetRelativePath(packageDir, file);
    }
}
