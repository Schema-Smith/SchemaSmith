// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

// #753: which tables the product's other templates declare in the database a template is deploying to. Drop-by-absence
// leaves those alone, so a table that moved between templates, or belongs to a template a run leaves out, keeps its rows.
[TestFixture]
public class TablesDeclaredElsewhereTests
{
    private static SqlServerTemplate Template(string name, params (string Schema, string Name)[] tables)
    {
        var template = new SqlServerTemplate { Name = name, DatabaseIdentificationScript = "SELECT 'x'" };
        foreach (var (schema, table) in tables) template.Tables.Add(new SqlServerTable { Schema = schema, Name = table });
        return template;
    }

    private static WorkUnit Unit(string template, string db, string schema = "") => new("primary", db, template, schema);

    private static log4net.ILog _progress;

    private static SqlServerTemplate WithEvents(SqlServerTemplate template, params string[] events)
    {
        foreach (var name in events) template.Events.Add(new Schema.Domain.MySQL.MySqlEvent { Name = name });
        return template;
    }

    private static SqlServerTemplate WithViews(SqlServerTemplate template, string platform, params (string Schema, string Name)[] views)
    {
        foreach (var (schema, name) in views)
        {
            if (platform == "PostgreSQL") template.MaterializedViews.Add(new Schema.Domain.PostgreSQL.PostgreSqlMaterializedView { Schema = schema, Name = name });
            else template.IndexedViews.Add(new SqlServerIndexedView { Schema = schema, Name = name });
        }
        return template;
    }

    private static void WithProbe(System.Action<Probe> body, bool dropEvents = false, bool preventDrop = false, string platform = "SqlServer")
    {
        var package = Path.Join(Path.GetTempPath(), "TablesDeclaredElsewhere");
        var file = Substitute.For<IFile>();
        var productPath = Path.Join(package, "Product.json");
        file.Exists(productPath).Returns(true);
        file.ReadAllText(productPath).Returns($$"""{ "Name": "P", "Platform": "{{platform}}", "ScriptFolders": [] }""");
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["SchemaPackagePath"] = package, ["Target:Server"] = "primary",
                ["DropEventsRemovedFromProduct"] = dropEvents ? "true" : null, ["PreventDrop"] = preventDrop ? "true" : null }).Build());
        var directory = Substitute.For<IDirectory>();
        directory.Exists(package).Returns(true);
        FactoryContainer.Register(file);
        FactoryContainer.Register(directory);
        FactoryContainer.Register(Substitute.For<IEnvironment>());
        _progress = Substitute.For<log4net.ILog>();
        LogFactory.Register("ProgressLog", _progress);
        LogFactory.Register("ErrorLog", Substitute.For<log4net.ILog>());
        try { body(new Probe()); }
        finally
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    [Test]
    public void ATemplateSharingTheDatabase_HasItsTablesListed_AndTheTemplatesOwnAreNot()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var tenant = Template("Tenant", ("[dbo]", "[p_b]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D")];
            probe.MapTemplateDatabases([main, tenant]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_b]") }));
            Assert.That(probe.TablesDeclaredElsewhere(tenant, Unit("Tenant", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_a]") }));
        });
    }

    // PostgreSQL stores the first 63 bytes of a name, and the list is compared with stored names.
    [TestCase("PostgreSQL", 63)]
    [TestCase("SqlServer", 70)]
    public void ALongName_IsListedAsTheServerStoresIt(string platform, int length)
    {
        WithProbe(probe =>
        {
            var name = new string('x', 70);
            var main = Template("Main", ("public", "p_a"));
            var tenant = Template("Tenant", ("{{SchemaName}}", name));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D", name)];
            probe.MapTemplateDatabases([main, tenant]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Does.Contain((name[..length], name[..length])));
        }, platform: platform);
    }

    [Test]
    public void ATemplateInAnotherDatabase_HasNoTablesListed()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var reporting = Template("Reporting", ("[dbo]", "[p_a]"));
            probe.Units["Main"] = [Unit("Main", "App")];
            probe.Units["Reporting"] = [Unit("Reporting", "Reports")];
            probe.MapTemplateDatabases([main, reporting]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "App")), Is.Empty,
                "a same-named table in another database does not keep this database's table");
        });
    }

    // #975: App and app are one database only where the server ignores case.
    [TestCase(true)]
    [TestCase(false)]
    public void ATemplateInADatabaseNamedInAnotherCase_IsInThisOne_WhereTheServerIgnoresCase(bool ignoresCase)
    {
        WithProbe(probe =>
        {
            probe.IgnoresCase = ignoresCase;
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var reporting = Template("Reporting", ("[dbo]", "[p_b]"));
            probe.Units["Main"] = [Unit("Main", "App")];
            probe.Units["Reporting"] = [Unit("Reporting", "app")];
            probe.MapTemplateDatabases([main, reporting]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "App")), ignoresCase ? Is.EqualTo(new[] { ("[dbo]", "[p_b]") }) : Is.Empty);
        });
    }

    [Test]
    public void ASchemaTemplatesTables_AreListedInEachSchemaItDeploysTo()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var tenant = Template("Tenant", ("{{SchemaName}}", "[orders]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D", "[acme]"), Unit("Tenant", "D", "[beta]")];
            probe.MapTemplateDatabases([main, tenant]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")),
                Is.EquivalentTo(new[] { ("[acme]", "[orders]"), ("[beta]", "[orders]"), ("[dbo]", "[orders]") }));
        });
    }

    // Target:Tables: a table the scope left out is still declared, its own template's and a sibling's alike, so no deploy in
    // the scoped preview reads it as removed from the package.
    [Test]
    public void TablesATableScopeLeftOut_AreListedForTheirOwnTemplate_AndForASibling()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"), ("[dbo]", "[p_c]"));
            var tenant = Template("Tenant", ("{{SchemaName}}", "[orders]"), ("{{SchemaName}}", "[lines]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D", "[acme]")];
            probe.MapTemplateDatabases([main, tenant]);
            var unmatched = new TableScope(["p_a", "orders"], Platform.SqlServer).Apply([main, tenant], out var leftOut);
            probe.TablesLeftOut = leftOut;

            Assert.Multiple(() =>
            {
                Assert.That(unmatched, Is.Empty);
                Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")),
                    Is.EquivalentTo(new[] { ("[dbo]", "[p_c]"), ("[acme]", "[orders]"), ("[acme]", "[lines]"), ("[dbo]", "[orders]"), ("[dbo]", "[lines]") }));
                Assert.That(probe.TablesDeclaredElsewhere(tenant, Unit("Tenant", "D", "[acme]")),
                    Is.EquivalentTo(new[] { ("[dbo]", "[p_a]"), ("[dbo]", "[p_c]"), ("[acme]", "[lines]") }));
            });
        });
    }

    [Test]
    public void ATemplateWhoseDatabasesCannotBeListed_HasItsTablesKeptEverywhere_PerSchemaOnesWhereTheOtherDeclaresTables()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var broken = Template("Broken", ("[dbo]", "[p_b]"), ("{{SchemaName}}", "[orders]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Failing.Add("Broken");
            probe.MapTemplateDatabases([main, broken]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_b]"), ("[dbo]", "[orders]") }));
        });
    }

    // Course 7: Tenant reads its databases from a registry database that Registry creates earlier in the same deploy.
    [Test]
    public void ATemplateListedOnceAnEarlierTemplateHasDeployed_IsJudgedByItsDatabases_AndNotWarnedOf()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var tenant = Template("Tenant", ("[dbo]", "[p_b]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "E")];
            probe.Failing.Add("Tenant");
            probe.MapTemplateDatabases([main, tenant]);
            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_b]") }),
                "until Tenant can be listed its tables are kept");

            probe.Failing.Remove("Tenant");
            probe.MapUnmappedTemplatesAgain();
            probe.WarnOfTemplatesNeverMapped();

            Assert.Multiple(() =>
            {
                Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.Empty, "Tenant deploys to E, not D");
                Assert.That(probe.TablesDeclaredElsewhere(tenant, Unit("Tenant", "E")), Is.Empty);
                _progress.DidNotReceiveWithAnyArgs().Warn(default);
            });
        });
    }

    [Test]
    public void ATemplateNeverListed_WhoseTablesWereKept_IsWarnedOfOnce()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var broken = Template("Broken", ("[dbo]", "[p_b]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Failing.Add("Broken");
            probe.MapTemplateDatabases([main, broken]);
            probe.TablesDeclaredElsewhere(main, Unit("Main", "D"));
            probe.MapUnmappedTemplatesAgain();
            probe.WarnOfTemplatesNeverMapped();

            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                "Template Broken: its databases could not be listed, so the other templates kept its tables in every database they deployed to."));
        });
    }

    // The run fails for such a template, but the others deploy: first in the order, before the failure is even reported.
    [Test]
    public void ARequiredTemplateThatMatchesNoDatabase_HasItsTablesKept_AndIsWarnedOf()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var second = Template("Second", ("[dbo]", "[p_b]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Second"] = [];
            probe.MapTemplateDatabases([main, second]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_b]") }));
            probe.MapUnmappedTemplatesAgain();
            probe.WarnOfTemplatesNeverMapped();
            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                "Template Second: it matched no database, so the other templates kept its tables in every database they deployed to."));
        });
    }

    private static SqlServerTemplate Unmatched(SqlServerTemplate template, bool withoutScript)
    {
        template.RequireAtLeastOneTarget = false;
        if (withoutScript) template.DatabaseIdentificationScript = " ";
        return template;
    }

    // The run succeeds for such a template, and a product whose tenants do not exist yet has one on every deploy: only what is
    // really in a database is worth a warning.
    [TestCase(false)]
    [TestCase(true)]
    public void ATemplateThatMayMatchNoDatabase_HasItsTablesKept_AndOnlyTheOnesFoundAreWarnedOf(bool withoutScript)
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var second = Unmatched(Template("Second", ("[dbo]", "[p_b]"), ("[dbo]", "[p_c]")), withoutScript);
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.MapTemplateDatabases([main, second]);

            Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("[dbo]", "[p_b]"), ("[dbo]", "[p_c]") }));
            Assert.That(probe.Enumerated, Does.Not.Contain(withoutScript ? "Second" : ""), "no empty script is run");
            probe.MapUnmappedTemplatesAgain();
            probe.WarnOfTemplatesNeverMapped();
            _progress.DidNotReceiveWithAnyArgs().Warn(default);

            probe.FoundForUnmatched("Second", "table [dbo].[p_b] in database D");
            probe.FoundForUnmatched("Second", "table [dbo].[p_b] in database D");
            probe.WarnOfTemplatesNeverMapped();
            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                "Template Second: it matched no database, so the other templates kept what it declares: table [dbo].[p_b] in database D. "
                + "To have it dropped, take its file out of the package."));
        });
    }

    [Test]
    public void WhatOnlyAnUnmatchedTemplateDeclares_LeavesOutWhatIsDeclaredHereToo()
    {
        WithProbe(probe =>
        {
            var main = WithEvents(Template("Main", ("[dbo]", "[p_a]")), "ev_a");
            var tenant = Template("Tenant", ("dbo", "p_d"));
            var second = WithEvents(Unmatched(Template("Second", ("[dbo]", "[P_A]"), ("[dbo]", "[p_d]"), ("[dbo]", "[p_b]"), ("{{SchemaName}}", "[p_t]")), false), "ev_a", "ev_b");
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D")];
            probe.MapTemplateDatabases([main, tenant, second]);

            Assert.That(probe.DeclaredByUnmatchedOnly(main, Unit("Main", "D")),
                Is.EqualTo(new[] { new UnmatchedDeclaration("Second", "TABLE", "dbo", "p_b"), new UnmatchedDeclaration("Second", "EVENT", "", "ev_b"), new UnmatchedDeclaration("Second", "TABLE", "dbo", "p_t") }));
        }, dropEvents: true);
    }

    // A drop pass reaches the schemas its own template declares tables in, so those are where a per-schema table could go.
    [Test]
    public void ATableOfASchemaTemplate_IsKeptInTheSchemasItNoLongerFinds_AndNamedAsSuch()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[tn3]", "[p_t]"), ("[tn1]", "[p_m]"), ("[tn2]", "[p_m]"));
            var other = Template("Other", ("{{SchemaName}}", "[p_o]"));
            var tenant = Template("Tenant", ("{{SchemaName}}", "[p_t]"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Other"] = [Unit("Other", "D", "tn1")];
            probe.Units["Tenant"] = [Unit("Tenant", "D", "tn2")];
            probe.MapTemplateDatabases([main, other, tenant]);

            Assert.Multiple(() =>
            {
                Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Does.Contain(("[tn1]", "[p_t]")));
                Assert.That(probe.TablesDeclaredElsewhere(other, Unit("Other", "D", "tn1")), Does.Contain(("tn1", "[p_t]")), "another schema template's pass reaches the schema it deploys to");
                Assert.That(probe.DeclaredByUnmatchedOnly(main, Unit("Main", "D")).Where(d => d.Template == "Tenant"),
                    Is.EqualTo(new[] { new UnmatchedDeclaration("Tenant", "TABLE", "tn1", "p_t") }), "Tenant deploys to tn2 itself, and Main declares the one in tn3");
            });

            probe.FoundForUnmatched("Tenant", "table [tn1].[p_t] in database D");
            probe.WarnOfTemplatesNeverMapped();
            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                "Template Tenant: it did not match every schema the other templates deploy to, so they kept what it declares: table [tn1].[p_t] in database D. "
                + "To have it dropped, drop it by hand."));
        });
    }

    [Test]
    public void ATemplateNeverListed_WhoseTablesNoDeployNeeded_IsNotWarnedOf()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var broken = Template("Broken", ("[dbo]", "[p_b]"));
            probe.Failing.Add("Broken");
            probe.MapTemplateDatabases([main, broken]);
            probe.WarnOfTemplatesNeverMapped();

            _progress.DidNotReceiveWithAnyArgs().Warn(default);
        });
    }

    [Test]
    public void ASingleTemplateWithTables_IsNotEnumeratedAgain()
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var initialize = Template("Initialize");
            probe.MapTemplateDatabases([initialize, main]);

            Assert.Multiple(() =>
            {
                Assert.That(probe.Enumerated, Is.Empty, "with one template of tables there is nothing to keep, so no extra identification runs");
                Assert.That(probe.TablesDeclaredElsewhere(main, Unit("Main", "D")), Is.Empty);
            });
        });
    }

    // #858: a template that declares nothing still drops the product's events, so one template with events is enough to map.
    [Test]
    public void ATemplatesEvents_AreListedForEveryOtherTemplateInItsDatabase_AlsoOneThatDeclaresNothing()
    {
        WithProbe(probe =>
        {
            var main = WithEvents(Template("Main", ("[dbo]", "[p_a]")), "ev_m");
            var scripts = Template("Scripts");
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.MapTemplateDatabases([main, scripts]);

            Assert.Multiple(() =>
            {
                Assert.That(probe.EventsDeclaredElsewhere(scripts, Unit("Scripts", "D")), Is.EqualTo(new[] { "ev_m" }));
                Assert.That(probe.EventsDeclaredElsewhere(scripts, Unit("Scripts", "E")), Is.Empty, "an event is kept only where it is declared");
                Assert.That(probe.EventsDeclaredElsewhere(main, Unit("Main", "D")), Is.Empty, "a template's own events are not another's");
            });
        }, dropEvents: true);
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public void WhereNoEventIsDroppedByAbsence_ATemplateWithEventsIsNotEnumeratedAgain(bool dropEvents, bool preventDrop)
    {
        WithProbe(probe =>
        {
            probe.MapTemplateDatabases([WithEvents(Template("Main"), "ev_m"), Template("Scripts")]);

            Assert.That(probe.Enumerated, Is.Empty);
        }, dropEvents, preventDrop);
    }

    [TestCase(false, "its events")]
    [TestCase(true, "its tables and events")]
    public void ATemplateNeverListed_WhoseEventsWereKept_IsWarnedOfOnce(bool withTable, string kept)
    {
        WithProbe(probe =>
        {
            var main = Template("Main", ("[dbo]", "[p_a]"));
            var broken = WithEvents(withTable ? Template("Broken", ("[dbo]", "[p_b]")) : Template("Broken"), "ev_b");
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Failing.Add("Broken");
            probe.MapTemplateDatabases([main, broken]);
            probe.TablesDeclaredElsewhere(main, Unit("Main", "D"));
            Assert.That(probe.EventsDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { "ev_b" }));
            probe.WarnOfTemplatesNeverMapped();

            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                $"Template Broken: its databases could not be listed, so the other templates kept {kept} in every database they deployed to."));
        }, dropEvents: true);
    }

    // A view that moved to a later template was dropped by the one it left and built again.
    [TestCase("SqlServer")]
    [TestCase("PostgreSQL")]
    public void ATemplatesViews_AreListedForTheOthersThatDeclareViewsInItsDatabase(string platform)
    {
        WithProbe(probe =>
        {
            var main = WithViews(Template("Main"), platform, ("s", "v_a"));
            var tenant = WithViews(Template("Tenant"), platform, ("s", "v_b"), ("{{SchemaName}}", "v_t"));
            var scripts = Template("Scripts");
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D", "acme"), Unit("Tenant", "D", "beta")];
            probe.MapTemplateDatabases([main, tenant, scripts]);

            Assert.Multiple(() =>
            {
                Assert.That(probe.ViewsDeclaredElsewhere(main, Unit("Main", "D")),
                    Is.EquivalentTo(new[] { ("s", "v_b"), ("acme", "v_t"), ("beta", "v_t") }));
                Assert.That(probe.ViewsDeclaredElsewhere(tenant, Unit("Tenant", "D", "acme")), Is.EqualTo(new[] { ("s", "v_a") }));
                Assert.That(probe.ViewsDeclaredElsewhere(main, Unit("Main", "E")), Is.Empty, "a view is kept only where it is declared");
                Assert.That(probe.ViewsDeclaredElsewhere(scripts, Unit("Scripts", "D")), Is.Empty, "a template with no view runs no view step");
            });
        }, platform: platform);
    }

    [Test]
    public void ALongViewName_IsListedAsPostgreSqlStoresIt()
    {
        WithProbe(probe =>
        {
            var main = WithViews(Template("Main"), "PostgreSQL", ("s", "v_a"));
            var tenant = WithViews(Template("Tenant"), "PostgreSQL", ("s", new string('x', 70)));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Units["Tenant"] = [Unit("Tenant", "D")];
            probe.MapTemplateDatabases([main, tenant]);

            Assert.That(probe.ViewsDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("s", new string('x', 63)) }));
        }, platform: "PostgreSQL");
    }

    [TestCase(false, "its views")]
    [TestCase(true, "its tables and views")]
    public void ATemplateNeverListed_WhoseViewsWereKept_IsWarnedOfOnce(bool withTable, string kept)
    {
        WithProbe(probe =>
        {
            var main = WithViews(Template("Main", ("[dbo]", "[p_a]")), "SqlServer", ("dbo", "v_a"));
            var broken = WithViews(withTable ? Template("Broken", ("[dbo]", "[p_b]")) : Template("Broken"), "SqlServer", ("dbo", "v_b"), ("{{SchemaName}}", "v_t"));
            probe.Units["Main"] = [Unit("Main", "D")];
            probe.Failing.Add("Broken");
            probe.MapTemplateDatabases([main, broken]);
            probe.TablesDeclaredElsewhere(main, Unit("Main", "D"));
            Assert.That(probe.ViewsDeclaredElsewhere(main, Unit("Main", "D")), Is.EqualTo(new[] { ("dbo", "v_b") }), "a per-schema view has no schema to name");
            probe.WarnOfTemplatesNeverMapped();

            _progress.Received(1).Warn(Arg.Is<object>(m => m.ToString() ==
                $"Template Broken: its databases could not be listed, so the other templates kept {kept} in every database they deployed to."));
        });
    }

    private sealed class Probe : ProductQuench
    {
        public Dictionary<string, List<WorkUnit>> Units { get; } = new();
        public HashSet<string> Failing { get; } = new();
        public List<string> Enumerated { get; } = new();
        public bool IgnoresCase { get; set; }

        internal override bool ServerFoldsNames() => IgnoresCase;

        internal override List<WorkUnit> EnumerateWorkUnitsForTemplate(Template template, bool previewOnly = false)
        {
            Enumerated.Add(template.Name);
            Assert.That(previewOnly, Is.True, "the map is built without provisioning anything");
            // As the real enumeration reports a database it could not identify: through _updateFailed, not by throwing.
            if (Failing.Contains(template.Name))
            {
                typeof(ProductQuench).GetField("_updateFailed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(this, true);
                return [];
            }
            return Units.TryGetValue(template.Name, out var units) ? units.ToList() : [];
        }
    }
}
