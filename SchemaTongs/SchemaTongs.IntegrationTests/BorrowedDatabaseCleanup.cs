// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.IntegrationTests.Shared;

[assembly: ServerPresence]

// The root namespace of every test in this assembly, so this SetUpFixture wraps all of them.
namespace SchemaTongs.IntegrationTests;

/// <summary>
/// This suite runs on the Schema suite's per-engine FixtureSetup databases, which are created lazily on first use, and
/// only the Schema suite's own teardown drops them. A process-exit handler is registered too, but the test host can be
/// stopped before it finishes, so the databases are dropped here, once every test in this assembly has run. The suite's
/// deploys also get a checkpoint folder of their own for the run (<see cref="SuiteCheckpointFolder"/>).
/// </summary>
[SetUpFixture]
public class BorrowedDatabaseCleanup
{
    [OneTimeSetUp]
    public void GiveTheRunItsOwnCheckpointFolder() => SuiteCheckpointFolder.Begin("SchemaTongs");

    [OneTimeTearDown]
    public void DropBorrowedDatabases()
    {
        SuiteCheckpointFolder.End();
        Schema.IntegrationTests.SqlServer.FixtureSetup.CleanupIfInitialized();
        Schema.IntegrationTests.PostgreSQL.FixtureSetup.CleanupIfInitialized();
        Schema.IntegrationTests.MySQL.FixtureSetup.CleanupIfInitialized();
        Schema.IntegrationTests.MariaDb.FixtureSetup.CleanupIfInitialized();
    }
}
