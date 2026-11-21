// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.Configuration;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Configuration;

[TestFixture]
public class PolicyCascadeTests
{
    private static IConfigurationRoot Cfg(params (string Key, string Value)[] kv) =>
        new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(p => p.Key, p => p.Value)).Build();

    #region DropTablesRemovedFromProduct cascade (env + product + template, defaultValue: true)

    [Test]
    public void DropTablesRemoved_AllAbsent_DefaultTrue()
    {
        // Env unset, product null, template null -> default true.
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, null, null, defaultValue: true), Is.True);
    }

    [Test]
    public void DropTablesRemoved_ProductFalse_EnvAbsent_False()
    {
        // The SchemaShears patch case: product vetoes the default-true ambient.
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, false, null, defaultValue: true), Is.False);
    }

    [Test]
    public void DropTablesRemoved_EnvFalse_ProductTrue_False()
    {
        // Env false wins regardless of product (false dominates).
        Assert.That(PolicyCascade.ResolveCascadedFlag(false, true, null, defaultValue: true), Is.False);
    }

    [Test]
    public void DropTablesRemoved_BothFalse_False()
    {
        Assert.That(PolicyCascade.ResolveCascadedFlag(false, false, null, defaultValue: true), Is.False);
    }

    [Test]
    public void DropTablesRemoved_TemplateFalse_OverridesProductTrue_False()
    {
        // Template-level false suppresses even when env+product say true.
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, true, false, defaultValue: true), Is.False);
    }

    #endregion

    #region DropColumnsRemovedFromProduct cascade (env + product + template, defaultValue: true)

    [Test]
    public void DropColumnsRemoved_AllAbsent_DefaultTrue()
    {
        // Env unset, product null, template null -> default true (drop).
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, null, null, defaultValue: true), Is.True);
    }

    [Test]
    public void DropColumnsRemoved_TemplateFalse_ResolvesToFalse()
    {
        // Template flag false -> resolved false.
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, null, false, defaultValue: true), Is.False);
    }

    [Test]
    public void DropColumnsRemoved_EnvFalse_ResolvesToFalse()
    {
        // Env false + product/template null -> false.
        Assert.That(PolicyCascade.ResolveCascadedFlag(false, null, null, defaultValue: true), Is.False);
    }

    #endregion

    #region DropForeignKeysRemovedFromProduct cascade (env + product + template, defaultValue: true)

    [Test]
    public void DropForeignKeysRemoved_TemplateFalse_ResolvesToFalse()
    {
        // Template false suppresses the default-true ambient — the SchemaShears patch case.
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, null, false, defaultValue: true), Is.False);
    }

    [Test]
    public void DropForeignKeysRemoved_EnvFalse_ResolvesToFalse()
    {
        // Env false with product/template absent -> false (env dominates).
        Assert.That(PolicyCascade.ResolveCascadedFlag(false, null, null, defaultValue: true), Is.False);
    }

    [Test]
    public void DropForeignKeysRemoved_AllAbsent_DefaultTrue()
    {
        // No env, no product flag, no template flag -> default true (drop by default).
        Assert.That(PolicyCascade.ResolveCascadedFlag(null, null, null, defaultValue: true), Is.True);
    }

    #endregion

    #region ResolveCascadedFlag
    [Test] public void Cascade_AllAbsent_ReturnsDefault_True()  => Assert.That(PolicyCascade.ResolveCascadedFlag(null,null,null,true), Is.True);
    [Test] public void Cascade_AllAbsent_ReturnsDefault_False() => Assert.That(PolicyCascade.ResolveCascadedFlag(null,null,null,false), Is.False);
    [Test] public void Cascade_EnvFalse_ProductTrue_StaysFalse() => Assert.That(PolicyCascade.ResolveCascadedFlag(false,true,null,true), Is.False);
    [Test] public void Cascade_EnvTrue_ProductFalse_False()      => Assert.That(PolicyCascade.ResolveCascadedFlag(true,false,null,false), Is.False);
    [Test] public void Cascade_DefaultFalse_EnvTrue_Enables()    => Assert.That(PolicyCascade.ResolveCascadedFlag(true,null,null,false), Is.True);
    [Test] public void Cascade_TemplateFalse_Tightens()          => Assert.That(PolicyCascade.ResolveCascadedFlag(null,null,false,true), Is.False);
    [Test] public void Cascade_TemplateTrue_CannotBeatAncestorFalse() => Assert.That(PolicyCascade.ResolveCascadedFlag(false,null,true,false), Is.False);
    #endregion

    #region ResolveCascadedPolicy (most-specific-wins, WHOLE object) + env-tier composition

    // Deliberately NOT the semantics of ResolveCascadedFlag above: no veto, no combining. The nearest
    // non-null level is returned entire and the levels below it are never consulted.
    private static RebuildPolicy Rebuild(string mode, int? threshold = null, bool onOrderMismatch = false) =>
        new() { Mode = mode, Threshold = threshold, OnOrderMismatch = onOrderMismatch };

    [Test]
    public void RebuildPolicy_TableWinsOverEveryHigherLevel()
    {
        var table = Rebuild("ALWAYS");
        Assert.That(PolicyCascade.ResolveCascadedPolicy(Rebuild("NEVER"), Rebuild("THRESHOLD", 5), Rebuild("NEVER"), table),
            Is.SameAs(table));
    }

    [Test]
    public void RebuildPolicy_TemplateWinsWhenTableIsNull()
    {
        var template = Rebuild("THRESHOLD", 2);
        Assert.That(PolicyCascade.ResolveCascadedPolicy(Rebuild("NEVER"), Rebuild("ALWAYS"), template, null),
            Is.SameAs(template));
    }

    [Test]
    public void RebuildPolicy_ProductWinsWhenTableAndTemplateAreNull()
    {
        var product = Rebuild("ALWAYS");
        Assert.That(PolicyCascade.ResolveCascadedPolicy(Rebuild("NEVER"), product, null, null), Is.SameAs(product));
    }

    [Test]
    public void RebuildPolicy_EnvIsTheLastResortBeforeTheDefault()
    {
        var env = Rebuild("THRESHOLD", 9);
        Assert.That(PolicyCascade.ResolveCascadedPolicy(env, null, null, null), Is.SameAs(env));
    }

    [Test]
    public void RebuildPolicy_AllLevelsNull_YieldsNever()
    {
        var resolved = PolicyCascade.ResolveCascadedPolicy(null, null, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.Not.Null, "callers must never have to null-check the resolved policy");
            Assert.That(resolved.Mode, Is.EqualTo("NEVER"));
            Assert.That(resolved.Threshold, Is.Null);
            Assert.That(resolved.OnOrderMismatch, Is.False);
        });
    }

    [Test]
    public void RebuildPolicy_TableDoesNotInheritAHigherLevelsThreshold()
    {
        // THE case this resolver exists to get right. The product asks for THRESHOLD 5; the table
        // overrides with ALWAYS and nothing else. If the levels blended field-by-field the table would
        // silently acquire Threshold 5 -- a trigger its author never wrote. It takes its policy WHOLE.
        var resolved = PolicyCascade.ResolveCascadedPolicy(
            env: null, product: Rebuild("THRESHOLD", 5), template: null, table: Rebuild("ALWAYS"));

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Mode, Is.EqualTo("ALWAYS"));
            Assert.That(resolved.Threshold, Is.Null,
                "the product's Threshold must NOT leak into a table that declared its own policy");
        });
    }

    [Test]
    public void RebuildPolicy_TableDoesNotInheritAHigherLevelsOnOrderMismatch()
    {
        var resolved = PolicyCascade.ResolveCascadedPolicy(
            env: null, product: Rebuild("NEVER", onOrderMismatch: true), template: null, table: Rebuild("ALWAYS"));

        Assert.That(resolved.OnOrderMismatch, Is.False,
            "composition is WITHIN a level -- an order-mismatch trigger does not cross the cascade");
    }

    [Test]
    public void EnvRebuildPolicy_AbsentWhenNoKeyIsSet()
    {
        // An all-defaults object here would shadow a product or template policy that the operator never
        // meant to override, so "nothing configured" has to stay null rather than become NEVER.
        Assert.That(PolicyCascade.ReadEnvRebuildPolicy(Cfg()), Is.Null);
    }

    [Test]
    public void EnvRebuildPolicy_ComposesTheThreeKeysIntoOnePolicy()
    {
        var policy = PolicyCascade.ReadEnvRebuildPolicy(Cfg(
            ("RebuildPolicyMode", "threshold"),
            ("RebuildPolicyThreshold", "4"),
            ("RebuildPolicyOnOrderMismatch", "true")));

        Assert.Multiple(() =>
        {
            Assert.That(policy.Mode, Is.EqualTo("THRESHOLD"), "the mode is upper-cased to the authored form");
            Assert.That(policy.Threshold, Is.EqualTo(4));
            Assert.That(policy.OnOrderMismatch, Is.True);
        });
    }

    // A threshold that is not a whole number read as unset, so the policy ran with its default and nothing said so -- the
    // same trap a mistyped drop setting was.
    [Test]
    public void EnvRebuildPolicy_AThresholdThatIsNotANumber_StopsTheRunNamingTheSetting()
    {
        var e = Assert.Throws<RunFailedException>(() => PolicyCascade.ReadEnvRebuildPolicy(Cfg(("RebuildPolicyThreshold", "1O"))));
        Assert.That(e.Message, Does.Contain("RebuildPolicyThreshold").And.Contain("'1O'"));
    }

    [Test]
    public void EnvRebuildPolicy_OnOrderMismatchAloneStillProducesAPolicy()
    {
        var policy = PolicyCascade.ReadEnvRebuildPolicy(Cfg(("RebuildPolicyOnOrderMismatch", "true")));

        Assert.Multiple(() =>
        {
            Assert.That(policy, Is.Not.Null);
            Assert.That(policy.Mode, Is.EqualTo("NEVER"), "an unset mode stays at the default");
            Assert.That(policy.OnOrderMismatch, Is.True);
        });
    }

    // SS-TBL-001 checks the package's policies, never the environment's, so a THRESHOLD whose threshold does not parse used
    // to deploy with no threshold and nothing said. The run stops instead, naming the setting.
    [Test]
    public void EnvRebuildPolicy_ThresholdModeWithAThresholdThatDoesNotParse_StopsTheRun()
    {
        var e = Assert.Throws<RunFailedException>(() => PolicyCascade.ReadEnvRebuildPolicy(Cfg(
            ("RebuildPolicyMode", "THRESHOLD"), ("RebuildPolicyThreshold", "banana"))));

        Assert.That(e.Message, Does.Contain("RebuildPolicyThreshold").And.Contain("'banana'"));
    }

    #endregion
}
