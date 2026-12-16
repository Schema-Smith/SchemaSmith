// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableScriptStampTests : UnreadableScriptStampSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "UnreadableScriptStampProduct";
    protected override string ProcedureScript => "DROP PROCEDURE IF EXISTS `p_stamp`;\nDELIMITER //\nCREATE PROCEDURE `p_stamp`() SELECT 1 //\nDELIMITER ;\n";
    protected override string DropProcedure => "DROP PROCEDURE IF EXISTS `p_stamp`";
    protected override string BreakTheStamp => "ALTER TABLE SchemaSmith_ScriptStamp CHANGE COLUMN TextHash TextHash_unreadable VARCHAR(64) NOT NULL";
    protected override string MendTheStamp => "ALTER TABLE SchemaSmith_ScriptStamp CHANGE COLUMN TextHash_unreadable TextHash VARCHAR(64) NOT NULL";
    protected override string ProcedureAuditName => "p_stamp";
    protected override string ProcedureCount => $"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = 'p_stamp'";
}
