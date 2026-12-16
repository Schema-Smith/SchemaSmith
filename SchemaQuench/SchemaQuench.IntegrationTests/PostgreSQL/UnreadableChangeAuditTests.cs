// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class UnreadableChangeAuditTests : UnreadableChangeAuditSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => Schema.IntegrationTests.PostgreSQL.FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "UnreadableChangeAuditProduct";
    protected override string BreakTheAudit => "ALTER TABLE \"SchemaSmith\".\"ChangeAudit\" RENAME COLUMN \"Id\" TO \"Id_unreadable\"";
    protected override string MendTheAudit => "ALTER TABLE \"SchemaSmith\".\"ChangeAudit\" RENAME COLUMN \"Id_unreadable\" TO \"Id\"";
}
