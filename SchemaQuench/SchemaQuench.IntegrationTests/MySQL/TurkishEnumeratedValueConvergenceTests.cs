// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>
/// Every convergence case, again in a database whose collation is utf8mb4_turkish_ci, where i and I are different letters.
/// Nothing the deploy compares follows the database collation here; this keeps it that way.
/// </summary>
[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class TurkishEnumeratedValueConvergenceTests : EnumeratedValueConvergenceTests
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection(_database);

    protected override void BeforeConnecting() => TurkishMySqlFamily.Create(TestConnection("information_schema"), _database);

    [OneTimeTearDown]
    public void DropTheDatabase() => TurkishMySqlFamily.Drop(TestConnection("information_schema"), _database);
}

internal static class TurkishMySqlFamily
{
    internal static void Create(string connectionString, string database) =>
        Run(connectionString, $"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_turkish_ci");

    internal static void Drop(string connectionString, string database)
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run(connectionString, $"DROP DATABASE IF EXISTS `{database}`");
    }

    private static void Run(string connectionString, string sql)
    {
        using var connection = new MySqlConnector.MySqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    }
}
