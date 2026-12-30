// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

// What a package leaves out about row-level security, a policy or the primary key stays as the server has it, with a warning; what it
// says, the deploy does.
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class KeptProtectionsTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "KeptProtectionsProduct";

    private const string Key = """{ "Name": "pk_kp", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }""";
    private const string On = """ "RowLevelSecurity": true, "ForceRowLevelSecurity": true, """;
    private const string Off = """ "RowLevelSecurity": false, "ForceRowLevelSecurity": false, """;
    private const string Restrictive = """{ "Name": "p1", "Permissive": "RESTRICTIVE", "Command": "SELECT", "Roles": "pg_monitor", "UsingExpression": "(id > 1)" }""";
    private const string Second = """{ "Name": "p2", "Command": "DELETE", "UsingExpression": "((id > 2) OR (note IS NULL))", "Description": "by hand" }""";
    private static readonly System.Collections.Generic.Dictionary<string, string> PreventDrop = new() { ["PreventDrop"] = "true" };
    private const string Bare = """{ "Name": "p1", "UsingExpression": "(id > 1)" }""";

    [SetUp]
    [TearDown]
    public void DropTables() => Exec("DROP TABLE IF EXISTS public.kp; DROP TABLE IF EXISTS public.kp_new;");

    private void Write(string settings, string policies, string indexes = Key, string noteType = "integer", string name = "kp")
    {
        WritePackage("");
        WriteFile("Tables", "public.kp.json", $$"""
            { "Schema": "public", "Name": "{{name}}", {{settings}}
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "note", "DataType": "{{noteType}}", "Nullable": true } ],
              "Policies": [ {{policies}} ],
              "Indexes": [ {{indexes}} ] }
            """);
    }

    private string Security(string table = "kp") => Convert.ToString(Scalar($"SELECT relrowsecurity::TEXT || '/' || relforcerowsecurity::TEXT FROM pg_class WHERE oid = 'public.{table}'::regclass"));
    private string Policy(string table = "kp") => Convert.ToString(Scalar($"SELECT COALESCE(string_agg(policyname || ' ' || permissive || ' ' || cmd || ' ' || array_to_string(roles, ','), ';' ORDER BY policyname), '') FROM pg_policies WHERE schemaname = 'public' AND tablename = '{table}'"));
    private static string[] Warnings(DeployResult result) => result.Log.Where(l => l.StartsWith("WARN ", StringComparison.Ordinal)).ToArray();

    [Test]
    public void SecurityAndAPolicysReachThePackageLeavesOut_Stay_AndAreNamed()
    {
        Write(On, Restrictive);
        Deploy();

        Write("", Bare);
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Security(), Is.EqualTo("true/true"));
            Assert.That(Policy(), Is.EqualTo("p1 RESTRICTIVE SELECT pg_monitor"));
            foreach (var run in new[] { preview, deploy })
            {
                Assert.That(Warnings(run), Has.Exactly(1).EndsWith("Kept row-level security on public.kp: the package does not set it. \"RowLevelSecurity\": true declares it, \"RowLevelSecurity\": false switches it off"), string.Join("\n", run.Log));
                Assert.That(Warnings(run), Has.Exactly(1).Contains("Kept forced row-level security on public.kp"));
                Assert.That(Warnings(run), Has.Exactly(1).EndsWith("Kept policy public.kp.p1 RESTRICTIVE and on SELECT and for pg_monitor: the package does not set Permissive and Command and Roles. \"Permissive\": \"PERMISSIVE\" makes it permissive, \"Command\": \"ALL\" applies it to every command, \"Roles\": \"PUBLIC\" applies it to every role"));
                Assert.That(run.Audit, Is.Empty, run.DescribeAudit());
            }
        });
    }

    [Test]
    public void WhatThePackageLeavesOut_StaysThroughARename_AndAChangeOfThePolicy()
    {
        Write(On, Restrictive);
        Deploy();

        Write(""" "OldName": "kp", """, """{ "Name": "p1", "UsingExpression": "(id > 2)" }""", name: "kp_new");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Security("kp_new"), Is.EqualTo("true/true"));
            Assert.That(Policy("kp_new"), Is.EqualTo("p1 RESTRICTIVE SELECT pg_monitor"));
            Assert.That(Count("SELECT COUNT(*) FROM pg_policies WHERE tablename = 'kp_new' AND qual LIKE '%2%'"), Is.EqualTo(1), "the expression did change");
        });
    }

    [Test]
    public void WhatThePackageSwitchesOffOrWidens_IsDone_AndNamed()
    {
        Write(On, Restrictive);
        Deploy();

        Write(Off, """{ "Name": "p1", "Permissive": "PERMISSIVE", "Command": "ALL", "Roles": "PUBLIC", "UsingExpression": "(id > 1)" }""");
        var deploy = Deploy();
        var again = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Security(), Is.EqualTo("false/false"));
            Assert.That(Policy(), Is.EqualTo("p1 PERMISSIVE ALL public"));
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Switching row-level security off on public.kp"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Policy public.kp.p1 becomes PERMISSIVE"));
            Assert.That(Warnings(again).Where(w => w.Contains("public.kp")), Is.Empty);
        });
    }

    [Test]
    public void ANewPolicyThatLeavesThemOut_IsPermissiveOnEveryCommandAndForEveryone()
    {
        Write(On, Bare);
        Deploy();

        Assert.That(Policy(), Is.EqualTo("p1 PERMISSIVE ALL public"));
    }

    [Test]
    public void APolicyThePackageDropsIsGone_AndNamed()
    {
        Write(On, Restrictive);
        Deploy();

        Write(On, "");
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Policy(), Is.Empty);
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Dropping policy public.kp.p1"), string.Join("\n", deploy.Log));
        });
    }

    // One policy left out of the file and one table whose file has none at all; DestructiveChangePolicy has nothing to refuse.
    [Test]
    public void UnderPreventDrop_APolicyThePackageDoesNotDeclare_Stays_AndIsNamedAndListed([Values] bool oneStillDeclared, [Values("warn", "fail")] string destructive)
    {
        Write(On, $"{Restrictive}, {Second}");
        Deploy();
        var before = Live();

        Write(On, oneStillDeclared ? Restrictive : "");
        var settings = new System.Collections.Generic.Dictionary<string, string>(PreventDrop) { ["Target:DestructiveChangePolicy"] = destructive };
        var preview = RunDrift("--WhatIf", settings);
        var deploy = RunDrift("", settings);
        var again = RunDrift("", settings);

        Assert.Multiple(() =>
        {
            Assert.That(Live(), Is.EqualTo(before));
            foreach (var run in new[] { preview, deploy, again })
            {
                Assert.That(run.ExitCode, Is.Zero, run.Describe());
                foreach (var (policy, kept) in new[] { ("p1", !oneStillDeclared), ("p2", true) })
                {
                    var named = $"Kept policy public.kp.{policy}, which the package does not declare: PreventDrop is on";
                    Assert.That(run.Log.Count(l => l != null && l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains(named)), Is.EqualTo(kept ? 1 : 0), run.Describe());
                    Assert.That(run.Suppressed().Contains($"public.kp.{policy}"), Is.EqualTo(kept), run.SummaryJson);
                }
            }
        });

        RunDrift("");
        Assert.That(Policy(), Is.EqualTo(oneStillDeclared ? "p1 RESTRICTIVE SELECT pg_monitor" : ""), "without PreventDrop it goes, as before");
    }

    // A type change takes the policies that read the column off and puts them back, and a rename moves them: the undeclared one
    // goes along. No table is rebuilt under PreventDrop.
    [Test]
    public void UnderPreventDrop_AnUndeclaredPolicyStays_ThroughATypeChange_AndARename()
    {
        Write(On, $"{Restrictive}, {Second}");
        Deploy();
        var before = Live();

        Write(On, Restrictive, noteType: "bigint");
        var typeChange = RunDrift("", PreventDrop);
        Assert.Multiple(() =>
        {
            Assert.That(typeChange.ExitCode, Is.Zero, typeChange.Describe());
            Assert.That(Scalar("SELECT data_type FROM information_schema.columns WHERE table_name = 'kp' AND column_name = 'note'"), Is.EqualTo("bigint"));
            Assert.That(Live(), Is.EqualTo(before));
        });

        Write(On + """ "OldName": "kp", """, Restrictive, noteType: "bigint", name: "kp_new");
        var rename = RunDrift("", PreventDrop);
        Assert.Multiple(() =>
        {
            Assert.That(rename.ExitCode, Is.Zero, rename.Describe());
            Assert.That(Live("kp_new"), Is.EqualTo(before));
        });
    }

    private string Live(string table = "kp") => Convert.ToString(Scalar($"""
        SELECT string_agg(concat_ws(' ', p.policyname, p.permissive, p.cmd, array_to_string(p.roles, ','), p.qual, p.with_check, obj_description(o.oid, 'pg_policy')), ';' ORDER BY p.policyname)
          FROM pg_policies p JOIN pg_policy o ON o.polname = p.policyname AND o.polrelid = 'public.{table}'::regclass WHERE p.schemaname = 'public' AND p.tablename = '{table}'
        """));

    [Test]
    public void APrimaryKeyThePackageLeavesOut_Stays_AndIsNamed([Values] bool dropUnknown)
    {
        Write("", "");
        Deploy();
        if (dropUnknown) Exec("""DELETE FROM "SchemaSmith"."ProductOwnership" WHERE "TableName" = 'kp' AND "IndexName" = 'pk_kp'""");

        Write("", "", """{ "Name": "ix_kp", "IndexColumns": "note" }""");
        var preview = Deploy(whatIf: true, dropUnknownIndexes: dropUnknown);
        var deploy = Deploy(dropUnknownIndexes: dropUnknown);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM pg_index WHERE indrelid = 'public.kp'::regclass AND indisprimary"), Is.EqualTo(1));
            Assert.That(Count("SELECT COUNT(*) FROM pg_indexes WHERE tablename = 'kp' AND indexname = 'ix_kp'"), Is.EqualTo(1), "the declared index is created");
            Assert.That(Warnings(deploy), Has.Exactly(1).Contains("Kept primary key public.kp.pk_kp"), string.Join("\n", deploy.Log));
            Assert.That(Warnings(preview), Has.Exactly(1).Contains("Kept primary key public.kp.pk_kp"), string.Join("\n", preview.Log));
            Assert.That(preview.Audit.Concat(deploy.Audit).Where(a => a.ObjectName.Contains("pk_kp")), Is.Empty);
        });
    }

    [Test]
    public void AnotherDeclaredPrimaryKey_StillReplacesTheOldOne()
    {
        Write("", "");
        Deploy();

        Write("", "", """{ "Name": "pk_other", "PrimaryKey": true, "Unique": true, "IndexColumns": "id, note" }""");
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT conname::TEXT FROM pg_constraint WHERE conrelid = 'public.kp'::regclass AND contype = 'p'"), Is.EqualTo("pk_other"));
            Assert.That(Warnings(deploy).Where(w => w.Contains("Kept")), Is.Empty);
        });
    }

    [Test]
    public void ARebuildOfATableWhosePrimaryKeyIsLeftOut_IsRefused()
    {
        Write("", "");
        Deploy();

        Write(""" "RebuildPolicy": { "Mode": "ALWAYS" }, """, "", "", "bigint");
        var deploy = Deploy(expectSuccess: false);

        Assert.That(deploy.Failure, Is.Not.Null, "the copy would have no primary key");
        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure!.Error, Does.Contain("Table rebuild refused").And.Contain("pk_kp"), deploy.Failure.Error);
            Assert.That(Count("SELECT COUNT(*) FROM pg_index WHERE indrelid = 'public.kp'::regclass AND indisprimary"), Is.EqualTo(1));
        });
    }
}
