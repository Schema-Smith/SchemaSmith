// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Keeps a test that sets a MySQL or MariaDB server global away from the other test processes on that server.
/// [NonParallelizable] holds only inside one process, and the suite runs several per engine: with
/// innodb_force_primary_key on in one, another process's CREATE TABLE without a primary key was refused.
/// <list type="bullet">
/// <item><see cref="JoinSuite"/>: every test process says it is there, for its whole life.</item>
/// <item><see cref="Exclusive"/>: for a global that breaks tests which never touch it. Waits until this is the only test
/// process on the server, and makes a process that starts meanwhile wait.</item>
/// <item><see cref="Variable"/>: for a global that only another setter of the same one can break, by restoring it.
/// <see cref="Set"/> takes it, sets the value and restores it; a server already at that value is left alone, and nobody waits.</item>
/// </list>
/// A server restart or a dropped connection frees a process's slot without a word, so presence is re-read every few
/// seconds and <see cref="LostPresence"/> fails that process's remaining tests by name. What no lock can cover: a process
/// that does not take one (another version of these tests, or a run whose filter never reaches an engine's fixture set-up).
/// The locks are named server locks (GET_LOCK) on a connection of their own: they need no table and no right, and the
/// server releases them when the process dies. Presence is held per process, not per fixture: NUnit keeps a fixture open
/// while its non-parallel tests wait their turn, so an exclusive wait for open fixtures could wait for ever.
/// </summary>
public sealed class ServerGlobalGuard : IDisposable
{
    public const string Category = "ServerGlobal";

    /// <summary>More test processes than one server is ever given.</summary>
    internal const int Slots = 32;

    private const string Gate = "SchemaSmithTests_gate";
    // The runner starts the setters' process after the others end, so this wait is normally none. A run started by hand
    // beside another gives up soon and says what to do instead.
    private static readonly TimeSpan ExclusiveWait = TimeSpan.FromMinutes(2);
    // Longer than an exclusive wait and the test behind it.
    private static readonly TimeSpan JoinWait = TimeSpan.FromMinutes(5);
    // The longest holder keeps its global for a whole fixture, between two and three minutes under load.
    private static readonly TimeSpan VariableWait = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan PresenceCheck = TimeSpan.FromSeconds(5);

    private static readonly Lock OwnLock = new();
    private static readonly Dictionary<Platform, ServerGlobalGuard> Own = [];

    private readonly IDbConnection _connection;
    private readonly Lock _connectionLock = new();
    private Timer _presence;
    private bool _disposed;
    private string _restore;
    private volatile string _lost;

    internal long ConnectionId { get; private set; }

    private ServerGlobalGuard(IDbConnection connection) => _connection = connection;

    /// <summary>This process's presence on the server. The fixture set-up takes it before it creates anything and keeps
    /// it until its databases are dropped.</summary>
    public static ServerGlobalGuard JoinSuite(Platform platform, string connectionString)
    {
        var guard = Join(platform, connectionString, JoinWait);
        lock (OwnLock) Own[platform] = guard;
        return guard;
    }

    /// <summary>Why this process no longer counts as present on the server, or null while it does.</summary>
    public static string LostPresence(Platform platform)
    {
        lock (OwnLock) return Own.GetValueOrDefault(platform)?.Lost;
    }

    internal static long OwnPresence(Platform platform)
    {
        lock (OwnLock) return Own.GetValueOrDefault(platform)?.ConnectionId ?? 0;
    }

    internal string Lost => _lost;

    public static ServerGlobalGuard Exclusive(Platform platform, string connectionString, string variable) =>
        Exclusive(platform, connectionString, variable, OwnPresence(platform), ExclusiveWait);

    public static ServerGlobalGuard Variable(Platform platform, string connectionString, string variable) =>
        Variable(platform, connectionString, variable, VariableWait);

    /// <summary>The value holds until the guard is disposed. Whoever has the lock sees the server's own value, so when that
    /// is the wanted one no test is changing it, none that comes later will have to, and the lock is let go at once.</summary>
    public static ServerGlobalGuard Set(Platform platform, string connectionString, string variable, long value) =>
        Set(platform, connectionString, variable, value, VariableWait);

    internal static ServerGlobalGuard Set(Platform platform, string connectionString, string variable, long value, TimeSpan wait)
    {
        var guard = Variable(platform, connectionString, variable, wait);
        try
        {
            var original = guard.Number($"SELECT @@GLOBAL.{variable}");
            if (original == value)
            {
                guard.Dispose();
                return guard;
            }
            guard._restore = $"SET GLOBAL {variable} = {original}";
            guard.Execute($"SET GLOBAL {variable} = {value}");
            return guard;
        }
        catch (DbException)
        {
            guard.Dispose();
            throw;
        }
    }

    internal static ServerGlobalGuard Join(Platform platform, string connectionString, TimeSpan wait) =>
        Take(platform, connectionString, guard =>
        {
            if (!guard.TryLock(Gate, wait))
                throw new TimeoutException($"Connection {guard.Holder(Gate)} is changing a server global on {platform}, and did not finish within {wait}.");
            var slot = Enumerable.Range(0, Slots).Select(SlotName).FirstOrDefault(name => guard.TryLock(name, TimeSpan.Zero))
                       ?? throw new InvalidOperationException($"All {Slots} test-process slots on {platform} are taken: end the other test processes on this server first.");
            guard.Number($"SELECT RELEASE_LOCK('{Gate}')");
            guard._presence = new Timer(_ => guard.CheckPresence(platform, slot), null, PresenceCheck, PresenceCheck);
        });

    /// <param name="own">The connection holding this process's own presence, which is not waited for; 0 for none.</param>
    internal static ServerGlobalGuard Exclusive(Platform platform, string connectionString, string variable, long own, TimeSpan wait) =>
        Take(platform, connectionString, guard =>
        {
            var clock = Stopwatch.StartNew();
            if (!guard.TryLock(Gate, wait))
                throw new TimeoutException($"{variable} was not set: connection {guard.Holder(Gate)} is changing a server global on {platform}, and did not finish within {wait}.");
            while (true)
            {
                var others = Enumerable.Range(0, Slots).Select(i => guard.Holder(SlotName(i))).OfType<long>().Where(id => id != own).ToList();
                if (others.Count == 0) return;
                if (clock.Elapsed >= wait)
                    throw new TimeoutException($"{variable} was not set: other test processes were still on {platform} after {wait} (connections {string.Join(", ", others)}). Run these tests by themselves once the others end: --filter TestCategory={Category}");
                Thread.Sleep(200);
            }
        });

    internal static ServerGlobalGuard Variable(Platform platform, string connectionString, string variable, TimeSpan wait) =>
        Take(platform, connectionString, guard =>
        {
            var name = $"SchemaSmithTests_{variable}";
            if (!guard.TryLock(name, wait))
                throw new TimeoutException($"{variable} was not set: connection {guard.Holder(name)} has it changed on {platform}, and did not finish within {wait}.");
        });

    // Closing the connection releases whatever it took, so a refusal leaves nothing held.
    private static ServerGlobalGuard Take(Platform platform, string connectionString, Action<ServerGlobalGuard> take)
    {
        var guard = new ServerGlobalGuard(DbConnectionFactory.ForPlatform(platform).GetDbConnection(connectionString));
        var taken = false;
        try
        {
            guard._connection.Open();
            guard.ConnectionId = guard.Number("SELECT CONNECTION_ID()") ?? throw new InvalidOperationException("The server gave no connection id.");
            take(guard);
            taken = true;
            return guard;
        }
        finally
        {
            if (!taken) guard.Dispose();
        }
    }

    private static string SlotName(int slot) => $"SchemaSmithTests_process_{slot}";

    private bool TryLock(string name, TimeSpan wait) =>
        Number($"SELECT GET_LOCK('{name}', {(int)wait.TotalSeconds})", (int)wait.TotalSeconds + 30) == 1;

    private long? Holder(string name) => Number($"SELECT IS_USED_LOCK('{name}')");

    private long? Number(string sql, int timeout = 30)
    {
        using var command = _connection.CreateCommand();
        command.CommandTimeout = timeout;
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void CheckPresence(Platform platform, string slot)
    {
        lock (_connectionLock)
        {
            if (_disposed || _lost != null) return;
            try
            {
                var holder = Holder(slot);
                if (holder != ConnectionId) _lost = $"This test process lost its place on {platform} (slot {slot} is held by {holder?.ToString(CultureInfo.InvariantCulture) ?? "nobody"}), so a test that sets a server global may run beside it.";
            }
            catch (DbException e)
            {
                // A read that only timed out on a busy server leaves the connection, and so the lock, in place.
                if (_connection.State != ConnectionState.Open)
                    _lost = $"This test process lost its connection to {platform} ({e.Message}), so a test that sets a server global may run beside it.";
            }
            catch (InvalidOperationException e)
            {
                _lost = $"This test process lost its connection to {platform} ({e.Message}), so a test that sets a server global may run beside it.";
            }
        }
    }

    public void Dispose()
    {
        lock (_connectionLock)
        {
            if (_disposed) return;
            _disposed = true;
            _presence?.Dispose();
            try
            {
                if (_restore != null) Execute(_restore);
            }
            finally
            {
                _connection.Dispose();
            }
        }
    }
}
