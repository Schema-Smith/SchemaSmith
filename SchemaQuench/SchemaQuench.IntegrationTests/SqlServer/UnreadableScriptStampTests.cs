// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableScriptStampTests : UnreadableScriptStampSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "UnreadableScriptStampProduct";
    protected override string ProcedureScript => "CREATE OR ALTER PROCEDURE [dbo].[p_stamp] AS SELECT 1 AS x";
    protected override string DropProcedure => "DROP PROCEDURE IF EXISTS [dbo].[p_stamp]";
    protected override string BreakTheStamp => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ScriptStamp.TextHash', N'TextHash_unreadable', N'COLUMN'";
    protected override string MendTheStamp => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ScriptStamp.TextHash_unreadable', N'TextHash', N'COLUMN'";
    protected override string ProcedureAuditName => "p_stamp";
    protected override string ProcedureCount => "SELECT COUNT(*) FROM sys.procedures WHERE object_id = OBJECT_ID(N'[dbo].[p_stamp]')";
}
