// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// A run takes the kindle lock only when it has helpers to install. It used to take it before reading the stamp, so any
/// run (a preview included) waited out another run's kindle and failed when that took longer than the wait, although its
/// own helpers were current. A kindle in progress marks the stamp first, so a run that reads it without the lock never
/// takes half-replaced helpers for current ones.
/// </summary>
public abstract class KindleLockSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        return connection;
    }

    private string SessionId(IDbCommand command)
    {
        command.CommandText = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => "SELECT @@SPID",
            Platform.PostgreSQL => "SELECT pg_backend_pid()",
            _ => "SELECT CONNECTION_ID()",
        };
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private string Stamp(IDbCommand command) => ForgeKindler.ReadStamp(command, Platform);

    [Test]
    public void ARunWhoseHelpersAreCurrent_DoesNotWaitForAnotherRunsKindle()
    {
        using var run = Open();
        using var command = run.CreateCommand();
        ForgeKindler.KindleTheForge(command, Platform);
        using var other = Open();
        using var holder = other.CreateCommand();
        ForgeKindler.AcquireKindleLock(holder, Platform);
        try
        {
            var clock = Stopwatch.StartNew();
            ForgeKindler.KindleTheForge(command, Platform);
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "current helpers: no wait for the other run's lock");
        }
        finally
        {
            ForgeKindler.ReleaseKindleLock(holder, Platform);
        }
    }

    // Another run part-way through a kindle: it holds the lock and has marked the stamp. A run that reads the stamp must take
    // the locked path, wait for that kindle, and kindle again, never go ahead on helpers being replaced.
    [Test]
    public void AKindleInProgress_SendsTheNextRunToWaitForTheLock_ThenKindleAgain()
    {
        using var run = Open();
        using var command = run.CreateCommand();
        ForgeKindler.KindleTheForge(command, Platform);
        var current = Stamp(command);
        using var other = Open();
        using var holder = other.CreateCommand();
        ForgeKindler.AcquireKindleLock(holder, Platform);
        ForgeKindler.WriteStamp(holder, Platform, ForgeKindler.KindleInProgressStamp);
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            ForgeKindler.ReleaseKindleLock(holder, Platform);
        });

        var clock = Stopwatch.StartNew();
        ForgeKindler.KindleTheForge(command, Platform);
        clock.Stop();
        release.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(clock.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(2.5)), "it waited for the lock: the in-progress stamp did not read as current");
            Assert.That(Stamp(command), Is.EqualTo(current), "and then kindled again, leaving this build's stamp");
        });
    }

    // Seen from another session, a kindle's stamp reads "in progress" while it replaces helpers and this build's version
    // once it has finished, so a kindle that stops partway leaves a stamp no run takes for current.
    [Test]
    public void WhileAKindleRuns_ItsStampReadsInProgress_ThenThisBuildsVersion()
    {
        if (Platform == Platform.PostgreSQL)
            Assert.Ignore("PostgreSQL kindles in one transaction, so no other session ever sees helpers part-replaced.");
        using var run = Open();
        using var command = run.CreateCommand();
        ForgeKindler.KindleTheForge(command, Platform);
        var current = Stamp(command);
        using var watcher = Open();
        using var watch = watcher.CreateCommand();
        var seen = new System.Collections.Generic.HashSet<string>();

        var kindle = Task.Run(() => ForgeKindler.KindleTheForge(command, Platform, forceReKindle: true));
        while (!kindle.IsCompleted)
        {
            seen.Add(Stamp(watch) ?? "(none)");
            System.Threading.Thread.Sleep(20);
        }
        kindle.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(seen, Does.Contain(ForgeKindler.KindleInProgressStamp), "the stamp was marked while helpers were replaced");
            Assert.That(Stamp(watch), Is.EqualTo(current), "and holds this build's version once the kindle has finished");
        });
    }

    // Target:LockTimeoutSeconds bounds the wait for another run's kindle, on every engine. Shorter than the other run's
    // kindle: the run stops and is told another run is kindling, and which session, where the account can see it.
    [Test]
    public void ALockTimeoutShorterThanAnotherRunsKindle_StopsTheRun_NamingTheSessionKindling()
    {
        using var run = Open();
        using var command = run.CreateCommand();
        using var other = Open();
        using var holder = other.CreateCommand();
        var holderSession = SessionId(holder);
        ForgeKindler.AcquireKindleLock(holder, Platform);
        try
        {
            var clock = Stopwatch.StartNew();
            var refused = Assert.Throws<TimeoutException>(() => ForgeKindler.KindleTheForge(command, Platform, forceReKindle: true, lockWaitSeconds: 2));
            Assert.Multiple(() =>
            {
                Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the wait followed the setting");
                Assert.That(refused!.Message, Does.Contain("Waited 2 s for the SchemaSmith kindle lock")
                    .And.Contains("another SchemaSmith run is installing its helpers there")
                    .And.Contains($" {holderSession},").And.Contains("raise Target:LockTimeoutSeconds"));
            });
        }
        finally
        {
            ForgeKindler.ReleaseKindleLock(holder, Platform);
        }
    }

    // A drift check kindles inside its transaction. On PostgreSQL the lock timeout aborts that transaction, and putting
    // lock_timeout back afterwards then failed with "current transaction is aborted" (25P02), which took the place of the
    // message that says the run waited for another run's kindle.
    [Test]
    public void InsideATransaction_ALockTimeout_IsStillReportedAsTheWaitForAnotherRunsKindle()
    {
        if (Platform != Platform.PostgreSQL)
            Assert.Ignore("Only PostgreSQL's lock timeout aborts the transaction it happens in.");
        using var run = Open();
        using var transaction = run.BeginTransaction();
        using var command = run.CreateCommand();
        command.Transaction = transaction;
        using var other = Open();
        using var holder = other.CreateCommand();
        ForgeKindler.AcquireKindleLock(holder, Platform);
        try
        {
            var refused = Assert.Throws<TimeoutException>(() => ForgeKindler.AcquireKindleLock(command, Platform, 2));
            Assert.That(refused!.Message, Does.Contain("Waited 2 s for the SchemaSmith kindle lock"));
        }
        finally
        {
            ForgeKindler.ReleaseKindleLock(holder, Platform);
        }
    }

    // Longer than the other run's kindle: the run waits for it and goes on.
    [Test]
    public void ALockTimeoutLongerThanAnotherRunsKindle_WaitsForIt_AndKindles()
    {
        using var run = Open();
        using var command = run.CreateCommand();
        using var other = Open();
        using var holder = other.CreateCommand();
        ForgeKindler.AcquireKindleLock(holder, Platform);
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            ForgeKindler.ReleaseKindleLock(holder, Platform);
        });

        var clock = Stopwatch.StartNew();
        ForgeKindler.KindleTheForge(command, Platform, forceReKindle: true, lockWaitSeconds: 30);
        clock.Stop();
        release.Wait();

        Assert.That(clock.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(2.5)), "it waited for the other run's kindle, then kindled");
    }
}
