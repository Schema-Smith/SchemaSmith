// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableChangeAuditTests : UnreadableChangeAuditSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "UnreadableChangeAuditProduct";
    // SQL Server's procedures resolve the audit's other columns when they run, so the one renamed is Id, which only the
    // read uses.
    protected override string BreakTheAudit => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ChangeAudit.Id', N'Id_unreadable', N'COLUMN'";
    protected override string MendTheAudit => $"EXEC [{MainDb}].sys.sp_rename N'SchemaSmith.ChangeAudit.Id_unreadable', N'Id', N'COLUMN'";
}
