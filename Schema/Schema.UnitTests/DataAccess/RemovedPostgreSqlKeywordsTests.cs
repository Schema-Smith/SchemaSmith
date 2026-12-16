// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using Npgsql;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.UnitTests.DataAccess;

/// <summary>
/// Npgsql 11 rejects the multiplexing keywords an earlier release accepted, even set to false. A connection string that
/// carries one must still connect, with a warning naming what was ignored, whichever way the keyword is spelled and
/// whichever path the string takes to the driver.
/// </summary>
[TestFixture]
[NonParallelizable] // the warning hook and its once-per-keyword record are process-wide
public class RemovedPostgreSqlKeywordsTests
{
    private const string Base = "Host=db.example;Port=5432;Database=app;Username=u;Password=p";
    private List<string> _warnings;
    private Action<string> _savedWarn;

    [SetUp]
    public void SetUp()
    {
        _warnings = [];
        _savedWarn = RemovedPostgreSqlKeywords.Warn;
        RemovedPostgreSqlKeywords.Warn = _warnings.Add;
        RemovedPostgreSqlKeywords.ResetWarnings();
    }

    [TearDown]
    public void TearDown()
    {
        RemovedPostgreSqlKeywords.Warn = _savedWarn;
        RemovedPostgreSqlKeywords.ResetWarnings();
    }

    [TestCase("Multiplexing=true", "Multiplexing")]
    [TestCase("Multiplexing=false", "Multiplexing")]
    [TestCase("multiplexing=True", "Multiplexing")]
    [TestCase(" MULTIPLEXING =false", "Multiplexing")]
    [TestCase("Write Coalescing Buffer Threshold Bytes=1000", "Write Coalescing Buffer Threshold Bytes")]
    [TestCase("WriteCoalescingBufferThresholdBytes=1000", "WriteCoalescingBufferThresholdBytes")]
    [TestCase("write coalescing buffer threshold bytes=1000", "Write Coalescing Buffer Threshold Bytes")]
    public void ARemovedKeyword_IsTakenOut_AndTheDriverAcceptsWhatIsLeft(string removed, string named)
    {
        var stripped = RemovedPostgreSqlKeywords.Strip($"{Base};{removed};Timeout=7");

        var builder = new NpgsqlConnectionStringBuilder(stripped);
        Assert.Multiple(() =>
        {
            Assert.That(builder.Host, Is.EqualTo("db.example"));
            Assert.That(builder.Database, Is.EqualTo("app"));
            Assert.That(builder.Timeout, Is.EqualTo(7), "the keyword after the removed one was kept");
            Assert.That(_warnings, Has.Count.EqualTo(1));
            Assert.That(_warnings[0], Does.Contain($"'{named}'").And.Contain("no longer supports"));
        });
    }

    [Test]
    public void AStringWithoutThem_ComesBackUnchanged_AndNothingIsWarned()
    {
        const string original = "Host=db.example;Database=app;Username=u;Password='p;w'";

        Assert.That(RemovedPostgreSqlKeywords.Strip(original), Is.SameAs(original));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void EachKeyword_IsWarnedOnce_HoweverOftenTheStringPasses()
    {
        var cs = $"{Base};Multiplexing=true;Write Coalescing Buffer Threshold Bytes=1000";
        RemovedPostgreSqlKeywords.Strip(cs);
        RemovedPostgreSqlKeywords.Strip(cs);

        Assert.That(_warnings, Has.Count.EqualTo(2));
    }

    // Each path a PostgreSQL connection string takes to the driver: a --ConnectionString retargeted to another database or
    // server, the command timeout added to it, the database read from it, and the connection itself.
    [Test]
    public void EveryPathToTheDriver_AcceptsAStringThatCarriesThem()
    {
        var cs = $"{Base};Multiplexing=false";

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => ConnectionString.RetargetDatabase(cs, "other", Platform.PostgreSQL));
            Assert.DoesNotThrow(() => ConnectionString.RetargetServer(cs, "other.example", Platform.PostgreSQL));
            Assert.DoesNotThrow(() => ConnectionString.WithCommandTimeout(cs, Platform.PostgreSQL, 30));
            Assert.That(ConnectionString.DatabaseNamedIn(cs, Platform.PostgreSQL), Is.EqualTo("app"));
            Assert.DoesNotThrow(() => new PostgreSqlConnectionFactory().GetDbConnection(cs).Dispose());
        });
    }

    [Test]
    public void ThePropertiesASettingsFileNames_ReachTheDriverWithoutThem()
    {
        var props = new Dictionary<string, string> { ["Multiplexing"] = "true", ["Timeout"] = "9" };
        var cs = ConnectionString.Build(Platform.PostgreSQL, "db.example", "app", "u", "p", "", props);

        Assert.DoesNotThrow(() => new PostgreSqlConnectionFactory().GetDbConnection(cs).Dispose());
        Assert.That(_warnings, Has.Count.EqualTo(1));
    }
}
