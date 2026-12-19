// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;
using Schema.Isolators;

namespace SchemaQuench.UnitTests;

/// <summary>
/// MySQL and MariaDB: a reopened main session takes the deploy lock back. A session the server has not finished ending can
/// still hold it for a moment; that one is waited out, briefly. A holder still in the session list is another deploy, and
/// the target stops at once, naming it.
/// </summary>
[TestFixture]
public class DeployLockRetakeWaitTests
{
    private sealed class SessionListUnreadableException() : DbException("SELECT command denied to user for table 'PROCESSLIST'");

    private const long Holder = 77;
    private const long NewSession = 88;

    [SetUp]
    public void NoHelperCheck() => FactoryContainer.Register<IHelperVerifier>(Substitute.For<IHelperVerifier>());

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    private static (DatabaseQuench Quench, IDbCommand Command, SqlScript Script, List<string> Sent) BrokenByAScript(
        Func<int, object> getLock, Func<object> inSessionList, TimeSpan wait, long? mainSession = null)
    {
        var product = new Product { Name = "Test", Platform = Platform.MariaDb };
        var quench = new DatabaseQuench(product, new Template { Name = "T" }, new DatabaseQuenchOptions
        {
            Server = "srv", DatabaseName = "db", UpdateTables = false, DeliverData = false,
            Drops = new DropPolicy(Columns: true, ForeignKeys: true, CheckConstraints: true, ExcludeConstraints: true, Statistics: true, Indexes: true, Views: true)
        }, null) { EndingSessionWait = wait };
        if (mainSession is { } main) quench.MainSessionId = main;
        var script = new SqlScript { Name = "a_follows_z.sql" };
        script.Batches.Add("CREATE TRIGGER a BEFORE INSERT ON t FOR EACH ROW FOLLOWS z SET NEW.x = 1");
        var command = Substitute.For<IDbCommand>();
        var connection = Substitute.For<IDbConnection>();
        connection.Database.Returns("db");
        connection.State.Returns(ConnectionState.Broken);
        command.Connection.Returns(connection);
        var sent = new List<string>();
        command.When(c => c.CommandText = Arg.Any<string>()).Do(ci => sent.Add(ci.ArgAt<string>(0)));
        command.When(c => c.ExecuteNonQuery()).Do(_ =>
        {
            if (sent[^1].StartsWith("CREATE TRIGGER")) throw new Exception("Referenced trigger 'z' for the given action time and event type does not exist");
        });
        var tries = 0;
        command.ExecuteScalar().Returns(_ =>
            sent[^1].Contains("GET_LOCK") ? getLock(++tries)
            : sent[^1].Contains("PROCESSLIST") ? inSessionList()
            : sent[^1].Contains("IS_USED_LOCK") ? Holder
            : sent[^1].Contains("CONNECTION_ID") ? NewSession
            : null);
        return (quench, command, script, sent);
    }

    private static int Tries(List<string> sent) => sent.Count(s => s.Contains("GET_LOCK"));

    [Test]
    public void AHolderNoLongerInTheSessionList_IsWaitedOut_AndTheLockTakenBack()
    {
        var (quench, command, script, sent) = BrokenByAScript(t => t < 3 ? 0L : 1L, () => 0L, TimeSpan.FromSeconds(2));

        Assert.DoesNotThrow(() => quench.QuenchOneScript(command, script, false, false));

        Assert.That(Tries(sent), Is.EqualTo(3), "taken back on the third try, once the ending session let it go");
    }

    [Test]
    public void AHolderStillInTheSessionList_IsRefusedAtOnce_AndNamed()
    {
        var (quench, command, script, sent) = BrokenByAScript(_ => 0L, () => 1L, TimeSpan.FromSeconds(2));
        var clock = Stopwatch.StartNew();

        var refused = Assert.Throws<DeployLockedException>(() => quench.QuenchOneScript(command, script, false, false));

        Assert.Multiple(() =>
        {
            Assert.That(Tries(sent), Is.EqualTo(1), "a connected holder is another deploy: no wait");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
            Assert.That(refused!.Message, Does.Contain($"The lock is held by session {Holder}, which is still connected."));
        });
    }

    [Test]
    public void AHolderNotInTheSessionList_ThatKeepsTheLock_IsRefusedWhenTheWaitEnds_AndNamed()
    {
        var (quench, command, script, sent) = BrokenByAScript(_ => 0L, () => 0L, TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();

        var refused = Assert.Throws<DeployLockedException>(() => quench.QuenchOneScript(command, script, false, false));

        Assert.Multiple(() =>
        {
            Assert.That(Tries(sent), Is.GreaterThan(1), "waited, trying again");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)), "the wait is bounded");
            Assert.That(refused!.Message, Does.Contain($"The lock was held by session {Holder}, which is not in the session list this account can see, and it still held it after "));
        });
    }

    // #860: MariaDB can still list the session a failed script ended when the deploy reopens. That holder is this deploy's
    // own old main session, not another deploy, so it is waited out like a session already gone from the list.
    [Test]
    public void ItsOwnEndedSession_StillInTheSessionList_IsWaitedOut_AndTheLockTakenBack()
    {
        var (quench, command, script, sent) = BrokenByAScript(t => t < 3 ? 0L : 1L, () => 1L, TimeSpan.FromSeconds(2), mainSession: Holder);

        Assert.DoesNotThrow(() => quench.QuenchOneScript(command, script, false, false));

        Assert.Multiple(() =>
        {
            Assert.That(Tries(sent), Is.EqualTo(3), "taken back on the third try, once its own ended session let it go");
            Assert.That(quench.MainSessionId, Is.EqualTo(NewSession), "the reopened session is now the deploy's main session");
        });
    }

    [Test]
    public void ItsOwnEndedSession_ThatKeepsTheLock_IsRefusedWhenTheWaitEnds_AndNamedAsItsOwn()
    {
        var (quench, command, script, sent) = BrokenByAScript(_ => 0L, () => 1L, TimeSpan.FromMilliseconds(300), mainSession: Holder);
        var clock = Stopwatch.StartNew();

        var refused = Assert.Throws<DeployLockedException>(() => quench.QuenchOneScript(command, script, false, false));

        Assert.Multiple(() =>
        {
            Assert.That(Tries(sent), Is.GreaterThan(1), "waited, trying again");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)), "the wait is bounded");
            Assert.That(refused!.Message, Does.Contain($"The lock is still held by session {Holder}, the session the failed script ended, which the server still listed after "));
            Assert.That(refused.Message, Does.Not.Contain("which is still connected"));
        });
    }

    [Test]
    public void WhenTheSessionListCannotBeRead_ItIsRefusedAtOnce_AsBefore()
    {
        var (quench, command, script, sent) = BrokenByAScript(_ => 0L, () => throw new SessionListUnreadableException(), TimeSpan.FromSeconds(2));

        Assert.Throws<DeployLockedException>(() => quench.QuenchOneScript(command, script, false, false));

        Assert.That(Tries(sent), Is.EqualTo(1));
    }
}
