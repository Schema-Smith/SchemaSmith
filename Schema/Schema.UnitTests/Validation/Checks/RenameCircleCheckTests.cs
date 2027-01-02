// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

[TestFixture]
public class RenameCircleCheckTests
{
    private static Table Table(Platform platform, string name, string old = null, string gate = null, string schema = null, params (string Name, string Old, string Gate)[] columns)
    {
        Table table = platform switch
        {
            Platform.SqlServer => new SqlServerTable { Schema = schema ?? "dbo" },
            Platform.PostgreSQL => new PostgreSqlTable { Schema = schema ?? "public" },
            _ => new MySqlTable(),
        };
        (table.Name, table.OldName, table.ShouldApplyExpression) = (name, old, gate);
        foreach (var (column, was, when) in columns)
        {
            Column added = platform switch { Platform.SqlServer => new SqlServerColumn(), Platform.PostgreSQL => new PostgreSqlColumn(), _ => new MySqlColumn() };
            (added.Name, added.OldName, added.ShouldApplyExpression) = (column, was, when);
            table.Columns.Add(added);
        }
        return table;
    }

    private static Finding[] Run(Platform platform, bool indexOnly, params Table[] tables)
    {
        var template = new Template { Name = "Main", IndexOnlyTableQuenches = indexOnly };
        template.Tables.AddRange(tables);
        return new RenameCircleCheck().Run(new ValidationContext(new Product { Name = "Acme", Platform = platform }, [template], "pkg")).ToArray();
    }

    private static Finding[] Run(Platform platform, params Table[] tables) => Run(platform, false, tables);

    [TestCase(Platform.SqlServer, "[b]", "[a]")]
    [TestCase(Platform.PostgreSQL, "\"b\"", "a")]
    [TestCase(Platform.MySQL, "`b`", "a")]
    [TestCase(Platform.MariaDb, "b", "a")]
    public void TwoTablesThatExchangeNames_AreAnError(Platform platform, string b, string a)
    {
        var finding = Run(platform, Table(platform, "a", b), Table(platform, "b", a), Table(platform, "c", "a")).Single();

        Assert.Multiple(() =>
        {
            Assert.That((finding.Code, finding.Severity), Is.EqualTo(("SS-REN-001", Severity.Error)));
            Assert.That(finding.Message, Does.Contain("'a' from 'b'").And.Contain("'b' from 'a'").And.Contain("third name").And.Not.Contain("'c' from"));
        });
    }

    [Test]
    public void ThreeColumnsInACircle_AreAnError_NamedWithTheirTable()
    {
        var finding = Run(Platform.PostgreSQL, Table(Platform.PostgreSQL, "t", columns: [("a", "c", null), ("b", "a", null), ("c", "b", null)])).Single();
        Assert.That((finding.Severity, finding.Location), Is.EqualTo((Severity.Error, "Template 'Main' / Table 't'")));
    }

    [Test]
    public void ACircleThatAnExpressionCanOpen_IsAWarning()
    {
        Assert.That(Run(Platform.PostgreSQL, Table(Platform.PostgreSQL, "a", "b", "1 = 0"), Table(Platform.PostgreSQL, "b", "a")).Single().Severity, Is.EqualTo(Severity.Warning));
        Assert.That(Run(Platform.PostgreSQL, Table(Platform.PostgreSQL, "t", columns: [("a", "b", "1 = 0"), ("b", "a", null)])).Single().Severity, Is.EqualTo(Severity.Warning));
    }

    // Whether A and a are one name is the database's to say, except for a column of MySQL and MariaDB.
    [TestCase(Platform.SqlServer, Severity.Warning, Severity.Warning)]
    [TestCase(Platform.MySQL, Severity.Warning, Severity.Error)]
    public void ACircleThatClosesOnlyWhereCaseDoesNotCount_IsAWarning(Platform platform, Severity tables, Severity columns)
    {
        Assert.That(Run(platform, Table(platform, "a", "B"), Table(platform, "b", "a")).Single().Severity, Is.EqualTo(tables));
        Assert.That(Run(platform, Table(platform, "t", columns: [("a", "B", null), ("b", "a", null)])).Single().Severity, Is.EqualTo(columns));
    }

    [Test]
    public void OnPostgreSql_NamesThatDifferInCase_AreTwoNames()
    {
        Assert.That(Run(Platform.PostgreSQL, Table(Platform.PostgreSQL, "a", "B"), Table(Platform.PostgreSQL, "b", "a")), Is.Empty);
        Assert.That(Run(Platform.PostgreSQL, Table(Platform.PostgreSQL, "a", "A"), Table(Platform.PostgreSQL, "A", "a")), Has.Length.EqualTo(1));
    }

    [Test]
    public void ChainsOtherSchemasOwnNamesAndIndexOnlyTemplates_AreNoCircle()
    {
        const Platform pg = Platform.PostgreSQL;
        Assert.Multiple(() =>
        {
            Assert.That(Run(pg, Table(pg, "b", "a"), Table(pg, "c", "b"), Table(pg, "d", "c"), Table(pg, "e", "d"), Table(pg, "a")), Is.Empty);
            Assert.That(Run(pg, Table(pg, "a", "b"), Table(pg, "b", "a", schema: "other")), Is.Empty);
            Assert.That(Run(pg, Table(pg, "a", "a"), Table(pg, "b", ""), Table(pg, "c", columns: [("x", "x", null), ("y", " ", null)])), Is.Empty);
            Assert.That(Run(pg, true, Table(pg, "a", "b"), Table(pg, "b", "a")), Is.Empty);
        });
    }

    [Test]
    public void TheCheckIsRegistered() => Assert.That(ValidationCheckRegistry.Default().OfType<RenameCircleCheck>(), Has.Exactly(1).Items);
}
