// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// The one deploy-lock test that depends on which session id SQL Server hands out next: a login from another test process
/// can take the id it has just freed. So the fixture runs after the engine's other processes.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[Category("ServerGlobal")]
[TestFixture]
[NonParallelizable]
public class ReopenedWorkingSessionTests : ConcurrentDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ReopenedSessionProduct";

    [Test]
    public void AWorkingSessionReopened_IsStillTheDeploysOwn_WhenTheMainSessionTakesTheLockBack() => AssertAReopenedWorkingSessionIsStillTheDeploysOwn();
}
