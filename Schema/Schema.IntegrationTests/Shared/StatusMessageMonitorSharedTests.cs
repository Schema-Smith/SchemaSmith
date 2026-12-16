// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using Schema.DataAccess;
using Schema.Domain;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using NUnit.Framework;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Shared StatusMessageMonitor integration tests for the MySQL/MariaDb family. The MySQL and MariaDb
/// subclasses supply the platform + fixture accessors; every [Test] body here runs on both engines.
/// Verifies that the monitor can capture messages written by stored procedures.
/// </summary>
public abstract class StatusMessageMonitorSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainDb { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection _connection = null!;
    private long _sessionId;

    [SetUp]
    public void SetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();

        // Get this connection's session ID
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT CONNECTION_ID()";
        _sessionId = Convert.ToInt64(cmd.ExecuteScalar());
    }

    [TearDown]
    public void TearDown()
    {
        // Clean up any test messages
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = {_sessionId}";
            cmd.ExecuteNonQuery();
        }
        catch { /* ignore */ }

        _connection?.Close();
        _connection?.Dispose();
    }

    [Test]
    public void StatusMessageMonitor_CapturesMessages_WrittenByOtherConnection()
    {
        // Arrange - Insert messages directly (simulating what a procedure would do)
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Test message 1')";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Test message 2')";
        cmd.ExecuteNonQuery();

        // Act - Create a monitor on a separate connection and flush
        var capturedMessages = new List<string>();
        using var monitor = new StatusMessageMonitor(
            MainConnectionString,
            _sessionId,
            msg => capturedMessages.Add(msg));

        monitor.Flush();

        // Assert
        Assert.That(capturedMessages, Has.Count.EqualTo(2));
        Assert.That(capturedMessages[0], Is.EqualTo("Test message 1"));
        Assert.That(capturedMessages[1], Is.EqualTo("Test message 2"));
    }

    // The monitor polls on a timer thread, where an exception that escapes ends the process. A message the caller fails to
    // take (here its callback throws) is said once, and the monitor and the process go on.
    [Test]
    public void StatusMessageMonitor_WhoseCallbackThrows_SaysSoOnce_AndTheProcessGoesOn()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Test message 1')";
        cmd.ExecuteNonQuery();
        var warnings = new List<string>();
        using (new StatusMessageMonitor(MainConnectionString, _sessionId, _ => throw new InvalidCastException("the log could not take it"),
                   pollIntervalMs: 100, sessionConnection: _connection, warn: w => { lock (warnings) warnings.Add(w); }))
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(10) && !Said(warnings)) Thread.Sleep(100);
        }

        lock (warnings) Assert.That(warnings, Has.Some.Contains("the log could not take it"), "the failure was not said");
    }

    private static bool Said(List<string> warnings)
    {
        lock (warnings) return warnings.Count > 0;
    }

    // A polling connection that cannot be opened (a full server, a refused login) must not cost the log: each flush
    // reads through the session's own connection, and the lost live progress is said once.
    [Test]
    public void StatusMessageMonitor_WithAPollingConnectionThatCannotOpen_StillLogsEveryMessage_AndWarnsOnce()
    {
        var captured = new List<string>();
        var warnings = new List<string>();
        var unreachable = MainConnectionString + ";Port=1;Connection Timeout=2";
        using (var monitor = new StatusMessageMonitor(unreachable, _sessionId, msg => captured.Add(msg),
                   sessionConnection: _connection, warn: msg => warnings.Add(msg)))
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Step one')";
            cmd.ExecuteNonQuery();
            monitor.Flush();
            cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Step two')";
            cmd.ExecuteNonQuery();
            monitor.Flush();
        }

        using var count = _connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = {_sessionId}";
        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.EqualTo(new[] { "Step one", "Step two" }));
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings.FirstOrDefault(), Does.StartWith("Live progress from the database is unavailable"));
            Assert.That(Convert.ToInt32(count.ExecuteScalar()), Is.Zero, "the session's messages are still cleaned up");
        });
    }

    // The polling connection dies mid-run and the server is slow to accept a new one (the connect times out): each step's
    // flush must still return at once with its messages, not wait out every reconnect attempt (it waited the connect
    // timeout on every step, 15 s by default).
    [Test]
    public void StatusMessageMonitor_WhenThePollingConnectionDiesAndReconnectsSlowly_FlushDoesNotWaitForIt()
    {
        var target = new MySqlConnector.MySqlConnectionStringBuilder(MainConnectionString);
        using var proxy = new StallingProxy(target.Server, (int)target.Port);
        var throughProxy = new MySqlConnector.MySqlConnectionStringBuilder(MainConnectionString)
            { Server = "127.0.0.1", Port = (uint)proxy.ListenPort, ConnectionTimeout = 5, Pooling = false }.ConnectionString;
        var captured = new List<string>();
        var warnings = new List<string>();
        var slowest = TimeSpan.Zero;
        var monitor = new StatusMessageMonitor(throughProxy, _sessionId, msg => { lock (captured) captured.Add(msg); },
            sessionConnection: _connection, warn: msg => { lock (warnings) warnings.Add(msg); });
        bool disposed;
        try
        {
            proxy.StallNewConnectionsAndDropTheOpenOnes();
            Thread.Sleep(1000);
            using var cmd = _connection.CreateCommand();
            foreach (var step in new[] { "Step one", "Step two", "Step three" })
            {
                cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, '{step}')";
                cmd.ExecuteNonQuery();
                // Bounded, so a flush stuck behind the reconnects fails the test instead of hanging it.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var flushed = System.Threading.Tasks.Task.Run(monitor.Flush).Wait(TimeSpan.FromSeconds(8));
                var took = watch.Elapsed;
                if (took > slowest) slowest = took;
                if (!flushed) break;
            }
        }
        finally
        {
            disposed = System.Threading.Tasks.Task.Run(monitor.Dispose).Wait(TimeSpan.FromSeconds(20));
        }

        Assert.Multiple(() =>
        {
            Assert.That(slowest, Is.LessThan(TimeSpan.FromSeconds(1)), "a flush waited for the polling connection's reconnect");
            Assert.That(disposed, Is.True, "stopping the monitor waited for the reconnects");
            Assert.That(captured, Is.EqualTo(new[] { "Step one", "Step two", "Step three" }), "the steps' messages");
            Assert.That(warnings, Has.Count.EqualTo(1), "the lost live progress is said once");
        });
    }

    // Forwards to the server until told to stop; then drops the connections it carries and accepts new ones without
    // answering, so a client's connect waits out its timeout.
    private sealed class StallingProxy : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        private readonly List<System.Net.Sockets.TcpClient> _open = [];
        private readonly string _serverHost;
        private readonly int _serverPort;
        private volatile bool _stalled;

        public StallingProxy(string host, int port)
        {
            _serverHost = host;
            _serverPort = port;
            _listener.Start();
            _ = AcceptLoop();
        }

        public int ListenPort => ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

        public void StallNewConnectionsAndDropTheOpenOnes()
        {
            _stalled = true;
            lock (_open) foreach (var c in _open) c.Dispose();
        }

        private async System.Threading.Tasks.Task AcceptLoop()
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (System.Net.Sockets.SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                lock (_open) _open.Add(client);
                if (_stalled) continue;
                var server = new System.Net.Sockets.TcpClient();
                await server.ConnectAsync(_serverHost, _serverPort);
                lock (_open) _open.Add(server);
                _ = Pump(client.GetStream(), server.GetStream());
                _ = Pump(server.GetStream(), client.GetStream());
            }
        }

        private static async System.Threading.Tasks.Task Pump(System.IO.Stream from, System.IO.Stream to)
        {
            try { await from.CopyToAsync(to); }
            catch (System.IO.IOException) { /* a dropped side ends the pump */ }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_open) foreach (var c in _open) c.Dispose();
        }
    }

    // Before kindling the messages table does not exist yet; polling it then is not a lost message.
    [Test]
    public void StatusMessageMonitor_PollingBeforeTheTableExists_DoesNotWarn()
    {
        var warnings = new List<string>();
        var db = "nokindle_" + Guid.NewGuid().ToString("N")[..12];
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE `{db}`";
        cmd.ExecuteNonQuery();
        try
        {
            using (new StatusMessageMonitor(MainConnectionString + $";Database={db}", _sessionId, _ => { }, pollIntervalMs: 20,
                       sessionConnection: _connection, warn: msg => warnings.Add(msg)))
                Thread.Sleep(300);
        }
        finally
        {
            cmd.CommandText = $"DROP DATABASE IF EXISTS `{db}`";
            cmd.ExecuteNonQuery();
        }

        Assert.That(warnings, Is.Empty);
    }

    [Test]
    public void StatusMessageMonitor_OnlyReadsOwnSessionMessages()
    {
        // Arrange - Insert messages for this session and a fake other session
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'My message')";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (999999999, 'Other session message')";
        cmd.ExecuteNonQuery();

        // Act
        var capturedMessages = new List<string>();
        using var monitor = new StatusMessageMonitor(
            MainConnectionString,
            _sessionId,
            msg => capturedMessages.Add(msg));

        monitor.Flush();

        // Assert - only captured own session's message
        Assert.That(capturedMessages, Has.Count.EqualTo(1));
        Assert.That(capturedMessages[0], Is.EqualTo("My message"));

        // Cleanup other session's message
        cmd.CommandText = "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = 999999999";
        cmd.ExecuteNonQuery();
    }

    [Test]
    public void StatusMessageMonitor_Flush_CapturesRemainingMessages()
    {
        // Arrange
        var capturedMessages = new List<string>();
        using var monitor = new StatusMessageMonitor(
            MainConnectionString,
            _sessionId,
            msg => capturedMessages.Add(msg),
            pollIntervalMs: 60000); // Very long poll interval to ensure only Flush captures

        // Insert message after monitor is created but before timer fires
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Flushed message')";
        cmd.ExecuteNonQuery();

        // Act - flush should capture immediately
        monitor.Flush();

        // Assert
        Assert.That(capturedMessages, Has.Count.EqualTo(1));
        Assert.That(capturedMessages[0], Is.EqualTo("Flushed message"));
    }

    [Test]
    public void StatusMessageMonitor_Dispose_CleansUpSessionMessages()
    {
        // Arrange
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Will be cleaned up')";
        cmd.ExecuteNonQuery();

        // Act - create and immediately dispose monitor
        var monitor = new StatusMessageMonitor(
            MainConnectionString,
            _sessionId,
            _ => { });
        monitor.Dispose();

        // Assert - messages should be deleted
        cmd.CommandText = $"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = {_sessionId}";
        var count = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.That(count, Is.EqualTo(0));
    }

    [Test]
    public void StatusMessageMonitor_TimerPolling_CapturesMessages()
    {
        // Arrange
        var capturedMessages = new List<string>();
        using var monitor = new StatusMessageMonitor(
            MainConnectionString,
            _sessionId,
            msg => { lock (capturedMessages) capturedMessages.Add(msg); },
            pollIntervalMs: 100);

        // Act - insert a message and wait for timer to pick it up
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES ({_sessionId}, 'Timer picked up')";
        cmd.ExecuteNonQuery();

        // Wait for the timer to poll (at most 500ms)
        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(50);
            lock (capturedMessages)
            {
                if (capturedMessages.Count > 0) break;
            }
        }

        // Assert
        lock (capturedMessages)
        {
            Assert.That(capturedMessages, Has.Count.EqualTo(1));
            Assert.That(capturedMessages[0], Is.EqualTo("Timer picked up"));
        }
    }

    [Test]
    public void StatusMessages_Table_ExistsAfterKindling()
    {
        // ForgeKindler is deployed by FixtureSetup - verify the table exists
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT TABLE_NAME
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = '{MainDb}'
            AND TABLE_NAME = 'SchemaSmith_StatusMessages'";
        var result = cmd.ExecuteScalar();
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.ToString(), CatalogName.Matches(_connection, "SchemaSmith_StatusMessages"));
    }
}
