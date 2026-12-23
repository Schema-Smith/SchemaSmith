// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// --WhatIf and --Drift by a login holding exactly the rights "Least rights for previews" lists (schemaquench.md):
/// db_datareader, VIEW DEFINITION, EXECUTE and CREATE TABLE on the database, and ALTER on the declared table's schema. Each
/// run plans every pending change, a replaced unique index and primary key among them, with nothing in its log refused.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class LeastRightsPreviewTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "LeastRightsPreviewProduct";

    private const string Login = "ss_least_preview";
    private readonly string _password = "Lr!" + Guid.NewGuid().ToString("N")[..20];

    private void WriteTable(bool changed) => WriteFile("Tables", "dbo.lr_t.json", $$"""
        { "Schema": "[dbo]", "Name": "[lr_t]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[other_id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[note]", "DataType": "VARCHAR({{(changed ? 50 : 20)}})", "Nullable": true } ],
          "Indexes": [ { "Name": "[pk_lr_t]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "{{(changed ? "[other_id]" : "[id]")}}" },
                       { "Name": "[ix_lr_t]", "IndexColumns": "{{(changed ? "[id],[other_id]" : "[id]")}}" },
                       { "Name": "[ux_lr_t]", "Unique": true, "IndexColumns": "{{(changed ? "[other_id],[id]" : "[other_id]")}}" } ] }
        """);

    [SetUp]
    public void ALoginWithTheDocumentedPreviewRights()
    {
        DropThem();
        WritePackage("");
        WriteTable(changed: false);
        Deploy();
        Exec($"""
            CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF;
            CREATE USER [{Login}] FOR LOGIN [{Login}];
            ALTER ROLE db_datareader ADD MEMBER [{Login}];
            GRANT VIEW DEFINITION, EXECUTE, CREATE TABLE TO [{Login}];
            GRANT ALTER ON SCHEMA::dbo TO [{Login}];
            """);
        WriteTable(changed: true);
    }

    [TearDown]
    public void DropThem()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Exec("DROP TABLE IF EXISTS [dbo].[lr_t]");
        // A login with a session cannot be dropped, and a cleared pool closes its sessions a moment later.
        Exec($"""
            DECLARE @waits INT = 0;
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = N'{Login}') AND @waits < 100
            BEGIN
                WAITFOR DELAY '00:00:00.100';
                SET @waits += 1;
            END
            """);
        Exec($"IF USER_ID('{Login}') IS NOT NULL DROP USER [{Login}]");
        Exec($"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
    }

    private IReadOnlyDictionary<string, string> AsTheLogin => new Dictionary<string, string>
    {
        ["Target:User"] = Login, ["Target:Password"] = _password, ["KindleTheForge"] = "false",
    };

    private static IEnumerable<string> Trouble(IEnumerable<string> log) => log.Where(l => l != null
        && (l.StartsWith("ERROR", StringComparison.Ordinal) || l.StartsWith(ErrorLogMark, StringComparison.Ordinal) || l.Contains("denied", StringComparison.OrdinalIgnoreCase)));

    [TestCase("--Drift", 5)]
    [TestCase("--WhatIf", 0)]
    public void APreview_ByTheDocumentedLogin_PlansEveryPendingChange(string mode, int exitCode)
    {
        var run = RunDrift(mode, AsTheLogin);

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
