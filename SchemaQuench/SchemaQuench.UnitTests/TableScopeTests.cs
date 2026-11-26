// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Schema.Domain;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;

namespace SchemaQuench.UnitTests;

// Target:Tables: which declared tables an entry names, and how a command-line list splits.
[TestFixture]
public class TableScopeTests
{
    private static SqlServerTemplate SqlServer(string name, params (string Schema, string Name)[] tables)
    {
        var template = new SqlServerTemplate { Name = name };
        foreach (var (schema, table) in tables) template.Tables.Add(new SqlServerTable { Schema = schema, Name = table });
        return template;
    }

    private static List<string> Kept(Template template) => template.Tables.Select(t => t.Name).ToList();

    [TestCase("[dbo].[Orders]", Platform.SqlServer, "[dbo].[Orders]")]
    [TestCase("Orders, dbo.Lines ,", Platform.SqlServer, "Orders|dbo.Lines")]
    [TestCase("[a,b],[c]]d,e]", Platform.SqlServer, "[a,b]|[c]]d,e]")]
    [TestCase("\"a,b\",c", Platform.PostgreSQL, "\"a,b\"|c")]
    [TestCase("\"a\"\",b\",c", Platform.PostgreSQL, "\"a\"\",b\"|c")]
    [TestCase("`a,b`,c", Platform.MySQL, "`a,b`|c")]
    [TestCase("[a,b]", Platform.PostgreSQL, "[a|b]")]
    public void ACommandLineList_SplitsAtCommasOutsideTheEnginesQuotes(string value, Platform platform, string expected)
    {
        Assert.That(string.Join("|", TableScope.SplitList(value, platform)), Is.EqualTo(expected));
    }

    [Test]
    public void AnEntry_NamesATableBareOrQuoted_ByNameAloneOrWithItsSchema()
    {
        var template = SqlServer("Main", ("[dbo]", "[Orders]"), ("[sales]", "[Orders]"), ("[dbo]", "[odd.name]"), ("[dbo]", "[Lines]"));
        var scope = new TableScope(["sales.Orders", "[dbo].[odd.name]"], Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Apply([template], out var leftOut), Is.Empty);
            Assert.That(template.Tables.Select(t => $"{((SqlServerTable)t).Schema}.{t.Name}"), Is.EquivalentTo(new[] { "[sales].[Orders]", "[dbo].[odd.name]" }));
            Assert.That(leftOut["Main"].Select(t => $"{((SqlServerTable)t).Schema}.{t.Name}"), Is.EquivalentTo(new[] { "[dbo].[Orders]", "[dbo].[Lines]" }));
            Assert.That(scope.Matched, Is.EquivalentTo(new[] { "sales.Orders", "dbo.[odd.name]" }), "a dotted name keeps its quotes, so it reads one way");
            Assert.That(template.TableSchema, Does.Contain("odd.name").And.Not.Contain("Lines"), "the table JSON the deploy reads holds only the tables in scope");
        });
    }

    [Test]
    public void ANameAlone_NamesTheTableInEverySchema()
    {
        var template = SqlServer("Main", ("[dbo]", "[Orders]"), ("[sales]", "[Orders]"), ("[dbo]", "[Lines]"));
        new TableScope(["Orders"], Platform.SqlServer).Apply([template], out _);
        Assert.That(Kept(template), Is.EqualTo(new[] { "[Orders]", "[Orders]" }));
    }

    [Test]
    public void ASchemaTemplatesTable_IsNamedWithTheSchemaNameToken()
    {
        var template = SqlServer("Tenant", ("{{SchemaName}}", "[Orders]"), ("{{SchemaName}}", "[Lines]"));
        var scope = new TableScope(["{{SchemaName}}.Orders"], Platform.SqlServer);
        Assert.Multiple(() =>
        {
            Assert.That(scope.Apply([template], out _), Is.Empty);
            Assert.That(Kept(template), Is.EqualTo(new[] { "[Orders]" }));
            Assert.That(scope.Matched, Is.EqualTo(new[] { "{{SchemaName}}.Orders" }));
        });
    }

    // PostgreSQL can hold "Orders" and orders side by side: the exact spelling names one, and case is ignored only when
    // nothing is spelled that way.
    [Test]
    public void AnExactSpelling_Wins_AndCaseIsIgnoredOnlyWithoutOne()
    {
        var template = new PostgreSqlTemplate { Name = "Main" };
        template.Tables.Add(new PostgreSqlTable { Schema = "public", Name = "\"Orders\"" });
        template.Tables.Add(new PostgreSqlTable { Schema = "public", Name = "orders" });
        template.Tables.Add(new PostgreSqlTable { Schema = "public", Name = "lines" });

        new TableScope(["\"Orders\"", "LINES"], Platform.PostgreSQL).Apply([template], out _);
        Assert.That(Kept(template), Is.EqualTo(new[] { "\"Orders\"", "lines" }));
    }

    [Test]
    public void AnEntryNamingNoTable_IsReturned_AndNothingIsChanged()
    {
        var template = SqlServer("Main", ("[dbo]", "[Orders]"), ("[dbo]", "[Lines]"));
        var before = template.TableSchema;
        var unmatched = new TableScope(["Orders", "Typo", "other.Lines"], Platform.SqlServer).Apply([template], out _);
        Assert.Multiple(() =>
        {
            Assert.That(unmatched, Is.EqualTo(new[] { "Typo", "other.Lines" }));
            Assert.That(template.Tables, Has.Count.EqualTo(2));
            Assert.That(template.TableSchema, Is.EqualTo(before));
        });
    }

    // On MySQL and MariaDB a table has no schema of its own, so only a bare name can name one.
    [Test]
    public void OnMySql_AQualifiedEntry_NamesNoTable()
    {
        var template = new MySqlTemplate { Name = "Main" };
        template.Tables.Add(new MySqlTable { Name = "orders" });
        Assert.That(new TableScope(["shop.orders"], Platform.MySQL).Apply([template], out _), Is.EqualTo(new[] { "shop.orders" }));
        Assert.That(new TableScope(["`orders`"], Platform.MySQL).Apply([template], out _), Is.Empty);
    }

    [Test]
    public void ATemplateWithNoTableInScope_IsLeftWithNone_AndAllItsTablesLeftOut()
    {
        var main = SqlServer("Main", ("[dbo]", "[Orders]"));
        var other = SqlServer("Other", ("[dbo]", "[Audit]"));
        new TableScope(["Orders"], Platform.SqlServer).Apply([main, other], out var leftOut);
        Assert.Multiple(() =>
        {
            Assert.That(other.Tables, Is.Empty);
            Assert.That(leftOut["Other"].Select(t => t.Name), Is.EqualTo(new[] { "[Audit]" }));
            Assert.That(leftOut["Main"], Is.Empty);
        });
    }

    [Test]
    public void NoEntries_IsNotAScope()
    {
        Assert.That(new TableScope(["", "  ", null], Platform.SqlServer).IsScoped, Is.False);
    }
}
