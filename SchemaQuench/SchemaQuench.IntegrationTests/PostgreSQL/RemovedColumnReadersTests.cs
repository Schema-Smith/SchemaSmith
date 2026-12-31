// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// PostgreSQL drops a column together with everything that reads it. What the package does not hold could not be put back, so
/// a column removed from the package stops the deploy by name while such an object reads it.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class RemovedColumnReadersTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "RemovedColumnReaders";

    private const string TriggerFunction = "CREATE OR REPLACE FUNCTION public.rcr_fn() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'";

    [SetUp]
    [TearDown]
    public void DropThem() => Exec("""
        DROP PUBLICATION IF EXISTS rcr_pub;
        DROP TABLE IF EXISTS public.rcr_t, public.rcr_other CASCADE;
        DROP FUNCTION IF EXISTS public.rcr_fn();
        """);

    private void Declare(bool withColumn, string policies = "", string dropColumns = "true") => WriteFile("Tables", "public.rcr_t.json", $$"""
        { "Schema": "public", "Name": "rcr_t", "RowLevelSecurity": true, "DropColumnsRemovedFromProduct": {{dropColumns}},
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }{{(withColumn ? """, { "Name": "b", "DataType": "integer", "Nullable": true }""" : "")}} ],
          "Indexes": [ { "Name": "pk_rcr_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
          "Policies": [ {{policies}} ] }
        """);

    private void Deployed(string policies = "")
    {
        WritePackage("""
            { "FolderPath": "Before", "QuenchSlot": "Before" },
            { "FolderPath": "Views", "QuenchSlot": "Objects" },
            { "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects" }
            """, "Before", "Views", "Triggers", "Materialized Views");
        Declare(true, policies);
        Deploy();
    }

    private long HasColumn() => Count("SELECT COUNT(*) FROM pg_attribute WHERE attrelid = 'public.rcr_t'::regclass AND attname = 'b'");

    [TestCase("CREATE VIEW public.rcr_mine AS SELECT b FROM public.rcr_t", "view public.rcr_mine", "SELECT COUNT(*) FROM pg_views WHERE viewname = 'rcr_mine'")]
    [TestCase("CREATE MATERIALIZED VIEW public.rcr_mine AS SELECT b FROM public.rcr_t", "materialized view public.rcr_mine", "SELECT COUNT(*) FROM pg_matviews WHERE matviewname = 'rcr_mine'")]
    [TestCase("CREATE TABLE public.rcr_other (id integer); CREATE POLICY rcr_mine ON public.rcr_other USING (id IN (SELECT b FROM public.rcr_t))",
        "policy public.rcr_other.rcr_mine", "SELECT COUNT(*) FROM pg_policies WHERE policyname = 'rcr_mine'")]
    [TestCase(TriggerFunction + "; CREATE TRIGGER rcr_mine BEFORE UPDATE OF b ON public.rcr_t FOR EACH ROW EXECUTE FUNCTION public.rcr_fn()",
        "trigger public.rcr_t.rcr_mine", "SELECT COUNT(*) FROM pg_trigger WHERE tgname = 'rcr_mine'")]
    [TestCase("CREATE RULE rcr_mine AS ON UPDATE TO public.rcr_t WHERE NEW.b = 9 DO INSTEAD NOTHING", "rule public.rcr_t.rcr_mine", "SELECT COUNT(*) FROM pg_rules WHERE rulename = 'rcr_mine'")]
    public void WhatThePackageDoesNotDeclare_StopsTheDropByName(string make, string named, string still)
    {
        Deployed();
        Exec(make);
        Declare(false);

        foreach (var whatIf in new[] { true, false })
        {
            var refused = Deploy(whatIf: whatIf, expectSuccess: false, settings: new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "allow" });
            Assert.Multiple(() =>
            {
                Assert.That(refused.Failure?.Error ?? "", Does.Contain(named).And.Contain("public.rcr_t.b"), string.Join("\n", refused.Log));
                Assert.That(Count(still), Is.EqualTo(1));
                Assert.That(HasColumn(), Is.EqualTo(1));
            });
        }

        Declare(false, dropColumns: "false");
        Deploy();
        Assert.That(HasColumn(), Is.EqualTo(1), "a column the deploy does not drop refuses nothing");
    }

    [Test]
    public void APublicationThatFiltersOnTheColumn_StopsTheDropByName()
    {
        if (Count("SELECT current_setting('server_version_num')::int") < 150000) Assert.Ignore("Row filters are PostgreSQL 15.");
        Deployed();
        Exec("CREATE PUBLICATION rcr_pub FOR TABLE public.rcr_t WHERE (b > 0)");
        Declare(false);

        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error ?? "", Does.Contain("publication rcr_pub public.rcr_t"));
            Assert.That(Count("SELECT COUNT(*) FROM pg_publication_tables WHERE pubname = 'rcr_pub'"), Is.EqualTo(1));
        });
    }

    [Test]
    public void DroppingItInABeforeScript_LetsTheColumnGo()
    {
        Deployed();
        Exec("CREATE VIEW public.rcr_mine AS SELECT b FROM public.rcr_t");
        Declare(false);
        WriteFile("Before", "drop.sql", "DROP VIEW IF EXISTS public.rcr_mine");

        Deploy();

        Assert.That(HasColumn(), Is.Zero);
    }

    // The scripts and declarations that stop reading the column come with the change that removes it.
    [Test]
    public void WhatThePackageDeclares_IsThereAfterTheColumnIsGone()
    {
        const string keep = """{ "Name": "rcr_all", "UsingExpression": "true" }""";
        void Scripts(string column)
        {
            WriteFile("Views", "public.rcr_v.sql", $"CREATE OR REPLACE VIEW public.rcr_v AS SELECT id{column} FROM public.rcr_t");
            WriteFile("Triggers", "public.rcr_t.rcr_trg.sql", $"CREATE OR REPLACE TRIGGER rcr_trg BEFORE UPDATE OF id{column} ON public.rcr_t FOR EACH ROW EXECUTE FUNCTION public.rcr_fn()");
        }
        if (Count("SELECT current_setting('server_version_num')::int") < 140000) Assert.Ignore("CREATE OR REPLACE TRIGGER is PostgreSQL 14.");
        Exec(TriggerFunction);
        Deployed(keep + """, { "Name": "rcr_tenant", "UsingExpression": "b < 5" }, { "Name": "rcr_goes", "UsingExpression": "b < 9" }""");
        Scripts(", b");
        Deploy();
        Assert.That(Count("SELECT COUNT(*) FROM pg_policies WHERE tablename = 'rcr_t'"), Is.EqualTo(3), "setup");
        Exec("CREATE INDEX rcr_by_hand ON public.rcr_t (id, b)");
        Exec("GRANT SELECT ON public.rcr_v TO pg_monitor");

        Scripts("");
        Declare(false, keep + """, { "Name": "rcr_tenant", "UsingExpression": "id < 5" }""");
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(HasColumn(), Is.Zero);
            Assert.That(Scalar("SELECT string_agg(policyname || ' ' || qual, ', ' ORDER BY policyname) FROM pg_policies WHERE tablename = 'rcr_t'"), Is.EqualTo("rcr_all true, rcr_tenant (id < 5)"));
            Assert.That(Count("SELECT COUNT(*) FROM pg_trigger WHERE tgname = 'rcr_trg'"), Is.EqualTo(1), "the trigger is back");
            Assert.That(Scalar("SELECT has_table_privilege('pg_monitor', 'public.rcr_v', 'SELECT')"), Is.EqualTo(true), "the view is back with its grant");
            Assert.That(run.Log, Has.Some.Contains("rcr_by_hand"), "an index that goes with the column is named");
        });
        Assert.That(Deploy().Audit.Where(r => r.ObjectName.Contains("rcr_") && r.Action is not ("unchanged" or "ran")), Is.Empty, "a further deploy changes nothing");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AMaterializedViewThatLeftThePackageToo_FollowsItsOwnSetting(bool drops)
    {
        Deployed();
        WriteFile("Materialized Views", "public.rcr_mv.json", """{ "Schema": "public", "Name": "rcr_mv", "Definition": "SELECT b FROM public.rcr_t" }""");
        Deploy();
        File.Delete(Path.Join(TemplateDir, "Materialized Views", "public.rcr_mv.json"));
        Declare(false);

        var run = Deploy(keepViews: !drops, expectSuccess: drops);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM pg_matviews WHERE matviewname = 'rcr_mv'"), Is.EqualTo(drops ? 0 : 1));
            Assert.That(HasColumn(), Is.EqualTo(drops ? 0 : 1));
            if (drops) Assert.That(run.Log, Has.None.Contains("did not re-create it"));
            else Assert.That(run.Failure?.Error ?? "", Does.Contain("materialized view public.rcr_mv").And.Contain("DropViewsRemovedFromProduct"));
        });
    }

    // The table's own list of policies is the package's: one made by hand there is dropped by every deploy.
    [Test]
    public void APolicyMadeByHandOnADeclaredTable_IsDropped()
    {
        Deployed();
        Exec("CREATE POLICY rcr_by_hand ON public.rcr_t AS RESTRICTIVE USING (id < 5)");

        Deploy();

        Assert.That(Count("SELECT COUNT(*) FROM pg_policies WHERE policyname = 'rcr_by_hand'"), Is.Zero);
    }

    // Another application's table loses the protection of its key, though the package never mentions it.
    [Test]
    public void AnotherTablesForeignKeyOnTheColumn_IsNamedInAWarning([Values] bool byConstraint)
    {
        Deployed();
        Exec(byConstraint ? "ALTER TABLE public.rcr_t ADD CONSTRAINT rcr_uq UNIQUE (b)" : "CREATE UNIQUE INDEX rcr_uq ON public.rcr_t (b)");
        Exec("CREATE TABLE public.rcr_other (id integer CONSTRAINT rcr_fk REFERENCES public.rcr_t (b))");
        Declare(false);

        var preview = Deploy(whatIf: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            foreach (var log in new[] { preview.Log, run.Log })
            {
                Assert.That(log.Count(l => l.StartsWith("WARN ") && l.Contains("public.rcr_other.rcr_fk") && l.Contains("rcr_t.b")), Is.EqualTo(1), string.Join(" | ", log.Where(l => l.Contains("rcr_"))));
                Assert.That(log, Has.None.Match("Kept public.rcr_t.rcr_uq as it is"), "the index goes with the column too");
            }
            Assert.That(run.Audit.Count(r => r is { ObjectType: "foreignKey", ObjectName: "public.rcr_other.rcr_fk", Action: "dropped" }), Is.EqualTo(1), run.DescribeAudit());
            Assert.That(preview.Audit.Count(r => r is { ObjectType: "foreignKey", ObjectName: "public.rcr_other.rcr_fk", Action: "wouldDrop" }), Is.EqualTo(1), preview.DescribeAudit());
            Assert.That(Count("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'rcr_fk'"), Is.Zero, "it goes with the column");
        });
    }

    [Test]
    public void ARefusedColumn_NamesAnotherTablesKey_AndAcceptingTheColumnIsEnough()
    {
        Deployed();
        Exec("CREATE UNIQUE INDEX rcr_uq ON public.rcr_t (b)");
        Exec("CREATE TABLE public.rcr_other (id integer CONSTRAINT rcr_fk REFERENCES public.rcr_t (b))");
        Declare(false);
        var fail = new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" };

        var preview = Deploy(whatIf: true, expectSuccess: false, settings: fail);
        var refused = Deploy(expectSuccess: false, settings: fail);
        var kept = Count("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'rcr_fk'");
        var accepted = Deploy(settings: new Dictionary<string, string>(fail) { ["Target:AcceptDestructive"] = "public.rcr_t.b" });

        Assert.Multiple(() =>
        {
            foreach (var run in new[] { preview, refused })
                Assert.That(run.Failure?.ToString() + string.Join("\n", run.Log), Does.Contain("column public.rcr_t.b dropped together with foreign key public.rcr_other.rcr_fk"));
            Assert.That(kept, Is.EqualTo(1));
            Assert.That(Count("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'rcr_fk'"), Is.Zero);
            Assert.That(accepted.Log, Has.Some.Contains("Destructive change (accepted): column public.rcr_t.b dropped together with foreign key public.rcr_other.rcr_fk"));
        });
    }

    private void DeclareWithIndex() => WriteFile("Tables", "public.rcr_t.json", File.ReadAllText(Path.Join(TemplateDir, "Tables", "public.rcr_t.json"))
        .Replace("\"Indexes\": [", "\"Indexes\": [ { \"Name\": \"rcr_uq\", \"Unique\": true, \"IndexColumns\": \"b\" },"));

    // The package's own index: one it removes is kept for another table's key, unless its column goes too.
    [Test]
    public void AnIndexRemovedWithItsColumn_IsNotCalledKept()
    {
        Deployed();
        DeclareWithIndex();
        Deploy();
        Exec("CREATE TABLE public.rcr_other (id integer CONSTRAINT rcr_fk REFERENCES public.rcr_t (b))");
        Declare(false);

        var preview = Deploy(whatIf: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            foreach (var log in new[] { preview.Log, run.Log })
            {
                Assert.That(log, Has.None.Contains("Kept public.rcr_t.rcr_uq"));
                Assert.That(log, Has.Some.Match("^WARN .*public.rcr_other.rcr_fk goes with column public.rcr_t.b"));
            }
            Assert.That(Count("SELECT COUNT(*) FROM pg_class WHERE relname = 'rcr_uq'"), Is.Zero);
        });
    }

    [Test]
    public void AnIndexAndTheKeyOnItRemovedTogether_ThePreviewDoesNotCallTheIndexKept()
    {
        void Other(string keys) => WriteFile("Tables", "public.rcr_other.json", $$"""{ "Schema": "public", "Name": "rcr_other", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": true } ], "ForeignKeys": [ {{keys}} ] }""");
        Deployed();
        DeclareWithIndex();
        Other("""{ "Name": "rcr_fk", "Columns": "id", "RelatedTableSchema": "public", "RelatedTable": "rcr_t", "RelatedColumns": "b" }""");
        Deploy();
        Assert.That(Count("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'rcr_fk'"), Is.EqualTo(1), "setup");
        Declare(true);
        Other("");

        var preview = Deploy(whatIf: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log, Has.None.Contains("Kept public.rcr_t.rcr_uq"));
            Assert.That(run.Log, Has.None.Contains("Kept public.rcr_t.rcr_uq"));
            Assert.That(Count("SELECT COUNT(*) FROM pg_class WHERE relname = 'rcr_uq'"), Is.Zero, "the deploy drops both");
        });
    }

    [Test]
    public void AForeignKeyThePackageRemovesWithTheColumn_GivesNoWarning()
    {
        void Other(string keys) => WriteFile("Tables", "public.rcr_other.json", $$"""{ "Schema": "public", "Name": "rcr_other", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": true } ], "ForeignKeys": [ {{keys}} ] }""");
        Deployed();
        Exec("CREATE UNIQUE INDEX rcr_uq ON public.rcr_t (b)");
        Other("""{ "Name": "rcr_fk", "Columns": "id", "RelatedTableSchema": "public", "RelatedTable": "rcr_t", "RelatedColumns": "b" }""");
        Declare(true);
        DeclareWithIndex();
        Deploy();
        Assert.That(Count("SELECT COUNT(*) FROM pg_constraint WHERE conname = 'rcr_fk'"), Is.EqualTo(1), "setup");
        Declare(false);
        Other("");

        var preview = Deploy(whatIf: true);
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(preview.Log, Has.None.Match("^WARN .*rcr_fk"));
            Assert.That(run.Log, Has.None.Match("^WARN .*rcr_fk"));
            Assert.That(HasColumn(), Is.Zero);
        });
    }
}
