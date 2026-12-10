// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using MySqlConnector;
using Schema.DataAccess;

namespace Schema.Utility;

/// <summary>
/// MySQL-specific: polls the SchemaSmith_StatusMessages table for new messages written by stored
/// procedures running on a different connection. Uses a background timer to check for messages
/// at regular intervals. Uses the CONNECTION_ID() pattern for session identification.
/// <para>Given the writing session's own connection, a flush reads through it, so every message still arrives after
/// each step when the polling connection cannot be opened or fails; the polling connection only adds live progress
/// during a long step, and losing it is warned about once.</para>
/// </summary>
public class StatusMessageMonitor : IDisposable
{
    private readonly string _connectionString;
    private readonly long _sessionId;
    private readonly Action<string> _callback;
    private readonly Action<string> _warn;
    private readonly IDbConnection _sessionConnection;
    private readonly Timer _timer;
    private IDbConnection _connection;
    private bool _warned;
    private int _reconnecting;
    private long _lastId;
    private bool _disposed;
    private readonly Lock _pollLock = new();

    /// <summary>
    /// Creates a new monitor that polls for status messages from the given session.
    /// </summary>
    /// <param name="connectionString">Connection string for a separate polling connection.</param>
    /// <param name="sessionId">The CONNECTION_ID() of the session writing messages.</param>
    /// <param name="callback">Action invoked for each new message.</param>
    /// <param name="pollIntervalMs">Polling interval in milliseconds (default 200ms).</param>
    /// <param name="sessionConnection">The writing session's own open connection, read on each flush.</param>
    /// <param name="warn">Told once when live progress is lost.</param>
    // Where the routines write their messages: the target's own table, or a drift check's helper database (H1, tier 2).
    private readonly string _table;
    private readonly int? _commandTimeoutSeconds;

    public StatusMessageMonitor(string connectionString, long sessionId, Action<string> callback, int pollIntervalMs = 200,
                                IDbConnection sessionConnection = null, Action<string> warn = null, string table = "SchemaSmith_StatusMessages",
                                int? commandTimeoutSeconds = null)
    {
        _table = table;
        _commandTimeoutSeconds = commandTimeoutSeconds;
        _connectionString = connectionString;
        _sessionId = sessionId;
        _callback = callback;
        _sessionConnection = sessionConnection;
        _warn = warn;

        _connection = DbConnectionFactory.ForPlatform(Domain.Platform.MySQL).GetDbConnection(connectionString);
        try
        {
            _connection.Open();
        }
        catch (DbException e) when (sessionConnection != null)
        {
            _connection.Dispose();
            _connection = null;
            WarnOnce(e.Message);
            return;
        }

        _timer = new Timer(PollForMessages, null, pollIntervalMs, pollIntervalMs);
    }

    private void WarnOnce(string reason)
    {
        if (_warned || _warn == null) return;
        _warned = true;
        _warn($"Live progress from the database is unavailable ({reason}); its messages are logged after each step instead.");
    }

    private void PollForMessages(object state)
    {
        if (_disposed) return;

        lock (_pollLock)
        {
            if (_disposed) return;
            try
            {
                PollThrough(_connection);
            }
            catch (DbException e)
            {
                PollFailed(e);
            }
            catch (InvalidOperationException e)
            {
                PollFailed(e);
            }
            // prepush-allow: generic-catch -- on the timer thread an escaping exception of any kind ends the process; the caller's own failure (its callback) is said once
            catch (Exception e)
            {
                WarnOnce(e.Message);
            }
        }

        // Outside the lock: a server slow to accept a connection holds a reconnect for the whole connect timeout, and a
        // flush after each step takes the same lock.
        try
        {
            if (_connection == null) TryReconnect();
        }
        // prepush-allow: generic-catch -- on the timer thread an escaping exception of any kind ends the process
        catch (Exception e)
        {
            WarnOnce(e.Message);
        }
    }

    private void PollFailed(Exception failure)
    {
        // A flush through the session's own connection still delivers what this poll missed. Before kindling the
        // table is not there yet, which is not a lost message.
        if (_sessionConnection != null && failure is not MySqlException { ErrorCode: MySqlErrorCode.NoSuchTable }) WarnOnce(failure.Message);
        var broken = _connection;
        _connection = null;
        try
        {
            broken?.Dispose();
        }
        catch (DbException) { /* already gone */ }
        catch (InvalidOperationException) { }
    }

    internal void PollOnce() => PollThrough(ReadConnection);

    // The deploy's command timeout when it passes one; otherwise the provider's default.
    private IDbCommand NewCommand(IDbConnection connection)
    {
        var command = connection.CreateCommand();
        if (_commandTimeoutSeconds is { } seconds) command.CommandTimeout = seconds;
        return command;
    }

    private IDbConnection ReadConnection =>
        _sessionConnection is { State: ConnectionState.Open } ? _sessionConnection : _connection;

    private void PollThrough(IDbConnection connection)
    {
        if (connection == null) return;
        using var command = NewCommand(connection);
        command.CommandText = $"SELECT Id, Message FROM {_table} WHERE SessionId = @sid AND Id > @lastId ORDER BY Id";

        var sidParam = command.CreateParameter();
        sidParam.ParameterName = "@sid";
        sidParam.Value = _sessionId;
        sidParam.DbType = DbType.Int64;
        command.Parameters.Add(sidParam);

        var lastIdParam = command.CreateParameter();
        lastIdParam.ParameterName = "@lastId";
        lastIdParam.Value = _lastId;
        lastIdParam.DbType = DbType.Int64;
        command.Parameters.Add(lastIdParam);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var message = reader.GetString(1);
            _lastId = id;
            _callback(message);
        }
    }

    // One attempt at a time; the ticks in between find no connection and read nothing.
    private void TryReconnect()
    {
        if (Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0) return;
        try
        {
            var connection = DbConnectionFactory.ForPlatform(Domain.Platform.MySQL).GetDbConnection(_connectionString);
            try
            {
                connection.Open();
            }
            catch (DbException)
            {
                connection.Dispose();
                return;
            }
            catch (InvalidOperationException)
            {
                connection.Dispose();
                return;
            }

            lock (_pollLock)
            {
                if (_disposed || _connection != null) connection.Dispose();
                else _connection = connection;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    /// <summary>
    /// Performs a final poll to capture any remaining messages. Call after each procedure CALL completes.
    /// </summary>
    public void Flush()
    {
        if (_disposed) return;

        lock (_pollLock)
        {
            if (_disposed) return;
            try
            {
                PollOnce();
            }
            catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Stops the monitor, performs a final flush, and cleans up session messages.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer?.Dispose();

        // Final flush
        try
        {
            lock (_pollLock)
            {
                PollOnce();
            }
        }
        catch { /* ignore */ }

        // Clean up messages for this session
        try
        {
            using var command = NewCommand(ReadConnection);
            command.CommandText = $"DELETE FROM {_table} WHERE SessionId = @sid";

            var sidParam = command.CreateParameter();
            sidParam.ParameterName = "@sid";
            sidParam.Value = _sessionId;
            sidParam.DbType = DbType.Int64;
            command.Parameters.Add(sidParam);

            command.ExecuteNonQuery();
        }
        catch { /* ignore cleanup errors */ }

        try
        {
            _connection?.Close();
            _connection?.Dispose();
        }
        catch { /* ignore */ }
    }
}
