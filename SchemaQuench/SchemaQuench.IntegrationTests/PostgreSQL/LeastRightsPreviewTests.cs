// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// --WhatIf and --Drift by a role holding exactly the rights "Least rights for previews" lists (schemaquench.md): CONNECT
/// and TEMPORARY on the database, USAGE and SELECT on the schemas, EXECUTE on SchemaSmith's routines, INSERT on ChangeAudit,
/// and INSERT, UPDATE and DELETE on ExpressionMap. Each run plans every pending change, a replaced unique index and primary
/// key among them, with nothing in its log refused.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class LeastRightsPreviewTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "LeastRightsPreviewProduct";

    private const string Role = "ss_least_preview";
    // A fresh password for each test: a pooled connection of a dropped role comes back to the next test without its rights.
    private string _password = "";

    private void WriteTable(bool changed) => WriteFile("Tables", "public.lr_t.json", $$"""
        { "Schema": "public", "Name": "lr_t",
          "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "other_id", "DataType": "integer", "Nullable": false },
                       { "Name": "note", "DataType": "varchar({{(changed ? 50 : 20)}})", "Nullable": true } ],
          "Indexes": [ { "Name": "pk_lr_t", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{(changed ? "other_id" : "id")}}" },
                       { "Name": "ix_lr_t", "IndexColumns": "{{(changed ? "id, other_id" : "id")}}" },
                       { "Name": "ux_lr_t", "Unique": true, "IndexColumns": "{{(changed ? "other_id, id" : "other_id")}}" } ] }
        """);

    [SetUp]
    public void ARoleWithTheDocumentedPreviewRights()
    {
        DropThem();
        _password = "Lr" + Guid.NewGuid().ToString("N")[..20];
        WritePackage("");
        WriteTable(changed: false);
        Deploy();
        Exec($"""
            CREATE ROLE {Role} LOGIN PASSWORD '{_password}';
            GRANT CONNECT, TEMPORARY ON DATABASE "{MainDb}" TO {Role};
            GRANT USAGE ON SCHEMA public, "SchemaSmith" TO {Role};
            GRANT SELECT ON ALL TABLES IN SCHEMA public, "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL ROUTINES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT INSERT ON "SchemaSmith"."ChangeAudit" TO {Role};
            GRANT INSERT, UPDATE, DELETE ON "SchemaSmith"."ExpressionMap" TO {Role};
            """);
        WriteTable(changed: true);
    }

    [TearDown]
    public void DropThem()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS public.lr_t");
        Exec($"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Role}') THEN EXECUTE 'DROP OWNED BY {Role}'; EXECUTE 'DROP ROLE {Role}'; END IF; END $$");
        Exec($"DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" = '{ProductName}'");
    }

    private IReadOnlyDictionary<string, string> AsTheRole => new Dictionary<string, string>
    {
        ["Target:User"] = Role, ["Target:Password"] = _password, ["KindleTheForge"] = "false",
    };

    private static IEnumerable<string> Trouble(IEnumerable<string> log) => log.Where(l => l != null
        && (l.StartsWith("ERROR", StringComparison.Ordinal) || l.StartsWith(ErrorLogMark, StringComparison.Ordinal) || l.Contains("denied", StringComparison.OrdinalIgnoreCase)));

    [TestCase("--Drift", 5)]
    [TestCase("--WhatIf", 0)]
    public void APreview_ByTheDocumentedRole_PlansEveryPendingChange(string mode, int exitCode)
    {
        var run = RunDrift(mode, AsTheRole);

        var planned = run.Log.Concat(run.Report?.Targets.SelectMany(t => t.Changes).Select(c => c.ObjectName) ?? []).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(exitCode), run.Describe());
            Assert.That(planned, Has.Some.Contains("note"), "the column change: " + run.Describe());
            Assert.That(planned, Has.Some.Contains("pk_lr_t"), "the primary key change: " + run.Describe());
            Assert.That(planned, Has.Some.Contains("ix_lr_t"), "the index change: " + run.Describe());
            Assert.That(planned, Has.Some.Contains("ux_lr_t"), "the unique index change: " + run.Describe());
            Assert.That(Trouble(run.Log), Is.Empty, run.Describe());
        });
    }
}
