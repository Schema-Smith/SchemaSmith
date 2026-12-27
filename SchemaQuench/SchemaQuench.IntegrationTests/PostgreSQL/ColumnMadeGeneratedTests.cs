// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// An ordinary column made generated is dropped and added again, and its stored values cannot be put back: it goes only
/// when the new column takes its place (#929), and stays where the server has no such column (#937).
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ColumnMadeGeneratedTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "ColumnMadeGenerated";

    private const string Table = "cmg_t", View = "cmg_v", Function = "cmg_five", Step = "step [ALWAYS].sql",
        CreateFunction = $"CREATE OR REPLACE FUNCTION public.{Function}(n integer) RETURNS integer LANGUAGE sql IMMUTABLE AS 'SELECT n * 5'",
        CreateView = $"CREATE OR REPLACE VIEW public.{View} AS SELECT id, v FROM public.{Table}";

    private bool VirtualIsSupported => Count("SELECT current_setting('server_version_num')::int") >= 180000;

    [TearDown]
    public void DropObjects()
    {
        Exec($"DROP VIEW IF EXISTS public.{View}");
        Exec($"DROP TABLE IF EXISTS public.{Table}");
        Exec($"DROP FUNCTION IF EXISTS public.{Function}(integer)");
    }

    private void Declare(string column) => WriteFile("Tables", $"public.{Table}.json", $$"""
        { "Schema": "public", "Name": "{{Table}}",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "v", "DataType": "integer", "Nullable": true{{column}} } ],
          "Indexes": [ { "Name": "pk_cmg_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, { "Name": "ix_cmg_v", "IndexColumns": "v" } ] }
        """);

    private static string Generated(string expression, bool isVirtual = false) => $", \"GenerationExpression\": \"{expression}\"{(isVirtual ? ", \"Virtual\": true" : "")}";

    private void DeployedWithARow(bool withView = false)
    {
        DropObjects();
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "AfterTablesObjects" }, { "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Views", "Between");
        if (withView) WriteFile("Views", $"public.{View}.sql", CreateView);
        Declare(", \"Default\": \"42\"");
        Deploy();
        Exec($"INSERT INTO public.{Table} (id, v) VALUES (7, 501)");
    }

    private string V(string from = Table) => Scalar($"SELECT string_agg(v::text, ',' ORDER BY id) FROM public.{from}")?.ToString();
    private long Indexes() => Count("SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ix_cmg_v'");

    [Test]
    public void ARefusedExpression_KeepsTheValuesAndTheDefault_AndTheCorrectedOneDeploys()
    {
        DeployedWithARow();

        Declare(Generated("no_such * 3"));
        var refused = Deploy(expectSuccess: false);
        Assert.That(refused.Failure?.Error, Does.Contain("no_such"), string.Join("\n", refused.Log));
        Exec($"INSERT INTO public.{Table} (id) VALUES (8)");
        Assert.That(V(), Is.EqualTo("501,42"));

        Declare(Generated("id * 3"));
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(V(), Is.EqualTo("21,24"), "the corrected expression deploys");
            Assert.That(Indexes(), Is.EqualTo(1), "with the index on it");
        });
        Assert.That(Deploy().Audit.Where(r => r.ObjectName.Contains(Table)), Is.Empty, "a further deploy changes nothing");
    }

    [Test]
    public void AFunctionThePackageCreatesInBetween_IsThereWhenTheColumnIsReplaced([Values] bool viewWasThere)
    {
        DeployedWithARow(viewWasThere);

        Declare(Generated($"public.{Function}(id)"));
        WriteFile("Between", Step, CreateFunction);
        WriteFile("Views", $"public.{View}.sql", CreateView);
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(V(), Is.EqualTo("35"));
            Assert.That(V(View), Is.EqualTo("35"), "the view reads the new column");
            Assert.That(Indexes(), Is.EqualTo(1), "the index is on it");
        });
        Assert.That(Deploy().Audit.Where(r => r.ObjectName.Contains(Table)), Is.Empty, "a further deploy changes nothing");
    }

    // The column is dropped to become generated, and what reads it went with it: silently, and for good where no script or
    // declaration brings it back.
    private const string Outer = "cmg_outer", Reader = "cmg_sum", Role = "cmg_reader", TriggerFunction = "cmg_trg_fn", Publication = "cmg_pub";

    private void DropReaders()
    {
        Exec($"DROP PUBLICATION IF EXISTS {Publication}");
        Exec($"DROP VIEW IF EXISTS public.cmg_mine, public.{Outer}");
        Exec($"DROP FUNCTION IF EXISTS public.{Reader}()");
        DropObjects();
        Exec($"DROP FUNCTION IF EXISTS public.{TriggerFunction}()");
        Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Role}') THEN DROP OWNED BY {Role}; DROP ROLE {Role}; END IF; END $$");
    }

    private void DeclareWithPolicy(string column, string type = "integer") => WriteFile("Tables", $"public.{Table}.json", $$"""
        { "Schema": "public", "Name": "{{Table}}", "RowLevelSecurity": true,
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "v", "DataType": "{{type}}", "Nullable": true{{column}} } ],
          "Indexes": [ { "Name": "pk_cmg_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
          "Policies": [ { "Name": "cmg_all", "UsingExpression": "true" }, { "Name": "cmg_only", "Permissive": "RESTRICTIVE", "UsingExpression": "v < 30" } ] }
        """);

    private void DeployedWithReaders()
    {
        DropReaders();
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects" }, { "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Views", "Between");
        WriteFile("Views", $"public.{View}.sql", CreateView);
        WriteFile("Views", $"public.{Outer}.sql", $"CREATE OR REPLACE VIEW public.{Outer} AS SELECT v FROM public.{View}");
        if (HasStandardBodies) WriteFile("Views", $"public.{Reader}.sql", $"CREATE OR REPLACE FUNCTION public.{Reader}() RETURNS bigint LANGUAGE sql BEGIN ATOMIC SELECT sum(v) FROM public.{Table}; END");
        DeclareWithPolicy("");
        Deploy();
        Deploy();
        Exec($"CREATE ROLE {Role} NOLOGIN; GRANT SELECT ON public.{View} TO {Role}; GRANT SELECT (id), SELECT (v) ON public.{Table} TO {Role}");
        Exec($"CREATE FUNCTION public.{TriggerFunction}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'");
        Exec($"CREATE TRIGGER cmg_trg BEFORE UPDATE OF v ON public.{Table} FOR EACH ROW EXECUTE FUNCTION public.{TriggerFunction}()");
        Exec($"CREATE TRIGGER cmg_view_trg INSTEAD OF INSERT ON public.{View} FOR EACH ROW EXECUTE FUNCTION public.{TriggerFunction}()");
        Exec($"CREATE RULE cmg_rule AS ON UPDATE TO public.{Table} WHERE NEW.v = 999 DO INSTEAD NOTHING");
        Exec($"INSERT INTO public.{Table} (id, v) VALUES (7, 21), (20, 60)");
    }

    private bool HasStandardBodies => Count("SELECT current_setting('server_version_num')::int") >= 140000;

    // What the role sees through its own grant on the column: the rows the restrictive policy lets through.
    private string Seen()
    {
        try { return Scalar($"SET ROLE {Role}; SELECT string_agg(id::text, ',') FROM (SELECT id, v FROM public.{Table}) t")?.ToString(); }
        finally { Exec("RESET ROLE"); }
    }

    private string Readers() => Scalar($"""
        SELECT concat_ws(' ', to_regclass('public.{View}'), to_regclass('public.{Outer}'), to_regproc('public.{Reader}'),
          (SELECT string_agg(tgname, ' ' ORDER BY tgname) FROM pg_trigger WHERE tgname LIKE 'cmg%'),
          (SELECT string_agg(rulename, ' ') FROM pg_rules WHERE rulename = 'cmg_rule'),
          (SELECT string_agg(policyname || ' ' || permissive, ' ' ORDER BY policyname) FROM pg_policies WHERE tablename = '{Table}'),
          CASE WHEN has_table_privilege('{Role}', 'public.{View}', 'SELECT') THEN 'view-grant' END,
          CASE WHEN has_column_privilege('{Role}', 'public.{Table}', 'v', 'SELECT') THEN 'column-grant' END)
        """)?.ToString();

    [Test]
    public void WhatReadsTheColumn_IsThereAfterIt([Values] bool functionComesLater)
    {
        DeployedWithReaders();
        try
        {
            var before = Readers();
            Assert.That(before, Does.Contain("cmg_rule").And.Contain("cmg_view_trg").And.Contain("column-grant"), "setup");
            Assert.That(Seen(), Is.EqualTo("7"), "setup: the policy hides a row");

            if (functionComesLater) WriteFile("Between", Step, $"CREATE OR REPLACE FUNCTION public.{Function}(n integer) RETURNS integer LANGUAGE sql IMMUTABLE AS 'SELECT n * 3'");
            DeclareWithPolicy(Generated(functionComesLater ? $"public.{Function}(id)" : "id * 3"));
            var run = Deploy();

            Assert.Multiple(() =>
            {
                Assert.That(V(), Is.EqualTo("21,60"));
                Assert.That(Readers(), Is.EqualTo(before), string.Join("\n", run.Log));
                Assert.That(Seen(), Is.EqualTo("7"));
                Assert.That(V(View), Is.EqualTo("21,60"));
            });
            Assert.That(Deploy().Audit.Where(r => r.ObjectName.Contains("cmg_") && r.Action is not ("unchanged" or "ran")), Is.Empty, "a further deploy changes nothing");
        }
        finally { DropReaders(); }
    }

    [Test]
    public void AViewThePackageDoesNotDeclare_StopsTheChangeByName([Values] bool functionComesLater, [Values] bool overADeclaredView)
    {
        DeployedWithReaders();
        try
        {
            Exec($"CREATE VIEW public.cmg_mine AS SELECT v FROM public.{(overADeclaredView ? View : Table)}");
            var before = Readers();
            if (functionComesLater) WriteFile("Between", Step, CreateFunction);
            DeclareWithPolicy(Generated(functionComesLater ? $"public.{Function}(id)" : "id * 3"));

            var refused = Deploy(expectSuccess: false);

            Assert.Multiple(() =>
            {
                Assert.That(refused.Failure?.Error, Does.Contain("view public.cmg_mine").And.Contain($"public.{Table}.v"), string.Join("\n", refused.Log));
                Assert.That(Readers(), Is.EqualTo(before));
                Assert.That(Count("SELECT COUNT(*) FROM pg_views WHERE viewname = 'cmg_mine'"), Is.EqualTo(1));
                Assert.That(Count($"SELECT COUNT(*) FROM pg_attribute WHERE attrelid = 'public.{Table}'::regclass AND attname = 'v' AND attgenerated = ''"), Is.EqualTo(1));
            });
        }
        finally { DropReaders(); }
    }

    // The policy was created again in a later step, so a deploy that stopped in between left the table without it.
    [TestCase("generated")]
    [TestCase("type")]
    public void ADeployThatStopsAfterTheColumnChange_LeavesThePolicyInForce(string change)
    {
        DeployedWithReaders();
        try
        {
            WriteFile("Between", Step, "SELECT * FROM cmg_no_such_table;");
            if (change == "type") DeclareWithPolicy("", "bigint");
            else DeclareWithPolicy(Generated("id * 3"));

            var stopped = Deploy(expectSuccess: false);

            Assert.That(stopped.Failure?.Error, Does.Contain("cmg_no_such_table"), "setup: the script stops the deploy");
            Assert.Multiple(() =>
            {
                Assert.That(Scalar($"SELECT format_type(atttypid, NULL) || attgenerated::text FROM pg_attribute WHERE attrelid = 'public.{Table}'::regclass AND attname = 'v'"), Is.EqualTo(change == "type" ? "bigint" : "integers"), "the column changed");
                Assert.That(Seen(), Is.EqualTo("7"), "the restrictive policy still hides the row");
            });
        }
        finally { DropReaders(); }
    }

    [Test]
    public void APublicationThatFiltersOnTheColumn_StillPublishesTheTable()
    {
        if (Count("SELECT current_setting('server_version_num')::int") < 150000) Assert.Ignore("Row filters are PostgreSQL 15.");
        DeployedWithReaders();
        try
        {
            Exec($"CREATE PUBLICATION {Publication} FOR TABLE public.{Table} WHERE (v > 0)");
            DeclareWithPolicy(Generated("id * 3"));
            Deploy();
            Assert.That(Scalar($"SELECT rowfilter FROM pg_publication_tables WHERE pubname = '{Publication}'"), Is.EqualTo("(v > 0)"));
        }
        finally { DropReaders(); }
    }

    [Test]
    public void TheScriptItsFunctionComesFromFailing_KeepsTheValues_AndTheResumedDeployChangesTheColumn()
    {
        var checkpoints = Path.Join(Path.GetTempPath(), $"Checkpoint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(checkpoints);
        try
        {
            DeployedWithARow();
            Declare(Generated($"public.{Function}(id)"));
            WriteFile("Between", Step, "SELECT * FROM cmg_no_such_table;");
            var stopped = Deploy(expectSuccess: false, checkpointDir: checkpoints);
            Assert.That(stopped.Failure?.Error, Does.Contain("cmg_no_such_table"), "setup: the script stops the deploy: " + string.Join("\n", stopped.Log));
            Assert.That(V(), Is.EqualTo("501"));

            WriteFile("Between", Step, CreateFunction);
            Deploy(checkpointDir: checkpoints, resume: true);
            Assert.That(V(), Is.EqualTo("35"));
        }
        finally { Directory.Delete(checkpoints, true); }
    }

    [Test]
    public void AVirtualOne_BelowPostgreSql18_IsSkippedWithTheOrdinaryColumnKept()
    {
        DeployedWithARow(withView: true);
        Declare(Generated("id * 3", isVirtual: true));
        if (VirtualIsSupported)
        {
            WriteFile("Tables", $"public.{Table}.json", File.ReadAllText(Path.Join(TemplateDir, "Tables", $"public.{Table}.json")).Replace(", { \"Name\": \"ix_cmg_v\", \"IndexColumns\": \"v\" }", ""));
            Deploy();
            Assert.That(V(), Is.EqualTo("21"));
            return;
        }

        var preview = Deploy(whatIf: true);
        Assert.That(preview.Audit.Where(r => r.ObjectName.Contains(".v") && r.Action.StartsWith("would")), Is.Empty, "the preview announces no change: " + preview.DescribeAudit());
        foreach (var policy in new[] { "warn", "fail" })
        {
            // The policy for destructive changes has nothing to refuse either.
            var deploy = Deploy(settings: new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = policy });
            Assert.Multiple(() =>
            {
                Assert.That(V(), Is.EqualTo("501"), "the values are kept");
                Assert.That(V(View), Is.EqualTo("501"), "and the view over them");
                Assert.That(Indexes(), Is.EqualTo(1), "and the index");
                Assert.That(deploy.Audit.Count(r => r.Action == "downgraded" && r.ObjectName == $"public.{Table}.v"), Is.EqualTo(1), "each deploy says what it skipped: " + deploy.DescribeAudit());
                Assert.That(deploy.Audit.Where(r => r.Action is "dropped" or "created" or "modified"), Is.Empty);
            });
        }
        Exec($"INSERT INTO public.{Table} (id) VALUES (8)");
        Assert.That(V(), Is.EqualTo("501,42"), "the default stays too");

        var refused = Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:UnsupportedFeaturePolicy"] = "fail" });
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error, Does.Contain($"public.{Table}.v"), "the policy that refuses a downgrade names the column");
            Assert.That(V(), Is.EqualTo("501,42"));
        });
    }
}
