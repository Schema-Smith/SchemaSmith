// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// <c>SS-TOK-010</c>: a token without a value in a ShouldApplyExpression, for which a deploy refuses the package. It asks what the
/// deploy asks, so nothing the deploy refuses passes. One that another check already reported as an error is not reported again.
/// </summary>
public sealed class GateTokenCheck : ISchemaCheck
{
    private const string Code = "SS-TOK-010";

    public IEnumerable<Finding> Run(ValidationContext ctx) => Run(ctx, []);

    internal static IEnumerable<Finding> Run(ValidationContext ctx, IReadOnlyCollection<Finding> reported) =>
        UnresolvedGateTokens.Find(ctx.Product, ctx.Templates)
            .Where(t => !reported.Any(f => f.Severity == Severity.Error && f.Message.Contains($"{{{{{t.Token}}}}}", System.StringComparison.OrdinalIgnoreCase)
                                           && SchemaPackageValidator.PathComparer.Equals(SchemaPackageValidator.SamePath(f.Location), SchemaPackageValidator.SamePath(Location(t)))))
            .Select(t => new Finding(Severity.Error, Code, "Token", Location(t),
                $"{char.ToUpperInvariant(t.Message[0])}{t.Message[1..]}. A deploy refuses the package. Define the token, or correct the expression."));

    private static string Location(UnresolvedGateToken token) => LongPathSupport.StripLongPathPrefix(token.File ?? "");
}
