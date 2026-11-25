// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;

namespace Schema.Validation.Checks;

/// <summary>
/// A schema template's foreign key or <c>DataType</c> that names, outright, a schema its own
/// <c>SchemaIdentificationScript</c> returns as a tenant makes every other tenant's copy reach into that one
/// (<c>SS-TEN-001</c>, Warning). Offline the tenants are known only where the script selects them as string
/// literals, so that is the case reported; the deploy warns of the rest once it has discovered the tenants.
/// </summary>
public sealed class CrossTenantSchemaCheck : ISchemaCheck
{
    public const string Code = "SS-TEN-001";
    private const string Category = "Schema template";

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        if (!CrossTenantReferences.AppliesTo(ctx.Platform)) yield break;
        var comparer = CrossTenantReferences.SchemaComparer(ctx.Platform);
        foreach (var template in ctx.Templates.Where(t => t.IsSchemaTemplate))
        {
            var spelledOut = new HashSet<string>(CrossTenantReferences.SelectedLiterals(template.SchemaIdentificationScript), comparer);
            if (spelledOut.Count == 0) continue;
            foreach (var reference in CrossTenantReferences.References(template))
            {
                if (!spelledOut.TryGetValue(reference.Schema, out var tenant)) continue;
                yield return new Finding(Severity.Warning, Code, Category, $"Template '{template.Name}' / {reference.Location}",
                    $"The {reference.Description} names schema '{reference.Schema}' ({reference.Declared}), and the template's " +
                    $"SchemaIdentificationScript returns '{tenant}' as a tenant, so every other tenant's copy would reach into '{tenant}' " +
                    $"instead of its own schema. {CrossTenantReferences.Fixes(reference.Kind, tenant)}");
            }
        }
    }
}
