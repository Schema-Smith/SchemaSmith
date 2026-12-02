// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

/// <summary>
/// A pooled session is reset before the next caller gets it, so one work unit never runs on the session another unit's
/// scripts changed. The switches that turn the reset off are overridden, with a warning, on every path a connection
/// string takes to the driver.
/// </summary>
[TestFixture]
[NonParallelizable] // the warning hook and its once-per-process record are process-wide
public class PooledSessionResetTests
{
    private const string MySqlBase = "Server=db.example;Port=3306;Database=app;User ID=u;Password=p";
    private const string PostgreSqlBase = "Host=db.example;Port=5432;Database=app;Username=u;Password=p";
    private List<string> _warnings;
    private Action<string> _savedWarn;

    [SetUp]
    public void SetUp()
    {
        _warnings = [];
        _savedWarn = PooledSessionReset.Warn;
        PooledSessionReset.Warn = _warnings.Add;
        PooledSessionReset.ResetWarnings();
    }

    [TearDown]
    public void TearDown()
    {
        PooledSessionReset.Warn = _savedWarn;
        PooledSessionReset.ResetWarnings();
    }

    [TestCase("ConnectionReset=False")]
    [TestCase("connectionreset=false")]
    [TestCase("Connection Reset=False")]
    [TestCase(" CONNECTION RESET = false ")]
    public void MySqlConnectionResetOff_IsTurnedBackOn_WithAWarningNamingIt(string off)
    {
        var enforced = PooledSessionReset.ForMySql($"{MySqlBase};{off};Default Command Timeout=7");

        var builder = new MySqlConnectionStringBuilder(enforced);
        Assert.Multiple(() =>
        {
            Assert.That(builder.ConnectionReset, Is.True);
            Assert.That(builder.Server, Is.EqualTo("db.example"));
            Assert.That(builder.DefaultCommandTimeout, Is.EqualTo(7u), "the rest of the string is kept");
            Assert.That(_warnings, Has.Count.EqualTo(1));
            Assert.That(_warnings[0], Does.Contain("'ConnectionReset=False'").And.Contain("ignored"));
        });
    }

    [TestCase("No Reset On Close=true")]
    [TestCase("NoResetOnClose=true")]
    [TestCase(" no reset on close = True ")]
    public void PostgreSqlNoResetOnClose_IsTurnedOff_WithAWarningNamingIt(string off)
    {
        var enforced = PooledSessionReset.ForPostgreSql($"{PostgreSqlBase};{off};Timeout=7");

        var builder = new NpgsqlConnectionStringBuilder(enforced);
        Assert.Multiple(() =>
        {
            Assert.That(builder.NoResetOnClose, Is.False);
            Assert.That(builder.Host, Is.EqualTo("db.example"));
            Assert.That(builder.Timeout, Is.EqualTo(7), "the rest of the string is kept");
            Assert.That(_warnings, Has.Count.EqualTo(1));
            Assert.That(_warnings[0], Does.Contain("'No Reset On Close=true'").And.Contain("ignored"));
        });
    }

    [TestCase(MySqlBase)]
    [TestCase(MySqlBase + ";ConnectionReset=True")]
    [TestCase("")]
    [TestCase(null)]
    public void AMySqlStringThatKeepsTheReset_IsLeftExactlyAsItIs(string connectionString)
    {
        Assert.That(PooledSessionReset.ForMySql(connectionString), Is.EqualTo(connectionString));
        Assert.That(_warnings, Is.Empty);
    }

    [TestCase(PostgreSqlBase)]
    [TestCase(PostgreSqlBase + ";No Reset On Close=false")]
    [TestCase("")]
    [TestCase(null)]
    public void APostgreSqlStringThatKeepsTheReset_IsLeftExactlyAsItIs(string connectionString)
    {
        Assert.That(PooledSessionReset.ForPostgreSql(connectionString), Is.EqualTo(connectionString));
        Assert.That(_warnings, Is.Empty);
    }

    // A caller that builds its own connection uses these, and shows the override in its own way: they report it and
    // leave the logging to the caller.
    [Test]
    public void TheReportingOverloads_SayWhetherTheResetWasForced_AndLogNothing()
    {
        var mySql = PooledSessionReset.ForMySql($"{MySqlBase};ConnectionReset=False", out var mySqlOverridden);
        var postgreSql = PooledSessionReset.ForPostgreSql($"{PostgreSqlBase};No Reset On Close=true", out var postgreSqlOverridden);
        var untouched = PooledSessionReset.ForMySql(MySqlBase, out var untouchedOverridden);

        Assert.Multiple(() =>
        {
            Assert.That(new MySqlConnectionStringBuilder(mySql).ConnectionReset, Is.True);
            Assert.That(mySqlOverridden, Is.True);
            Assert.That(new NpgsqlConnectionStringBuilder(postgreSql).NoResetOnClose, Is.False);
            Assert.That(postgreSqlOverridden, Is.True);
            Assert.That(untouched, Is.EqualTo(MySqlBase));
            Assert.That(untouchedOverridden, Is.False);
            Assert.That(_warnings, Is.Empty, "the caller decides how to tell its user");
        });
    }

    // Without pooling no session is reused, so the switch does nothing and is left as written, without a warning.
    [TestCase(MySqlBase + ";Pooling=false;ConnectionReset=False", true)]
    [TestCase(PostgreSqlBase + ";Pooling=false;No Reset On Close=true", false)]
    public void WithPoolingOff_TheSwitchIsLeftAlone_AndNoWarningIsGiven(string connectionString, bool mySql)
    {
        var result = mySql ? PooledSessionReset.ForMySql(connectionString) : PooledSessionReset.ForPostgreSql(connectionString);

        Assert.That(result, Is.EqualTo(connectionString));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void TheWarning_IsGivenOncePerProcess()
    {
        PooledSessionReset.ForMySql($"{MySqlBase};ConnectionReset=False");
        PooledSessionReset.ForMySql($"{MySqlBase};Database=other;ConnectionReset=False");

        Assert.That(_warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheConnectionFactories_HandTheDriverAStringWithTheResetOn()
    {
        using var mySql = new MySqlConnectionFactory().GetDbConnection($"{MySqlBase};Database=reset_{Guid.NewGuid():N};ConnectionReset=False");
        using var postgreSql = new PostgreSqlConnectionFactory().GetDbConnection($"{PostgreSqlBase};Database=reset_{Guid.NewGuid():N};No Reset On Close=true");

        Assert.Multiple(() =>
        {
            Assert.That(new MySqlConnectionStringBuilder(mySql.ConnectionString).ConnectionReset, Is.True);
            Assert.That(new NpgsqlConnectionStringBuilder(postgreSql.ConnectionString).NoResetOnClose, Is.False);
        });
    }

    // SQL Server needs nothing here: its driver always resets a pooled session and refuses the keyword that once turned
    // that off. Pinned so a driver update that brings it back is noticed.
    [Test]
    public void SqlServer_HasNoSwitchThatTurnsTheResetOff()
    {
        Assert.That(() => new SqlConnectionStringBuilder("Server=db.example;Connection Reset=false"),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("connection reset"));
    }
}
