// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.Delivery;
using Schema.Domain;

namespace Schema.Validation.Checks;

/// <summary>
/// Tables of one schema, or columns of one table, that take each other's names through <c>OldName</c>. No order of renames
/// gets there, and the deploy refuses the package. It is a warning where an expression, or how the database compares
/// names, decides whether the circle closes.
/// </summary>
public sealed class RenameCircleCheck : ISchemaCheck
{
    private const string Code = "SS-REN-001";
    private const string Category = "Rename";

    private sealed record Rename(string Scope, string Name, string Old, string Gate);

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var exact = ctx.Platform == Platform.PostgreSQL;
        var loose = exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var columns = ctx.Platform is Platform.MySQL or Platform.MariaDb ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var template in ctx.Templates.Where(t => !t.IndexOnlyTableQuenches))
        {
            var location = $"Template '{template.Name}'";
            var tables = template.Tables.Select(t => Renamed((t as IDeliverableTable)?.Schema, t.Name, t.OldName, t.ShouldApplyExpression));
            foreach (var finding in Check(tables, "tables", location, StringComparer.Ordinal, loose)) yield return finding;
            foreach (var table in template.Tables)
            foreach (var finding in Check(table.Columns.Select(c => Renamed("", c.Name, c.OldName, c.ShouldApplyExpression)), "columns", $"{location} / Table '{table.Name}'", columns, loose))
                yield return finding;
        }
    }

    private static Rename Renamed(string scope, string name, string old, string gate) =>
        new(PackageDeclarations.Plain(scope), PackageDeclarations.Plain(name), PackageDeclarations.Plain(old).Trim(), gate);

    private static IEnumerable<Finding> Check(IEnumerable<Rename> declared, string what, string location, StringComparer certain, StringComparer possible)
    {
        foreach (var scope in declared.Where(r => r.Old != "").GroupBy(r => r.Scope, possible))
        {
            var closed = Circle(scope.Where(r => string.IsNullOrWhiteSpace(r.Gate)), certain);
            var (severity, circle) = closed.Count > 0 ? (Severity.Error, closed) : (Severity.Warning, Circle(scope, possible));
            if (circle.Count == 0) continue;
            yield return new Finding(severity, Code, Category, location,
                $"The {what} at {location} are renamed in a circle: {string.Join(", ", circle.Select(r => $"'{r.Name}' from '{r.Old}'"))}. No order of renames gets there, and a deploy "
                + (severity == Severity.Error ? "is refused" : "where these all apply and name each other is refused")
                + ". If the names are still to change, take two deploys: give one of them a third name in the first. If they are right already, take the OldName entries out.");
        }
    }

    // A rename that no other leads to, or that leads to no other, is in no circle; what is left when none goes is.
    private static List<Rename> Circle(IEnumerable<Rename> renames, StringComparer names)
    {
        var left = renames.Where(r => !names.Equals(r.Name, r.Old)).ToList();
        int before;
        do
        {
            before = left.Count;
            var taken = left.Select(r => r.Name).ToHashSet(names);
            var freed = left.Select(r => r.Old).ToHashSet(names);
            left = left.Where(r => taken.Contains(r.Old) && freed.Contains(r.Name)).ToList();
        } while (left.Count < before);
        return left;
    }
}
