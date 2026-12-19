// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests;

// validate-demo-schemas.mjs pairs each committed schema with its package's files through a kind map. A kind the
// generator can write but the map lacks fails that script only once a demo package commits such a schema; this fails
// the moment the generator gains the kind.
[TestFixture]
public class DemoSchemaKindsTests
{
    [Test]
    public void EverySchemaKindTheGeneratorWrites_HasAGlobInTheDemoValidator()
    {
        using var map = JsonDocument.Parse(File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "validate-demo-schemas.json")));
        var globs = map.RootElement.GetProperty("kinds").EnumerateObject().Select(k => k.Name).ToHashSet();
        var missing = Enum.GetValues<Platform>().Where(p => p != Platform.Unknown)
            .SelectMany(p => RepositoryHelper.GetSchemaFileNames(p).Concat(RepositoryHelper.GetSettingsSchemaFileNames(p)))
            .Select(name => name.Split('.')[0]).Distinct().Where(kind => !globs.Contains(kind)).ToList();
        Assert.That(globs, Has.Count.GreaterThan(5), "read the kind map");
        Assert.That(missing, Is.Empty, "schema kinds no glob in scripts/validate-demo-schemas.json reaches: " + string.Join(", ", missing));
    }
}
