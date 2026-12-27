// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

// The log lists the settings before the package is read, so it said True for a drop Product.json had turned off.
[TestFixture]
public class PackageSettingsTests
{
    private const string Heading = "Settings the package changes:";

    [Test]
    public void AProductThatTurnsADropOff_IsNamedWithTheValueUsed()
    {
        Assert.That(Changes(new Product { DropIndexesRemovedFromProduct = false }, [T("Main")], ("DropIndexesRemovedFromProduct", "true")), Is.EqualTo(new[]
        {
            Heading, "  DropIndexesRemovedFromProduct: False, from Product.json (the settings have True)"
        }));
    }

    [Test]
    public void ASettingTheSettingsLeaveOut_IsNamedWithItsDefault()
    {
        Assert.That(Changes(new Product { DropUnknownIndexes = true, DropTablesRemovedFromProduct = false }, [T("Main")]), Is.EqualTo(new[]
        {
            Heading,
            "  DropTablesRemovedFromProduct: False, from Product.json (not in the settings, default True)",
            "  DropUnknownIndexes: True, from Product.json (not in the settings, default False)"
        }));
    }

    [Test]
    public void ATemplatesOwnValue_IsNamedForThatTemplateOnly()
    {
        var kept = T("Kept");
        kept.DropColumnsRemovedFromProduct = false;
        Assert.That(Changes(new Product(), [T("Main"), kept]), Is.EqualTo(new[]
        {
            Heading, "  DropColumnsRemovedFromProduct: False for template 'Kept', from its Template.json (not in the settings, default True)"
        }));
    }

    [Test]
    public void AProductValueATemplateTurnsOffAgain_IsNamedForTheOthers()
    {
        var off = T("Off");
        off.DropUnknownIndexes = false;
        Assert.That(Changes(new Product { DropUnknownIndexes = true }, [T("A"), off, T("B")]), Is.EqualTo(new[]
        {
            Heading, "  DropUnknownIndexes: True for templates 'A', 'B', from Product.json (not in the settings, default False)"
        }));
    }

    [Test]
    public void AValueThatChangesNothing_IsNotNamed()
    {
        var same = T("Main");
        same.DropStatisticsRemovedFromProduct = true;
        same.DropUnknownIndexes = true;
        var product = new Product { DropIndexesRemovedFromProduct = true, DropViewsRemovedFromProduct = false, PruneObsoleteMigrationTracking = true };

        Assert.That(Changes(product, [same], ("DropIndexesRemovedFromProduct", "false"), ("DropViewsRemovedFromProduct", "false"),
            ("DropUnknownIndexes", "false")), Is.Empty);
        Assert.That(Changes(new Product(), []), Is.Empty);
    }

    [Test]
    public void UnderPreventDrop_OnlyWhatThePackageStillDecidesIsNamed()
    {
        var product = new Product { DropIndexesRemovedFromProduct = false, DropUnknownIndexes = true, DropSchemaBoundDependents = true };
        Assert.That(Changes(product, [T("Main")], ("PreventDrop", "true")), Is.EqualTo(new[]
        {
            Heading, "  DropSchemaBoundDependents: True, from Product.json (not in the settings, default False)"
        }));
    }

    [Test]
    public void PruningTurnedOffByTheProduct_IsNamed()
    {
        Assert.That(Changes(new Product { PruneObsoleteMigrationTracking = false }, [T("Main")], ("PruneObsoleteMigrationTracking", "true")), Is.EqualTo(new[]
        {
            Heading, "  PruneObsoleteMigrationTracking: False, from Product.json (the settings have True)"
        }));
    }

    [Test]
    public void ARebuildPolicy_ReplacesTheSettingsWhole_AndEachPartItChangesIsNamed()
    {
        var own = T("Own");
        own.RebuildPolicy = new RebuildPolicy { Mode = "always" };
        var product = new Product { RebuildPolicy = new RebuildPolicy { Mode = "THRESHOLD", Threshold = 3 } };

        Assert.That(Changes(product, [T("Main"), own], ("RebuildPolicyMode", "Threshold"), ("RebuildPolicyThreshold", "5"), ("RebuildPolicyOnOrderMismatch", "true")),
            Is.EqualTo(new[]
            {
                Heading,
                "  RebuildPolicyMode: ALWAYS for template 'Own', from its Template.json (the settings have THRESHOLD)",
                "  RebuildPolicyThreshold: 3 for template 'Main', from Product.json (the settings have 5)",
                "  RebuildPolicyThreshold: none for template 'Own', from its Template.json (the settings have 5)",
                "  RebuildPolicyOnOrderMismatch: False for template 'Main', from Product.json (the settings have True)",
                "  RebuildPolicyOnOrderMismatch: False for template 'Own', from its Template.json (the settings have True)"
            }));
    }

    // The deploy refuses it where it reads the policy; the list neither hides that nor ends the run sooner.
    [Test]
    public void AThresholdThatIsNoNumber_IsLeftToTheDeployToRefuse()
    {
        var product = new Product { RebuildPolicy = new RebuildPolicy { Mode = "ALWAYS" } };
        Assert.That(Changes(product, [T("Main")], ("RebuildPolicyThreshold", "many")), Is.Empty);
    }

    [TestCase(null, null, null)]
    [TestCase("true", false, null)]
    [TestCase("false", true, true)]
    [TestCase(null, true, false)]
    public void WhatIsLogged_IsWhatTheDeployUses(string setting, bool? product, bool? template)
    {
        var p = new Product { DropUnknownIndexes = product, DropIndexesRemovedFromProduct = product };
        var t = T("Main");
        t.DropUnknownIndexes = t.DropIndexesRemovedFromProduct = template;
        var config = Config(("DropUnknownIndexes", setting), ("DropIndexesRemovedFromProduct", setting));
        var lines = PackageSettings.Changes(config, p, [t]).ToList();

        foreach (var (key, unset) in new[] { ("DropUnknownIndexes", false), ("DropIndexesRemovedFromProduct", true) })
        {
            var listed = setting == null ? unset : bool.Parse(setting);
            var used = PackageSettings.Resolve(config, key, p, t);
            Assert.That(lines.Any(l => l.StartsWith($"  {key}: {used}")), Is.EqualTo(used != listed), key);
        }
    }

    private static Template T(string name) => new() { Name = name };

    private static List<string> Changes(Product product, List<Template> templates, params (string Key, string Value)[] settings) =>
        PackageSettings.Changes(Config(settings), product, templates).ToList();

    private static IConfigurationRoot Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Where(s => s.Value != null)
            .Select(s => new KeyValuePair<string, string>(s.Key, s.Value))).Build();
}
