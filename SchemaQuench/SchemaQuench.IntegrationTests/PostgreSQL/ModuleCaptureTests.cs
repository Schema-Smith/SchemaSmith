// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ModuleCaptureTests : ModuleCaptureSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";

    protected override string Grantee => "cap_role";
    private string ProcedureAcl => $"SELECT (aclexplode(p.proacl)).* FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = '{Procedure}'";

    protected override string DroppingScript(int value) =>
        $"DROP PROCEDURE IF EXISTS public.{Procedure}();\nCREATE PROCEDURE public.{Procedure}() LANGUAGE sql AS $$ SELECT {value} $$;";
    protected override string AlteringScript(int value) => $"CREATE OR REPLACE PROCEDURE public.{Procedure}() LANGUAGE sql AS $$ SELECT {value} $$;";
    protected override string TableJson(string table) => $$"""
        { "Schema": "public", "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "a", "DataType": "integer", "Nullable": true, "Default": "0" } ],
          "Indexes": [ { "Name": "pk_{{table}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;
    protected override string TableFileName(string table) => $"public.{table}.json";
    protected override string DropProcedure => $"DROP PROCEDURE IF EXISTS public.{Procedure}()";
    protected override string DropTable => $"DROP TABLE IF EXISTS public.{Table} CASCADE";
    protected override void GrantExecute() => Exec($"""
        DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Grantee}') THEN CREATE ROLE {Grantee} NOLOGIN; END IF; END $$;
        REVOKE EXECUTE ON PROCEDURE public.{Procedure}() FROM PUBLIC; GRANT EXECUTE ON PROCEDURE public.{Procedure}() TO {Grantee};
        """);
    protected override void DropGrantee() =>
        Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Grantee}') THEN EXECUTE 'DROP OWNED BY {Grantee}'; EXECUTE 'DROP ROLE {Grantee}'; END IF; END $$");
    protected override long GrantCount() =>
        Count($"SELECT COUNT(*) FROM ({ProcedureAcl}) a WHERE a.privilege_type = 'EXECUTE' AND a.grantee = (SELECT oid FROM pg_roles WHERE rolname = '{Grantee}')");
    protected override string Definition() =>
        Scalar($"SELECT p.prosrc FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = '{Procedure}'")?.ToString() ?? "";
    protected override IEnumerable<string> BreakCapturePermissions =>
        ["CREATE OR REPLACE FUNCTION \"SchemaSmith\".\"CapturePermissions\"(p_Schema TEXT, p_Name TEXT, p_Kind TEXT) RETURNS TEXT LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'capture broken on purpose'; END $$"];
    protected override IEnumerable<string> BreakReapplyPermissions =>
        ["CREATE OR REPLACE PROCEDURE \"SchemaSmith\".\"ReapplyPermissions\"(p_Script TEXT, p_ObjectType TEXT, p_ObjectName TEXT, p_WhatIf BOOLEAN) LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'reapply broken on purpose'; END $$"];
    protected override IEnumerable<string> BreakExpressionMapRecord =>
        ["CREATE OR REPLACE PROCEDURE \"SchemaSmith\".\"ExpressionMapRecord\"(p_WhatIf BOOLEAN DEFAULT FALSE) LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'expression map broken on purpose'; END $$"];
    protected override string BreakTheAuditRead => "ALTER TABLE \"SchemaSmith\".\"ChangeAudit\" RENAME COLUMN \"Mode\" TO \"Mode_unreadable\"";
    protected override string MendTheAuditRead => "ALTER TABLE \"SchemaSmith\".\"ChangeAudit\" RENAME COLUMN \"Mode_unreadable\" TO \"Mode\"";

    // A script whose grants could not be put back has already run. A later pass of the slot (made because another script
    // that waited on a dependency went through) must not run it again: it would drop the module a second time, with nothing
    // left to put back. It is reported once and the target fails. aa_dep waits on zz_q, which comes after cap_p.
    [Test]
    public void AFailedReapply_IsNotRunAgainByALaterPass()
    {
        try
        {
            Exec("CREATE TABLE public.cap_runs (n INTEGER);");
            Break(BreakReapplyPermissions);
            WriteFile("Procedures", "aa_dep.sql", "CREATE OR REPLACE PROCEDURE public.aa_dep() LANGUAGE sql AS $$ CALL public.zz_q() $$;");
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(808) + "\nINSERT INTO public.cap_runs VALUES (1);");
            WriteFile("Procedures", "zz_q.sql", "CREATE OR REPLACE PROCEDURE public.zz_q() LANGUAGE sql AS $$ SELECT 1 $$;");

            var run = RunDrift("", new Dictionary<string, string>(NoKindle)
            {
                ["UpdateTables"] = "false", ["TrackRunOnceMigrations"] = "false", ["Target:SkipUnchangedObjects"] = "false"
            });

            Assert.Multiple(() =>
            {
                Assert.That(Count("SELECT COUNT(*) FROM public.cap_runs"), Is.EqualTo(1), "the dropping script ran once: " + run.Describe());
                Assert.That(Count("SELECT COUNT(*) FROM pg_proc WHERE proname = 'aa_dep'"), Is.EqualTo(1), "the second pass happened: aa_dep went through once zz_q existed");
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Log.Count(l => l != null && l.StartsWith("ERROR") && l.Contains("Unable to quench") && l.Contains("could not be put back")), Is.EqualTo(1), "reported once: " + run.Describe());
            });
        }
        finally
        {
            Exec("DROP PROCEDURE IF EXISTS public.aa_dep(); DROP PROCEDURE IF EXISTS public.zz_q(); DROP TABLE IF EXISTS public.cap_runs");
        }
    }

    // The realistic refusal: a deploy login with no USAGE on "SchemaSmith". The grants read fails in the first object pass,
    // and the Before slot, which cannot read the run-once record either, fails the target before the final object pass
    // where a refused script is reported. A refusal still standing when the target fails is reported then, so the log names
    // it and its remedy.
    [Test]
    public void ALoginWithoutUsageOnTheHelpers_IsToldWhyItsDroppingScriptWasRefused()
    {
        var owner = "cap_owner_" + Guid.NewGuid().ToString("N")[..8];
        var password = "Cp" + Guid.NewGuid().ToString("N")[..20];
        try
        {
            Exec($"""
                CREATE ROLE {owner} LOGIN PASSWORD '{password}' NOSUPERUSER;
                GRANT CONNECT ON DATABASE "{MainDb}" TO {owner};
                GRANT USAGE, CREATE ON SCHEMA public TO {owner};
                ALTER PROCEDURE public.{Procedure}() OWNER TO {owner};
                """);
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(909));

            var run = RunDrift("", new Dictionary<string, string>(NoKindle)
            {
                ["UpdateTables"] = "false", ["Target:SkipUnchangedObjects"] = "false", ["Target:User"] = owner, ["Target:Password"] = password
            });

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("Cannot read which Before scripts have already run"), "setup: the target fails at the Before slot, before the final object pass: " + run.Describe());
                Assert.That(run.Log.Where(l => l != null && l.StartsWith("ERROR") && l.Contains("Unable to quench '") && l.Contains($"Could not read the grants on public.{Procedure}")
                    && l.Contains("so the script was not run") && l.Contains("USAGE on the \"SchemaSmith\" schema")).ToList(), Has.Count.EqualTo(1), "the refusal, its reason and its remedy, once: " + run.Describe());
                Assert.That(run.Log.FindIndex(l => l != null && l.Contains($"Could not read the grants on public.{Procedure}")),
                    Is.GreaterThan(run.Log.FindIndex(l => l != null && l.Contains("Cannot read which Before scripts have already run"))),
                    "the target's own cause is said first: " + run.Describe());
                Assert.That(Definition(), Does.Contain("101"), "the script did not run");
                Assert.That(GrantCount(), Is.EqualTo(1), "and the grant is still there");
            });
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{owner}') THEN EXECUTE 'REASSIGN OWNED BY {owner} TO CURRENT_USER'; EXECUTE 'DROP OWNED BY {owner}'; EXECUTE 'DROP ROLE {owner}'; END IF; END $$");
        }
    }

    // PostgreSQL lets only a module's owner drop or replace it, and any login reads the catalog's ACLs, so a deploy login
    // that can run a dropping script can always read the grants it would take away: there is no silent case. Proven as a
    // non-superuser owner.
    [Test]
    public void ANonSuperuserOwner_KeepsTheGrantsOfTheProcedureItReplaces_WithOrWithoutInsertOnTheChangeAudit()
    {
        var owner = "cap_owner_" + Guid.NewGuid().ToString("N")[..8];
        var password = "Cp" + Guid.NewGuid().ToString("N")[..20];
        try
        {
            Exec($"""
                CREATE ROLE {owner} LOGIN PASSWORD '{password}' NOSUPERUSER;
                GRANT CONNECT ON DATABASE "{MainDb}" TO {owner};
                GRANT USAGE, CREATE ON SCHEMA public TO {owner};
                GRANT USAGE ON SCHEMA "SchemaSmith" TO {owner};
                ALTER PROCEDURE public.{Procedure}() OWNER TO {owner};
                """);
            var asOwner = new Dictionary<string, string>(NoKindle)
            {
                ["UpdateTables"] = "false", ["TrackRunOnceMigrations"] = "false", ["Target:SkipUnchangedObjects"] = "false", ["Target:User"] = owner, ["Target:Password"] = password
            };

            // Putting the grants back also records them in SchemaSmith's change audit. The procedure runs with the caller's
            // rights, and a deploy login without INSERT on the audit still gets the grants back: the record is skipped, with
            // a notice, and only the summary misses the object.
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(606));
            // The preview form, which a table rebuild's preview calls, records too; it goes on without the record the same way.
            Npgsql.PostgresException previewWithoutAudit = null;
            try { Exec($"""SET ROLE {owner}; CALL "SchemaSmith"."ReapplyPermissions"('SELECT 1', 'procedure', 'public.{Procedure}', TRUE);"""); }
            catch (Npgsql.PostgresException e) { previewWithoutAudit = e; }
            finally { Exec("RESET ROLE"); }
            var withoutAudit = RunDrift("", asOwner);
            var keptWithoutAudit = GrantCount();
            var definitionWithoutAudit = Definition();

            Exec($"""GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."ChangeAudit" TO {owner};""");
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(707));
            var withAudit = RunDrift("", asOwner);

            Assert.Multiple(() =>
            {
                Assert.That(previewWithoutAudit?.Message, Is.Null, "the preview form does not fail without INSERT on the audit");
                Assert.That(withoutAudit.ExitCode, Is.EqualTo(0), withoutAudit.Describe());
                Assert.That(definitionWithoutAudit, Does.Contain("606"), "the owner's script ran");
                Assert.That(keptWithoutAudit, Is.EqualTo(1), "and the grant its DROP took away was put back, though it could not be recorded");
                Assert.That(withoutAudit.Log.Count(l => l != null && l.Contains($"Could not record the re-apply on public.{Procedure} in the change audit")), Is.EqualTo(1), withoutAudit.Describe());
                Assert.That(withAudit.ExitCode, Is.EqualTo(0), withAudit.Describe());
                Assert.That(Definition(), Does.Contain("707"), "the owner's script ran");
                Assert.That(GrantCount(), Is.EqualTo(1), "and the grant its DROP took away was read and put back");
                Assert.That(withAudit.Log, Has.None.Contains("Could not record the re-apply"), "with INSERT on the audit the re-apply is recorded");
            });
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{owner}') THEN EXECUTE 'REASSIGN OWNED BY {owner} TO CURRENT_USER'; EXECUTE 'DROP OWNED BY {owner}'; EXECUTE 'DROP ROLE {owner}'; END IF; END $$");
        }
    }
}
