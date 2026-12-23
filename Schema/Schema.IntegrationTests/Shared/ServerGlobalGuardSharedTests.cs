// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Two test processes on one server overlap exactly as two connections do, since the locks belong to connections: a
/// second guard here stands for the second process. Every test takes the gate or waits for every other process, so the
/// fixture belongs with the ones that set a global.
/// </summary>
[Category("ServerGlobal")]
[NonParallelizable]
public abstract class ServerGlobalGuardSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private ServerGlobalGuard Join(TimeSpan wait) => ServerGlobalGuard.Join(Platform, MainConnectionString, wait);
    private ServerGlobalGuard Exclusive(TimeSpan wait) => ServerGlobalGuard.Exclusive(Platform, MainConnectionString, "a_global", ServerGlobalGuard.OwnPresence(Platform), wait);
    private ServerGlobalGuard Variable(string name, TimeSpan wait) => ServerGlobalGuard.Variable(Platform, MainConnectionString, name, wait);

    [Test]
    public void AGlobalIsNotSet_WhileAnotherTestProcessIsOnTheServer()
    {
        using var other = Join(Long);

        Assert.That(() => Exclusive(Short).Dispose(), Throws.TypeOf<TimeoutException>()
            .With.Message.Contains("a_global").And.Message.Contains(other.ConnectionId.ToString())
            .And.Message.Contains($"TestCategory={ServerGlobalGuard.Category}"));
    }

    [Test]
    public void AGlobalIsSet_OnceTheOtherProcessHasGone()
    {
        var other = Join(Long);
        var leaves = Task.Run(() => { Thread.Sleep(TimeSpan.FromSeconds(2)); other.Dispose(); });

        Assert.That(() => Exclusive(Long).Dispose(), Throws.Nothing);
        Assert.That(leaves.IsCompleted, Is.True, "it was granted while the other process was still there");
        leaves.Wait();
    }

    [Test]
    public void AProcessThatStartsWhileAGlobalIsSet_Waits()
    {
        using (Exclusive(Long))
            Assert.That(() => Join(Short).Dispose(), Throws.TypeOf<TimeoutException>());

        Assert.That(() => Join(Short).Dispose(), Throws.Nothing, "a refused process, or a finished setter, left something held");
    }

    [Test]
    public void TwoSettersOfOneGlobal_DoNotOverlap_AndSettersOfDifferentOnesDo()
    {
        using var first = Variable("a_global", Long);

        Assert.That(() => Variable("a_global", Short).Dispose(), Throws.TypeOf<TimeoutException>().With.Message.Contains(first.ConnectionId.ToString()));
        Assert.That(() => Variable("another_global", Short).Dispose(), Throws.Nothing);
    }

    [Test]
    public void ASetGlobal_KeepsTheNextSetterOut_AndIsRestored()
    {
        var original = Global("connect_timeout");
        using (ServerGlobalGuard.Set(Platform, MainConnectionString, "connect_timeout", original + 1, Long))
        {
            Assert.That(Global("connect_timeout"), Is.EqualTo(original + 1));
            Assert.That(() => ServerGlobalGuard.Set(Platform, MainConnectionString, "connect_timeout", original + 1, Short).Dispose(),
                Throws.TypeOf<TimeoutException>(), "the value is about to be put back, so a second test must not rely on it");
        }

        Assert.That(Global("connect_timeout"), Is.EqualTo(original));
    }

    [Test]
    public void AGlobalAlreadyAtTheWantedValue_MakesNobodyWait()
    {
        var original = Global("connect_timeout");
        using var first = ServerGlobalGuard.Set(Platform, MainConnectionString, "connect_timeout", original, Long);

        Assert.That(() => ServerGlobalGuard.Set(Platform, MainConnectionString, "connect_timeout", original, Short).Dispose(), Throws.Nothing);
        Assert.That(Global("connect_timeout"), Is.EqualTo(original));
    }

    private long Global(string variable)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT @@GLOBAL.{variable}";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [Test]
    public void AProcessWhoseConnectionTheServerDropped_SaysSo()
    {
        using var dropped = Join(Long);
        Assert.That(dropped.Lost, Is.Null);
        Kill(dropped.ConnectionId);

        Assert.That(() => dropped.Lost, Is.Not.Null.After(20_000, 200), "the server dropped the connection and the process did not notice");
        Assert.That(dropped.Lost, Does.Contain("lost its"));
    }

    [Test]
    public void ThisProcess_IsPresentOnTheServer()
    {
        // With its own place not excluded, the wait names it: the fixture set-up took a slot.
        Assert.That(ServerGlobalGuard.OwnPresence(Platform), Is.Not.Zero, "the fixture set-up did not join the suite");
        Assert.That(() => ServerGlobalGuard.Exclusive(Platform, MainConnectionString, "a_global", 0, Short).Dispose(),
            Throws.TypeOf<TimeoutException>().With.Message.Contains(ServerGlobalGuard.OwnPresence(Platform).ToString()));
    }

    [Test]
    public void OnceThisProcessLosesItsPlace_ItsRemainingTestsFail()
    {
        var action = new ServerPresenceAttribute();
        var test = NUnit.Framework.Internal.TestExecutionContext.CurrentContext.CurrentTest;
        Assert.That(() => action.BeforeTest(test), Throws.Nothing);
        Kill(ServerGlobalGuard.OwnPresence(Platform));
        try
        {
            Assert.That(() => ServerGlobalGuard.LostPresence(Platform), Is.Not.Null.After(20_000, 200));
            Assert.That(() => action.BeforeTest(test), Throws.InvalidOperationException.With.Message.Contains("lost its"));
        }
        finally
        {
            // Back in the suite for the tests after this one; the connection lasts as long as the process.
            ServerGlobalGuard.JoinSuite(Platform, MainConnectionString);
        }
    }

    private void Kill(long connectionId)
    {
        using var admin = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        admin.Open();
        using var kill = admin.CreateCommand();
        kill.CommandText = $"KILL {connectionId}";
        kill.ExecuteNonQuery();
    }

    [Test]
    public void AProcessWithNoSlotLeft_IsRefusedByName()
    {
        var joined = new List<ServerGlobalGuard>();
        try
        {
            Assert.That(() => { while (joined.Count <= ServerGlobalGuard.Slots) joined.Add(Join(Long)); },
                Throws.InvalidOperationException.With.Message.Contains($"All {ServerGlobalGuard.Slots} test-process slots"));
        }
        finally
        {
            joined.ForEach(g => g.Dispose());
        }
    }
}
