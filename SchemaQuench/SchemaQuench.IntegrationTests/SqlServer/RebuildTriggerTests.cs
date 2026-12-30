// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RebuildTriggerTests : RebuildTriggerSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "RebuildTriggerProduct";
    protected override string SchemaJson => "\"Schema\": \"dbo\", ";
    protected override string DropTable => $"IF OBJECT_ID('dbo.{Table}') IS NOT NULL DROP TABLE dbo.{Table}; IF OBJECT_ID('dbo.{Table}_other') IS NOT NULL DROP TABLE dbo.{Table}_other";
    protected override string BatchEnd => "\nGO\n";
    protected override string CreateByHand =>
        $"CREATE TRIGGER [dbo].[{Trigger}] ON [dbo].[{Table}] AFTER INSERT AS UPDATE t SET amount = 0 FROM dbo.{Table} t JOIN inserted i ON i.id = t.id WHERE t.amount < 0";
    protected override string TriggerScript => $"IF OBJECT_ID('dbo.{Trigger}', 'TR') IS NOT NULL DROP TRIGGER dbo.{Trigger}\nGO\n{CreateByHand}\nGO\n";
    protected override string CountTriggers => $"SELECT COUNT(*) FROM sys.triggers WHERE [name] = '{Trigger}' AND parent_id = OBJECT_ID('dbo.{Table}')";
    protected override void ForgetTheRunOnceScripts() => Exec($"DELETE SchemaSmith.CompletedMigrationScripts WHERE ProductName = '{ProductName}'");
}
