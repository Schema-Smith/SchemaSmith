// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NSubstitute;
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

    // Through the real command-line parser. On Windows the line arrives as typed; on Linux and macOS .NET rebuilds it from
    // the arguments, wrapping one that holds a quote and escaping that quote as \". Both give the same entries. A value wrapped
    // whole in quotes is, on PostgreSQL, one quoted name, as it is in SQL.
    [TestCase("SchemaQuench --Drift --Tables:\"a,b\",c", Platform.PostgreSQL, "\"a,b\"|c")]
    [TestCase("SchemaQuench --Drift \"--Tables:\\\"a,b\\\",c\"", Platform.PostgreSQL, "\"a,b\"|c")]
    [TestCase("SchemaQuench --Drift --Tables:c,\"a,b\"", Platform.PostgreSQL, "c|\"a,b\"")]
    [TestCase("SchemaQuench --Drift \"--Tables:c,\\\"a,b\\\"\"", Platform.PostgreSQL, "c|\"a,b\"")]
    [TestCase("SchemaQuench --Drift --Tables:\"public.orders\"", Platform.PostgreSQL, "\"public.orders\"")]
    [TestCase("SchemaQuench --Drift --Tables:\"dbo.Orders,dbo.Lines\"", Platform.SqlServer, "dbo.Orders|dbo.Lines")]
    [TestCase("SchemaQuench --Drift --Tables:[a,b],c", Platform.SqlServer, "[a,b]|c")]
    [TestCase("SchemaQuench --Drift", Platform.SqlServer, null)]
    public void TheTablesSwitch_ReadsTheSameEntries_AsWindowsAndUnixPassThem(string commandLine, Platform platform, string expected)
    {
        lock (Schema.Isolators.FactoryContainer.SharedLockObject)
        {
            var environment = NSubstitute.Substitute.For<Schema.Isolators.IEnvironment>();
            environment.CommandLine.Returns(commandLine);
            Schema.Isolators.FactoryContainer.Register(environment);
            try
            {
                var entries = TableScope.FromCommandLine(platform);
                Assert.That(entries == null ? null : string.Join("|", entries), Is.EqualTo(expected));
            }
            finally
            {
                Schema.Isolators.FactoryContainer.Unregister<Schema.Isolators.IEnvironment>();
            }
        }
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

    // Since #805 extraction writes the token quoted where a name goes, so an entry built from a declared name arrives
    // quoted. Every spelling names the same table, whichever way the package wrote it, and is reported one way.
    [TestCase("[{{SchemaName}}].[Orders]")]
    [TestCase("{{SchemaName}}.[Orders]")]
    [TestCase("[{{SchemaName}}].Orders")]
    [TestCase("{{SchemaName}}.Orders")]
    public void OnSqlServer_TheSchemaNameToken_QuotedOrBare_NamesTheTemplatesTable(string entry)
    {
        foreach (var declared in new[] { "[{{SchemaName}}]", "{{SchemaName}}" })
        {
            var template = SqlServer("Tenant", (declared, "[Orders]"), (declared, "[Lines]"));
            var scope = new TableScope([entry], Platform.SqlServer);
            Assert.Multiple(() =>
            {
                Assert.That(scope.Apply([template], out _), Is.Empty, $"{entry} against {declared}");
                Assert.That(Kept(template), Is.EqualTo(new[] { "[Orders]" }));
                Assert.That(scope.Matched, Is.EqualTo(new[] { "{{SchemaName}}.Orders" }));
            });
        }
    }

    [TestCase("\"{{SchemaName}}\".\"orders\"")]
    [TestCase("{{SchemaName}}.\"orders\"")]
    [TestCase("\"{{SchemaName}}\".orders")]
    [TestCase("{{SchemaName}}.orders")]
    public void OnPostgreSql_TheSchemaNameToken_QuotedOrBare_NamesTheTemplatesTable(string entry)
    {
        foreach (var declared in new[] { "\"{{SchemaName}}\"", "{{SchemaName}}" })
        {
            var template = new PostgreSqlTemplate { Name = "Tenant" };
            template.Tables.Add(new PostgreSqlTable { Schema = declared, Name = "orders" });
            template.Tables.Add(new PostgreSqlTable { Schema = declared, Name = "lines" });
            var scope = new TableScope([entry], Platform.PostgreSQL);
            Assert.Multiple(() =>
            {
                Assert.That(scope.Apply([template], out _), Is.Empty, $"{entry} against {declared}");
                Assert.That(Kept(template), Is.EqualTo(new[] { "orders" }));
                Assert.That(scope.Matched, Is.EqualTo(new[] { "{{SchemaName}}.orders" }));
            });
        }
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
