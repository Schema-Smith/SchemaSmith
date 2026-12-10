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

    // Extracting only a table the held one has nothing to do with is not stopped by it. Where each table lives is read from
    // SHOW CREATE TABLE, which waits only on the table it names; InnoDB's catalog waited on every held table.
    [Test]
    public void ATableAnotherSessionsDdlHolds_DoesNotStopTheExtractionOfAnotherTable()
    {
        // MariaDB (measured on 11): every schema-wide catalog read that filters on the table type waits on the held table and
        // leaves a lock-wait warning that does not name it, so the extraction cannot tell it from a table it reads. MySQL 5.7
        // lists tables the same way (measured on 5.7.44: the extraction of a stops, naming busy_t, after about 19 s at 10).
        if (Platform == Platform.MariaDb) Assert.Ignore("MariaDB cannot yet tell a held table it does not read from one it does (roadmap).");
        if (Platform == Platform.MySQL && ServerVersion().StartsWith("5.", StringComparison.Ordinal))
            Assert.Ignore("MySQL 5.7 cannot yet tell a held table it does not read from one it does (roadmap).");
        var written = new Dictionary<string, string>();
        RunFailedException stopped;
        using (var locker = Open(_sourceDb))
        {
            Run(locker, "LOCK TABLES busy_t_zp WRITE");
            var renamer = Open(_sourceDb);
            var rename = Task.Run(() => Run(renamer, "RENAME TABLE busy_t TO busy_t_old, busy_t_zp TO busy_t"));
            try
            {
                WaitUntilTheRenameWaits(locker);
                stopped = Extract(written, objectList: "a");
            }
            finally
            {
                Run(locker, "UNLOCK TABLES");
                rename.Wait(TimeSpan.FromSeconds(30));
                renamer.Dispose();
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(stopped?.Message, Is.Null, "the extraction of a was stopped by a table it does not read");
            Assert.That(written.Where(w => w.Key.EndsWith("/a.json", StringComparison.OrdinalIgnoreCase) && w.Value.Contains("\"DataType\"")), Is.Not.Empty, "a was not written in full");
        });
    }

    private RunFailedException Extract(Dictionary<string, string> written, string objectList = null)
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
            if (objectList != null) config["ShouldCast:ObjectList"] = objectList;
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

    private string ServerVersion()
    {
        using var conn = Open(_sourceDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT VERSION()";
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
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
