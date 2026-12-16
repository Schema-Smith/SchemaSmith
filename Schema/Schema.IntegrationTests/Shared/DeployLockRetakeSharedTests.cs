// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB count a named lock taken twice by one session, and free it only when it is released as often. A deploy
/// that took its lock back on a session that still held it released it once at the end, and the lock stayed on the pooled
/// session, keeping out the next deploy of that product.
/// </summary>
[NonParallelizable]
public abstract class DeployLockRetakeSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    [Test]
    public void ALockTakenBackOnTheSessionThatHoldsIt_IsFreeAfterOneRelease()
    {
        var key = DeployLock.Key("RetakeProduct", "Main", Guid.NewGuid().ToString("N"));
        using var deploy = new MySqlConnection(MainConnectionString);
        deploy.Open();
        using var command = deploy.CreateCommand();

        Assert.That(DeployLock.TryAcquire(command, Platform, key), Is.True, "the deploy takes its lock");
        Assert.That(DeployLock.TryAcquire(command, Platform, key), Is.True, "taking it back on the session that holds it succeeds");
        DeployLock.Release(command, Platform, key);

        using var next = new MySqlConnection(MainConnectionString);
        next.Open();
        using var nextCommand = next.CreateCommand();
        var free = DeployLock.TryAcquire(nextCommand, Platform, key);
        if (free) DeployLock.Release(nextCommand, Platform, key);
        Assert.That(free, Is.True, $"after the deploy's one release the lock is still held: {DeployLock.HolderSession(nextCommand, Platform, key)}");
    }
}
