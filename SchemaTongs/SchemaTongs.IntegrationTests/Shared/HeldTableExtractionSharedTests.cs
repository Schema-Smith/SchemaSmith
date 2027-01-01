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

    private const int LockTimeoutSeconds = 10;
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
        var waits = new List<HeldWait>();
        var clock = Stopwatch.StartNew();
        using (var locker = Open(_sourceDb))
        {
            Run(locker, "LOCK TABLES busy_t_zp WRITE");
            var renamer = Open(_sourceDb);
            var renamerId = SessionId(renamer);
            var rename = Task.Run(() => Run(renamer, "RENAME TABLE busy_t TO busy_t_old, busy_t_zp TO busy_t"));
            try
            {
                WaitUntilTheRenameWaits(locker);
                using var watcher = new WaitWatcher(Open(_sourceDb), _sourceDb, renamerId, SessionId(locker));
                clock.Restart();
                stopped = Extract(written);
                clock.Stop();
                waits = watcher.Stop();
            }
            finally
            {
                Run(locker, "UNLOCK TABLES");
                rename.Wait(TimeSpan.FromSeconds(30));
                renamer.Dispose();
            }
        }

        var tableFiles = written.Where(w => w.Key.Contains("/Tables/")).ToList();
        // Each read of the held table waits up to the setting. MySQL 8.0 and later stop at the first; MySQL 5.7 and MariaDB can
        // go on past a timed-out read whose warning does not name the table, and stop at the next one (measured: one wait, 6 of
        // 6 on Linux 5.7; a stop at 25 s, once), so they may wait twice. The 9 s on top is what the bound gave a single wait.
        var version = ServerVersion();
        var mostWaits = Platform == Platform.MariaDb || version.StartsWith("5.", StringComparison.Ordinal) ? 2 : 1;
        var bound = TimeSpan.FromSeconds(Math.Max(1, waits.Count) * LockTimeoutSeconds + 9);
        var described = waits.Count == 0 ? "(none)" : string.Join("; ", waits.Select(w => $"{w.Length.TotalSeconds:F1} s by session {w.Session} on {w.Statement}"));
        TestContext.Out.WriteLine($"{Platform} {version}: {waits.Count} read(s) waited on the held table, stopped after {clock.Elapsed.TotalSeconds:F1} s: {described}");
        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.Not.Null, "the extraction ran on past a table it could not read; written: " + string.Join(", ", written.Keys));
            Assert.That(stopped?.Message ?? "(no refusal)", Does.Contain("is held by another session (its DDL, or a lock it took)").And.Contain("Source:LockTimeoutSeconds"), "the refusal says why and names the setting");
            Assert.That(waits, Is.Not.Empty, "the extraction was refused, but no read was seen waiting on the held table, so its waits went unmeasured");
            Assert.That(waits.Select(w => w.Length).DefaultIfEmpty().Max(), Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(LockTimeoutSeconds - 1)),
                $"no read waited as long as Source:LockTimeoutSeconds ({LockTimeoutSeconds}) says: {described}");
            Assert.That(waits.Count, Is.LessThanOrEqualTo(mostWaits), $"more reads waited on the held table than {Platform} {version} needs: {described}");
            Assert.That(waits.Where(w => w.Length > TimeSpan.FromSeconds(LockTimeoutSeconds + 2)), Is.Empty,
                $"a read waited past Source:LockTimeoutSeconds ({LockTimeoutSeconds}) on the held table: {described}");
            Assert.That(clock.Elapsed, Is.LessThan(bound), $"the extraction took past {waits.Count} wait(s) of Source:LockTimeoutSeconds ({LockTimeoutSeconds}) and 9 s more: {described}");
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
            config["Source:LockTimeoutSeconds"] = LockTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

    private static long SessionId(IDbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CONNECTION_ID()";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // One read that waited on the held table: its session, its statement, and how long it waited.
    private sealed record HeldWait(long Session, string Statement, TimeSpan Length);

    // Watches the server's process list every 100 ms, on a connection of its own, for sessions in the source database waiting
    // on a metadata lock, leaving out the RENAME's session and the lock holder's. A wait counts once per statement instance:
    // the same session and statement, its server TIME never going back, is one wait even if a poll misses it. Only a TIME
    // that starts over, the statement run again, is a new wait.
    private sealed class WaitWatcher : IDisposable
    {
        private readonly IDbConnection _connection;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<List<HeldWait>> _watching;

        public WaitWatcher(IDbConnection connection, string database, long renamerId, long lockerId)
        {
            _connection = connection;
            var sql = "SELECT ID, INFO, TIME FROM information_schema.PROCESSLIST WHERE STATE = 'Waiting for table metadata lock' "
                      + $"AND LOWER(DB) = LOWER('{database}') AND ID NOT IN ({renamerId}, {lockerId}) AND ID <> CONNECTION_ID()";
            _watching = Task.Run(() => Watch(sql), CancellationToken.None);
        }

        private List<HeldWait> Watch(string sql)
        {
            var done = new List<HeldWait>();
            var open = new Dictionary<(long, string), (TimeSpan First, TimeSpan Last, long Time)>();
            var clock = Stopwatch.StartNew();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            while (true)
            {
                var stopping = _stop.IsCancellationRequested;
                var now = clock.Elapsed;
                var seen = new Dictionary<(long, string), long>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        seen[(Convert.ToInt64(reader.GetValue(0)), Convert.ToString(reader.GetValue(1)) ?? "")] = Convert.ToInt64(reader.GetValue(2));
                foreach (var (key, time) in seen)
                {
                    if (open.TryGetValue(key, out var was) && time < was.Time)
                    {
                        Close(done, key, was);
                        open.Remove(key);
                    }
                    open[key] = open.TryGetValue(key, out var still) ? (still.First, now, time) : (now, now, time);
                }
                if (stopping)
                {
                    foreach (var (key, span) in open) Close(done, key, span);
                    return done;
                }
                Thread.Sleep(100);
            }
        }

        // The length is the longer of what the polls saw and the server's own TIME for the statement.
        private static void Close(List<HeldWait> done, (long Session, string Statement) key, (TimeSpan First, TimeSpan Last, long Time) span)
        {
            var polled = span.Last - span.First;
            var server = TimeSpan.FromSeconds(span.Time);
            done.Add(new HeldWait(key.Session, key.Statement.Replace('\r', ' ').Replace('\n', ' '), polled > server ? polled : server));
        }

        public List<HeldWait> Stop()
        {
            _stop.Cancel();
            return _watching.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _watching.Wait(TimeSpan.FromSeconds(10), CancellationToken.None); } catch (AggregateException) { }
            _stop.Dispose();
            _connection.Dispose();
        }
    }

    private static void Run(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
