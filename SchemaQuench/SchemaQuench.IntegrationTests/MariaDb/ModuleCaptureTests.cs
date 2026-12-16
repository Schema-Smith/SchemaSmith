// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.MySQL;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class ModuleCaptureTests : ModuleCaptureSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";

    protected override string DroppingScript(int value) => ModuleCaptureMySqlFamily.DroppingScript(Procedure, value);
    // MariaDB replaces a procedure in place; the script names no DROP, so its grants are never read.
    protected override string AlteringScript(int value) => $"DELIMITER //\nCREATE OR REPLACE PROCEDURE `{Procedure}`() SELECT {value} //\nDELIMITER ;\n";
    protected override string TableJson(string table) => DestructiveChangeMySqlFamily.TableJson(table, ["a"]);
    protected override string TableFileName(string table) => $"{table}.json";
    protected override string DropProcedure => $"DROP PROCEDURE IF EXISTS `{MainDb}`.{Procedure}";
    protected override string DropTable => $"DROP TABLE IF EXISTS `{MainDb}`.{Table}";
    protected override string Grantee => "cap_user";
    protected override void GrantExecute() { foreach (var s in ModuleCaptureMySqlFamily.GrantExecute(MainDb, Procedure)) Exec(s); }
    protected override void DropGrantee() => Exec(ModuleCaptureMySqlFamily.DropGrantee);
    protected override long GrantCount() => Count(ModuleCaptureMySqlFamily.GrantCount(MainDb, Procedure));
    protected override string Definition() => Scalar(ModuleCaptureMySqlFamily.Definition(MainDb, Procedure))?.ToString() ?? "";
    protected override IEnumerable<string> BreakCapturePermissions => ModuleCaptureMySqlFamily.BreakCapturePermissions(MainDb);
    protected override IEnumerable<string> BreakReapplyPermissions => ModuleCaptureMySqlFamily.BreakReapplyPermissions(MainDb);
    protected override IEnumerable<string> BreakExpressionMapRecord => ModuleCaptureMySqlFamily.BreakExpressionMapRecord(MainDb);
    protected override string BreakTheAuditRead => ModuleCaptureMySqlFamily.BreakTheAuditRead;
    protected override string MendTheAuditRead => ModuleCaptureMySqlFamily.MendTheAuditRead;
    protected override string CaptureRemedy => ModuleCaptureMySqlFamily.CaptureRemedy(MainDb);
}
