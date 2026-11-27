// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class ModuleCaptureTests : ModuleCaptureSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    protected override string DroppingScript(int value) =>
        $"IF OBJECT_ID(N'[dbo].[{Procedure}]') IS NOT NULL DROP PROCEDURE [dbo].[{Procedure}]\r\nGO\r\nCREATE PROCEDURE [dbo].[{Procedure}] AS SELECT {value} AS x\r\nGO\r\n";
    protected override string AlteringScript(int value) => $"CREATE OR ALTER PROCEDURE [dbo].[{Procedure}] AS SELECT {value} AS x";
    protected override string TableJson(string table) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "INT", "Nullable": true, "Default": "0" } ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string TableFileName(string table) => $"dbo.{table}.json";
    protected override string DropProcedure => $"DROP PROCEDURE IF EXISTS [dbo].[{Procedure}]";
    protected override string DropTable => $"DROP TABLE IF EXISTS [dbo].[{Table}]";
    protected override void GrantExecute() =>
        Exec($"IF USER_ID('cap_user') IS NULL CREATE USER cap_user WITHOUT LOGIN; GRANT EXECUTE ON [dbo].[{Procedure}] TO cap_user");
    protected override void DropGrantee() => Exec("IF USER_ID('cap_user') IS NOT NULL DROP USER cap_user");
    protected override long GrantCount() =>
        Count($"SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('[dbo].[{Procedure}]') AND grantee_principal_id = USER_ID('cap_user') AND permission_name = 'EXECUTE' AND state = 'G'");
    protected override string Definition() => Scalar($"SELECT OBJECT_DEFINITION(OBJECT_ID('[dbo].[{Procedure}]'))")?.ToString() ?? "";
    protected override IEnumerable<string> BreakCapturePermissions =>
        ["ALTER PROCEDURE SchemaSmith.CapturePermissions @Schema NVARCHAR(128), @Name NVARCHAR(128), @Script NVARCHAR(MAX) OUTPUT AS RAISERROR(N'capture broken on purpose', 16, 1)"];
    protected override IEnumerable<string> BreakReapplyPermissions =>
        ["ALTER PROCEDURE SchemaSmith.ReapplyPermissions @Script NVARCHAR(MAX), @ObjectType NVARCHAR(64), @ObjectName NVARCHAR(512), @WhatIf BIT = 0 AS RAISERROR(N'reapply broken on purpose', 16, 1)"];
    protected override IEnumerable<string> BreakExpressionMapRecord =>
        ["ALTER PROCEDURE SchemaSmith.ExpressionMapRecord @WhatIf BIT = 0 AS RAISERROR(N'expression map broken on purpose', 16, 1)"];

    // ALTER strips a module's signatures, so they are read before any module script, dropping or not.
    [Test]
    public void ASignatureReadThatFails_RefusesTheScript_AndChangesNothing()
    {
        Break(["ALTER PROCEDURE SchemaSmith.CaptureSignatures @Schema NVARCHAR(128), @Name NVARCHAR(128), @Script NVARCHAR(MAX) OUTPUT, @Unsignable NVARCHAR(MAX) OUTPUT AS RAISERROR(N'capture broken on purpose', 16, 1)"]);
        WriteFile("Procedures", $"{Procedure}.sql", AlteringScript(404));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("Could not read the signatures on").And.Some.Contains("would come back unsigned"), run.Describe());
            Assert.That(run.Log, Has.None.Contains("alters [dbo].[cap_p] in place"), "an in-place change still strips signatures, so it is not offered as the way round");
            Assert.That(Definition(), Does.Contain("101"), "the script did not run");
        });
    }
}
