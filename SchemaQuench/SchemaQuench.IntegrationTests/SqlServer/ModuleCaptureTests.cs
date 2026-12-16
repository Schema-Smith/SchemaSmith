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
    protected override string Grantee => "cap_user";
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
    protected override string BreakTheAuditRead => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ChangeAudit.Id', N'Id_unreadable', N'COLUMN'";
    protected override string MendTheAuditRead => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ChangeAudit.Id_unreadable', N'Id', N'COLUMN'";

    private const string Cert = "cap_sign_cert";
    private string SignatureCount => $"SELECT COUNT(*) FROM sys.crypt_properties WHERE class = 1 AND major_id = OBJECT_ID('[dbo].[{Procedure}]')";

    // A certificate whose private key the database master key protects, which the deploy can sign with again.
    private void SignTheProcedure()
    {
        Exec("IF NOT EXISTS (SELECT 1 FROM sys.symmetric_keys WHERE name = '##MS_DatabaseMasterKey##') CREATE MASTER KEY ENCRYPTION BY PASSWORD = 'Cap-master-key-1!'");
        Exec($"IF NOT EXISTS (SELECT 1 FROM sys.certificates WHERE name = '{Cert}') CREATE CERTIFICATE {Cert} WITH SUBJECT = 'SchemaSmith capture test'");
        Exec($"ADD SIGNATURE TO OBJECT::[dbo].[{Procedure}] BY CERTIFICATE {Cert}");
        Assert.That(Count(SignatureCount), Is.EqualTo(1), "setup: the procedure is signed");
    }

    [TearDown]
    public void DropTheCertificate()
    {
        Exec(DropProcedure);
        Exec($"IF EXISTS (SELECT 1 FROM sys.certificates WHERE name = '{Cert}') DROP CERTIFICATE {Cert}");
    }

    private static int ReportedFailures(DriftRun run) => run.Log.Count(l => l != null && l.StartsWith("ERROR") && l.Contains("Unable to quench '") && l.Contains(Procedure + ".sql"));

    // A dropping script takes the module's signature and its grant; both are put back.
    [Test]
    public void ADroppingScript_KeepsTheModulesSignatureAndGrant()
    {
        SignTheProcedure();
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(111));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
            Assert.That(Definition(), Does.Contain("111"), "the script ran");
            Assert.That(Count(SignatureCount), Is.EqualTo(1), "the signature its DROP took is put back");
            Assert.That(GrantCount(), Is.EqualTo(1), "and the grant");
        });
    }

    // A grants put-back that fails does not leave the module unsigned as well: the signature, read before the script, is put
    // back regardless, and the one failure names the grants that were lost.
    [Test]
    public void AFailedGrantsPutBack_StillSignsTheModuleAgain()
    {
        SignTheProcedure();
        Break(BreakReapplyPermissions);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(222));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(Count(SignatureCount), Is.EqualTo(1), "the module is signed again: " + run.Describe());
            Assert.That(ReportedFailures(run), Is.EqualTo(1), "the script is reported failed once: " + run.Describe());
            Assert.That(run.SummaryJson, Does.Contain("Put them back by hand").And.Contain("GRANT EXECUTE"), "the lost grant is listed: " + run.SummaryJson);
            Assert.That(run.SummaryJson, Does.Not.Contain("could not be signed again"), "only the grants failed");
        });
    }

    // When both fail, the one failure says both and lists both.
    [Test]
    public void AFailedGrantsAndSignaturesPutBack_NamesBoth()
    {
        SignTheProcedure();
        Break(BreakReapplyPermissions);
        Break(["ALTER PROCEDURE SchemaSmith.ReapplySignatures @Script NVARCHAR(MAX), @ObjectType NVARCHAR(64), @ObjectName NVARCHAR(512), @WhatIf BIT = 0 AS RAISERROR(N'resign broken on purpose', 16, 1)"]);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(333));

        var run = RunDrift("", NoKindle);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(ReportedFailures(run), Is.EqualTo(1), "reported once: " + run.Describe());
            Assert.That(run.SummaryJson, Does.Contain("could not be put back").And.Contain("GRANT EXECUTE"), run.SummaryJson);
            Assert.That(run.SummaryJson, Does.Contain("could not be signed again").And.Contain($"BY CERTIFICATE [{Cert}]"), run.SummaryJson);
        });
    }

    // A dropping script needs both reads; when both fail, the refusal gives both reasons, not just the last.
    [Test]
    public void BothReadsThatFail_AreBothNamedInTheRefusal()
    {
        Break(BreakCapturePermissions);
        Break([CaptureSignaturesRaises]);
        WriteFile("Procedures", $"{Procedure}.sql", DroppingScript(505));

        var run = RunDrift("", NoKindle);

        var reported = run.Log.FirstOrDefault(l => l != null && l.StartsWith("ERROR") && l.Contains("Unable to quench '") && l.Contains(Procedure + ".sql")) ?? "";
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(reported, Does.Contain("Could not read the grants on").And.Contain("Could not read the signatures on"), run.Describe());
            Assert.That(reported.Split("Grant the deploy login EXECUTE on SchemaSmith's routines").Length - 1, Is.EqualTo(1), "the remedy they share, once: " + reported);
            Assert.That(reported, Does.Not.Contain("in place"), "an in-place change does not avoid the signatures read, so it is not offered: " + reported);
            Assert.That(Definition(), Does.Contain("101"), "the script did not run");
        });
    }

    private const string CaptureSignaturesRaises =
        "ALTER PROCEDURE SchemaSmith.CaptureSignatures @Schema NVARCHAR(128), @Name NVARCHAR(128), @Script NVARCHAR(MAX) OUTPUT, @Unsignable NVARCHAR(MAX) OUTPUT AS RAISERROR(N'capture broken on purpose', 16, 1)";

    // ALTER strips a module's signatures, so they are read before any module script, dropping or not.
    [Test]
    public void ASignatureReadThatFails_RefusesTheScript_AndChangesNothing()
    {
        Break([CaptureSignaturesRaises]);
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
