// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Domain;
using Schema.Validation.Checks;

namespace Schema.Validation;

/// <summary>
/// Orchestrates a `--Validate` run: loads the package, and — if the load itself succeeds — runs
/// every registered <see cref="ISchemaCheck"/> and aggregates their findings. A load failure is
/// reported as a single finding (v1 LOAD-GATE) rather than propagating the exception: reporting
/// cleanly instead of crashing is the point of the linter.
/// </summary>
public sealed class SchemaPackageValidator
{
    private readonly Func<LoadedPackage> _loader;
    private readonly IReadOnlyList<ISchemaCheck> _checks;

    public SchemaPackageValidator(Func<LoadedPackage> loader, IReadOnlyList<ISchemaCheck> checks)
    {
        _loader = loader;
        _checks = checks;
    }

    public ValidationResult Validate(string packagePath)
    {
        LoadedPackage pkg;
        try
        {
            pkg = _loader();
        }
        catch (Exception e)
        {
            var location = e.Message.Split('\n')[0].TrimEnd('\r');
            return new ValidationResult(new[]
            {
                new Finding(Severity.Error, "SS-LOAD-001", "Load", location, e.Message)
            });
        }

        // Platform is what every downstream check keys off -- which JSON schema to validate against,
        // which dialect to parse identifiers in. Without it GetBasePlatform throws, and because checks
        // deliberately have no per-check try/catch (below) that surfaced as a raw stack trace instead of
        // a finding. Report it as one: the package cannot be meaningfully validated at all.
        if (pkg.Product == null || pkg.Product.Platform == Platform.Unknown)
            return new ValidationResult(new[]
            {
                new Finding(Severity.Error, "SS-LOAD-003", "Load", Path.Join(packagePath, "Product.json"),
                    "Product.json does not declare a Platform. Every check depends on the target engine "
                    + "(which schema to validate against, how to read identifiers), so nothing further can "
                    + "be checked. Add \"Platform\": \"SqlServer\" | \"PostgreSQL\" | \"MySQL\" | \"MariaDb\".")
            });

        var ctx = new ValidationContext(pkg.Product, pkg.Templates, packagePath);
        // No per-check try/catch (YAGNI) — the real checks don't throw; a check exception is a
        // bug in the check and should surface, not be swallowed as a finding.
        // pkg.LoadFindings carries SS-LOAD-001s for component files the loader skipped rather than
        // aborted on (see PackageLoader) — merged in so a skip during loading is reported exactly
        // like any other finding, instead of vanishing because the load itself didn't throw.
        var loadFindings = pkg.LoadFindings ?? Array.Empty<Finding>();
        var checkFindings = new List<Finding>();
        foreach (var check in _checks)
            checkFindings.AddRange((check is GateTokenCheck ? GateTokenCheck.Run(ctx, checkFindings) : check.Run(ctx)).ToList());
        // The same file reaches the checks and the loader spelled differently ("./pkg\x.json" against ".\pkg\x.json"), so
        // they are compared as full paths: one finding per cause.
        var named = checkFindings.Select(f => SamePath(f.Location)).ToHashSet(PathComparer);
        var unnamed = (pkg.UnlessNamedLoadFindings ?? Array.Empty<Finding>()).Where(f => !named.Contains(SamePath(f.Location)));
        return new ValidationResult(loadFindings.Concat(unnamed).Concat(checkFindings));
    }

    internal static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    internal static string SamePath(string location)
    {
        if (string.IsNullOrEmpty(location)) return location ?? "";
        try { return Path.GetFullPath(location); }
        catch (ArgumentException) { return location; }
        catch (NotSupportedException) { return location; }
        catch (PathTooLongException) { return location; }
    }
}
