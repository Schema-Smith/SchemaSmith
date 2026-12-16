// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class ModuleCaptureTests : ModuleCaptureSharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";

    protected override string DroppingScript(int value) => ModuleCaptureMySqlFamily.DroppingScript(Procedure, value);
    // MySQL has no form that replaces a procedure's body in place: a procedure script drops it.
    protected override string AlteringScript(int value) => null;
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

/// <summary>What the MySQL and MariaDB module-capture fixtures share.</summary>
internal static class ModuleCaptureMySqlFamily
{
    internal static string DroppingScript(string procedure, int value) =>
        $"DROP PROCEDURE IF EXISTS `{procedure}`;\nDELIMITER //\nCREATE PROCEDURE `{procedure}`() SELECT {value} //\nDELIMITER ;\n";

    internal static IEnumerable<string> GrantExecute(string db, string procedure) =>
    [
        "CREATE USER IF NOT EXISTS 'cap_user'@'%' IDENTIFIED BY 'Cap-user-pw1!'",
        $"GRANT EXECUTE ON PROCEDURE `{db}`.`{procedure}` TO 'cap_user'@'%'"
    ];

    internal const string DropGrantee = "DROP USER IF EXISTS 'cap_user'@'%'";

    internal static string CaptureRemedy(string db) =>
        $"Grant the deploy login EXECUTE on the procedures SchemaSmith_CapturePermissions and SchemaSmith_ReapplyPermissions in {db}.";

    internal static string GrantCount(string db, string procedure) =>
        $"SELECT COUNT(*) FROM mysql.procs_priv WHERE CONVERT(Db USING utf8mb4) COLLATE utf8mb4_general_ci = '{db}' AND User = 'cap_user' AND Routine_name = '{procedure}' AND FIND_IN_SET('Execute', Proc_priv) > 0";

    internal static string Definition(string db, string procedure) =>
        $"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{db}' AND ROUTINE_NAME = '{procedure}'";

    internal static IEnumerable<string> BreakCapturePermissions(string db) =>
    [
        $"DROP PROCEDURE IF EXISTS `{db}`.SchemaSmith_CapturePermissions",
        $"CREATE PROCEDURE `{db}`.SchemaSmith_CapturePermissions(IN p_Db VARCHAR(64), IN p_Name VARCHAR(64), IN p_Kind VARCHAR(16)) SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'capture broken on purpose'"
    ];

    internal static IEnumerable<string> BreakReapplyPermissions(string db) =>
    [
        $"DROP PROCEDURE IF EXISTS `{db}`.SchemaSmith_ReapplyPermissions",
        $"CREATE PROCEDURE `{db}`.SchemaSmith_ReapplyPermissions(IN p_Script TEXT, IN p_ObjectType VARCHAR(64), IN p_ObjectName VARCHAR(512), IN p_WhatIf TINYINT) SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'reapply broken on purpose'"
    ];

    internal const string BreakTheAuditRead = "ALTER TABLE SchemaSmith_ChangeAudit CHANGE COLUMN Mode Mode_unreadable VARCHAR(16) NULL";
    internal const string MendTheAuditRead = "ALTER TABLE SchemaSmith_ChangeAudit CHANGE COLUMN Mode_unreadable Mode VARCHAR(16) NULL";

    internal static IEnumerable<string> BreakExpressionMapRecord(string db) =>
    [
        $"DROP PROCEDURE IF EXISTS `{db}`.SchemaSmith_ExpressionMapRecord",
        $"CREATE PROCEDURE `{db}`.SchemaSmith_ExpressionMapRecord(IN p_DatabaseName VARCHAR(64), IN p_WhatIf TINYINT(1)) SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'expression map broken on purpose'"
    ];
}
