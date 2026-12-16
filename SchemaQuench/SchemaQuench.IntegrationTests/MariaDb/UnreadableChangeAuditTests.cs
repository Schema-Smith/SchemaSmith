// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableChangeAuditTests : UnreadableChangeAuditSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "UnreadableChangeAuditProduct";
    protected override string BreakTheAudit => "ALTER TABLE SchemaSmith_ChangeAudit CHANGE COLUMN Mode Mode_unreadable VARCHAR(16) NULL";
    protected override string MendTheAudit => "ALTER TABLE SchemaSmith_ChangeAudit CHANGE COLUMN Mode_unreadable Mode VARCHAR(16) NULL";
}
