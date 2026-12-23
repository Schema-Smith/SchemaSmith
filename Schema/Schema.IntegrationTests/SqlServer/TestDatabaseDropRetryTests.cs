// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using NSubstitute;
using NUnit.Framework;

namespace Schema.IntegrationTests.SqlServer;

// The first error of a drop can close its connection. The retry must run on an open one, and the report must name the
// error that came first.
[TestFixture]
[Category("SqlServer")]
public class TestDatabaseDropRetryTests
{
    private sealed class ServerErrorException(string message) : DbException(message);

    private IDbConnection _connection = null!;
    private IDbCommand _command = null!;
    private ConnectionState _state;

    /// <summary>A command whose first <paramref name="failures"/> runs fail and close the connection, and which refuses a closed one as SqlClient does.</summary>
    private void CommandThatFails(int failures)
    {
        _state = ConnectionState.Open;
        _connection = Substitute.For<IDbConnection>();
        _connection.State.Returns(_ => _state);
        _connection.When(c => c.Open()).Do(_ => _state = ConnectionState.Open);
        _connection.When(c => c.Close()).Do(_ => _state = ConnectionState.Closed);
        _command = Substitute.For<IDbCommand>();
        _command.Connection.Returns(_connection);
        var runs = 0;
        _command.ExecuteNonQuery().Returns(_ =>
        {
            if (_state != ConnectionState.Open) throw new InvalidOperationException("ExecuteNonQuery requires an open and available Connection.");
            if (++runs > failures) return 0;
            _state = ConnectionState.Closed;
            throw new ServerErrorException($"error {runs}");
        });
    }

    [TearDown]
    public void DisposeTheSubstitutes()
    {
        _command.Dispose();
        _connection.Dispose();
    }

    [Test]
    public void AnErrorThatClosesTheConnection_IsRetriedOnAnOpenOne()
    {
        CommandThatFails(1);

        Assert.That(() => TestDatabaseDrop.RunWithRetries(_command, "DROP", "Db_1", _ => { }), Throws.Nothing);
        Assert.That(_state, Is.EqualTo(ConnectionState.Open), "the caller's next command has a connection to run on");
    }

    [Test]
    public void APlainDropThatClosesTheConnection_LeavesTheForcedDropAnOpenOne()
    {
        CommandThatFails(1);

        Assert.That(() => TestDatabaseDrop.Drop(_command, "Db_1"), Throws.Nothing);
        Assert.That(_command.CommandText, Does.Contain("SINGLE_USER"), "the forced drop ran after the plain one failed");
    }

    [Test]
    public void AConnectionClosedBeforeTheDrop_IsOpenedForIt()
    {
        CommandThatFails(0);
        _state = ConnectionState.Closed;

        Assert.That(() => TestDatabaseDrop.Drop(_command, "Db_1"), Throws.Nothing);
        Assert.That(_state, Is.EqualTo(ConnectionState.Open), "the caller's next command has a connection to run on");
    }

    [Test]
    public void AStaleDatabaseThatCannotBeDropped_StopsNeitherTheSetUpNorTheNextDrop()
    {
        CommandThatFails(0);
        var dropped = new List<string>();
        _command.ExecuteNonQuery().Returns(_ =>
        {
            if (_command.CommandText.Contains("[InUse_1]")) throw new ServerErrorException("Database is in use.");
            dropped.Add(_command.CommandText);
            return 0;
        });

        Assert.That(() => TestDatabaseDrop.DropStale(_command, ["InUse_1", "Stale_2"], _ => { }), Throws.Nothing);
        Assert.That(dropped, Has.Some.Contains("DROP DATABASE [Stale_2]"));
    }

    [Test]
    public void ADropThatNeverSucceeds_NamesTheDatabaseAndItsFirstError()
    {
        CommandThatFails(int.MaxValue);

        var error = Assert.Throws<InvalidOperationException>(() => TestDatabaseDrop.RunWithRetries(_command, "DROP", "Db_1", _ => { }));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("Db_1").And.Contain("First error: error 1").And.Contain("Last error: error 5"));
            Assert.That(error.InnerException, Is.TypeOf<ServerErrorException>().With.Message.EqualTo("error 1"));
        });
    }
}
