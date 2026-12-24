// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A tier-1 drift check (SQL Server and PostgreSQL, kindling on) kindles inside a transaction it rolls back, so what it can
/// wait on is SchemaSmith's own objects held by another session: a deploy or another check. With no Target:LockTimeoutSeconds
/// it defaults to 10 s a wait, so a held helper fails the target instead of hanging the check. A user's row lock never
/// reaches it: the check reads, it does not change, the user's tables.
/// </summary>
[NonParallelizable]
public abstract class DriftLockDefaultSharedTests : ObjectScriptDeployFixture
{
    protected abstract string HoldTheKindleStamp { get; }

    [Test]
    public void ATier1Check_BlockedOnSchemaSmithsOwnObjects_FailsTheTargetAtTheTenSecondDefault()
    {
        WritePackage("");
        Deploy();

        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(ConnectionString.RetargetDatabase(MainConnectionString, MainDb, Platform));
        holder.Open();
        var transaction = holder.BeginTransaction();
        using (var hold = holder.CreateCommand())
        {
            hold.Transaction = transaction;
            hold.CommandText = HoldTheKindleStamp;
            hold.ExecuteNonQuery();
        }

        var clock = Stopwatch.StartNew();
        var check = StartHoldingTheDeployLock(() => RunDrift(settings: new Dictionary<string, string> { ["Target:ContentionRetryAttempts"] = "1" }));
        var finishedInTime = check.Wait(TimeSpan.FromSeconds(90));
        clock.Stop();
        transaction.Rollback();
        var run = check.Result;

        Assert.Multiple(() =>
        {
            Assert.That(finishedInTime, Is.True, $"the check was still waiting after {clock.Elapsed.TotalSeconds:F0} s: no lock timeout applied");
            Assert.That(run.DriftTier, Is.EqualTo(1), run.Describe());
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(string.Join("\n", run.Log), Does.Contain("Target:LockTimeoutSeconds"), run.Describe());
            // Worded for a drift check: it changes nothing of the user's and has nothing to resume, and it runs no After
            // Product scripts, so it skipped none.
            Assert.That(string.Join("\n", run.Log), Does.Contain("re-run the drift check").And.Not.Contain("--ResumeQuench"));
            Assert.That(run.Log, Has.None.Contains("Skipped the After Product scripts"));
            Assert.That(clock.Elapsed.TotalSeconds, Is.InRange(8, 45), "one attempt at the 10 s default");
        });
    }
}
