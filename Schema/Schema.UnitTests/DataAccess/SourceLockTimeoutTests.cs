// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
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

    // A catalog read of a held table waits the engine's lock wait twice on MySQL 5.7 and MariaDB, so the MySQL family gets
    // half; SQL Server and PostgreSQL wait once.
    [TestCase(Platform.MySQL, 1, 1)]
    [TestCase(Platform.MySQL, 5, 3)]
    [TestCase(Platform.MariaDb, 30, 15)]
    [TestCase(Platform.MySQL, 86400, 43200)]
    [TestCase(Platform.SqlServer, 30, 30)]
    [TestCase(Platform.PostgreSQL, 5, 5)]
    public void TheEngineIsGivenTheSetting_HalvedRoundedUpOnTheMySqlFamily(Platform platform, int setting, int engine) =>
        Assert.That(SourceLockTimeout.EngineSeconds(platform, setting), Is.EqualTo(engine));
}
