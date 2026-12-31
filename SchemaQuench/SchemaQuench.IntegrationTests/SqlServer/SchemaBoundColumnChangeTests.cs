// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A column change under a schema-bound view, with DropSchemaBoundDependents on. The view was dropped whether or not the
/// package declared it, and one it did not declare was gone at exit 0 (#542); one it did declare came back without its
/// grants. An undeclared view now stops the deploy by name before anything is dropped, and a declared one keeps its grants.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class SchemaBoundColumnChangeTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "SchemaBoundColumnChange";

    private const string ViewScript =
        "SET ANSI_NULLS ON\r\nSET QUOTED_IDENTIFIER ON\r\nGO\r\n\r\n" +
        "CREATE OR ALTER VIEW [dbo].[vw_sbc_actors] WITH SCHEMABINDING AS SELECT id, actor FROM dbo.sbc_audit\r\nGO\r\n";

    private static readonly string[] Drops =
    [
        "DROP VIEW IF EXISTS [dbo].[vw_sbc_actors]", "DROP FUNCTION IF EXISTS [dbo].[fn_sbc]", "DROP VIEW IF EXISTS [dbo].[vw_sbc.actors]",
        "IF SCHEMA_ID('sbc.app') IS NOT NULL EXEC('DROP VIEW IF EXISTS [sbc.app].[vw_sbc]; DROP SCHEMA [sbc.app]')", "DROP TABLE IF EXISTS [dbo].[sbc_audit]",
        "DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'SchemaBoundColumnChange'"
    ];

    [SetUp]
    public void SetUp()
    {
        foreach (var drop in Drops) Exec(drop);
    }

    [OneTimeTearDown]
    public void DropObjects()
    {
        foreach (var drop in Drops) Exec(drop);
    }

    private static string TableJson(int actorLength) => $$"""
            { "Name": "[sbc_audit]", "Schema": "[dbo]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[actor]", "DataType": "VARCHAR({{actorLength}})", "Nullable": false } ],
              "Indexes": [ { "Name": "[PK_sbc_audit]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """;

    private void WritePackage(int actorLength, bool withView)
    {
        WritePackage("""{ "FolderPath": "SchemaBound Views", "QuenchSlot": "AfterTablesObjects", "ObjectType": "SchemaBoundViews" }""", "SchemaBound Views");
        WriteFile("Tables", "sbc_audit.json", TableJson(actorLength));
        if (withView) WriteFile("SchemaBound Views", "vw_sbc_actors.sql", ViewScript);
    }

    // The view was dropped for the column change and not put back in that deploy: the row naming it was split at its first dot.
    [TestCase("dbo", "vw_sbc.actors")]
    [TestCase("sbc.app", "vw_sbc")]
    public void AColumnChange_UnderASchemaBoundViewWithADotInItsName_PutsTheViewBack(string schema, string view)
    {
        Exec($"IF SCHEMA_ID('{schema}') IS NULL EXEC('CREATE SCHEMA [{schema}]')");
        var script = ViewScript.Replace("[dbo].[vw_sbc_actors]", $"[{schema}].[{view}]");
        WritePackage(50, withView: false);
        WriteFile("SchemaBound Views", "dotted.sql", script);
        Deploy();

        WritePackage(100, withView: false);
        WriteFile("SchemaBound Views", "dotted.sql", script);
        var result = Deploy(dropSchemaBoundDependents: true);

        Assert.Multiple(() =>
        {
            Assert.That(ActorLength(), Is.EqualTo(100), "the column change lands");
            Assert.That(Count($"SELECT COUNT(*) FROM sys.views WHERE object_id = OBJECT_ID('[{schema}].[{view}]')"), Is.EqualTo(1), "the view is back; audit: " + result.DescribeAudit());
        });
    }

    private long ActorLength() => Count("SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID('dbo.sbc_audit') AND name = 'actor'");

    private long ViewCount() => Count("SELECT COUNT(*) FROM sys.views WHERE object_id = OBJECT_ID('dbo.vw_sbc_actors')");

    [Test]
    public void AColumnChange_UnderASchemaBoundViewThePackageDoesNotDeclare_StopsByName_AndTheViewSurvives()
    {
        WritePackage(50, withView: false);
        Deploy();
        Exec("CREATE VIEW [dbo].[vw_sbc_actors] WITH SCHEMABINDING AS SELECT id, actor FROM dbo.sbc_audit");

        WritePackage(100, withView: false);
        var result = Deploy(expectSuccess: false, dropSchemaBoundDependents: true);

        Assert.Multiple(() =>
        {
            Assert.That(ViewCount(), Is.EqualTo(1), "nothing in the run could re-create the view, so it must not be dropped");
            Assert.That(result.Log.Any(l => l != null && l.Contains("dbo.vw_sbc_actors") && l.Contains("does not declare")), Is.True,
                "the stop names the view and why; log: " + string.Join("\n", result.Log.Where(l => l != null && l.StartsWith("ERROR"))));
            Assert.That(ActorLength(), Is.EqualTo(50), "and the column is left as it was");
            Assert.That(result.Audit.Any(r => r.Action == "dropped"), Is.False, "nothing is dropped; audit: " + result.DescribeAudit());
        });
    }

    // The preview only warned, and exited 0 where the deploy exits 2.
    [Test]
    public void AChangedFunction_UnderASchemaBoundViewThePackageDoesNotDeclare_FailsThePreviewAsItFailsTheDeploy()
    {
        const string function = "CREATE OR ALTER FUNCTION [dbo].[fn_sbc](@n INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @n + 1 END\r\nGO\r\n";
        void Write(string text)
        {
            WritePackage("""{ "FolderPath": "Functions", "QuenchSlot": "Objects", "ObjectType": "Functions" }""", "Functions");
            WriteFile("Functions", "dbo.fn_sbc.sql", text);
        }
        Write(function);
        Deploy();
        Exec("CREATE VIEW [dbo].[vw_sbc_actors] WITH SCHEMABINDING AS SELECT x = dbo.fn_sbc(1)");
        Write(function.Replace("+ 1", "+ 2"));

        var preview = Deploy(expectSuccess: false, whatIf: true, dropSchemaBoundDependents: true);
        var deploy = Deploy(expectSuccess: false, dropSchemaBoundDependents: true);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure?.Error, Does.Contain("The deploy would refuse").And.Contain("dbo.vw_sbc_actors"));
            Assert.That(deploy.Failure?.Error, Does.Contain("dbo.vw_sbc_actors"));
        });
    }

    // The grant is known to the deploy that dropped the view and to nothing after it.
    [Test]
    public void ADeployThatStopsAfterTheTables_PutsBackTheGrantOfTheViewItCreatedAgain()
    {
        WritePackage(50, withView: true);
        Deploy();
        Exec("IF USER_ID('sbc_reader') IS NULL CREATE USER sbc_reader WITHOUT LOGIN; GRANT SELECT ON [dbo].[vw_sbc_actors] TO sbc_reader");

        WritePackage("""
            { "FolderPath": "SchemaBound Views", "QuenchSlot": "AfterTablesObjects", "ObjectType": "SchemaBoundViews" },
            { "FolderPath": "Stop", "QuenchSlot": "AfterTablesScripts" }
            """, "SchemaBound Views", "Stop");
        WriteFile("Tables", "sbc_audit.json", TableJson(100));
        WriteFile("SchemaBound Views", "vw_sbc_actors.sql", ViewScript);
        WriteFile("Stop", "stop.sql", "THROW 50000, 'stops here', 1;");
        Deploy(expectSuccess: false, dropSchemaBoundDependents: true);

        Assert.Multiple(() =>
        {
            Assert.That(ActorLength(), Is.EqualTo(100), "setup: the column change lands");
            Assert.That(ViewCount(), Is.EqualTo(1), "setup: the view is back");
            Assert.That(Count("SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('dbo.vw_sbc_actors') AND grantee_principal_id = USER_ID('sbc_reader') AND permission_name = 'SELECT'"), Is.EqualTo(1));
        });
    }

    [Test]
    public void AColumnChange_UnderADeclaredSchemaBoundView_PutsTheViewBackWithItsGrant()
    {
        WritePackage(50, withView: true);
        Deploy();
        Exec("IF USER_ID('sbc_reader') IS NULL CREATE USER sbc_reader WITHOUT LOGIN; GRANT SELECT ON [dbo].[vw_sbc_actors] TO sbc_reader");

        WritePackage(100, withView: true);
        var result = Deploy(dropSchemaBoundDependents: true);

        Assert.Multiple(() =>
        {
            Assert.That(ActorLength(), Is.EqualTo(100), "the column change lands");
            Assert.That(ViewCount(), Is.EqualTo(1), "the view is back");
            Assert.That(Count("SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('dbo.vw_sbc_actors') AND grantee_principal_id = USER_ID('sbc_reader') AND permission_name = 'SELECT'"), Is.EqualTo(1),
                "and so is the grant the DROP took off it");
            Assert.That(result.Audit.Select(r => $"{r.ObjectType} {r.Action}"), Is.SupersetOf(new[] { "schemaBoundModule dropped", "view reapplied" }), result.DescribeAudit());
        });
    }
}
