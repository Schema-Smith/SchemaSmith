// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// A table another session's DDL holds: one session keeps busy_t_zp locked and a RENAME of busy_t and busy_t_zp waits on
/// it, holding busy_t. Extraction commands have no time limit, so the extraction waited as long as the server's lock wait;
/// bounded, the catalog reads come back without the held table, or with it and no columns, with only a warning. The
/// extraction now stops within Source:LockTimeoutSeconds, says why, and writes no table it could not read in full.
/// </summary>
[NonParallelizable]
public abstract class HeldTableExtractionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string FixtureConnectionString { get; }

    private string _sourceDb = "";

    [SetUp]
    public void CreateTheTables()
    {
        _sourceDb = $"HeldSrc_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        using var conn = Open("information_schema");
        Run(conn, $"CREATE DATABASE `{_sourceDb}`");
        Run(conn, $"CREATE TABLE `{_sourceDb}`.a (id INT PRIMARY KEY, v VARCHAR(20))");
        Run(conn, $"CREATE TABLE `{_sourceDb}`.busy_t (id INT PRIMARY KEY, w INT, x INT)");
        Run(conn, $"CREATE TABLE `{_sourceDb}`.busy_t_zp (id INT PRIMARY KEY, y INT)");
    }

    [TearDown]
    public void DropTheTables()
    {
        using var conn = Open("information_schema");
        Run(conn, $"DROP DATABASE IF EXISTS `{_sourceDb}`");
    }

    [Test]
    public void ATableAnotherSessionsDdlHolds_StopsTheExtraction_SayingWhy_AndNoTableIsWrittenShortOfItsColumns()
    {
        var written = new Dictionary<string, string>();
        RunFailedException stopped = null;
        var clock = Stopwatch.StartNew();
        using (var locker = Open(_sourceDb))
        {
            Run(locker, "LOCK TABLES busy_t_zp WRITE");
            var renamer = Open(_sourceDb);
            var rename = Task.Run(() => Run(renamer, "RENAME TABLE busy_t TO busy_t_old, busy_t_zp TO busy_t"));
            try
            {
                WaitUntilTheRenameWaits(locker);
                clock.Restart();
                stopped = Extract(written);
                clock.Stop();
            }
            finally
            {
                Run(locker, "UNLOCK TABLES");
                rename.Wait(TimeSpan.FromSeconds(30));
                renamer.Dispose();
            }
        }

        var tableFiles = written.Where(w => w.Key.Contains("/Tables/")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.Not.Null, "the extraction ran on past a table it could not read; written: " + string.Join(", ", written.Keys));
            Assert.That(stopped?.Message ?? "(no refusal)", Does.Contain("is held by another session (its DDL, or a lock it took)").And.Contain("Source:LockTimeoutSeconds"), "the refusal says why and names the setting");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(19)), "the extraction waited well past Source:LockTimeoutSeconds (10)");
            Assert.That(tableFiles.Where(f => f.Key.EndsWith("/busy_t.json", StringComparison.OrdinalIgnoreCase)), Is.Empty, "the held table was written");
            Assert.That(tableFiles.Where(f => !f.Value.Contains("\"DataType\"")).Select(f => f.Key), Is.Empty, "a table was written with no columns");
        });
    }

    private RunFailedException Extract(Dictionary<string, string> written)
    {
        var file = Substitute.For<IFile>();
        file.When(f => f.WriteAllText(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => written[ci.ArgAt<string>(0).Replace('\\', '/')] = ci.ArgAt<string>(1));
        lock (FactoryContainer.SharedLockObject)
        {
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            FactoryContainer.Register(file);
            FactoryContainer.Register(Substitute.For<IDirectory>());
            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            config["Source:Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config[$"{ConfigPrefix}:Port"];
            config["Source:User"] = config[$"{ConfigPrefix}:User"];
            config["Source:Password"] = config[$"{ConfigPrefix}:Password"];
            config["Source:Database"] = _sourceDb;
            config["Source:LockTimeoutSeconds"] = "10";
            foreach (var prop in ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            foreach (var kind in new[] { "Functions", "Views", "Procedures", "TableTriggers", "Events" })
                config[$"ShouldCast:{kind}"] = "false";
            config["ShouldCast:Tables"] = "true";
            FactoryContainer.Register<IConfigurationRoot>(config);
            try
            {
                new SchemaTongs(Platform).CastTemplate();
                return null;
            }
            catch (RunFailedException ex)
            {
                return ex;
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }

    private void WaitUntilTheRenameWaits(IDbConnection connection)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(30); Thread.Sleep(200))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE INFO LIKE 'RENAME TABLE busy_t TO busy_t_old%' AND STATE LIKE 'Waiting for table metadata lock'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) > 0) return;
        }
        Assert.Fail("the RENAME never waited on the held table, so nothing was held");
    }

    private IDbConnection Open(string database)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(FixtureConnectionString + $"Database={database};");
        conn.Open();
        return conn;
    }

    private static void Run(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
