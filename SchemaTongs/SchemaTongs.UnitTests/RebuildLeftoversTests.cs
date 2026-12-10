// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;

namespace SchemaTongs.UnitTests;

// MySQL and MariaDB rebuild a table through two working tables named by LEFT(name, 45) and a suffix: the shadow
// (<name>_SchemaSmithRebuild) before the swap, the parked copy (<name>_SchemaSmithOld) after it. A run stopped between
// leaves one behind, and an extraction must not cast it into the package as a table of its own.
[TestFixture]
public class RebuildLeftoversTests
{
    [Test]
    public void AShadowBesideItsTable_IsALeftoverOfThatTable()
    {
        var found = RebuildLeftovers.Find(["p", "p_SchemaSmithRebuild"]);

        Assert.That(found.Keys, Is.EquivalentTo(new[] { "p_SchemaSmithRebuild" }));
        Assert.That(found["p_SchemaSmithRebuild"], Is.EqualTo(new RebuildLeftovers.Leftover("p_SchemaSmithRebuild", RebuildLeftovers.Kind.Shadow, "p")));
    }

    [Test]
    public void AParkedCopyBesideItsTable_IsALeftoverOfThatTable()
    {
        var found = RebuildLeftovers.Find(["c", "p", "p_SchemaSmithOld"]);

        Assert.That(found["p_SchemaSmithOld"], Is.EqualTo(new RebuildLeftovers.Leftover("p_SchemaSmithOld", RebuildLeftovers.Kind.Parked, "p")));
        Assert.That(found.ContainsKey("c") || found.ContainsKey("p"), Is.False, "an ordinary table is not a leftover");
    }

    // A rebuild names its working tables from the name the package declares. Under lower_case_table_names 2 the stored
    // name keeps the case it was created with, so the two can differ in case, and the server takes them as one table.
    [Test]
    public void ALeftoverNamedInAnotherCase_IsOfThatTable_WhenTheServerComparesNamesWithoutCase()
    {
        var found = RebuildLeftovers.Find(["Orders", "orders_SchemaSmithRebuild"], namesIgnoreCase: true);

        Assert.That(found["orders_SchemaSmithRebuild"].BaseTable, Is.EqualTo("Orders"));
    }

    [Test]
    public void ALeftoverNamedInAnotherCase_IsOfNoTable_WhenTheServerComparesNamesExactly()
    {
        var found = RebuildLeftovers.Find(["Orders", "orders_SchemaSmithRebuild"], namesIgnoreCase: false);

        Assert.That(found["orders_SchemaSmithRebuild"].BaseTable, Is.Null);
    }

    [Test]
    public void ASuffixedTableWithNoBase_IsFound_WithNoBase()
    {
        var found = RebuildLeftovers.Find(["orders_SchemaSmithOld"]);

        Assert.That(found["orders_SchemaSmithOld"].BaseTable, Is.Null);
    }

    // The rebuild keeps the first 45 characters of a longer name, so the base is the one table those 45 begin.
    [Test]
    public void ALongName_IsMatchedOnItsFirst45Characters()
    {
        var name = new string('a', 45) + "_and_more";
        var leftover = new string('a', 45) + "_SchemaSmithRebuild";

        var found = RebuildLeftovers.Find([name, leftover]);

        Assert.That(found[leftover].BaseTable, Is.EqualTo(name));
    }

    [Test]
    public void AShortPrefix_MatchesOnlyTheTableOfExactlyThatName()
    {
        var found = RebuildLeftovers.Find(["pa", "p_SchemaSmithOld"]);

        Assert.That(found["p_SchemaSmithOld"].BaseTable, Is.Null, "pa begins with p, but the rebuild of pa would name its copy pa_SchemaSmithOld");
    }

    // Two long tables that share their first 45 characters share the working names too: which one left it cannot be told.
    [Test]
    public void TwoTablesSharingTheFirst45Characters_GiveNoBase()
    {
        var stem = new string('b', 45);
        var found = RebuildLeftovers.Find([stem + "_one", stem + "_two", stem + "_SchemaSmithOld"]);

        Assert.That(found[stem + "_SchemaSmithOld"].BaseTable, Is.Null);
    }

    // With lower_case_table_names set the engine stores the names in lower case.
    [Test]
    public void ALowerCaseSuffix_IsALeftoverToo()
    {
        var found = RebuildLeftovers.Find(["p", "p_schemasmithold"]);

        Assert.That(found["p_schemasmithold"].BaseTable, Is.EqualTo("p"));
    }

    [Test]
    public void ATableThatOnlyContainsTheSuffix_IsNotALeftover()
    {
        var found = RebuildLeftovers.Find(["p", "p_SchemaSmithOld_archive", "x_SchemaSmithRebuilder"]);

        Assert.That(found, Is.Empty);
    }

    [TestCase("`p_SchemaSmithOld`", "`p`")]
    [TestCase("p_SchemaSmithOld", "p")]
    [TestCase("`c`", null)]
    [TestCase("`orders_SchemaSmithOld`", null)]
    public void AKeyReferencingAParkedCopy_IsPointedAtItsTable_InTheSameQuoting(string relatedTable, string expected)
    {
        var found = RebuildLeftovers.Find(["c", "p", "p_SchemaSmithOld", "orders_SchemaSmithOld", "p_SchemaSmithRebuild"]);

        Assert.That(RebuildLeftovers.ParkedCopyBase(found, relatedTable), Is.EqualTo(expected));
    }

    [Test]
    public void AKeyReferencingAShadow_IsLeftAsItIs()
    {
        var found = RebuildLeftovers.Find(["p", "p_SchemaSmithRebuild"]);

        Assert.That(RebuildLeftovers.ParkedCopyBase(found, "`p_SchemaSmithRebuild`"), Is.Null);
        Assert.That(found.Values.Single().Kind, Is.EqualTo(RebuildLeftovers.Kind.Shadow));
    }

    // The catalog reports a trigger's table and a key's referenced table in columns of their own, which a server that
    // compares names without case may give in another case than the table list did.
    [TestCase(true, "`p`")]
    [TestCase(false, null)]
    public void ALeftoverLookedUpInAnotherCase_IsFound_OnlyWhenTheServerComparesNamesWithoutCase(bool namesIgnoreCase, string expected)
    {
        var found = RebuildLeftovers.Find(["p", "p_SchemaSmithOld"], namesIgnoreCase);

        Assert.Multiple(() =>
        {
            Assert.That(found.TryGetValue("P_SCHEMASMITHOLD", out var trigger) ? trigger.BaseTable : null, Is.EqualTo(expected?.Trim('`')));
            Assert.That(RebuildLeftovers.ParkedCopyBase(found, "`P_SchemaSmithOld`"), Is.EqualTo(expected));
        });
    }

    [TestCase("`app`", "App", false, true)]
    [TestCase("`app`", "App", true, false)]
    [TestCase("`App`", "App", false, false)]
    [TestCase("other", "App", true, true)]
    [TestCase("``", "App", false, false)]
    [TestCase(null, "App", false, false)]
    public void AKeysDatabase_IsAnotherOne_AsTheServerComparesNames(string relatedSchema, string thisDatabase, bool namesIgnoreCase, bool expected) =>
        Assert.That(RebuildLeftovers.InAnotherDatabase(relatedSchema, thisDatabase, namesIgnoreCase), Is.EqualTo(expected));
}
