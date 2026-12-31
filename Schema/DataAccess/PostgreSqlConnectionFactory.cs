// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Concurrent;
using System.Data;
using Npgsql;
using Schema.Isolators;

namespace Schema.DataAccess;

public class PostgreSqlConnectionFactory : IDbConnectionFactory
{
    // An NpgsqlDataSource owns a connection pool and is meant to be long-lived and shared. Creating
    // (and never disposing) one per GetDbConnection call leaked a pool per call — invisible to
    // NpgsqlConnection.ClearAllPools() — exhausting the server in long-running / fleet processes that
    // deploy to many databases in one process. Cache one data source per connection string so pooled
    // connections are reused rather than accumulated; Lazy<> guarantees a single Create per key.
    private static readonly ConcurrentDictionary<string, Lazy<NpgsqlDataSource>> DataSources = new();

    internal static int CachedDataSourceCount => DataSources.Count;

    public IDbConnection GetDbConnection(string connectionString)
    {
        var dataSource = DataSources.GetOrAdd(PooledSessionReset.ForPostgreSql(RemovedPostgreSqlKeywords.Strip(connectionString)),
            cs => new Lazy<NpgsqlDataSource>(() => NpgsqlDataSource.Create(cs))).Value;
        var connection = dataSource.CreateConnection();
        connection.StateChange += (_, change) =>
        {
            if (change.CurrentState == ConnectionState.Open && change.OriginalState != ConnectionState.Open) ReadABackslashAsItself(dataSource, connection);
        };
        return connection;
    }

    // Data sources of a database, role or server that turns standard_conforming_strings off.
    private static readonly ConcurrentDictionary<NpgsqlDataSource, bool> EscapesByDefault = new();

    // With the setting off, a backslash in an ordinary string is an escape, and the helpers' patterns and a package's own text
    // mean something else. The server reports the value when a session starts, so nothing is sent where it is on. A pooled
    // session goes back to off with its first command after the driver's reset, whatever it reports, so there it is always sent.
    private static void ReadABackslashAsItself(NpgsqlDataSource dataSource, NpgsqlConnection connection)
    {
        if (connection.PostgresParameters.TryGetValue("standard_conforming_strings", out var value) && value == "off") EscapesByDefault[dataSource] = true;
        if (!EscapesByDefault.ContainsKey(dataSource)) return;
        using var command = connection.CreateCommand();
        command.CommandText = "SET standard_conforming_strings = on";
        command.ExecuteNonQuery();
    }

    public static IDbConnectionFactory GetFromFactory()
    {
        return FactoryContainer.ResolveOrCreate<IDbConnectionFactory, PostgreSqlConnectionFactory>();
    }
}
