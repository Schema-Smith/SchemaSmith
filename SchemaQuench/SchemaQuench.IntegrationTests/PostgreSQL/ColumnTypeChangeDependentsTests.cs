// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A column type change on PostgreSQL drops the views, and from 14 the SQL-standard routines (BEGIN ATOMIC / RETURN),
/// that depend on the column. Three defects met here, all through a real deploy:
/// <list type="bullet">
/// <item>a BEGIN ATOMIC function did not deploy at all: the statement splitter, and then Npgsql, cut it at the semicolons
/// inside its body (42601, "syntax error at end of input");</item>
/// <item>PG-128: a type change under such a function failed the deploy (0A000, "cannot alter type of a column used by a
/// function or procedure");</item>
/// <item>the dropped dependents were not put back in the same run: their scripts had already been applied by the first
/// object pass, so a view was missing until the next deploy.</item>
/// </list>
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ColumnTypeChangeDependentsTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "TypeChangeDependents";

    private const string Drops = "DROP VIEW IF EXISTS public.v_dep; DROP FUNCTION IF EXISTS public.f_dep(); DROP TABLE IF EXISTS public.t_dep";

    private void Write(string type)
    {
        WritePackage("""
            { "FolderPath": "Functions", "QuenchSlot": "Objects", "ObjectType": "Functions" },
            { "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }
            """, "Functions", "Views");
        WriteFile("Tables", "public.t_dep.json", $$"""
            { "Schema": "public", "Name": "t_dep",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        // Two statements and a CASE ... END inside the body: each semicolon and the inner END used to end the routine early.
        WriteFile("Functions", "public.f_dep.sql", """
            CREATE OR REPLACE FUNCTION public.f_dep() RETURNS bigint LANGUAGE sql
            BEGIN ATOMIC
              SELECT CASE WHEN count(*) > 0 THEN sum(a) ELSE 0 END FROM public.t_dep;
            END;
            """);
        WriteFile("Views", "public.v_dep.sql", "CREATE OR REPLACE VIEW public.v_dep AS SELECT id, a FROM public.t_dep;");
    }

    // PG-090: a materialized view was dropped as "DROP VIEW" (refused: it is not a view), and a policy over the column blocked
    // the change outright. Both are declared, so both are dropped and created again in the same run.
    [Test]
    public void AColumnTypeChange_UnderADeclaredMaterializedViewAndPolicy_Deploys_AndBothAreBack()
    {
        Exec("DROP MATERIALIZED VIEW IF EXISTS public.mv_dep; " + Drops);
        try
        {
            void WriteWith(string type)
            {
                WritePackage("", "Materialized Views");
                WriteFile("Tables", "public.t_dep.json", $$"""
                    { "Schema": "public", "Name": "t_dep",
                      "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
                      "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                      "Policies": [ { "Name": "pol_dep", "Command": "SELECT", "UsingExpression": "a > 0" } ] }
                    """);
                WriteFile("Materialized Views", "public.mv_dep.json", """
                    { "Schema": "public", "Name": "mv_dep", "Definition": "SELECT sum(a) AS total FROM public.t_dep" }
                    """);
            }
            WriteWith("integer");
            Deploy();
            WriteWith("bigint");
            var changed = Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("bigint"));
                Assert.That(Count("SELECT count(*) FROM pg_matviews WHERE matviewname = 'mv_dep'"), Is.EqualTo(1), "the materialized view is back");
                Assert.That(Count("SELECT count(*) FROM pg_policies WHERE policyname = 'pol_dep'"), Is.EqualTo(1), "and the policy");
                Assert.That(changed.Audit.Select(r => $"{r.ObjectType} {r.Action}"), Is.SupersetOf(new[] { "materializedView dropped", "policy dropped" }), changed.DescribeAudit());
            });
        }
        finally
        {
            Exec("DROP MATERIALIZED VIEW IF EXISTS public.mv_dep; " + Drops);
        }
    }

    // A dropped view or materialized view lost its privileges: the script or declaration that re-creates it does not carry them.
    [Test]
    public void AColumnTypeChange_PutsBackTheGrantsOnTheDependentsItDrops()
    {
        Exec("DROP MATERIALIZED VIEW IF EXISTS public.mv_dep; " + Drops);
        Exec("DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'tcd_reader') THEN CREATE ROLE tcd_reader NOLOGIN; END IF; END $$");
        try
        {
            void WriteWith(string type)
            {
                WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""", "Views", "Materialized Views");
                WriteFile("Tables", "public.t_dep.json", $$"""
                    { "Schema": "public", "Name": "t_dep",
                      "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
                      "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                    """);
                WriteFile("Views", "public.v_dep.sql", "CREATE OR REPLACE VIEW public.v_dep AS SELECT id, a FROM public.t_dep;");
                WriteFile("Materialized Views", "public.mv_dep.json", """
                    { "Schema": "public", "Name": "mv_dep", "Definition": "SELECT sum(a) AS total FROM public.t_dep" }
                    """);
            }
            WriteWith("integer");
            Deploy();
            Exec("GRANT SELECT ON public.v_dep TO tcd_reader; GRANT SELECT ON public.mv_dep TO tcd_reader");

            WriteWith("bigint");
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("bigint"));
                Assert.That(Scalar("SELECT has_table_privilege('tcd_reader', 'public.v_dep', 'SELECT')"), Is.True, "the view's grant is back");
                Assert.That(Scalar("SELECT has_table_privilege('tcd_reader', 'public.mv_dep', 'SELECT')"), Is.True, "and the materialized view's");
            });
        }
        finally
        {
            Exec("DROP MATERIALIZED VIEW IF EXISTS public.mv_dep; " + Drops + "; DROP ROLE IF EXISTS tcd_reader");
        }
    }

    private const string RoleAndSchema = """
        DROP SCHEMA IF EXISTS tcd_dp CASCADE;
        DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'tcd_dp_reader') THEN CREATE ROLE tcd_dp_reader NOLOGIN; END IF; END $$;
        CREATE SCHEMA tcd_dp
        """;
    private const string DropRoleAndSchema = "DROP SCHEMA IF EXISTS tcd_dp CASCADE; DROP OWNED BY tcd_dp_reader; DROP ROLE tcd_dp_reader";

    private void WriteOwnSchema(string type, string grantedScriptTail = "", string viewColumns = "id, a", string stop = null, bool matviewKeepsB = true)
    {
        WritePackage("""
            { "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" },
            { "FolderPath": "Procedures", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Procedures" },
            { "FolderPath": "Stop", "QuenchSlot": "AfterTablesScripts" }
            """, "Views", "Procedures", "Stop", "Materialized Views");
        WriteFile("Tables", "tcd_dp.t.json", $$"""
            { "Schema": "tcd_dp", "Name": "t",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tcd_dp_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Views", "tcd_dp.v_plain.sql", $"CREATE OR REPLACE VIEW tcd_dp.v_plain AS SELECT {viewColumns} FROM tcd_dp.t;");
        WriteFile("Views", "tcd_dp.v_granting.sql", "CREATE OR REPLACE VIEW tcd_dp.v_granting AS SELECT id, a FROM tcd_dp.t;" + grantedScriptTail);
        WriteFile("Procedures", "tcd_dp.p.sql", $"DROP PROCEDURE IF EXISTS tcd_dp.p();\nCREATE PROCEDURE tcd_dp.p() LANGUAGE sql AS $$ SELECT '{type}' $$;");
        WriteFile("Materialized Views", "tcd_dp.mv.json", $$"""
            { "Schema": "tcd_dp", "Name": "mv", "Definition": "SELECT id, a{{(matviewKeepsB ? ", id AS b" : "")}} FROM tcd_dp.t" }
            """);
        if (stop != null) WriteFile("Stop", "stop.sql", stop);
    }

    private object CanRead(string relation) => Scalar($"SELECT has_table_privilege('tcd_dp_reader', 'tcd_dp.{relation}', 'SELECT')");

    // A view, a materialized view and a procedure the deploy creates again get what default privileges grant, which the old
    // ones did not have. Where the script itself grants, the role keeps the access.
    [Test]
    public void AnObjectCreatedAgain_GivesARoleNothingItDidNotHave_UnlessItsScriptGrants()
    {
        Exec(RoleAndSchema);
        try
        {
            WriteOwnSchema("integer");
            Deploy();
            Exec("REVOKE EXECUTE ON PROCEDURE tcd_dp.p() FROM PUBLIC");
            Exec("ALTER DEFAULT PRIVILEGES IN SCHEMA tcd_dp GRANT SELECT ON TABLES TO tcd_dp_reader; ALTER DEFAULT PRIVILEGES IN SCHEMA tcd_dp GRANT EXECUTE ON ROUTINES TO tcd_dp_reader");

            WriteOwnSchema("bigint", "\nGRANT SELECT ON tcd_dp.v_granting TO tcd_dp_reader;");
            Deploy();

            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'tcd_dp.v_plain'::regclass AND attname = 'a'"), Is.EqualTo("bigint"), "setup: the views are created again");
                Assert.That(CanRead("v_plain"), Is.False, "view");
                Assert.That(CanRead("mv"), Is.False, "materialized view");
                Assert.That(Scalar("SELECT has_function_privilege('tcd_dp_reader', 'tcd_dp.p()', 'EXECUTE')"), Is.False, "procedure");
                Assert.That(CanRead("v_granting"), Is.True, "the package grants it");
            });
        }
        finally
        {
            Exec(DropRoleAndSchema);
        }
    }

    [Test]
    public void AMaterializedViewThatLosesAColumnWithAComment_IsCreatedAgain()
    {
        Exec(RoleAndSchema);
        try
        {
            WriteOwnSchema("integer");
            Deploy();
            Exec("COMMENT ON COLUMN tcd_dp.mv.b IS 'leaves'; COMMENT ON COLUMN tcd_dp.mv.a IS 'stays'");
            WriteOwnSchema("integer", matviewKeepsB: false);
            Deploy();
            Assert.That(Scalar("SELECT string_agg(attname || ':' || COALESCE(col_description(attrelid, attnum), ''), ',' ORDER BY attnum) FROM pg_attribute WHERE attrelid = 'tcd_dp.mv'::regclass AND attnum > 0"), Is.EqualTo("id:,a:stays"));
        }
        finally
        {
            Exec(DropRoleAndSchema);
        }
    }

    // The grants are known to the deploy that dropped the view and to nothing after it.
    [Test]
    public void ADeployThatStopsAfterTheTables_PutsBackTheGrantsOfTheViewsItCreatedAgain()
    {
        Exec(RoleAndSchema);
        try
        {
            WriteOwnSchema("integer");
            Deploy();
            Exec("GRANT SELECT ON tcd_dp.v_plain TO tcd_dp_reader; COMMENT ON VIEW tcd_dp.v_plain IS 'by hand'");
            WriteOwnSchema("bigint", stop: "DO $$ BEGIN RAISE EXCEPTION 'stops here'; END $$;");
            Deploy(expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'tcd_dp.v_plain'::regclass AND attname = 'a'"), Is.EqualTo("bigint"), "setup: the view is created again");
                Assert.That(CanRead("v_plain"), Is.True);
                Assert.That(Scalar("SELECT obj_description('tcd_dp.v_plain'::regclass, 'pg_class')"), Is.EqualTo("by hand"));
            });
        }
        finally
        {
            Exec(DropRoleAndSchema);
        }
    }

    [Test]
    public void ADeployThatStopsWithADroppedViewMissing_ListsItsGrants()
    {
        Exec(RoleAndSchema);
        try
        {
            WriteOwnSchema("integer");
            Deploy();
            Exec("GRANT SELECT ON tcd_dp.v_plain TO tcd_dp_reader");
            WriteOwnSchema("bigint", viewColumns: "id, a, not_there");
            var stopped = Deploy(expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(Count("SELECT count(*) FROM pg_views WHERE schemaname = 'tcd_dp' AND viewname = 'v_plain'"), Is.EqualTo(0), "setup: the view is missing");
                Assert.That(string.Join("\n", stopped.Log), Does.Contain("tcd_dp.v_plain was dropped for a change and is without its grants").And.Contain("GRANT SELECT ON TABLE tcd_dp.v_plain TO tcd_dp_reader;"));
            });
        }
        finally
        {
            Exec(DropRoleAndSchema);
        }
    }

    // PG-091: a cast that can change a value (text to date drops a time) is left to the user, and the table JSON cannot say it.
    // The documented recipe is a guarded Before script; the table pass then finds the column already at its type.
    [Test]
    public void AColumnTypeChange_PostgreSQLWillNotCast_DeploysThroughTheDocumentedBeforeScript()
    {
        Exec(Drops);
        try
        {
            void WriteWith(string type, bool withScript)
            {
                WritePackage("""{ "FolderPath": "Before", "QuenchSlot": "Before" }""", "Before");
                WriteFile("Tables", "public.t_dep.json", $$"""
                    { "Schema": "public", "Name": "t_dep",
                      "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
                      "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                    """);
                if (withScript) WriteFile("Before", "t_dep.a to date.sql", """
                    DO $$
                    BEGIN
                      IF EXISTS (SELECT 1 FROM information_schema.columns
                                 WHERE table_schema = 'public' AND table_name = 't_dep' AND column_name = 'a' AND data_type = 'text') THEN
                        ALTER TABLE public.t_dep ALTER COLUMN a TYPE date USING trim(a)::date;
                      END IF;
                    END $$;
                    """);
            }
            WriteWith("text", withScript: false);
            Deploy();
            Exec("INSERT INTO public.t_dep VALUES (1, ' 2024-01-02 ')");

            WriteWith("date", withScript: false);
            var refused = Deploy(expectSuccess: false);
            Assert.That(refused.Log, Has.Some.Contains("cannot be cast automatically"), string.Join("\n", refused.Log));

            WriteWith("date", withScript: true);
            Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("date"));
                Assert.That(Scalar("SELECT a::text FROM public.t_dep WHERE id = 1"), Is.EqualTo("2024-01-02"), "converted by the script's USING");
            });
        }
        finally
        {
            Exec(Drops);
        }
    }

    // A trigger's WHEN clause and a publication's row filter over the column block the change too. The catalog describes
    // both in full, so neither needs declaring: these are made by hand, and both come back as they were.
    [Test]
    public void AColumnTypeChange_UnderATriggerWhenClauseAndAPublicationRowFilter_Deploys_AndBothAreBack()
    {
        var withPublication = Convert.ToInt32(Scalar("SELECT current_setting('server_version_num')::int")) >= 150000;
        const string cleanup = "DROP PUBLICATION IF EXISTS pub_dep; DROP TABLE IF EXISTS public.t_dep; DROP FUNCTION IF EXISTS public.trg_dep_fn()";
        Exec(cleanup);
        try
        {
            void WriteTable(string type)
            {
                WritePackage("", []);
                WriteFile("Tables", "public.t_dep.json", $$"""
                    { "Schema": "public", "Name": "t_dep",
                      "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
                      "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                    """);
            }
            WriteTable("integer");
            Deploy();
            Exec("""
                CREATE FUNCTION public.trg_dep_fn() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;
                CREATE TRIGGER trg_dep BEFORE UPDATE OF a ON public.t_dep FOR EACH ROW WHEN (NEW.a > 0) EXECUTE FUNCTION public.trg_dep_fn();
                ALTER TABLE public.t_dep DISABLE TRIGGER trg_dep;
                COMMENT ON TRIGGER trg_dep ON public.t_dep IS 'kept';
                """);
            if (withPublication) Exec("CREATE PUBLICATION pub_dep FOR TABLE public.t_dep (id, a) WHERE (a > 0)");

            WriteTable("bigint");
            var changed = Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("bigint"));
                Assert.That(Scalar("SELECT COALESCE((SELECT pg_get_triggerdef(oid) || ' ' || tgenabled::text || ' ' || obj_description(oid, 'pg_trigger') FROM pg_trigger WHERE tgname = 'trg_dep'), 'missing')"),
                    Does.Contain("UPDATE OF a").And.Contain("WHEN ((new.a > 0))").And.EndWith(" D kept"), "the trigger is back, still disabled, with its comment");
                if (withPublication)
                    Assert.That(Scalar("SELECT COALESCE((SELECT array_to_string(attnames, ',') || ' ' || rowfilter FROM pg_publication_tables WHERE pubname = 'pub_dep'), 'missing')"),
                        Is.EqualTo("id,a (a > 0)"), "and the publication has its column list and row filter");
                Assert.That(changed.Audit.Select(r => $"{r.ObjectType} {r.Action}"), Is.SupersetOf(new[] { "trigger dropped", "trigger created" }), changed.DescribeAudit());
            });
        }
        finally
        {
            Exec(cleanup);
        }
    }

    // What the package does not declare cannot be put back, so the deploy stops by name before dropping anything.
    [Test]
    public void AColumnTypeChange_UnderAViewThePackageDoesNotDeclare_StopsBeforeDroppingAnything()
    {
        Exec("DROP VIEW IF EXISTS public.v_mine; " + Drops);
        try
        {
            WritePackage("", []);
            void WriteTable(string type) => WriteFile("Tables", "public.t_dep.json", $$"""
                { "Schema": "public", "Name": "t_dep",
                  "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "{{type}}", "Nullable": true } ],
                  "Indexes": [ { "Name": "pk_t_dep", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
                """);
            WriteTable("integer");
            Deploy();
            Exec("CREATE VIEW public.v_mine AS SELECT a FROM public.t_dep");
            WriteTable("bigint");
            var refused = Deploy(expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(refused.Log, Has.Some.Contains("view public.v_mine"), string.Join("\n", refused.Log));
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("integer"));
                Assert.That(Count("SELECT count(*) FROM pg_views WHERE viewname = 'v_mine'"), Is.EqualTo(1), "and the view is still there");
            });
        }
        finally
        {
            Exec("DROP VIEW IF EXISTS public.v_mine; " + Drops);
        }
    }

    [Test]
    public void AColumnTypeChange_UnderADependentViewAndBeginAtomicFunction_Deploys_AndBothAreBackInTheSameRun()
    {
        if (Convert.ToInt32(Scalar("SELECT current_setting('server_version_num')::int")) < 140000)
            Assert.Ignore("SQL-standard routine bodies are PostgreSQL 14.");
        Exec(Drops);
        try
        {
            Write("integer");
            var first = Deploy();
            Assert.That(first.Outcomes.Values, Is.All.EqualTo(ScriptOutcome.Applied), "the BEGIN ATOMIC function deploys: " + first.Describe());
            Exec("INSERT INTO public.t_dep VALUES (1, 20), (2, 22)");

            Write("bigint");
            var changed = Deploy();
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.t_dep'::regclass AND attname = 'a'"), Is.EqualTo("bigint"));
                Assert.That(Scalar("SELECT public.f_dep()"), Is.EqualTo(42), "the function is back in the same run, and works");
                Assert.That(Count("SELECT count(*) FROM public.v_dep"), Is.EqualTo(2), "and so is the view");
                Assert.That(changed.Audit.Select(r => $"{r.ObjectType} {r.ObjectName} {r.Action}"),
                    Is.SupersetOf(new[] { "view public.v_dep dropped", "function public.f_dep dropped" }), changed.DescribeAudit());
            });

            var again = Deploy();
            Assert.That(again.Outcomes.Values, Is.All.EqualTo(ScriptOutcome.Unchanged), "then a redeploy runs neither: " + again.Describe());
        }
        finally
        {
            Exec(Drops);
        }
    }
}
