// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.Configuration;
using Schema.Utility;

namespace Schema.UnitTests.Configuration;

/// <summary>H3: the destructive-change setting and the acceptance list, as a deploy and an in-process caller both build them.</summary>
[TestFixture]
public class DestructivePolicyTests
{
    private static IConfigurationRoot Config(Dictionary<string, string> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Test]
    public void Unset_IsWarn()
    {
        Assert.That(DestructivePolicy.Read(Config([])).Policy, Is.EqualTo("warn"));
    }

    [TestCase("FAIL", "fail")]
    [TestCase(" allow ", "allow")]
    public void AValueIsReadWithoutCase(string raw, string expected)
    {
        Assert.That(DestructivePolicy.Read(Config(new() { ["Target:DestructiveChangePolicy"] = raw })).Policy, Is.EqualTo(expected));
    }

    // A typo must not disarm a safety setting.
    [TestCase("fial")]
    [TestCase("block")]
    public void AnUnknownValueStopsTheRunNamingTheSetting(string raw)
    {
        var ex = Assert.Throws<RunFailedException>(() => DestructivePolicy.Read(Config(new() { ["Target:DestructiveChangePolicy"] = raw })));
        Assert.That(ex!.Message, Does.Contain("Target:DestructiveChangePolicy").And.Contain(raw));
    }

    [Test]
    public void TheAcceptedNamesAreRenderedForTheProceduresWithoutDelimiters_InTheirOwnCase()
    {
        var policy = DestructivePolicy.Read(Config(new() { ["Target:AcceptDestructive"] = "[Sales].[Orders].[Region]; sales.LegacyOrders , `db`.`T`" }));
        Assert.That(policy.AcceptedForSql, Is.EqualTo(";Sales.Orders.Region;sales.LegacyOrders;db.T;"),
            "the target compares them as it compares names, #925");
    }

    [Test]
    public void TheAcceptedNamesCanBeAnArray()
    {
        var policy = DestructivePolicy.Read(Config(new() { ["Target:AcceptDestructive:0"] = "dbo.A", ["Target:AcceptDestructive:1"] = "dbo.B.c" }));
        Assert.That(policy.Accepted, Is.EqualTo(new[] { "dbo.A", "dbo.B.c" }));
    }

    [Test]
    public void TwoAcceptedNamesApartOnlyInCase_AreBothKept()
    {
        Assert.That(DestructivePolicy.From("fail", ["dbo.Orders; dbo.orders; dbo.Orders"]).Accepted, Is.EqualTo(new[] { "dbo.Orders", "dbo.orders" }));
    }

    // The form the destructive-change gate matches. A caller that rendered it differently would accept nothing, silently.
    [Test]
    public void From_BuildsWhatReadBuilds_AndRendersTheGatesForm()
    {
        var policy = DestructivePolicy.From(" FAIL ", ["[Sales].[Orders].[Region]", "sales.LegacyOrders, `db`.`T`; dbo.x"]);
        Assert.Multiple(() =>
        {
            Assert.That(policy.Policy, Is.EqualTo("fail"));
            Assert.That(policy.AcceptedForSql, Is.EqualTo(";Sales.Orders.Region;sales.LegacyOrders;db.T;dbo.x;"));
            Assert.That(DestructivePolicy.From(null, null).Policy, Is.EqualTo("warn"), "no word is the default, warn");
            Assert.That(DestructivePolicy.From("allow", []).AcceptedForSql, Is.Empty, "no accepted names is an empty string, not ';;'");
            Assert.That(() => DestructivePolicy.From("fial", null), Throws.InstanceOf<RunFailedException>());
        });
    }
}
