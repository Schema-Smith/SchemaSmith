// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// Reports a script whose name carries <c>[ALWAYS]</c> somewhere it does not count (<c>SS-ALW-001</c>, Warning): at the
/// start or middle of the name, or not in uppercase. Such a script runs once, and nothing at deploy time says so.
/// </summary>
public sealed class AlwaysMarkerCheck : ISchemaCheck
{
    private const string Code = "SS-ALW-001";
    private const string Category = "Script";

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        var dir = ProductDirectoryWrapper.GetFromFactory();
        if (!dir.Exists(ctx.PackagePath)) return Enumerable.Empty<Finding>();

        return dir.GetFiles(ctx.PackagePath, "*.sql", SearchOption.AllDirectories)
            .Where(AlwaysMarker.IsMisplaced)
            .Select(path => new Finding(Severity.Warning, Code, Category, path,
                $"The name carries {AlwaysMarker.Marker}, but the marker counts only in uppercase at the end of the name " +
                $"(\"01 Grants {AlwaysMarker.Marker}.sql\"), so this script runs once. Move it to the end to run it on every deploy."))
            .ToList();
    }
}
