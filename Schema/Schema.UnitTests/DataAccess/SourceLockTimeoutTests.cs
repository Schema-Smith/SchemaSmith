// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.DataAccess;

/// <summary>
/// Source:LockTimeoutSeconds bounds how long an extraction waits for a table another session's DDL holds. Extraction
/// commands have no time limit by default, so without it a held table kept the run waiting for the server's own lock
/// wait, a year unless changed.
/// </summary>
[TestFixture]
public class SourceLockTimeoutTests
{
    private static IConfigurationRoot Config(string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Source:LockTimeoutSeconds"] = value }).Build();

    [TestCase(null, 30)]
    [TestCase("", 30)]
    [TestCase("5", 5)]
    [TestCase(" 86400 ", 86400)]
    public void SourceLockTimeoutSeconds_IsThirtyUnlessSet(string setting, int expected) =>
        Assert.That(SourceLockTimeout.Seconds(Config(setting)), Is.EqualTo(expected));

    [TestCase("0")]
    [TestCase("86401")]
    [TestCase("-1")]
    [TestCase("ten")]
    public void SourceLockTimeoutSeconds_RefusesAValueOutsideOneSecondToADay(string setting)
    {
        var ex = Assert.Throws<RunFailedException>(() => SourceLockTimeout.Seconds(Config(setting)));
        Assert.That(ex!.Message, Does.Contain("Source:LockTimeoutSeconds").And.Contain($"'{setting}'"));
    }

    // A catalog read of a held table waits the engine's lock wait twice on MySQL 5.7 and MariaDB, so those get half, rounded
    // up; every other engine waits once.
    [TestCase(Platform.MySQL, "5.7.44", 1, 1)]
    [TestCase(Platform.MySQL, "5.7.44-log", 5, 3)]
    [TestCase(Platform.MariaDb, "11.4.14-MariaDB-ubu2404", 30, 15)]
    [TestCase(Platform.MySQL, "10.6.28-MariaDB", 30, 15)]
    [TestCase(Platform.MySQL, "5.7.16", 86400, 43200)]
    [TestCase(Platform.MySQL, "8.0.11", 30, 30)]
    [TestCase(Platform.MySQL, "8.4.13", 5, 5)]
    [TestCase(Platform.MySQL, "9.7.0", 5, 5)]
    [TestCase(Platform.SqlServer, "16.00.4275", 30, 30)]
    [TestCase(Platform.PostgreSQL, "5.7", 5, 5)]
    public void TheEngineIsGivenTheSetting_HalvedWhereACatalogReadWaitsTwice(Platform platform, string version, int setting, int engine)
    {
        var (connection, ran) = Server(version);
        SourceLockTimeout.Apply(connection, platform, Config(setting.ToString(CultureInfo.InvariantCulture)));
        Assert.That(ran, Is.EqualTo(new[] { SessionLockTimeout.Statement(platform, engine) }));
    }

    [TestCase(Platform.MariaDb, "11.4.14-MariaDB", new[] { 30, 15 })]
    [TestCase(Platform.MySQL, "5.7.44", new[] { 30, 15 })]
    [TestCase(Platform.MySQL, "8.4.13", new int[0])]
    [TestCase(Platform.PostgreSQL, "17.2", new int[0])]
    public void AReadThatWaitsOnce_IsGivenTheWholeSetting_AndTheSessionItsHalfAgain(Platform platform, string version, int[] seconds)
    {
        var (connection, ran) = Server(version);
        var command = Substitute.For<IDbCommand>();
        command.Connection.Returns(connection);

        using (SourceLockTimeout.WaitWhole(command, platform, Config("30")))
            Assert.That(ran, Is.EqualTo(seconds.Take(1).Select(s => SessionLockTimeout.Statement(platform, s))));

        Assert.That(ran, Is.EqualTo(seconds.Select(s => SessionLockTimeout.Statement(platform, s))));
    }

    // The statements run on a connection to a server of this version.
    private static (DbConnection Connection, List<string> Ran) Server(string version)
    {
        var ran = new List<string>();
        var connection = Substitute.For<DbConnection>();
        connection.ServerVersion.Returns(version);
        connection.State.Returns(ConnectionState.Open);
        ((IDbConnection)connection).CreateCommand().Returns(_ =>
        {
            var command = Substitute.For<DbCommand>();
            command.ExecuteNonQuery().Returns(_ => { ran.Add(command.CommandText); return 0; });
            return command;
        });
        return (connection, ran);
    }
}
