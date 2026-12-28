// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

// The engines' audit rows spelled one object several ways: SQL Server bracketed some parts and not others, and the MySQL
// family put the database in front of some names. Every section of the summary and the drift report now uses the
// package's spelling, so a row matches the package entry it is about.
[TestFixture]
public class ObjectNameSpellingTests
{
    [TestCase("column", "[dbo].[Plans].[ZzHandCol]", "[dbo].[Plans].[ZzHandCol]")]
    [TestCase("index", "[dbo].[Plans].IX_ZzHand_Plans", "[dbo].[Plans].[IX_ZzHand_Plans]")]
    [TestCase("table", "dbo.Plans", "[dbo].[Plans]")]
    [TestCase("index", "[dbo].[Odd]]Name].IX", "[dbo].[Odd]]Name].[IX]")]
    public void SqlServer_BracketsEveryPart(string type, string written, string expected) =>
        Assert.That(ObjectNameSpelling.ForPackage(Platform.SqlServer, type, written, "wouldDrop", "Shop"), Is.EqualTo(expected));

    // A column's unnamed check or default and a temporal table's retention are named after what they belong to; the
    // suffix says which, and is not part of the last name.
    [TestCase(Platform.SqlServer, "constraint", "dbo.Child.Extra (check)", "[dbo].[Child].[Extra] (check)")]
    [TestCase(Platform.SqlServer, "constraint", "dbo.Child.Extra (default)", "[dbo].[Child].[Extra] (default)")]
    [TestCase(Platform.SqlServer, "temporal", "dbo.Parent (retention)", "[dbo].[Parent] (retention)")]
    [TestCase(Platform.SqlServer, "column", "dbo.Prices.Amount (USD)", "[dbo].[Prices].[Amount (USD)]")]
    [TestCase(Platform.PostgreSQL, "constraint", "\"public\".\"child\".\"extra\" (default)", "public.child.extra (default)")]
    public void ASuffixNamingWhatTheRowIsAbout_StaysOutsideTheName(Platform platform, string type, string written, string expected) =>
        Assert.That(ObjectNameSpelling.ForPackage(platform, type, written, "created", "Shop"), Is.EqualTo(expected),
            "only the suffixes the audit rows append are set aside; a name that merely ends in parentheses is a name");

    [TestCase("column", "Plans.ZzHandCol", "Plans.ZzHandCol")]
    [TestCase("column", "shop.Plans.ZzHandCol", "Plans.ZzHandCol")]
    [TestCase("index", "`shop`.`Plans`.`IX_ZzHand_Plans`", "Plans.IX_ZzHand_Plans")]
    [TestCase("table", "shop.Plans", "Plans")]
    [TestCase("column", "shop.id", "shop.id")]
    [TestCase("table", "shop", "shop")]
    public void MySqlFamily_NamesNoDatabase_AndQuotesNothing(string type, string written, string expected) =>
        Assert.That(ObjectNameSpelling.ForPackage(Platform.MySQL, type, written, "dropSuppressed", "shop"), Is.EqualTo(expected),
            "a table named like its database keeps its name: only a part beyond what the type needs is the database");

    [TestCase("column", "public.plans.zz_hand_col", "public.plans.zz_hand_col")]
    [TestCase("index", "\"public\".\"Plans\".\"IX\"", "public.Plans.IX")]
    public void PostgreSql_QuotesNothing(string type, string written, string expected) =>
        Assert.That(ObjectNameSpelling.ForPackage(Platform.PostgreSQL, type, written, "wouldModify", "app"), Is.EqualTo(expected));

    // A foreign key left to the deploy that set it aside is named as the package names it, as its restore would be.
    [TestCase("waiting")]
    [TestCase("created")]
    public void AForeignKeyRow_IsNamedAsThePackageNamesIt(string action) =>
        Assert.That(ObjectNameSpelling.ForPackage(Platform.PostgreSQL, "foreignKey", "\"app\".\"Lines\".\"FK_Lines\"", action, "app"), Is.EqualTo("app.Lines.FK_Lines"));

    [TestCase("table drop", "shop.Plans", "destructive", "the AcceptDestructive key is db.table")]
    [TestCase("column", "Plans.c (MySQL 8.0.13 expression default)", "downgraded", "a downgrade carries prose")]
    [TestCase("database", "shop", "wouldModify", "a database has no path to respell")]
    public void RowsThatAreNotAnObjectChange_KeepTheirText(string type, string written, string action, string why) =>
        Assert.That(ObjectNameSpelling.ForPackage(Platform.MySQL, type, written, action, "shop"), Is.EqualTo(written), why);

    [Test]
    public void SplitQualifiedParts_SplitsOnlyOutsideDelimiters()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Identifier.SplitQualifiedParts("[my.schema].[T].C", Platform.SqlServer), Is.EqualTo(new[] { "my.schema", "T", "C" }));
            Assert.That(Identifier.SplitQualifiedParts("`a``b`.c", Platform.MySQL), Is.EqualTo(new[] { "a`b", "c" }));
            Assert.That(Identifier.SplitQualifiedParts("\"x.y\".z", Platform.PostgreSQL), Is.EqualTo(new[] { "x.y", "z" }));
        });
    }

    // Tenants of one schema template that need the same change share a plan; the bracketed spelling must not split them.
    [Test]
    public void TheDriftPlan_OfTwoTenants_IsTheSame_WithBracketedNames()
    {
        var acme = DriftVerdict.Fingerprint([("column", "[acme].[Orders].[Note]", "create")], "acme");
        var beta = DriftVerdict.Fingerprint([("column", "[beta].[Orders].[Note]", "create")], "beta");
        Assert.That(acme, Is.EqualTo(beta));
    }

    [Test]
    public void TheDriftPlan_OfTwoTenants_IsTheSame_ForATableNamedLikeOneOfThem()
    {
        var acme = DriftVerdict.Fingerprint([("column", "acme.Orders.orders", "create")], "acme");
        var orders = DriftVerdict.Fingerprint([("column", "orders.Orders.orders", "create")], "orders");
        Assert.That(acme, Is.EqualTo(orders));
    }

    // #781: a preview only prints a rename, so a later step can name the object, or what belongs to it, by its old name.
    [Test]
    public void APreview_NamesWhatItWouldChangeAfterARename_AsTheDeployDoes()
    {
        var rows = new List<ChangeAuditRow>
        {
            new("table", "[dbo].[Orders2]", "wouldRename", Detail: "[dbo].[Orders]"),
            new("column", "[dbo].[Orders].[Total]", "wouldRename", Detail: "[dbo].[Orders].[Amount]"),
            new("column", "[dbo].[orders].[Amount]", "wouldModify"),
            new("index", "[dbo].[Orders].[IX_Amount]", "wouldModify"),
            new("constraint", "[dbo].[Orders].[Amount] (default)", "wouldModify"),
            new("table", "[dbo].[OrdersArchive]", "wouldModify"),
            new("column", "[dbo].[Orders].[Amount]", "modified"),
        };
        var respelled = ObjectNameSpelling.WithPreviewRenames(Platform.SqlServer, rows);
        Assert.That(respelled.Take(2).Select(r => r.Detail), Is.EqualTo(new[] { "[dbo].[Orders]", "[dbo].[Orders2].[Amount]" }),
            "the table rename keeps its old name; the column rename's old name follows the table");
        var result = respelled.Select(r => r.ObjectName).ToList();
        Assert.That(result, Is.EqualTo(new[]
        {
            "[dbo].[Orders2]", "[dbo].[Orders2].[Total]",
            "[dbo].[Orders2].[Total]", "[dbo].[Orders2].[IX_Amount]", "[dbo].[Orders2].[Total] (default)",
            "[dbo].[OrdersArchive]", "[dbo].[Orders].[Amount]",
        }), "an old-name row is respelled, a similar name is not, and a real deploy's row is left alone");
    }

    // An index is often named after its column: renaming one must not respell the other.
    [Test]
    public void APreview_RespellsOnlyTheKindOfObjectThatWasRenamed()
    {
        var rows = new List<ChangeAuditRow>
        {
            new("index", "orders.ix_total", "wouldRename", Detail: "orders.total"),
            new("column", "orders.code", "wouldRename", Detail: "orders.label"),
            new("column", "orders.total", "wouldModify"),
            new("index", "orders.total", "wouldModify"),
            new("index", "orders.label", "wouldDrop"),
            new("column", "orders.label", "wouldModify"),
            new("constraint", "orders.label (check)", "wouldModify"),
        };
        Assert.That(ObjectNameSpelling.WithPreviewRenames(Platform.MySQL, rows).Skip(2).Select(r => r.ObjectName), Is.EqualTo(new[]
        {
            "orders.total", "orders.ix_total", "orders.label", "orders.code", "orders.code (check)",
        }), "a column keeps its name through an index rename, and an index keeps its name through a column rename");
    }

    [Test]
    public void APreview_OnPostgreSql_MatchesARenamedNameExactly()
    {
        var rows = new List<ChangeAuditRow>
        {
            new("table", "public.t2", "wouldRename", Detail: "public.t"),
            new("column", "public.t.a", "wouldModify"),
            new("column", "public.T.a", "wouldModify"),
        };
        Assert.That(ObjectNameSpelling.WithPreviewRenames(Platform.PostgreSQL, rows).Select(r => r.ObjectName),
            Is.EqualTo(new[] { "public.t2", "public.t2.a", "public.T.a" }));
    }

    [Test]
    public void ARunWithNoRename_IsUnchanged()
    {
        var rows = new List<ChangeAuditRow> { new("column", "Plans.ZzHandCol", "wouldDrop") };
        Assert.That(ObjectNameSpelling.WithPreviewRenames(Platform.MySQL, rows), Is.SameAs(rows));
    }
}
