// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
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

    private const string Grantee = "cap_role";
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
    protected override IEnumerable<string> BreakExpressionMapRecord =>
        ["CREATE OR REPLACE PROCEDURE \"SchemaSmith\".\"ExpressionMapRecord\"(p_WhatIf BOOLEAN DEFAULT FALSE) LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'expression map broken on purpose'; END $$"];

    // PostgreSQL lets only a module's owner drop or replace it, and any login reads the catalog's ACLs, so a deploy login
    // that can run a dropping script can always read the grants it would take away: there is no silent case. Proven as a
    // non-superuser owner.
    [Test]
    public void ANonSuperuserOwner_ReadsTheGrantsOfTheProcedureItReplaces()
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

            // Putting the grants back records them in SchemaSmith's change audit, in the same statement: without INSERT on it
            // the statement fails and takes the grants with it. Released versions left the script marked done and the run
            // succeeded with the grant gone; it is a failed script now.
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(606));
            var withoutAudit = RunDrift("", asOwner);
            var lostWithoutAudit = GrantCount();

            Exec($"""
                GRANT EXECUTE ON PROCEDURE public.{Procedure}() TO {Grantee};
                GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."ChangeAudit" TO {owner};
                """);
            WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(707));
            var withAudit = RunDrift("", asOwner);

            Assert.Multiple(() =>
            {
                Assert.That(withoutAudit.ExitCode, Is.EqualTo(2), withoutAudit.Describe());
                Assert.That(withoutAudit.Log, Has.Some.Contains("could not be put back"), withoutAudit.Describe());
                Assert.That(lostWithoutAudit, Is.EqualTo(0), "the grant that could not be put back is gone, which is why the run fails");
                Assert.That(withAudit.ExitCode, Is.EqualTo(0), withAudit.Describe());
                Assert.That(Definition(), Does.Contain("707"), "the owner's script ran");
                Assert.That(GrantCount(), Is.EqualTo(1), "and the grant its DROP took away was read and put back");
            });
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{owner}') THEN EXECUTE 'REASSIGN OWNED BY {owner} TO CURRENT_USER'; EXECUTE 'DROP OWNED BY {owner}'; EXECUTE 'DROP ROLE {owner}'; END IF; END $$");
        }
    }
}
